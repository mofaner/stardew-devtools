using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SdvKb.Live;
using SdvKb.Maps;
using SdvKb.Validation;

namespace SdvKb
{
    public static partial class CliApp
    {
        private static readonly Dictionary<string, CommandSpec> MapSubcommands = new Dictionary<string, CommandSpec>(StringComparer.OrdinalIgnoreCase)
        {
            ["inspect"] = new("map inspect", (a, _) => RunMapInspect(a),
                valueOptions: new[] { "--game-path", "--rect", "--layer" },
                booleanFlags: new[] { "--full" }),
            ["render"] = new("map render", (a, _) => RunMapRender(a),
                valueOptions: new[] { "--game-path", "--out", "--season", "--zoom", "--cp", "--rect" },
                booleanFlags: new[] { "--debug-overlay", "--show-paths", "--auto-crop" }),
            ["check"] = new("map check", (a, _) => RunMapCheck(a),
                valueOptions: new[] { "--game-path", "--entry" },
                booleanFlags: new[] { "--json" }),
            ["find-space"] = new("map find-space", (a, _) => RunMapFindSpace(a),
                valueOptions: new[] { "--size", "--near", "--limit" }),
            ["prefab"] = new("map prefab", (a, _) => RunMapPrefab(a), allowPositional: false),
            ["extract"] = new("map extract", (a, _) => RunMapExtract(a),
                valueOptions: new[] { "--game-path", "--rect", "--out", "--name" },
                booleanFlags: new[] { "--include-back" }),
            ["stamp"] = new("map stamp", (a, _) => RunMapStamp(a),
                valueOptions: new[] { "--game-path", "--prefab", "--at" },
                booleanFlags: new[] { "--clear", "--include-back" }),
            ["autotile"] = new("map autotile", (a, _) => RunMapAutotile(a),
                valueOptions: new[] { "--game-path", "--out", "--theme" })
        };

        private static int RunMap(string[] args)
        {
            if (args.Length == 0 || args[0].StartsWith("-", StringComparison.Ordinal))
            {
                PrintHelp("map");
                return args.Length == 0 ? 0 : 1;
            }

            string sub = args[0].ToLowerInvariant();
            string[] rest = args.Skip(1).ToArray();

            if (!MapSubcommands.TryGetValue(sub, out var spec))
            {
                string? suggestion = FindBestCandidate(sub, MapSubcommands.Keys);
                string hint = suggestion != null ? $" Did you mean `map {suggestion}`?" : string.Empty;
                Console.Error.WriteLine($"Unknown map subcommand: `{sub}`.{hint} Run `sdv-dev help map` to view all map subcommands.");
                return 1;
            }

            EnsureCommandOptions(
                spec.Name,
                rest,
                spec.ValueOptions,
                spec.BooleanFlags,
                spec.OptionalValueOptions,
                spec.AllowPositional,
                spec.UnexpectedPositionalHint);
            return spec.Handler(rest, null);
        }

        private static int RunSprite(string[] args)
        {
            string[] valOpts = { "--game-path", "--out", "--preset", "--cell", "--zoom" };
            var cfg = KbConfig.Load(GetOption(args, "--game-path"));
            string? outPath = GetOption(args, "--out");
            string? preset = GetOption(args, "--preset");
            string? cellStr = GetOption(args, "--cell");
            string? zoomStr = GetOption(args, "--zoom");
            bool noBbox = HasFlag(args, "--no-bbox");
            string target = GetPositionalQuery(args, valOpts);

            if (string.IsNullOrWhiteSpace(target))
            {
                PrintHelp("sprite");
                return 1;
            }
            if (string.IsNullOrWhiteSpace(outPath) && (!string.IsNullOrWhiteSpace(zoomStr) || noBbox))
            {
                throw new ArgumentException("`--zoom` and `--no-bbox` only apply when `--out <preview.png>` is specified.");
            }

            (int W, int H)? cell = null;
            if (!string.IsNullOrWhiteSpace(cellStr))
            {
                var p = cellStr!.ToLowerInvariant().Split(new[] { 'x', ',' }, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length == 2 && int.TryParse(p[0], out int cw) && int.TryParse(p[1], out int ch) && cw > 0 && ch > 0)
                    cell = (cw, ch);
                else
                    throw new ArgumentException($"Invalid `--cell {cellStr}` (expected `<W>x<H>`, e.g. `16x16`).");
            }

            int? zoom = GetOptionalIntOption(args, "--zoom", minValue: 1, maxValue: 8);
            PrintJson(SpriteSheetInspector.InspectAndRenderSpriteSheet(target, cfg.GamePath, outPath, preset, cell, zoom, !noBbox));
            return 0;
        }

