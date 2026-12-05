using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SdvKb.Build;
using SdvKb.Database;
using SdvKb.Indexers;
using SdvKb.Live;
using SdvKb.Maps;
using SdvKb.Project;
using SdvKb.Validation;

namespace SdvKb
{
    public static class CliApp
    {
        public static int Run(string[] args, KbDatabase? sharedDb = null)
        {
            if (args.Length == 0 || string.Equals(args[0], "-h", StringComparison.OrdinalIgnoreCase) || string.Equals(args[0], "--help", StringComparison.OrdinalIgnoreCase))
            {
                PrintHelp(null);
                return 0;
            }

            if (string.Equals(args[0], "-v", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(args[0], "--version", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(args[0], "version", StringComparison.OrdinalIgnoreCase))
            {
                string ver = typeof(CliApp).Assembly.GetName().Version?.ToString(3) ?? "1.3.0";
                Console.WriteLine($"sdv-dev {ver}");
                return 0;
            }

            string cmd = args[0].ToLowerInvariant();
            string[] rest = args.Skip(1).ToArray();

            if (cmd == "help")
            {
                PrintHelp(rest.Length > 0 ? rest[0] : null);
                return 0;
            }

            if (HasFlag(rest, "-h", "--help"))
            {
                PrintHelp(cmd);
                return 0;
            }

            ValidateNoUnknownGlobalFlags(cmd, rest);

            return cmd switch
            {
                // Knowledge & Inspection
                "sync" => RunSync(rest),
                "status" => RunStatus(rest, sharedDb),
                "api" => RunApiSearch(rest, sharedDb),
                "decompile" or "dec" => RunDecompile(rest, sharedDb),
                "schema" => RunSchema(rest, sharedDb),
                "data" => RunData(rest, sharedDb),
                "doc" or "docs" => RunDocs(rest, sharedDb),

                // Project Dependency Management, Scaffolding, Check, Build & Release Packaging
                "deps" or "dep" => RunDeps(rest),
                "new" or "init" => RunNewMod(rest),
                "gen-gmcm" or "gmcm" => RunGenGmcm(rest),
                "check" or "validate" => RunCheck(rest),
                "build" => RunBuild(rest),
                "shader" or "shader-compile" or "fx" => RunShaderCompile(rest),
                "pack" or "package" => RunPack(rest),
                "publish" or "nexus-publish" => RunPublish(rest),

                // Offline & Live Map / Tilesheet / Sprite Toolchain
                "tilesheet" => RunTilesheet(rest),
                "sprite" or "sprite-check" => RunSprite(rest),
                "map-inspect" => RunMapInspect(rest),
                "map-render" => RunMapRender(rest),
                "map-prefab" => RunMapPrefab(rest),
                "map-extract" => RunMapExtract(rest),
                "map-stamp" => RunMapStamp(rest),
                "map-autotile" => RunMapAutotile(rest),
                "map-check" => RunMapCheck(rest),
                "map-find-space" => RunMapFindSpace(rest),

                // Live In-Game Automated Testing, Asset/Harmony Inspection & Multiplayer Closed Loop
                "live" or "game-status" => RunLiveStatus(),
                "window" or "win" => RunWindowControl(rest),
                "saves" => RunSaves(),
                "start" => RunStart(rest),
                "restart" => RunRestart(rest),
                "reload" => RunReload(rest),
                "reload-assets" => RunReloadAssets(rest),
                "harmony" or "harmony-inspect" => RunHarmony(rest),
                "asset" or "asset-inspect" => RunAsset(rest),
                "event-play" or "event" => RunEventPlay(rest),
                "world" or "env" or "weather" => RunWorld(rest, cmd),
                "interact" => RunInteract(rest),
                "profile" => RunProfile(rest),
                "bench" or "fps" => RunBench(rest),
                "checkpoint" or "cp-save" => RunCheckpoint(rest),
                "schedule-check" or "schedule" => RunScheduleCheck(rest),
                "mp" or "multiplayer" => RunMultiplayer(rest),
                "warp" => RunWarp(rest),
                "wait" or "sleep" => RunWait(rest),
                "screenshot" => RunScreenshot(rest),
                "config" or "mod-config" => RunModConfig(rest),
                "stop" => RunStop(rest),
                "menu" => RunMenu(),
                "eval" => RunEval(rest),
                "cmd" => RunConsoleCmd(rest),
                "player" => RunPlayer(rest),
                "ui" => RunUi(rest),
                "ui-click" => RunUiClick(rest),
                "input" or "key" or "keys" => RunInput(rest, forceGamepadDefault: false),
                "pad" or "gamepad" => RunInput(rest, forceGamepadDefault: true),
                "logs" => RunLogs(rest),

                _ => UnknownCommand(cmd)
            };
        }

        private static T WithDatabase<T>(KbConfig cfg, KbDatabase? sharedDb, Func<KbDatabase, T> fn)
        {
            if (sharedDb != null &&
                Path.GetFullPath(cfg.DbPath).Equals(Path.GetFullPath(sharedDb.DbPath), StringComparison.OrdinalIgnoreCase))
            {
                return fn(sharedDb);
            }

            EnsureDbInitialized(cfg);
            using var db = new KbDatabase(cfg.DbPath);
            return fn(db);
        }

        #region Knowledge & Inspection Commands

        private static int RunSync(string[] args)
        {
            string? overrideGame = GetOption(args, "--game-path", "-g");
            string? overrideDb = GetOption(args, "--db");
            string? docsOutDir = GetOption(args, "--docs-out");
            bool unpack = HasFlag(args, "--unpack");
            bool offline = HasFlag(args, "--offline");
            bool docsOnly = HasFlag(args, "--docs-only");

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
                VanillaDataIndexer.EnsureUnpacked(cfg.GamePath, runUnpackerIfNeeded: unpack);
                var dataRecords = VanillaDataIndexer.IndexUnpackedContent(cfg.GamePath);
                if (dataRecords.Count > 0)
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
            db.SetMeta("game_path", cfg.GamePath);
            db.SetMeta("docs_dir", docsOutDir!);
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
            var cfg = KbConfig.Load(GetOption(args, "--game-path", "-g"), GetOption(args, "--db"));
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
            string? kind = GetOption(args, "--kind", "-k");
            string? asm = GetOption(args, "--asm", "-a");
            int limit = GetIntOption(args, "--limit", "-n", defaultValue: 15);
            bool asJson = HasFlag(args, "--json");
            string query = GetPositionalQuery(args, "--kind", "-k", "--asm", "-a", "--limit", "-n", "--db");

            if (string.IsNullOrWhiteSpace(query))
            {
                PrintHelp("api");
                return 1;
            }

            if (asm != null)
            {
                asm = asm.ToLowerInvariant() switch
                {
                    "sdv" or "game" => "Stardew Valley",
                    "smapi" => "StardewModdingAPI",
                    "gamedata" => "StardewValley.GameData",
                    "monogame" or "mg" or "xna" => "MonoGame.Framework",
                    "xtile" => "xTile",
                    "harmony" => "0Harmony",
                    "toolkit" => "SMAPI.Toolkit",
                    _ => asm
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
            int lines = GetIntOption(args, "--lines", "-n", defaultValue: 200);
            bool full = HasFlag(args, "--full");
            string? overrideGame = GetOption(args, "--game-path", "-g");
            string? grep = GetOption(args, "--grep", "--search");
            int grepCtx = GetIntOption(args, "-C", "--context", defaultValue: 15);
            string target = GetPositionalQuery(args, "--lines", "-n", "--game-path", "-g", "--grep", "--search", "-C", "--context");

            if (string.IsNullOrWhiteSpace(target))
            {
                PrintHelp("decompile");
                return 1;
            }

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
            int limit = GetIntOption(args, "--limit", "-n", defaultValue: 5);
            bool listOnly = HasFlag(args, "--list");
            bool asJson = HasFlag(args, "--json");
            string query = GetPositionalQuery(args, "--limit", "-n", "--db");

            var cfg = KbConfig.Load(overrideDbPath: GetOption(args, "--db"));
            return WithDatabase(cfg, sharedDb, db =>
            {
                if (listOnly || string.IsNullOrWhiteSpace(query))
                {
                    var all = db.SearchSchemas(string.Empty, listOnly ? 300 : 40);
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
            string? assetFilter = GetOption(args, "--asset", "-a");
            int limit = GetIntOption(args, "--limit", "-n", defaultValue: 5);
            bool listAssets = HasFlag(args, "--list-assets", "--list");
            bool asJson = HasFlag(args, "--json");
            string query = GetPositionalQuery(args, "--asset", "-a", "--limit", "-n", "--db");

            var cfg = KbConfig.Load(overrideDbPath: GetOption(args, "--db"));
            return WithDatabase(cfg, sharedDb, db =>
            {
                if (listAssets)
                {
                    var assets = db.ListDataAssets();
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
            string? cat = GetOption(args, "--cat", "-c");
            int limit = GetIntOption(args, "--limit", "-n", defaultValue: 4);
            bool listOnly = HasFlag(args, "--list");
            bool asJson = HasFlag(args, "--json");
            string query = GetPositionalQuery(args, "--cat", "-c", "--limit", "-n", "--db");

            var cfg = KbConfig.Load(overrideDbPath: GetOption(args, "--db"));
            return WithDatabase(cfg, sharedDb, db =>
            {
                if (listOnly || (string.IsNullOrWhiteSpace(query) && !string.IsNullOrWhiteSpace(cat)))
                {
                    var docs = db.SearchDocs(string.Empty, cat, listOnly ? 200 : limit);
                    Console.WriteLine($"Documentation Sections ({docs.Count}):\n");
                    foreach (var d in docs)
                        Console.WriteLine($"- **[{d.Category}]** {d.Title}  *(Source: {d.UrlOrPath})*");
                    return 0;
                }

                if (string.IsNullOrWhiteSpace(query))
                {
                    PrintHelp("doc");
                    return 1;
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

        #endregion

        #region Project Dependency Management, Scaffolding, Check & Build

        private static int RunDeps(string[] args)
        {
            var cfg = KbConfig.Load(GetOption(args, "--game-path", "-g"));
            string project = GetOption(args, "--project", "-p") ?? Directory.GetCurrentDirectory();
            string sub = args.Length > 0 && !args[0].StartsWith("-", StringComparison.Ordinal)
                ? args[0].ToLowerInvariant()
                : "resolve";
            string[] subRest = args.Length > 0 && !args[0].StartsWith("-", StringComparison.Ordinal)
                ? args.Skip(1).ToArray()
                : args;

            switch (sub)
            {
                case "list":
                case "ls":
                {
                    string filter = GetPositionalQuery(subRest, "--game-path", "-g", "--project", "-p");
                    var availDict = ModDependencyResolver.ScanAvailableMods(cfg.GamePath);
                    string expanded = string.IsNullOrWhiteSpace(filter) ? "" : ModDependencyResolver.ExpandQueryAlias(filter, availDict);
                    var all = availDict.Values
                        .Where(m => string.IsNullOrWhiteSpace(filter) ||
                                    m.UniqueId.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    m.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    (!string.IsNullOrEmpty(expanded) && m.UniqueId.IndexOf(expanded, StringComparison.OrdinalIgnoreCase) >= 0))
                        .OrderBy(m => m.UniqueId, StringComparer.OrdinalIgnoreCase)
                        .Select(m => new
                        {
                            uniqueId = m.UniqueId,
                            name = m.Name,
                            version = m.Version,
                            hasDll = !string.IsNullOrEmpty(m.EntryDll),
                            source = m.Source,
                            directory = m.DirectoryPath
                        })
                        .ToList();
                    PrintJson(new { ok = true, count = all.Count, mods = all });
                    return 0;
                }

                case "add":
                {
                    string target = GetPositionalQuery(subRest, "--project", "-p", "--game-path", "-g", "--github", "--min-version");
                    if (string.IsNullOrWhiteSpace(target))
                    {
                        PrintHelp("deps");
                        return 1;
                    }
                    bool optional = HasFlag(subRest, "--optional");
                    bool noRef = HasFlag(subRest, "--no-ref");
                    string? gh = GetOption(subRest, "--github");
                    string? minVer = GetOption(subRest, "--min-version");

                    var res = ModDependencyResolver.AddDependencyToProject(
                        project,
                        target,
                        cfg.GamePath,
                        isRequired: !optional,
                        referenceDll: !noRef,
                        explicitGitHubRepo: gh,
                        minVersionOverride: minVer);
                    PrintJson(res);
                    return 0;
                }

                case "remove":
                case "rm":
                {
                    string target = GetPositionalQuery(subRest, "--project", "-p", "--game-path", "-g");
                    if (string.IsNullOrWhiteSpace(target))
                    {
                        PrintHelp("deps");
                        return 1;
                    }
                    PrintJson(ModDependencyResolver.RemoveDependencyFromProject(project, target, cfg.GamePath));
                    return 0;
                }

                case "api":
                {
                    int maxLines = GetIntOption(subRest, "--lines", "-n", 260);
                    var pos = GetPositionalList(subRest, "--project", "-p", "--game-path", "-g", "--lines", "-n");
                    if (pos.Count == 0)
                    {
                        PrintHelp("deps");
                        return 1;
                    }
                    string modQuery = pos[0];
                    string? typeFilter = pos.Count > 1 ? string.Join(".", pos.Skip(1)) : null;
                    Console.WriteLine(ModDependencyResolver.InspectModProvidedApi(modQuery, cfg.GamePath, typeFilter, maxLines));
                    return 0;
                }

                case "isolated":
                {
                    var projCfg = ModDependencyResolver.LoadProjectConfig(project);
                    if (HasFlag(subRest, "--off", "off", "false"))
                        projCfg.Isolated = false;
                    else
                        projCfg.Isolated = true;
                    ModDependencyResolver.SaveProjectConfig(project, projCfg);
                    PrintJson(new { ok = true, projectDir = Path.GetFullPath(project), isolatedDefault = projCfg.Isolated });
                    return 0;
                }

                case "resolve":
                case "restore":
                case "status":
                default:
                {
                    bool offline = HasFlag(subRest, "--offline");
                    var resolved = ModDependencyResolver.ResolveProjectDependencies(project, cfg.GamePath, allowGitHubDownload: !offline);
                    PrintJson(new
                    {
                        ok = resolved.MissingRequired.Count == 0,
                        projectDir = resolved.ProjectDir,
                        modUniqueId = resolved.ModUniqueId,
                        isolatedDefault = resolved.IsolatedDefault,
                        resolvedPrerequisites = resolved.ResolvedMods.Select(m => new
                        {
                            uniqueId = m.UniqueId,
                            name = m.Name,
                            version = m.Version,
                            source = m.Source,
                            entryDll = m.EntryDllFullPath
                        }).ToList(),
                        compileReferenceDlls = resolved.CompileReferenceDlls,
                        missingRequired = resolved.MissingRequired,
                        missingOptional = resolved.MissingOptional,
                        notes = resolved.Notes
                    });
                    return resolved.MissingRequired.Count == 0 ? 0 : 1;
                }
            }
        }

        private static int RunNewMod(string[] args)
        {
            string? name = GetOption(args, "--name", "-n");
            string author = GetOption(args, "--author", "-a") ?? "DevAuthor";
            string? outDir = GetOption(args, "--out", "-o");
            string type = GetPositionalQuery(args, "--name", "-n", "--author", "-a", "--out", "-o");

            if (string.IsNullOrWhiteSpace(type) || string.IsNullOrWhiteSpace(name))
            {
                PrintHelp("new");
                return 1;
            }

            string created = ModScaffolder.CreateModProject(type, name!, author, outDir);
            PrintJson(new { ok = true, template = type, projectDir = created });
            return 0;
        }

        private static int RunCheck(string[] args)
        {
            bool asJson = HasFlag(args, "--json");
            string? overrideGame = GetOption(args, "--game-path", "-g");
            string modPath = GetOption(args, "--project", "-p") ?? GetPositionalQuery(args, "--project", "-p", "--game-path", "-g");
            if (string.IsNullOrWhiteSpace(modPath))
                modPath = Directory.GetCurrentDirectory();

            var issues = ModValidator.ValidateModDirectory(modPath, overrideGame);
            if (asJson)
            {
                PrintJson(issues);
                return issues.Any(i => i.Severity == "ERROR") ? 1 : 0;
            }

            int errCount = issues.Count(i => i.Severity == "ERROR");
            int warnCount = issues.Count(i => i.Severity == "WARN");

            if (issues.Count == 0)
            {
                Console.WriteLine($"[PASS] `{modPath}` passed all static & 1.6 semantic checks (0 errors, 0 warnings).");
                return 0;
            }

            foreach (var issue in issues)
                Console.WriteLine($"[{issue.Severity}] {issue.File}: {issue.Message}");

            Console.WriteLine($"\nSummary: {errCount} error(s), {warnCount} warning(s).");
            return errCount > 0 ? 1 : 0;
        }

        private static int RunBuild(string[] args)
        {
            bool deploy = HasFlag(args, "--deploy", "-d");
            bool deployBoth = HasFlag(args, "--both", "--all-mods");
            bool singleTargetOnly = HasFlag(args, "--single-target");
            bool noPublicize = HasFlag(args, "--no-publicize");
            string? explicitModsRoot = GetOption(args, "--mods-path");
            string modPath = GetOption(args, "--project", "-p") ?? GetPositionalQuery(args, "--project", "-p", "--game-path", "-g", "--mods-path");
            if (string.IsNullOrWhiteSpace(modPath))
                modPath = Directory.GetCurrentDirectory();

            var cfg = KbConfig.Load(GetOption(args, "--game-path", "-g"));

            string? targetModsRoot = explicitModsRoot;
            var extraDeployRoots = new List<string>();

            if (deploy)
            {
                string fullModDir = Path.GetFullPath(modPath);
                string mf = Path.Combine(fullModDir, "manifest.json");
                string? uid = File.Exists(mf) ? ModDependencyResolver.ParseManifestFile(mf)?.UniqueId : null;
                string fallbackFolder = Path.GetFileName(fullModDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

                string gameModsDir = Path.Combine(cfg.GamePath, "Mods");
                string isoModsDir = ModDependencyResolver.DefaultIsolatedModsRoot;
                string activeModsDir = LiveGameController.GetActiveModsRoot(cfg.GamePath);

                if (!string.IsNullOrWhiteSpace(explicitModsRoot))
                {
                    targetModsRoot = explicitModsRoot;
                    if (deployBoth)
                    {
                        extraDeployRoots.Add(gameModsDir);
                        extraDeployRoots.Add(isoModsDir);
                    }
                }
                else if (singleTargetOnly)
                {
                    targetModsRoot = activeModsDir;
                }
                else
                {
                    // 智能双端同步：
                    // 1. 始终刷入当前活跃目录 `activeModsDir`（无隔离游戏运行时即真实 `GamePath\Mods`）；
                    // 2. 若传了 `--both`，或另一端目录（真实 `Mods` / `isolated-mods`）已存在该模组目录，自动把另一端也无锁增量同步，
                    //    既免去手写 `Copy-Item` 双边拷 `dll`/`assets`/`i18n`，又不会把纯临时隔离测试模组污染进玩家真实 `Mods\`！
                    targetModsRoot = activeModsDir;

                    bool activeIsIso = !Path.GetFullPath(activeModsDir).TrimEnd('\\', '/')
                        .Equals(Path.GetFullPath(gameModsDir).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

                    if (activeIsIso)
                    {
                        if (deployBoth || (!string.IsNullOrWhiteSpace(uid) && DotNet6ModCompiler.ModsRootContainsMod(gameModsDir, uid!, fallbackFolder)))
                            extraDeployRoots.Add(gameModsDir);
                    }
                    else
                    {
                        if (deployBoth || (!string.IsNullOrWhiteSpace(uid) && DotNet6ModCompiler.ModsRootContainsMod(isoModsDir, uid!, fallbackFolder)))
                            extraDeployRoots.Add(isoModsDir);
                    }
                }
            }

            var res = DotNet6ModCompiler.BuildAndOptionallyDeploy(
                modPath,
                cfg.GamePath,
                deploy,
                targetModsRoot,
                publicize: !noPublicize,
                additionalDeployRoots: extraDeployRoots);
            PrintJson(res);
            return res.Success ? 0 : 1;
        }

        private static int RunShaderCompile(string[] args)
        {
            string? outPath = GetOption(args, "--out", "-o");
            string profile = GetOption(args, "--profile") ?? "OpenGL";
            string? defines = GetOption(args, "--defines");
            bool debug = HasFlag(args, "--debug");
            string target = GetOption(args, "--project", "-p")
                ?? GetPositionalQuery(args, "--out", "-o", "--profile", "--defines", "--project", "-p");

            if (string.IsNullOrWhiteSpace(target))
            {
                PrintHelp("shader");
                return 1;
            }

            if (Directory.Exists(target))
            {
                var (allOk, compiled, errs) = ShaderCompiler.CompileAllInProject(target);
                PrintJson(new
                {
                    ok = allOk,
                    projectDir = Path.GetFullPath(target),
                    compiledCount = compiled.Count,
                    compiledShaders = compiled,
                    errors = errs
                });
                return allOk ? 0 : 1;
            }

            var single = ShaderCompiler.CompileShaderFile(target, outPath, profile, defines, debug);
            PrintJson(single);
            return single.Success ? 0 : 1;
        }

        private static int RunGenGmcm(string[] args)
        {
            string? configFile = GetOption(args, "--config", "-c");
            string modPath = GetOption(args, "--project", "-p") ?? GetPositionalQuery(args, "--project", "-p", "--config", "-c");
            if (string.IsNullOrWhiteSpace(modPath))
                modPath = Directory.GetCurrentDirectory();

            var res = GmcmGenerator.GenerateForProject(modPath, configFile);
            PrintJson(res);
            return 0;
        }

        private static int RunPack(string[] args)
        {
            var cfg = KbConfig.Load(GetOption(args, "--game-path", "-g"));
            string? outZip = GetOption(args, "--out", "--output", "-o");
            bool skipCheck = HasFlag(args, "--skip-check");
            bool keepCjkFolder = HasFlag(args, "--keep-cjk-folder");
            string modPath = GetOption(args, "--project", "-p") ?? GetPositionalQuery(args, "--project", "-p", "--game-path", "-g", "--out", "--output", "-o");
            if (string.IsNullOrWhiteSpace(modPath))
                modPath = Directory.GetCurrentDirectory();

            var res = ModPackager.PackageMod(modPath, cfg.GamePath, outZip, skipCheck, forceAsciiFolder: !keepCjkFolder);
            PrintJson(res);
            return res.Ok ? 0 : 1;
        }

        private static int RunPublish(string[] args)
        {
            string[] valOpts =
            {
                "--project", "-p", "--game-path", "-g",
                "--set-key", "--api-key", "--api-base",
                "--nexus-id", "--file-id", "--zip", "-z", "--version",
                "--file-name", "--name", "--description", "-d",
                "--changelog", "-m", "--changelog-file", "-F",
                "--category", "--game-domain"
            };
            EnsureCommandOptions(
                "publish",
                args,
                valOpts,
                "--key-status", "--clear-key",
                "--no-archive", "--keep-old",
                "--no-update-version", "--new-file",
                "--skip-check", "--dry-run", "--force");

            if (args.Length == 0)
            {
                PrintHelp("publish");
                return 1;
            }

            string? setKey = GetOption(args, "--set-key");
            bool clearKey = HasFlag(args, "--clear-key");
            bool keyStatus = HasFlag(args, "--key-status");

            if (!string.IsNullOrWhiteSpace(setKey))
            {
                KbConfig.SaveNexusApiKey(setKey);
                PrintJson(new
                {
                    ok = true,
                    action = "set_key",
                    keyConfigured = true,
                    keyMask = NexusPublisher.MaskApiKey(setKey),
                    configPath = KbConfig.ConfigFilePath
                });
                return 0;
            }

            if (clearKey)
            {
                KbConfig.SaveNexusApiKey(null);
                PrintJson(new
                {
                    ok = true,
                    action = "clear_key",
                    keyConfigured = false,
                    configPath = KbConfig.ConfigFilePath
                });
                return 0;
            }

            if (keyStatus)
            {
                var (resolvedKey, src) = KbConfig.ResolveNexusApiKey(GetOption(args, "--api-key"));
                PrintJson(new
                {
                    ok = true,
                    keyConfigured = !string.IsNullOrWhiteSpace(resolvedKey),
                    source = src,
                    keyMask = NexusPublisher.MaskApiKey(resolvedKey),
                    configPath = KbConfig.ConfigFilePath
                });
                return 0;
            }

            string? explicitZip = GetOption(args, "--zip", "-z");
            string? explicitProject = GetOption(args, "--project", "-p");
            string positional = GetPositionalQuery(args, valOpts);

            string? zipPath = explicitZip;
            string? optionalModDir = explicitProject;
            if (string.IsNullOrWhiteSpace(zipPath) && !string.IsNullOrWhiteSpace(positional))
            {
                if (positional.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || File.Exists(positional))
                    zipPath = positional;
                else
                    optionalModDir ??= positional;
            }

            if (string.IsNullOrWhiteSpace(zipPath))
            {
                throw new ArgumentException(NexusPublisher.BuildMissingZipErrorMessage(optionalModDir ?? Directory.GetCurrentDirectory()));
            }

            string? changelog = GetOption(args, "--changelog", "-m");
            string? changelogFile = GetOption(args, "--changelog-file", "-F");
            if (!string.IsNullOrWhiteSpace(changelogFile))
            {
                if (!File.Exists(changelogFile!))
                    throw new FileNotFoundException($"Changelog file not found: `{changelogFile}`.");
                changelog = File.ReadAllText(changelogFile!, Encoding.UTF8);
            }
            else if (!string.IsNullOrWhiteSpace(changelog) && changelog!.StartsWith("@", StringComparison.Ordinal) && changelog.Length > 1)
            {
                string atFile = changelog.Substring(1).Trim();
                if (File.Exists(atFile))
                    changelog = File.ReadAllText(atFile, Encoding.UTF8);
            }

            var pubOpts = new NexusPublishOptions
            {
                ZipPath = zipPath!,
                OptionalModDir = optionalModDir,
                ExplicitApiKey = GetOption(args, "--api-key"),
                ApiBaseOverride = GetOption(args, "--api-base"),
                ExplicitNexusModId = GetOption(args, "--nexus-id"),
                ExplicitFileId = GetOption(args, "--file-id"),
                VersionOverride = GetOption(args, "--version"),
                DisplayFileName = GetOption(args, "--file-name", "--name"),
                FileDescription = GetOption(args, "--description", "-d"),
                Changelog = changelog,
                Category = GetOption(args, "--category") ?? "main",
                GameDomain = GetOption(args, "--game-domain") ?? "stardewvalley",
                ArchiveExistingFile = !HasFlag(args, "--no-archive", "--keep-old"),
                UpdateModVersion = !HasFlag(args, "--no-update-version"),
                CreateNewFileChain = HasFlag(args, "--new-file"),
                DryRun = HasFlag(args, "--dry-run"),
                ForceSameVersion = HasFlag(args, "--force")
            };

            var res = NexusPublisher.PublishUpdate(pubOpts);
            PrintJson(res);
            return res.Ok ? 0 : 1;
        }

        private static int RunSprite(string[] args)
        {
            string[] valOpts = { "--game-path", "-g", "--out", "-o", "--preset", "--mode", "-m", "--cell", "-c", "--grid", "--zoom", "-z" };
            EnsureCommandOptions("sprite", args, valOpts, "--no-bbox");

            var cfg = KbConfig.Load(GetOption(args, "--game-path", "-g"));
            string? outPath = GetOption(args, "--out", "-o");
            string? preset = GetOption(args, "--preset", "--mode", "-m");
            string? cellStr = GetOption(args, "--cell", "-c", "--grid");
            string? zoomStr = GetOption(args, "--zoom", "-z");
            bool noBbox = HasFlag(args, "--no-bbox");
            string target = GetPositionalQuery(args, valOpts);

            if (string.IsNullOrWhiteSpace(target))
            {
                PrintHelp("sprite");
                return 1;
            }

            (int W, int H)? cell = null;
            if (!string.IsNullOrWhiteSpace(cellStr))
            {
                var p = cellStr!.ToLowerInvariant().Split(new[] { 'x', ',' }, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length == 2 && int.TryParse(p[0], out int cw) && int.TryParse(p[1], out int ch))
                    cell = (cw, ch);
            }

            int? zoom = int.TryParse(zoomStr, out int zv) && zv > 0 ? zv : (int?)null;
            PrintJson(SpriteSheetInspector.InspectAndRenderSpriteSheet(target, cfg.GamePath, outPath, preset, cell, zoom, !noBbox));
            return 0;
        }

        #endregion

        #region Offline & Live Map / Tilesheet Toolchain Commands

        private static int RunTilesheet(string[] args)
        {
            var cfg = KbConfig.Load(GetOption(args, "--game-path", "-g"));
            string? outPath = GetOption(args, "--out", "-o");
            bool grid = HasFlag(args, "--grid");
            int tileSize = GetIntOption(args, "--tile-size", "-s", 16);
            string? zoomStr = GetOption(args, "--zoom", "-z");
            int? zoom = int.TryParse(zoomStr, out int zv) && zv > 0 ? zv : (int?)null;
            string sheet = GetPositionalQuery(args, "--game-path", "-g", "--out", "-o", "--tile-size", "-s", "--zoom", "-z");

            if (string.IsNullOrWhiteSpace(sheet) || string.IsNullOrWhiteSpace(outPath))
            {
                PrintHelp("tilesheet");
                return 1;
            }

            PrintJson(MapInspectorAndRenderer.ExportTilesheetPng(sheet, cfg.GamePath, outPath!, grid, tileSize, zoom));
            return 0;
        }

        private static int RunMapInspect(string[] args)
        {
            var cfg = KbConfig.Load(GetOption(args, "--game-path", "-g"));
            string? rectStr = GetOption(args, "--rect", "-r");
            string? layer = GetOption(args, "--layer", "-l");
            bool full = HasFlag(args, "--full");
            string mapName = GetPositionalQuery(args, "--game-path", "-g", "--rect", "-r", "--layer", "-l");

            if (string.IsNullOrWhiteSpace(mapName))
            {
                PrintHelp("map-inspect");
                return 1;
            }

            (int X, int Y, int W, int H)? rect = ParseRect4(rectStr);
            PrintJson(MapInspectorAndRenderer.InspectMap(mapName, cfg.GamePath, rect, layer, includeFullMapMeta: full));
            return 0;
        }

        private static int RunMapRender(string[] args)
        {
            string[] valOpts = { "--game-path", "-g", "--out", "-o", "--season", "-s", "--zoom", "-z", "--cp", "--target", "-t", "--crop", "--rect", "-r" };
            EnsureCommandOptions("map-render", args, valOpts, "--debug-overlay", "--debug", "--show-paths", "--auto-crop");

            var cfg = KbConfig.Load(GetOption(args, "--game-path", "-g"));
            string? outPath = GetOption(args, "--out", "-o");
            string? season = GetOption(args, "--season", "-s");
            string? cpMod = GetOption(args, "--cp");
            string? targetOpt = GetOption(args, "--target", "-t");
            string? cropStr = GetOption(args, "--crop", "--rect", "-r");
            bool autoCrop = HasFlag(args, "--auto-crop") || string.Equals(cropStr, "auto", StringComparison.OrdinalIgnoreCase);
            bool debugOverlay = HasFlag(args, "--debug-overlay", "--debug");
            bool showPaths = HasFlag(args, "--show-paths");
            int zoom = GetIntOption(args, "--zoom", "-z", defaultValue: (debugOverlay || autoCrop || cropStr != null) ? 2 : 1);
            string mapTarget = !string.IsNullOrWhiteSpace(targetOpt)
                ? targetOpt!
                : GetPositionalQuery(args, valOpts);

            if (string.IsNullOrWhiteSpace(mapTarget) || string.IsNullOrWhiteSpace(outPath))
            {
                PrintHelp("map-render");
                return 1;
            }

            var cropRect = (!string.IsNullOrWhiteSpace(cropStr) && !autoCrop) ? ParseRect4(cropStr) : null;
            PrintJson(MapInspectorAndRenderer.RenderMapToPng(
                mapTarget,
                cfg.GamePath,
                outPath!,
                season,
                debugOverlay,
                zoom,
                showPaths,
                cpModOrJson: cpMod,
                cropRect: cropRect,
                autoCropPatched: autoCrop));
            return 0;
        }

        private static int RunMapPrefab(string[] args)
        {
            PrintJson(new
            {
                ok = true,
                builtinPrefabs = MapPrefabAndAutotile.ListBuiltinPrefabCatalog()
            });
            return 0;
        }

        private static int RunMapExtract(string[] args)
        {
            var cfg = KbConfig.Load(GetOption(args, "--game-path", "-g"));
            string? rectStr = GetOption(args, "--rect", "-r");
            string? outPath = GetOption(args, "--out", "-o");
            string? name = GetOption(args, "--name", "-n");
            bool includeBack = HasFlag(args, "--include-back");
            string mapTarget = GetPositionalQuery(args, "--game-path", "-g", "--rect", "-r", "--out", "-o", "--name", "-n");

            var rect = ParseRect4(rectStr);
            if (string.IsNullOrWhiteSpace(mapTarget) || !rect.HasValue || string.IsNullOrWhiteSpace(outPath))
            {
                PrintHelp("map-prefab");
                return 1;
            }

            var r = rect.Value;
            var prefab = MapPrefabAndAutotile.ExtractPrefabFromMap(mapTarget, cfg.GamePath, r.X, r.Y, r.W, r.H, includeBack, name);
            string fullOut = Path.GetFullPath(outPath!);
            Directory.CreateDirectory(Path.GetDirectoryName(fullOut)!);
            File.WriteAllText(fullOut, JsonSerializer.Serialize(prefab, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }), new UTF8Encoding(false));

            PrintJson(new
            {
                ok = true,
                outputPrefab = fullOut,
                name = prefab.Name,
                size = $"{prefab.Width}x{prefab.Height}",
                includesBack = prefab.IncludesBackLayer,
                layers = prefab.Layers.ToDictionary(k => k.Key, v => v.Value.Count)
            });
            return 0;
        }

        private static int RunMapStamp(string[] args)
        {
            var cfg = KbConfig.Load(GetOption(args, "--game-path", "-g"));
            string? prefab = GetOption(args, "--prefab", "-p");
            string? atStr = GetOption(args, "--at");
            bool clearFirst = HasFlag(args, "--clear");
            bool? overrideBack = HasFlag(args, "--include-back") ? true : (HasFlag(args, "--no-back") ? false : (bool?)null);
            string targetTmx = GetPositionalQuery(args, "--game-path", "-g", "--prefab", "-p", "--at");

            var pt = ParsePoint2(atStr);
            if (string.IsNullOrWhiteSpace(targetTmx) || string.IsNullOrWhiteSpace(prefab) || !pt.HasValue)
            {
                PrintHelp("map-prefab");
                return 1;
            }

            PrintJson(MapPrefabAndAutotile.StampPrefabOntoMap(targetTmx, prefab!, cfg.GamePath, pt.Value.X, pt.Value.Y, overrideBack, clearFirst));
            return 0;
        }

        private static int RunMapAutotile(string[] args)
        {
            var cfg = KbConfig.Load(GetOption(args, "--game-path", "-g"));
            string? spec = GetOption(args, "--spec", "-s");
            string? outTmx = GetOption(args, "--out", "-o");
            string? theme = GetOption(args, "--theme", "-t");

            if (string.IsNullOrWhiteSpace(spec))
                spec = GetPositionalQuery(args, "--game-path", "-g", "--out", "-o", "--theme", "-t");

            if (string.IsNullOrWhiteSpace(spec) || string.IsNullOrWhiteSpace(outTmx))
            {
                PrintHelp("map-autotile");
                return 1;
            }

            PrintJson(MapPrefabAndAutotile.GenerateAutotiledTmx(spec!, outTmx!, cfg.GamePath, theme));
            return 0;
        }

        private static int RunMapCheck(string[] args)
        {
            var cfg = KbConfig.Load(GetOption(args, "--game-path", "-g"));
            string? entryStr = GetOption(args, "--entry", "-e");
            bool asJson = HasFlag(args, "--json");
            string target = GetPositionalQuery(args, "--game-path", "-g", "--entry", "-e");
            if (string.IsNullOrWhiteSpace(target))
                target = Directory.GetCurrentDirectory();

            var entryPt = ParsePoint2(entryStr);
            var reports = TmxMapChecker.CheckTarget(target, cfg.GamePath, entryPt);
            bool anyError = reports.Any(r => !r.Ok);

            if (asJson)
            {
                PrintJson(reports);
                return anyError ? 1 : 0;
            }

            foreach (var r in reports)
            {
                Console.WriteLine($"=== Map Check: {r.MapFile} ({r.Width}x{r.Height}) ===");
                Console.WriteLine($"Walkability : {r.ReachableWalkableTiles}/{r.TotalWalkableTiles} walkable tiles reachable from seeds [{string.Join("; ", r.EntrySeeds)}]");
                if (r.DisconnectedIslands.Count > 0)
                {
                    Console.WriteLine($"Islands     : {r.DisconnectedIslands.Count} disconnected walkable pocket(s):");
                    foreach (var isl in r.DisconnectedIslands.OrderByDescending(i => i.TileCount).Take(5))
                    {
                        string blk = isl.AdjacentBlockers.Count > 0 ? $" | blockers: {string.Join(", ", isl.AdjacentBlockers.Take(3))}" : "";
                        Console.WriteLine($"  - {isl.TileCount} tile(s) around ({isl.SampleTile}) [{isl.BoundingBox}]{blk}");
                    }
                }
                if (r.Issues.Count == 0)
                {
                    Console.WriteLine("[PASS] 0 errors, 0 warnings.");
                }
                else
                {
                    foreach (var iss in r.Issues)
                        Console.WriteLine($"[{iss.Severity}] {iss.File}: {iss.Message}");
                }
                Console.WriteLine();
            }

            return anyError ? 1 : 0;
        }

        private static int RunMapFindSpace(string[] args)
        {
            string? sizeStr = GetOption(args, "--size", "-s") ?? "4x4";
            string? nearStr = GetOption(args, "--near");
            int limit = GetIntOption(args, "--limit", "-n", 10);
            string loc = GetPositionalQuery(args, "--size", "-s", "--near", "--limit", "-n");

            int w = 4, h = 4;
            var szParts = sizeStr!.ToLowerInvariant().Split(new[] { 'x', ',' }, StringSplitOptions.RemoveEmptyEntries);
            if (szParts.Length == 2 && int.TryParse(szParts[0], out int pw) && int.TryParse(szParts[1], out int ph))
            {
                w = pw;
                h = ph;
            }

            var nearPt = ParsePoint2(nearStr);
            Console.WriteLine(BridgeClient.SendRequired(new
            {
                action = "map_find_space",
                location = string.IsNullOrWhiteSpace(loc) ? null : loc,
                width = w,
                height = h,
                nearX = nearPt?.X,
                nearY = nearPt?.Y,
                limit
            }));
            return 0;
        }

        #endregion

        #region Live In-Game Automated Testing Commands

        private static int RunLiveStatus()
        {
            Console.WriteLine(LiveGameController.GetLiveStatusJson());
            return 0;
        }

        private static int RunSaves()
        {
            PrintJson(LiveGameController.ListLocalSaves());
            return 0;
        }

        private static int RunStart(string[] args)
        {
            EnsureCommandOptions(
                "start",
                args,
                new[] { "--game-path", "-g", "--save", "-s", "--project", "-p", "--mods-path", "--extra-mods", "--with-mods", "--timeout", "-t", "--idle-timeout", "--window-mode", "--vsync", "--size" },
                "--isolated", "--test-world", "--new-test-save", "--reset-test-world", "--background", "--no-window", "--headless", "--visible",
                "--no-console", "--hide-console", "--show-console", "--no-focus", "--hold", "--maximize");

            var cfg = KbConfig.Load(GetOption(args, "--game-path", "-g"));
            string? save = GetOption(args, "--save", "-s");
            string? project = GetOption(args, "--project", "-p");
            string? modsPath = GetOption(args, "--mods-path");
            string? withModsRaw = GetOption(args, "--extra-mods", "--with-mods");
            string? idleStr = GetOption(args, "--idle-timeout");
            string? windowMode = ParseAndValidateWindowModeOption(GetOption(args, "--window-mode"));
            bool? vsync = ParseOptionalBoolSwitch(GetOption(args, "--vsync"), "--vsync");
            var sizePt = ParseDimensionPairOption(GetOption(args, "--size"), "--size");
            bool maximize = HasFlag(args, "--maximize");
            bool isolated = HasFlag(args, "--isolated");
            bool testWorld = HasFlag(args, "--test-world", "--new-test-save");
            bool resetTestWorld = HasFlag(args, "--reset-test-world");
            bool background = HasFlag(args, "--background", "--no-window", "--headless") && !HasFlag(args, "--visible");
            bool hideConsole = HasFlag(args, "--no-console", "--hide-console") && !HasFlag(args, "--show-console");
            bool noFocus = HasFlag(args, "--no-focus");
            bool hold = HasFlag(args, "--hold");
            int? idleTimeoutMin = int.TryParse(idleStr, out int imv) && imv >= 0 ? imv : (int?)null;
            var extraMods = ParseCsvList(withModsRaw);
            int defaultTimeout = (extraMods.Count > 0 || !isolated) ? 240 : 90;
            int timeout = GetIntOption(args, "--timeout", "-t", defaultValue: defaultTimeout);

            string json = LiveGameController.StartGameAndWait(
                cfg.GamePath,
                save,
                testWorld || resetTestWorld,
                timeout,
                isolated: isolated,
                customModsPath: modsPath,
                projectDir: project,
                extraWithMods: extraMods,
                resetTestWorld: resetTestWorld,
                background: background,
                noFocus: noFocus,
                hideConsole: hideConsole,
                hold: hold,
                idleTimeoutMinutes: idleTimeoutMin,
                windowMode: windowMode,
                maximize: maximize,
                vsync: vsync,
                windowWidth: sizePt?.X,
                windowHeight: sizePt?.Y);
            LiveGameController.PrintAndHoldIfRequested(json, hold);
            return 0;
        }

        private static int RunWindowControl(string[] args)
        {
            string[] valOpts = { "--mode", "-m", "--window-mode", "--vsync", "--size" };
            EnsureCommandOptions(
                "window",
                args,
                valOpts,
                "--show", "--visible", "--background", "--hide", "--no-window",
                "--no-console", "--hide-console", "--show-console", "--focus", "--no-focus", "--maximize");

            string? visibility = null;
            if (HasFlag(args, "--background", "--hide", "--no-window"))
                visibility = "background";
            else if (HasFlag(args, "--show", "--visible"))
                visibility = "show";

            string? rawModeOpt = GetOption(args, "--mode", "-m", "--window-mode");
            string? windowMode = null;
            if (!string.IsNullOrWhiteSpace(rawModeOpt))
            {
                string norm = rawModeOpt!.Trim().ToLowerInvariant();
                if (norm == "background" || norm == "hide" || norm == "show" || norm == "visible")
                    visibility ??= norm;
                else
                    windowMode = ParseAndValidateWindowModeOption(norm);
            }

            bool maximize = HasFlag(args, "--maximize");
            bool? vsync = ParseOptionalBoolSwitch(GetOption(args, "--vsync"), "--vsync");
            var sizePt = ParseDimensionPairOption(GetOption(args, "--size"), "--size");

            bool? hideConsole = null;
            if (HasFlag(args, "--no-console", "--hide-console"))
                hideConsole = true;
            else if (HasFlag(args, "--show-console"))
                hideConsole = false;

            bool focus = HasFlag(args, "--focus") && !HasFlag(args, "--no-focus");

            Console.WriteLine(BridgeClient.SendRequired(new
            {
                action = "window_control",
                visibility,
                windowMode,
                maximize,
                vsync,
                width = sizePt?.X,
                height = sizePt?.Y,
                hideConsole,
                focus
            }));
            return 0;
        }

        private static string? ParseAndValidateWindowModeOption(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            string norm = raw!.Trim().ToLowerInvariant();
            return norm switch
            {
                "windowed" or "window" => "windowed",
                "borderless" or "windowed_borderless" or "windowed-borderless" => "borderless",
                "fullscreen" or "exclusive" => "fullscreen",
                _ => throw new ArgumentException($"Invalid window mode `{raw}` (expected `windowed`, `borderless`, or `fullscreen`).")
            };
        }

        private static bool? ParseOptionalBoolSwitch(string? raw, string optName)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            string norm = raw!.Trim().ToLowerInvariant();
            return norm switch
            {
                "on" or "true" or "1" or "yes" or "enable" or "enabled" => true,
                "off" or "false" or "0" or "no" or "disable" or "disabled" => false,
                _ => throw new ArgumentException($"Invalid `{optName} {raw}` value (expected `on` or `off`).")
            };
        }

        private static (int X, int Y)? ParseDimensionPairOption(string? raw, string optName)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            string[] parts = raw!.Trim().Split(new[] { 'x', 'X', ',' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 &&
                int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int w) &&
                int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int h) &&
                w > 0 && h > 0)
            {
                return (w, h);
            }
            throw new ArgumentException($"Invalid `{optName} {raw}` (expected `<Width>x<Height>`, e.g. `1920x1080` or `2560x1440`).");
        }

        private static int RunRestart(string[] args)
        {
            EnsureCommandOptions(
                "restart",
                args,
                new[] { "--game-path", "-g", "--project", "-p", "--save", "-s", "--mods-path", "--extra-mods", "--with-mods", "--timeout", "-t", "--idle-timeout", "--window-mode", "--vsync", "--size" },
                "--isolated", "--full-mods", "--test-world", "--new-test-save", "--reset-test-world", "--cold", "--force",
                "--same-desktop", "--keep-window", "--visible", "--focus", "--no-focus", "--background", "--no-window", "--headless",
                "--no-console", "--hide-console", "--show-console", "--hold", "--maximize");

            var cfg = KbConfig.Load(GetOption(args, "--game-path", "-g"));
            string? project = GetOption(args, "--project", "-p");
            string? save = GetOption(args, "--save", "-s");
            string? modsPath = GetOption(args, "--mods-path");
            string? withModsRaw = GetOption(args, "--extra-mods", "--with-mods");
            string? idleStr = GetOption(args, "--idle-timeout");
            string? windowMode = ParseAndValidateWindowModeOption(GetOption(args, "--window-mode"));
            bool? vsync = ParseOptionalBoolSwitch(GetOption(args, "--vsync"), "--vsync");
            var sizePt = ParseDimensionPairOption(GetOption(args, "--size"), "--size");
            bool maximize = HasFlag(args, "--maximize");
            bool isolated = HasFlag(args, "--isolated");
            bool fullMods = HasFlag(args, "--full-mods");
            bool testWorld = HasFlag(args, "--test-world", "--new-test-save");
            bool resetTestWorld = HasFlag(args, "--reset-test-world");
            bool cold = HasFlag(args, "--cold");
            bool force = HasFlag(args, "--force");
            bool hold = HasFlag(args, "--hold");
            bool sameDesktop = HasFlag(args, "--same-desktop", "--keep-window", "--visible");
            bool noFocus = !HasFlag(args, "--focus");
            bool? bgOverride = HasFlag(args, "--background", "--no-window", "--headless")
                ? true
                : (sameDesktop ? false : (bool?)null);
            bool? hideConsoleOverride = HasFlag(args, "--no-console", "--hide-console")
                ? true
                : (HasFlag(args, "--show-console") ? false : (bool?)null);
            int? idleTimeoutMin = int.TryParse(idleStr, out int imv) && imv >= 0 ? imv : (int?)null;
            var extraMods = ParseCsvList(withModsRaw);
            int defaultTimeout = (extraMods.Count > 0 || fullMods) ? 240 : 90;
            int timeout = GetIntOption(args, "--timeout", "-t", defaultValue: defaultTimeout);

            string json = LiveGameController.RestartOrReloadProject(
                project,
                cfg.GamePath,
                save,
                testWorld || resetTestWorld,
                cold,
                force,
                timeout,
                isolated: isolated,
                forceFullMods: fullMods,
                customModsPath: modsPath,
                extraWithMods: extraMods,
                resetTestWorld: resetTestWorld,
                backgroundOverride: bgOverride,
                sameDesktopExplicit: sameDesktop,
                noFocus: noFocus,
                hideConsoleOverride: hideConsoleOverride,
                hold: hold,
                idleTimeoutMinutes: idleTimeoutMin,
                windowMode: windowMode,
                maximize: maximize,
                vsync: vsync,
                windowWidth: sizePt?.X,
                windowHeight: sizePt?.Y);
            LiveGameController.PrintAndHoldIfRequested(json, hold);
            return 0;
        }

        private static int RunReload(string[] args)
        {
            string[] valOpts = { "--game-path", "-g", "--project", "-p", "--id", "--assets", "-a", "--tier", "--out", "-o" };
            EnsureCommandOptions("reload", args, valOpts, "--reload-map", "--full-reload", "--force", "--dry-run");

            var cfg = KbConfig.Load(GetOption(args, "--game-path", "-g"));
            string? project = GetOption(args, "--project", "-p");
            if (string.IsNullOrWhiteSpace(project))
            {
                string pos = GetPositionalQuery(args, valOpts);
                if (!string.IsNullOrWhiteSpace(pos) && Directory.Exists(pos))
                    project = pos;
            }

            string? id = GetOption(args, "--id");
            string? assetsRaw = GetOption(args, "--assets", "-a");
            string? dryOutPatch = GetOption(args, "--out", "-o");
            bool reloadMap = HasFlag(args, "--reload-map");
            bool fullReload = HasFlag(args, "--full-reload");
            bool force = HasFlag(args, "--force");
            bool dryRun = HasFlag(args, "--dry-run");
            string requestedTier = fullReload ? "remount" : (GetOption(args, "--tier") ?? "auto").Trim().ToLowerInvariant();

            if (requestedTier != "auto" && requestedTier != "patch" && requestedTier != "remount")
            {
                throw new ArgumentException($"Invalid `--tier {requestedTier}` (expected `auto`, `patch`, or `remount`).");
            }

            string[] assets = ParseCsvList(assetsRaw).ToArray();

            if (!string.IsNullOrWhiteSpace(project))
            {
                string fullModDir = Path.GetFullPath(project!);
                string manifestPath = Path.Combine(fullModDir, "manifest.json");
                if (!File.Exists(manifestPath))
                    throw new FileNotFoundException($"manifest.json not found in `{fullModDir}`.");

                var manifestInfo = ModDependencyResolver.ParseManifestFile(manifestPath);
                string? entryDll = manifestInfo?.EntryDll;
                if (string.IsNullOrWhiteSpace(id))
                    id = manifestInfo?.UniqueId;

                // 分支 A：Content Patcher 内容包（无 EntryDll）——沿用 CP 热重载管线
                if (string.IsNullOrWhiteSpace(entryDll))
                {
                    var issues = ModValidator.ValidateModDirectory(fullModDir, cfg.GamePath);
                    if (issues.Any(i => i.Severity == "ERROR"))
                    {
                        PrintJson(new { ok = false, stage = "static_check", errors = issues });
                        return 1;
                    }

                    string activeModsRoot = LiveGameController.GetActiveModsRoot(cfg.GamePath);
                    var res = DotNet6ModCompiler.BuildAndOptionallyDeploy(fullModDir, cfg.GamePath, deploy: true, targetModsRootOverride: activeModsRoot);
                    if (string.IsNullOrWhiteSpace(id))
                        id = res.UniqueId;

                    Console.WriteLine(BridgeClient.SendRequired(new
                    {
                        action = "reload_assets",
                        uniqueId = id,
                        assets,
                        reloadMap
                    }));
                    return 0;
                }

                // 分支 B：C# SMAPI 模组 —— 双层零重启 C# + `.fx` 着色器 + 资源热更新管线！
                return RunCSharpModHotReload(cfg, fullModDir, id!, entryDll!, requestedTier, force, dryRun, dryOutPatch, assets, reloadMap);
            }

            Console.WriteLine(BridgeClient.SendRequired(new
            {
                action = "reload_assets",
                uniqueId = id,
                assets,
                reloadMap
            }));
            return 0;
        }

        private static int RunCSharpModHotReload(
            KbConfig cfg,
            string fullModDir,
            string uniqueId,
            string entryDll,
            string requestedTier,
            bool force,
            bool dryRun,
            string? dryOutPatch,
            string[] assets,
            bool reloadMap)
        {
            var totalSw = Stopwatch.StartNew();

            bool loaded = false;
            string? activeAsmName = null;
            string? activeMvid = null;
            string? loadedModDir = null;
            bool hasProvidedApi = false;
            int generation = 1;
            var dependentMods = new List<string>();

            if (dryRun)
            {
                var (latestAsm, latestMvid) = CSharpHotReloadCompiler.TryGetLatestBaselineInfo(uniqueId);
                activeAsmName = latestAsm ?? Path.GetFileNameWithoutExtension(entryDll);
                activeMvid = latestMvid;
                loadedModDir = fullModDir;
                loaded = true;
            }
            else
            {
                // 1. 先探测游戏内目标模组的当前活跃程序集 MVID、代数与依赖情况
                string probeRaw = BridgeClient.SendJsonAllowingLogicalFailure(new
                {
                    action = "hot_reload_probe",
                    uniqueId
                }, out bool probeOk, connectTimeoutMs: 4000);

                if (!probeOk)
                {
                    Console.WriteLine(probeRaw);
                    return 1;
                }

                using (var probeDoc = JsonDocument.Parse(probeRaw))
                {
                    var root = probeDoc.RootElement;
                    loaded = root.TryGetProperty("loaded", out var ldEl) && ldEl.ValueKind == JsonValueKind.True;
                    if (root.TryGetProperty("activeAssemblyName", out var anEl) && anEl.ValueKind == JsonValueKind.String)
                        activeAsmName = anEl.GetString();
                    if (root.TryGetProperty("activeModuleVersionId", out var mvEl) && mvEl.ValueKind == JsonValueKind.String)
                        activeMvid = mvEl.GetString();
                    if (root.TryGetProperty("directoryPath", out var dpEl) && dpEl.ValueKind == JsonValueKind.String)
                        loadedModDir = dpEl.GetString();
                    if (root.TryGetProperty("hasProvidedApi", out var apiEl) && apiEl.ValueKind == JsonValueKind.True)
                        hasProvidedApi = true;
                    if (root.TryGetProperty("generation", out var genEl) && genEl.TryGetInt32(out int gVal))
                        generation = gVal;
                    if (root.TryGetProperty("dependentMods", out var depEl) && depEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in depEl.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                                dependentMods.Add(item.GetString()!);
                        }
                    }
                }
            }

            if (!loaded)
            {
                PrintJson(new
                {
                    ok = false,
                    stage = "probe",
                    uniqueId,
                    error = $"Mod `{uniqueId}` is not currently loaded in the running SMAPI session. Run `sdv-dev restart --project \"{fullModDir}\"` once to mount it."
                });
                return 1;
            }

            // 2. 在触碰运行中游戏前，完成 `.fx` 编译、全量 C# 编译、Harmony 补丁验签、静态检查与 Tier-1/Tier-2 判定
            string activeModsRoot = LiveGameController.GetActiveModsRoot(cfg.GamePath);
            var compileRes = CSharpHotReloadCompiler.CompileHotReloadPayload(
                fullModDir,
                cfg.GamePath,
                activeModsRoot,
                activeAsmName,
                activeMvid,
                loadedModDir,
                requestedTier,
                generation);

            if (!compileRes.Success)
            {
                PrintJson(new
                {
                    ok = false,
                    stage = compileRes.Stage,
                    uniqueId,
                    error = compileRes.ErrorMessage,
                    issues = compileRes.ValidationIssues.Count > 0 ? compileRes.ValidationIssues : null
                });
                return 1;
            }

            var notices = new List<string>();
            if (compileRes.SelectedTier == "remount" && hasProvidedApi && dependentMods.Count > 0)
            {
                string depList = string.Join(", ", dependentMods);
                if (!force && requestedTier == "auto")
                {
                    notices.Add($"Mod `{uniqueId}` exposes `GetApi()` used by loaded dependent mod(s) [{depList}]; if a dependent mod cached an older API reference at GameLaunched, run `sdv-dev restart` to refresh both mods.");
                }
            }

            if (dryRun)
            {
                if (!string.IsNullOrWhiteSpace(dryOutPatch) && compileRes.PatchAssemblyBytes != null && compileRes.PatchAssemblyBytes.Length > 0)
                {
                    File.WriteAllBytes(Path.GetFullPath(dryOutPatch!), compileRes.PatchAssemblyBytes);
                }
                totalSw.Stop();
                PrintJson(new
                {
                    ok = true,
                    dryRun = true,
                    uniqueId,
                    baselineModuleVersionId = activeMvid,
                    newModuleVersionId = compileRes.NewModuleVersionId,
                    tier = compileRes.SelectedTier,
                    mode = compileRes.SelectedTier == "patch" ? "hot_patch_methods" : "hot_remount_instance",
                    tierReason = compileRes.TierReason,
                    patchAssemblyBytes = compileRes.PatchAssemblyBytes?.Length ?? 0,
                    patchedMethods = compileRes.PatchMethods,
                    addedHelpers = compileRes.AddedHelperMethodNames,
                    compiledShaders = compileRes.CompiledShaders,
                    totalElapsedMs = Math.Round(totalSw.Elapsed.TotalMilliseconds, 1)
                });
                return 0;
            }

            // 3. 先将最新的非二进制资产（`.mgfxo`、`assets/`、`i18n/`、`manifest.json`）同步到活跃 Mods 目录，以便 Bridge 立即热读新着色器与新翻译
            string fallbackFolder = uniqueId;
            string deployedModDir = DotNet6ModCompiler.DeployAssetsOnlyToModsRoot(fullModDir, activeModsRoot, fallbackFolder);
            string realModsDir = Path.Combine(cfg.GamePath, "Mods");
            if (!Path.GetFullPath(activeModsRoot).TrimEnd('\\', '/').Equals(Path.GetFullPath(realModsDir).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase) &&
                DotNet6ModCompiler.ModsRootContainsMod(realModsDir, uniqueId, fallbackFolder))
            {
                DotNet6ModCompiler.DeployAssetsOnlyToModsRoot(fullModDir, realModsDir, fallbackFolder);
            }

            // 4. 向游戏主线程发送 Tier-1 原地方法补丁或 Tier-2 可回收 ALC 实例重挂载指令
            string bridgeResp;
            bool bridgeOk;
            if (compileRes.SelectedTier == "patch")
            {
                bridgeResp = BridgeClient.SendJsonAllowingLogicalFailure(new
                {
                    action = "hot_reload_csharp",
                    tier = "patch",
                    uniqueId,
                    generation,
                    patchAssemblyBase64 = compileRes.PatchAssemblyBytes != null ? Convert.ToBase64String(compileRes.PatchAssemblyBytes) : null,
                    patches = compileRes.PatchMethods,
                    compiledShaders = compileRes.CompiledShaders.Count > 0 ? compileRes.CompiledShaders : null,
                    assets,
                    reloadMap
                }, out bridgeOk, connectTimeoutMs: 5000);
            }
            else
            {
                bridgeResp = BridgeClient.SendJsonAllowingLogicalFailure(new
                {
                    action = "hot_reload_csharp",
                    tier = "remount",
                    uniqueId,
                    generation,
                    fullAssemblyBase64 = compileRes.FullAssemblyBytes != null ? Convert.ToBase64String(compileRes.FullAssemblyBytes) : null,
                    fullPdbBase64 = compileRes.FullPdbBytes != null ? Convert.ToBase64String(compileRes.FullPdbBytes) : null,
                    compiledShaders = compileRes.CompiledShaders.Count > 0 ? compileRes.CompiledShaders : null,
                    assets,
                    reloadMap
                }, out bridgeOk, connectTimeoutMs: 5000);
            }

            if (!bridgeOk)
            {
                Console.WriteLine(bridgeResp);
                return 1;
            }

            // 5. 热更生效后：无锁同步更新工程目录与活跃 Mods 目录上的磁盘 DLL（供后续 `sdv-dev eval` 与下次冷启动直接读取最新签名）
            if (compileRes.FullAssemblyBytes != null)
            {
                SyncCompiledBinariesLockSafe(fullModDir, deployedModDir, entryDll, compileRes.FullAssemblyBytes, compileRes.FullPdbBytes);

                // 关键基线不变量：仅当发生 Tier-2 全实例重挂载（内存活跃程序集切换到了新 MVID）时才提交新基线！
                // Tier-1 热补丁期间内存基座程序集的 MVID 不变，保留原 MVID 基线可支持无限轮连续修改与随时改回原代码！
                if (compileRes.SelectedTier == "remount" && compileRes.PendingNewBaseline != null)
                {
                    CSharpHotReloadCompiler.CommitBaselineSnapshot(compileRes.PendingNewBaseline, compileRes.FullAssemblyBytes);
                }
            }

            List<string>? reboundWrappers = null;
            try
            {
                using var bDoc = JsonDocument.Parse(bridgeResp);
                if (bDoc.RootElement.TryGetProperty("reboundShaderWrappers", out var rwEl) && rwEl.ValueKind == JsonValueKind.Array)
                {
                    reboundWrappers = rwEl.EnumerateArray()
                        .Where(x => x.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(x.GetString()))
                        .Select(x => x.GetString()!)
                        .ToList();
                }
            }
            catch { }

            totalSw.Stop();
            PrintJson(new
            {
                ok = true,
                uniqueId,
                tier = compileRes.SelectedTier,
                mode = compileRes.SelectedTier == "patch" ? "hot_patch_methods" : "hot_remount_instance",
                tierReason = compileRes.TierReason,
                totalElapsedMs = Math.Round(totalSw.Elapsed.TotalMilliseconds, 1),
                addedHelpers = compileRes.AddedHelperMethodNames.Count > 0 ? compileRes.AddedHelperMethodNames : null,
                compiledShaders = compileRes.CompiledShaders.Count > 0 ? compileRes.CompiledShaders : null,
                reboundShaderWrappers = reboundWrappers ?? new List<string>(),
                notices = notices.Count > 0 ? notices : null,
                bridge = JsonSerializer.Deserialize<object>(bridgeResp)
            });
            return 0;
        }

        private static void SyncCompiledBinariesLockSafe(
            string fullModDir,
            string deployedModDir,
            string entryDll,
            byte[] peBytes,
            byte[]? pdbBytes)
        {
            foreach (var targetDir in new[] { fullModDir, deployedModDir }.Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    string dstDll = Path.Combine(targetDir, entryDll);
                    string tmpDll = dstDll + ".hotswap.tmp";
                    string hotSidecar = dstDll + ".hotreload_latest";
                    File.WriteAllBytes(tmpDll, peBytes);
                    DotNet6ModCompiler.MoveFileLockTolerant(tmpDll, dstDll, out _, out bool blockedDll);
                    if (blockedDll)
                    {
                        try { File.Copy(tmpDll, hotSidecar, overwrite: true); } catch { }
                    }
                    else
                    {
                        try { if (File.Exists(hotSidecar)) File.Delete(hotSidecar); } catch { }
                    }
                    try { if (File.Exists(tmpDll)) File.Delete(tmpDll); } catch { }

                    if (pdbBytes != null && pdbBytes.Length > 0)
                    {
                        string dstPdb = Path.ChangeExtension(dstDll, ".pdb");
                        string tmpPdb = dstPdb + ".hotswap.tmp";
                        File.WriteAllBytes(tmpPdb, pdbBytes);
                        DotNet6ModCompiler.MoveFileLockTolerant(tmpPdb, dstPdb, out _, out _);
                        try { if (File.Exists(tmpPdb)) File.Delete(tmpPdb); } catch { }
                    }
                }
                catch { }
            }
        }

        private static int RunReloadAssets(string[] args)
        {
            var cfg = KbConfig.Load(GetOption(args, "--game-path", "-g"));
            string? project = GetOption(args, "--project", "-p", "--deploy");
            string? id = GetOption(args, "--id");
            string? assetsRaw = GetOption(args, "--assets", "-a");
            bool reloadMap = !HasFlag(args, "--no-reload-map");

            string? deployedDir = null;
            List<string> compiledShaders = new List<string>();
            if (!string.IsNullOrWhiteSpace(project))
            {
                string fullProj = Path.GetFullPath(project!);
                // 先自动编译全部 `.fx -> .mgfxo`，再执行静态检查与精准目录部署（自动识别 isolated-mods 或 Mods 中的实际文件夹名）
                var (shadersOk, shaderOuts, shaderErrs) = ShaderCompiler.CompileAllInProject(fullProj);
                if (!shadersOk)
                {
                    PrintJson(new { ok = false, stage = "shader_compile", errors = shaderErrs });
                    return 1;
                }
                compiledShaders = shaderOuts;

                var issues = ModValidator.ValidateModDirectory(fullProj);
                if (issues.Any(i => i.Severity == "ERROR"))
                {
                    PrintJson(new { ok = false, errors = issues });
                    return 1;
                }

                if (string.IsNullOrWhiteSpace(id))
                {
                    string mf = Path.Combine(fullProj, "manifest.json");
                    if (File.Exists(mf))
                        id = ModDependencyResolver.ParseManifestFile(mf)?.UniqueId;
                }

                string activeModsRoot = LiveGameController.GetActiveModsRoot(cfg.GamePath);
                string fallbackFolder = id ?? Path.GetFileName(fullProj);
                deployedDir = DotNet6ModCompiler.DeployAssetsOnlyToModsRoot(fullProj, activeModsRoot, fallbackFolder);

                // 同时把重编后的 `.mgfxo` / `assets/` / `i18n/` 增量同步到真实 `<GamePath>\Mods`（若当前跑在 isolated-mods 且真实 Mods 已安装该模组），免手写二次拷贝！
                string realModsDir = Path.Combine(cfg.GamePath, "Mods");
                if (!Path.GetFullPath(activeModsRoot).TrimEnd('\\', '/').Equals(Path.GetFullPath(realModsDir).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(id) &&
                    DotNet6ModCompiler.ModsRootContainsMod(realModsDir, id!, fallbackFolder))
                {
                    DotNet6ModCompiler.DeployAssetsOnlyToModsRoot(fullProj, realModsDir, fallbackFolder);
                }
            }

            string[] assets = ParseCsvList(assetsRaw).ToArray();
            string bridgeResp = BridgeClient.SendRequired(new
            {
                action = "reload_assets",
                uniqueId = id,
                assets,
                compiledShaders = compiledShaders.Count > 0 ? compiledShaders : null,
                reloadMap
            });

            if (deployedDir != null)
            {
                PrintJson(new
                {
                    ok = true,
                    deployedAssetsTo = deployedDir,
                    compiledShaders,
                    bridge = JsonSerializer.Deserialize<object>(bridgeResp)
                });
            }
            else
            {
                Console.WriteLine(bridgeResp);
            }
            return 0;
        }

        private static int RunWarp(string[] args)
        {
            EnsureCommandOptions(
                "warp",
                args,
                new[] { "--facing", "-f", "--screen" },
                "--facing-up", "--skip-events", "--allow-events", "--keep-events", "--bypass-festival", "--no-bypass-festival");
            int facing = GetIntOption(args, "--facing", "-f", defaultValue: 2);
            string? screen = GetOption(args, "--screen");
            if (HasFlag(args, "--facing-up")) facing = 0;
            bool skipEventsFlag = HasFlag(args, "--skip-events");
            bool allowEventsFlag = HasFlag(args, "--allow-events", "--keep-events");
            bool? skipEvents = skipEventsFlag ? true : (allowEventsFlag ? false : (bool?)null);

            bool? bypassFestival = null;
            if (HasFlag(args, "--bypass-festival"))
                bypassFestival = true;
            else if (HasFlag(args, "--no-bypass-festival") || allowEventsFlag)
                bypassFestival = false;

            var pos = GetPositionalList(args, "--facing", "-f", "--screen");
            if (pos.Count == 0)
            {
                PrintHelp("warp");
                return 1;
            }

            string loc = pos[0];
            int? x = null, y = null;
            if (pos.Count >= 3 && int.TryParse(pos[1], out int px) && int.TryParse(pos[2], out int py))
            {
                x = px;
                y = py;
            }
            else if (pos.Count == 2)
            {
                var pt = ParsePoint2(pos[1]);
                if (pt.HasValue)
                {
                    x = pt.Value.X;
                    y = pt.Value.Y;
                }
            }

            string warpResp = BridgeClient.SendrawOrCheckedWarp(new
            {
                action = "warp",
                location = loc,
                x,
                y,
                facing,
                skipEvents,
                bypassFestival,
                screen
            }, out bool warpOk);
            Console.WriteLine(warpResp);
            return warpOk ? 0 : 1;
        }

        private static int RunWait(string[] args)
        {
            EnsureCommandOptions("wait", args, new[] { "--ticks", "-t", "--ms" }, "--until-ready");
            bool untilReady = HasFlag(args, "--until-ready");
            string? ticksStr = GetOption(args, "--ticks", "-t");
            string? msStr = GetOption(args, "--ms");
            string pos = GetPositionalQuery(args, "--ticks", "-t", "--ms");

            int ticks = 20;
            if (int.TryParse(ticksStr, out int tv) && tv > 0)
                ticks = tv;
            else if (int.TryParse(msStr, out int mv) && mv > 0)
                ticks = Math.Max(1, (int)Math.Round(mv / (1000.0 / 60.0)));
            else if (int.TryParse(pos, out int pv) && pv > 0)
                ticks = pv;
            else if (untilReady)
                ticks = 180;

            string resp = BridgeClient.SendJsonAllowingLogicalFailure(new
            {
                action = "wait_ticks",
                ticks,
                untilReady
            }, out bool ok, connectTimeoutMs: 5000);
            Console.WriteLine(resp);
            return ok ? 0 : 1;
        }

        private static int RunScreenshot(string[] args)
        {
            string[] valOpts =
            {
                "--mode", "-m", "--out", "--output", "-o", "--scale", "-s", "--zoom", "-z", "--screen",
                "--ab-compare", "--ab", "--ab-toggle", "--interval-ticks", "--interval-ms", "--pan",
                "--at", "--time", "--weather", "--season", "--flash", "--tour", "--settle-ticks"
            };
            EnsureCommandOptions("screenshot", args, valOpts, "--ui-overlay", "--ui", "--burst", "--grid", "--pan-test", "--godmode");

            string mode = (GetOption(args, "--mode", "-m") ?? "screen").Trim().ToLowerInvariant();
            string? outPath = GetOption(args, "--out", "--output", "-o");
            string? scaleStr = GetOption(args, "--scale", "-s");
            string? zoomStr = GetOption(args, "--zoom", "-z");
            string? screen = GetOption(args, "--screen");
            bool uiOverlay = HasFlag(args, "--ui-overlay", "--ui");
            string? abMod = GetOption(args, "--ab-compare", "--ab");
            string? abToggle = GetOption(args, "--ab-toggle");
            bool hasBurstFlag = HasFlag(args, "--burst");
            bool panTestFlag = HasFlag(args, "--pan-test");
            bool godmodeFlag = HasFlag(args, "--godmode");
            string? panRaw = GetOption(args, "--pan");
            string? atSpec = GetOption(args, "--at");
            string? timeStr = GetOption(args, "--time");
            string? weatherStr = GetOption(args, "--weather");
            string? seasonStr = GetOption(args, "--season");
            string? flashStr = GetOption(args, "--flash");
            string? tourRaw = GetOption(args, "--tour");
            int? settleTicksOpt = int.TryParse(GetOption(args, "--settle-ticks"), out int stv) && stv > 0 ? stv : (int?)null;
            int? reqTime = int.TryParse(timeStr, out int tmv) ? tmv : (int?)null;
            float scale = float.TryParse(scaleStr, NumberStyles.Float, CultureInfo.InvariantCulture, out float sv) ? sv : 1.0f;
            float? tempZoom = float.TryParse(zoomStr, NumberStyles.Float, CultureInfo.InvariantCulture, out float zv) && zv > 0.05f ? zv : (float?)null;

            // 支持 `--burst` 无参默认 4 帧，或 `--burst 6` 显式帧数
            int burstFrames = 4;
            bool burstTakesNumericNext = false;
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i].Equals("--burst", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(args[i + 1], out int parsedFrames) && parsedFrames >= 2 && parsedFrames <= 9)
                {
                    burstFrames = parsedFrames;
                    burstTakesNumericNext = true;
                    break;
                }
            }

            var posOpts = burstTakesNumericNext
                ? valOpts.Concat(new[] { "--burst" }).ToArray()
                : valOpts;
            if (string.IsNullOrWhiteSpace(outPath))
            {
                outPath = GetPositionalQuery(args, posOpts);
            }

            if (string.IsNullOrWhiteSpace(outPath))
            {
                PrintHelp("screenshot");
                return 1;
            }

            string fullOut = Path.GetFullPath(outPath!);

            // 分支 0：`--tour` 多站点巡检模式（自动无敌保护 + 逐站清锁切图 + 直出 NxM 审片总览图）
            if (!string.IsNullOrWhiteSpace(tourRaw))
            {
                var tourStops = ParseTourStopsSpec(tourRaw!);
                if (tourStops.Count == 0)
                    throw new ArgumentException($"No valid stops parsed from `--tour {tourRaw}` (expected e.g. `Town:82,56@1630;IslandSouth:20,35@1200`).");

                if (!string.IsNullOrWhiteSpace(weatherStr) || !string.IsNullOrWhiteSpace(seasonStr) || !string.IsNullOrWhiteSpace(flashStr))
                {
                    BridgeClient.SendRequired(new { action = "world_control", season = seasonStr, weather = weatherStr, flash = flashStr, screen }, connectTimeoutMs: 5000);
                }

                try
                {
                    string tourResp = BridgeClient.SendJsonAllowingLogicalFailure(new
                    {
                        action = "screenshot_advanced",
                        captureMode = "tour",
                        outPath = fullOut,
                        tourStops,
                        time = reqTime,
                        settleTicks = settleTicksOpt ?? 4,
                        zoom = tempZoom,
                        screen
                    }, out bool tourOk, connectTimeoutMs: 5000);
                    Console.WriteLine(tourResp);
                    return tourOk ? 0 : 1;
                }
                finally
                {
                    if (!string.IsNullOrWhiteSpace(flashStr))
                    {
                        try { BridgeClient.SendJsonAllowingLogicalFailure(new { action = "world_control", flash = "off", screen }, out _); } catch { }
                    }
                }
            }

            // 单令场景预置（`--at Town:82,56` / `--time 1630` / `--weather storm` / `--season summer` / `--flash 0.95` / `--godmode`）
            bool restoreGodModeOffAfter = false;
            bool restoreTempFlashOffAfter = !string.IsNullOrWhiteSpace(flashStr);
            try
            {
                if (godmodeFlag)
                {
                    string pJson = BridgeClient.SendRequired(new { action = "player", screen });
                    using var pDoc = JsonDocument.Parse(pJson);
                    bool wasInv = pDoc.RootElement.TryGetProperty("invincible", out var invEl) && invEl.ValueKind == JsonValueKind.True;
                    if (!wasInv)
                    {
                        restoreGodModeOffAfter = true;
                        BridgeClient.SendRequired(new { action = "player", invincible = true, heal = true, screen });
                    }
                }

                if (reqTime.HasValue || !string.IsNullOrWhiteSpace(weatherStr) || !string.IsNullOrWhiteSpace(seasonStr) || !string.IsNullOrWhiteSpace(flashStr))
                {
                    BridgeClient.SendRequired(new
                    {
                        action = "world_control",
                        season = seasonStr,
                        time = reqTime,
                        weather = weatherStr,
                        flash = flashStr,
                        screen
                    }, connectTimeoutMs: 5000);
                }

                if (!string.IsNullOrWhiteSpace(atSpec))
                {
                    var parsedAt = ParseSingleSceneSpec(atSpec!);
                    if (parsedAt.Time.HasValue && !reqTime.HasValue)
                    {
                        BridgeClient.SendRequired(new { action = "world_control", time = parsedAt.Time, screen }, connectTimeoutMs: 5000);
                    }

                    string atWarpResp = BridgeClient.SendrawOrCheckedWarp(new
                    {
                        action = "warp",
                        location = parsedAt.Location,
                        x = parsedAt.X,
                        y = parsedAt.Y,
                        facing = 2,
                        skipEvents = true,
                        screen
                    }, out bool atWarpOk);

                    if (!atWarpOk)
                    {
                        Console.WriteLine(atWarpResp);
                        return 1;
                    }
                }

                if (!string.IsNullOrWhiteSpace(atSpec) || reqTime.HasValue || !string.IsNullOrWhiteSpace(weatherStr) || !string.IsNullOrWhiteSpace(seasonStr) || !string.IsNullOrWhiteSpace(flashStr))
                {
                    BridgeClient.SendRequired(new { action = "wait_ticks", ticks = settleTicksOpt ?? 3 }, connectTimeoutMs: 5000);
                }

                // 分支 1：带临时镜头缩放重建缓冲 (`--zoom`)、A/B 对比 (`--ab-compare`) 或 动态时序四宫格连拍 (`--burst` / `--pan-test`)
                bool isMultiOrZoomScreen = mode == "screen" && (!string.IsNullOrWhiteSpace(abMod) || hasBurstFlag || panTestFlag || !string.IsNullOrWhiteSpace(panRaw) || (tempZoom.HasValue && !uiOverlay));
                if (isMultiOrZoomScreen)
                {
                    int intervalTicks = GetIntOption(args, "--interval-ticks", "--interval-ticks", defaultValue: -1);
                    if (intervalTicks <= 0)
                    {
                        int intervalMs = GetIntOption(args, "--interval-ms", "--interval-ms", defaultValue: 250);
                        intervalTicks = Math.Max(1, (int)Math.Round(intervalMs * 60.0 / 1000.0));
                    }

                    int panDx = 0, panDy = 0;
                    if (!string.IsNullOrWhiteSpace(panRaw))
                    {
                        var pt = ParsePoint2(panRaw);
                        if (pt.HasValue) { panDx = pt.Value.X; panDy = pt.Value.Y; }
                    }
                    else if (panTestFlag)
                    {
                        panDx = 8; // 默认每 tick 向右平滑移动 8px（45 ticks 共平移 360px，足以暴露残影与 UV 错位）
                    }

                    string capMode = !string.IsNullOrWhiteSpace(abMod)
                        ? "ab_compare"
                        : ((hasBurstFlag || panTestFlag || !string.IsNullOrWhiteSpace(panRaw)) ? "burst" : "single_zoom");

                    string advResp = BridgeClient.SendRequired(new
                    {
                        action = "screenshot_advanced",
                        captureMode = capMode,
                        outPath = fullOut,
                        abMod,
                        abToggle,
                        burstFrames,
                        intervalTicks,
                        panDx,
                        panDy,
                        zoom = tempZoom,
                        screen
                    }, connectTimeoutMs: 5000);

                    Console.WriteLine(advResp);
                    return 0;
                }

                string resp = BridgeClient.SendRequired(new
                {
                    action = "screenshot",
                    mode,
                    outPath = fullOut,
                    scale,
                    screen,
                    uiOverlay
                }, connectTimeoutMs: 5000);

                if (uiOverlay && mode == "screen" && File.Exists(fullOut))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(resp);
                        if (doc.RootElement.TryGetProperty("uiLayout", out var uiEl))
                        {
                            var overlayStats = SpriteSheetInspector.DrawUiOverlayOnScreenshotPng(fullOut, uiEl);
                            PrintJson(new
                            {
                                ok = true,
                                mode = "screen",
                                outputPng = fullOut,
                                uiOverlay = overlayStats,
                                uiLayout = JsonSerializer.Deserialize<object>(uiEl.GetRawText())
                            });
                            return 0;
                        }
                    }
                    catch { }
                }

                Console.WriteLine(resp);
                return 0;
            }
            finally
            {
                if (restoreTempFlashOffAfter)
                {
                    try { BridgeClient.SendJsonAllowingLogicalFailure(new { action = "world_control", flash = "off", screen }, out _); } catch { }
                }
                if (restoreGodModeOffAfter)
                {
                    try { BridgeClient.SendJsonAllowingLogicalFailure(new { action = "player", invincible = false, screen }, out _); } catch { }
                }
            }
        }

        private static (string Location, int? X, int? Y, int? Time, string? Label) ParseSingleSceneSpec(string raw)
        {
            string s = raw.Trim();
            string? label = null;
            int eq = s.IndexOf('=');
            if (eq > 0 && eq < s.Length - 1)
            {
                label = s.Substring(0, eq).Trim();
                s = s.Substring(eq + 1).Trim();
            }

            int? time = null;
            int atIdx = s.LastIndexOf('@');
            if (atIdx > 0 && atIdx < s.Length - 1)
            {
                if (int.TryParse(s.Substring(atIdx + 1).Trim(), out int parsedT))
                    time = parsedT;
                s = s.Substring(0, atIdx).Trim();
            }

            int? x = null, y = null;
            int colon = s.IndexOf(':');
            string loc = s;
            if (colon > 0 && colon < s.Length - 1)
            {
                loc = s.Substring(0, colon).Trim();
                var pt = ParsePoint2(s.Substring(colon + 1));
                if (pt.HasValue)
                {
                    x = pt.Value.X;
                    y = pt.Value.Y;
                }
            }

            return (loc, x, y, time, label);
        }

        private static List<object> ParseTourStopsSpec(string tourRaw)
        {
            string content = tourRaw.Trim();
            if (content.StartsWith("@", StringComparison.Ordinal) && content.Length > 1)
            {
                string listFile = content.Substring(1).Trim();
                if (!File.Exists(listFile))
                    throw new FileNotFoundException($"Tour stop file not found: `{listFile}`.");
                content = File.ReadAllText(listFile, Encoding.UTF8);
            }

            var stops = new List<object>();
            foreach (var token in content.Split(new[] { ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = token.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith("#", StringComparison.Ordinal))
                    continue;

                var p = ParseSingleSceneSpec(trimmed);
                if (!string.IsNullOrWhiteSpace(p.Location))
                {
                    stops.Add(new
                    {
                        raw = trimmed,
                        location = p.Location,
                        x = p.X,
                        y = p.Y,
                        time = p.Time,
                        label = p.Label
                    });
                }
            }
            return stops;
        }

        private static int RunModConfig(string[] args)
        {
            bool noSave = HasFlag(args, "--no-save");
            bool reset = HasFlag(args, "--reset");
            string? getKey = GetOption(args, "--get", "-k", "--key");
            // 若用户只写了 `--get` 末尾标志而无参数，getKey 为 null（表示返回全部字段）
            if (getKey != null && getKey.StartsWith("-", StringComparison.Ordinal))
                getKey = null;

            var setAssignments = new List<string>();
            var positional = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a.Equals("--set", StringComparison.OrdinalIgnoreCase) || a.Equals("-s", StringComparison.OrdinalIgnoreCase))
                {
                    while (i + 1 < args.Length && !args[i + 1].StartsWith("-", StringComparison.Ordinal))
                    {
                        i++;
                        setAssignments.Add(args[i]);
                    }
                    continue;
                }
                if (a.Equals("--get", StringComparison.OrdinalIgnoreCase) ||
                    a.Equals("-k", StringComparison.OrdinalIgnoreCase) ||
                    a.Equals("--key", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("-", StringComparison.Ordinal) && !args[i + 1].Contains('='))
                        i++;
                    continue;
                }
                if (a.StartsWith("-", StringComparison.Ordinal))
                    continue;

                if (a.Contains('=') && positional.Count >= 1)
                    setAssignments.Add(a);
                else
                    positional.Add(a);
            }

            string? modId = GetOption(args, "--mod", "-m") ?? (positional.Count > 0 ? positional[0] : null);
            if (string.IsNullOrWhiteSpace(modId))
            {
                PrintHelp("config");
                return 1;
            }

            Dictionary<string, object?>? setObj = null;
            if (setAssignments.Count > 0)
            {
                setObj = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var expr in setAssignments)
                {
                    int eq = expr.IndexOf('=');
                    if (eq <= 0)
                        throw new ArgumentException($"Invalid `--set` assignment `{expr}` (expected `Key=Value`).");
                    string k = expr.Substring(0, eq).Trim();
                    string rawVal = expr.Substring(eq + 1).Trim();
                    setObj[k] = ParseLooseScalar(rawVal);
                }
            }

            Console.WriteLine(BridgeClient.SendRequired(new
            {
                action = "mod_config",
                modId,
                key = getKey,
                set = setObj,
                reset,
                save = !noSave
            }, connectTimeoutMs: 5000));
            return 0;
        }

        private static object? ParseLooseScalar(string raw)
        {
            if (raw.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
            if (raw.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
            if (raw.Equals("null", StringComparison.OrdinalIgnoreCase)) return null;
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv)) return iv;
            if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv)) return dv;
            return raw;
        }

        private static int RunStop(string[] args)
        {
            bool force = HasFlag(args, "--force");
            Console.WriteLine(LiveGameController.StopGame(force));
            return 0;
        }

        private static int RunMenu()
        {
            Console.WriteLine(BridgeClient.SendRequired(new { action = "exit_to_title" }));
            return 0;
        }

        private static int RunEval(string[] args)
        {
            var cfg = KbConfig.Load(GetOption(args, "--game-path", "-g"));
            string? file = GetOption(args, "--file", "-f");
            string? explicitCode = GetOption(args, "--code", "-c");
            string? b64 = GetOption(args, "--code-b64");
            string? screen = GetOption(args, "--screen");
            bool stdinFlag = HasFlag(args, "--stdin");

            string code;
            if (!string.IsNullOrWhiteSpace(b64))
            {
                code = Encoding.UTF8.GetString(Convert.FromBase64String(b64!));
            }
            else if (!string.IsNullOrWhiteSpace(explicitCode))
            {
                code = explicitCode!;
            }
            else if (!string.IsNullOrWhiteSpace(file))
            {
                code = File.ReadAllText(file!);
            }
            else if (stdinFlag)
            {
                code = Console.In.ReadToEnd();
            }
            else
            {
                code = GetPositionalQuery(args, "--game-path", "-g", "--file", "-f", "--code", "-c", "--code-b64", "--screen");
            }

            if (string.IsNullOrWhiteSpace(code))
            {
                PrintHelp("eval");
                return 1;
            }

            string activeModsRoot = LiveGameController.GetActiveModsRoot(cfg.GamePath);
            var (ok, asmBytes, errors, prepared) = DotNet6ModCompiler.CompileEvalSnippetToBytes(code, cfg.GamePath, activeModsRoot);
            if (!ok || asmBytes == null)
            {
                PrintJson(new { ok = false, stage = "compile", error = errors, preparedSource = prepared });
                return 1;
            }

            Console.WriteLine(BridgeClient.SendRequired(new
            {
                action = "eval_asm",
                assemblyBase64 = Convert.ToBase64String(asmBytes),
                screen
            }, connectTimeoutMs: 5000));
            return 0;
        }

        private static int RunConsoleCmd(string[] args)
        {
            string raw = GetPositionalQuery(args);
            if (string.IsNullOrWhiteSpace(raw))
            {
                PrintHelp("cmd");
                return 1;
            }
            Console.WriteLine(BridgeClient.SendRequired(new { action = "console_cmd", command = raw }));
            return 0;
        }

        private static int RunPlayer(string[] args)
        {
            string? screen = GetOption(args, "--screen");
            string? speed = GetOption(args, "--speed");
            bool heal = HasFlag(args, "--heal", "--refill");

            bool? invincible = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].Equals("--invincible", StringComparison.OrdinalIgnoreCase) ||
                    args[i].Equals("--godmode", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("-", StringComparison.Ordinal))
                    {
                        string v = args[i + 1].Trim();
                        if (v.Equals("off", StringComparison.OrdinalIgnoreCase) || v.Equals("false", StringComparison.OrdinalIgnoreCase) || v == "0")
                            invincible = false;
                        else
                            invincible = true;
                        i++;
                    }
                    else
                    {
                        invincible = true;
                    }
                }
            }

            Console.WriteLine(BridgeClient.SendRequired(new
            {
                action = "player",
                invincible,
                speed,
                heal,
                screen
            }));
            return 0;
        }

