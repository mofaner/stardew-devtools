using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using SdvKb.Database;
using SdvKb.Indexers;

namespace SdvKb
{
    public static partial class CliApp
    {
        private static int RunSync(string[] args)
        {
            string? overrideGame = GetOption(args, "--game-path");
            string? overrideDb = GetOption(args, "--db");
            string? docsOutDir = GetOption(args, "--docs-out");
            bool unpack = HasFlag(args, "--unpack");
            bool offline = HasFlag(args, "--offline");
            bool docsOnly = HasFlag(args, "--docs-only");
            if (docsOnly && unpack)
                throw new ArgumentException("`--docs-only` cannot be combined with `--unpack`.");

            var cfg = KbConfig.Load(overrideGame, overrideDb);
            if (string.IsNullOrWhiteSpace(cfg.GamePath) || !Directory.Exists(cfg.GamePath))
            {
                Console.Error.WriteLine("[ERROR] Could not locate Stardew Valley folder. Pass `--game-path \"D:\\path\\to\\Stardew Valley\"`.");
                return 1;
            }

            // Persist detected/explicit GamePath, but NEVER overwrite global config.json with a transient `--db` or co-located DB path!
            cfg.Save(persistDbPath: false);
            DecompileService.ClearCache();

            if (string.IsNullOrWhiteSpace(docsOutDir))
            {
                string repoDocsCandidate = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "docs"));
                if (File.Exists(Path.Combine(AppContext.BaseDirectory, "..", "StardewDevtools.sln")))
                    docsOutDir = repoDocsCandidate;
                else
                    docsOutDir = Path.Combine(KbConfig.DataDir, "docs");
            }

            string customDocsDir = Path.Combine(docsOutDir!, "custom");
            Directory.CreateDirectory(customDocsDir);

            var sw = Stopwatch.StartNew();
            Console.WriteLine($"Game Path : {cfg.GamePath}");
            Console.WriteLine($"Database  : {cfg.DbPath}");
            Console.WriteLine($"Docs Dir  : {docsOutDir}");
            Console.WriteLine();

            using var db = new KbDatabase(cfg.DbPath);
            var engineDocs = new List<DocRecord>();

            if (!docsOnly)
            {
                Console.Write("[1/4] Indexing game & SMAPI DLLs + XML docs + 1.6 GameData schemas... ");
                var asmResult = AssemblyApiIndexer.IndexGameAssemblies(cfg.GamePath);
                db.ReplaceApiAndSchemas(asmResult.ApiRecords, asmResult.SchemaRecords);
                engineDocs = asmResult.EngineDocs;
                DocsSyncService.MirrorEngineDocs(engineDocs, docsOutDir);

                if (!string.IsNullOrEmpty(asmResult.GameVersion))
                    db.SetMeta("game_version", asmResult.GameVersion);
                if (!string.IsNullOrEmpty(asmResult.SmapiVersion))
                    db.SetMeta("smapi_version", asmResult.SmapiVersion);
                Console.WriteLine($"OK ({asmResult.ApiRecords.Count} APIs, {asmResult.SchemaRecords.Count} Schemas, {engineDocs.Count} Engine doc chunks)");

                Console.Write("[2/4] Indexing unpacked vanilla Content (Data + zh-CN/en Strings + XACT Audio Cues)... ");
                bool hasUnpacked = VanillaDataIndexer.EnsureUnpacked(cfg.GamePath, runUnpackerIfNeeded: unpack);
                var dataRecords = VanillaDataIndexer.IndexUnpackedContent(cfg.GamePath);
                long existingDataCount = db.GetCounts().DataCount;
                // 未解包 `Content (unpacked)` 时仅能提取 ~433 条 XACT 音效；若当前库已有更完整的预置原版条目（如 6,200+ 条便携库），
                // 严禁整表覆写洗掉预置 `Data/*` 中英数据（例如新手首次 `sync --offline --game-path` 绑定路径时）
                if (!hasUnpacked && existingDataCount > dataRecords.Count)
                {
                    Console.WriteLine($"PRESERVED ({existingDataCount} prebuilt vanilla entries kept; Content (unpacked) not found)");
                }
                else if (dataRecords.Count > 0)
                {
                    db.ReplaceVanillaData(dataRecords);
                    Console.WriteLine($"OK ({dataRecords.Count} vanilla data & audio cue entries)");
                }
                else
                {
                    Console.WriteLine("SKIPPED (Content (unpacked) not found; pass `--unpack` to run StardewXnbHack)");
                }
            }