        private static int RunTilesheet(string[] args)
        {
            var cfg = KbConfig.Load(GetOption(args, "--game-path"));
            string? outPath = GetOption(args, "--out");
            bool grid = HasFlag(args, "--grid");
            int tileSize = GetIntOption(args, "--tile-size", 16, minValue: 1);
            int? zoom = GetOptionalIntOption(args, "--zoom", minValue: 1, maxValue: 6);
            string sheet = GetPositionalQuery(args, "--game-path", "--out", "--tile-size", "--zoom");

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
            var cfg = KbConfig.Load(GetOption(args, "--game-path"));
            string? rectStr = GetOption(args, "--rect");
            string? layer = GetOption(args, "--layer");
            bool full = HasFlag(args, "--full");
            string mapName = GetPositionalQuery(args, "--game-path", "--rect", "--layer");

            if (string.IsNullOrWhiteSpace(mapName))
            {
                PrintHelp("map");
                return 1;
            }

            (int X, int Y, int W, int H)? rect = null;
            if (!string.IsNullOrWhiteSpace(rectStr))
            {
                rect = ParseRect4(rectStr);
                if (!rect.HasValue || rect.Value.W <= 0 || rect.Value.H <= 0)
                    throw new ArgumentException($"Invalid `--rect {rectStr}` (expected `x,y,w,h` with positive width and height).");
            }
            if (!rect.HasValue && !string.IsNullOrWhiteSpace(layer))
            {
                throw new ArgumentException("`--layer` requires `--rect x,y,w,h`.");
            }
            PrintJson(MapInspectorAndRenderer.InspectMap(mapName, cfg.GamePath, rect, layer, includeFullMapMeta: full));
            return 0;
        }

        private static int RunMapRender(string[] args)
        {
            string[] valOpts = { "--game-path", "--out", "--season", "--zoom", "--cp", "--rect" };
            var cfg = KbConfig.Load(GetOption(args, "--game-path"));
            string? outPath = GetOption(args, "--out");
            string? season = GetOption(args, "--season");
            string? cpMod = GetOption(args, "--cp");
            string? cropStr = GetOption(args, "--rect");
            bool autoCrop = HasFlag(args, "--auto-crop");
            bool debugOverlay = HasFlag(args, "--debug-overlay");
            bool showPaths = HasFlag(args, "--show-paths");
            int zoom = GetIntOption(args, "--zoom", defaultValue: (debugOverlay || autoCrop || cropStr != null) ? 2 : 1, minValue: 1, maxValue: 4);
            string mapTarget = GetPositionalQuery(args, valOpts);

            if (string.IsNullOrWhiteSpace(mapTarget) || string.IsNullOrWhiteSpace(outPath))
            {
                PrintHelp("map");
                return 1;
            }

            if (!string.IsNullOrWhiteSpace(cropStr) && autoCrop)
            {
                throw new ArgumentException("`--rect` cannot be combined with `--auto-crop`.");
            }
            if (autoCrop && string.IsNullOrWhiteSpace(cpMod))
            {
                throw new ArgumentException("`--auto-crop` requires `--cp <ModDirOrContentJson>`.");
            }

            (int X, int Y, int W, int H)? cropRect = null;
            if (!string.IsNullOrWhiteSpace(cropStr))
            {
                cropRect = ParseRect4(cropStr);
                if (!cropRect.HasValue || cropRect.Value.W <= 0 || cropRect.Value.H <= 0)
                    throw new ArgumentException($"Invalid `--rect {cropStr}` (expected `x,y,w,h` with positive width and height).");
            }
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
            var cfg = KbConfig.Load(GetOption(args, "--game-path"));
            string? rectStr = GetOption(args, "--rect");
            string? outPath = GetOption(args, "--out");
            string? name = GetOption(args, "--name");
            bool includeBack = HasFlag(args, "--include-back");
            string mapTarget = GetPositionalQuery(args, "--game-path", "--rect", "--out", "--name");

            if (string.IsNullOrWhiteSpace(mapTarget) || string.IsNullOrWhiteSpace(rectStr) || string.IsNullOrWhiteSpace(outPath))
            {
                PrintHelp("map");
                return 1;
            }
            var rect = ParseRect4(rectStr);
            if (!rect.HasValue || rect.Value.W <= 0 || rect.Value.H <= 0)
            {
                throw new ArgumentException($"Invalid `--rect {rectStr}` (expected `x,y,w,h` with positive width and height).");
            }

            var r = rect.Value;
            var prefab = MapPrefabAndAutotile.ExtractPrefabFromMap(mapTarget, cfg.GamePath, r.X, r.Y, r.W, r.H, includeBack, name);
            string fullOut = Path.GetFullPath(outPath!);
            Directory.CreateDirectory(Path.GetDirectoryName(fullOut)!);
            File.WriteAllText(fullOut, JsonSerializer.Serialize(prefab, JsonDefaults.Pretty), new UTF8Encoding(false));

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
            var cfg = KbConfig.Load(GetOption(args, "--game-path"));
            string? prefab = GetOption(args, "--prefab");
            string? atStr = GetOption(args, "--at");
            bool clearFirst = HasFlag(args, "--clear");
            bool? overrideBack = HasFlag(args, "--include-back") ? true : (bool?)null;
            string targetTmx = GetPositionalQuery(args, "--game-path", "--prefab", "--at");

            if (string.IsNullOrWhiteSpace(targetTmx) || string.IsNullOrWhiteSpace(prefab) || string.IsNullOrWhiteSpace(atStr))
            {
                PrintHelp("map");
                return 1;
            }
            var pt = ParsePoint2(atStr);
            if (!pt.HasValue)
            {
                throw new ArgumentException($"Invalid `--at {atStr}` (expected `x,y`).");
            }

            PrintJson(MapPrefabAndAutotile.StampPrefabOntoMap(targetTmx, prefab!, cfg.GamePath, pt.Value.X, pt.Value.Y, overrideBack, clearFirst));
            return 0;
        }

