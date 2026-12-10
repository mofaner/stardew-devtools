using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace SdvKb.Live
{
    public sealed class ManagedInstanceInfo
    {
        public string Instance { get; set; } = "host";
        public string Role { get; set; } = "host";
        public int Pid { get; set; }
        public string PipeName { get; set; } = string.Empty;
        public string? LogPath { get; set; }
        public string? ModsPath { get; set; }
        public string? LanTarget { get; set; }
        public string? StartedAtUtc { get; set; }
    }

    public static partial class LiveGameController
    {
        public static string GetInstancesRegistryDir()
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "sdv-dev",
                "instances");
            Directory.CreateDirectory(dir);
            return dir;
        }

        /// <summary>
        /// 判定进程是否为真正存活中的进程，过滤 Windows 内核残留的“僵尸/幽灵 EPROCESS 句柄”：
        /// 当游戏发生原生层崩溃（如 `ntdll.dll` 0xC00000FF/0xC0000005）但父会话仍持有未关闭的进程句柄时，
        /// `Process.GetProcessesByName` 依然会枚举到该死进程，表现为 `Threads.Count == 0`、工作集约 36 KB，
        /// 且访问 `HasExited`/`WaitForExit`/`Kill` 会抛 `Win32Exception (拒绝访问)`，导致后续 `start`/`restart --force` 被卡死。
        /// 同时区分“管理员提权运行的真实玩家进程”：提权进程虽可能对 `HasExited` 报拒绝访问，但其 `Threads.Count > 0` 且工作集正常，绝不误判为僵尸。
        /// </summary>
        internal static bool IsProcessActuallyAlive(Process proc)
        {
            try
            {
                // `NtQuerySystemInformation` 返回的 `Threads.Count == 0` 是 Windows 已终止僵尸 EPROCESS 的确定特征
                if (proc.Threads.Count == 0)
                    return false;
            }
            catch
            {
                return false;
            }

            try
            {
                if (proc.HasExited)
                    return false;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                try
                {
                    // 极小工作集（< 1 MB）配合拒绝访问属于崩溃残留幽灵句柄；正常提权游戏（数百 MB）保守按存活处理
                    if (proc.WorkingSet64 < 1024L * 1024L)
                        return false;
                }
                catch
                {
                    return false;
                }
            }
            catch
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// 容忍进程在等待退出期间变为原生崩溃僵尸句柄（`WaitForExit`/`CloseMainWindow`/`Kill` 抛拒绝访问或进程已消失）。
        /// </summary>
        private static void SafeWaitForExitOrKill(Process proc, int waitMs, bool allowKill, int killWaitMs = 4000)
        {
            if (!IsProcessActuallyAlive(proc))
                return;

            bool exited = false;
            try
            {
                exited = proc.WaitForExit(waitMs);
            }
            catch
            {
                if (!IsProcessActuallyAlive(proc))
                    return;
            }

            if (!exited && allowKill && IsProcessActuallyAlive(proc))
            {
                try
                {
                    proc.Kill();
                    proc.WaitForExit(killWaitMs);
                }
                catch
                {
                    // 已退出或变为僵尸句柄时忽略
                }
            }
        }

        private static bool IsSmapiProcessAlive(int pid)
        {
            if (pid <= 0)
                return false;
            try
            {
                using var p = Process.GetProcessById(pid);
                if (!IsProcessActuallyAlive(p))
                    return false;
                string name = p.ProcessName;
                return name.Equals("StardewModdingAPI", StringComparison.OrdinalIgnoreCase) ||
                       name.Equals("Stardew Valley", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public static Process[] FindRunningSmapiProcesses()
        {
            var list = new List<Process>();
            foreach (var name in new[] { "StardewModdingAPI", "Stardew Valley" })
            {
                try
                {
                    foreach (var p in Process.GetProcessesByName(name))
                    {
                        if (IsProcessActuallyAlive(p))
                            list.Add(p);
                        else
                            try { p.Dispose(); } catch { }
                    }
                }
                catch { }
            }
            return list.ToArray();
        }

        public static bool HasAnyRunningSmapiProcess()
        {
            var procs = FindRunningSmapiProcesses();
            bool any = procs.Length > 0;
            foreach (var p in procs)
            {
                try { p.Dispose(); } catch { }
            }
            return any;
        }

        /// <summary>
        /// 枚举当前存活的托管游戏实例（`host` 及全部 LAN `client*` 进程），并自动清理已退出进程的过期注册文件。
        /// </summary>
        public static List<ManagedInstanceInfo> ListManagedInstances()
        {
            var result = new List<ManagedInstanceInfo>();
            string dir = GetInstancesRegistryDir();
            if (!Directory.Exists(dir))
                return result;

            foreach (var file in Directory.GetFiles(dir, "*.json"))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file, Encoding.UTF8));
                    var root = doc.RootElement;
                    int pid = root.TryGetProperty("pid", out var pidEl) && pidEl.TryGetInt32(out int parsedPid) ? parsedPid : 0;
                    if (!IsSmapiProcessAlive(pid))
                    {
                        try { File.Delete(file); } catch { }
                        continue;
                    }

                    string instName = root.TryGetProperty("instance", out var inEl) && inEl.ValueKind == JsonValueKind.String
                        ? BridgeClient.NormalizeInstanceName(inEl.GetString())
                        : BridgeClient.NormalizeInstanceName(Path.GetFileNameWithoutExtension(file));

                    result.Add(new ManagedInstanceInfo
                    {
                        Instance = instName,
                        Role = root.TryGetProperty("role", out var rEl) && rEl.ValueKind == JsonValueKind.String
                            ? rEl.GetString()!
                            : (instName == "host" ? "host" : "client"),
                        Pid = pid,
                        PipeName = root.TryGetProperty("pipeName", out var pEl) && pEl.ValueKind == JsonValueKind.String
                            ? pEl.GetString()!
                            : BridgeClient.GetPipeName(instName),
                        LogPath = root.TryGetProperty("logPath", out var lEl) && lEl.ValueKind == JsonValueKind.String ? lEl.GetString() : null,
                        ModsPath = root.TryGetProperty("modsPath", out var mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString() : null,
                        LanTarget = root.TryGetProperty("lanTarget", out var ltEl) && ltEl.ValueKind == JsonValueKind.String ? ltEl.GetString() : null,
                        StartedAtUtc = root.TryGetProperty("startedAtUtc", out var sEl) && sEl.ValueKind == JsonValueKind.String ? sEl.GetString() : null
                    });
                }
                catch
                {
                    try { File.Delete(file); } catch { }
                }
            }

            return result
                .OrderBy(i => i.Instance == "host" ? 0 : 1)
                .ThenBy(i => i.Instance, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static List<ManagedInstanceInfo> ListManagedClientInstances() =>
            ListManagedInstances().Where(i => !i.Instance.Equals("host", StringComparison.OrdinalIgnoreCase)).ToList();

        public static ManagedInstanceInfo? FindManagedInstance(string? instance)
        {
            string norm = BridgeClient.NormalizeInstanceName(instance);
            return ListManagedInstances().FirstOrDefault(i => i.Instance.Equals(norm, StringComparison.OrdinalIgnoreCase));
        }

        public static Process? FindProcessForInstance(string? instance)
        {
            string norm = BridgeClient.NormalizeInstanceName(instance);
            var rec = FindManagedInstance(norm);
            if (rec != null)
            {
                try
                {
                    var proc = Process.GetProcessById(rec.Pid);
                    if (IsProcessActuallyAlive(proc))
                        return proc;
                    proc.Dispose();
                }
                catch { }
            }

            if (norm != "host")
                return null;

            // 兼容外部手动启动的未写注册文件的单机进程：排除已知托管客机 PID 与已崩溃僵尸句柄后取首个存活 SMAPI 进程
            var clientPids = new HashSet<int>(ListManagedClientInstances().Select(c => c.Pid));
            foreach (var name in new[] { "StardewModdingAPI", "Stardew Valley" })
            {
                var procs = Process.GetProcessesByName(name);
                Process? chosen = null;
                foreach (var p in procs)
                {
                    if (chosen == null && !clientPids.Contains(p.Id) && IsProcessActuallyAlive(p))
                        chosen = p;
                    else
                        try { p.Dispose(); } catch { }
                }
                if (chosen != null)
                    return chosen;
            }
            return null;
        }

        public static string ResolveSmapiLogPathForInstance(string? instance)
        {
            string norm = BridgeClient.NormalizeInstanceName(instance);

            // 1. 优先查目标实例在线 Bridge 回报的真实 LogManager.LogFile.Path（最准确）
            var (conn, respJson, _) = BridgeClient.TrySendJson("{\"action\":\"status\"}", connectTimeoutMs: 600, readTimeoutMs: 4000, instance: norm);
            if (conn)
            {
                try
                {
                    using var doc = JsonDocument.Parse(respJson);
                    if (doc.RootElement.TryGetProperty("logPath", out var lpEl) && lpEl.ValueKind == JsonValueKind.String)
                    {
                        string? p = lpEl.GetString();
                        if (!string.IsNullOrWhiteSpace(p) && File.Exists(p))
                            return p!;
                    }
                }
                catch { }
            }

            // 2. 查实例注册表记录的 logPath（即便刚退出或正在加载也能精准读到 SMAPI-latest.player-2.txt）
            var rec = FindManagedInstance(norm);
            if (rec != null && !string.IsNullOrWhiteSpace(rec.LogPath) && File.Exists(rec.LogPath))
                return rec.LogPath!;

            if (norm == "host")
                return SmapiLatestLogPath;

            throw new InvalidOperationException(
                $"No active instance or SMAPI log path found for `--instance {norm}`. Run `sdv-dev mp` to list active instances.");
        }

        private static string AllocateNextClientInstanceName(string? requested)
        {
            var activeNames = new HashSet<string>(
                ListManagedInstances().Select(i => i.Instance),
                StringComparer.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(requested))
            {
                string norm = BridgeClient.NormalizeInstanceName(requested);
                if (norm == "host" || norm == "all")
                    throw new ArgumentException($"Invalid client instance name `{requested}` (`host` and `all` are reserved).");
                if (activeNames.Contains(norm))
                    throw new InvalidOperationException($"Client instance `{norm}` is already running. Use a different `--instance` name or remove it via `sdv-dev mp remove-client --instance {norm}`.");
                return norm;
            }

            if (!activeNames.Contains("client"))
                return "client";
            for (int n = 2; n <= 8; n++)
            {
                string cand = $"client{n}";
                if (!activeNames.Contains(cand))
                    return cand;
            }
            throw new InvalidOperationException("Too many active LAN client instances; remove unused clients with `sdv-dev mp remove-client --instance all`.");
        }

        /// <summary>
        /// 本机双进程真实 LAN 联机一键启动器（`sdv-dev mp add-client`）：
        /// 1. 通知主机开放本地 `LidgrenServer`（127.0.0.1:24642，不依赖 Steam、不扰好友）并自动补齐空闲小屋农夫槽位；
        /// 2. 复用主机当前激活的隔离 `Mods` 目录拉起第二个独立 `StardewModdingAPI` 进程，分配专属管道名与错开窗口位置；
        /// 3. 客机进程进入标题后自动直连 `127.0.0.1:24642`、选空闲槽位并完成捏脸入场，直到 `inWorld=true` 返回完整联机状态。
        /// </summary>
        public static string StartLanClientAndWait(
            string gamePath,
            string? requestedInstanceName,
            string? farmerName,
            bool autoJoin,
            bool? backgroundOverride,
            bool showConsole,
            bool focus,
            int timeoutSeconds,
            int? windowWidth = null,
            int? windowHeight = null)
        {
            var hostProc = FindProcessForInstance("host");
            if (hostProc == null)
            {
                throw new InvalidOperationException("Host game is not running. Start the host first via `sdv-dev start`.");
            }
            hostProc.Dispose();

            // 1. 让主机开放 LAN 服务器、确保至少有 1 个完整空闲小屋槽位，并拿到主机当前 Mods 目录与显示模式
            string hostLanResp = BridgeClient.SendJsonAllowingLogicalFailure(new
            {
                action = "mp_control",
                sub = "host-lan"
            }, out bool hostOk, connectTimeoutMs: 4000, readTimeoutMs: 20_000, instance: "host");

            if (!hostOk)
            {
                throw new InvalidOperationException($"Host failed to open LAN multiplayer:\n{hostLanResp}");
            }

            string lanAddress = "127.0.0.1:24642";
            string hostModsPath = Path.Combine(gamePath, "Mods");
            bool hostBackground = false;
            bool hostHideConsole = true;

            using (var hDoc = JsonDocument.Parse(hostLanResp))
            {
                var root = hDoc.RootElement;
                if (root.TryGetProperty("lanAddress", out var laEl) && laEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(laEl.GetString()))
                    lanAddress = laEl.GetString()!;
                if (root.TryGetProperty("modsPath", out var mpEl) && mpEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(mpEl.GetString()))
                    hostModsPath = Path.GetFullPath(mpEl.GetString()!);
                if (root.TryGetProperty("backgroundMode", out var bgEl) && bgEl.ValueKind == JsonValueKind.True)
                    hostBackground = true;
                if (root.TryGetProperty("hideConsole", out var hcEl) && hcEl.ValueKind == JsonValueKind.False)
                    hostHideConsole = false;
            }

            string clientInstance = AllocateNextClientInstanceName(requestedInstanceName);
            int existingClientCount = ListManagedClientInstances().Count;
            string? explicitFarmerName = string.IsNullOrWhiteSpace(farmerName) ? null : farmerName!.Trim();

            // 注意：主机正在运行时 `<hostModsPath>\_SdvDevBridge\SdvDevBridge.dll` 已被主机锁住，不可强覆写，仅核验其已就位即可！
            string bridgeDllInHostMods = Path.Combine(hostModsPath, "_SdvDevBridge", "SdvDevBridge.dll");
            if (!File.Exists(bridgeDllInHostMods))
            {
                EnsureBridgeModInstalled(gamePath, hostModsPath);
            }

            string smapiExe = Path.Combine(gamePath, "StardewModdingAPI.exe");
            if (!File.Exists(smapiExe))
                throw new FileNotFoundException($"StardewModdingAPI.exe not found at `{smapiExe}`.");

            string realGameMods = Path.GetFullPath(Path.Combine(gamePath, "Mods")).TrimEnd('\\', '/');
            string? smapiModsArg = hostModsPath.TrimEnd('\\', '/').Equals(realGameMods, StringComparison.OrdinalIgnoreCase)
                ? null
                : hostModsPath;

            bool effectiveBackground = backgroundOverride ?? hostBackground;
            bool effectiveHideConsole = showConsole ? false : (effectiveBackground || hostHideConsole);
            bool effectiveNoFocus = !focus;
            string? windowPos = effectiveBackground ? null : $"{160 + (existingClientCount + 1) * 120},{90 + (existingClientCount + 1) * 60}";
            int idleMin = effectiveBackground ? DefaultBackgroundIdleTimeoutMinutes : 0;

            var (brokeAway, spawnedPid) = SpawnDetachedSmapiProcess(
                smapiExe,
                gamePath,
                smapiModsArg,
                autoLoadSaveValue: null,
                background: effectiveBackground,
                noFocus: effectiveNoFocus,
                hideConsole: effectiveHideConsole,
                idleTimeoutMinutes: idleMin,
                windowMode: null,
                maximize: false,
                vsync: null,
                windowWidth: windowWidth,
                windowHeight: windowHeight,
                instanceName: clientInstance,
                joinLanAddress: lanAddress,
                autoJoinFarmerName: autoJoin ? explicitFarmerName : "__NO_AUTO_JOIN__",
                windowPos: windowPos);

            var sw = Stopwatch.StartNew();
            int nextHeartbeatSec = 10;
            int? clientPid = null;

            while (sw.Elapsed.TotalSeconds < timeoutSeconds)
            {
                Thread.Sleep(650);
                var rec = FindManagedInstance(clientInstance);
                if (rec != null)
                    clientPid = rec.Pid;

                var (conn, respJson, _) = BridgeClient.TrySendJson("{\"action\":\"status\"}", connectTimeoutMs: 900, readTimeoutMs: 5000, instance: clientInstance);
                if (conn)
                {
                    using var cDoc = JsonDocument.Parse(respJson);
                    var cRoot = cDoc.RootElement;
                    bool inWorld = cRoot.TryGetProperty("inWorld", out var iwEl) && iwEl.ValueKind == JsonValueKind.True;
                    string? activeMenu = cRoot.TryGetProperty("activeMenu", out var amEl) && amEl.ValueKind == JsonValueKind.String ? amEl.GetString() : null;

                    if (!autoJoin)
                    {
                        // `--no-auto-join`：等到桥接就绪且已打开 FarmhandMenu（或已进世界）即可返回
                        if (inWorld || (activeMenu != null && activeMenu.IndexOf("FarmhandMenu", StringComparison.OrdinalIgnoreCase) >= 0))
                        {
                            return BuildLanClientJoinSummary(clientInstance, clientPid ?? spawnedPid, lanAddress, brokeAway, autoJoin: false, respJson);
                        }
                    }
                    else if (inWorld && string.IsNullOrEmpty(activeMenu))
                    {
                        string? curPlayerName = cRoot.TryGetProperty("playerName", out var pnEl) && pnEl.ValueKind == JsonValueKind.String ? pnEl.GetString() : null;
                        if (string.IsNullOrEmpty(explicitFarmerName) ||
                            string.Equals(curPlayerName, explicitFarmerName, StringComparison.Ordinal))
                        {
                            return BuildLanClientJoinSummary(clientInstance, clientPid ?? spawnedPid, lanAddress, brokeAway, autoJoin: true, respJson);
                        }
                    }
                }

                if (sw.Elapsed.TotalSeconds >= nextHeartbeatSec)
                {
                    int elapsedInt = (int)Math.Round(sw.Elapsed.TotalSeconds);
                    string stage = !conn
                        ? $"Waiting for LAN client `{clientInstance}` SMAPI & bridge startup"
                        : $"LAN client `{clientInstance}` connected to bridge; joining `{lanAddress}` into world";
                    Daemon.WorkerDaemonServer.EmitStreamingProgress($"[sdv-dev +{elapsedInt}s/{timeoutSeconds}s] {stage}");
                    nextHeartbeatSec += 12;
                }
            }

            throw new TimeoutException(
                $"Timed out after {timeoutSeconds}s waiting for LAN client `{clientInstance}` to join `{lanAddress}`. " +
                $"Check `sdv-dev logs --instance {clientInstance} --level Error` and `sdv-dev mp`.");
        }

        private static string BuildLanClientJoinSummary(
            string clientInstance,
            int pid,
            string lanAddress,
            bool brokeAway,
            bool autoJoin,
            string clientStatusJson)
        {
            bool? hostHasRemotePlayers = null;
            var (hConn, hJson, _) = BridgeClient.TrySendJson("{\"action\":\"status\"}", connectTimeoutMs: 1200, readTimeoutMs: 5000, instance: "host");
            if (hConn)
            {
                try
                {
                    using var hDoc = JsonDocument.Parse(hJson);
                    if (hDoc.RootElement.TryGetProperty("hasRemotePlayers", out var hrp))
                        hostHasRemotePlayers = hrp.ValueKind == JsonValueKind.True;
                }
                catch { }
            }

            var rec = FindManagedInstance(clientInstance);
            int realPid = rec?.Pid ?? pid;

            using var cDoc = JsonDocument.Parse(clientStatusJson);
            var root = cDoc.RootElement;

            return JsonSerializer.Serialize(new
            {
                ok = true,
                action = "add_client",
                instance = clientInstance,
                role = "client",
                pid = realPid,
                pipeName = BridgeClient.GetPipeName(clientInstance),
                logPath = root.TryGetProperty("logPath", out var lp) && lp.ValueKind == JsonValueKind.String ? lp.GetString() : rec?.LogPath,
                lanAddress,
                autoJoin,
                jobBreakaway = brokeAway,
                inWorld = root.TryGetProperty("inWorld", out var iw) && iw.ValueKind == JsonValueKind.True,
                isMainPlayer = root.TryGetProperty("isMainPlayer", out var imp) && imp.ValueKind == JsonValueKind.True,
                isOnHostComputer = root.TryGetProperty("isOnHostComputer", out var ioh) && ioh.ValueKind == JsonValueKind.True,
                hostHasRemotePlayers,
                playerName = root.TryGetProperty("playerName", out var pn) && pn.ValueKind == JsonValueKind.String ? pn.GetString() : null,
                uniqueMultiplayerId = root.TryGetProperty("uniqueMultiplayerId", out var uid) && uid.ValueKind == JsonValueKind.String ? uid.GetString() : null,
                location = root.TryGetProperty("location", out var loc) && loc.ValueKind == JsonValueKind.String ? loc.GetString() : null,
                tileX = root.TryGetProperty("tileX", out var tx) && tx.TryGetInt32(out int txv) ? txv : (int?)null,
                tileY = root.TryGetProperty("tileY", out var ty) && ty.TryGetInt32(out int tyv) ? tyv : (int?)null,
                clientSize = root.TryGetProperty("clientSize", out var cs) && cs.ValueKind == JsonValueKind.String ? cs.GetString() : null,
                activeMenu = root.TryGetProperty("activeMenu", out var am) && am.ValueKind == JsonValueKind.String ? am.GetString() : null,
                tip = $"Control this LAN client with `--instance {clientInstance}` (e.g. `sdv-dev eval --instance {clientInstance} --code ...`, `sdv-dev logs --instance {clientInstance}`, `sdv-dev screenshot --instance {clientInstance} --out client.png`)."
            }, IndentedJson());
        }

        public static string RemoveLanClient(string? targetInstance, bool force)
        {
            var clients = ListManagedClientInstances();
            if (clients.Count == 0)
            {
                return JsonSerializer.Serialize(new { ok = true, removed = Array.Empty<object>(), message = "No managed LAN client instances are running." }, IndentedJson());
            }

            List<ManagedInstanceInfo> toRemove;
            if (string.IsNullOrWhiteSpace(targetInstance))
            {
                toRemove = new List<ManagedInstanceInfo> { clients[clients.Count - 1] };
            }
            else if (string.Equals(targetInstance.Trim(), "all", StringComparison.OrdinalIgnoreCase))
            {
                toRemove = clients;
            }
            else
            {
                string norm = BridgeClient.NormalizeInstanceName(targetInstance);
                if (norm == "host")
                    throw new ArgumentException("Cannot remove `host` via `mp remove-client`; use `sdv-dev stop` to stop the host.");
                var found = clients.FirstOrDefault(c => c.Instance.Equals(norm, StringComparison.OrdinalIgnoreCase));
                if (found == null)
                    throw new InvalidOperationException($"No running LAN client instance named `{norm}` (active clients: {string.Join(", ", clients.Select(c => c.Instance))}).");
                toRemove = new List<ManagedInstanceInfo> { found };
            }

            var stopped = new List<object>();
            foreach (var c in toRemove)
            {
                StopManagedInstanceCore(c.Instance, c.Pid, force);
                stopped.Add(new { instance = c.Instance, pid = c.Pid });
            }

            return JsonSerializer.Serialize(new
            {
                ok = true,
                removedCount = stopped.Count,
                removed = stopped,
                remainingClients = ListManagedClientInstances().Select(c => c.Instance).ToArray()
            }, IndentedJson());
        }

        private static void StopManagedInstanceCore(string instanceName, int pid, bool force)
        {
            var (conn, _, _) = BridgeClient.TrySendJson("{\"action\":\"quit\"}", connectTimeoutMs: 1200, readTimeoutMs: 5000, instance: instanceName);
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (!IsProcessActuallyAlive(proc))
                    goto CleanupReg;

                if (!conn)
                {
                    if (!force)
                        throw new InvalidOperationException($"Instance `{instanceName}` (PID={pid}) has no bridge connected. Pass `--force` to close it.");
                    try { proc.CloseMainWindow(); } catch { }
                }

                SafeWaitForExitOrKill(proc, waitMs: 8000, allowKill: force || conn, killWaitMs: 3000);
            }
            catch (ArgumentException)
            {
                // Process already exited
            }

            CleanupReg:

            try
            {
                string regFile = Path.Combine(GetInstancesRegistryDir(), $"{instanceName}.json");
                if (File.Exists(regFile))
                    File.Delete(regFile);
            }
            catch { }
        }

        public static void StopAllManagedClients(bool force)
        {
            foreach (var c in ListManagedClientInstances())
            {
                try { StopManagedInstanceCore(c.Instance, c.Pid, force); } catch { }
            }
        }

        /// <summary>
        /// 聚合主机（含全部分屏、LAN 服务器、Peers/Ping）与全部托管独立客机进程的完整联机拓扑视图（`sdv-dev mp`）。
        /// </summary>
        public static string GetMultiplayerOverviewJson()
        {
            string hostMpJson = BridgeClient.SendRequired(new { action = "mp_control", sub = "status" }, connectTimeoutMs: 3000, readTimeoutMs: 15_000, instance: "host");
            var hostNode = JsonSerializer.Deserialize<Dictionary<string, object?>>(hostMpJson) ?? new Dictionary<string, object?>();

            var managedClients = ListManagedClientInstances();
            var clientList = new List<object>();
            int totalScreens = 1;

            try
            {
                using var hDoc = JsonDocument.Parse(hostMpJson);
                if (hDoc.RootElement.TryGetProperty("screenCount", out var sc) && sc.TryGetInt32(out int scVal))
                    totalScreens = scVal;
            }
            catch { }

            foreach (var c in managedClients)
            {
                var (cConn, cResp, cErr) = BridgeClient.TrySendJson("{\"action\":\"mp_control\",\"sub\":\"status\"}", connectTimeoutMs: 900, readTimeoutMs: 6000, instance: c.Instance);
                if (cConn)
                {
                    try
                    {
                        using var cDoc = JsonDocument.Parse(cResp);
                        if (cDoc.RootElement.TryGetProperty("screenCount", out var csc) && csc.TryGetInt32(out int cscVal))
                            totalScreens += cscVal;
                        clientList.Add(JsonSerializer.Deserialize<object>(cResp)!);
                        continue;
                    }
                    catch { }
                }

                clientList.Add(new
                {
                    ok = false,
                    instance = c.Instance,
                    role = c.Role,
                    pid = c.Pid,
                    pipeName = c.PipeName,
                    logPath = c.LogPath,
                    bridgeConnected = false,
                    error = cErr
                });
            }

            if (clientList.Count == 0)
            {
                // 单进程/纯分屏场景直接保留原有顶层字段结构，同时附加 `clients: []` 与 `processCount: 1` 保持清晰一致
                hostNode["processCount"] = 1;
                hostNode["clients"] = clientList;
                return JsonSerializer.Serialize(hostNode, IndentedJson());
            }

            hostNode["processCount"] = 1 + clientList.Count;
            hostNode["totalScreens"] = totalScreens;
            hostNode["clients"] = clientList;
            return JsonSerializer.Serialize(hostNode, IndentedJson());
        }
    }
}