        private static int RunUi(string[] args)
        {
            string? screen = GetOption(args, "--screen");
            Console.WriteLine(BridgeClient.SendRequired(new { action = "ui", screen }));
            return 0;
        }

        private static int RunUiClick(string[] args)
        {
            bool close = HasFlag(args, "--close");
            string? idStr = GetOption(args, "--id");
            string? match = GetOption(args, "--match", "--button");
            string? respStr = GetOption(args, "--response", "-r");
            string? xyStr = GetOption(args, "--xy");
            string? screen = GetOption(args, "--screen");

            int? compId = int.TryParse(idStr, out int cid) ? cid : (int?)null;
            int? respIdx = int.TryParse(respStr, out int rid) ? rid : (int?)null;
            int? x = null, y = null;
            var pt = ParsePoint2(xyStr);
            if (pt.HasValue)
            {
                x = pt.Value.X;
                y = pt.Value.Y;
            }

            Console.WriteLine(BridgeClient.SendRequired(new
            {
                action = "ui_click",
                close,
                componentId = compId,
                match,
                responseIndex = respIdx,
                x,
                y,
                screen
            }));
            return 0;
        }

        private static int RunInput(string[] args, bool forceGamepadDefault = false)
        {
            string cmdLabel = forceGamepadDefault ? "pad" : "input";
            string[] valOpts =
            {
                "--hold", "--press", "--tap", "--keys", "--gamepad",
                "--move", "--hover", "--xy", "--aim-tile",
                "--click", "--scroll",
                "--ticks", "-t", "--interval-ticks", "--interval-ms", "--settle-ticks",
                "--out", "--output", "-o", "--screen"
            };
            EnsureCommandOptions(cmdLabel, args, valOpts);

            string? hold = GetOption(args, "--hold");
            string? gamepadSeqOpt = GetOption(args, "--gamepad");
            string? seqRaw = GetOption(args, "--press", "--tap", "--keys", "--gamepad");
            string? moveStr = GetOption(args, "--move", "--hover", "--xy");
            string? aimTileStr = GetOption(args, "--aim-tile");
            string? click = GetOption(args, "--click");
            string? scrollStr = GetOption(args, "--scroll");
            string? ticksStr = GetOption(args, "--ticks", "-t");
            string? intervalTicksStr = GetOption(args, "--interval-ticks");
            string? intervalMsStr = GetOption(args, "--interval-ms");
            string? settleStr = GetOption(args, "--settle-ticks");
            string? outPath = GetOption(args, "--out", "--output", "-o");
            string? screen = GetOption(args, "--screen");
            bool preferGamepad = forceGamepadDefault || !string.IsNullOrWhiteSpace(gamepadSeqOpt);

            // 若没有传显式键值选项但给了位置参数（如 `sdv-dev pad LT+LeftStick,LB,DPadDown,A`），视为按键序列
            string posQuery = GetPositionalQuery(args, valOpts);
            if (string.IsNullOrWhiteSpace(seqRaw) && string.IsNullOrWhiteSpace(hold) && !string.IsNullOrWhiteSpace(posQuery))
                seqRaw = posQuery;

            var sequence = ParseCsvList(seqRaw);
            var movePt = ParsePoint2(moveStr);
            var aimPt = ParsePoint2(aimTileStr);
            int? scroll = int.TryParse(scrollStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int scv) ? scv : (int?)null;
            int? ticks = int.TryParse(ticksStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int tkv) && tkv > 0 ? tkv : (int?)null;
            int? settleTicks = int.TryParse(settleStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int stv) && stv >= 0 ? stv : (int?)null;

            int? intervalTicks = null;
            if (int.TryParse(intervalTicksStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int itv) && itv > 0)
                intervalTicks = itv;
            else if (int.TryParse(intervalMsStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ims) && ims > 0)
                intervalTicks = Math.Max(1, (int)Math.Round(ims / (1000.0 / 60.0)));

            if (string.IsNullOrWhiteSpace(hold) && sequence.Count == 0 && !movePt.HasValue && !aimPt.HasValue && !scroll.HasValue && string.IsNullOrWhiteSpace(click))
            {
                PrintHelp(cmdLabel);
                return 1;
            }

            string? fullOut = !string.IsNullOrWhiteSpace(outPath) ? Path.GetFullPath(outPath!) : null;
            Console.WriteLine(BridgeClient.SendRequired(new
            {
                action = "input_simulate",
                preferGamepad,
                hold,
                sequence = sequence.Count > 0 ? sequence : null,
                move = movePt.HasValue ? $"{movePt.Value.X},{movePt.Value.Y}" : null,
                aimTile = aimPt.HasValue ? $"{aimPt.Value.X},{aimPt.Value.Y}" : null,
                click,
                scroll,
                ticks,
                intervalTicks,
                settleTicks,
                outPath = fullOut,
                screen
            }, connectTimeoutMs: 5000));
            return 0;
        }