        private static int RunMapAutotile(string[] args)
        {
            var cfg = KbConfig.Load(GetOption(args, "--game-path"));
            string? outTmx = GetOption(args, "--out");
            string? theme = GetOption(args, "--theme");
            string spec = GetPositionalQuery(args, "--game-path", "--out", "--theme");

            if (string.IsNullOrWhiteSpace(spec) || string.IsNullOrWhiteSpace(outTmx))
            {
                PrintHelp("map");
                return 1;
            }

            PrintJson(MapPrefabAndAutotile.GenerateAutotiledTmx(spec, outTmx!, cfg.GamePath, theme));
            return 0;
        }

        private static int RunMapCheck(string[] args)
        {
            var cfg = KbConfig.Load(GetOption(args, "--game-path"));
            string? entryStr = GetOption(args, "--entry");
            bool asJson = HasFlag(args, "--json");
            string target = GetPositionalQuery(args, "--game-path", "--entry");
            if (string.IsNullOrWhiteSpace(target))
                target = Directory.GetCurrentDirectory();

            (int X, int Y)? entryPt = null;
            if (!string.IsNullOrWhiteSpace(entryStr))
            {
                entryPt = ParsePoint2(entryStr);
                if (!entryPt.HasValue)
                    throw new ArgumentException($"Invalid `--entry {entryStr}` (expected `x,y`).");
            }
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
            string? sizeStr = GetOption(args, "--size") ?? "4x4";
            string? nearStr = GetOption(args, "--near");
            int limit = GetIntOption(args, "--limit", 10);
            string loc = GetPositionalQuery(args, "--size", "--near", "--limit");

            int w, h;
            var szParts = sizeStr!.ToLowerInvariant().Split(new[] { 'x', ',' }, StringSplitOptions.RemoveEmptyEntries);
            if (szParts.Length == 2 && int.TryParse(szParts[0], out int pw) && int.TryParse(szParts[1], out int ph) && pw > 0 && ph > 0)
            {
                w = pw;
                h = ph;
            }
            else
            {
                throw new ArgumentException($"Invalid `--size {sizeStr}` (expected `<W>x<H>`, e.g. `4x4`).");
            }

            (int X, int Y)? nearPt = null;
            if (!string.IsNullOrWhiteSpace(nearStr))
            {
                nearPt = ParsePoint2(nearStr);
                if (!nearPt.HasValue)
                    throw new ArgumentException($"Invalid `--near {nearStr}` (expected `x,y`).");
            }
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
    }
}
