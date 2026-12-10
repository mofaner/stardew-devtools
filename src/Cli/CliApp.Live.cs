using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SdvKb.Build;
using SdvKb.Live;
using SdvKb.Project;

namespace SdvKb
{
    public static partial class CliApp
    {
        internal static string FormatLiveLockFree(string[] rawArgs)
        {
            string[] args = rawArgs.Skip(1).ToArray();
            EnsureCommandOptions("live", args, valueOptions: new[] { "--instance" }, allowPositional: false);
            string? instance = ValidateInstanceOption(GetOption(args, "--instance"));
            return LiveGameController.GetLiveStatusJson(instance) + Environment.NewLine;
        }

        private static int RunLiveStatus(string[] args)
        {
            string? instance = ValidateInstanceOption(GetOption(args, "--instance"));
            Console.WriteLine(LiveGameController.GetLiveStatusJson(instance));
            return 0;
        }

        private static int RunSaves()
        {
            PrintJson(LiveGameController.ListLocalSaves());
            return 0;
        }

        private static string? TryDetectCurrentDirModProject()
        {
            string cwd = Directory.GetCurrentDirectory();
            return File.Exists(Path.Combine(cwd, "manifest.json")) ? cwd : null;
        }

        private static int RunStart(string[] args)
        {
            var cfg = KbConfig.Load(GetOption(args, "--game-path"));
            string? save = GetOption(args, "--save");
            string? modsPath = GetOption(args, "--mods-path");
            // 仅在使用默认托管隔离沙盒时自动探测当前目录 `manifest.json`；显式指定 `--mods-path` 时不暗中覆盖用户既有目录，需同步工程请显式传 `--project`
            string? project = GetOption(args, "--project") ?? (string.IsNullOrWhiteSpace(modsPath) ? TryDetectCurrentDirModProject() : null);
            string? withModsRaw = GetOption(args, "--extra-mods");
            int? idleTimeoutMin = GetOptionalIntOption(args, "--idle-timeout", minValue: 0);
            string? windowMode = ParseAndValidateWindowModeOption(GetOption(args, "--window-mode"));
            bool? vsync = ParseOptionalBoolSwitch(GetOption(args, "--vsync"), "--vsync");
            var sizePt = ParseDimensionPairOption(GetOption(args, "--size"), "--size");
            bool maximize = HasFlag(args, "--maximize");
            // 始终在隔离测试目录启动（或用户显式 `--mods-path`），绝不触碰正式 `<GamePath>\Mods\`；
            // 默认隐藏 SMAPI 黑色控制台（需看黑框时传 `--show-console`）、默认不抢焦点（需聚焦传 `--focus`）、默认直进专属测试档（除非传 `--save`）。
            bool isolated = string.IsNullOrWhiteSpace(modsPath);
            bool resetTestWorld = HasFlag(args, "--reset-test-world");
            bool background = HasFlag(args, "--background");
            bool showConsole = HasFlag(args, "--show-console");
            bool focus = HasFlag(args, "--focus");
            if (!string.IsNullOrWhiteSpace(save) && resetTestWorld)
                throw new ArgumentException("`--save` cannot be combined with `--reset-test-world`.");
            if (background && focus)
                throw new ArgumentException("`--background` cannot be combined with `--focus`.");
            if (background && showConsole)
                throw new ArgumentException("`--background` cannot be combined with `--show-console`.");
            if (background && maximize)
                throw new ArgumentException("`--background` cannot be combined with `--maximize`.");
            if (maximize && sizePt.HasValue)
                throw new ArgumentException("`--maximize` cannot be combined with `--size`.");
            if (maximize && (windowMode == "fullscreen" || windowMode == "borderless"))
                throw new ArgumentException("`--maximize` only applies to `windowed` mode, not `fullscreen` or `borderless`.");

            bool testWorld = string.IsNullOrWhiteSpace(save) || resetTestWorld;
            bool hideConsole = !showConsole;
            bool noFocus = !focus;
            bool hold = HasFlag(args, "--hold");
            var extraMods = ParseCsvList(withModsRaw);
            int defaultTimeout = extraMods.Count > 0 ? 240 : 90;
            int timeout = GetIntOption(args, "--timeout", defaultValue: defaultTimeout);

            string json = LiveGameController.StartGameAndWait(
                cfg.GamePath,
                save,
                testWorld,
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
            string? instance = ValidateInstanceOption(GetOption(args, "--instance"));
            bool background = HasFlag(args, "--background");
            bool show = HasFlag(args, "--show");
            if (background && show)
                throw new ArgumentException("`--show` cannot be combined with `--background`.");

            bool noConsole = HasFlag(args, "--no-console");
            bool showConsole = HasFlag(args, "--show-console");
            if (noConsole && showConsole)
                throw new ArgumentException("`--no-console` cannot be combined with `--show-console`.");

            string? windowMode = ParseAndValidateWindowModeOption(GetOption(args, "--mode"));
            bool maximize = HasFlag(args, "--maximize");
            bool? vsync = ParseOptionalBoolSwitch(GetOption(args, "--vsync"), "--vsync");
            var sizePt = ParseDimensionPairOption(GetOption(args, "--size"), "--size");
            bool focus = HasFlag(args, "--focus");

            if (background && focus)
                throw new ArgumentException("`--background` cannot be combined with `--focus`.");
            if (background && showConsole)
                throw new ArgumentException("`--background` cannot be combined with `--show-console`.");
            if (background && maximize)
                throw new ArgumentException("`--background` cannot be combined with `--maximize`.");
            if (maximize && sizePt.HasValue)
                throw new ArgumentException("`--maximize` cannot be combined with `--size`.");
            if (maximize && (windowMode == "fullscreen" || windowMode == "borderless"))
                throw new ArgumentException("`--maximize` only applies to `windowed` mode, not `fullscreen` or `borderless`.");

            string? visibility = background ? "background" : (show ? "show" : null);
            bool? hideConsole = noConsole ? true : (showConsole ? false : (bool?)null);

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
            }, instance: instance));
            return 0;
        }

        private static string? ParseAndValidateWindowModeOption(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            string norm = raw!.Trim().ToLowerInvariant();
            return norm switch
            {
                "windowed" => "windowed",
                "borderless" => "borderless",
                "fullscreen" => "fullscreen",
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
                "on" => true,
                "off" => false,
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
            var cfg = KbConfig.Load(GetOption(args, "--game-path"));
            string? modsPath = GetOption(args, "--mods-path");
            string? project = GetOption(args, "--project") ?? (string.IsNullOrWhiteSpace(modsPath) ? TryDetectCurrentDirModProject() : null);
            string? save = GetOption(args, "--save");
            string? withModsRaw = GetOption(args, "--extra-mods");
            int? idleTimeoutMin = GetOptionalIntOption(args, "--idle-timeout", minValue: 0);
            string? windowMode = ParseAndValidateWindowModeOption(GetOption(args, "--window-mode"));
            bool? vsync = ParseOptionalBoolSwitch(GetOption(args, "--vsync"), "--vsync");
            var sizePt = ParseDimensionPairOption(GetOption(args, "--size"), "--size");
            bool maximize = HasFlag(args, "--maximize");
            // 始终在隔离测试目录重启（或用户显式 `--mods-path`），默认隐藏黑框控制台、不抢焦点并直接进入专属测试档；
            // 不传 `--background` 即为同桌面可见重启，传 `--background` 即为后台隐藏重启。
            bool isolated = string.IsNullOrWhiteSpace(modsPath);
            bool resetTestWorld = HasFlag(args, "--reset-test-world");
            bool background = HasFlag(args, "--background");
            bool showConsole = HasFlag(args, "--show-console");
            bool focus = HasFlag(args, "--focus");
            if (!string.IsNullOrWhiteSpace(save) && resetTestWorld)
                throw new ArgumentException("`--save` cannot be combined with `--reset-test-world`.");
            if (background && focus)
                throw new ArgumentException("`--background` cannot be combined with `--focus`.");
            if (background && showConsole)
                throw new ArgumentException("`--background` cannot be combined with `--show-console`.");
            if (background && maximize)
                throw new ArgumentException("`--background` cannot be combined with `--maximize`.");
            if (maximize && sizePt.HasValue)
                throw new ArgumentException("`--maximize` cannot be combined with `--size`.");
            if (maximize && (windowMode == "fullscreen" || windowMode == "borderless"))
                throw new ArgumentException("`--maximize` only applies to `windowed` mode, not `fullscreen` or `borderless`.");

            bool testWorld = string.IsNullOrWhiteSpace(save) || resetTestWorld;
            bool force = HasFlag(args, "--force");
            bool hold = HasFlag(args, "--hold");
            bool noFocus = !focus;
            bool? bgOverride = background;
            bool sameDesktop = !background;
            bool? hideConsoleOverride = showConsole ? false : true;
            var extraMods = ParseCsvList(withModsRaw);
            int defaultTimeout = extraMods.Count > 0 ? 240 : 90;
            int timeout = GetIntOption(args, "--timeout", defaultValue: defaultTimeout);

            string json = LiveGameController.RestartProject(
                project,
                cfg.GamePath,
                save,
                testWorld,
                force,
                timeout,
                isolated: isolated,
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

        private static List<string> ResolveTargetReloadInstances(string? explicitInstance)
        {
            if (!string.IsNullOrWhiteSpace(explicitInstance))
                return new List<string> { BridgeClient.NormalizeInstanceName(explicitInstance) };

            var targets = new List<string> { "host" };
            foreach (var c in LiveGameController.ListManagedClientInstances())
            {
                if (!targets.Contains(c.Instance, StringComparer.OrdinalIgnoreCase))
                    targets.Add(c.Instance);
            }
            return targets;
        }

        private static int RunReload(string[] args)
        {
            var cfg = KbConfig.Load(GetOption(args, "--game-path"));
            string? project = GetOption(args, "--project");
            string? id = GetOption(args, "--id");
            string? assetsRaw = GetOption(args, "--assets");
            string? dryOutPatch = GetOption(args, "--out");
            string? instance = ValidateInstanceOption(GetOption(args, "--instance"));
            bool assetsOnly = HasFlag(args, "--assets-only");
            bool reloadMap = HasFlag(args, "--reload-map");
            bool force = HasFlag(args, "--force");
            bool dryRun = HasFlag(args, "--dry-run");
            string? tierOpt = GetOption(args, "--tier");
            string requestedTier = (tierOpt ?? "auto").Trim().ToLowerInvariant();

            if (assetsOnly && (tierOpt != null || dryRun || force || !string.IsNullOrWhiteSpace(dryOutPatch)))
            {
                throw new ArgumentException("`--assets-only` cannot be combined with `--tier`, `--dry-run`, `--force`, or `--out`.");
            }
            if (!dryRun && !string.IsNullOrWhiteSpace(dryOutPatch))
            {
                throw new ArgumentException("`--out` only applies when `--dry-run` is specified.");
            }
            if (dryRun && !string.IsNullOrWhiteSpace(instance))
            {
                throw new ArgumentException("`--instance` does not apply with `--dry-run`.");
            }

            if (string.IsNullOrWhiteSpace(project) && string.IsNullOrWhiteSpace(id) && string.IsNullOrWhiteSpace(assetsRaw))
            {
                project = TryDetectCurrentDirModProject();
            }

            if (requestedTier != "auto" && requestedTier != "patch" && requestedTier != "remount")
            {
                throw new ArgumentException($"Invalid `--tier {requestedTier}` (expected `auto`, `patch`, or `remount`).");
            }

            string[] assets = ParseCsvList(assetsRaw).ToArray();
            var targetInstances = ResolveTargetReloadInstances(instance);

            // 统一合并原 `reload-assets`：传 `--assets-only` 时只编译 `.fx` 并热刷非二进制资产，完全不触碰 C# 程序集热更
            if (assetsOnly)
            {
                return RunAssetsOnlyHotReload(cfg, project, id, assets, reloadMap, targetInstances);
            }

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

                // 分支 A：Content Patcher 内容包（无 EntryDll）——沿用 CP 热重载管线（多进程联机时同步热刷全部活跃实例）
                if (string.IsNullOrWhiteSpace(entryDll))
                {
                    string primaryInst = targetInstances[0];
                    string activeModsRoot = LiveGameController.GetActiveModsRoot(cfg.GamePath, primaryInst);
                    var res = DotNet6ModCompiler.BuildAndOptionallyDeploy(fullModDir, cfg.GamePath, deploy: true, targetModsRootOverride: activeModsRoot);
                    if (string.IsNullOrWhiteSpace(id))
                        id = res.UniqueId;

                    if (targetInstances.Count == 1)
                    {
                        Console.WriteLine(BridgeClient.SendRequired(new
                        {
                            action = "reload_assets",
                            uniqueId = id,
                            assets,
                            reloadMap
                        }, instance: primaryInst));
                        return 0;
                    }

                    var perInstance = new List<object>();
                    foreach (var inst in targetInstances)
                    {
                        string resp = BridgeClient.SendRequired(new
                        {
                            action = "reload_assets",
                            uniqueId = id,
                            assets,
                            reloadMap
                        }, instance: inst);
                        perInstance.Add(new { instance = inst, bridge = JsonSerializer.Deserialize<object>(resp) });
                    }
                    PrintJson(new { ok = true, uniqueId = id, syncedInstances = perInstance });
                    return 0;
                }

                // 分支 B：C# SMAPI 模组 —— 双层零重启 C# + `.fx` 着色器 + 资源热更新管线（多进程联机时同步推送至全部活跃端）
                return RunCSharpModHotReload(cfg, fullModDir, id!, entryDll!, requestedTier, force, dryRun, dryOutPatch, assets, reloadMap, targetInstances);
            }

            if (targetInstances.Count == 1)
            {
                Console.WriteLine(BridgeClient.SendRequired(new
                {
                    action = "reload_assets",
                    uniqueId = id,
                    assets,
                    reloadMap
                }, instance: targetInstances[0]));
                return 0;
            }

            var syncedRaw = new List<object>();
            foreach (var inst in targetInstances)
            {
                string resp = BridgeClient.SendRequired(new
                {
                    action = "reload_assets",
                    uniqueId = id,
                    assets,
                    reloadMap
                }, instance: inst);
                syncedRaw.Add(new { instance = inst, bridge = JsonSerializer.Deserialize<object>(resp) });
            }
            PrintJson(new { ok = true, uniqueId = id, syncedInstances = syncedRaw });
            return 0;
        }

        private static int RunAssetsOnlyHotReload(
            KbConfig cfg,
            string? project,
            string? id,
            string[] assets,
            bool reloadMap,
            List<string> targetInstances,
            bool autoBypassedCSharp = false)
        {
            string primaryInst = targetInstances[0];
            string? deployedDir = null;
            var compiledShaders = new List<string>();
            if (!string.IsNullOrWhiteSpace(project))
            {
                string fullProj = Path.GetFullPath(project!);
                // 先自动编译全部 `.fx -> .mgfxo`，再精准同步非二进制资产并热刷（不编译 C#、不隐式触发 `check`）
                var (shadersOk, shaderOuts, shaderErrs) = ShaderCompiler.CompileAllInProject(fullProj);
                if (!shadersOk)
                {
                    PrintJson(new { ok = false, stage = "shader_compile", errors = shaderErrs });
                    return 1;
                }
                compiledShaders = shaderOuts;

                if (string.IsNullOrWhiteSpace(id))
                {
                    string mf = Path.Combine(fullProj, "manifest.json");
                    if (File.Exists(mf))
                        id = ModDependencyResolver.ParseManifestFile(mf)?.UniqueId;
                }

                string activeModsRoot = LiveGameController.GetActiveModsRoot(cfg.GamePath, primaryInst);
                string fallbackFolder = id ?? Path.GetFileName(fullProj);
                deployedDir = DotNet6ModCompiler.DeployAssetsOnlyToModsRoot(fullProj, activeModsRoot, fallbackFolder);
            }

            string bridgeResp = BridgeClient.SendRequired(new
            {
                action = "reload_assets",
                uniqueId = id,
                assets,
                compiledShaders = compiledShaders.Count > 0 ? compiledShaders : null,
                reloadMap
            }, instance: primaryInst);

            List<object>? extraSynced = null;
            if (targetInstances.Count > 1)
            {
                extraSynced = new List<object>();
                for (int i = 1; i < targetInstances.Count; i++)
                {
                    string peerInst = targetInstances[i];
                    string peerResp = BridgeClient.SendRequired(new
                    {
                        action = "reload_assets",
                        uniqueId = id,
                        assets,
                        compiledShaders = compiledShaders.Count > 0 ? compiledShaders : null,
                        reloadMap
                    }, instance: peerInst);
                    extraSynced.Add(new { instance = peerInst, bridge = JsonSerializer.Deserialize<object>(peerResp) });
                }
            }

            if (deployedDir != null)
            {
                PrintJson(new
                {
                    ok = true,
                    instance = primaryInst,
                    mode = autoBypassedCSharp ? "auto_assets_only" : "assets_only",
                    reason = autoBypassedCSharp ? "No C# source changes since active assembly; skipped Roslyn compile and hot-reloaded shaders/assets directly." : null,
                    deployedAssetsTo = deployedDir,
                    compiledShaders,
                    bridge = JsonSerializer.Deserialize<object>(bridgeResp),
                    syncedPeers = extraSynced
                });
            }
            else if (extraSynced != null)
            {
                PrintJson(new
                {
                    ok = true,
                    instance = primaryInst,
                    bridge = JsonSerializer.Deserialize<object>(bridgeResp),
                    syncedPeers = extraSynced
                });
            }
            else
            {
                Console.WriteLine(bridgeResp);
            }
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
            bool reloadMap,
            List<string> targetInstances)
        {
            string primaryInst = targetInstances[0];
            var totalSw = Stopwatch.StartNew();

            bool loaded = false;
            string? activeAsmName = null;
            string? activeMvid = null;
            string? loadedModDir = null;
            bool hasProvidedApi = false;
            int generation = 1;
            var dependentMods = new List<string>();

            int? probePid = null;
            string? probeModsPath = null;
            string? probeReason = null;
            string? probeModObjType = null;
            var probeLoadedMods = new List<string>();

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
                // 1. 先探测目标主实例内模组的当前活跃程序集 MVID、代数与依赖情况
                string probeRaw = BridgeClient.SendJsonAllowingLogicalFailure(new
                {
                    action = "hot_reload_probe",
                    uniqueId
                }, out bool probeOk, connectTimeoutMs: 4000, instance: primaryInst);

                if (!probeOk)
                {
                    Console.WriteLine(probeRaw);
                    return 1;
                }

                using (var probeDoc = JsonDocument.Parse(probeRaw))
                {
                    var root = probeDoc.RootElement;
                    loaded = root.TryGetProperty("loaded", out var ldEl) && ldEl.ValueKind == JsonValueKind.True;
                    if (root.TryGetProperty("pid", out var pidEl) && pidEl.TryGetInt32(out int pVal))
                        probePid = pVal;
                    if (root.TryGetProperty("modsPath", out var mpEl) && mpEl.ValueKind == JsonValueKind.String)
                        probeModsPath = mpEl.GetString();
                    if (root.TryGetProperty("probeReason", out var prEl) && prEl.ValueKind == JsonValueKind.String)
                        probeReason = prEl.GetString();
                    if (root.TryGetProperty("modObjectType", out var motEl) && motEl.ValueKind == JsonValueKind.String)
                        probeModObjType = motEl.GetString();
                    if (root.TryGetProperty("loadedModIds", out var lmEl) && lmEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in lmEl.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                                probeLoadedMods.Add(item.GetString()!);
                        }
                    }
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
                string diagSuffix = string.Empty;
                if (probePid.HasValue || probeLoadedMods.Count > 0)
                {
                    string pidPart = probePid.HasValue ? $"PID={probePid.Value}" : primaryInst;
                    string modsPart = probeLoadedMods.Count > 0 ? $", loaded code mods: [{string.Join(", ", probeLoadedMods)}]" : string.Empty;
                    string reasonPart = !string.IsNullOrWhiteSpace(probeReason) ? $", reason={probeReason}" : string.Empty;
                    diagSuffix = $" ({pidPart}{reasonPart}{modsPart})";
                }
                PrintJson(new
                {
                    ok = false,
                    stage = "probe",
                    instance = primaryInst,
                    pid = probePid,
                    modsPath = probeModsPath,
                    probeReason,
                    modObjectType = probeModObjType,
                    loadedModIds = probeLoadedMods.Count > 0 ? probeLoadedMods : null,
                    uniqueId,
                    error = $"Mod `{uniqueId}` is not currently loaded in the running SMAPI session (`{primaryInst}`){diagSuffix}. Run `sdv-dev restart --project \"{fullModDir}\"` once to mount it."
                });
                return 1;
            }

            // 1.5 自动感知仅改了 `.fx` / `.fxh` / 非代码资产（未动任何 `.cs`）时，免去全量 Roslyn 重编译，直接 0.2s 走纯着色器/资产热刷通道
            string currentCsFingerprint = string.Empty;
            if (!dryRun && !force && requestedTier == "auto")
            {
                if (CSharpHotReloadCompiler.IsProjectCSharpUnchangedForRunningSession(fullModDir, uniqueId, activeMvid, generation, out currentCsFingerprint))
                {
                    return RunAssetsOnlyHotReload(
                        cfg,
                        fullModDir,
                        uniqueId,
                        assets,
                        reloadMap,
                        targetInstances,
                        autoBypassedCSharp: true);
                }
            }
            else if (!dryRun)
            {
                currentCsFingerprint = CSharpHotReloadCompiler.ComputeProjectCSharpFingerprint(fullModDir);
            }

            // 2. 在触碰运行中游戏前，完成 `.fx` 编译、全量 C# 编译与 Tier-1/Tier-2 判定
            string activeModsRoot = LiveGameController.GetActiveModsRoot(cfg.GamePath, primaryInst);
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

            // 3. 先将最新的非二进制资产（`.mgfxo`、`assets/`、`i18n/`、`manifest.json`）同步到当前活跃 Mods 目录（默认隔离环境，绝不越界写入正式端 `Mods\`）
            string fallbackFolder = uniqueId;
            string deployedModDir = DotNet6ModCompiler.DeployAssetsOnlyToModsRoot(fullModDir, activeModsRoot, fallbackFolder);

            // 4. 向目标实例发送 Tier-1 原地方法补丁或 Tier-2 可回收 ALC 实例重挂载指令
            object primaryPayload = compileRes.SelectedTier == "patch"
                ? (object)new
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
                }
                : new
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
                };

            string bridgeResp = BridgeClient.SendJsonAllowingLogicalFailure(primaryPayload, out bool bridgeOk, connectTimeoutMs: 5000, instance: primaryInst);

            if (!bridgeOk)
            {
                Console.WriteLine(bridgeResp);
                return 1;
            }

            // 4.5 双进程 LAN 联机模式下，未指定 `--instance` 时自动向全部在线客机同步热更新，确保双端代码实时一致！
            List<object>? syncedPeers = null;
            if (targetInstances.Count > 1)
            {
                syncedPeers = new List<object>();
                for (int i = 1; i < targetInstances.Count; i++)
                {
                    string peerInst = targetInstances[i];
                    bool canReusePatch = compileRes.SelectedTier == "patch";
                    if (canReusePatch)
                    {
                        // 仅当客机当前活跃程序集名与 MVID 与主机完全一致时才直接复用 Tier-1 Patch（否则 Patch 内部引用名会不匹配）；
                        // 若主机此前已做过 Tier-2 remount 或客机后启动加载了不同 MVID，则直接对客机下发同份 FullAssemblyBytes 做 remount。
                        canReusePatch = false;
                        var (pConn, pProbeRaw, _) = BridgeClient.TrySendJson(
                            JsonSerializer.Serialize(new { action = "hot_reload_probe", uniqueId }),
                            connectTimeoutMs: 2000,
                            readTimeoutMs: 5000,
                            instance: peerInst);
                        if (pConn)
                        {
                            try
                            {
                                using var pDoc = JsonDocument.Parse(pProbeRaw);
                                var pr = pDoc.RootElement;
                                string? pAsm = pr.TryGetProperty("activeAssemblyName", out var aEl) && aEl.ValueKind == JsonValueKind.String ? aEl.GetString() : null;
                                string? pMvid = pr.TryGetProperty("activeModuleVersionId", out var mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString() : null;
                                if (!string.IsNullOrWhiteSpace(activeAsmName) && !string.IsNullOrWhiteSpace(activeMvid) &&
                                    string.Equals(pAsm, activeAsmName, StringComparison.Ordinal) &&
                                    string.Equals(pMvid, activeMvid, StringComparison.OrdinalIgnoreCase))
                                {
                                    canReusePatch = true;
                                }
                            }
                            catch { }
                        }
                    }

                    object peerPayload = canReusePatch || compileRes.FullAssemblyBytes == null
                        ? primaryPayload
                        : new
                        {
                            action = "hot_reload_csharp",
                            tier = "remount",
                            uniqueId,
                            generation,
                            fullAssemblyBase64 = Convert.ToBase64String(compileRes.FullAssemblyBytes),
                            fullPdbBase64 = compileRes.FullPdbBytes != null ? Convert.ToBase64String(compileRes.FullPdbBytes) : null,
                            compiledShaders = compileRes.CompiledShaders.Count > 0 ? compileRes.CompiledShaders : null,
                            assets,
                            reloadMap
                        };

                    string peerResp = BridgeClient.SendJsonAllowingLogicalFailure(peerPayload, out bool peerOk, connectTimeoutMs: 5000, instance: peerInst);
                    if (!peerOk && canReusePatch && compileRes.FullAssemblyBytes != null)
                    {
                        var remountPayload = new
                        {
                            action = "hot_reload_csharp",
                            tier = "remount",
                            uniqueId,
                            generation,
                            fullAssemblyBase64 = Convert.ToBase64String(compileRes.FullAssemblyBytes),
                            fullPdbBase64 = compileRes.FullPdbBytes != null ? Convert.ToBase64String(compileRes.FullPdbBytes) : null,
                            compiledShaders = compileRes.CompiledShaders.Count > 0 ? compileRes.CompiledShaders : null,
                            assets,
                            reloadMap
                        };
                        peerResp = BridgeClient.SendJsonAllowingLogicalFailure(remountPayload, out peerOk, connectTimeoutMs: 5000, instance: peerInst);
                    }
                    syncedPeers.Add(new
                    {
                        instance = peerInst,
                        ok = peerOk,
                        bridge = JsonSerializer.Deserialize<object>(peerResp)
                    });
                    if (!peerOk)
                    {
                        notices.Add($"Peer instance `{peerInst}` hot-reload returned ok=false; inspect `syncedPeers` for details.");
                    }
                }
            }

            // 5. 热更生效后：无锁同步更新工程目录与活跃 Mods 目录上的磁盘 DLL（供后续 `sdv-dev eval` 与下次冷启动直接读取最新签名）
            if (compileRes.FullAssemblyBytes != null)
            {
                SyncCompiledBinariesLockSafe(fullModDir, deployedModDir, entryDll, compileRes.FullAssemblyBytes, compileRes.FullPdbBytes);

                // 关键基线不变量：仅当发生 Tier-2 全实例重挂载（内存活跃程序集切换到了新 MVID）时才提交新基线！
                // Tier-1 热补丁期间内存基座程序集的 MVID 不变，保留原 MVID 基线可支持无限轮连续修改与随时改回原代码！
                if (compileRes.SelectedTier == "remount" && compileRes.PendingNewBaseline != null)
                {
                    compileRes.PendingNewBaseline.SourceFingerprint = currentCsFingerprint;
                    CSharpHotReloadCompiler.CommitBaselineSnapshot(compileRes.PendingNewBaseline, compileRes.FullAssemblyBytes);
                }
            }

            int nextGen = generation + 1;
            string nextActiveMvid = compileRes.SelectedTier == "remount" && !string.IsNullOrWhiteSpace(compileRes.NewModuleVersionId)
                ? compileRes.NewModuleVersionId
                : (activeMvid ?? string.Empty);
            CSharpHotReloadCompiler.RecordLastAppliedCSharpFingerprint(uniqueId, nextActiveMvid, nextGen, currentCsFingerprint);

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
                instance = primaryInst,
                uniqueId,
                tier = compileRes.SelectedTier,
                mode = compileRes.SelectedTier == "patch" ? "hot_patch_methods" : "hot_remount_instance",
                tierReason = compileRes.TierReason,
                totalElapsedMs = Math.Round(totalSw.Elapsed.TotalMilliseconds, 1),
                addedHelpers = compileRes.AddedHelperMethodNames.Count > 0 ? compileRes.AddedHelperMethodNames : null,
                compiledShaders = compileRes.CompiledShaders.Count > 0 ? compileRes.CompiledShaders : null,
                reboundShaderWrappers = reboundWrappers ?? new List<string>(),
                notices = notices.Count > 0 ? notices : null,
                bridge = JsonSerializer.Deserialize<object>(bridgeResp),
                syncedPeers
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

        private static int RunWarp(string[] args)
        {
            int facing = GetIntOption(args, "--facing", defaultValue: 2, minValue: 0, maxValue: 3);
            string? screen = ValidateScreenOption(GetOption(args, "--screen"));
            string? instance = ValidateInstanceOption(GetOption(args, "--instance"));
            bool allowEventsFlag = HasFlag(args, "--allow-events");
            bool? skipEvents = allowEventsFlag ? false : (bool?)null;
            bool? bypassFestival = (HasFlag(args, "--no-bypass-festival") || allowEventsFlag) ? false : (bool?)null;

            var pos = GetPositionalList(args, "--facing", "--screen", "--instance");
            if (pos.Count == 0)
            {
                PrintHelp("warp");
                return 1;
            }
            if (pos.Count > 2)
            {
                throw new ArgumentException($"Unexpected extra argument `{pos[2]}` for `sdv-dev warp`. Expected `<LocationName> [x,y]` (use comma-separated `x,y`).");
            }

            string loc = pos[0];
            int? x = null, y = null;
            if (pos.Count == 2)
            {
                var pt = ParsePoint2(pos[1]);
                if (!pt.HasValue)
                    throw new ArgumentException($"Invalid warp coordinates `{pos[1]}` (expected `x,y`, e.g. `45,71`).");
                x = pt.Value.X;
                y = pt.Value.Y;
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
            }, out bool warpOk, instance: instance);
            Console.WriteLine(warpResp);
            return warpOk ? 0 : 1;
        }

        private static int RunWait(string[] args)
        {
            bool untilReady = HasFlag(args, "--until-ready");
            int? ticksOpt = GetOptionalIntOption(args, "--ticks", minValue: 1);
            int ticks = ticksOpt ?? (untilReady ? 180 : 20);
            string? screen = ValidateScreenOption(GetOption(args, "--screen"));
            string? instance = ValidateInstanceOption(GetOption(args, "--instance"));

            string resp = BridgeClient.SendJsonAllowingLogicalFailure(new
            {
                action = "wait_ticks",
                ticks,
                untilReady,
                screen
            }, out bool ok, connectTimeoutMs: 5000, readTimeoutMs: 60_000, instance: instance);
            Console.WriteLine(resp);
            return ok ? 0 : 1;
        }

        private static int RunModConfig(string[] args)
        {
            bool noSave = HasFlag(args, "--no-save");
            bool reset = HasFlag(args, "--reset");
            bool hasGetFlag = HasFlag(args, "--get");
            string? getKey = GetOption(args, "--get");
            string? instance = ValidateInstanceOption(GetOption(args, "--instance"));
            if (hasGetFlag && (string.IsNullOrWhiteSpace(getKey) || getKey!.StartsWith("-", StringComparison.Ordinal)))
            {
                throw new ArgumentException("`--get` requires a key name; omit `--get` to read all config values.");
            }

            var pos = GetPositionalList(args, "--get", "--instance");
            if (pos.Count == 0)
            {
                PrintHelp("config");
                return 1;
            }

            string modId = pos[0];
            var setAssignments = new List<string>();
            for (int i = 1; i < pos.Count; i++)
            {
                string expr = pos[i];
                if (expr.IndexOf('=') <= 0)
                    throw new ArgumentException($"Invalid config assignment `{expr}` (expected `Key=Value`, or pass `--get <Key>` to read a single key).");
                setAssignments.Add(expr);
            }

            if (hasGetFlag && (setAssignments.Count > 0 || reset))
            {
                throw new ArgumentException("`--get` cannot be combined with `Key=Value` assignments or `--reset`.");
            }
            if (noSave && setAssignments.Count == 0 && !reset)
            {
                throw new ArgumentException("`--no-save` only applies when modifying or resetting config (`Key=Value` or `--reset`).");
            }

            Dictionary<string, object?>? setObj = null;
            if (setAssignments.Count > 0)
            {
                setObj = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var expr in setAssignments)
                {
                    int eq = expr.IndexOf('=');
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
            }, connectTimeoutMs: 5000, instance: instance));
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
            string? instance = ValidateInstanceOption(GetOption(args, "--instance"));
            Console.WriteLine(LiveGameController.StopGame(force, instance));
            return 0;
        }

        private static int RunMenu(string[] args)
        {
            string? instance = ValidateInstanceOption(GetOption(args, "--instance"));
            Console.WriteLine(BridgeClient.SendRequired(new { action = "exit_to_title" }, instance: instance));
            return 0;
        }

        private static int RunEval(string[] args)
        {
            var cfg = KbConfig.Load(GetOption(args, "--game-path"));
            string? file = GetOption(args, "--file");
            string? explicitCode = GetOption(args, "--code");
            string? screen = ValidateScreenOption(GetOption(args, "--screen"));
            string? instance = ValidateInstanceOption(GetOption(args, "--instance"));
            bool stdinFlag = HasFlag(args, "--stdin");

            int codeSources = (explicitCode != null ? 1 : 0)
                            + (!string.IsNullOrWhiteSpace(file) ? 1 : 0)
                            + (stdinFlag ? 1 : 0);
            if (codeSources > 1)
            {
                throw new ArgumentException("`--code`, `--file`, and `--stdin` cannot be combined.");
            }

            string code = string.Empty;
            if (!string.IsNullOrWhiteSpace(explicitCode))
                code = explicitCode!;
            else if (!string.IsNullOrWhiteSpace(file))
                code = File.ReadAllText(file!);
            else if (stdinFlag)
                code = Console.In.ReadToEnd();

            if (string.IsNullOrWhiteSpace(code))
            {
                PrintHelp("eval");
                return 1;
            }

            string activeModsRoot = LiveGameController.GetActiveModsRoot(cfg.GamePath, instance);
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
            }, connectTimeoutMs: 5000, readTimeoutMs: 60_000, instance: instance));
            return 0;
        }

        private static int RunConsoleCmd(string[] args)
        {
            string? instance = null;
            var cmdParts = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].Equals("--instance", StringComparison.OrdinalIgnoreCase))
                {
                    if (instance != null)
                        throw new ArgumentException("Duplicate option `--instance` for `sdv-dev cmd`.");
                    if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                        throw new ArgumentException("Option `--instance` requires a non-empty value for `sdv-dev cmd`.");
                    instance = ValidateInstanceOption(args[++i]);
                    continue;
                }
                cmdParts.Add(args[i]);
            }

            string raw = string.Join(" ", cmdParts).Trim();
            if (string.IsNullOrWhiteSpace(raw))
            {
                PrintHelp("cmd");
                return 1;
            }
            Console.WriteLine(BridgeClient.SendRequired(new { action = "console_cmd", command = raw }, instance: instance));
            return 0;
        }

        private static int RunPlayer(string[] args)
        {
            string? screen = ValidateScreenOption(GetOption(args, "--screen"));
            string? instance = ValidateInstanceOption(GetOption(args, "--instance"));
            string? speed = GetOption(args, "--speed");
            bool heal = HasFlag(args, "--heal");

            if (speed != null)
            {
                string trimmedSpd = speed.Trim();
                bool validSpeed = trimmedSpd.Equals("off", StringComparison.OrdinalIgnoreCase)
                    || (float.TryParse(trimmedSpd.TrimStart('+'), NumberStyles.Float, CultureInfo.InvariantCulture, out float spdNum)
                        && !float.IsNaN(spdNum) && !float.IsInfinity(spdNum));
                if (!validSpeed)
                    throw new ArgumentException($"Invalid `--speed {speed}` (expected number like `+5` / `-2` or `off`).");
            }

            bool? invincible = null;
            if (TryGetOptionalSwitchValue(args, "--godmode", out string? godVal))
            {
                invincible = godVal != null ? ParseOptionalBoolSwitch(godVal, "--godmode") : true;
            }

            Console.WriteLine(BridgeClient.SendRequired(new
            {
                action = "player",
                invincible,
                speed,
                heal,
                screen
            }, instance: instance));
            return 0;
        }

        private static int RunUi(string[] args)
        {
            bool close = HasFlag(args, "--close");
            string? idStr = GetOption(args, "--id");
            string? match = GetOption(args, "--match");
            string? respStr = GetOption(args, "--response");
            string? xyStr = GetOption(args, "--xy");
            string? screen = ValidateScreenOption(GetOption(args, "--screen"));
            string? instance = ValidateInstanceOption(GetOption(args, "--instance"));

            int uiActions = (close ? 1 : 0)
                          + (!string.IsNullOrWhiteSpace(idStr) ? 1 : 0)
                          + (!string.IsNullOrWhiteSpace(match) ? 1 : 0)
                          + (!string.IsNullOrWhiteSpace(respStr) ? 1 : 0)
                          + (!string.IsNullOrWhiteSpace(xyStr) ? 1 : 0);
            if (uiActions > 1)
            {
                throw new ArgumentException("Specify only one UI action (`--id`, `--match`, `--response`, `--xy`, or `--close`).");
            }

            // 无动作参数时查当前菜单组件；传入任意点击/关闭参数时直接执行 UI 操作（与 `player`/`config`/`window` 一致）
            if (uiActions == 0)
            {
                Console.WriteLine(BridgeClient.SendRequired(new { action = "ui", screen }, instance: instance));
                return 0;
            }

            int? compId = null;
            if (!string.IsNullOrWhiteSpace(idStr))
            {
                if (!int.TryParse(idStr, out int cid))
                    throw new ArgumentException($"Invalid `--id {idStr}` (expected integer component ID).");
                compId = cid;
            }
            int? respIdx = null;
            if (!string.IsNullOrWhiteSpace(respStr))
            {
                if (!int.TryParse(respStr, out int rid) || rid < 0)
                    throw new ArgumentException($"Invalid `--response {respStr}` (expected non-negative response index).");
                respIdx = rid;
            }
            int? x = null, y = null;
            if (!string.IsNullOrWhiteSpace(xyStr))
            {
                var pt = ParsePoint2(xyStr);
                if (!pt.HasValue)
                    throw new ArgumentException($"Invalid `--xy {xyStr}` (expected `x,y`).");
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
            }, instance: instance));
            return 0;
        }

        internal static string FormatLogsLockFree(string[] rawArgs)
        {
            string[] args = rawArgs.Skip(1).ToArray();
            EnsureCommandOptions("logs", args, new[] { "--level", "--tail", "--instance" }, allowPositional: false);

            string? level = GetOption(args, "--level");
            int tail = GetIntOption(args, "--tail", defaultValue: 40);
            string? instance = ValidateInstanceOption(GetOption(args, "--instance"));

            var entries = LiveGameController.ReadSmapiLogs(level, tail, instance);
            if (entries.Count == 0)
            {
                string logName = Path.GetFileName(LiveGameController.ResolveSmapiLogPathForInstance(instance));
                return $"No matching log entries found in {logName}." + Environment.NewLine;
            }

            return string.Join(Environment.NewLine, entries) + Environment.NewLine;
        }

        private static int RunLogs(string[] args)
        {
            Console.Write(FormatLogsLockFree(new[] { "logs" }.Concat(args).ToArray()));
            return 0;
        }
    }
}