            Console.Write("[3/4] Building offline curated guides & local custom docs... ");
            var curatedDocs = DocsSyncService.BuildOfflineCuratedDocs(customDocsDir, docsOutDir);
            var allDocsToUpsert = new List<DocRecord>();
            var sourcesToReplace = new List<string> { "builtin-guide", "local" };
            if (curatedDocs.Any(d => d.Source == "wiki-dump"))
            {
                sourcesToReplace.Add("wiki-dump");
            }
            if (!docsOnly)
            {
                sourcesToReplace.Add("builtin-dll");
                allDocsToUpsert.AddRange(engineDocs);
            }
            allDocsToUpsert.AddRange(curatedDocs);
            Console.WriteLine($"OK ({curatedDocs.Count} sections)");

            if (!offline)
            {
                Console.Write("[4/4] Fetching remote GitHub Markdown (Content Patcher/SMAPI)... ");
                var remote = DocsSyncService.FetchRemoteDocsAsync(docsOutDir).GetAwaiter().GetResult();
                if (remote.Docs.Count > 0)
                {
                    sourcesToReplace.AddRange(new[] { "github", "wiki-en", "wiki-zh" });
                    allDocsToUpsert.AddRange(remote.Docs);
                }
                Console.WriteLine($"OK (fetched {remote.OkCount} pages -> {remote.Docs.Count} sections, skipped {remote.SkipCount})");
            }
            else
            {
                Console.WriteLine("[4/4] Remote doc fetch SKIPPED (--offline)");
            }

            db.UpsertDocsBySources(sourcesToReplace.Distinct(), allDocsToUpsert);
            db.SetMeta("last_sync", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            // 便携知识库 `sdv-dev.db` 会直接打进公开 Release 包分发，禁止写入构建机本机路径，并顺手清理旧库遗留的 `game_path`/`docs_dir`
            db.DeleteMeta("game_path");
            db.DeleteMeta("docs_dir");
            db.CheckpointForPortableBundle();

            sw.Stop();
            var counts = db.GetCounts();
            Console.WriteLine();
            Console.WriteLine($"Sync completed in {sw.Elapsed.TotalSeconds:F1}s!");
            Console.WriteLine($"Total Indexed => APIs: {counts.ApiCount} | Schemas: {counts.SchemaCount} | Vanilla Data: {counts.DataCount} | Docs: {counts.DocCount}");
            return 0;
        }

        private static int RunStatus(string[] args, KbDatabase? sharedDb)
        {
            var cfg = KbConfig.Load(GetOption(args, "--game-path"), GetOption(args, "--db"));
            Console.WriteLine($"Runtime     : {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");
            Console.WriteLine($"C# Compiler : Built-in Roslyn Memory Compiler (Zero VS / SDK dependency)");
            Console.WriteLine($"Config File : {KbConfig.ConfigFilePath}");
            Console.WriteLine($"Database    : {cfg.DbPath} (Exists: {File.Exists(cfg.DbPath)})");
            Console.WriteLine($"Game Path   : {cfg.GamePath} (Exists: {Directory.Exists(cfg.GamePath)})");

            if (!File.Exists(cfg.DbPath))
            {
                Console.WriteLine("Database not initialized yet. Run `sdv-dev sync` first.");
                return 0;
            }

            return WithDatabase(cfg, sharedDb, db =>
            {
                var meta = db.GetAllMeta();
                var counts = db.GetCounts();

                foreach (var kv in meta)
                    Console.WriteLine($"Meta.{kv.Key,-14}: {kv.Value}");

                Console.WriteLine();
                Console.WriteLine($"API Symbols  : {counts.ApiCount}");
                Console.WriteLine($"Data Schemas : {counts.SchemaCount}");
                Console.WriteLine($"Vanilla Data : {counts.DataCount}");
                Console.WriteLine($"Doc Sections : {counts.DocCount}");
                return 0;
            });
        }