        private static int RunHarmony(string[] args)
        {
            string? modId = GetOption(args, "--mod", "-m");
            bool includeIl = HasFlag(args, "--il", "--instructions");
            int limit = GetIntOption(args, "--limit", "-n", defaultValue: includeIl ? 3 : 40);
            string query = GetPositionalQuery(args, "--mod", "-m", "--limit", "-n");

            Console.WriteLine(BridgeClient.SendRequired(new
            {
                action = "harmony_inspect",
                query = string.IsNullOrWhiteSpace(query) ? null : query,
                modId,
                includeIl,
                limit
            }));
            return 0;
        }

        private static int RunInteract(string[] args)
        {
            string? screen = GetOption(args, "--screen");
            bool noMove = HasFlag(args, "--no-move");
            int power = GetIntOption(args, "--power", "-p", defaultValue: 1);

            string? placeItem = GetOption(args, "--place");
            string? dropInItem = GetOption(args, "--drop-in", "--dropin");
            string? useTool = GetOption(args, "--use-tool", "--tool");
            bool rightClickFlag = HasFlag(args, "--right-click", "--action", "-r");
            string? rcOptVal = GetOption(args, "--right-click", "--action", "-r");

            string mode;
            string? item = null;
            string? tool = null;

            if (!string.IsNullOrWhiteSpace(placeItem))
            {
                mode = "place";
                item = placeItem;
            }
            else if (!string.IsNullOrWhiteSpace(dropInItem))
            {
                mode = "drop_in";
                item = dropInItem;
            }
            else if (!string.IsNullOrWhiteSpace(useTool))
            {
                mode = "use_tool";
                tool = useTool;
            }
            else if (rightClickFlag)
            {
                mode = "right_click";
            }
            else
            {
                PrintHelp("interact");
                return 1;
            }

            // Parse target tile coordinates `x,y` or `x y` (either right after `--right-click x,y` or as positional arguments)
            (int X, int Y)? pt = ParsePoint2(rcOptVal);
            if (!pt.HasValue)
            {
                var pos = GetPositionalList(args, "--screen", "--power", "-p", "--place", "--drop-in", "--dropin", "--use-tool", "--tool");
                if (pos.Count >= 2 && int.TryParse(pos[0], out int px) && int.TryParse(pos[1], out int py))
                {
                    pt = (px, py);
                }
                else if (pos.Count >= 1)
                {
                    pt = ParsePoint2(pos[0]);
                }
            }

            Console.WriteLine(BridgeClient.SendRequired(new
            {
                action = "interact",
                mode,
                item,
                tool,
                power,
                x = pt?.X,
                y = pt?.Y,
                moveAdjacent = !noMove,
                screen
            }));
            return 0;
        }

