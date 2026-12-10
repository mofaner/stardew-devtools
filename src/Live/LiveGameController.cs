using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml.Linq;
using SdvKb.Build;
using SdvKb.Project;
using SdvKb.Validation;

namespace SdvKb.Live
{
    public sealed class SaveSummary
    {
        public string FolderName { get; set; } = string.Empty;
        public string FarmerName { get; set; } = string.Empty;
        public string FarmName { get; set; } = string.Empty;
        public string Date { get; set; } = string.Empty;
        public int Money { get; set; }
    }

    public static partial class LiveGameController
    {
        public static string SavesRoot =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "StardewValley", "Saves");

        public static string SmapiLatestLogPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "StardewValley", "ErrorLogs", "SMAPI-latest.txt");

        public static Process? FindRunningSmapiProcess()
        {
            return FindProcessForInstance("host");
        }

        public static void EnsureBridgeModInstalled(string gamePath, string? targetModsRootOverride = null)
        {
            string modsRoot = string.IsNullOrWhiteSpace(targetModsRootOverride)
                ? Path.Combine(gamePath, "Mods")
                : Path.GetFullPath(targetModsRootOverride!);

            string targetDir = Path.Combine(modsRoot, "_SdvDevBridge");
            Directory.CreateDirectory(targetDir);

            // 1. Primary path: Extract directly from embedded resources inside single-file `sdv-dev-worker.exe`!
            var asm = typeof(LiveGameController).Assembly;
            using Stream? dllStream = asm.GetManifestResourceStream("SdvDevBridge.dll");
            using Stream? manifestStream = asm.GetManifestResourceStream("SdvDevBridge.manifest.json");
            if (dllStream != null && manifestStream != null)
            {
                WriteStreamToFile(dllStream, Path.Combine(targetDir, "SdvDevBridge.dll"));
                WriteStreamToFile(manifestStream, Path.Combine(targetDir, "manifest.json"));
                return;
            }

            // 2. Fallback during local unbundled development
            string baseDir = AppContext.BaseDirectory;
            string bridgeSrc = Path.Combine(baseDir, "bridge");
            if (!File.Exists(Path.Combine(bridgeSrc, "SdvDevBridge.dll")))
                bridgeSrc = Path.Combine(KbConfig.InstalledLibDir, "bridge");

            if (!File.Exists(Path.Combine(bridgeSrc, "SdvDevBridge.dll")))
                throw new FileNotFoundException($"Embedded SdvDevBridge.dll resource not found and fallback `{bridgeSrc}` missing. Run `build.ps1`.");

            foreach (var f in Directory.GetFiles(bridgeSrc))
            {
                File.Copy(f, Path.Combine(targetDir, Path.GetFileName(f)), overwrite: true);
            }
        }

        private static void WriteStreamToFile(Stream src, string dstPath)
        {
            using var fs = new FileStream(dstPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            src.CopyTo(fs);
        }

        /// <summary>
        /// Queries the running bridge for its active `modsPath` (returning isolated `--mods-path` if active, or `&lt;GamePath&gt;\Mods`).
        /// </summary>
        public static string GetActiveModsRoot(string gamePath, string? instance = null)
        {
            string norm = BridgeClient.NormalizeInstanceName(instance);
            if (FindProcessForInstance(norm) != null)
            {
                var (conn, respJson, _) = BridgeClient.TrySendJson("{\"action\":\"status\"}", connectTimeoutMs: 700, instance: norm);
                if (conn)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(respJson);
                        if (doc.RootElement.TryGetProperty("modsPath", out var mp) && mp.ValueKind == JsonValueKind.String)
                        {
                            string? p = mp.GetString();
                            if (!string.IsNullOrWhiteSpace(p) && Directory.Exists(p))
                                return p!;
                        }
                    }
                    catch { }
                }
            }
            return Path.Combine(gamePath, "Mods");
        }

        // 无锁实时生命周期状态（供大型模组 150s+ 重启期间另一终端秒查 `sdv-dev live` 获取加载阶段与耗时）
        public static volatile string? ActiveLifecycleState;
        public static volatile string? ActiveLifecycleDetail;
        public static long LifecycleStartTick64;

        private static void SetLifecycleState(string? state, string? detail = null)
        {
            if (state == null)
            {
                ActiveLifecycleState = null;
                ActiveLifecycleDetail = null;
                return;
            }
            if (ActiveLifecycleState == null)
                LifecycleStartTick64 = Environment.TickCount64;
            ActiveLifecycleState = state;
            ActiveLifecycleDetail = detail;
        }

        public static List<string> ReadSmapiLogTailLines(int count = 3, string? logPathOverride = null)
        {
            var lines = new List<string>();
            try
            {
                string logPath = string.IsNullOrWhiteSpace(logPathOverride) ? SmapiLatestLogPath : logPathOverride!;
                if (!File.Exists(logPath))
                    return lines;

                using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                long seekPos = Math.Max(0L, fs.Length - 16384L);
                fs.Seek(seekPos, SeekOrigin.Begin);
                using var sr = new StreamReader(fs, Encoding.UTF8);
                if (seekPos > 0)
                    sr.ReadLine(); // 丢弃可能被截断的半行

                var allTail = new List<string>();
                string? line;
                while ((line = sr.ReadLine()) != null)
                {
                    string trimmed = line.Trim();
                    if (trimmed.Length > 0)
                        allTail.Add(trimmed.Length > 180 ? trimmed.Substring(0, 180) + "..." : trimmed);
                }

                int skip = Math.Max(0, allTail.Count - count);
                for (int i = skip; i < allTail.Count; i++)
                    lines.Add(allTail[i]);
            }
            catch { }
            return lines;
        }

        public static string GetLiveStatusJson(string? instance = null)
        {
            string norm = BridgeClient.NormalizeInstanceName(instance);
            bool isHost = norm == "host";
            string? lcState = isHost ? ActiveLifecycleState : null;
            string? lcDetail = isHost ? ActiveLifecycleDetail : null;
            double? lcElapsedSec = lcState != null
                ? Math.Round(Math.Max(0.0, (Environment.TickCount64 - LifecycleStartTick64) / 1000.0), 1)
                : (double?)null;

            var proc = FindProcessForInstance(norm);
            var rec = FindManagedInstance(norm);
            if (proc == null)
            {
                if (lcState != null)
                {
                    return JsonSerializer.Serialize(new
                    {
                        ok = true,
                        instance = norm,
                        running = false,
                        state = lcState,
                        lifecycleDetail = lcDetail,
                        elapsedSec = lcElapsedSec,
                        bridgeConnected = false,
                        inWorld = false,
                        recentSmapiLogs = ReadSmapiLogTailLines(3)
                    }, IndentedJson());
                }

                return JsonSerializer.Serialize(new
                {
                    ok = true,
                    instance = norm,
                    running = false,
                    state = "stopped",
                    bridgeConnected = false,
                    inWorld = false
                }, IndentedJson());
            }

            using (proc)
            {
                var (connected, respJson, err) = BridgeClient.TrySendJson("{\"action\":\"status\"}", connectTimeoutMs: 900, instance: norm);
                if (!connected)
                {
                    var tailLogs = ReadSmapiLogTailLines(3, rec?.LogPath);
                    return JsonSerializer.Serialize(new
                    {
                        ok = true,
                        instance = norm,
                        running = true,
                        pid = proc.Id,
                        state = lcState ?? "loading_smapi",
                        lifecycleDetail = lcDetail,
                        elapsedSec = lcElapsedSec,
                        bridgeConnected = false,
                        inWorld = false,
                        logPath = rec?.LogPath,
                        recentSmapiLogs = tailLogs,
                        note = lcState != null
                            ? $"SMAPI PID={proc.Id} is {lcState} ({lcElapsedSec:0.0}s elapsed) — bridge not ready yet."
                            : $"Process PID={proc.Id} ({norm}) is running without SdvDevBridge connected ({err})."
                    }, IndentedJson());
                }

                using var doc = JsonDocument.Parse(respJson);
                bool isInWorld = doc.RootElement.TryGetProperty("inWorld", out var iwEl) && iwEl.ValueKind == JsonValueKind.True;
                var dict = new Dictionary<string, object?>
                {
                    ["running"] = true,
                    ["pid"] = proc.Id,
                    ["state"] = lcState ?? (isInWorld ? "in_world" : "title_menu")
                };
                if (lcElapsedSec.HasValue)
                {
                    dict["elapsedSec"] = lcElapsedSec.Value;
                    if (!string.IsNullOrEmpty(lcDetail))
                        dict["lifecycleDetail"] = lcDetail;
                }
                foreach (var p in doc.RootElement.EnumerateObject())
                {
                    dict[p.Name] = JsonSerializer.Deserialize<object>(p.Value.GetRawText());
                }
                if (lcState != null && !isInWorld)
                {
                    dict["recentSmapiLogs"] = ReadSmapiLogTailLines(2, rec?.LogPath);
                }

                // 查询默认 host 时，若当前存在活跃的托管 LAN 客机进程，自动附带精简 `clients` 状态数组
                if (isHost)
                {
                    var clients = ListManagedClientInstances();
                    if (clients.Count > 0)
                    {
                        var clientSummaries = new List<object>();
                        foreach (var c in clients)
                        {
                            var (cConn, cJson, _) = BridgeClient.TrySendJson("{\"action\":\"status\"}", connectTimeoutMs: 600, readTimeoutMs: 3000, instance: c.Instance);
                            if (cConn)
                            {
                                try
                                {
                                    using var cd = JsonDocument.Parse(cJson);
                                    var cr = cd.RootElement;
                                    clientSummaries.Add(new
                                    {
                                        instance = c.Instance,
                                        pid = c.Pid,
                                        bridgeConnected = true,
                                        inWorld = cr.TryGetProperty("inWorld", out var ciw) && ciw.ValueKind == JsonValueKind.True,
                                        playerName = cr.TryGetProperty("playerName", out var cpn) && cpn.ValueKind == JsonValueKind.String ? cpn.GetString() : null,
                                        location = cr.TryGetProperty("location", out var cloc) && cloc.ValueKind == JsonValueKind.String ? cloc.GetString() : null,
                                        logPath = cr.TryGetProperty("logPath", out var clp) && clp.ValueKind == JsonValueKind.String ? clp.GetString() : c.LogPath
                                    });
                                    continue;
                                }
                                catch { }
                            }
                            clientSummaries.Add(new
                            {
                                instance = c.Instance,
                                pid = c.Pid,
                                bridgeConnected = false,
                                inWorld = false,
                                logPath = c.LogPath
                            });
                        }
                        dict["clients"] = clientSummaries;
                    }
                }

                return JsonSerializer.Serialize(dict, IndentedJson());
            }
        }

        public static List<SaveSummary> ListLocalSaves()
        {
            var list = new List<SaveSummary>();
            if (!Directory.Exists(SavesRoot))
                return list;

            foreach (var dir in Directory.GetDirectories(SavesRoot).OrderByDescending(Directory.GetLastWriteTimeUtc))
            {
                string folder = Path.GetFileName(dir);
                string infoFile = Path.Combine(dir, "SaveGameInfo");
                if (!File.Exists(infoFile))
                    continue;

                try
                {
                    var xdoc = XDocument.Load(infoFile);
                    var root = xdoc.Root;
                    if (root == null)
                        continue;

                    string name = root.Element("name")?.Value ?? "";
                    string farm = root.Element("farmName")?.Value ?? "";
                    string season = root.Element("seasonForSaveGame")?.Value ?? root.Element("currentSeason")?.Value ?? "";
                    string day = root.Element("dayOfMonthForSaveGame")?.Value ?? "";
                    string year = root.Element("yearForSaveGame")?.Value ?? "";
                    int.TryParse(root.Element("money")?.Value ?? "0", out int money);

                    list.Add(new SaveSummary
                    {
                        FolderName = folder,
                        FarmerName = name,
                        FarmName = farm,
                        Date = $"Year {year} Season {season} Day {day}".Trim(),
                        Money = money
                    });
                }
                catch
                {
                    list.Add(new SaveSummary { FolderName = folder });
                }
            }

            return list;
        }

        public const int DefaultBackgroundIdleTimeoutMinutes = 25;

        public static string StartGameAndWait(
            string gamePath,
            string? saveFolder,
            bool useDisposableTestWorld,
            int timeoutSeconds = 60,
            bool isolated = true,
            string? customModsPath = null,
            string? projectDir = null,
            IEnumerable<string>? extraWithMods = null,
            bool resetTestWorld = false,
            bool background = false,
            bool noFocus = false,
            bool hideConsole = true,
            bool hold = false,
            int? idleTimeoutMinutes = null,
            string? windowMode = null,
            bool maximize = false,
            bool? vsync = null,
            int? windowWidth = null,
            int? windowHeight = null)
        {
            // 严禁将 `--mods-path` 与内部托管隔离沙盒混为一谈：
            // - 未传 `--mods-path`：使用内部可重建沙盒 `isolated-mods`；
            // - 显式传了 `--mods-path`：视为用户自有既有模组目录，绝不清空整目录，仅保留全部既有模组并增量合入目标 `--project` 与 `_SdvDevBridge`！
            bool hasCustomModsPath = !string.IsNullOrWhiteSpace(customModsPath);
            bool useManagedSandbox = isolated && !hasCustomModsPath;

            if (hasCustomModsPath && extraWithMods != null && extraWithMods.Any())
            {
                throw new ArgumentException("`--extra-mods` only applies to the default isolated sandbox, not an existing `--mods-path` directory.");
            }

            string intendedModsRoot = hasCustomModsPath
                ? Path.GetFullPath(customModsPath!).TrimEnd('\\', '/')
                : (useManagedSandbox
                    ? ModDependencyResolver.DefaultIsolatedModsRoot.TrimEnd('\\', '/')
                    : Path.Combine(gamePath, "Mods").TrimEnd('\\', '/'));

            var existing = FindRunningSmapiProcess();
            if (existing != null)
            {
                var (conn, respJson, _) = BridgeClient.TrySendJson("{\"action\":\"status\"}", 1200);
                if (!conn)
                {
                    throw new InvalidOperationException(
                        $"Stardew Valley is already running (PID={existing.Id}) without SdvDevBridge connected. " +
                        "Please ask the user before closing a manually started game, or pass `--force` to `restart` if authorized.");
                }

                // Check if already running against a different mods directory (or missing the requested `--project` mod)
                using (var sDoc = JsonDocument.Parse(respJson))
                {
                    string activeModsRoot = sDoc.RootElement.TryGetProperty("modsPath", out var mpEl) && mpEl.ValueKind == JsonValueKind.String
                        ? Path.GetFullPath(mpEl.GetString()!).TrimEnd('\\', '/')
                        : Path.Combine(gamePath, "Mods").TrimEnd('\\', '/');
                    if (!activeModsRoot.Equals(intendedModsRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            $"Game is already running with mods directory `{activeModsRoot}`, while `{intendedModsRoot}` was requested. " +
                            "Use `sdv-dev restart ...` to relaunch with the target mods directory.");
                    }

                    if (!string.IsNullOrWhiteSpace(projectDir) && Directory.Exists(projectDir))
                    {
                        string mfPath = Path.Combine(Path.GetFullPath(projectDir!), "manifest.json");
                        string? reqModId = File.Exists(mfPath) ? ModDependencyResolver.ParseManifestFile(mfPath)?.UniqueId : null;
                        if (!string.IsNullOrWhiteSpace(reqModId) &&
                            sDoc.RootElement.TryGetProperty("mods", out var modsEl) &&
                            modsEl.ValueKind == JsonValueKind.Array)
                        {
                            bool foundInRunning = false;
                            var loadedIds = new List<string>();
                            foreach (var m in modsEl.EnumerateArray())
                            {
                                string? mid = m.TryGetProperty("uniqueId", out var uEl) && uEl.ValueKind == JsonValueKind.String ? uEl.GetString() : null;
                                if (string.IsNullOrWhiteSpace(mid))
                                    continue;
                                loadedIds.Add(mid!);
                                if (string.Equals(mid, reqModId, StringComparison.OrdinalIgnoreCase))
                                    foundInRunning = true;
                            }
                            if (!foundInRunning)
                            {
                                throw new InvalidOperationException(
                                    $"Game is already running (PID={existing.Id}) in `{activeModsRoot}`, but requested project mod `{reqModId}` is NOT loaded in that session " +
                                    $"(loaded: [{string.Join(", ", loadedIds.Take(15))}]). Use `sdv-dev restart --project \"{Path.GetFullPath(projectDir!)}\"` to switch projects.");
                            }
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(saveFolder))
                {
                    BridgeClient.SendRequired(new { action = "load_save", save = saveFolder });
                    string readyExisting = WaitUntilWorldReady(timeoutSeconds);
                    return ApplyRequestedWindowOverridesIfAny(readyExisting, windowMode, maximize, vsync, windowWidth, windowHeight);
                }
                if (useDisposableTestWorld || resetTestWorld)
                {
                    BridgeClient.SendRequired(new { action = "new_test_save", farmer = "SdvTester", farm = "SdvDevTest", reset = resetTestWorld });
                    string readyExisting = WaitUntilWorldReady(timeoutSeconds);
                    return ApplyRequestedWindowOverridesIfAny(readyExisting, windowMode, maximize, vsync, windowWidth, windowHeight);
                }
                return ApplyRequestedWindowOverridesIfAny(GetLiveStatusJson(), windowMode, maximize, vsync, windowWidth, windowHeight);
            }

            try
            {
                if (!string.IsNullOrWhiteSpace(projectDir) && Directory.Exists(projectDir))
                {
                    SetLifecycleState(ActiveLifecycleState ?? "starting", "Checking source freshness & compiling if needed");
                    DotNet6ModCompiler.EnsureProjectBuiltIfStale(projectDir!, gamePath);
                }

                SetLifecycleState(ActiveLifecycleState ?? "starting", "Staging mods and launching SMAPI");

                string? targetModsRoot = null;
                string? smapiModsPathArg = null;
                if (hasCustomModsPath)
                {
                    // 用户显式传入的 `--mods-path`（含自定义多模组联调目录或正式 `Mods\`）：
                    // 严禁调用 `StageIsolatedModsDirectory` 清空整目录！保留全部既有模组，仅按需增量补齐前置并单目录合入 `--project` 与 `_SdvDevBridge`。
                    targetModsRoot = Path.GetFullPath(customModsPath!);
                    Directory.CreateDirectory(targetModsRoot);

                    if (!string.IsNullOrWhiteSpace(projectDir) && Directory.Exists(projectDir))
                    {
                        ModDependencyResolver.EnsureRequiredPrerequisitesInModsRoot(projectDir, gamePath, targetModsRoot);
                        string fullProj = Path.GetFullPath(projectDir!);
                        string folderName = ResolveTargetModFolderName(fullProj);
                        DotNet6ModCompiler.DeployModFolderToModsRoot(fullProj, targetModsRoot, folderName);
                    }

                    string realGameMods = Path.GetFullPath(Path.Combine(gamePath, "Mods")).TrimEnd('\\', '/');
                    bool isRealGameMods = targetModsRoot.TrimEnd('\\', '/').Equals(realGameMods, StringComparison.OrdinalIgnoreCase);
                    smapiModsPathArg = isRealGameMods ? null : targetModsRoot;
                }
                else if (useManagedSandbox)
                {
                    var (isoDir, stagedIds, missingReq) = ModDependencyResolver.StageIsolatedModsDirectory(
                        gamePath,
                        customIsolatedDir: null,
                        projectDir,
                        extraWithMods);

                    if (missingReq.Count > 0)
                    {
                        throw new InvalidOperationException(
                            $"Cannot start isolated SMAPI session: missing required prerequisite mod(s): {string.Join(", ", missingReq)}. " +
                            "Install them into local `Mods` or run `sdv-dev deps add <UniqueID>` first.");
                    }
                    targetModsRoot = isoDir;
                    smapiModsPathArg = isoDir;
                    if (stagedIds.Count >= 5)
                    {
                        Daemon.WorkerDaemonServer.EmitStreamingProgress(
                            $"[sdv-dev] Staged {stagedIds.Count} isolated mods; launching SMAPI...");
                    }
                }
                else if (!string.IsNullOrWhiteSpace(projectDir))
                {
                    ModDependencyResolver.EnsureRequiredPrerequisitesInModsRoot(projectDir, gamePath, Path.Combine(gamePath, "Mods"));
                }

                EnsureBridgeModInstalled(gamePath, targetModsRoot);

                string smapiExe = Path.Combine(gamePath, "StardewModdingAPI.exe");
                if (!File.Exists(smapiExe))
                    throw new FileNotFoundException($"StardewModdingAPI.exe not found at `{smapiExe}`.");

                string? autoLoadEnv = null;
                if (!string.IsNullOrWhiteSpace(saveFolder))
                    autoLoadEnv = saveFolder!;
                else if (resetTestWorld)
                    autoLoadEnv = "__RESET_TEST_SAVE__";
                else if (useDisposableTestWorld)
                    autoLoadEnv = "__NEW_TEST_SAVE__";

                SetLifecycleState(ActiveLifecycleState ?? "starting", "Waiting for SMAPI & Content Patcher startup");
                int effectiveIdleMin = idleTimeoutMinutes ?? (background ? DefaultBackgroundIdleTimeoutMinutes : 0);
                var (brokeAway, _) = SpawnDetachedSmapiProcess(
                    smapiExe,
                    gamePath,
                    smapiModsPathArg,
                    autoLoadEnv,
                    background,
                    noFocus,
                    hideConsole,
                    effectiveIdleMin,
                    windowMode,
                    maximize,
                    vsync,
                    windowWidth,
                    windowHeight);

                string statusJson = WaitUntilNewBridgeSessionReady(
                    saveFolder,
                    useDisposableTestWorld,
                    resetTestWorld,
                    timeoutSeconds,
                    previousPidToIgnore: null);

                statusJson = ApplyRequestedWindowOverridesIfAny(statusJson, windowMode, maximize, vsync, windowWidth, windowHeight);
                return AttachEphemeralJobWarningIfNeeded(statusJson, brokeAway, hold, effectiveIdleMin);
            }
            finally
            {
                SetLifecycleState(null);
            }
        }

        public static void PrintAndHoldIfRequested(string readyJson, bool hold)
        {
            Console.WriteLine(readyJson);
            Console.Out.Flush();
            Console.Error.Flush();

            if (!hold)
                return;

            // 游戏已就绪并刷出 JSON 后，在当前持久 `--hold` 进程后台顺手承载热驻守护管道（零启动期 CPU 竞争，且不写 killable pid 防止误杀）
            _ = System.Threading.Tasks.Task.Run(() => Daemon.WorkerDaemonServer.RunDaemon(autoSpawned: false, writeKillablePidFile: false));

            // `--hold` 保活守望循环（配合 AI 宿主原生 `IsDaemon: true` 后台任务模式）：
            // 就绪 JSON 已经刷出到 stdout 供调用方读取，当前进程持续存活以维持宿主的 Job Object 不关闭，
            // 直到 `sdv-dev stop` 关闭游戏或隐藏窗口触发空闲超时自毁后干净退出。
            while (true)
            {
                Thread.Sleep(1000);
                if (FindRunningSmapiProcess() == null)
                    break;
            }
        }

        private static string ApplyRequestedWindowOverridesIfAny(
            string baseStatusJson,
            string? windowMode,
            bool maximize,
            bool? vsync,
            int? width,
            int? height)
        {
            if (string.IsNullOrWhiteSpace(windowMode) && !maximize && !vsync.HasValue && (!width.HasValue || !height.HasValue))
                return baseStatusJson;

            try
            {
                BridgeClient.TrySendJson(JsonSerializer.Serialize(new
                {
                    action = "window_control",
                    windowMode,
                    maximize,
                    vsync,
                    width,
                    height
                }), connectTimeoutMs: 2500);
                return GetLiveStatusJson();
            }
            catch
            {
                return baseStatusJson;
            }
        }

        private static string AttachEphemeralJobWarningIfNeeded(string statusJson, bool brokeAway, bool held, int effectiveIdleMin)
        {
            bool inPersistentDaemon = Daemon.WorkerDaemonServer.IsRunningInDaemon && !Daemon.WorkerDaemonServer.IsAutoSpawnedEphemeral;
            bool trappedInKillJob = !brokeAway && !held && !inPersistentDaemon && IsCurrentProcessInKillOnCloseJob();

            try
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(statusJson) as System.Text.Json.Nodes.JsonObject;
                if (node != null)
                {
                    if (held)
                        node["held"] = true;
                    if (effectiveIdleMin > 0)
                        node["idleTimeoutMinutes"] = effectiveIdleMin;
                    node["jobBreakaway"] = brokeAway;
                    if (trappedInKillJob)
                    {
                        node["inKillOnCloseJob"] = true;
                        node["jobWarning"] =
                            "Launched inside a host KILL_ON_JOB_CLOSE sandbox (CREATE_BREAKAWAY_FROM_JOB denied) without `--hold` or persistent `daemon start`. " +
                            "When this synchronous command exits, Windows may terminate SMAPI! " +
                            "Launch with `sdv-dev start ... --hold` using host `IsDaemon: true` (or start `sdv-dev daemon start` with `IsDaemon: true` first).";
                    }
                    return node.ToJsonString(IndentedJson());
                }
            }
            catch { }
            return statusJson;
        }

        private static string WaitUntilNewBridgeSessionReady(
            string? saveFolder,
            bool useDisposableTestWorld,
            bool resetTestWorld,
            int timeoutSeconds,
            int? previousPidToIgnore)
        {
            var sw = Stopwatch.StartNew();
            int nextHeartbeatSec = 10;

            while (sw.Elapsed.TotalSeconds < timeoutSeconds)
            {
                Thread.Sleep(650);
                var running = FindRunningSmapiProcess();
                bool validNewProc = running != null && (!previousPidToIgnore.HasValue || running.Id != previousPidToIgnore.Value);

                bool conn = false;
                string respJson = string.Empty;
                int loadedModCount = 0;

                if (validNewProc)
                {
                    (conn, respJson, _) = BridgeClient.TrySendJson("{\"action\":\"status\"}", 900);
                    if (conn)
                    {
                        if (string.IsNullOrWhiteSpace(saveFolder) && !useDisposableTestWorld && !resetTestWorld)
                        {
                            SetLifecycleState(null);
                            return GetLiveStatusJson();
                        }

                        using var doc = JsonDocument.Parse(respJson);
                        if (doc.RootElement.TryGetProperty("loadedModCount", out var mcEl) && mcEl.TryGetInt32(out int mc))
                            loadedModCount = mc;
                        if (doc.RootElement.TryGetProperty("inWorld", out var iw) && iw.ValueKind == JsonValueKind.True)
                        {
                            SetLifecycleState(null);
                            return GetLiveStatusJson();
                        }
                        SetLifecycleState(ActiveLifecycleState ?? "starting", $"Bridge connected ({loadedModCount} mods); loading save into world");
                    }
                    else
                    {
                        SetLifecycleState(ActiveLifecycleState ?? "starting", $"SMAPI PID={running!.Id} initializing mods / Content Patcher");
                    }
                }

                // 每 10 秒往 stderr 推送一行心跳进度（挂载 SVE + 里奇赛德村 300+ 地图耗时 150s+ 时不再黑盒静默，且保持 stdout 纯 JSON）
                if (sw.Elapsed.TotalSeconds >= nextHeartbeatSec)
                {
                    int elapsedInt = (int)Math.Round(sw.Elapsed.TotalSeconds);
                    var tail = ReadSmapiLogTailLines(1);
                    string lastLog = tail.Count > 0 ? $" | {tail[0]}" : string.Empty;
                    string stageText = !validNewProc
                        ? "Waiting for new SMAPI process to spawn"
                        : (!conn
                            ? $"SMAPI PID={running!.Id} loading mods/assets"
                            : $"Bridge ready ({loadedModCount} mods), entering world");
                    Daemon.WorkerDaemonServer.EmitStreamingProgress($"[sdv-dev +{elapsedInt}s/{timeoutSeconds}s] {stageText}{lastLog}");
                    nextHeartbeatSec += 12;
                }
            }

            throw new TimeoutException($"Timed out after {timeoutSeconds}s waiting for SMAPI / world load (for large modpacks like SVE+RSV, pass `--timeout 300`). Check `sdv-dev logs --level Error`.");
        }

        /// <summary>
        /// 编译并通过门禁后冷重启目标模组工程（热刷 C#/CP/.fx 统一走 `sdv-dev reload`，本方法只执行进程重启）。
        ///
        /// 【当初为什么要加同桌面 `self_restart` 与 `--background` 参数】：
        /// 1. 当玩家在可见屏幕打开了游戏，而 AI 在沙盒终端里调 `restart` 时，由旧游戏进程在退出前自举重开 (`self_restart`)
        ///    能让新游戏继承玩家的可见桌面原位刷新，而不是消失进 AI 不可见的后台沙盒桌面；
        /// 2. 反过来，万一玩家正在专心写代码、明确不想在桌面上看到弹窗，传入 `--background` (`background: true`) 就会关闭该可见会话
        ///    并切换为无打扰离屏隐藏模式。
        /// </summary>
        public static string RestartProject(
            string? modDir,
            string gamePath,
            string? saveFolder,
            bool useDisposableTestWorld,
            bool forceKillUnmanaged,
            int timeoutSeconds = 65,
            bool isolated = true,
            string? customModsPath = null,
            IEnumerable<string>? extraWithMods = null,
            bool resetTestWorld = false,
            bool? backgroundOverride = null,
            bool sameDesktopExplicit = false,
            bool noFocus = true,
            bool? hideConsoleOverride = null,
            bool hold = false,
            int? idleTimeoutMinutes = null,
            string? windowMode = null,
            bool maximize = false,
            bool? vsync = null,
            int? windowWidth = null,
            int? windowHeight = null)
        {
            SetLifecycleState("restarting", "Compiling & validating mod before restart");
            try
            {
                ModBuildResult? buildRes = null;

                bool hasCustomModsPath = !string.IsNullOrWhiteSpace(customModsPath);
                bool useManagedSandbox = isolated && !hasCustomModsPath;

                if (hasCustomModsPath && extraWithMods != null && extraWithMods.Any())
                {
                    throw new ArgumentException("`--extra-mods` only applies to the default isolated sandbox, not an existing `--mods-path` directory.");
                }

                // Step 1: Compile fresh DLL FIRST BEFORE touching the running game!
                // 职责边界：仅由 `sdv-dev check` 执行静态体检，`restart` 只校验编译通过即可安全重启。
                if (!string.IsNullOrWhiteSpace(modDir))
                {
                    buildRes = DotNet6ModCompiler.BuildAndOptionallyDeploy(modDir!, gamePath, deploy: false);
                    if (!buildRes.Success)
                    {
                        throw new InvalidOperationException($"C# Mod compilation failed (running game preserved):\n{buildRes.CompilerOutput}");
                    }
                }

            // Step 2: 若存在已托管的 LAN 客机进程，在主机重启前先优雅关闭，防止遗留断连的孤儿客机进程占用 DLL 锁与内存！
            StopAllManagedClients(force: true);

            // Step 3: Stage updated mod files into a lock-free `.staging` directory & decide whether to self-restart!
            var running = FindRunningSmapiProcess();
            string? previousSave = saveFolder;
            string? liveCurrentSave = null;
            bool effectiveBackground = backgroundOverride ?? false;

            if (running != null)
            {
                int oldPid = running.Id;
                var (conn, statusJson, _) = BridgeClient.TrySendJson("{\"action\":\"status\"}", 1200);
                if (!conn && !forceKillUnmanaged)
                {
                    throw new InvalidOperationException(
                        $"Game process PID={oldPid} is running without SdvDevBridge. Refusing to kill potential manual player session without `--force`.");
                }

                bool prevWasBackground = false;
                bool prevHideConsole = true;
                if (conn)
                {
                    try
                    {
                        using var sDoc = JsonDocument.Parse(statusJson);
                        if (sDoc.RootElement.TryGetProperty("backgroundMode", out var bgEl) && bgEl.ValueKind == JsonValueKind.True)
                            prevWasBackground = true;
                        if (sDoc.RootElement.TryGetProperty("hideConsole", out var hcEl) && hcEl.ValueKind == JsonValueKind.True)
                            prevHideConsole = true;

                        if (sDoc.RootElement.TryGetProperty("saveFolderName", out var sf) && sf.ValueKind == JsonValueKind.String)
                        {
                            liveCurrentSave = sf.GetString();
                            if (string.IsNullOrWhiteSpace(previousSave) && !useDisposableTestWorld && !resetTestWorld &&
                                !string.IsNullOrWhiteSpace(liveCurrentSave) && Directory.Exists(Path.Combine(SavesRoot, liveCurrentSave!)))
                            {
                                previousSave = liveCurrentSave;
                            }
                        }
                    }
                    catch { }

                    // 个人存档保护边界：若当前正在运行非 SdvDevTest_ 的玩家个人存档，未加 `--force` 严禁自动接管重启！
                    if (!forceKillUnmanaged &&
                        !string.IsNullOrWhiteSpace(liveCurrentSave) &&
                        !liveCurrentSave!.StartsWith("SdvDevTest_", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            $"Game is currently loaded into personal save `{liveCurrentSave}`. Refusing to auto-restart without `--force` (or exit to title via `sdv-dev menu` first).");
                    }
                }

                // 若调用方未显式传后台/控制台覆写，则默认继承上一轮会话的可见/后台/控制台属性
                effectiveBackground = backgroundOverride ?? prevWasBackground;
                bool effectiveHideConsoleForRestart = hideConsoleOverride ?? prevHideConsole;

                // 允许走同桌面无锁 self_restart 的条件：
                // 1) 未指定 `--background`；
                // 2) 调用方请求同桌面可见重启（`sameDesktopExplicit`），或上一轮本身就是可见的标题界面 / `SdvDevTest_` 专属测试档会话！
                bool allowSameDesktopSelfRestart = conn && !effectiveBackground &&
                    (sameDesktopExplicit || (!prevWasBackground &&
                        (string.IsNullOrWhiteSpace(liveCurrentSave) || liveCurrentSave!.StartsWith("SdvDevTest_", StringComparison.OrdinalIgnoreCase))));

                if (allowSameDesktopSelfRestart)
                {
                    // 注意：此时旧进程 `oldPid` 仍活着并锁着运行目录中的 `.dll`！
                    // 严禁直接修改/删除运行目录，必须先写入旁路无锁 `.staging` 目录，交由 `self_restart` 跳板脚本等 `oldPid` 死透后再覆盖！
                    var (finalModsRoot, stagingDir, swapTargetDir, swapMode) = PrepareLockFreeStagingForSelfRestart(
                        gamePath,
                        useManagedSandbox,
                        customModsPath,
                        modDir,
                        extraWithMods,
                        buildRes);

                    string smapiExe = Path.Combine(gamePath, "StardewModdingAPI.exe");
                    string? autoLoadEnv = ResolveAutoLoadEnvValue(previousSave, useDisposableTestWorld, resetTestWorld);

                    var (srConn, srJson, _) = BridgeClient.TrySendJson(JsonSerializer.Serialize(new
                    {
                        action = "self_restart",
                        smapiExe,
                        gamePath,
                        modsPath = finalModsRoot,
                        stagingDir,
                        swapTargetDir,
                        swapMode,
                        autoLoadSave = autoLoadEnv,
                        clientExe = ResolveCompanionClientExe(),
                        pwshExe = FindExecutableInPath("pwsh.exe"),
                        background = false,
                        hideConsole = effectiveHideConsoleForRestart,
                        noFocus
                    }), 2500);

                    if (srConn && srJson.Contains("\"ok\":true", StringComparison.OrdinalIgnoreCase))
                    {
                        SafeWaitForExitOrKill(running, waitMs: 10000, allowKill: true, killWaitMs: 4000);
                        string srReady = WaitUntilNewBridgeSessionReady(previousSave, useDisposableTestWorld, resetTestWorld, timeoutSeconds, previousPidToIgnore: oldPid);
                        return ApplyRequestedWindowOverridesIfAny(srReady, windowMode, maximize, vsync, windowWidth, windowHeight);
                    }
                }

                if (conn)
                    BridgeClient.TrySendJson("{\"action\":\"quit\"}", 1500);
                else
                    try { running.CloseMainWindow(); } catch { }

                SafeWaitForExitOrKill(running, waitMs: 10000, allowKill: true, killWaitMs: 5000);
                Thread.Sleep(400);
            }

            // Step 4: Deploy to normal/custom Mods root when not using managed sandbox; when using managed sandbox, StartGameAndWait stages isolated-mods!
            if (!useManagedSandbox && !string.IsNullOrWhiteSpace(modDir) && buildRes != null)
            {
                string targetRoot = hasCustomModsPath ? Path.GetFullPath(customModsPath!) : Path.Combine(gamePath, "Mods");
                Directory.CreateDirectory(targetRoot);
                ModDependencyResolver.EnsureRequiredPrerequisitesInModsRoot(modDir, gamePath, targetRoot);
                DotNet6ModCompiler.DeployModFolderToModsRoot(Path.GetFullPath(modDir!), targetRoot, buildRes.UniqueId);
            }

                return StartGameAndWait(
                    gamePath,
                    previousSave,
                    useDisposableTestWorld,
                    timeoutSeconds,
                    isolated: useManagedSandbox,
                    customModsPath: customModsPath,
                    projectDir: useManagedSandbox ? modDir : null,
                    extraWithMods: useManagedSandbox ? extraWithMods : null,
                    resetTestWorld: resetTestWorld,
                    background: effectiveBackground,
                    noFocus: noFocus,
                    hideConsole: hideConsoleOverride ?? true,
                    hold: hold,
                    idleTimeoutMinutes: idleTimeoutMinutes,
                    windowMode: windowMode,
                    maximize: maximize,
                    vsync: vsync,
                    windowWidth: windowWidth,
                    windowHeight: windowHeight);
            }
            finally
            {
                SetLifecycleState(null);
            }
        }

        private static string ResolveTargetModFolderName(string fullProjDir)
        {
            string folderName = Path.GetFileName(fullProjDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(folderName) || folderName.Equals("src", StringComparison.OrdinalIgnoreCase))
            {
                string mf = Path.Combine(fullProjDir, "manifest.json");
                string? uid = File.Exists(mf) ? ModDependencyResolver.ParseManifestFile(mf)?.UniqueId : null;
                if (!string.IsNullOrWhiteSpace(uid))
                    return uid!;
            }
            return string.IsNullOrWhiteSpace(folderName) ? "Mod" : folderName;
        }

        /// <summary>
        /// 在旧游戏进程仍存活锁住运行目录 DLL 时，将下一轮所需的全部模组与桥接层写入独立的无锁旁路暂存目录（`.staging`），
        /// 供 `self_restart` 派生脚本在 `Wait-Process -Id <oldPid>` 结束后安全替换。
        ///
        /// 【防误删铁律】：
        /// - 仅当 `useManagedSandbox == true`（默认 `~/.local/share/sdv-dev/isolated-mods`）才允许走 `replace_dir` 整目录替换；
        /// - 凡用户显式传入 `--mods-path`（无论 `_MegaCompatMods` 还是正式 `Mods\`）一律走 `merge_subdirs` 单子目录合入，绝不清空整目录！
        /// </summary>
        private static (string? FinalModsRoot, string? StagingDir, string? SwapTargetDir, string? SwapMode) PrepareLockFreeStagingForSelfRestart(
            string gamePath,
            bool useManagedSandbox,
            string? customModsPath,
            string? modDir,
            IEnumerable<string>? extraWithMods,
            ModBuildResult? buildRes)
        {
            if (useManagedSandbox)
            {
                string finalIso = Path.TrimEndingDirectorySeparator(ModDependencyResolver.DefaultIsolatedModsRoot);
                string stagingIso = finalIso + ".staging";

                var (_, _, missingReq) = ModDependencyResolver.StageIsolatedModsDirectory(
                    gamePath,
                    stagingIso,
                    modDir,
                    extraWithMods,
                    preserveConfigsFromExistingDir: finalIso);

                if (missingReq.Count > 0)
                    throw new InvalidOperationException($"Missing required prerequisite mod(s): {string.Join(", ", missingReq)}.");

                EnsureBridgeModInstalled(gamePath, stagingIso);
                return (finalIso, stagingIso, finalIso, "replace_dir");
            }
            else
            {
                string targetModsRoot = !string.IsNullOrWhiteSpace(customModsPath)
                    ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(customModsPath!))
                    : Path.TrimEndingDirectorySeparator(Path.Combine(gamePath, "Mods"));
                Directory.CreateDirectory(targetModsRoot);

                string stagingModsRoot = Path.Combine(KbConfig.DataDir, "custom-mods-restart-staging");
                if (Directory.Exists(stagingModsRoot))
                    Directory.Delete(stagingModsRoot, recursive: true);
                Directory.CreateDirectory(stagingModsRoot);

                if (!string.IsNullOrWhiteSpace(modDir) && buildRes != null)
                {
                    ModDependencyResolver.EnsureRequiredPrerequisitesInModsRoot(modDir, gamePath, targetModsRoot);
                    string fullProj = Path.GetFullPath(modDir!);
                    string existingDstInTarget = DotNet6ModCompiler.ResolveExistingOrDefaultTargetModDir(fullProj, targetModsRoot, buildRes.UniqueId);
                    string desiredSubName = Path.GetFileName(existingDstInTarget);
                    string stagedSub = DotNet6ModCompiler.DeployModFolderToModsRoot(fullProj, stagingModsRoot, desiredSubName);
                    string desiredStagedSub = Path.Combine(stagingModsRoot, desiredSubName);
                    if (!Path.GetFullPath(stagedSub).Equals(Path.GetFullPath(desiredStagedSub), StringComparison.OrdinalIgnoreCase))
                    {
                        Directory.Move(stagedSub, desiredStagedSub);
                        stagedSub = desiredStagedSub;
                    }
                    // 保留目标目录里已有的 config.json，防止 merge_subdirs 替换子目录时丢掉玩家/测试配置
                    string existingCfg = Path.Combine(existingDstInTarget, "config.json");
                    string stagedCfg = Path.Combine(stagedSub, "config.json");
                    if (File.Exists(existingCfg) && !File.Exists(stagedCfg))
                    {
                        try
                        {
                            using var fs = new FileStream(existingCfg, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                            using var sr = new StreamReader(fs, Encoding.UTF8);
                            File.WriteAllText(stagedCfg, sr.ReadToEnd(), new UTF8Encoding(false));
                        }
                        catch { }
                    }
                }
                EnsureBridgeModInstalled(gamePath, stagingModsRoot);

                string realGameMods = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(gamePath, "Mods")));
                bool isRealGameMods = targetModsRoot.Equals(realGameMods, StringComparison.OrdinalIgnoreCase);
                return (isRealGameMods ? null : targetModsRoot, stagingModsRoot, targetModsRoot, "merge_subdirs");
            }
        }

        private static string? ResolveAutoLoadEnvValue(string? saveFolder, bool useDisposableTestWorld, bool resetTestWorld)
        {
            if (!string.IsNullOrWhiteSpace(saveFolder))
                return saveFolder!;
            if (resetTestWorld)
                return "__RESET_TEST_SAVE__";
            if (useDisposableTestWorld)
                return "__NEW_TEST_SAVE__";
            return null;
        }

        public static string StopGame(bool force, string? instance = null)
        {
            if (!string.IsNullOrWhiteSpace(instance))
            {
                string norm = BridgeClient.NormalizeInstanceName(instance);
                if (norm != "host")
                {
                    return RemoveLanClient(norm, force);
                }

                var hostProc = FindProcessForInstance("host");
                if (hostProc == null)
                    return JsonSerializer.Serialize(new { ok = true, instance = "host", message = "Host game is not running." }, IndentedJson());

                using (hostProc)
                {
                    StopManagedInstanceCore("host", hostProc.Id, force);
                    return JsonSerializer.Serialize(new { ok = true, instance = "host", stoppedPid = hostProc.Id }, IndentedJson());
                }
            }

            // 默认清场：先优雅关闭全部托管 LAN 客机，再关闭主机，绝不留僵尸客机进程
            var stoppedClients = new List<object>();
            foreach (var c in ListManagedClientInstances())
            {
                StopManagedInstanceCore(c.Instance, c.Pid, force);
                stoppedClients.Add(new { instance = c.Instance, pid = c.Pid });
            }

            var running = FindProcessForInstance("host");
            if (running == null)
            {
                if (stoppedClients.Count > 0)
                    return JsonSerializer.Serialize(new { ok = true, stoppedClients, message = "Host was not running; stopped remaining LAN client(s)." }, IndentedJson());
                return JsonSerializer.Serialize(new { ok = true, message = "Game is not running." }, IndentedJson());
            }

            using (running)
            {
                var (conn, _, _) = BridgeClient.TrySendJson("{\"action\":\"quit\"}", 1500, instance: "host");
                if (!conn)
                {
                    if (!force)
                        throw new InvalidOperationException($"Game PID={running.Id} has no bridge connected. Pass `--force` if authorized to stop it.");
                    try { running.CloseMainWindow(); } catch { }
                }

                SafeWaitForExitOrKill(running, waitMs: 8000, allowKill: force, killWaitMs: 4000);

                try
                {
                    string hostReg = Path.Combine(GetInstancesRegistryDir(), "host.json");
                    if (File.Exists(hostReg))
                        File.Delete(hostReg);
                }
                catch { }

                if (stoppedClients.Count > 0)
                    return JsonSerializer.Serialize(new { ok = true, stoppedPid = running.Id, stoppedClients }, IndentedJson());

                return JsonSerializer.Serialize(new { ok = true, stoppedPid = running.Id }, IndentedJson());
            }
        }

        public static string WaitUntilWorldReady(int timeoutSeconds)
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < timeoutSeconds)
            {
                Thread.Sleep(600);
                var (conn, respJson, _) = BridgeClient.TrySendJson("{\"action\":\"status\"}", 1000);
                if (!conn)
                    continue;
                using var doc = JsonDocument.Parse(respJson);
                if (doc.RootElement.TryGetProperty("inWorld", out var iw) && iw.ValueKind == JsonValueKind.True)
                    return GetLiveStatusJson();
            }
            throw new TimeoutException($"Timed out after {timeoutSeconds}s waiting for `inWorld=true`.");
        }

        public static List<string> ReadSmapiLogs(string? levelFilter, int tailCount, string? instance = null)
        {
            var result = new List<string>();
            string logPath = ResolveSmapiLogPathForInstance(instance);
            if (!File.Exists(logPath))
                return result;

            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            string all = sr.ReadToEnd();

            var entries = new List<(string Level, string FullText)>();
            var curSb = new StringBuilder();
            string curLevel = "INFO";
            var headerRegex = new Regex(@"^\[(\d{2}:\d{2}:\d{2})\s+(TRACE|DEBUG|INFO|WARN|ERROR|ALERT)\s+([^\]]+)\]", RegexOptions.IgnoreCase);

            foreach (var line in all.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
            {
                var m = headerRegex.Match(line);
                if (m.Success)
                {
                    if (curSb.Length > 0)
                        entries.Add((curLevel, curSb.ToString().TrimEnd()));
                    curSb.Clear();
                    curLevel = m.Groups[2].Value.ToUpperInvariant();
                    curSb.AppendLine(line);
                }
                else if (curSb.Length > 0)
                {
                    curSb.AppendLine(line);
                }
            }
            if (curSb.Length > 0)
                entries.Add((curLevel, curSb.ToString().TrimEnd()));

            IEnumerable<(string Level, string FullText)> filtered = entries;
            if (!string.IsNullOrWhiteSpace(levelFilter))
            {
                string lf = levelFilter!.Trim().ToUpperInvariant();
                if (lf != "TRACE" && lf != "DEBUG" && lf != "INFO" && lf != "WARN" && lf != "ERROR" && lf != "ALERT")
                {
                    throw new ArgumentException($"Invalid `--level {levelFilter}` (expected `Trace`, `Debug`, `Info`, `Warn`, `Error`, or `Alert`).");
                }

                // SMAPI 的 `LogLevel.Alert` 是给玩家看的紫色高亮通知（如模组更新/未开 Steam 成就提示），并非报错级；
                // 因此 `--level Error` 只筛 `ERROR`，`--level Warn` 筛 `WARN`/`ERROR`，查 `ALERT` 单独传 `--level Alert`。
                if (lf == "ERROR")
                    filtered = filtered.Where(e => e.Level == "ERROR");
                else if (lf == "WARN")
                    filtered = filtered.Where(e => e.Level == "WARN" || e.Level == "ERROR");
                else
                    filtered = filtered.Where(e => e.Level.Equals(lf, StringComparison.OrdinalIgnoreCase));
            }

            var list = filtered.ToList();
            return list.Skip(Math.Max(0, list.Count - tailCount)).Select(e => e.FullText).ToList();
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO
        {
            public int cb;
            public string lpReserved;
            public string lpDesktop;
            public string lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcessW(
            string? lpApplicationName,
            StringBuilder lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string? lpCurrentDirectory,
            ref STARTUPINFO lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool IsProcessInJob(IntPtr processHandle, IntPtr jobHandle, out bool result);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool QueryInformationJobObject(
            IntPtr hJob,
            int jobObjectInfoClass,
            IntPtr lpJobObjectInfo,
            uint cbJobObjectInfoLength,
            out uint lpReturnLength);

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        private static bool IsCurrentProcessInKillOnCloseJob()
        {
            const int JobObjectExtendedLimitInformation = 9;
            const uint JOB_OBJECT_LIMIT_BREAKAWAY_OK = 0x00000800;
            const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

            try
            {
                if (!IsProcessInJob(GetCurrentProcess(), IntPtr.Zero, out bool inJob) || !inJob)
                    return false;

                int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
                IntPtr ptr = Marshal.AllocHGlobal(size);
                try
                {
                    if (QueryInformationJobObject(IntPtr.Zero, JobObjectExtendedLimitInformation, ptr, (uint)size, out _))
                    {
                        var info = Marshal.PtrToStructure<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>(ptr);
                        uint flags = info.BasicLimitInformation.LimitFlags;
                        return (flags & JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE) != 0 &&
                               (flags & JOB_OBJECT_LIMIT_BREAKAWAY_OK) == 0;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static (bool BrokeAway, int SpawnedPid) SpawnDetachedSmapiProcess(
            string smapiExe,
            string gamePath,
            string? customModsRoot,
            string? autoLoadSaveValue,
            bool background = false,
            bool noFocus = false,
            bool hideConsole = false,
            int idleTimeoutMinutes = 0,
            string? windowMode = null,
            bool maximize = false,
            bool? vsync = null,
            int? windowWidth = null,
            int? windowHeight = null,
            string? instanceName = null,
            string? joinLanAddress = null,
            string? autoJoinFarmerName = null,
            string? windowPos = null)
        {
            const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
            const uint CREATE_NEW_CONSOLE = 0x00000010;
            const uint CREATE_NEW_PROCESS_GROUP = 0x00000200;
            const uint CREATE_BREAKAWAY_FROM_JOB = 0x01000000;
            const int ERROR_ACCESS_DENIED = 5;
            const int STARTF_USESHOWWINDOW = 0x00000001;
            const short SW_HIDE = 0;
            const short SW_SHOWNORMAL = 1;
            const short SW_SHOWNOACTIVATE = 4;

            // Prefer hosting SMAPI inside modern `pwsh.exe` (or direct UTF-8 console fallback) WITHOUT `SW_SHOWMINNOACTIVE`,
            // so: (1) SDL2/MonoGame initializes the game window at full resolution instead of a clipped half-black rect,
            // and (2) console runs in UTF-8 + modern PowerShell styling instead of legacy CP936 SimSun conhost!
            string? pwshExe = FindExecutableInPath("pwsh.exe");
            string appExe;
            StringBuilder cmdLine;

            if (!string.IsNullOrWhiteSpace(pwshExe) && File.Exists(pwshExe))
            {
                appExe = pwshExe!;
                string psSmapi = EscapeSingleQuotedPowerShell(smapiExe);
                var psScript = new StringBuilder();
                string? clientExe = ResolveCompanionClientExe();
                if (!string.IsNullOrWhiteSpace(clientExe) && File.Exists(clientExe))
                {
                    psScript.Append($"& '{EscapeSingleQuotedPowerShell(clientExe!)}' --init-console; ");
                }
                psScript.Append($"[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; & '{psSmapi}'");
                if (!string.IsNullOrWhiteSpace(customModsRoot))
                {
                    string cleanMods = Path.TrimEndingDirectorySeparator(Path.GetFullPath(customModsRoot!));
                    psScript.Append($" --mods-path '{EscapeSingleQuotedPowerShell(cleanMods)}'");
                }

                cmdLine = new StringBuilder();
                cmdLine.Append(QuoteCommandLineArg(pwshExe!))
                       .Append(" -NoLogo -NoProfile -ExecutionPolicy Bypass -Command ")
                       .Append(QuoteCommandLineArg(psScript.ToString()));
            }
            else
            {
                appExe = smapiExe;
                cmdLine = new StringBuilder(QuoteCommandLineArg(smapiExe));
                if (!string.IsNullOrWhiteSpace(customModsRoot))
                {
                    string cleanModsRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(customModsRoot!));
                    cmdLine.Append(" --mods-path ").Append(QuoteCommandLineArg(cleanModsRoot));
                }
            }

            // Build Unicode environment block inheriting current env + SDV_DEV_* overrides
            var envDict = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (DictionaryEntry de in Environment.GetEnvironmentVariables())
            {
                string? k = de.Key?.ToString();
                string? v = de.Value?.ToString();
                if (!string.IsNullOrEmpty(k) && v != null)
                    envDict[k!] = v;
            }
            envDict["SDV_DEV_AUTOMATION"] = "1";
            envDict["SDL_VIDEO_MINIMIZE_ON_FOCUS_LOSS"] = "0";
            if (noFocus || background)
                envDict["SDL_WINDOW_NO_ACTIVATION_WHEN_SHOWN"] = "1";
            else
                envDict.Remove("SDL_WINDOW_NO_ACTIVATION_WHEN_SHOWN");

            if (background)
                envDict["SDV_DEV_BACKGROUND"] = "1";
            else
                envDict.Remove("SDV_DEV_BACKGROUND");

            if (hideConsole)
                envDict["SDV_DEV_HIDE_CONSOLE"] = "1";
            else
                envDict.Remove("SDV_DEV_HIDE_CONSOLE");

            if (!string.IsNullOrWhiteSpace(autoLoadSaveValue))
                envDict["SDV_DEV_AUTOLOAD_SAVE"] = autoLoadSaveValue!;
            else
                envDict.Remove("SDV_DEV_AUTOLOAD_SAVE");

            if (idleTimeoutMinutes > 0)
                envDict["SDV_DEV_IDLE_TIMEOUT_MIN"] = idleTimeoutMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture);
            else
                envDict.Remove("SDV_DEV_IDLE_TIMEOUT_MIN");

            if (!string.IsNullOrWhiteSpace(windowMode))
                envDict["SDV_DEV_WINDOW_MODE"] = windowMode!;
            else
                envDict.Remove("SDV_DEV_WINDOW_MODE");

            if (maximize)
                envDict["SDV_DEV_MAXIMIZE"] = "1";
            else
                envDict.Remove("SDV_DEV_MAXIMIZE");

            if (vsync.HasValue)
                envDict["SDV_DEV_VSYNC"] = vsync.Value ? "1" : "0";
            else
                envDict.Remove("SDV_DEV_VSYNC");

            if (windowWidth.HasValue && windowHeight.HasValue)
                envDict["SDV_DEV_WINDOW_SIZE"] = $"{windowWidth.Value}x{windowHeight.Value}";
            else
                envDict.Remove("SDV_DEV_WINDOW_SIZE");

            if (!string.IsNullOrWhiteSpace(instanceName) && !string.Equals(instanceName.Trim(), "host", StringComparison.OrdinalIgnoreCase))
                envDict["SDV_DEV_INSTANCE"] = BridgeClient.NormalizeInstanceName(instanceName);
            else
                envDict.Remove("SDV_DEV_INSTANCE");

            if (!string.IsNullOrWhiteSpace(joinLanAddress))
                envDict["SDV_DEV_JOIN_LAN"] = joinLanAddress!.Trim();
            else
                envDict.Remove("SDV_DEV_JOIN_LAN");

            if (!string.IsNullOrWhiteSpace(autoJoinFarmerName))
                envDict["SDV_DEV_AUTO_JOIN_NAME"] = autoJoinFarmerName!.Trim();
            else
                envDict.Remove("SDV_DEV_AUTO_JOIN_NAME");

            if (!string.IsNullOrWhiteSpace(windowPos))
                envDict["SDV_DEV_WINDOW_POS"] = windowPos!.Trim();
            else
                envDict.Remove("SDV_DEV_WINDOW_POS");

            var envBlockSb = new StringBuilder();
            foreach (var kv in envDict)
            {
                envBlockSb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
            }
            envBlockSb.Append('\0');
            byte[] envBytes = Encoding.Unicode.GetBytes(envBlockSb.ToString());

            string cmdLineSnapshot = cmdLine.ToString();
            IntPtr envPtr = Marshal.AllocHGlobal(envBytes.Length);
            try
            {
                Marshal.Copy(envBytes, 0, envPtr, envBytes.Length);
                var si = new STARTUPINFO
                {
                    cb = Marshal.SizeOf<STARTUPINFO>(),
                    dwFlags = STARTF_USESHOWWINDOW
                    // 【当初为什么要显式补齐所有分支的 wShowWindow】：
                    // 1. 当 `background` 或 `hideConsole` (`--no-console`) 为真时，外层控制台以 `SW_HIDE` 启动，不弹黑框（`--no-console` 模式下由 BridgeMod 单独点亮 SDL_app 游戏窗口）；
                    // 2. 当正常前台启动 (`background=false && noFocus=false`) 时必须显式传 `SW_SHOWNORMAL (1)`，否则 `dwFlags=0` 会继承隐藏宿主终端的隐藏属性导致窗口“隐身”！
                };
                if (background || hideConsole)
                    si.wShowWindow = SW_HIDE;
                else if (noFocus)
                    si.wShowWindow = SW_SHOWNOACTIVATE;
                else
                    si.wShowWindow = SW_SHOWNORMAL;

                uint baseFlags = CREATE_UNICODE_ENVIRONMENT | CREATE_NEW_CONSOLE | CREATE_NEW_PROCESS_GROUP;
                bool brokeAway = false;
                var cmdTryBreakaway = new StringBuilder(cmdLineSnapshot);

                // 先安全尝试 `CREATE_BREAKAWAY_FROM_JOB`：若宿主作业组允许脱离，则即便同步命令退出也不会连坐杀死游戏；
                // 若宿主作业组未开放 `JOB_OBJECT_LIMIT_BREAKAWAY_OK` 返回 `ERROR_ACCESS_DENIED (5)`，立即自动回退普通创建。
                bool ok = CreateProcessW(
                    appExe,
                    cmdTryBreakaway,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    bInheritHandles: false,
                    dwCreationFlags: baseFlags | CREATE_BREAKAWAY_FROM_JOB,
                    envPtr,
                    gamePath,
                    ref si,
                    out var pi);

                if (ok)
                {
                    brokeAway = true;
                }
                else if (Marshal.GetLastWin32Error() == ERROR_ACCESS_DENIED)
                {
                    var cmdFallback = new StringBuilder(cmdLineSnapshot);
                    ok = CreateProcessW(
                        appExe,
                        cmdFallback,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        bInheritHandles: false,
                        dwCreationFlags: baseFlags,
                        envPtr,
                        gamePath,
                        ref si,
                        out pi);
                }

                if (!ok)
                {
                    int winErr = Marshal.GetLastWin32Error();
                    throw new InvalidOperationException($"Failed to launch SMAPI process via CreateProcessW (Win32 error={winErr}).");
                }

                int spawnedPid = pi.dwProcessId;
                if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
                if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
                return (brokeAway, spawnedPid);
            }
            finally
            {
                Marshal.FreeHGlobal(envPtr);
            }
        }

        private static string EscapeSingleQuotedPowerShell(string s) => s.Replace("'", "''");

        private static string? ResolveCompanionClientExe()
        {
            try
            {
                string? procPath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(procPath))
                {
                    string? dir = Path.GetDirectoryName(procPath);
                    if (!string.IsNullOrWhiteSpace(dir))
                    {
                        string cand = Path.Combine(dir, "sdv-dev.exe");
                        if (File.Exists(cand))
                            return cand;
                    }
                }
            }
            catch { }

            string fallback = Path.Combine(AppContext.BaseDirectory, "sdv-dev.exe");
            if (File.Exists(fallback))
                return fallback;

            return FindExecutableInPath("sdv-dev.exe");
        }

        private static string? FindExecutableInPath(string exeName)
        {
            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrWhiteSpace(pathEnv))
                return null;
            foreach (var dir in pathEnv.Split(';'))
            {
                if (string.IsNullOrWhiteSpace(dir))
                    continue;
                try
                {
                    string cand = Path.Combine(dir.Trim(), exeName);
                    if (File.Exists(cand))
                        return cand;
                }
                catch { }
            }
            return null;
        }

        private static string QuoteCommandLineArg(string arg)
        {
            if (string.IsNullOrEmpty(arg))
                return "\"\"";
            if (arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '\"' }) < 0)
                return arg;

            var sb = new StringBuilder();
            sb.Append('\"');
            for (int i = 0; ; i++)
            {
                int numBackslashes = 0;
                while (i < arg.Length && arg[i] == '\\')
                {
                    i++;
                    numBackslashes++;
                }

                if (i == arg.Length)
                {
                    sb.Append('\\', numBackslashes * 2);
                    break;
                }
                else if (arg[i] == '\"')
                {
                    sb.Append('\\', numBackslashes * 2 + 1);
                    sb.Append('\"');
                }
                else
                {
                    sb.Append('\\', numBackslashes);
                    sb.Append(arg[i]);
                }
            }
            sb.Append('\"');
            return sb.ToString();
        }

        private static JsonSerializerOptions IndentedJson() => JsonDefaults.Pretty;
    }
}