        private static int RunApiSearch(string[] args, KbDatabase? sharedDb)
        {
            string? kind = GetOption(args, "--kind");
            string? asm = GetOption(args, "--asm");
            int limit = GetIntOption(args, "--limit", defaultValue: 15);
            bool asJson = HasFlag(args, "--json");
            string query = GetPositionalQuery(args, "--kind", "--asm", "--limit", "--db");

            if (string.IsNullOrWhiteSpace(query))
            {
                PrintHelp("api");
                return 1;
            }

            if (asm != null)
            {
                // 仅允许知识库实际索引的 7 个规范程序集名，避免未识别值透传给 SQL 误匹配到子串相近的其他程序集（如 `--asm game` 误查 `StardewValley.GameData`）
                asm = asm.Trim().ToLowerInvariant() switch
                {
                    "sdv" => "Stardew Valley",
                    "smapi" => "StardewModdingAPI",
                    "gamedata" => "StardewValley.GameData",
                    "monogame" => "MonoGame.Framework",
                    "xtile" => "xTile",
                    "harmony" => "0Harmony",
                    "toolkit" => "SMAPI.Toolkit",
                    _ => throw new ArgumentException($"Invalid `--asm {asm}` (expected `sdv`, `smapi`, `gamedata`, `monogame`, `xtile`, `harmony`, or `toolkit`).")
                };
            }

            var cfg = KbConfig.Load(overrideDbPath: GetOption(args, "--db"));
            return WithDatabase(cfg, sharedDb, db =>
            {
                var hits = db.SearchApi(query, kind, asm, limit);

                if (asJson)
                {
                    PrintJson(hits);
                    return 0;
                }

                if (hits.Count == 0)
                {
                    Console.WriteLine($"No API symbols matched `{query}`.");
                    return 0;
                }

                Console.WriteLine($"Found {hits.Count} API match(es) for `{query}`:\n");
                foreach (var h in hits)
                {
                    Console.WriteLine($"### [{h.Assembly}] ({h.Kind}) `{h.FullTypeName}{(string.IsNullOrEmpty(h.MemberName) ? "" : "." + h.MemberName)}`");
                    Console.WriteLine($"- **Signature**: `{h.Signature}`");
                    if (!string.IsNullOrWhiteSpace(h.Summary))
                        Console.WriteLine($"- **Doc**: {h.Summary}");
                    Console.WriteLine();
                }
                return 0;
            });
        }

        private static int RunDecompile(string[] args, KbDatabase? sharedDb)
        {
            bool hasLines = GetOption(args, "--lines") != null;
            bool hasContext = GetOption(args, "--context") != null;
            int lines = GetIntOption(args, "--lines", defaultValue: 200);
            bool full = HasFlag(args, "--full");
            string? overrideGame = GetOption(args, "--game-path");
            string? grep = GetOption(args, "--grep");
            int grepCtx = GetIntOption(args, "--context", defaultValue: 15, minValue: 0);
            string target = GetPositionalQuery(args, "--lines", "--game-path", "--grep", "--context");

            if (string.IsNullOrWhiteSpace(target))
            {
                PrintHelp("decompile");
                return 1;
            }
            if (hasContext && string.IsNullOrWhiteSpace(grep))
                throw new ArgumentException("`--context` requires `--grep <pattern>`.");
            if (hasLines && full)
                throw new ArgumentException("`--lines` cannot be combined with `--full`.");
            if (hasLines && !string.IsNullOrWhiteSpace(grep))
                throw new ArgumentException("`--lines` cannot be combined with `--grep`.");
            if (full && !string.IsNullOrWhiteSpace(grep))
                throw new ArgumentException("`--full` cannot be combined with `--grep` (`--grep` already searches full decompiled source).");

            var cfg = KbConfig.Load(overrideGame);
            if (string.IsNullOrWhiteSpace(cfg.GamePath) || !Directory.Exists(cfg.GamePath))
            {
                Console.Error.WriteLine("[ERROR] Stardew Valley game folder not found.");
                return 1;
            }

            if (sharedDb != null)
            {
                string code = DecompileService.DecompileTarget(cfg.GamePath, target, lines, full, sharedDb, grep, grepCtx);
                Console.WriteLine(code);
                return 0;
            }

            KbDatabase? localDb = File.Exists(cfg.DbPath) ? new KbDatabase(cfg.DbPath) : null;
            using (localDb)
            {
                string code = DecompileService.DecompileTarget(cfg.GamePath, target, lines, full, localDb, grep, grepCtx);
                Console.WriteLine(code);
                return 0;
            }
        }