        private static int RunProfile(string[] args)
        {
            EnsureCommandOptions("profile", args, new[] { "--seconds", "-s", "--top", "-n" });
            string? secStr = GetOption(args, "--seconds", "-s");
            double seconds = double.TryParse(secStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double sv) && sv > 0 ? sv : 5.0;
            int top = GetIntOption(args, "--top", "-n", defaultValue: 12);

            Console.WriteLine(BridgeClient.SendRequired(new
            {
                action = "profile",
                seconds,
                top
            }, connectTimeoutMs: 5000));
            return 0;
        }

        private static int RunBench(string[] args)
        {
            string[] valOpts = { "--ticks", "-t", "--seconds", "-s", "--walk-dir", "--walk", "-w", "--zoom", "-z", "--screen" };
            EnsureCommandOptions("bench", args, valOpts, "--godmode", "--invincible");

            string? ticksStr = GetOption(args, "--ticks", "-t");
            string? secStr = GetOption(args, "--seconds", "-s");
            string? walkDir = GetOption(args, "--walk-dir", "--walk", "-w");
            string? zoomStr = GetOption(args, "--zoom", "-z");
            string? screen = GetOption(args, "--screen");
            bool? godmode = HasFlag(args, "--godmode", "--invincible") ? true : (bool?)null;

            int ticks = 300;
            if (int.TryParse(ticksStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int tv) && tv > 0)
                ticks = tv;
            else if (double.TryParse(secStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double sv) && sv > 0)
                ticks = Math.Max(10, (int)Math.Round(sv * 60.0));

            float? zoom = float.TryParse(zoomStr, NumberStyles.Float, CultureInfo.InvariantCulture, out float zv) && zv > 0.05f ? zv : (float?)null;

            Console.WriteLine(BridgeClient.SendRequired(new
            {
                action = "bench",
                ticks,
                walkDir,
                zoom,
                godmode,
                screen
            }, connectTimeoutMs: 5000));
            return 0;
        }

