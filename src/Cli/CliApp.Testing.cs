using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using SdvKb.Live;
using SdvKb.Maps;

namespace SdvKb
{
    public static partial class CliApp
    {
        private static int RunScreenshot(string[] args)
        {
            string mode = (GetOption(args, "--mode") ?? "screen").Trim().ToLowerInvariant();
            string? outPath = GetOption(args, "--out");
            string? scaleStr = GetOption(args, "--scale");
            string? instance = ValidateInstanceOption(GetOption(args, "--instance"));
            string? screen = ValidateScreenOption(GetOption(args, "--screen"), allowAll: true);
            bool uiOverlay = HasFlag(args, "--ui-overlay");
            string? abMod = GetOption(args, "--ab-compare");
            bool hasBurstFlag = TryGetOptionalSwitchValue(args, "--burst", out string? burstValStr);
            bool godmodeFlag = HasFlag(args, "--godmode");
            string? panRaw = GetOption(args, "--pan");
            string? atSpec = GetOption(args, "--at");
            string? weatherStr = NormalizeWeatherOption(GetOption(args, "--weather"));
            string? seasonStr = GetOption(args, "--season");
            string? flashStr = NormalizeFlashOption(GetOption(args, "--flash"));
            string? tourRaw = GetOption(args, "--tour");
            string? tourFile = GetOption(args, "--tour-file");
            int? settleTicksOpt = GetOptionalIntOption(args, "--settle-ticks", minValue: 1);
            int? reqTime = GetOptionalIntOption(args, "--time", minValue: 600, maxValue: 2600);
            float? tempZoom = GetOptionalFloatOption(args, "--zoom", minValue: 0.05f, exclusiveMin: true);
            int? intervalTicksOpt = GetOptionalIntOption(args, "--interval-ticks", minValue: 1);

            if (mode != "screen" && mode != "map")
            {
                throw new ArgumentException($"Invalid `--mode {mode}` (expected `screen` or `map`).");
            }

            float scale = 1.0f;
            if (!string.IsNullOrWhiteSpace(scaleStr))
            {
                if (mode != "map")
                    throw new ArgumentException("`--scale` only applies to `--mode map`, not `--mode screen`.");
                if (!float.TryParse(scaleStr, NumberStyles.Float, CultureInfo.InvariantCulture, out scale) || float.IsNaN(scale) || float.IsInfinity(scale) || scale <= 0f)
                    throw new ArgumentException($"Invalid `--scale {scaleStr}` (expected a positive number, e.g. `0.25`..`2.0`).");
            }

            // 支持 `--burst` 无参默认 4 帧，或 `--burst 6` 显式帧数（2..9）
            int burstFrames = 4;
            if (hasBurstFlag && burstValStr != null)
            {
                if (!int.TryParse(burstValStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out burstFrames) || burstFrames < 2 || burstFrames > 9)
                    throw new ArgumentException($"Invalid `--burst {burstValStr}` (expected integer in 2..9).");
            }

            int panDx = 0, panDy = 0;
            if (!string.IsNullOrWhiteSpace(panRaw))
            {
                if (!hasBurstFlag)
                    throw new ArgumentException("`--pan` requires `--burst` (e.g. `--burst 4 --pan 8,0`).");
                var pt = ParsePoint2(panRaw);
                if (!pt.HasValue)
                    throw new ArgumentException($"Invalid `--pan {panRaw}` (expected `dx,dy`, e.g. `8,0`).");
                panDx = pt.Value.X;
                panDy = pt.Value.Y;
            }

            if (string.IsNullOrWhiteSpace(outPath))
            {
                PrintHelp("screenshot");
                return 1;
            }

            if (!string.IsNullOrWhiteSpace(tourRaw) && !string.IsNullOrWhiteSpace(tourFile))
            {
                throw new ArgumentException("`--tour` cannot be combined with `--tour-file`.");
            }
            bool hasTour = !string.IsNullOrWhiteSpace(tourRaw) || !string.IsNullOrWhiteSpace(tourFile);
            if (hasTour)
            {
                if (mode != "screen")
                    throw new ArgumentException("`--tour` / `--tour-file` cannot be combined with `--mode map`.");
                if (godmodeFlag)
                    throw new ArgumentException("`--godmode` is redundant with `--tour` / `--tour-file` (tour automatically enables godmode).");
                if (!string.IsNullOrWhiteSpace(atSpec) || !string.IsNullOrWhiteSpace(abMod) || hasBurstFlag || !string.IsNullOrWhiteSpace(panRaw) || uiOverlay)
                    throw new ArgumentException("`--tour` / `--tour-file` cannot be combined with `--at`, `--ab-compare`, `--burst`, `--pan`, or `--ui-overlay`.");
            }
            // 注意：`--mode map` 允许叠加 `--godmode`（如拍火山地牢/头骨洞穴全图时在 `--at` 切图与 settle-ticks 期间防怪秒杀黑屏）
            if (mode == "map" && (uiOverlay || !string.IsNullOrWhiteSpace(abMod) || hasBurstFlag || !string.IsNullOrWhiteSpace(panRaw) || tempZoom.HasValue))
            {
                throw new ArgumentException("`--mode map` cannot be combined with `--zoom`, `--ui-overlay`, `--ab-compare`, `--burst`, or `--pan`.");
            }
            if (!string.IsNullOrWhiteSpace(abMod) && (hasBurstFlag || !string.IsNullOrWhiteSpace(panRaw) || uiOverlay))
            {
                throw new ArgumentException("`--ab-compare` cannot be combined with `--burst`, `--pan`, or `--ui-overlay`.");
            }
            if (hasBurstFlag && uiOverlay)
            {
                throw new ArgumentException("`--burst` cannot be combined with `--ui-overlay`.");
            }
            if (tempZoom.HasValue && uiOverlay)
            {
                throw new ArgumentException("`--zoom` cannot be combined with `--ui-overlay`; set zoom first via `sdv-dev env --zoom <val>` or omit `--zoom`.");
            }
            if (intervalTicksOpt.HasValue && !hasBurstFlag)
            {
                throw new ArgumentException("`--interval-ticks` only applies with `--burst`.");
            }
            bool hasScenePreset = hasTour || !string.IsNullOrWhiteSpace(atSpec) || reqTime.HasValue ||
                                  !string.IsNullOrWhiteSpace(weatherStr) || !string.IsNullOrWhiteSpace(seasonStr) || !string.IsNullOrWhiteSpace(flashStr);
            if (settleTicksOpt.HasValue && !hasScenePreset)
            {
                throw new ArgumentException("`--settle-ticks` only applies with `--tour` / `--tour-file` or scene options (`--at`, `--time`, `--weather`, `--season`, `--flash`).");
            }

            bool isAllScreens = string.Equals(screen, "all", StringComparison.OrdinalIgnoreCase);
            if (isAllScreens)
            {
                if (mode != "screen" || uiOverlay || tempZoom.HasValue || hasTour ||
                    !string.IsNullOrWhiteSpace(abMod) || hasBurstFlag || !string.IsNullOrWhiteSpace(panRaw))
                {
                    throw new ArgumentException("`--screen all` only supports whole-window split-screen capture and cannot be combined with `--mode map`, `--ui-overlay`, `--zoom`, `--tour`, `--tour-file`, `--ab-compare`, `--burst`, or `--pan`.");
                }
            }
            string? presetScreen = isAllScreens ? null : screen;

            (string Location, int? X, int? Y, int? Time, string? Label)? parsedAtOpt = null;
            if (!string.IsNullOrWhiteSpace(atSpec))
            {
                parsedAtOpt = ParseSingleSceneSpec(atSpec!, allowTimeAndLabel: false);
            }

            string fullOut = Path.GetFullPath(outPath!);

            // 分支 0：`--tour` / `--tour-file` 多站点巡检模式（自动无敌保护 + 逐站清锁切图 + 直出 NxM 审片总览图）
            if (hasTour)
            {
                string tourContent;
                if (!string.IsNullOrWhiteSpace(tourFile))
                {
                    if (!File.Exists(tourFile!))
                        throw new FileNotFoundException($"Tour stop file not found: `{tourFile}`.");
                    tourContent = File.ReadAllText(tourFile!, Encoding.UTF8);
                }
                else
                {
                    if (tourRaw!.TrimStart().StartsWith("@", StringComparison.Ordinal))
                        throw new ArgumentException("`--tour @file` is not supported; pass `--tour-file <stops.txt>` explicitly.");
                    tourContent = tourRaw!;
                }

                var tourStops = ParseTourStopsSpec(tourContent);
                if (tourStops.Count == 0)
                    throw new ArgumentException($"No valid stops parsed from tour spec (expected e.g. `Town:82,56@1630;IslandSouth:20,35@1200`).");

                if (!string.IsNullOrWhiteSpace(weatherStr) || !string.IsNullOrWhiteSpace(seasonStr) || !string.IsNullOrWhiteSpace(flashStr))
                {
                    BridgeClient.SendRequired(new { action = "world_control", season = seasonStr, weather = weatherStr, flash = flashStr, screen = presetScreen }, connectTimeoutMs: 5000, instance: instance);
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
                    }, out bool tourOk, connectTimeoutMs: 5000, readTimeoutMs: 120_000, instance: instance);
                    Console.WriteLine(tourResp);
                    return tourOk ? 0 : 1;
                }
                finally
                {
                    if (!string.IsNullOrWhiteSpace(flashStr))
                    {
                        try { BridgeClient.SendJsonAllowingLogicalFailure(new { action = "world_control", flash = "off", screen = presetScreen }, out _, instance: instance); } catch { }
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
                    string pJson = BridgeClient.SendRequired(new { action = "player", screen = presetScreen }, instance: instance);
                    using var pDoc = JsonDocument.Parse(pJson);
                    bool wasInv = pDoc.RootElement.TryGetProperty("invincible", out var invEl) && invEl.ValueKind == JsonValueKind.True;
                    if (!wasInv)
                    {
                        restoreGodModeOffAfter = true;
                        BridgeClient.SendRequired(new { action = "player", invincible = true, heal = true, screen = presetScreen }, instance: instance);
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
                        screen = presetScreen
                    }, connectTimeoutMs: 5000, instance: instance);
                }