        private static int RunSchema(string[] args, KbDatabase? sharedDb)
        {
            int limit = GetIntOption(args, "--limit", defaultValue: 5);
            bool listOnly = HasFlag(args, "--list");
            bool asJson = HasFlag(args, "--json");
            string query = GetPositionalQuery(args, "--limit", "--db");

            if (listOnly && (!string.IsNullOrWhiteSpace(query) || GetOption(args, "--limit") != null))
                throw new ArgumentException("`--list` cannot be combined with a query or `--limit`.");

            if (!listOnly && string.IsNullOrWhiteSpace(query))
            {
                PrintHelp("schema");
                return 1;
            }

            var cfg = KbConfig.Load(overrideDbPath: GetOption(args, "--db"));
            return WithDatabase(cfg, sharedDb, db =>
            {
                if (listOnly)
                {
                    var all = db.SearchSchemas(string.Empty, 300);
                    if (asJson)
                    {
                        PrintJson(all);
                        return 0;
                    }
                    Console.WriteLine("Stardew Valley 1.6 `GameData` Schemas (use `sdv-dev schema <TypeOrAsset>` for full field table):\n");
                    foreach (var s in all)
                    {
                        string assetTag = string.IsNullOrEmpty(s.AssetPath) ? "" : $" [{s.AssetPath}]";
                        string brief = s.Summary.Length > 90 ? s.Summary.Substring(0, 90) + "..." : s.Summary;
                        Console.WriteLine($"- `{s.TypeName}`{assetTag} ({s.Kind}) — {brief}");
                    }
                    return 0;
                }

                var hits = db.SearchSchemas(query, limit);
                if (asJson)
                {
                    PrintJson(hits);
                    return 0;
                }

                if (hits.Count == 0)
                {
                    Console.WriteLine($"No GameData schema matched `{query}`.");
                    return 0;
                }

                foreach (var s in hits)
                {
                    Console.WriteLine($"## `{s.FullTypeName}` ({s.Kind})");
                    if (!string.IsNullOrEmpty(s.AssetPath))
                        Console.WriteLine($"- **Target Asset Path**: `{s.AssetPath}`");
                    if (!string.IsNullOrEmpty(s.Summary))
                        Console.WriteLine($"- **Description**: {s.Summary}");
                    Console.WriteLine();

                    var fields = JsonSerializer.Deserialize<List<SchemaFieldInfo>>(s.FieldsJson) ?? new List<SchemaFieldInfo>();
                    if (fields.Count > 0)
                    {
                        Console.WriteLine("| Field / Property | C# Type | Official XML Description |");
                        Console.WriteLine("| :--- | :--- | :--- |");
                        foreach (var f in fields)
                        {
                            string cleanDesc = f.Summary.Replace("|", "\\|").Replace("\r", "").Replace("\n", " ");
                            Console.WriteLine($"| `{f.Name}` | `{f.Type}` | {cleanDesc} |");
                        }
                    }
                    Console.WriteLine();
                }
                return 0;
            });
        }