        private static int RunCheckpoint(string[] args)
        {
            EnsureCommandOptions("checkpoint", args, new[] { "--name", "-n" }, "--force");
            bool force = HasFlag(args, "--force");
            var pos = GetPositionalList(args, "--name", "-n");
            string op = pos.Count > 0 ? pos[0].ToLowerInvariant() : "list";
            string name = GetOption(args, "--name", "-n") ?? (pos.Count > 1 ? pos[1] : "quick");

            string cpRoot = Path.Combine(KbConfig.DataDir, "checkpoints");
            Directory.CreateDirectory(cpRoot);

            if (op == "list" || op == "ls")
            {
                var items = new List<object>();
                foreach (var dir in Directory.GetDirectories(cpRoot).OrderByDescending(Directory.GetLastWriteTimeUtc))
                {
                    string metaFile = Path.Combine(dir, "checkpoint-meta.json");
                    if (File.Exists(metaFile))
                    {
                        try
                        {
                            items.Add(JsonSerializer.Deserialize<object>(File.ReadAllText(metaFile))!);
                        }
                        catch { }
                    }
                }
                PrintJson(new { ok = true, count = items.Count, checkpoints = items });
                return 0;
            }
            else if (op == "delete" || op == "rm" || op == "remove")
            {
                string targetDir = Path.Combine(cpRoot, SanitizeFileNameLocal(name));
                bool existed = Directory.Exists(targetDir);
                if (existed)
                    Directory.Delete(targetDir, recursive: true);
                PrintJson(new { ok = true, deleted = existed, name });
                return 0;
            }
            else if (op == "save" || op == "load" || op == "restore")
            {
                string normOp = op == "restore" ? "load" : op;
                Console.WriteLine(BridgeClient.SendRequired(new
                {
                    action = "checkpoint",
                    op = normOp,
                    name,
                    force
                }, connectTimeoutMs: 5000));
                return 0;
            }

            PrintHelp("checkpoint");
            return 1;
        }

        private static string SanitizeFileNameLocal(string raw)
        {
            string s = (raw ?? "quick").Trim();
            foreach (char c in Path.GetInvalidFileNameChars())
                s = s.Replace(c, '_');
            return string.IsNullOrWhiteSpace(s) ? "quick" : s;
        }

        private static int RunScheduleCheck(string[] args)
        {
            EnsureCommandOptions("schedule-check", args, new[] { "--key", "-k" });
            string? key = GetOption(args, "--key", "-k");
            string npc = GetPositionalQuery(args, "--key", "-k");
            if (string.IsNullOrWhiteSpace(npc))
            {
                PrintHelp("schedule-check");
                return 1;
            }

            Console.WriteLine(BridgeClient.SendRequired(new
            {
                action = "schedule_check",
                npc,
                key
            }, connectTimeoutMs: 5000));
            return 0;
        }

        private static int RunAsset(string[] args)
        {
            string? key = GetOption(args, "--key", "-k");
            string? exportPath = GetOption(args, "--export", "-o");
            int limit = GetIntOption(args, "--limit", "-n", defaultValue: 10);
            bool cpTrace = HasFlag(args, "--cp-trace", "--trace");
            string target = GetPositionalQuery(args, "--key", "-k", "--export", "-o", "--limit", "-n");

            if (string.IsNullOrWhiteSpace(target))
            {
                PrintHelp("asset");
                return 1;
            }

            long logLengthBefore = 0;
            if (cpTrace && File.Exists(LiveGameController.SmapiLatestLogPath))
            {
                try { logLengthBefore = new FileInfo(LiveGameController.SmapiLatestLogPath).Length; }
                catch { }
            }

            string resp = BridgeClient.SendRequired(new
            {
                action = "asset_inspect",
                target,
                key,
                exportPath = string.IsNullOrWhiteSpace(exportPath) ? null : Path.GetFullPath(exportPath!),
                limit,
                cpTrace
            });

            if (!cpTrace)
            {
                Console.WriteLine(resp);
                return 0;
            }

            // Wait briefly for Content Patcher's `patch summary asset "<target>"` command queue to flush to SMAPI-latest.txt
            System.Threading.Thread.Sleep(350);
            string cpOutput = ReadAppendedSmapiLogText(logLengthBefore);
            PrintJson(new
            {
                asset = JsonSerializer.Deserialize<object>(resp),
                contentPatcherSummary = cpOutput.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
            });
            return 0;
        }