                if (parsedAtOpt.HasValue)
                {
                    var parsedAt = parsedAtOpt.Value;
                    string atWarpResp = BridgeClient.SendrawOrCheckedWarp(new
                    {
                        action = "warp",
                        location = parsedAt.Location,
                        x = parsedAt.X,
                        y = parsedAt.Y,
                        facing = 2,
                        skipEvents = true,
                        screen = presetScreen
                    }, out bool atWarpOk, instance: instance);

                    if (!atWarpOk)
                    {
                        Console.WriteLine(atWarpResp);
                        return 1;
                    }
                }

                if (!string.IsNullOrWhiteSpace(atSpec) || reqTime.HasValue || !string.IsNullOrWhiteSpace(weatherStr) || !string.IsNullOrWhiteSpace(seasonStr) || !string.IsNullOrWhiteSpace(flashStr))
                {
                    BridgeClient.SendRequired(new { action = "wait_ticks", ticks = settleTicksOpt ?? 3, screen = presetScreen }, connectTimeoutMs: 5000, instance: instance);
                }

                // 分支 1：带临时镜头缩放重建缓冲 (`--zoom`)、A/B 对比 (`--ab-compare`) 或 动态时序四宫格连拍 (`--burst`)
                bool isMultiOrZoomScreen = mode == "screen" && (!string.IsNullOrWhiteSpace(abMod) || hasBurstFlag || tempZoom.HasValue);
                if (isMultiOrZoomScreen)
                {
                    int intervalTicks = intervalTicksOpt ?? 15;

                    string capMode = !string.IsNullOrWhiteSpace(abMod)
                        ? "ab_compare"
                        : (hasBurstFlag ? "burst" : "single_zoom");

                    string advResp = BridgeClient.SendRequired(new
                    {
                        action = "screenshot_advanced",
                        captureMode = capMode,
                        outPath = fullOut,
                        abMod,
                        burstFrames,
                        intervalTicks,
                        panDx,
                        panDy,
                        zoom = tempZoom,
                        screen
                    }, connectTimeoutMs: 5000, readTimeoutMs: 90_000, instance: instance);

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
                }, connectTimeoutMs: 5000, instance: instance);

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
                    try { BridgeClient.SendJsonAllowingLogicalFailure(new { action = "world_control", flash = "off", screen = presetScreen }, out _, instance: instance); } catch { }
                }
                if (restoreGodModeOffAfter)
                {
                    try { BridgeClient.SendJsonAllowingLogicalFailure(new { action = "player", invincible = false, screen = presetScreen }, out _, instance: instance); } catch { }
                }
            }
        }

        private static (string Location, int? X, int? Y, int? Time, string? Label) ParseSingleSceneSpec(string raw, bool allowTimeAndLabel)
        {
            string s = raw.Trim();
            string? label = null;
            int eq = s.IndexOf('=');
            if (eq >= 0)
            {
                if (!allowTimeAndLabel)
                    throw new ArgumentException($"Label prefix `=` in `{raw}` only applies to `--tour`, not `--at`.");
                if (eq == 0 || eq == s.Length - 1)
                    throw new ArgumentException($"Invalid label syntax in `{raw}` (expected `Label=Location[:x,y][@time]`).");
                label = s.Substring(0, eq).Trim();
                s = s.Substring(eq + 1).Trim();
            }

            int? time = null;
            int atIdx = s.LastIndexOf('@');
            if (atIdx >= 0)
            {
                if (!allowTimeAndLabel)
                    throw new ArgumentException($"`@time` in `--at {raw}` is not supported; pass `--time <600..2600>` explicitly.");
                string rawTime = s.Substring(atIdx + 1).Trim();
                if (!int.TryParse(rawTime, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedT) || parsedT < 600 || parsedT > 2600)
                    throw new ArgumentException($"Invalid time `@{rawTime}` in scene spec `{raw}` (expected `600..2600`).");
                time = parsedT;
                s = s.Substring(0, atIdx).Trim();
            }

            int? x = null, y = null;
            int colon = s.IndexOf(':');
            string loc = s;
            if (colon >= 0)
            {
                loc = s.Substring(0, colon).Trim();
                string rawCoords = s.Substring(colon + 1);
                var pt = ParsePoint2(rawCoords);
                if (!pt.HasValue)
                    throw new ArgumentException($"Invalid tile coordinates `:{rawCoords}` in scene spec `{raw}` (expected `x,y`).");
                x = pt.Value.X;
                y = pt.Value.Y;
            }
            if (string.IsNullOrWhiteSpace(loc))
                throw new ArgumentException($"Missing location name in scene spec `{raw}`.");

            return (loc, x, y, time, label);
        }

        private static List<object> ParseTourStopsSpec(string tourRaw)
        {
            string content = tourRaw.Trim();
            var stops = new List<object>();
            foreach (var token in content.Split(new[] { ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = token.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith("#", StringComparison.Ordinal))
                    continue;

                var p = ParseSingleSceneSpec(trimmed, allowTimeAndLabel: true);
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

        private static int RunInput(string[] args)
        {
            string? hold = GetOption(args, "--hold");
            bool preferGamepad = HasFlag(args, "--gamepad");
            string? seqRaw = GetOption(args, "--press");
            string? moveStr = GetOption(args, "--move");
            string? aimTileStr = GetOption(args, "--aim-tile");
            string? click = GetOption(args, "--click");
            string? outPath = GetOption(args, "--out");
            string? screen = ValidateScreenOption(GetOption(args, "--screen"));
            string? instance = ValidateInstanceOption(GetOption(args, "--instance"));

            if (!string.IsNullOrWhiteSpace(moveStr) && !string.IsNullOrWhiteSpace(aimTileStr))
            {
                throw new ArgumentException("`--move` cannot be combined with `--aim-tile`.");
            }

            if (click != null)
            {
                string normClick = click.Trim().ToLowerInvariant();
                if (normClick != "left" && normClick != "right")
                    throw new ArgumentException($"Invalid `--click {click}` (expected `left` or `right`).");
                click = normClick;
            }

            var sequence = ParseCsvList(seqRaw);
            var movePt = ParsePoint2(moveStr);
            if (!string.IsNullOrWhiteSpace(moveStr) && !movePt.HasValue)
                throw new ArgumentException($"Invalid `--move {moveStr}` (expected `x,y`).");
            var aimPt = ParsePoint2(aimTileStr);
            if (!string.IsNullOrWhiteSpace(aimTileStr) && !aimPt.HasValue)
                throw new ArgumentException($"Invalid `--aim-tile {aimTileStr}` (expected `x,y`).");
            int? scroll = GetOptionalIntOption(args, "--scroll");
            int? ticks = GetOptionalIntOption(args, "--ticks", minValue: 1);
            int? settleTicks = GetOptionalIntOption(args, "--settle-ticks", minValue: 0);
            int? intervalTicks = GetOptionalIntOption(args, "--interval-ticks", minValue: 1);

            if (string.IsNullOrWhiteSpace(hold) && sequence.Count == 0 && !movePt.HasValue && !aimPt.HasValue && !scroll.HasValue && string.IsNullOrWhiteSpace(click))
            {
                PrintHelp("input");
                return 1;
            }
            if (intervalTicks.HasValue && sequence.Count == 0)
            {
                throw new ArgumentException("`--interval-ticks` only applies when `--press` is specified.");
            }
            if (ticks.HasValue && string.IsNullOrWhiteSpace(hold) && !movePt.HasValue && !aimPt.HasValue && !scroll.HasValue && string.IsNullOrWhiteSpace(click))
            {
                throw new ArgumentException("`--ticks` does not apply to `--press`-only sequences; specify per-key duration via `--press Btn:Ticks`.");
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
            }, connectTimeoutMs: 5000, readTimeoutMs: 60_000, instance: instance));
            return 0;
        }

        private static int RunHarmony(string[] args)
        {
            string? modId = GetOption(args, "--mod");
            string? instance = ValidateInstanceOption(GetOption(args, "--instance"));
            bool includeIl = HasFlag(args, "--il");
            int limit = GetIntOption(args, "--limit", defaultValue: includeIl ? 3 : 40);
            string query = GetPositionalQuery(args, "--mod", "--limit", "--instance");

            Console.WriteLine(BridgeClient.SendRequired(new
            {
                action = "harmony_inspect",
                query = string.IsNullOrWhiteSpace(query) ? null : query,
                modId,
                includeIl,
                limit
            }, instance: instance));
            return 0;
        }

        private static int RunInteract(string[] args)
        {
            string? screen = ValidateScreenOption(GetOption(args, "--screen"));
            string? instance = ValidateInstanceOption(GetOption(args, "--instance"));
            bool noMove = HasFlag(args, "--no-move");
            int power = GetIntOption(args, "--power", defaultValue: 1);

            string? placeItem = GetOption(args, "--place");
            string? dropInItem = GetOption(args, "--drop-in");
            string? useTool = GetOption(args, "--use-tool");
            bool rightClickFlag = HasFlag(args, "--right-click");

            int actionCount = (!string.IsNullOrWhiteSpace(placeItem) ? 1 : 0)
                            + (!string.IsNullOrWhiteSpace(dropInItem) ? 1 : 0)
                            + (!string.IsNullOrWhiteSpace(useTool) ? 1 : 0)
                            + (rightClickFlag ? 1 : 0);
            if (actionCount > 1)
            {
                throw new ArgumentException("`--place`, `--drop-in`, `--use-tool`, and `--right-click` are mutually exclusive.");
            }
            if (GetOption(args, "--power") != null && string.IsNullOrWhiteSpace(useTool))
            {
                throw new ArgumentException("`--power` only applies to `--use-tool`.");
            }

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

            (int X, int Y)? pt = null;
            var pos = GetPositionalList(args, "--screen", "--instance", "--power", "--place", "--drop-in", "--use-tool");
            if (pos.Count > 1)
            {
                throw new ArgumentException($"Unexpected extra argument `{pos[1]}` for `sdv-dev interact`. Expected optional comma-separated tile coordinates `x,y`.");
            }
            if (pos.Count == 1)
            {
                pt = ParsePoint2(pos[0]);
                if (!pt.HasValue)
                    throw new ArgumentException($"Invalid tile coordinates `{pos[0]}` for `sdv-dev interact` (expected `x,y`, e.g. `65,16`).");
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
            }, instance: instance));
            return 0;
        }

        private static int RunProfile(string[] args)
        {
            string mode = (GetOption(args, "--mode") ?? "callbacks").Trim().ToLowerInvariant();
            if (mode != "callbacks" && mode != "alloc" && mode != "stacks")
                throw new ArgumentException($"Invalid `--mode {mode}` (expected `callbacks`, `alloc`, or `stacks`).");

            double seconds = GetOptionalDoubleOption(args, "--seconds", minValue: 0, exclusiveMin: true) ?? 5.0;
            int top = GetIntOption(args, "--top", defaultValue: 12, minValue: 1, maxValue: 50);
            string? instance = ValidateInstanceOption(GetOption(args, "--instance"));

            if (mode == "stacks" || mode == "alloc")
            {
                string statusRaw = BridgeClient.SendRequired(new { action = "status" }, connectTimeoutMs: 5000, instance: instance);
                int pid = 0;
                string resolvedInstance = instance ?? "host";
                using (var doc = JsonDocument.Parse(statusRaw))
                {
                    if (doc.RootElement.TryGetProperty("pid", out var pidEl) && pidEl.TryGetInt32(out int p))
                        pid = p;
                    if (doc.RootElement.TryGetProperty("instance", out var instEl) && instEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(instEl.GetString()))
                        resolvedInstance = instEl.GetString()!;
                }
                if (pid <= 0)
                    throw new InvalidOperationException($"Bridge status for instance `{resolvedInstance}` did not report a valid PID. Restart the game session to load the updated SdvDevBridge.");

                var report = EventPipeProfiler.Capture(pid, seconds, top, instance: resolvedInstance, includeCpuSamples: mode == "stacks");
                PrintJson(report);
                return 0;
            }

            Console.WriteLine(BridgeClient.SendRequired(new
            {
                action = "profile",
                seconds,
                top
            }, connectTimeoutMs: 5000, readTimeoutMs: Math.Max(30_000, (int)Math.Ceiling(seconds * 1000) + 30_000), instance: instance));
            return 0;
        }

        private static int RunBench(string[] args)
        {
            int ticks = GetIntOption(args, "--ticks", defaultValue: 300, minValue: 1);
            string? walkDir = GetOption(args, "--walk-dir");
            float? zoom = GetOptionalFloatOption(args, "--zoom", minValue: 0.05f, exclusiveMin: true);
            string? screen = ValidateScreenOption(GetOption(args, "--screen"));
            string? instance = ValidateInstanceOption(GetOption(args, "--instance"));
            string? abSpec = GetOption(args, "--ab");
            bool? godmode = HasFlag(args, "--godmode") ? true : (bool?)null;
            bool uncapped = HasFlag(args, "--uncapped");

            if (walkDir != null)
            {
                string normWalk = walkDir.Trim().ToLowerInvariant();
                if (normWalk != "right" && normWalk != "left" && normWalk != "up" && normWalk != "down" && normWalk != "circle")
                    throw new ArgumentException($"Invalid `--walk-dir {walkDir}` (expected `right`, `left`, `up`, `down`, or `circle`).");
                walkDir = normWalk;
            }

            int readTimeoutMs = Math.Max(45_000, ticks * 100 + 30_000);

            if (!string.IsNullOrWhiteSpace(abSpec))
            {
                return RunAbBench(abSpec!, ticks, walkDir, zoom, godmode, uncapped, screen, instance, readTimeoutMs);
            }

            Console.WriteLine(BridgeClient.SendRequired(new
            {
                action = "bench",
                ticks,
                walkDir,
                zoom,
                godmode,
                uncapped,
                screen
            }, connectTimeoutMs: 5000, readTimeoutMs: readTimeoutMs, instance: instance));
            return 0;
        }

        /// <summary>
        /// 同机位单模块 A/B 性能剥离压测（`sdv-dev bench --ab ModId[:BoolProp]`）：
        /// 临时关闭指定布尔开关采样一轮（OFF）再开启采样一轮（ON），测完自动还原内存原值（不写盘 `config.json`），
        /// 直接量化单个光影 Pass 或模块独立消耗的 `drawMs` / `frameMs` / `FPS`。
        /// </summary>
        private static int RunAbBench(
            string abSpec,
            int ticks,
            string? walkDir,
            float? zoom,
            bool? godmode,
            bool uncapped,
            string? screen,
            string? instance,
            int readTimeoutMs)
        {
            string modId = abSpec.Trim();
            string? propName = null;
            int colon = modId.IndexOf(':');
            if (colon > 0 && colon < modId.Length - 1)
            {
                propName = modId.Substring(colon + 1).Trim();
                modId = modId.Substring(0, colon).Trim();
            }

            string cfgRaw = BridgeClient.SendRequired(new
            {
                action = "mod_config",
                modId,
                save = false
            }, connectTimeoutMs: 5000, instance: instance);

            bool origVal = true;
            using (var cfgDoc = JsonDocument.Parse(cfgRaw))
            {
                var root = cfgDoc.RootElement;
                if (root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.False)
                {
                    Console.WriteLine(cfgRaw);
                    return 1;
                }
                if (!root.TryGetProperty("values", out var valsEl) || valsEl.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException($"Mod `{modId}` did not expose readable config properties for `--ab`.");

                if (string.IsNullOrWhiteSpace(propName))
                {
                    foreach (var p in valsEl.EnumerateObject())
                    {
                        if ((p.Value.ValueKind == JsonValueKind.True || p.Value.ValueKind == JsonValueKind.False) &&
                            (p.Name.Equals("Enabled", StringComparison.OrdinalIgnoreCase) || p.Name.Equals("Enable", StringComparison.OrdinalIgnoreCase)))
                        {
                            propName = p.Name;
                            origVal = p.Value.GetBoolean();
                            break;
                        }
                    }
                    if (string.IsNullOrWhiteSpace(propName))
                    {
                        foreach (var p in valsEl.EnumerateObject())
                        {
                            if (p.Value.ValueKind == JsonValueKind.True || p.Value.ValueKind == JsonValueKind.False)
                            {
                                propName = p.Name;
                                origVal = p.Value.GetBoolean();
                                break;
                            }
                        }
                    }
                    if (string.IsNullOrWhiteSpace(propName))
                        throw new InvalidOperationException($"No boolean toggle property found in `{modId}` config. Pass `--ab {modId}:<BoolProp>`.");
                }
                else
                {
                    bool matched = false;
                    foreach (var p in valsEl.EnumerateObject())
                    {
                        if (p.Name.Equals(propName, StringComparison.OrdinalIgnoreCase))
                        {
                            if (p.Value.ValueKind != JsonValueKind.True && p.Value.ValueKind != JsonValueKind.False)
                                throw new ArgumentException($"Config property `{modId}:{p.Name}` is not a boolean toggle.");
                            propName = p.Name;
                            origVal = p.Value.GetBoolean();
                            matched = true;
                            break;
                        }
                    }
                    if (!matched)
                        throw new ArgumentException($"Config property `{propName}` not found on `{modId}`.");
                }
            }

            try
            {
                // Phase A: OFF
                BridgeClient.SendRequired(new
                {
                    action = "mod_config",
                    modId,
                    set = new Dictionary<string, object?> { [propName!] = false },
                    save = false
                }, connectTimeoutMs: 5000, instance: instance);
                string offRaw = BridgeClient.SendRequired(new
                {
                    action = "bench",
                    ticks,
                    walkDir,
                    zoom,
                    godmode,
                    uncapped,
                    screen
                }, connectTimeoutMs: 5000, readTimeoutMs: readTimeoutMs, instance: instance);

                // Phase B: ON
                BridgeClient.SendRequired(new
                {
                    action = "mod_config",
                    modId,
                    set = new Dictionary<string, object?> { [propName!] = true },
                    save = false
                }, connectTimeoutMs: 5000, instance: instance);
                string onRaw = BridgeClient.SendRequired(new
                {
                    action = "bench",
                    ticks,
                    walkDir,
                    zoom,
                    godmode,
                    uncapped,
                    screen
                }, connectTimeoutMs: 5000, readTimeoutMs: readTimeoutMs, instance: instance);

                using var offDoc = JsonDocument.Parse(offRaw);
                using var onDoc = JsonDocument.Parse(onRaw);
                double offFps = GetJsonDouble(offDoc.RootElement, "avgFps");
                double onFps = GetJsonDouble(onDoc.RootElement, "avgFps");
                double offFrame = GetJsonDouble(offDoc.RootElement, "frameMs");
                double onFrame = GetJsonDouble(onDoc.RootElement, "frameMs");
                double offDraw = GetJsonDouble(offDoc.RootElement, "drawMs");
                double onDraw = GetJsonDouble(onDoc.RootElement, "drawMs");
                double offUpd = GetJsonDouble(offDoc.RootElement, "updateMs");
                double onUpd = GetJsonDouble(onDoc.RootElement, "updateMs");
                double offPres = GetJsonDouble(offDoc.RootElement, "presentWaitMs");
                double onPres = GetJsonDouble(onDoc.RootElement, "presentWaitMs");
                double offAlloc = GetJsonDouble(offDoc.RootElement, "allocMbPerSec");
                double onAlloc = GetJsonDouble(onDoc.RootElement, "allocMbPerSec");
                string? gpu = onDoc.RootElement.TryGetProperty("gpuRenderer", out var gEl) ? gEl.GetString() : null;
                bool isIgpu = onDoc.RootElement.TryGetProperty("isIntegratedGpu", out var igEl) && igEl.ValueKind == JsonValueKind.True;

                PrintJson(new
                {
                    ok = true,
                    mode = "ab_bench",
                    target = modId,
                    property = propName,
                    restoredOriginalValue = origVal,
                    uncapped,
                    gpuRenderer = gpu,
                    isIntegratedGpu = isIgpu,
                    delta = new
                    {
                        fpsDelta = Math.Round(onFps - offFps, 1),
                        frameMsDelta = Math.Round(onFrame - offFrame, 3),
                        drawMsDelta = Math.Round(onDraw - offDraw, 3),
                        updateMsDelta = Math.Round(onUpd - offUpd, 3),
                        presentWaitMsDelta = Math.Round(onPres - offPres, 3),
                        allocMbPerSecDelta = Math.Round(onAlloc - offAlloc, 2),
                        drawMsOverheadPct = offDraw > 0.01 ? Math.Round((onDraw - offDraw) * 100.0 / offDraw, 1) : (double?)null
                    },
                    off = JsonSerializer.Deserialize<object>(offRaw),
                    on = JsonSerializer.Deserialize<object>(onRaw)
                });
                return 0;
            }
            finally
            {
                try
                {
                    BridgeClient.SendJsonAllowingLogicalFailure(new
                    {
                        action = "mod_config",
                        modId,
                        set = new Dictionary<string, object?> { [propName!] = origVal },
                        save = false
                    }, out _, connectTimeoutMs: 3000, instance: instance);
                }
                catch { }
            }
        }

        private static double GetJsonDouble(JsonElement el, string prop)
            => el.TryGetProperty(prop, out var p) && p.TryGetDouble(out double v) ? v : 0.0;

        private static int RunCheckpoint(string[] args)
        {
            bool force = HasFlag(args, "--force");
            var pos = GetPositionalList(args);
            if (pos.Count == 0)
            {
                if (force)
                    throw new ArgumentException("`--force` only applies to `checkpoint load <name>`.");
                PrintHelp("checkpoint");
                return 1;
            }

            string op = pos[0].ToLowerInvariant();
            if (op != "list" && op != "save" && op != "load" && op != "delete")
            {
                throw new ArgumentException($"Unknown `checkpoint` operation `{op}` (expected `save`, `load`, `list`, or `delete`).");
            }
            if (op == "list" && pos.Count > 1)
            {
                throw new ArgumentException($"Unexpected argument `{pos[1]}` for `sdv-dev checkpoint list`.");
            }
            if (op != "list" && pos.Count < 2)
            {
                throw new ArgumentException($"Missing required checkpoint name for `sdv-dev checkpoint {op} <name>`.");
            }
            if (pos.Count > 2)
            {
                throw new ArgumentException($"Unexpected extra argument `{pos[2]}` for `sdv-dev checkpoint {op}`.");
            }
            if (force && op != "load")
            {
                throw new ArgumentException($"`--force` only applies to `checkpoint load`, not `checkpoint {op}`.");
            }
            string name = op != "list" ? ValidateAndSanitizeCheckpointName(pos[1]) : string.Empty;

            string cpRoot = Path.Combine(KbConfig.DataDir, "checkpoints");
            Directory.CreateDirectory(cpRoot);

            if (op == "list")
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
            else if (op == "delete")
            {
                string fullRoot = Path.GetFullPath(cpRoot);
                string targetDir = Path.GetFullPath(Path.Combine(fullRoot, name));
                if (!targetDir.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException($"Invalid checkpoint name `{pos[1]}` (resolves outside checkpoints directory).");
                bool existed = Directory.Exists(targetDir);
                if (existed)
                    Directory.Delete(targetDir, recursive: true);
                PrintJson(new { ok = true, deleted = existed, name });
                return 0;
            }
            else if (op == "save" || op == "load")
            {
                Console.WriteLine(BridgeClient.SendRequired(new
                {
                    action = "checkpoint",
                    op,
                    name,
                    force
                }, connectTimeoutMs: 5000, readTimeoutMs: 90_000));
                return 0;
            }

            PrintHelp("checkpoint");
            return 1;
        }

        /// <summary>
        /// 严格校验并规整快照名：已彻底移除旧版空白回退 `quick`，
        /// 并拦截路径分隔符、`.`/`..` 及纯点号（Windows 路径末尾点会被内核吞掉，防止 `checkpoint delete ..` 或 `...` 越界递归删目录）。
        /// </summary>
        private static string ValidateAndSanitizeCheckpointName(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                throw new ArgumentException("Checkpoint name cannot be empty or whitespace.");

            string s = raw!.Trim();
            if (s.IndexOf('/') >= 0 || s.IndexOf('\\') >= 0 || s == "." || s == ".." || string.IsNullOrEmpty(s.Trim('.')))
                throw new ArgumentException($"Invalid checkpoint name `{raw}` (must be a single folder name without path separators or dot-only segments).");

            foreach (char c in Path.GetInvalidFileNameChars())
                s = s.Replace(c, '_');

            s = s.TrimEnd('.');
            if (string.IsNullOrWhiteSpace(s) || s == "." || s == "..")
                throw new ArgumentException($"Invalid checkpoint name `{raw}`.");

            return s;
        }

        private static int RunScheduleCheck(string[] args)
        {
            string? key = GetOption(args, "--key");
            string? instance = ValidateInstanceOption(GetOption(args, "--instance"));
            string npc = GetPositionalQuery(args, "--key", "--instance");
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
            }, connectTimeoutMs: 5000, instance: instance));
            return 0;
        }

        private static int RunAsset(string[] args)
        {
            string? key = GetOption(args, "--key");
            string? exportPath = GetOption(args, "--out");
            string? instance = ValidateInstanceOption(GetOption(args, "--instance"));
            int limit = GetIntOption(args, "--limit", defaultValue: 10);
            bool cpTrace = HasFlag(args, "--cp-trace");
            string target = GetPositionalQuery(args, "--key", "--out", "--limit", "--instance");

            if (string.IsNullOrWhiteSpace(target))
            {
                PrintHelp("asset");
                return 1;
            }

            string logPath = LiveGameController.ResolveSmapiLogPathForInstance(instance);
            long logLengthBefore = 0;
            if (cpTrace && File.Exists(logPath))
            {
                try { logLengthBefore = new FileInfo(logPath).Length; }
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
            }, instance: instance);

            if (!cpTrace)
            {
                Console.WriteLine(resp);
                return 0;
            }

            // Wait briefly for Content Patcher's `patch summary asset "<target>"` command queue to flush to the instance's SMAPI log
            System.Threading.Thread.Sleep(350);
            string cpOutput = ReadAppendedSmapiLogText(logPath, logLengthBefore);
            PrintJson(new
            {
                asset = JsonSerializer.Deserialize<object>(resp),
                contentPatcherSummary = cpOutput.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
            });
            return 0;
        }

        private static string ReadAppendedSmapiLogText(string logPath, long offset)
        {
            try
            {
                if (!File.Exists(logPath))
                    return string.Empty;
                using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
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
            string? screen = ValidateScreenOption(GetOption(args, "--screen"));
            string? instance = ValidateInstanceOption(GetOption(args, "--instance"));
            bool skip = HasFlag(args, "--skip");
            bool step = HasFlag(args, "--step");
            string? script = GetOption(args, "--script");
            string? file = GetOption(args, "--file");
            bool stdinFlag = HasFlag(args, "--stdin");
            bool keepSeen = HasFlag(args, "--keep-seen");
            var pos = GetPositionalList(args, "--script", "--file", "--screen", "--instance");

            int scriptSources = (script != null ? 1 : 0)
                              + (!string.IsNullOrWhiteSpace(file) ? 1 : 0)
                              + (stdinFlag ? 1 : 0);
            if (scriptSources > 1)
            {
                throw new ArgumentException("`--script`, `--file`, and `--stdin` cannot be combined.");
            }
            if (pos.Count > 2)
            {
                throw new ArgumentException($"Unexpected extra argument `{pos[2]}` for `sdv-dev event-play`.");
            }
            if (scriptSources > 0 && pos.Count > 1)
            {
                throw new ArgumentException("Cannot pass `<EventId>` when using `--script`, `--file`, or `--stdin` (only optional `<Location>` is allowed).");
            }

            bool hasPlayTarget = scriptSources > 0 || pos.Count > 0;
            int actionModes = (skip ? 1 : 0) + (step ? 1 : 0) + (hasPlayTarget ? 1 : 0);
            if (actionModes > 1)
            {
                throw new ArgumentException("`--skip`, `--step`, and playing an event (`<Location> <EventId>` / `--script` / `--file` / `--stdin`) are mutually exclusive.");
            }
            if ((skip || step) && keepSeen)
            {
                throw new ArgumentException("`--keep-seen` only applies when playing an event, not with `--skip` or `--step`.");
            }

            if (skip)
            {
                Console.WriteLine(BridgeClient.SendRequired(new { action = "event_play", mode = "skip", screen }, instance: instance));
                return 0;
            }
            if (step)
            {
                Console.WriteLine(BridgeClient.SendRequired(new { action = "event_play", mode = "step", screen }, instance: instance));
                return 0;
            }

            if (!hasPlayTarget)
            {
                if (keepSeen)
                    throw new ArgumentException("`--keep-seen` requires an event to play.");
                // 无动作参数时直接查询当前剧情播放状态（与 `env`/`player`/`ui`/`window` 一致，不另设 `--status`）
                Console.WriteLine(BridgeClient.SendRequired(new { action = "event_play", mode = "status", screen }, instance: instance));
                return 0;
            }

            if (!string.IsNullOrWhiteSpace(file))
                script = File.ReadAllText(file!);
            else if (stdinFlag)
                script = Console.In.ReadToEnd();

            if (scriptSources > 0 && string.IsNullOrWhiteSpace(script))
            {
                throw new ArgumentException("Event script cannot be empty.");
            }

            string? location = pos.Count >= 1 ? pos[0] : null;
            string? eventId = pos.Count >= 2 ? pos[1] : null;

            if (scriptSources == 0 && pos.Count == 1)
            {
                eventId = pos[0];
                location = null;
            }

            if (string.IsNullOrWhiteSpace(script) && string.IsNullOrWhiteSpace(eventId))
            {
                throw new ArgumentException("Specify `<Location> <EventId>` or a non-empty event script via `--script`, `--file`, or `--stdin`.");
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
            }, instance: instance));
            return 0;
        }

        private static int RunEnv(string[] args)
        {
            string? season = GetOption(args, "--season");
            int? day = GetOptionalIntOption(args, "--day", minValue: 1, maxValue: 28);
            int? year = GetOptionalIntOption(args, "--year", minValue: 1);
            int? time = GetOptionalIntOption(args, "--time", minValue: 600, maxValue: 2600);
            string? weather = NormalizeWeatherOption(GetOption(args, "--weather"));
            string? flash = NormalizeFlashOption(GetOption(args, "--flash"));
            int? money = GetOptionalIntOption(args, "--money", minValue: 0);
            string? friendship = GetOption(args, "--friendship");
            string? addItem = GetOption(args, "--add-item");
            string? mail = GetOption(args, "--mail");
            int? advanceDays = GetOptionalIntOption(args, "--advance-days", minValue: 1);
            float? zoom = GetOptionalFloatOption(args, "--zoom", minValue: 0.05f, exclusiveMin: true);
            string? screen = ValidateScreenOption(GetOption(args, "--screen"));
            string? instance = ValidateInstanceOption(GetOption(args, "--instance"));

            if (advanceDays.HasValue && time.HasValue)
            {
                throw new ArgumentException("`--time` cannot be combined with `--advance-days` (advancing days resets time of day to 0600).");
            }
            if (advanceDays.HasValue && instance != null && !instance.Equals("host", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("`--advance-days` must run against `host` (omit `--instance` or pass `--instance host`); active LAN clients are synchronized automatically.");
            }
            if (friendship != null)
            {
                var fp = friendship.Split(':');
                if (fp.Length != 2 || string.IsNullOrWhiteSpace(fp[0]) || !int.TryParse(fp[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                    throw new ArgumentException($"Invalid `--friendship {friendship}` (expected `<NpcName>:<Points>`, e.g. `Abigail:1000`).");
            }

            // 无修改参数时直接查当前环境状态（与 `player`/`ui`/`window` 保持一致，不另设 `--status`）
            int envTimeoutMs = advanceDays.HasValue ? Math.Max(60_000, advanceDays.Value * 15_000 + 30_000) : BridgeClient.DefaultReadTimeoutMs;

            // 双进程 LAN 联机下切日时，星露谷 `newDaySync.barrier("start")` 要求主机与全部入场客机同步进入 `NewDay`：
            // 在此处并发拉起所有已进世界的托管客机 `advance_day_peer` 任务，与主机 `world_control` 协同越过屏障。
            var peerTasks = new List<(string Instance, Task<(bool Connected, string ResponseJson, string? Error)> Task)>();
            if (advanceDays.HasValue)
            {
                foreach (var c in LiveGameController.ListManagedClientInstances())
                {
                    var (cConn, cStatus, _) = BridgeClient.TrySendJson("{\"action\":\"status\"}", connectTimeoutMs: 800, readTimeoutMs: 4000, instance: c.Instance);
                    if (!cConn)
                        continue;
                    bool clientInWorld = false;
                    try
                    {
                        using var doc = JsonDocument.Parse(cStatus);
                        clientInWorld = doc.RootElement.TryGetProperty("inWorld", out var iw) && iw.ValueKind == JsonValueKind.True;
                    }
                    catch { }
                    if (!clientInWorld)
                        continue;

                    string cInst = c.Instance;
                    string peerPayload = JsonSerializer.Serialize(new { action = "advance_day_peer", days = advanceDays.Value });
                    peerTasks.Add((cInst, Task.Run(() => BridgeClient.TrySendJson(peerPayload, connectTimeoutMs: 3000, readTimeoutMs: envTimeoutMs, instance: cInst))));
                }
            }

            string hostResp = BridgeClient.SendRequired(new
            {
                action = "world_control",
                season,
                day,
                year,
                time,
                weather,
                flash,
                money,
                friendship,
                addItem,
                mail,
                advanceDays,
                zoom,
                screen
            }, connectTimeoutMs: 5000, readTimeoutMs: envTimeoutMs, instance: instance);

            if (peerTasks.Count == 0)
            {
                Console.WriteLine(hostResp);
                return 0;
            }

            var syncedPeers = new List<object>();
            bool allPeersOk = true;
            foreach (var (cInst, task) in peerTasks)
            {
                var (pConn, pResp, pErr) = task.GetAwaiter().GetResult();
                if (pConn)
                {
                    try
                    {
                        using var pDoc = JsonDocument.Parse(pResp);
                        if (pDoc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.False)
                            allPeersOk = false;
                        syncedPeers.Add(JsonSerializer.Deserialize<object>(pResp)!);
                        continue;
                    }
                    catch { }
                }
                allPeersOk = false;
                syncedPeers.Add(new { ok = false, instance = cInst, error = pErr ?? "Peer day advance failed." });
            }

            var merged = JsonSerializer.Deserialize<Dictionary<string, object?>>(hostResp) ?? new Dictionary<string, object?>();
            merged["syncedClients"] = syncedPeers;
            if (!allPeersOk)
                merged["allClientsSynced"] = false;
            PrintJson(merged);
            return allPeersOk ? 0 : 1;
        }

        private static int RunMultiplayer(string[] args)
        {
            if (args.Length == 0)
            {
                Console.WriteLine(LiveGameController.GetMultiplayerOverviewJson());
                return 0;
            }

            if (LooksLikeOptionToken(args[0]))
            {
                if (args[0].Equals("--screen", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("`--screen` only applies to `mp remove-farmhand`.");
                throw new ArgumentException($"Unexpected option `{args[0]}` for `sdv-dev mp` without a subcommand (omit subcommand to query status, or pass `add-farmhand`, `remove-farmhand`, `add-client`, `remove-client`, or `messages`).");
            }

            string sub = args[0].Trim().ToLowerInvariant();
            string[] subArgs = args.Skip(1).ToArray();

            switch (sub)
            {
                case "add-farmhand":
                {
                    EnsureCommandOptions(
                        "mp add-farmhand",
                        subArgs,
                        valueOptions: new[] { "--name", "--timeout" },
                        booleanFlags: new[] { "--no-auto-join" },
                        allowPositional: false);
                    string? name = GetOption(subArgs, "--name");
                    int timeoutSec = GetIntOption(subArgs, "--timeout", defaultValue: 45, minValue: 5);
                    bool autoJoin = !HasFlag(subArgs, "--no-auto-join");

                    string resp = BridgeClient.SendJsonAllowingLogicalFailure(new
                    {
                        action = "mp_control",
                        sub = "add-farmhand",
                        name,
                        autoJoin,
                        timeoutSeconds = timeoutSec
                    }, out bool ok, connectTimeoutMs: 5000, readTimeoutMs: (timeoutSec + 15) * 1000, instance: "host");
                    Console.WriteLine(resp);
                    return ok ? 0 : 1;
                }

                case "remove-farmhand":
                {
                    EnsureCommandOptions(
                        "mp remove-farmhand",
                        subArgs,
                        valueOptions: new[] { "--screen" },
                        allowPositional: false);
                    int? targetScreen = GetOptionalIntOption(subArgs, "--screen", minValue: 1, maxValue: 3);
                    Console.WriteLine(BridgeClient.SendRequired(new
                    {
                        action = "mp_control",
                        sub = "remove-farmhand",
                        targetScreen
                    }, instance: "host"));
                    return 0;
                }

                case "add-client":
                {
                    EnsureCommandOptions(
                        "mp add-client",
                        subArgs,
                        valueOptions: new[] { "--name", "--instance", "--size", "--timeout", "--game-path" },
                        booleanFlags: new[] { "--background", "--show-console", "--focus", "--no-auto-join" },
                        allowPositional: false);
                    string? requestedInst = ValidateInstanceOption(GetOption(subArgs, "--instance"));
                    if (string.Equals(requestedInst, "host", StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException("`--instance host` is reserved for the host process; omit `--instance` or pass a client name such as `client` or `client2`.");
                    string? farmerName = GetOption(subArgs, "--name");
                    var sizePt = ParseDimensionPairOption(GetOption(subArgs, "--size"), "--size");
                    int timeoutSec = GetIntOption(subArgs, "--timeout", defaultValue: 90, minValue: 10);
                    bool background = HasFlag(subArgs, "--background");
                    bool showConsole = HasFlag(subArgs, "--show-console");
                    bool focus = HasFlag(subArgs, "--focus");
                    bool autoJoin = !HasFlag(subArgs, "--no-auto-join");

                    if (background && focus)
                        throw new ArgumentException("`--background` cannot be combined with `--focus`.");
                    if (background && showConsole)
                        throw new ArgumentException("`--background` cannot be combined with `--show-console`.");

                    var cfg = KbConfig.Load(GetOption(subArgs, "--game-path"));
                    if (string.IsNullOrWhiteSpace(cfg.GamePath))
                        throw new InvalidOperationException("Stardew Valley game path not found. Pass `--game-path <dir>` or run `sdv-dev sync` first.");

                    Console.WriteLine(LiveGameController.StartLanClientAndWait(
                        cfg.GamePath!,
                        requestedInst,
                        farmerName,
                        autoJoin,
                        backgroundOverride: background ? true : (bool?)null,
                        showConsole: showConsole,
                        focus: focus,
                        timeoutSeconds: timeoutSec,
                        windowWidth: sizePt?.X,
                        windowHeight: sizePt?.Y));
                    return 0;
                }

                case "remove-client":
                {
                    EnsureCommandOptions(
                        "mp remove-client",
                        subArgs,
                        valueOptions: new[] { "--instance" },
                        booleanFlags: new[] { "--force" },
                        allowPositional: false);
                    string? targetInst = ValidateInstanceOption(GetOption(subArgs, "--instance"), allowAll: true);
                    bool force = HasFlag(subArgs, "--force");
                    Console.WriteLine(LiveGameController.RemoveLanClient(targetInst, force));
                    return 0;
                }

                case "messages":
                {
                    EnsureCommandOptions(
                        "mp messages",
                        subArgs,
                        valueOptions: new[] { "--instance", "--limit" },
                        booleanFlags: new[] { "--clear" },
                        allowPositional: false);
                    string? inst = ValidateInstanceOption(GetOption(subArgs, "--instance"));
                    int limit = GetIntOption(subArgs, "--limit", defaultValue: 50, minValue: 1);
                    bool clear = HasFlag(subArgs, "--clear");
                    Console.WriteLine(BridgeClient.SendRequired(new
                    {
                        action = "mp_control",
                        sub = "messages",
                        limit,
                        clear
                    }, instance: inst));
                    return 0;
                }

                default:
                    throw new ArgumentException($"Unknown `mp` subcommand `{sub}` (omit subcommand to query status, or pass `add-farmhand`, `remove-farmhand`, `add-client`, `remove-client`, or `messages`).");
            }
        }
    }
}