        private static int RunData(string[] args, KbDatabase? sharedDb)
        {
            string? assetFilter = GetOption(args, "--asset");
            int limit = GetIntOption(args, "--limit", defaultValue: 5);
            bool listAssets = HasFlag(args, "--list");
            bool asJson = HasFlag(args, "--json");
            string query = GetPositionalQuery(args, "--asset", "--limit", "--db");

            if (listAssets && (!string.IsNullOrWhiteSpace(query) || !string.IsNullOrWhiteSpace(assetFilter) || GetOption(args, "--limit") != null))
                throw new ArgumentException("`--list` cannot be combined with a query, `--asset`, or `--limit`.");

            var cfg = KbConfig.Load(overrideDbPath: GetOption(args, "--db"));
            return WithDatabase(cfg, sharedDb, db =>
            {
                if (listAssets)
                {
                    var assets = db.ListDataAssets();
                    if (asJson)
                    {
                        PrintJson(assets);
                        return 0;
                    }
                    Console.WriteLine($"Indexed Vanilla Data Assets ({assets.Count}):\n");
                    foreach (var a in assets)
                        Console.WriteLine($"- `{a}`");
                    return 0;
                }

                if (string.IsNullOrWhiteSpace(query) && string.IsNullOrWhiteSpace(assetFilter))
                {
                    PrintHelp("data");
                    return 1;
                }

                var hits = db.SearchVanillaData(query, assetFilter, limit);
                if (asJson)
                {
                    PrintJson(hits);
                    return 0;
                }

                if (hits.Count == 0)
                {
                    Console.WriteLine($"No vanilla data entries matched `{query}`{(assetFilter != null ? $" in `{assetFilter}`" : "")}.");
                    return 0;
                }

                foreach (var h in hits)
                {
                    string names = !string.IsNullOrEmpty(h.ZhName) && !string.IsNullOrEmpty(h.EnName)
                        ? $"{h.ZhName} / {h.EnName}"
                        : (!string.IsNullOrEmpty(h.ZhName) ? h.ZhName : h.EnName);

                    Console.WriteLine($"### [{h.AssetName}] Key: `{h.EntryKey}`{(string.IsNullOrEmpty(names) ? "" : $" — **{names}**")}");
                    if (!string.IsNullOrWhiteSpace(h.Summary))
                        Console.WriteLine($"> {h.Summary}");
                    Console.WriteLine("```json");
                    Console.WriteLine(h.RawJson);
                    Console.WriteLine("```");
                    Console.WriteLine();
                }
                return 0;
            });
        }

        private static int RunDocs(string[] args, KbDatabase? sharedDb)
        {
            string? cat = GetOption(args, "--cat");
            int limit = GetIntOption(args, "--limit", defaultValue: 4);
            bool listOnly = HasFlag(args, "--list");
            bool asJson = HasFlag(args, "--json");
            string query = GetPositionalQuery(args, "--cat", "--limit", "--db");

            if (listOnly && (!string.IsNullOrWhiteSpace(query) || GetOption(args, "--limit") != null))
                throw new ArgumentException("`--list` cannot be combined with a query or `--limit`.");

            if (!listOnly && string.IsNullOrWhiteSpace(query))
            {
                PrintHelp("doc");
                return 1;
            }

            var cfg = KbConfig.Load(overrideDbPath: GetOption(args, "--db"));
            return WithDatabase(cfg, sharedDb, db =>
            {
                if (listOnly)
                {
                    var docs = db.SearchDocs(string.Empty, cat, 200);
                    if (asJson)
                    {
                        PrintJson(docs);
                        return 0;
                    }
                    Console.WriteLine($"Documentation Sections ({docs.Count}):\n");
                    foreach (var d in docs)
                        Console.WriteLine($"- **[{d.Category}]** {d.Title}  *(Source: {d.UrlOrPath})*");
                    return 0;
                }

                var hits = db.SearchDocs(query, cat, limit);
                if (asJson)
                {
                    PrintJson(hits);
                    return 0;
                }

                if (hits.Count == 0)
                {
                    Console.WriteLine($"No documentation sections matched `{query}`.");
                    return 0;
                }

                for (int i = 0; i < hits.Count; i++)
                {
                    var d = hits[i];
                    Console.WriteLine($"## [{i + 1}/{hits.Count}] [{d.Category}] {d.Title}");
                    Console.WriteLine(d.Content);
                    Console.WriteLine("\n---\n");
                }
                return 0;
            });
        }
    }
}