        private static string ReadAppendedSmapiLogText(long offset)
        {
            try
            {
                if (!File.Exists(LiveGameController.SmapiLatestLogPath))
                    return string.Empty;
                using var fs = new FileStream(LiveGameController.SmapiLatestLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (offset > 0 && offset < fs.Length)
                    fs.Seek(offset, SeekOrigin.Begin);
                using var sr = new StreamReader(fs, Encoding.UTF8);
                return sr.ReadToEnd().Trim();
            }
            catch
            {
                return string.Empty;
            }
        }

        private static int RunEventPlay(string[] args)
        {
            string? screen = GetOption(args, "--screen");
            if (HasFlag(args, "--status"))
            {
                Console.WriteLine(BridgeClient.SendRequired(new { action = "event_play", mode = "status", screen }));
                return 0;
            }
            if (HasFlag(args, "--skip"))
            {
                Console.WriteLine(BridgeClient.SendRequired(new { action = "event_play", mode = "skip", screen }));
                return 0;
            }
            if (HasFlag(args, "--step"))
            {
                Console.WriteLine(BridgeClient.SendRequired(new { action = "event_play", mode = "step", screen }));
                return 0;
            }

            string? script = GetOption(args, "--script");
            string? b64 = GetOption(args, "--script-b64");
            string? file = GetOption(args, "--file", "-f");
            bool keepSeen = HasFlag(args, "--keep-seen");

            if (!string.IsNullOrWhiteSpace(b64))
                script = Encoding.UTF8.GetString(Convert.FromBase64String(b64!));
            else if (!string.IsNullOrWhiteSpace(file))
                script = File.ReadAllText(file!);
            else if (HasFlag(args, "--stdin"))
                script = Console.In.ReadToEnd();

            var pos = GetPositionalList(args, "--script", "--script-b64", "--file", "-f", "--screen");
            string? location = pos.Count >= 1 ? pos[0] : null;
            string? eventId = pos.Count >= 2 ? pos[1] : null;

            // Allow `sdv-dev event-play <EventId>` in current location when only 1 numeric/id arg is passed and no raw script
            if (string.IsNullOrWhiteSpace(script) && pos.Count == 1)
            {
                eventId = pos[0];
                location = null;
            }

            if (string.IsNullOrWhiteSpace(script) && string.IsNullOrWhiteSpace(eventId))
            {
                PrintHelp("event-play");
                return 1;
            }

            Console.WriteLine(BridgeClient.SendRequired(new
            {
                action = "event_play",
                mode = "play",
                location,
                eventId,
                script,
                keepSeen,
                screen
            }));
            return 0;
        }

        private static int RunWorld(string[] args, string invokedCmd = "world")
        {
            string[] valOpts =
            {
                "--season", "-s", "--day", "-d", "--year", "-y", "--time", "-t",
                "--weather", "-w", "--flash", "--money", "--friendship", "--add-item", "--give",
                "--mail", "--advance-days", "--days", "--zoom", "-z", "--screen"
            };
            EnsureCommandOptions(invokedCmd, args, valOpts, "--refill", "--save", "--status");

            string? season = GetOption(args, "--season", "-s");
            string? dayStr = GetOption(args, "--day", "-d");
            string? yearStr = GetOption(args, "--year", "-y");
            string? timeStr = GetOption(args, "--time", "-t");
            string? weather = GetOption(args, "--weather", "-w");
            string? flash = GetOption(args, "--flash");
            string? moneyStr = GetOption(args, "--money");
            string? friendship = GetOption(args, "--friendship");
            string? addItem = GetOption(args, "--add-item", "--give");
            string? mail = GetOption(args, "--mail");
            string? advStr = GetOption(args, "--advance-days", "--days");
            string? zoomStr = GetOption(args, "--zoom", "-z");
            string? screen = GetOption(args, "--screen");
            bool refill = HasFlag(args, "--refill");
            bool save = HasFlag(args, "--save");
            bool statusOnly = HasFlag(args, "--status");

            int? day = int.TryParse(dayStr, out int dv) ? dv : (int?)null;
            int? year = int.TryParse(yearStr, out int yv) ? yv : (int?)null;
            int? time = int.TryParse(timeStr, out int tv) ? tv : (int?)null;
            int? money = int.TryParse(moneyStr, out int mv) ? mv : (int?)null;
            int? advanceDays = int.TryParse(advStr, out int av) ? av : (int?)null;
            float? zoom = float.TryParse(zoomStr, NumberStyles.Float, CultureInfo.InvariantCulture, out float zv) && zv > 0.05f ? zv : (float?)null;

            if (!statusOnly && season == null && !day.HasValue && !year.HasValue && !time.HasValue && weather == null && flash == null &&
                !money.HasValue && friendship == null && addItem == null && mail == null && !advanceDays.HasValue && !zoom.HasValue && !refill)
            {
                PrintHelp(invokedCmd);
                return 1;
            }

            Console.WriteLine(BridgeClient.SendRequired(new
            {
                action = "world_control",
                season,
                day,
                year,
                time,
                weather,
                flash,
                money,
                refill,
                friendship,
                addItem,
                mail,
                advanceDays,
                zoom,
                save,
                screen
            }, connectTimeoutMs: 5000));
            return 0;
        }

        private static int RunMultiplayer(string[] args)
        {
            string sub = args.Length > 0 && !args[0].StartsWith("-", StringComparison.Ordinal)
                ? args[0].ToLowerInvariant()
                : "status";
            string? screenStr = GetOption(args, "--screen");
            int? targetScreen = int.TryParse(screenStr, out int si) ? si : (int?)null;

            Console.WriteLine(BridgeClient.SendRequired(new
            {
                action = "mp_control",
                sub,
                targetScreen
            }));
            return 0;
        }

        internal static string FormatLogsLockFree(string[] rawArgs)
        {
            string[] args = rawArgs.Skip(1).ToArray();
            string? level = GetOption(args, "--level", "-l");
            string? mod = GetOption(args, "--mod", "-m");
            int tail = GetIntOption(args, "--tail", "-n", defaultValue: 40);
            bool asJson = HasFlag(args, "--json");

            var entries = LiveGameController.ReadSmapiLogs(level, mod, tail);
            if (asJson)
            {
                return JsonSerializer.Serialize(entries, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                }) + Environment.NewLine;
            }

            if (entries.Count == 0)
                return "No matching log entries found in SMAPI-latest.txt." + Environment.NewLine;

            return string.Join(Environment.NewLine, entries) + Environment.NewLine;
        }

        private static int RunLogs(string[] args)
        {
            Console.Write(FormatLogsLockFree(new[] { "logs" }.Concat(args).ToArray()));
            return 0;
        }

        #endregion

        private static void EnsureDbInitialized(KbConfig cfg)
        {
            if (!File.Exists(cfg.DbPath))
                throw new InvalidOperationException($"Knowledge base not found at `{cfg.DbPath}`. Run `sdv-dev sync` first.");
        }

        private static void PrintJson<T>(T obj)
        {
            Console.WriteLine(JsonSerializer.Serialize(obj, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }));
        }

        private static int UnknownCommand(string cmd)
        {
            string? suggestion = FindBestCandidate(cmd, new[]
            {
                "api", "decompile", "schema", "data", "doc", "status", "sync",
                "deps", "new", "gen-gmcm", "shader", "check", "build", "pack", "publish",
                "tilesheet", "sprite", "map-inspect", "map-render", "map-prefab", "map-extract", "map-stamp", "map-autotile", "map-check", "map-find-space",
                "live", "window", "saves", "start", "restart", "reload", "reload-assets", "config", "screenshot",
                "input", "pad", "interact", "checkpoint", "schedule-check", "asset", "harmony", "profile", "bench",
                "event-play", "world", "env", "mp", "warp", "wait", "eval", "cmd", "player", "ui", "ui-click", "logs", "menu", "stop"
            });
            string hint = suggestion != null ? $" Did you mean `{suggestion}`?" : string.Empty;
            Console.Error.WriteLine($"Unknown subcommand: `{cmd}`.{hint} Run `sdv-dev help` to view all commands.");
            return 1;
        }

        #region Layered Help System (`sdv-dev help [topic|command]`)

        private static void PrintHelp(string? topic)
        {
            if (!string.IsNullOrWhiteSpace(topic))
            {
                PrintTopicHelp(topic!.Trim().ToLowerInvariant());
                return;
            }

            Console.WriteLine(@"sdv-dev 星露谷物语 1.6 模组开发资料库、着色器/C# 免 SDK 构建、静态体检、地图离线渲染与实机自动化测试工具

sdv-dev [OPTIONS] SUBCOMMAND

OPTIONS:
  -h, --help                  打印帮助信息；子命令详情用 `sdv-dev <命令> --help` 或 `sdv-dev help <命令>`

知识检索与源码检视:
  help                        查看子命令详细参数与示例（如 `sdv-dev help shader`、`sdv-dev help screenshot`、`sdv-dev help deps`）
  api                         模糊搜索 C# 类、方法（含私有方法）与事件（支持 `--asm sdv|smapi|gamedata|monogame|xtile|harmony|toolkit`）
  decompile                   实时反编译原版/SMAPI(含内部类)/MonoGame/xTile/Harmony 源码，支持 `--grep <关键词> -C 15` 局部切片
  schema                      查询 1.6 GameData 数据表强类型字段与官方 XML 注释
  data                        按中英文名或 ID 检索原版解包 JSON 条目与 `Audio/Cues` XACT 音效库
  doc                         全文检索 Content Patcher、SMAPI、官方 Wiki、GameStateQuery、TriggerAction、EventCommand 文档
  status / sync               查看知识库状态，或同步重建本地 SQLite FTS5 索引

工程构建、着色器编译、依赖管理、1.6 深度体检与发布打包:
  deps                        项目依赖管理（扫描本地 Mods、兜底拉取 GitHub Releases、反编译前置 `I*Api` 接口、挂载隔离环境）
  new                         创建 1.6 Content Patcher 内容包 (`cp`) 或 SMAPI C# 模组 (`csharp`，预集成 Publicizer) 工程骨架
  gen-gmcm                    解析 `ModConfig.cs` AST 一键生成 GMCM 配置菜单 (`IGenericModConfigMenuApi` + 注册代码 + 双语 `i18n`)
  shader                      内置免装 HLSL `.fx -> .mgfxo` 编译器（对齐星露谷 1.6 DesktopGL MGFX v9 字节码，支持子目录 `#include`）
  check                       深度静态校验（1.6 GameData/跨表外键断链/NPC日程对话肖像/.fx着色器/Harmony验签/MonoGame渲染坑/联机隐患/.tmx）
  build                       免 SDK 秒编 C# 模组与全部 `*.fx` 着色器（默认启用 `AssemblyPublicizer` 免反射直访私有成员 + Harmony 验签）
  pack                        规范化发布打包：自动编译+全量静态校验并生成纯英文顶层目录、剔除源码/`.fx`/PDB 的 `<ModName> <Version>.zip`
  publish                     Nexus Mods 官方 API v3 直传指定 `.zip` 成品包（零重编译/零二次检查，自动识别包内 `Nexus:<ID>`、归档旧版并同步 Changelog）

地图、精灵图与贴图离线/实机工具链:
  tilesheet                   从原版解包目录导出贴图 PNG，支持 `--grid` 自动叠加 `0..N` TileIndex 编号网格
  sprite                      物品/建筑/NPC 4方向行走帧 (`16x32`) / 肖像表情格 (`64x64`) 切分体检与包围盒对齐预览图导出
  map-inspect                 检视地图图层、TileSheets、Warp/Light/动画帧与指定 `--rect` 局部图块/通行掩码矩阵
  map-render                  离线合成 `.tmx` 或叠加 `--cp <ModDir> --auto-crop` 预览 CP 地图补丁（`--debug-overlay` 标碰撞/水面/Warp）
  map-prefab / map-extract    列出内置原版跨层预制件（棕榈树/栈桥/浪花等）或从原版地图抠取 5 层结构+动画保存为预制件
  map-stamp                   将跨层预制件盖章合入目标 `.tmx`（自动合并 tileset、动画与属性，默认不盖 Back 防沙块穿帮）
  map-autotile                根据紧凑字符网格（W水/S沙/G草/P桥/C崖）自动过渡边缘并挂接 13 帧海浪生成 `.tmx`
  map-check                   离线深度体检 `.tmx`：PNG 真实像素尺寸、GID 越界、跨图 Warp 落点安全与 BFS 连通性孤岛检测
  map-find-space              在实机（含 CP/SVE 合并后）扫描地图安全空地，自动避开水面/灌木/建筑/Warp 与 NPC 日程路线

实机自动化控制、免重启调参、视觉对比/连拍、快照与性能探针:
  live / window / saves       查看进程/窗口/VSync 状态，运行期秒切前后台/窗口模式 (`windowed|borderless|fullscreen`)/工作区最大化 (`--maximize`)/开关 VSync
  start                       启动 SMAPI（支持 `--isolated`、`--hold` 宿主保活、`--window-mode`、`--maximize`、`--vsync on|off`、`--no-console`、`--background`）
  restart                     先 check+build（失败保留原进程），通过后无锁暂存热重启（支持 `--same-desktop` 无焦点原位刷新 / `--background`）
  reload / reload-assets      零重启双层 C# 代码热更新（0.15s 原地改方法体保状态 / 0.3s 新增类或字段自动重挂载）+ `.fx` 着色器与 CP 热刷
  config                      免重启 0.05 秒实时读取/修改/重置模组配置（`--get [Key]` / `--set Key=Val` / `--reset`）
  screenshot                  实机截图：`--at`、`--time`、`--weather`、`--flash 0.95`、`--zoom`、`--tour` 巡检总览、`--ab-compare`、`--burst`
  input / pad                 无焦点键鼠与手柄模拟：`input --hold W`、`pad --press LT+LeftStick,LB,DPadDown,A`（同步注入真实 `GamePadState`）
  interact                    世界交互模拟：`--place` 摆机器、`--drop-in` 投料、`--right-click` 右键收获/对话/开店、`--use-tool` 挥农具
  checkpoint                  测试档秒级时光机快照：`save`/`load`/`list`/`delete`（冷重启后也能 1 秒回档到精确分钟与坐标反复测分支）
  schedule-check              实机调用原版 `NPC.parseMasterSchedule` 推演 NPC 全天日程跨图寻路，排查不可达目标格或断链 Warp
  asset                       透视实机合并后的最终资产数据/贴图，支持 `--cp-trace` 抓取官方 Content Patcher `patch summary` 链路
  harmony                     查询实机 Harmony 补丁链；加 `--il` 导出经全部 Transpiler 改写后的实时 IL 指令序列与每段模组归属
  bench / profile             原生进程内压测 (`bench` 输出精准 FPS / `drawMs` / `updateMs` / `p99` / GC) 与方法级热点剖析 (`profile`)
  event-play                  剧情事件实时沙盒：按 EventID 强制重播（自动清已读）或通过 `--stdin` 直接预览原始 Event 脚本字符串
  env / world                 环境与世界控制：`--weather sun|rain|storm|wind|snow|greenrain`、`--season`、`--flash 0.95`（雷电定格）、跨夜结算
  mp                          本地分屏联机测试：列出分屏实例、`add-farmhand` 一键拉起客机，全系实机命令均支持 `--screen host|farmhand`
  warp                        主线程清锁瞬移至指定地点与坐标（支持 `--bypass-festival` 绕过节庆封路，防假成功与结界重定向校验）
  eval                        在 SMAPI 主线程动态执行 C# 代码（默认内置 Publicizer 免反射直访私有成员、支持 `--stdin` 与 `--screen`）
  cmd / player / ui / ui-click / logs / menu / stop
  daemon-status / daemon-stop 查看或关闭 10 分钟空闲自退的热驻加速守护进程（重编后自动指纹校验淘汰旧进程）");
        }

        private static void PrintTopicHelp(string topic)
        {
            switch (topic)
            {
                case "deps":
                case "dep":
                    Console.WriteLine(@"# sdv-dev deps — 项目依赖管理（前置模组解析、特殊仓库自动拉取、编译引用与隔离环境挂载）

用法：
  sdv-dev deps [--project <ModDir>] [--offline]              解析工程 manifest.json、GMCM 软依赖与 sdv-project.json 的全部前置
  sdv-dev deps list [<关键词>]                               扫描本机 `<GamePath>\Mods` 与本地缓存中所有可用前置模组
  sdv-dev deps add <UniqueID|别名> [--project <ModDir>] [--optional] [--no-ref] [--github <owner/repo>]
  sdv-dev deps remove <UniqueID|别名> [--project <ModDir>]   移除前置依赖声明
  sdv-dev deps api <UniqueID|别名> [<TypeOrMethod>]          直接反编译前置模组公开的 `I*Api` / `GetApi()` 接口签名（本地未装时自动拉取！）
  sdv-dev deps isolated [--on|--off] [--project <ModDir>]    设置该工程默认启用 `--isolated` 隔离测试模式

核心机制：
  1. 优先从玩家本地 `<GamePath>\Mods` 递归扫描 `manifest.json`（兼容带版本号嵌套目录），零网络耗时；
  2. 若本地缺失开源前置：自动区分常规 GitHub Releases 仓库与单仓只打 tag 的特殊仓库（如 `Pathoschild` / `spacechase0` 全家桶：`cp`、`gmcm`、`spacecore`、`automate` 等），自动经 GitHub Releases 或官方 CurseForge 公共 CDN 免登录直拉最新预编译 `.zip` 到缓存；
  3. 自动感知 C# 工程中的 `GenericModConfigMenu` 软依赖（`GmcmIntegration.g.cs` / `GetApi`），在 `--isolated` 测试时自动挂载 GMCM！

常用别名：
  `cp` (Pathoschild.ContentPatcher), `gmcm` (spacechase0.GenericModConfigMenu), `spacecore` (spacechase0.SpaceCore),
  `ftm` (Esca.FarmTypeManager), `sve` (FlashShifter.StardewValleyExpandedCP), `automate`, `lookupanything`, `stardewhack`, `kokoro`

示例：
  sdv-dev deps list gmcm
  sdv-dev deps add gmcm --optional --no-ref --project d:\myProject\MyMod
  sdv-dev deps api gmcm
  sdv-dev deps add spacecore --project d:\myProject\MyMod");
                    break;

                case "input":
                case "pad":
                case "key":
                case "keys":
                case "gamepad":
                    Console.WriteLine(@"# sdv-dev input / pad — 无焦点真实键鼠 / 农具蓄力 / 鼠标悬停 Tooltip / 手柄组合键与焦点跳转模拟

用法：
  sdv-dev pad --press <Btn1[,Btn2:Ticks,...]> [--interval-ticks 4] [--out <shot.png>]
      手柄专用快捷入口（自动启用手柄控制模式、同步写入底层 `GamePadState` 扳机/摇杆/肩键状态，且单字母 `A`/`B`/`X`/`Y` 自动映射为手柄 ABXY！）：
      - 组合键唤起自定义菜单与翻页：`sdv-dev pad --press ""LT+LeftStick,LB,RB,DPadDown,A""`
      - 长按手柄键测试滑块连发：`sdv-dev pad --hold DPadRight --ticks 35`
  sdv-dev input --hold <Button[+Button2]> [--ticks 30] [--aim-tile <x,y>] [--out <shot.png>]
      在进程内按帧注入持续按键（完全不抢玩家桌面键鼠焦点，兼容 `--background` 离屏窗口！）：
      - 真实物理走动/冲刺/碰撞/踩传送点：`sdv-dev input --hold W --ticks 30` 或 `--hold ""LeftShift+D"" --ticks 25`
      - 农具长按蓄力与释放：`sdv-dev input --aim-tile 65,16 --hold C --ticks 48`（记录 `maxToolPowerReached` 并自动跑完收招帧）
  sdv-dev input --move <uiX,uiY> [--ticks 4] [--click left|right] [--scroll -120] [--out <hover.png>]
      注入虚拟鼠标坐标触发 SMAPI `CursorMoved` 与菜单 `performHoverAction(x, y)`，抓回 `hoverText`、`hoverTitle`、`hoveredItem`！

常用按键与手柄简写名（兼容全部 SMAPI `SButton`）：
  手柄：`LT`, `RT`, `LB`, `RB`, `L3`/`LS`/`LeftStick`, `R3`/`RS`/`RightStick`, `DPadUp`/`Down`/`Left`/`Right`, `A`/`B`/`X`/`Y` (`ControllerA..Y`), `Start`, `Back`, `LStickUp/Down/Left/Right`
  键鼠：`W`,`A`,`S`,`D`, `C`(工具), `X`(交互), `E`/`Escape`(菜单), `LeftShift`, `MouseLeft`, `MouseRight`");
                    break;

                case "tilesheet":
                case "map-inspect":
                case "map-render":
                case "map-prefab":
                case "map-extract":
                case "map-stamp":
                case "map-autotile":
                case "map-check":
                case "map-find-space":
                case "maps":
                    Console.WriteLine(@"# sdv-dev 地图与贴图全套制作/检视/离线预览工具链

1. 贴图编号网格导出与原版地图检视（无 `Content (unpacked)` 时自动按需直读 `Content\*.xnb`）：
   sdv-dev tilesheet Maps/island_tilesheet_1 --grid --out sheet_grid.png
   sdv-dev map-inspect IslandSouth --rect 14,32,8,6 [--full]
   - 传 `--rect` 时默认精简输出局部图块、局部 Warp/光源与实际引用的 TileSheet（需全图元数据再加 `--full`）。

2. 免进游戏 1 秒离线渲染 `.tmx` 与 Content Patcher `EditMap` 补丁叠加预览：
   sdv-dev map-render assets/CoralBay.tmx --out preview.png --season summer --debug-overlay
   sdv-dev map-render Maps/Town --cp d:\myProject\MyCpMod --auto-crop --debug-overlay --out town_patch.png
   - `--cp <ModDir>` 自动解析 `content.json` 中的 `EditMap`（PatchMap / MapTiles / MapProperties / AddWarps）叠到原版底图；加 `--auto-crop` 自动裁切变更包围盒区域；
   - `--debug-overlay` 图例：红色=不可通行阻挡，蓝色=`Water=T` 水波纹格，绿色=Warp 传送点，黄色=Action/TouchAction，青色=光源。

3. 原版跨层预制件抠取与盖章（自动处理 Back2/Buildings/Front/AlwaysFront、动画帧与属性）：
   sdv-dev map-prefab --list
   sdv-dev map-extract IslandSouth --rect 38,23,4,6 --out palm.prefab.json
   sdv-dev map-stamp assets/CoralBay.tmx --prefab @island-palm --at 12,8
   - 默认不覆盖 `Back` 地板层（防止草地种棕榈树带出黄沙底），需要地板时加 `--include-back`。

4. 字符地形网格自动拼块（自动海岸湿沙过渡 + 13 帧动态海浪 + 草沙边缘）：
   sdv-dev map-autotile --spec terrain.txt --out assets/CoralBay.tmx --theme island
   - 字符图例：`W`=海水, `S`=沙滩, `G`=草地, `P`=木栈桥(无水面渗透), `C`=悬崖岩壁, `D`=土路。

5. `.tmx` 静态深度体检与实机空地扫描（防 SVE/CP 冲突）：
   sdv-dev map-check assets/CoralBay.tmx --entry 15,2
   sdv-dev map-find-space Beach --size 5x4 --near 40,20");
                    break;

                case "warp":
                case "wait":
                case "sleep":
                case "reload-assets":
                    Console.WriteLine(@"# sdv-dev warp / reload-assets — 实机瞬移（自带进图剧情锁清理与节庆封路绕过）与着色器/地图/贴图 0.2s 免重启热刷

用法：
  sdv-dev warp <LocationName> [x] [y] [--facing 0..3] [--skip-events | --allow-events] [--bypass-festival | --no-bypass-festival]
  sdv-dev wait [--ticks 20 | --ms 500 | --until-ready]
  sdv-dev reload-assets [--project <ModDir>] [--assets <Asset1,Asset2>] [--no-reload-map]

说明：
  - `warp` 执行前自动清掉残留状态锁（`killScreen` 昏迷黑屏、半途 `_isWarping`、`fadeToBlack`、`globalFade`）；测试沙盒/带坐标切图时默认自动绕过节庆封路（如春 13 蛋蛋节 `""今天的节庆还在布置""`，并在返回 JSON 标记 `""isFestivalDay"": true`）；落地后核验目标地点（被结界改道标 `""redirected"": true`，传送未生效返回 `""ok"": false` 绝不假成功）；
  - `wait` 用于纯推进指定游戏帧数或等待切图渐隐结束（`--until-ready`）；
  - 只改了 `.fx` 着色器、`.tmx` 地图或 `.png`/`.json` 时优先用 `reload-assets --project <ModDir>`，无需重启游戏！");
                    break;

                case "eval":
                    Console.WriteLine(@"# sdv-dev eval — SMAPI 主线程实时动态 C# 求值（支持 --stdin 免转义与顶层 using）

用法：
  @'
  using xTile.Layers;
  var tile = Location.Map.GetLayer(""Buildings"")?.Tiles[10, 12];
  return new { loc = Location.NameOrUniqueName, hasBuildingTile = tile != null };
  '@ | sdv-dev eval --stdin
  sdv-dev eval --file <script.cs>
  sdv-dev eval --code ""<C#表达式或语句>""  (别名 `-c`)
  sdv-dev eval ""<简单无引号表达式>""

特性与防踩坑提示：
  - 推荐在 PowerShell 中用 `@' ... '@ | sdv-dev eval --stdin` 管道传入代码，彻底避免命令行双引号被剥离！
  - 严禁手写 `eval` 只改 `Game1.options.desiredBaseZoomLevel` 调视野（未同步重建 `@Game1.screen` 会导致画面右侧出现假 UV 撕裂线）——切缩放请直接用 `sdv-dev world --zoom 0.8` 或 `screenshot --zoom 0.8`！
  - 实时修改模组配置请优先用 `sdv-dev config <ModId> --set Key=Val`（或 `--reset`），模拟键鼠/手柄请用 `sdv-dev input`！
  - 脚本顶部的 `using ...;` 会自动提升到编译单元顶层；已默认预置 `StardewValley.*`、`StardewModdingAPI.*`、`Microsoft.Xna.Framework(.Graphics)`、`xTile.*`、`System.Text` 与当前活跃 Mods 目录中所有模组 DLL；
  - 内置变量：`Helper` (`IModHelper`), `Monitor` (`IMonitor`), `Player` (`Farmer`), `Location` (`GameLocation`)。");
                    break;

                case "reload":
                case "hot-reload":
                case "hotreload":
                    Console.WriteLine(@"# sdv-dev reload — 零重启双层 C# 模组热更新 + .fx 着色器内存热刷 + Content Patcher 热重载

用法：
  sdv-dev reload --project <ModDir> [--tier auto|patch|remount] [--full-reload] [--dry-run] [--assets <A,B>] [--reload-map]
  sdv-dev reload <ModDir>                                              支持直接传模组目录位置参数（`--dry-run` 可免开游戏离线预演热更分层与补丁编译）

双层 C# 零重启热更机制（默认 `--tier auto` 自动识别并路由）：
  1. Tier 1 (`--tier patch`，~0.15s 原地函数热补丁，100% 状态保留)：
     - 触发条件：仅修改了实例/静态方法函数体（含普通方法、渲染循环、`[HarmonyPrefix]`/`[HarmonyPostfix]` 补丁逻辑）或新增了辅助函数，且未增删类/字段/`ModConfig` 属性/未改动 `Mod.Entry` 事件绑定；
     - 效果：`ModEntry` 实例、`PerScreen` GPU `RenderTarget2D` 显存缓冲、当前正打开的自定义 `IClickableMenu` 菜单与世界状态 **100% 原地保留不丢失**，新逻辑下一帧立即生效！
  2. Tier 2 (`--tier remount` 或 `--full-reload`，~0.3s 可回收 ALC 全实例重挂载)：
     - 触发条件：新增了类/菜单、新增了字段或 `ModConfig` 配置项、修改了 `Entry()` 事件注册、或新增/修改了 `[HarmonyPatch]` 特性时自动升级；
     - 效果：在主线程自动解绑旧模组的全部 Harmony 补丁、清理 SMAPI `EventManager` 事件订阅与 `CommandManager` 控制台命令、注销旧 GMCM 菜单，在 `CollectibleAssemblyLoadContext` 中无文件锁重装新实例并定向重放 `GameLaunched -> SaveLoaded -> DayStarted`！
  3. 安全闸门：先在内存完成 `.fx` 编译、全量 C# 编译、Harmony 补丁静态验签与 `check`；任何语法或签名错误均在触碰运行中游戏前直接中止，原游戏毫发无损！");
                    break;

                case "start":
                case "restart":
                case "window":
                case "win":
                case "live":
                case "saves":
                case "stop":
                case "menu":
                case "ui":
                case "ui-click":
                case "player":
                case "cmd":
                case "logs":
                    Console.WriteLine(@"# sdv-dev 实机生命周期、窗口前后台/无控制台控制、模组隔离 (--isolated) 与热重启

启动、宿主沙盒保活 (`--hold`)、窗口模式与热迭代：
  sdv-dev live                                                         无锁只读查看进程、窗口可见性与实时加载进度（即使 150s+ 大包 restart 期间也秒返 `state`/`elapsedSec` 与最新日志！）
  sdv-dev start --isolated [--project <dir>] [--window-mode windowed|borderless|fullscreen] [--maximize] [--vsync on|off] [--size WxH] [--no-console] [--background] [--hold] [--idle-timeout 25] --test-world
      - 在会回收子进程的 AI 沙盒终端中，推荐以宿主 `IsDaemon: true` 执行 `sdv-dev start ... --hold`（就绪后立即刷出 JSON 并驻留维持 Job Object 不断连，支持 `sdv-dev stop` 随时关闭；`--background` 模式默认 25 分钟无操作自动超时自退防僵尸进程！）；
      - 支持 `--window-mode`、`--maximize`（有边框窗口工作区最大化，保留标题栏与任务栏）与 `--vsync off`（避免高刷屏有边框窗口触发 Windows DWM 四分频锁帧，且不污染玩家个人 `startup_preferences`！）；
      - 加 `--no-console` **只显示星露谷游戏画面窗口、不弹 SMAPI 黑色控制台窗口**；加 `--background` 则移至屏幕外隐藏运行。
  sdv-dev window [--mode windowed|borderless|fullscreen] [--maximize] [--vsync on|off] [--size WxH] [--show | --background] [--no-console | --show-console] [--focus]
      无需重启游戏，运行中同帧原子切换窗口模式、工作区最大化（自动同步重建 `@Game1.screen`）、开关 VSync、调整分辨率，或秒切前后台/隐藏控制台！
  sdv-dev restart --project <dir> [--isolated | --full-mods] [--extra-mods Id1,Id2] [--no-console] [--same-desktop | --background] --test-world
      先执行 check+build（失败不关原游戏），通过后无锁暂存并在旧进程退出后自动替换 DLL；加载超过 10s 时实时向 stderr 输出心跳进度！
  sdv-dev reload --project <dir> [--tier auto|patch|remount]           零重启热更 C# 代码（0.15s 原地改方法体保状态 / 0.3s 结构变更自动重挂载）与 CP 包
  sdv-dev reload-assets --project <dir> --assets Maps/MyMap            免重启热刷 C#/CP 模组的地图与贴图资产
  sdv-dev config <ModId> [--get [Key] | --set Key=Val ...] [--no-save] 免重启 0.05 秒实时读写模组配置

游戏内检视、玩家无敌/加速开关、传送、截图与日志：
  sdv-dev player [--invincible on|off] [--speed +5|off] [--heal]       查看玩家状态，或一键开关锁血无敌与移速 Buff（跑怪区/大地图免手写 C#）
  sdv-dev wait [--ticks 20 | --until-ready]                            纯推进游戏帧或等待切图黑幕消退
  sdv-dev warp <Location> [x] [y] [--skip-events | --allow-events]     清锁瞬移至目标坐标（校验防假成功与结界重定向）
  sdv-dev screenshot [--at Loc:x,y] [--time 1630] [--godmode] --output <file.png>
  sdv-dev screenshot --tour ""Town:82,56@1630;IslandSouth:20,35@1200"" --output <tour.png>
  sdv-dev screenshot --ab-compare <ModId> --out <ab.png>               同机位一键生成「原版关闭 vs 模组开启」左右对比图
  sdv-dev screenshot --burst [4] [--interval-ticks 15] [--pan-test] --out <grid.png>
  sdv-dev player / sdv-dev ui / sdv-dev ui-click (--id|--match|--response|--close)
  sdv-dev cmd ""patch summary""                                          执行任意 SMAPI / CP / debug 控制台命令
  sdv-dev logs [--level Error|Warn] [--mod <Id>] [-n 40]               读取 SMAPI-latest.txt 日志
  sdv-dev menu / sdv-dev stop [--force]                                不保存退回标题或安全关闭游戏");
                    break;

                case "api":
                    Console.WriteLine(@"# sdv-dev api — 模糊搜索 C# 类、方法（含私有方法）、属性、字段与 SMAPI 事件

用法：
  sdv-dev api <keywords> [--kind class|method|property|event|field|constructor] [--asm sdv|smapi|gamedata|monogame|xtile|harmony|toolkit] [-n 15] [--json]

示例：
  sdv-dev api ""shop purchase""
  sdv-dev api ""RenderTarget2D"" --asm monogame
  sdv-dev api ""XnaDisplayDevice"" --asm xtile
  sdv-dev api ""SModHooks"" --asm smapi");
                    break;

                case "decompile":
                case "dec":
                    Console.WriteLine(@"# sdv-dev decompile — 覆盖 Stardew / SMAPI / MonoGame / xTile / Harmony 的实时 C# 反编译

用法：
  sdv-dev decompile <Type | Type.Member> [--lines 200] [--full] [--grep <pattern> [-C 15]] [-g <gamePath>]

示例：
  sdv-dev decompile StardewValley.Locations.Beach.resetLocalState
  sdv-dev decompile Game1.DrawWorld --grep lighting -C 12
  sdv-dev decompile SModHooks.OnRendered
  sdv-dev decompile XnaDisplayDevice");
                    break;

                case "shader":
                case "shader-compile":
                case "fx":
                    Console.WriteLine(@"# sdv-dev shader — 内置免安装 HLSL (.fx) -> MonoGame DesktopGL (.mgfxo) 编译器

用法：
  sdv-dev shader <file.fx | modProjectDir> [--out <file.mgfxo>] [--defines A=1;B=2] [--profile OpenGL|DirectX_11] [--debug]

说明：
  - 内嵌与星露谷 1.6 (MonoGame 3.8.0.1641) 字节码版本严格对齐的 `mgfxc` + `MojoShader` (MGFX v9 OpenGL)；
  - `sdv-dev build` 会自动把模组工程内全部 `*.fx` 编译为同名 `.mgfxo`，`sdv-dev check` 也会在编译前静态预检 HLSL 语法。");
                    break;

                case "config":
                case "mod-config":
                    Console.WriteLine(@"# sdv-dev config — 免重启 0.05 秒实时读取/修改/重置模组配置（兼容 C# SMAPI 模组与 CP 包）

用法：
  sdv-dev config <ModUniqueID> [--get [Key]]
  sdv-dev config <ModUniqueID> --set Key1=Val1 [Key2=Val2 ...] [--no-save]
  sdv-dev config <ModUniqueID> --reset [--no-save]

示例：
  sdv-dev config Author.LightingMod --get
  sdv-dev config Author.LightingMod --set SunsetWarmth=1.4 BloomIntensity=0.85
  sdv-dev config Author.LightingMod --reset");
                    break;

                case "screenshot":
                    Console.WriteLine(@"# sdv-dev screenshot — 实机截图、黑屏告警、单令造景、--tour 多站巡检拼图、A/B 对比与四宫格连拍

用法：
  sdv-dev screenshot [--mode screen|map] [--at <Loc[:x,y]>] [--time 1630] [--weather sun|rain] [--godmode] [--zoom 0.75] [--ui-overlay] --output <shot.png>
  sdv-dev screenshot --tour ""<Loc1[:x,y][@time]>;<Loc2[:x,y][@time]>..."" [--zoom 0.8] --output <tour_grid.png>
      多场景批量巡检：自动挂临时锁血无敌、逐站清状态锁与剧情锁并稳定抓拍，直出带站名/坐标/时间角标的 NxM 审片总览图与逐站亮度报告（亦支持 `--tour @stops.txt` 文件列表）！
  sdv-dev screenshot --ab-compare <ModId[:BoolProp]> [--ab-toggle <BoolProp>] [--at <Loc:x,y>] [--zoom 0.8] --output <ab_compare.png>
      同机位同时间自动切换目标模组开关（关闭截左图 -> 开启跑 2 ticks 截右图 -> 恢复原值），合成左右标注对比图！
  sdv-dev screenshot --burst [4] [--interval-ticks 15 | --interval-ms 250] [--pan <dx,dy> | --pan-test] [--zoom 0.8] --output <burst_grid.png>
      按固定游戏 Tick 间隔连续抓拍多帧（可选同步平滑平移镜头测残影/视差），自动合成带帧号与 Tick 角标的 2x2 时序四宫格 PNG！
  - 注：所有截图返回 JSON 均自带 `meanLuminance`、`isBlackFrame` 与 `stateFlags`（自动识别昏迷 `killScreen` 或黑幕渐隐并多等消退帧）；`--out` / `--output` / `-o` 通用。");
                    break;

                case "schema":
                    Console.WriteLine(@"# sdv-dev schema — 查询 1.6 GameData 数据表强类型定义

用法：
  sdv-dev schema [TypeOrAssetPath] [--list] [-n 5] [--json]

示例：
  sdv-dev schema --list
  sdv-dev schema Data/Locations
  sdv-dev schema Data/Machines");
                    break;

                case "data":
                    Console.WriteLine(@"# sdv-dev data — 中英文双语检索原版解包 JSON 数据

用法：
  sdv-dev data <中文名|英文名|条目ID> [--asset Data/AssetName] [-n 5] [--json]
  sdv-dev data --list-assets

示例：
  sdv-dev data IslandSouth --asset Data/Locations
  sdv-dev data 小桶 --asset Data/Machines
  sdv-dev data dwop --asset Audio/Cues
  sdv-dev data Music --asset Audio/Cues -n 20");
                    break;

                case "doc":
                case "docs":
                    Console.WriteLine(@"# sdv-dev doc — 全文检索开发文档、Wiki 与 1.6 游戏内建语法表

用法：
  sdv-dev doc <query> [--cat ContentPatcher|Wiki|GameStateQuery|TriggerAction|EventCommand|Harmony|SMAPI|GameData] [-n 4]
  sdv-dev doc --list [--cat <Category>]");
                    break;

                case "new":
                case "init":
                case "gen-gmcm":
                case "gmcm":
                case "check":
                case "validate":
                case "build":
                case "pack":
                case "package":
                    Console.WriteLine(@"# sdv-dev new / gen-gmcm / shader / check / build / pack — 工程与着色器构建、1.6 深度体检与发布打包

用法：
  sdv-dev new <cp|csharp> --name <ModName> [--author <Author>] [--out <ParentDir>]
  sdv-dev gen-gmcm [--project <ModDir>] [--config <ModConfig.cs>]
      基于 AST 解析 `ModConfig.cs` 属性（含 `SButton`/`KeybindList`）、注释与 `[Range]`，自动生成 `IGenericModConfigMenuApi.cs`、`GmcmIntegration.g.cs` 并增量补齐 `i18n/default.json` 与 `zh.json`！
  sdv-dev shader <file.fx | ModDir> [--out <file.mgfxo>] [--defines A=1;B=2] [--profile OpenGL|DirectX_11]
      内置免装 `mgfxc 3.8.0.1641` + `MojoShader` 将 `.fx` 编译为星露谷 1.6 DesktopGL 对齐的 `.mgfxo` 字节码（兼容中文路径与子目录 `#include`）。
  sdv-dev check [--project <ModDir>] [--json]
      执行 1.6 深度静态校验：
      - Content Patcher: `GameData` 强类型字段与 JSON 类型对账（含 `List<T>` 表与食谱斜杠表）、跨表物品/信件/Buff/任务 ID 外键断链与 `(O)`/`(BC)` 前缀核验、`GSQ`/`TriggerAction`/`Event` 语法及 XACT 音效拼写、NPC 日程/对话控制符/肖像 `64x64` 帧越界、`EditImage`/`SpriteIndex` 越界、`i18n` 双向漏译对账；
      - 着色器: 静态预编译校验全部 `*.fx` 的 HLSL 语法、OpenGL `ps_3_0`/`vs_3_0` 兼容性及漏编 `.mgfxo` 提醒；
      - C# SMAPI & MonoGame: `[HarmonyPatch]` 目标存在性/重载歧义/返回值与注入参数(`__instance`/`__result`/`___field`)静态验签、`Display.Rendered*` 内重复 `SpriteBatch.Begin` 崩溃、每帧无缓存 `new Texture2D/RenderTarget2D` 显存泄漏、离屏 `SetRenderTarget` 未还原、非预乘 `new Color(r,g,b,a)` 泛白及分屏静态变量隐患；
      - 地图: 全部 `.tmx` 尺寸、GID、Warp 与 BFS 孤岛检测。
  sdv-dev build [--project <ModDir>] [--deploy [--both | --single-target]] [--mods-path <Dir>] [--no-publicize]
      免装 .NET SDK 秒编 .NET 6.0 C# 模组并自动将工程内全部 `*.fx` 编译为 `.mgfxo`；加 `--deploy` 时默认无锁同步到真实 `<GamePath>\Mods` 及已存在的 `isolated-mods` 双端目录（免手写 `Copy-Item`）！
  sdv-dev pack [--project <ModDir>] [--out <Release.zip>] [--skip-check]
      编译 + 全量静态校验通过后，生成纯 ASCII 英文顶层目录 `<ModName>/manifest.json`、剔除全部源码/`.fx`/PDB/临时配置的标准发布压缩包并输出 SHA256。
  sdv-dev publish <Release.zip> [--changelog ""<更新日志>"" | -F <notes.md>] [--description ""<=255字简述""] [--dry-run]
      将指定 `.zip` 成品包通过官方 Nexus Mods Upload API v3 原样直传发版（不二次编译或体检，详情见 `sdv-dev help publish`）。");
                    break;

                case "publish":
                case "nexus-publish":
                    Console.WriteLine(@"# sdv-dev publish — Nexus Mods 官方 API v3 指定 `.zip` 免浏览器/免人机验证直传发版 (1 -> N)

首次配置 API Key（只需执行一次，保存在 `~/.local/share/sdv-dev/config.json`，也可设环境变量 `NEXUS_API_KEY`）：
  sdv-dev publish --set-key <YOUR_PERSONAL_API_KEY>
  sdv-dev publish --key-status                         查看当前已配置的 API Key 状态（脱敏显示）
  sdv-dev publish --clear-key                          清除本地保存的 API Key
  - 获取位置：登录 nexusmods.com -> 头像 Site Preferences -> API Access -> Personal API Key。

指定 `.zip` 成品包直传更新用法（不触发编译或静态检查，原样上传指定压缩包）：
  sdv-dev publish <Archive.zip> --dry-run              不上传文件，仅只读解析 `.zip` 包内 `manifest.json` + 预检远端 Nexus 更新链
  sdv-dev publish <Archive.zip> --changelog ""修复姜岛水面着色器 UV；优化日落色温""
  sdv-dev publish --zip <Archive.zip> --changelog-file CHANGELOG_4.1.0.md [--description ""Natural lighting & water shader""]

完整闭环与参数说明：
  1. 职责解耦：先用 `sdv-dev pack <ModDir>`（或你自己的打包流程）生成最终 `.zip`，再将 `.zip` 路径传给 `sdv-dev publish` 原样上传，绝不二次编译、重跑静态检查或篡改包体；
  2. 直接从 `.zip` 包内的 `manifest.json` 只读提取 `""UpdateKeys"": [""Nexus:56176""]` 与 `""Version""`（亦可用 `--nexus-id <id>` / `--version <ver>` 显式指定），向官方 API v3 换取全局 `mod_id` 并自动定位 `main` 主文件更新链 `file_id`（若远端版本已相同则默认拦截防重传，可用 `--force` 覆盖）；
  3. 走 S3 预签名分片直传 -> `finalise` -> 轮询 `available` -> 发布新文件版本，默认开启归档旧版（`--no-archive` 可关闭）并同步更新模组主页版本号（`--no-update-version` 可关闭）；
  4. 若传入 `--changelog` (`-m`) 或 `--changelog-file` (`-F`)，自动追加至 N 网 Logs 更新日志页；`--description` (`-d`) 为文件卡片简述（官方上限 255 字符）；支持 `--category main|optional|miscellaneous`、`--file-id` 与 `--new-file`。");
                    break;

                case "sprite":
                case "sprite-check":
                    Console.WriteLine(@"# sdv-dev sprite — 物品/建筑/NPC 动作帧与肖像表情格切分体检与预览

用法：
  sdv-dev sprite <PngOrAsset> [--preset auto|object|craftable|npc|portrait] [--cell <WxH>] [--out <preview.png>] [--zoom 4] [--no-bbox]

说明：
  - 自动识别肖像 (`64x64`，标注 Neutral/Happy/Sad/Unique/Blush/Angry)、NPC 行走表 (`16x32`，标注 Down/Right/Up/Left 与中轴线偏移警告)、大件 (`16x32`) 与普通物品 (`16x16`)；
  - 检测贴图尺寸整除性、统计每个非空帧的紧致像素包围盒 (`contentBounds`) 与水平居中偏移，导出带棋盘格透明底的编号网格预览图。

示例：
  sdv-dev sprite Portraits/Abigail --out abigail_portrait_grid.png
  sdv-dev sprite Characters/Abigail --out abigail_walk_grid.png
  sdv-dev sprite assets/custom_machines.png --preset craftable --out machines_grid.png");
                    break;

                case "asset":
                case "asset-inspect":
                case "harmony":
                case "harmony-inspect":
                case "profile":
                case "bench":
                case "fps":
                    Console.WriteLine(@"# sdv-dev bench / profile / asset / harmony — 原生帧率与渲染耗时压测、热点采样、资产追踪与 IL 透视

用法：
  sdv-dev bench [--ticks 300 | --seconds 5] [--walk-dir right|left|up|down|circle] [--zoom 1.05] [--godmode]
      在游戏进程内直接采样 `Game1._draw`、`Game1._update` 与 OpenGL `GraphicsDevice.Present()` 精确微秒耗时，不受外部管道延迟干扰：
      - 直接输出 `{ avgFps, onePercentLowFps, frameMs, drawMs, updateMs, presentWaitMs, p95PresentWaitMs, windowMode, vsyncEnabled, isWindowActive, hotReloadGeneration, bottleneck, warnings }`；
      - 自动识别 `PRESENT_OR_VSYNC_STALL`（高刷屏有边框窗口 DWM VSync 分频锁帧 vs GPU 带宽饱和）、`DRAW_BOUND`、`UPDATE_BOUND`、后台失焦限帧与热补丁脏态提示！
  sdv-dev profile [--seconds 5] [--top 12]
      按需动态注入临时计时探针（采样完立即 `UnpatchAll`，平时 0 开销）：输出耗时最高的 Top N SMAPI 事件回调与 Harmony 补丁方法！
  sdv-dev asset <TargetAsset> [--key <EntryKeyOrKeyword>] [--export <out.json|out.png>] [--cp-trace] [-n 10]
      读取实机经 Content Patcher / C# `AssetRequested` 合并后的最终运行时数据表、地图信息或合成贴图（`--cp-trace` 输出补丁生效链）。
  sdv-dev harmony [<TypeOrMethodKeyword>] [--mod <OwnerUniqueID>] [--il] [-n 40]
      实时列出 `0Harmony` 已挂载的全部补丁方法；加 `--il` 导出打完所有 Transpiler 后的最终 IL 指令流与模组归属！

示例：
  sdv-dev bench --ticks 300 --walk-dir right --zoom 1.05
  sdv-dev profile --seconds 5 --top 10
  sdv-dev asset Data/Objects --key Wine --cp-trace
  sdv-dev harmony ShopMenu.tryToPurchaseItem --il");
                    break;

                case "interact":
                    Console.WriteLine(@"# sdv-dev interact — 世界地块/机器/NPC/农具交互原语（免手写 eval 跑完投放->投料->收获闭环）

用法：
  sdv-dev interact --place <ItemId> <x,y> [--no-move] [--screen host|farmhand]
      在目标格摆放机器/家具/物品（如 `--place ""(BC)12"" 12,14` 摆小桶）
  sdv-dev interact --drop-in <ItemId[:数量[:品质]]> <x,y>
      向目标格的机器或建筑投料（如 `--drop-in ""(O)258"" 12,14` 塞蓝莓进小桶，返回产物 ID 与剩余分钟数）
  sdv-dev interact --right-click [<x,y>]
      自动站到目标格旁面向目标触发原版 `checkAction`（收获已就绪机器产物并输出背包增量、与 NPC 对话、打开商店柜台或开门）
  sdv-dev interact --use-tool <Hoe|Pickaxe|Axe|WateringCan|Scythe|ItemId> <x,y> [--power 1]
      面向目标格挥动农具或武器（水壶缺水时自动补满）

标准机器全链路自测示例（零手写 eval）：
  sdv-dev interact --place ""(BC)12"" 12,14
  sdv-dev interact --drop-in ""(O)258"" 12,14
  sdv-dev world --advance-days 7
  sdv-dev interact --right-click 12,14");
                    break;

                case "event-play":
                case "event":
                case "world":
                case "env":
                case "weather":
                case "mp":
                case "multiplayer":
                    Console.WriteLine(@"# sdv-dev env / world / event-play / mp — 环境天气雷电控制、确定性世界推进、剧情排演与分屏联调

1. 环境、天气、季节与雷暴闪电定格 (`env` / `world`，同参数亦可直接挂在 `screenshot` 上！)：
   sdv-dev env --weather sun|rain|storm|wind|snow|greenrain [--time 1930] [--season summer]
   sdv-dev env --weather storm --time 2000 --flash 0.95         定格雷暴闪电高光瞬间（每帧自动维持 `flashAlpha` 不衰减，`--flash off` 关闭）
   sdv-dev screenshot --at Town:28,67 --weather storm --time 2030 --flash 0.95 --out storm_flash.png
   sdv-dev world --zoom 0.80                                    安全调整镜头缩放并同步重建 `@Game1.screen` 缓冲防右侧 UV 撕裂
   sdv-dev world --season fall --day 15 --money 50000 --refill
   sdv-dev world --friendship Abigail:1000 --add-item (O)74:5:4 --mail MyMod_Letter
   sdv-dev world --advance-days 3 [--save]                      驱动真实的 `Game1.NewDay` 跨夜结算管线

2. 剧情事件实时沙盒 (`event-play`)：
   sdv-dev event-play <Location> <EventId> [--keep-seen]        自动移除已读标记、切图并无视前置条件拉起原版/Mod 剧情
   sdv-dev event-play --status | --step | --skip                查看当前指令/演员坐标、单步推进对话或跳过卡死剧情

3. 本地分屏联机双端测试 (`mp` + `--screen`)：
   sdv-dev mp status / sdv-dev mp add-farmhand / sdv-dev mp remove-farmhand [--screen 1]");
                    break;

                case "checkpoint":
                case "cp-save":
                case "schedule-check":
                case "schedule":
                    Console.WriteLine(@"# sdv-dev checkpoint / schedule-check — 测试档秒级时光机快照与 NPC 日程寻路实机推演

1. 测试档状态快照时光机 (`checkpoint`)：
   sdv-dev checkpoint save <快照名>        将当前世界所有机器/作物进度、玩家背包、时间与精确站位秒存为命名快照
   sdv-dev checkpoint load <快照名>        随时（即使改完 C# 代码冷重启后）1 秒回档到该快照的精确分钟与坐标反复测分支！
   sdv-dev checkpoint list                 离线列出所有已保存的测试快照
   sdv-dev checkpoint delete <快照名>      删除指定快照

2. NPC 日程寻路实机推演 (`schedule-check`)：
   sdv-dev schedule-check <NpcName> [--key spring]
   直接调用原版 `NPC.parseMasterSchedule` 实机跑完该 NPC 所有日程段的跨图寻路，瞬间揪出不可达目标格或断链 Warp！");
                    break;

                default:
                    PrintHelp(null);
                    break;
            }
        }

        #endregion

        private static readonly HashSet<string> GlobalKnownOptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "--ab", "--ab-compare", "--ab-toggle", "--action", "--add-item", "--advance-days", "--aim-tile", "--all-mods", "--allow-events", "--api-base", "--api-key", "--asm", "--asset", "--assets", "--at", "--author", "--auto-crop",
            "--background", "--both", "--burst", "--button", "--bypass-festival", "--cat", "--category", "--cell", "--changelog", "--changelog-file", "--clear", "--clear-key", "--click", "--close", "--code", "--code-b64", "--cold", "--config", "--context", "--cp", "--cp-trace", "--crop",
            "--day", "--days", "--db", "--debug-overlay", "--debug", "--defines", "--deploy", "--description", "--docs-only", "--docs-out", "--drop-in", "--dropin", "--dry-run",
            "--entry", "--export", "--extra-mods", "--facing-up", "--facing", "--file", "--file-id", "--file-name", "--flash", "--focus", "--force", "--friendship", "--full-mods", "--full-reload", "--full",
            "--game-domain", "--game-path", "--gamepad", "--get", "--github", "--give", "--godmode", "--grep", "--grid", "--headless", "--heal", "--help", "--hide", "--hide-console", "--hold", "--hover", "--id", "--idle-timeout", "--il", "--include-back", "--instructions", "--interval-ms", "--interval-ticks", "--invincible", "--isolated",
            "--json", "--keep-cjk-folder", "--keep-events", "--keep-old", "--keep-seen", "--keep-window", "--key", "--key-status", "--keys", "--kind", "--layer", "--level", "--limit", "--lines", "--list-assets", "--list",
            "--mail", "--match", "--maximize", "--min-version", "--mod", "--mode", "--mods-path", "--money", "--move", "--ms", "--name", "--near", "--new-file", "--new-test-save", "--nexus-id",
            "--no-archive", "--no-back", "--no-bbox", "--no-bypass-festival", "--no-console", "--no-focus", "--no-move", "--no-publicize", "--no-ref", "--no-reload-map", "--no-save", "--no-update-version", "--no-window", "--off", "--offline", "--optional",
            "--out", "--output", "--pan", "--pan-test", "--place", "--power", "--prefab", "--preset", "--press", "--profile", "--project", "--rect", "--refill", "--reload-map",
            "--reset", "--reset-test-world", "--response", "--right-click", "--same-desktop", "--save", "--scale", "--screen", "--script-b64", "--script", "--scroll", "--search",
            "--season", "--seconds", "--set", "--set-key", "--settle-ticks", "--show", "--show-console", "--show-paths", "--single-target", "--size", "--skip-check", "--skip-events", "--skip", "--spec", "--speed", "--status", "--stdin", "--step",
            "--tail", "--tap", "--target", "--test-world", "--theme", "--ticks", "--tier", "--tile-size", "--time", "--timeout", "--tool", "--top", "--tour", "--trace",
            "--ui", "--ui-overlay", "--unpack", "--until-ready", "--use-tool", "--version", "--visible", "--vsync", "--walk", "--walk-dir", "--weather", "--window-mode", "--with-mods", "--xy", "--year", "--zip", "--zoom",
            "-a", "-c", "-C", "-d", "-e", "-f", "-F", "-g", "-h", "-k", "-l", "-m", "-n", "-o", "-p", "-r", "-s", "-t", "-w", "-y", "-z", "-"
        };

        // 纯布尔开关集合（其余出现在 GlobalKnownOptions 中的选项均携带后置参数值，校验时需跳过其紧跟的值参数，防止 `--changelog "- Fixed..."` 或 `-c "-x"` 被误判为未知开关）
        private static readonly HashSet<string> GlobalPureBooleanFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "--all-mods", "--allow-events", "--auto-crop", "--background", "--both", "--bypass-festival", "--clear", "--clear-key", "--close",
            "--cold", "--cp-trace", "--debug", "--debug-overlay", "--deploy", "--docs-only", "--dry-run", "--facing-up",
            "--focus", "--force", "--full", "--full-mods", "--full-reload", "--godmode", "--grid", "--headless", "--heal", "--help", "-h",
            "--hide", "--hide-console", "--il", "--include-back", "--instructions", "--isolated", "--json",
            "--keep-cjk-folder", "--keep-events", "--keep-old", "--keep-seen", "--keep-window", "--key-status",
            "--list", "--list-assets", "--maximize", "--new-file", "--new-test-save", "--no-archive", "--no-back", "--no-bbox", "--no-bypass-festival",
            "--no-console", "--no-focus", "--no-move", "--no-publicize", "--no-ref", "--no-reload-map", "--no-save",
            "--no-update-version", "--no-window", "--off", "--offline", "--optional", "--pan-test", "--refill",
            "--reload-map", "--reset", "--reset-test-world", "--same-desktop", "--save", "--show", "--show-console",
            "--show-paths", "--single-target", "--skip", "--skip-check", "--skip-events", "--status", "--stdin",
            "--step", "--test-world", "--trace", "--ui", "--ui-overlay", "--unpack", "--until-ready", "--visible"
        };

        private static readonly Dictionary<string, string> SemanticOptionSynonyms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["--only"] = "`--project <ModDir>` (with `--isolated`) or `--extra-mods <UniqueID>`",
            ["--only-mod"] = "`--project <ModDir>` (with `--isolated`) or `--extra-mods <UniqueID>`",
            ["--mods"] = "`--extra-mods <Id1,Id2>` or `--mods-path <Dir>`",
            ["--extra-mod"] = "`--extra-mods`",
            ["--with-mod"] = "`--extra-mods`",
            ["--bg"] = "`--background`",
            ["--fg"] = "`--visible` or `--show`",
            ["--dir"] = "`--project`",
            ["--mod-dir"] = "`--project`",
            ["--path"] = "`--project` or `--out`",
            ["--lightning"] = "`--flash <0..1>` (or `--weather storm`)",
            ["--thunder"] = "`--weather storm` (and `--flash 0.95`)",
            ["--god"] = "`--godmode` or `--invincible`",
            ["--god-mode"] = "`--godmode` or `--invincible`",
            ["--festival"] = "`--bypass-festival`",
            ["--skip-festival"] = "`--bypass-festival`",
            ["--ignore-festival"] = "`--bypass-festival`",
            ["--buttons"] = "`--press` or `--hold`",
            ["--btn"] = "`--press` or `--hold`",
            ["--direction"] = "`--walk-dir`",
            ["--dir-walk"] = "`--walk-dir`",
            ["--remount"] = "`--tier remount` or `--full-reload`",
            ["--hot"] = "`--tier patch`",
            ["--maximized"] = "`--maximize`",
            ["--no-vsync"] = "`--vsync off`",
            ["--borderless"] = "`--mode borderless` (on `window`) or `--window-mode borderless` (on `start`)",
            ["--fullscreen"] = "`--mode fullscreen` (on `window`) or `--window-mode fullscreen` (on `start`)",
            ["--windowed"] = "`--mode windowed` (on `window`) or `--window-mode windowed` (on `start`)"
        };

        private static void ValidateNoUnknownGlobalFlags(string cmd, string[] args)
        {
            bool holdIsBooleanHere = cmd == "start" || cmd == "restart";
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (!a.StartsWith("-", StringComparison.Ordinal) || a.Length == 1 || char.IsWhiteSpace(a[1]))
                    continue;
                // Allow negative numbers like `-100` or `-4`
                if (double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                    continue;
                if (!GlobalKnownOptions.Contains(a))
                {
                    string hint = BuildOptionSuggestionHint(a, GlobalKnownOptions);
                    throw new ArgumentException($"Unknown option `{a}` for `sdv-dev {cmd}`.{hint} Run `sdv-dev {cmd} --help` to view valid options.");
                }

                bool isPureBool = GlobalPureBooleanFlags.Contains(a) ||
                    (holdIsBooleanHere && a.Equals("--hold", StringComparison.OrdinalIgnoreCase));

                // 若该选项携带参数值且下一个 token 不是已知长开关（如 `--changelog "- Fixed..."`），跳过其值 token
                if (!isPureBool && i + 1 < args.Length && !GlobalKnownOptions.Contains(args[i + 1]))
                {
                    i++;
                }
            }
        }

        private static void EnsureCommandOptions(string cmd, string[] args, string[] valueOptions, params string[] booleanFlags)
        {
            var valSet = new HashSet<string>(valueOptions, StringComparer.OrdinalIgnoreCase);
            var allowed = new HashSet<string>(valueOptions, StringComparer.OrdinalIgnoreCase);
            foreach (var bf in booleanFlags)
                allowed.Add(bf);

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (!a.StartsWith("-", StringComparison.Ordinal) || a.Length == 1 || char.IsWhiteSpace(a[1]))
                    continue;
                if (double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                    continue;
                if (!allowed.Contains(a))
                {
                    string hint = BuildOptionSuggestionHint(a, allowed);
                    throw new ArgumentException($"Option `{a}` is not supported by `sdv-dev {cmd}`.{hint} Run `sdv-dev {cmd} --help` to view valid options.");
                }

                if (valSet.Contains(a) && i + 1 < args.Length && !allowed.Contains(args[i + 1]))
                {
                    i++;
                }
            }
        }

        private static string BuildOptionSuggestionHint(string unknownOpt, IEnumerable<string> candidates)
        {
            if (SemanticOptionSynonyms.TryGetValue(unknownOpt, out string? semantic))
                return $" Did you mean {semantic}?";

            string? fuzzy = FindBestCandidate(unknownOpt, candidates.Where(c => c.Length >= 3));
            if (fuzzy != null)
                return $" Did you mean `{fuzzy}`?";

            return string.Empty;
        }

        private static string? FindBestCandidate(string input, IEnumerable<string> candidates)
        {
            string normIn = input.Trim().ToLowerInvariant().TrimStart('-');
            if (normIn.Length == 0)
                return null;

            string? best = null;
            int bestScore = int.MaxValue;

            foreach (var cand in candidates)
            {
                string normCand = cand.Trim().ToLowerInvariant().TrimStart('-');
                if (normCand.Length == 0)
                    continue;

                if (normCand.Contains(normIn, StringComparison.Ordinal) || normIn.Contains(normCand, StringComparison.Ordinal))
                {
                    int lenDiff = Math.Abs(normCand.Length - normIn.Length);
                    if (lenDiff < bestScore)
                    {
                        bestScore = lenDiff;
                        best = cand;
                    }
                    continue;
                }

                int dist = ComputeLevenshteinDistance(normIn, normCand);
                int threshold = normIn.Length <= 4 ? 1 : (normIn.Length <= 7 ? 2 : 3);
                if (dist <= threshold && dist < bestScore)
                {
                    bestScore = dist;
                    best = cand;
                }
            }

            return best;
        }

        private static int ComputeLevenshteinDistance(string a, string b)
        {
            int n = a.Length, m = b.Length;
            int[,] dp = new int[n + 1, m + 1];
            for (int i = 0; i <= n; i++) dp[i, 0] = i;
            for (int j = 0; j <= m; j++) dp[0, j] = j;
            for (int i = 1; i <= n; i++)
            {
                for (int j = 1; j <= m; j++)
                {
                    int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    dp[i, j] = Math.Min(Math.Min(dp[i - 1, j] + 1, dp[i, j - 1] + 1), dp[i - 1, j - 1] + cost);
                }
            }
            return dp[n, m];
        }

        private static bool HasFlag(string[] args, params string[] names) =>
            args.Any(a => names.Any(n => a.Equals(n, StringComparison.OrdinalIgnoreCase)));

        private static string? GetOption(string[] args, params string[] names)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (names.Any(n => args[i].Equals(n, StringComparison.OrdinalIgnoreCase)))
                    return args[i + 1];
            }
            return null;
        }

        private static int GetIntOption(string[] args, string name1, string name2, int defaultValue)
        {
            string? val = GetOption(args, name1, name2);
            return int.TryParse(val, out int parsed) && parsed >= 0 ? parsed : defaultValue;
        }

        private static List<string> GetPositionalList(string[] args, params string[] optionsWithValues)
        {
            var optSet = new HashSet<string>(optionsWithValues, StringComparer.OrdinalIgnoreCase);
            var parts = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (optSet.Contains(a))
                {
                    i++;
                    continue;
                }
                if (a.StartsWith("-", StringComparison.Ordinal))
                    continue;
                parts.Add(a);
            }
            return parts;
        }

        private static string GetPositionalQuery(string[] args, params string[] optionsWithValues) =>
            string.Join(" ", GetPositionalList(args, optionsWithValues)).Trim();

        private static List<string> ParseCsvList(string? raw) =>
            string.IsNullOrWhiteSpace(raw)
                ? new List<string>()
                : raw!.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();

        private static (int X, int Y)? ParsePoint2(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            var p = raw!.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length == 2 && int.TryParse(p[0], out int x) && int.TryParse(p[1], out int y))
                return (x, y);
            return null;
        }

        private static (int X, int Y, int W, int H)? ParseRect4(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            var p = raw!.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length == 4 &&
                int.TryParse(p[0], out int x) &&
                int.TryParse(p[1], out int y) &&
                int.TryParse(p[2], out int w) &&
                int.TryParse(p[3], out int h))
            {
                return (x, y, w, h);
            }
            return null;
        }
    }
}
