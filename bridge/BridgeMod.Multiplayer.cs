using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Network;

namespace SdvDevBridge
{
    /// <summary>
    /// 分屏新农夫与本机独立客机进程共用的自动入场状态机：
    /// 推进 `FarmhandMenu` 选空闲农夫槽 -> 自动填充并确认 `CharacterCustomization` -> 等待目标实例进入 `Context.IsWorldReady`。
    /// </summary>
    internal sealed class PendingFarmhandJoinJob
    {
        public int TargetInstanceId { get; }
        public string DesiredFarmerName { get; }
        public bool ExplicitNameRequested { get; }
        public bool AutoJoin { get; }
        public bool CabinEnsured { get; }
        public bool IsRemoteLanClient { get; }
        public int TimeoutTicks { get; }
        public int ElapsedTicks { get; set; }
        public bool SlotActivated { get; set; }
        public bool CustomizationConfirmed { get; set; }
        public int PostReadySettleTicks { get; set; }
        public TaskCompletionSource<JObject>? Tcs { get; }

        public PendingFarmhandJoinJob(
            int targetInstanceId,
            string desiredFarmerName,
            bool explicitNameRequested,
            bool autoJoin,
            bool cabinEnsured,
            bool isRemoteLanClient,
            int timeoutTicks,
            TaskCompletionSource<JObject>? tcs)
        {
            TargetInstanceId = targetInstanceId;
            DesiredFarmerName = desiredFarmerName;
            ExplicitNameRequested = explicitNameRequested;
            AutoJoin = autoJoin;
            CabinEnsured = cabinEnsured;
            IsRemoteLanClient = isRemoteLanClient;
            TimeoutTicks = Math.Max(120, timeoutTicks);
            Tcs = tcs;
        }
    }

    /// <summary>
    /// 跨进程 LAN 联机客机端协同跨夜任务（由主机 `env --advance-days N` 并发唤醒）：
    /// 让客机与主机同步调用 `Game1.NewDay(0f)` 并自动关闭 `ShippingMenu`，避免原版 `newDaySync.barrier("start")` 死等。
    /// </summary>
    internal sealed class PendingPeerDayAdvanceJob
    {
        public int TotalDays { get; }
        public int RemainingDays { get; set; }
        public bool InTransition { get; set; }
        public int WaitTicks { get; set; }
        public int TotalElapsedTicks { get; set; }
        public TaskCompletionSource<JObject> Tcs { get; }

        public PendingPeerDayAdvanceJob(int days, TaskCompletionSource<JObject> tcs)
        {
            TotalDays = days;
            RemainingDays = days;
            Tcs = tcs;
        }
    }

    internal sealed class RecordedModMessage
    {
        public long Seq { get; init; }
        public string TimestampUtc { get; init; } = string.Empty;
        public string Direction { get; init; } = string.Empty; // "sent" | "received"
        public int ScreenId { get; init; }
        public long FromPlayerId { get; init; }
        public string FromModId { get; init; } = string.Empty;
        public string Type { get; init; } = string.Empty;
        public string[]? ToModIds { get; init; }
        public long[]? ToPlayerIds { get; init; }
        public string PayloadPreview { get; init; } = string.Empty;
    }

    public sealed partial class ModEntry
    {
        public const int DefaultLanPort = 24642;

        private static readonly FieldInfo? CcNameBoxField =
            typeof(CharacterCustomization).GetField("nameBox", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo? CcFavThingBoxField =
            typeof(CharacterCustomization).GetField("favThingBox", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly MethodInfo? CcOptionButtonClickMethod =
            typeof(CharacterCustomization).GetMethod("optionButtonClick", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private PendingFarmhandJoinJob? _activeFarmhandJoinJob;
        private PendingPeerDayAdvanceJob? _activePeerDayAdvanceJob;
        private string? _pendingLanJoinAddress;
        private string? _pendingLanFarmerName;
        private bool _pendingLanAutoJoin = true;
        private int _lanJoinWaitTicks;

        // 联机 ModMessage 双向环形遥测缓冲（供 `sdv-dev mp messages` 即时排查发包/收包与反序列化错配）
        private static readonly object ModMessageLock = new object();
        private static readonly Queue<RecordedModMessage> ModMessageBuffer = new Queue<RecordedModMessage>(256);
        private static long _modMessageSeq;
        private static bool _modMessageHarmonyPatched;
        private static Harmony? _modMessageHarmony;
        private const int MaxRecordedModMessages = 200;

        internal string InstanceName { get; private set; } = "host";
        internal string InstanceRole { get; private set; } = "host";
        internal string? CachedSmapiLogPath { get; private set; }

        public static string NormalizeInstanceName(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return "host";
            string norm = raw!.Trim().ToLowerInvariant();
            return norm.Length == 0 ? "host" : norm;
        }

        public static string GetPipeNameForInstance(string? instanceName = null)
        {
            string norm = NormalizeInstanceName(instanceName);
            string basePipe = $"sdv-dev-bridge-{ComputeUserToken()}";
            return norm == "host" ? basePipe : $"{basePipe}-{norm}";
        }

        private string GetActivePipeName() => GetPipeNameForInstance(InstanceName);

        internal static string GetInstancesRegistryDir()
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "sdv-dev",
                "instances");
            Directory.CreateDirectory(dir);
            return dir;
        }

        private string GetOwnInstanceRegistryPath() =>
            Path.Combine(GetInstancesRegistryDir(), $"{InstanceName}.json");

        /// <summary>
        /// 从 SMAPI `SCore.Instance.LogManager.LogFile.Path` 读取当前进程真实写入的日志绝对路径
        /// （首进程为 `SMAPI-latest.txt`，第二进程自动为 `SMAPI-latest.player-2.txt`）。
        /// </summary>
        private static string ResolveOwnSmapiLogPath()
        {
            try
            {
                Assembly smapiAsm = typeof(Mod).Assembly;
                Type? sCoreType = smapiAsm.GetType("StardewModdingAPI.Framework.SCore");
                object? sCore = sCoreType?.GetProperty("Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null);
                if (sCore != null)
                {
                    object? logMgr = sCoreType!.GetField("LogManager", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(sCore)
                                  ?? sCoreType.GetProperty("LogManager", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(sCore);
                    if (logMgr != null)
                    {
                        object? logFile = logMgr.GetType().GetField("LogFile", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(logMgr)
                                       ?? logMgr.GetType().GetProperty("LogFile", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(logMgr);
                        if (logFile != null)
                        {
                            string? path = logFile.GetType().GetProperty("Path", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(logFile) as string;
                            if (!string.IsNullOrWhiteSpace(path))
                                return Path.GetFullPath(path!);
                        }
                    }
                }
            }
            catch { }

            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "StardewValley",
                "ErrorLogs",
                "SMAPI-latest.txt");
        }

        private void RegisterInstanceMetadataFile()
        {
            try
            {
                CachedSmapiLogPath = ResolveOwnSmapiLogPath();
                string modsPath = Path.GetDirectoryName(Helper.DirectoryPath) ?? Path.Combine(Constants.GamePath, "Mods");
                var meta = new JObject
                {
                    ["instance"] = InstanceName,
                    ["role"] = InstanceRole,
                    ["pid"] = Process.GetCurrentProcess().Id,
                    ["pipeName"] = GetActivePipeName(),
                    ["logPath"] = CachedSmapiLogPath,
                    ["modsPath"] = modsPath,
                    ["lanTarget"] = _pendingLanJoinAddress,
                    ["startedAtUtc"] = DateTime.UtcNow.ToString("O")
                };
                File.WriteAllText(GetOwnInstanceRegistryPath(), meta.ToString(Formatting.Indented), new UTF8Encoding(false));
            }
            catch { }
        }

        private void UnregisterInstanceMetadataFile()
        {
            try
            {
                string path = GetOwnInstanceRegistryPath();
                if (!File.Exists(path))
                    return;

                // 仅删除属于本 PID 的注册文件，避免重启切换时误删刚启动的新同实例进程记录
                var doc = JObject.Parse(File.ReadAllText(path, Encoding.UTF8));
                int recordedPid = doc.Value<int?>("pid") ?? 0;
                if (recordedPid == Process.GetCurrentProcess().Id)
                {
                    File.Delete(path);
                }
            }
            catch { }
        }

        /// <summary>
        /// 统一将 `--screen` 选择器解析为活跃 `Game1` 实例及其真实 `instanceId`（`Context.ScreenId`）。
        /// 星露谷的 `Context.ScreenId` 返回单调递增的 `Game1.instanceId` 而非 `gameInstances` 数组下标：
        /// 移除一次分屏再添加后，下标 1 的屏幕 `instanceId` 会变成 2。所有异步状态机必须按 `instanceId` 匹配。
        /// </summary>
        private static bool TryResolveScreenInstance(
            JToken? tok,
            out Game1? chosen,
            out int screenIndex,
            out int instanceId,
            out string? error)
        {
            chosen = null;
            screenIndex = 0;
            instanceId = Game1.game1?.instanceId ?? 0;
            error = null;

            if (!TryParseScreenSelector(tok, out int? parsedIndex, out string? parseErr))
            {
                error = parseErr;
                return false;
            }

            var runner = GameRunner.instance;
            int count = runner?.gameInstances?.Count ?? 1;
            int reqIdx = parsedIndex ?? 0;
            if (reqIdx < 0 || reqIdx >= count)
            {
                error = $"Requested `--screen {reqIdx}`, but only {count} screen instance(s) are active (0..{count - 1}).";
                return false;
            }

            screenIndex = reqIdx;
            if (runner?.gameInstances != null && reqIdx < runner.gameInstances.Count)
            {
                chosen = runner.gameInstances[reqIdx];
                instanceId = chosen.instanceId;
            }
            else
            {
                chosen = Game1.game1;
                instanceId = chosen?.instanceId ?? 0;
            }
            return true;
        }

        private void SetupModMessageTelemetry()
        {
            if (_modMessageHarmonyPatched)
                return;
            _modMessageHarmonyPatched = true;

            try
            {
                Assembly smapiAsm = typeof(Mod).Assembly;
                _modMessageHarmony = new Harmony("SdvDevBridge.ModMessageTelemetry");

                // 1. 发包抓包：Hook `MultiplayerPeer.SendMessage(OutgoingMessage)` 拦截全模组所有发往网络的 MessageType==254 报文
                Type? peerType = smapiAsm.GetType("StardewModdingAPI.Framework.Networking.MultiplayerPeer");
                MethodInfo? sendMethod = peerType?.GetMethod(
                    "SendMessage",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    new[] { typeof(OutgoingMessage) },
                    null);
                if (sendMethod != null)
                {
                    _modMessageHarmony.Patch(
                        sendMethod,
                        postfix: new HarmonyMethod(typeof(ModEntry), nameof(MultiplayerPeerSendMessagePostfix)));
                }

                // 2. 收包抓包：Hook `SCore.OnModMessageReceived(ModMessageModel)`（而非仅监听本桥接 Mod 的 ModMessageReceived 事件），
                //    这样无论报文 `ToModIds` 指定的是哪个被测模组（如 `Author.MyMod`），`sdv-dev mp messages` 都能完整无盲区抓包！
                Type? sCoreType = smapiAsm.GetType("StardewModdingAPI.Framework.SCore");
                MethodInfo? recvMethod = sCoreType?.GetMethod(
                    "OnModMessageReceived",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (recvMethod != null)
                {
                    _modMessageHarmony.Patch(
                        recvMethod,
                        prefix: new HarmonyMethod(typeof(ModEntry), nameof(SCoreOnModMessageReceivedPrefix)));
                }
            }
            catch (Exception ex)
            {
                Monitor.Log($"ModMessage telemetry hook skipped: {ex.Message}", LogLevel.Trace);
            }
        }

        private static void SCoreOnModMessageReceivedPrefix(object __0)
        {
            if (__0 == null)
                return;

            try
            {
                Type t = __0.GetType();
                const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                long fromPlayerId = t.GetProperty("FromPlayerId", F)?.GetValue(__0) is long fp ? fp : 0L;
                string fromModId = t.GetProperty("FromModId", F)?.GetValue(__0) as string ?? string.Empty;
                string msgType = t.GetProperty("Type", F)?.GetValue(__0) as string ?? string.Empty;
                string[]? toModIds = t.GetProperty("ToModIds", F)?.GetValue(__0) as string[];
                long[]? toPlayerIds = t.GetProperty("ToPlayerIds", F)?.GetValue(__0) as long[];
                object? dataObj = t.GetProperty("Data", F)?.GetValue(__0);
                string preview = dataObj is JToken jt
                    ? TruncatePreview(jt.ToString(Formatting.None), 240)
                    : TruncatePreview(dataObj?.ToString() ?? string.Empty, 240);

                RecordModMessageEntry(new RecordedModMessage
                {
                    Seq = System.Threading.Interlocked.Increment(ref _modMessageSeq),
                    TimestampUtc = DateTime.UtcNow.ToString("O"),
                    Direction = "received",
                    ScreenId = Context.ScreenId,
                    FromPlayerId = fromPlayerId,
                    FromModId = fromModId,
                    Type = msgType,
                    ToModIds = toModIds,
                    ToPlayerIds = toPlayerIds ?? (Game1.player != null ? new[] { Game1.player.UniqueMultiplayerID } : null),
                    PayloadPreview = preview
                });
            }
            catch { }
        }

        private static void MultiplayerPeerSendMessagePostfix(OutgoingMessage message)
        {
            // SMAPI 约定 MessageType == 254 为 ModMessage，且 Data[0] 为序列化后的 ModMessageModel JSON 字符串
            if (message.MessageType != 254 || message.Data == null || message.Data.Count == 0)
                return;

            try
            {
                if (message.Data[0] is not string rawJson || string.IsNullOrWhiteSpace(rawJson))
                    return;

                var obj = JObject.Parse(rawJson);
                string fromModId = obj.Value<string>("FromModID") ?? obj.Value<string>("FromModId") ?? string.Empty;
                string msgType = obj.Value<string>("Type") ?? string.Empty;
                long fromPlayerId = obj.Value<long?>("FromPlayerID") ?? obj.Value<long?>("FromPlayerId") ?? (Game1.player?.UniqueMultiplayerID ?? 0L);
                string[]? toModIds = obj["ToModIDs"]?.Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToArray()
                                  ?? obj["ToModIds"]?.Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToArray();
                long[]? toPlayerIds = obj["ToPlayerIDs"]?.Values<long>().ToArray()
                                   ?? obj["ToPlayerIds"]?.Values<long>().ToArray();
                string payload = obj["Data"] != null ? TruncatePreview(obj["Data"]!.ToString(Formatting.None), 240) : string.Empty;

                RecordModMessageEntry(new RecordedModMessage
                {
                    Seq = System.Threading.Interlocked.Increment(ref _modMessageSeq),
                    TimestampUtc = DateTime.UtcNow.ToString("O"),
                    Direction = "sent",
                    ScreenId = Context.ScreenId,
                    FromPlayerId = fromPlayerId,
                    FromModId = fromModId,
                    Type = msgType,
                    ToModIds = toModIds,
                    ToPlayerIds = toPlayerIds,
                    PayloadPreview = payload
                });
            }
            catch { }
        }

        private static void RecordModMessageEntry(RecordedModMessage entry)
        {
            lock (ModMessageLock)
            {
                while (ModMessageBuffer.Count >= MaxRecordedModMessages)
                    ModMessageBuffer.Dequeue();
                ModMessageBuffer.Enqueue(entry);
            }
        }

        private static string TruncatePreview(string raw, int maxLen)
        {
            if (string.IsNullOrEmpty(raw) || raw.Length <= maxLen)
                return raw;
            return raw.Substring(0, maxLen) + "...";
        }

        private JObject? HandleMultiplayerControl(JObject req, TaskCompletionSource<JObject>? tcs)
        {
            var runner = GameRunner.instance;
            if (runner == null || runner.gameInstances == null)
                return new JObject { ["ok"] = false, ["error"] = "GameRunner.instance is not available." };

            string sub = req.Value<string>("sub")?.ToLowerInvariant() ?? "status";

            if (sub == "messages")
            {
                bool clear = req.Value<bool?>("clear") == true;
                int limit = Math.Clamp(req.Value<int?>("limit") ?? 30, 1, MaxRecordedModMessages);
                List<RecordedModMessage> snapshot;
                lock (ModMessageLock)
                {
                    snapshot = ModMessageBuffer.ToList();
                    if (clear)
                        ModMessageBuffer.Clear();
                }

                var items = new JArray(
                    snapshot.Skip(Math.Max(0, snapshot.Count - limit)).Select(m => new JObject
                    {
                        ["seq"] = m.Seq,
                        ["timestampUtc"] = m.TimestampUtc,
                        ["direction"] = m.Direction,
                        ["screenId"] = m.ScreenId,
                        ["fromPlayerId"] = m.FromPlayerId.ToString(CultureInfo.InvariantCulture),
                        ["fromModId"] = m.FromModId,
                        ["type"] = m.Type,
                        ["toModIds"] = m.ToModIds != null ? new JArray(m.ToModIds) : null,
                        ["toPlayerIds"] = m.ToPlayerIds != null ? new JArray(m.ToPlayerIds.Select(x => x.ToString(CultureInfo.InvariantCulture))) : null,
                        ["payload"] = m.PayloadPreview
                    }));

                return new JObject
                {
                    ["ok"] = true,
                    ["instance"] = InstanceName,
                    ["cleared"] = clear,
                    ["totalBuffered"] = clear ? 0 : snapshot.Count,
                    ["returned"] = items.Count,
                    ["messages"] = items
                };
            }

            if (sub == "host-lan")
            {
                if (!Context.IsWorldReady || !Context.IsMainPlayer)
                {
                    return new JObject
                    {
                        ["ok"] = false,
                        ["error"] = "Host LAN multiplayer requires the host instance to be loaded in a world (`inWorld=true` & `isMainPlayer=true`)."
                    };
                }

                bool cabinCreated = EnsureAvailableFarmhandCabin(out string cabinInfo);
                EnsureLocalLanServerStarted();

                int availSlots = CountAvailableFarmhandSlots();
                string modsPath = Path.GetDirectoryName(Helper.DirectoryPath) ?? Path.Combine(Constants.GamePath, "Mods");
                return new JObject
                {
                    ["ok"] = true,
                    ["action"] = "host_lan",
                    ["lanAddress"] = $"127.0.0.1:{DefaultLanPort}",
                    ["serverListening"] = Game1.server != null && Game1.server.canAcceptIPConnections(),
                    ["cabinEnsured"] = cabinCreated,
                    ["cabinInfo"] = cabinInfo,
                    ["availableFarmhandSlots"] = availSlots,
                    ["onlineFarmers"] = Game1.getOnlineFarmers().Count,
                    ["modsPath"] = modsPath,
                    ["backgroundMode"] = _hiddenBackgroundWindow,
                    ["hideConsole"] = _hideConsoleOnly
                };
            }

            if (sub == "add-farmhand")
            {
                if (!Context.IsWorldReady)
                    return new JObject { ["ok"] = false, ["error"] = "Load into a world on screen 0 first before adding a split-screen farmhand." };
                if (!Context.IsMainPlayer)
                    return new JObject { ["ok"] = false, ["error"] = "Local split-screen farmhands can only be added on the host instance." };
                if (runner.gameInstances.Count >= 4)
                    return new JObject { ["ok"] = false, ["error"] = "Maximum of 4 local split-screen instances already active." };
                if (_activeFarmhandJoinJob != null)
                    return new JObject { ["ok"] = false, ["error"] = "Another split-screen farmhand join is already in progress." };

                bool autoJoin = req.Value<bool?>("autoJoin") ?? true;
                int timeoutSec = Math.Clamp(req.Value<int?>("timeoutSeconds") ?? 30, 5, 120);
                string desiredName = req.Value<string>("name")?.Trim() ?? string.Empty;
                bool explicitName = !string.IsNullOrWhiteSpace(desiredName);
                if (!explicitName)
                    desiredName = $"Farmhand{runner.gameInstances.Count}";

                // 确保农场上存在至少 1 栋已完整初始化室内与未占用农夫数据的 Cabin，并开启本地服务器
                bool cabinEnsured = EnsureAvailableFarmhandCabin(out string cabinInfo);
                EnsureLocalLanServerStarted();

                // 为新分屏分配尚未被占用的 PlayerIndex（避免与已有副屏冲突）
                PlayerIndex nextIdx = FindNextAvailablePlayerIndex(runner);
                runner.AddGameInstance(nextIdx);
                int newScreenIdx = runner.gameInstances.Count - 1;
                Game1 newInst = runner.gameInstances[newScreenIdx];

                if (!autoJoin || tcs == null)
                {
                    return new JObject
                    {
                        ["ok"] = true,
                        ["action"] = "add_farmhand",
                        ["autoJoin"] = false,
                        ["newScreenIndex"] = newScreenIdx,
                        ["instanceId"] = newInst.instanceId,
                        ["screenCount"] = runner.gameInstances.Count,
                        ["cabinEnsured"] = cabinEnsured,
                        ["cabinInfo"] = cabinInfo,
                        ["tip"] = $"Farmhand screen {newScreenIdx} created without auto-join; inspect via `sdv-dev ui --screen {newScreenIdx}`."
                    };
                }

                _activeFarmhandJoinJob = new PendingFarmhandJoinJob(
                    targetInstanceId: newInst.instanceId,
                    desiredFarmerName: desiredName,
                    explicitNameRequested: explicitName,
                    autoJoin: true,
                    cabinEnsured: cabinEnsured,
                    isRemoteLanClient: false,
                    timeoutTicks: timeoutSec * 60,
                    tcs: tcs);
                return null;
            }

            if (sub == "remove-farmhand")
            {
                int targetIdx = req.Value<int?>("targetScreen") ?? (runner.gameInstances.Count - 1);
                if (targetIdx <= 0 || targetIdx >= runner.gameInstances.Count)
                    return new JObject { ["ok"] = false, ["error"] = $"Invalid farmhand screen index `{targetIdx}` (host screen 0 cannot be removed)." };

                var inst = runner.gameInstances[targetIdx];
                int removedInstanceId = inst.instanceId;
                if (_activeFarmhandJoinJob != null && _activeFarmhandJoinJob.TargetInstanceId == removedInstanceId)
                {
                    _activeFarmhandJoinJob.Tcs?.TrySetResult(new JObject { ["ok"] = false, ["error"] = "Farmhand screen was removed before join completed." });
                    _activeFarmhandJoinJob = null;
                }
                _godModeScreenIds.Remove(removedInstanceId);
                _pinnedFlashByScreen.Remove(removedInstanceId);

                runner.RemoveGameInstance(inst);
                return new JObject
                {
                    ["ok"] = true,
                    ["removedScreenIndex"] = targetIdx,
                    ["removedInstanceId"] = removedInstanceId,
                    ["remainingScreens"] = runner.gameInstances.Count
                };
            }

            return BuildMultiplayerStatusJson();
        }

        private JObject BuildMultiplayerStatusJson()
        {
            var runner = GameRunner.instance;
            var screens = new JArray();
            Game1? savedCurrent = Game1.game1;
            if (savedCurrent != null)
                GameRunner.SaveInstance(savedCurrent);

            try
            {
                if (runner?.gameInstances != null)
                {
                    for (int i = 0; i < runner.gameInstances.Count; i++)
                    {
                        var inst = runner.gameInstances[i];
                        GameRunner.LoadInstance(inst);
                        string? menuType = Game1.activeClickableMenu?.GetType().FullName;
                        if (Game1.activeClickableMenu is TitleMenu && TitleMenu.subMenu != null)
                            menuType += $" (subMenu: {TitleMenu.subMenu.GetType().FullName})";

                        screens.Add(new JObject
                        {
                            ["screenIndex"] = i,
                            ["instanceId"] = inst.instanceId,
                            ["role"] = i == 0 ? (Context.IsMainPlayer ? "host" : "client") : "farmhand",
                            ["inWorld"] = Context.IsWorldReady,
                            ["isMainPlayer"] = Context.IsMainPlayer,
                            ["isOnHostComputer"] = Context.IsOnHostComputer,
                            ["playerName"] = Game1.player?.Name,
                            ["uniqueMultiplayerId"] = Game1.player?.UniqueMultiplayerID.ToString(CultureInfo.InvariantCulture),
                            ["location"] = Game1.currentLocation?.NameOrUniqueName,
                            ["tile"] = Game1.player != null ? $"{Game1.player.TilePoint.X},{Game1.player.TilePoint.Y}" : null,
                            ["localWindow"] = $"{inst.localMultiplayerWindow.X},{inst.localMultiplayerWindow.Y},{inst.localMultiplayerWindow.Width}x{inst.localMultiplayerWindow.Height}",
                            ["zoom"] = Game1.options != null ? Math.Round(Game1.options.zoomLevel, 3) : (double?)null,
                            ["activeMenu"] = menuType
                        });
                        GameRunner.SaveInstance(inst);
                    }
                }
            }
            finally
            {
                if (savedCurrent != null)
                    GameRunner.LoadInstance(savedCurrent);
            }

            var peersArr = new JArray();
            try
            {
                foreach (var peer in Helper.Multiplayer.GetConnectedPlayers())
                {
                    float? pingMs = null;
                    try
                    {
                        if (Context.IsMainPlayer && Game1.server != null)
                            pingMs = Game1.server.getPingToClient(peer.PlayerID);
                        else if (!Context.IsMainPlayer && peer.IsHost && Game1.client != null)
                            pingMs = Game1.client.GetPingToHost();
                    }
                    catch { }

                    peersArr.Add(new JObject
                    {
                        ["playerId"] = peer.PlayerID.ToString(CultureInfo.InvariantCulture),
                        ["isHost"] = peer.IsHost,
                        ["isSplitScreen"] = peer.IsSplitScreen,
                        ["screenId"] = peer.ScreenID,
                        ["hasSmapi"] = peer.HasSmapi,
                        ["pingMs"] = pingMs.HasValue && !float.IsNaN(pingMs.Value) ? Math.Round(pingMs.Value, 1) : (double?)null,
                        ["modsCount"] = peer.Mods?.Count() ?? 0
                    });
                }
            }
            catch { }

            return new JObject
            {
                ["ok"] = true,
                ["instance"] = InstanceName,
                ["role"] = InstanceRole,
                ["pid"] = Process.GetCurrentProcess().Id,
                ["logPath"] = CachedSmapiLogPath ?? ResolveOwnSmapiLogPath(),
                ["isMultiplayer"] = Context.IsMultiplayer,
                ["isSplitScreen"] = (runner?.gameInstances?.Count ?? 1) > 1,
                ["isMainPlayer"] = Context.IsMainPlayer,
                ["isOnHostComputer"] = Context.IsOnHostComputer,
                ["hasRemotePlayers"] = Context.HasRemotePlayers,
                ["serverListening"] = Game1.server != null && Game1.server.canAcceptIPConnections(),
                ["lanPort"] = Game1.server != null ? DefaultLanPort : (int?)null,
                ["availableFarmhandSlots"] = Context.IsWorldReady && Context.IsMainPlayer ? CountAvailableFarmhandSlots() : (int?)null,
                ["screenCount"] = runner?.gameInstances?.Count ?? 1,
                ["screens"] = screens,
                ["peers"] = peersArr
            };
        }

        private static PlayerIndex FindNextAvailablePlayerIndex(GameRunner runner)
        {
            var used = new HashSet<PlayerIndex>();
            foreach (var inst in runner.gameInstances)
            {
                if (!inst.IsMainInstance)
                    used.Add(inst.instancePlayerOneIndex);
            }
            foreach (var candidate in new[] { PlayerIndex.Two, PlayerIndex.Three, PlayerIndex.Four, PlayerIndex.One })
            {
                if (!used.Contains(candidate))
                    return candidate;
            }
            return PlayerIndex.Two;
        }

        private static void EnsureLocalLanServerStarted()
        {
            if (Game1.options != null)
            {
                Game1.options.enableServer = true;
                Game1.options.enableFarmhandCreation = true;
            }
            Game1.StartLocalMultiplayerIfNecessary();
            if (Game1.server != null)
            {
                Game1.server.setPrivacy(ServerPrivacy.Public);
            }
        }

        private static int CountAvailableFarmhandSlots()
        {
            try
            {
                int count = 0;
                foreach (var fh in Game1.getAllFarmhands())
                {
                    if (fh == null || fh.isActive())
                        continue;
                    if (Game1.otherFarmers.ContainsKey(fh.UniqueMultiplayerID))
                        continue;
                    if (Game1.server is GameServer gs)
                    {
                        if (gs.IsFarmhandAvailable(fh))
                            count++;
                    }
                    else
                    {
                        if (Game1.netWorldState.Value.TryAssignFarmhandHome(fh))
                            count++;
                    }
                }
                return count;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>
        /// 确保农场上存在至少 1 个**空闲且已完整初始化室内与 Farmhand 数据**的小屋槽位（支持 2P/3P/4P 与 LAN 客机叠加加入）。
        ///
        /// 【为什么不能只调 `Building.CreateInstanceFromId + FinishConstruction + farm.buildings.Add`】：
        /// 星露谷 1.6 中，`LoadFromBuildingData(..., forConstruction: true)` 创建室内 `Cabin` 实例以及调用
        /// `cabin.CreateFarmhand()` 把新农夫写入 `Game1.netWorldState.Value.farmhandData` 全部发生在 `performActionOnConstruction` 中！
        /// 漏调会导致新建小屋既无室内地图也无农夫槽位，加入界面直接报 `CoopMenu_NoSlots`。
        /// </summary>
        private static bool EnsureAvailableFarmhandCabin(out string info)
        {
            info = "existing_slot";
            var farm = Game1.getFarm();
            if (farm == null)
            {
                info = "no_farm";
                return false;
            }

            // 1. 先检查已有小屋是否有漏建 Farmhand 的情况（修复既有空壳小屋）
            foreach (var b in farm.buildings)
            {
                if (!b.isCabin)
                    continue;
                if (b.GetIndoors() == null)
                {
                    try { b.load(); } catch { }
                }
                if (b.GetIndoors() is Cabin existingCabin && !existingCabin.HasOwner)
                {
                    existingCabin.CreateFarmhand();
                }
            }

            if (CountAvailableFarmhandSlots() > 0)
            {
                info = $"reused_existing_slot (available={CountAvailableFarmhandSlots()})";
                return false;
            }

            // 2. 动态在农场寻找 5x3 无建筑/无水空地（优先避开已有小屋，自动清理地表杂草石头树木障碍）
            Vector2 tile = FindCabinPlacementTileOnFarm(farm);
            ClearFarmAreaForTestCabin(farm, (int)tile.X, (int)tile.Y, 5, 3);

            var cabin = Building.CreateInstanceFromId("Cabin", tile);
            if (cabin == null)
            {
                info = "create_failed";
                return false;
            }

            cabin.daysOfConstructionLeft.Value = 0;
            farm.buildings.Add(cabin);
            cabin.performActionOnConstruction(farm, Game1.MasterPlayer);
            cabin.daysOfConstructionLeft.Value = 0;
            try
            {
                var timerField = typeof(Building).GetField("newConstructionTimer", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (timerField?.GetValue(cabin) is Netcode.NetInt netTimer)
                    netTimer.Value = 0;
            }
            catch { }
            cabin.FinishConstruction(onGameStart: true);

            if (cabin.GetIndoors() is Cabin createdCabin && !createdCabin.HasOwner)
            {
                createdCabin.CreateFarmhand();
            }

            info = $"built_cabin_at({(int)tile.X},{(int)tile.Y})";
            return true;
        }

        private static Vector2 FindCabinPlacementTileOnFarm(Farm farm)
        {
            const int W = 5;
            const int H = 3;

            // 优先尝试靠近农舍门口的经典测试点位，支持连续摆多栋小屋（2P/3P/4P）
            var preferred = new Vector2[]
            {
                new Vector2(58, 14),
                new Vector2(52, 14),
                new Vector2(46, 14),
                new Vector2(58, 19),
                new Vector2(52, 19),
                new Vector2(46, 19),
                new Vector2(40, 14),
                new Vector2(40, 19)
            };

            foreach (var cand in preferred)
            {
                if (CanPlaceTestCabinAt(farm, (int)cand.X, (int)cand.Y, W, H))
                    return cand;
            }

            var back = farm.Map?.GetLayer("Back");
            int mapW = back?.LayerWidth ?? 80;
            int mapH = back?.LayerHeight ?? 65;
            for (int y = 10; y < mapH - H - 2; y++)
            {
                for (int x = 10; x < mapW - W - 2; x++)
                {
                    if (CanPlaceTestCabinAt(farm, x, y, W, H))
                        return new Vector2(x, y);
                }
            }

            return new Vector2(58, 14);
        }

        private static bool CanPlaceTestCabinAt(Farm farm, int originX, int originY, int width, int height)
        {
            var back = farm.Map?.GetLayer("Back");
            var buildingsLayer = farm.Map?.GetLayer("Buildings");
            if (back == null)
                return false;

            if (originX < 2 || originY < 2 || originX + width >= back.LayerWidth - 2 || originY + height >= back.LayerHeight - 2)
                return false;

            var candidateRect = new Rectangle(originX, originY, width, height);
            foreach (var b in farm.buildings)
            {
                var existing = new Rectangle(b.tileX.Value - 1, b.tileY.Value - 1, b.tilesWide.Value + 2, b.tilesHigh.Value + 2);
                if (existing.Intersects(candidateRect))
                    return false;
            }

            for (int dy = 0; dy < height; dy++)
            {
                for (int dx = 0; dx < width; dx++)
                {
                    int x = originX + dx;
                    int y = originY + dy;
                    if (back.Tiles[x, y] == null)
                        return false;
                    if (farm.isWaterTile(x, y))
                        return false;
                    if (buildingsLayer != null && buildingsLayer.Tiles[x, y] != null)
                        return false;
                    string? noBuild = farm.doesTileHaveProperty(x, y, "Buildable", "Back");
                    if (string.Equals(noBuild, "f", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(noBuild, "false", StringComparison.OrdinalIgnoreCase))
                        return false;
                }
            }

            return true;
        }

        private static void ClearFarmAreaForTestCabin(Farm farm, int originX, int originY, int width, int height)
        {
            for (int dy = -1; dy <= height; dy++)
            {
                for (int dx = -1; dx <= width; dx++)
                {
                    var key = new Vector2(originX + dx, originY + dy);
                    farm.objects.Remove(key);
                    farm.terrainFeatures.Remove(key);
                }
            }
            for (int i = farm.resourceClumps.Count - 1; i >= 0; i--)
            {
                var rc = farm.resourceClumps[i];
                var rcRect = new Rectangle((int)rc.Tile.X, (int)rc.Tile.Y, rc.width.Value, rc.height.Value);
                if (rcRect.Intersects(new Rectangle(originX - 1, originY - 1, width + 2, height + 2)))
                {
                    farm.resourceClumps.RemoveAt(i);
                }
            }
        }

        /// <summary>
        /// 客机进程启动时自动打开 `FarmhandMenu(LidgrenClient(lanAddress))` 并挂接统一自动入场状态机。
        /// </summary>
        private void TickStartupLanClientJoin()
        {
            if (string.IsNullOrWhiteSpace(_pendingLanJoinAddress) || Context.ScreenId != 0)
                return;

            if (Context.IsWorldReady)
            {
                _pendingLanJoinAddress = null;
                return;
            }

            if (Game1.activeClickableMenu is TitleMenu && TitleMenu.subMenu == null)
            {
                _lanJoinWaitTicks++;
                if (_lanJoinWaitTicks >= 15)
                {
                    string addr = _pendingLanJoinAddress!;
                    _pendingLanJoinAddress = null;
                    bool explicitLanName = !string.IsNullOrWhiteSpace(_pendingLanFarmerName);
                    string farmerName = explicitLanName
                        ? _pendingLanFarmerName!
                        : (InstanceName == "client" ? "LanClient1" : $"Client_{InstanceName}");
                    Monitor.Log($"Auto-connecting LAN client `{InstanceName}` to `{addr}` (autoJoin={_pendingLanAutoJoin})...", LogLevel.Info);

                    var mp = Helper.Reflection.GetField<Multiplayer>(typeof(Game1), "multiplayer").GetValue();
                    var client = mp.InitClient(new LidgrenClient(addr));
                    TitleMenu.subMenu = new FarmhandMenu(client);

                    if (_pendingLanAutoJoin)
                    {
                        _activeFarmhandJoinJob = new PendingFarmhandJoinJob(
                            targetInstanceId: Context.ScreenId,
                            desiredFarmerName: farmerName,
                            explicitNameRequested: explicitLanName,
                            autoJoin: true,
                            cabinEnsured: false,
                            isRemoteLanClient: true,
                            timeoutTicks: 60 * 60,
                            tcs: null);
                    }
                }
            }
        }

        /// <summary>
        /// 统一推进本地分屏新农夫与 LAN 独立客机的自动选槽 + 捏脸确认状态机（在对应 `TargetInstanceId` 分屏上每帧运行）。
        /// </summary>
        private void TickAutoJoinFarmhand()
        {
            var job = _activeFarmhandJoinJob;
            if (job == null || Context.ScreenId != job.TargetInstanceId)
                return;

            job.ElapsedTicks++;

            // 1. 已进入世界且关闭所有菜单
            if (Context.IsWorldReady && Game1.player != null && Game1.activeClickableMenu == null)
            {
                // 若调用方显式指定了 `--name <Name>` 且复用了既有已定制小屋槽位，则入场后立即同步改名（经 NetString 自动同步到主机）
                if (job.ExplicitNameRequested &&
                    !string.IsNullOrWhiteSpace(job.DesiredFarmerName) &&
                    !string.Equals(Game1.player.Name, job.DesiredFarmerName, StringComparison.Ordinal))
                {
                    Game1.player.Name = job.DesiredFarmerName;
                    Game1.player.displayName = job.DesiredFarmerName;
                }

                job.PostReadySettleTicks++;
                if (job.PostReadySettleTicks >= 4)
                {
                    _activeFarmhandJoinJob = null;
                    int curIdx = GameRunner.instance?.gameInstances?.IndexOf(Game1.game1) ?? 0;
                    job.Tcs?.TrySetResult(new JObject
                    {
                        ["ok"] = true,
                        ["action"] = job.IsRemoteLanClient ? "lan_join" : "add_farmhand",
                        ["autoJoin"] = true,
                        ["newScreenIndex"] = curIdx,
                        ["instanceId"] = Context.ScreenId,
                        ["screenCount"] = GameRunner.instance?.gameInstances?.Count ?? 1,
                        ["cabinEnsured"] = job.CabinEnsured,
                        ["inWorld"] = true,
                        ["playerName"] = Game1.player.Name,
                        ["uniqueMultiplayerId"] = Game1.player.UniqueMultiplayerID.ToString(CultureInfo.InvariantCulture),
                        ["location"] = Game1.currentLocation?.NameOrUniqueName,
                        ["tile"] = $"{Game1.player.TilePoint.X},{Game1.player.TilePoint.Y}"
                    });
                }
                return;
            }

            if (job.ElapsedTicks >= job.TimeoutTicks)
            {
                _activeFarmhandJoinJob = null;
                string? activeMenuDesc = Game1.activeClickableMenu?.GetType().FullName;
                if (Game1.activeClickableMenu is TitleMenu && TitleMenu.subMenu != null)
                    activeMenuDesc += $" (subMenu: {TitleMenu.subMenu.GetType().FullName})";
                job.Tcs?.TrySetResult(new JObject
                {
                    ["ok"] = false,
                    ["error"] = $"Timed out waiting for farmhand (instanceId={job.TargetInstanceId}) to enter world. Current menu: `{activeMenuDesc ?? "none"}`."
                });
                return;
            }

            IClickableMenu? menu = Game1.activeClickableMenu;
            if (menu is TitleMenu && TitleMenu.subMenu != null)
                menu = TitleMenu.subMenu;

            // 2. 自动在 FarmhandMenu 中选择可用槽位
            if (menu is FarmhandMenu fm)
            {
                if (fm.client != null && fm.client.timedOut)
                {
                    _activeFarmhandJoinJob = null;
                    job.Tcs?.TrySetResult(new JObject
                    {
                        ["ok"] = false,
                        ["error"] = $"Farmhand connection timed out (`{fm.client.connectionMessage ?? "no response from host"}`)."
                    });
                    return;
                }

                if (!job.SlotActivated &&
                    !fm.gettingFarmhands &&
                    !fm.approvingFarmhand &&
                    fm.MenuSlots != null &&
                    fm.MenuSlots.Count > 0)
                {
                    var slots = fm.MenuSlots.OfType<FarmhandMenu.FarmhandSlot>()
                        .Where(s => !s.BelongsToAnotherPlayer())
                        .ToList();
                    if (slots.Count > 0)
                    {
                        // 优先选同名已定制农夫，其次选第一个未定制空槽，再次选第一个可用槽位
                        var chosen = slots.FirstOrDefault(s =>
                                         s.Farmer != null &&
                                         s.Farmer.isCustomized.Value &&
                                         string.Equals(s.Farmer.Name, job.DesiredFarmerName, StringComparison.OrdinalIgnoreCase))
                                  ?? slots.FirstOrDefault(s => s.Farmer != null && !s.Farmer.isCustomized.Value)
                                  ?? slots[0];
                        job.SlotActivated = true;
                        chosen.Activate();
                    }
                }
                return;
            }

            // 3. 自动填写 CharacterCustomization 并点击 OK 完成新农夫创建
            if (menu is CharacterCustomization cc && !job.CustomizationConfirmed)
            {
                try
                {
                    if (CcNameBoxField?.GetValue(cc) is TextBox nameBox && string.IsNullOrWhiteSpace(nameBox.Text))
                        nameBox.Text = job.DesiredFarmerName;
                    if (CcFavThingBoxField?.GetValue(cc) is TextBox favBox && string.IsNullOrWhiteSpace(favBox.Text))
                        favBox.Text = "Modding";

                    if (Game1.player != null)
                    {
                        if (string.IsNullOrWhiteSpace(Game1.player.Name))
                        {
                            Game1.player.Name = job.DesiredFarmerName;
                            Game1.player.displayName = job.DesiredFarmerName;
                        }
                        if (string.IsNullOrWhiteSpace(Game1.player.favoriteThing.Value))
                            Game1.player.favoriteThing.Value = "Modding";
                    }

                    if (cc.canLeaveMenu())
                    {
                        job.CustomizationConfirmed = true;
                        if (CcOptionButtonClickMethod != null)
                        {
                            CcOptionButtonClickMethod.Invoke(cc, new object[] { "OK" });
                        }
                        else if (cc.okButton != null)
                        {
                            var pt = cc.okButton.bounds.Center;
                            cc.receiveLeftClick(pt.X, pt.Y, playSound: false);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Monitor.Log($"Auto-confirm CharacterCustomization warning: {ex.Message}", LogLevel.Trace);
                }
                return;
            }

            // 4. 跳过可能的开场对话/黑屏提示
            if (menu is DialogueBox db && Context.IsWorldReady)
            {
                db.transitioning = false;
                db.safetyTimer = 0;
                db.receiveLeftClick(db.xPositionOnScreen + 32, db.yPositionOnScreen + 32, playSound: false);
            }
        }

        private JObject? StartPeerDayAdvanceJob(JObject req, TaskCompletionSource<JObject>? tcs)
        {
            if (tcs == null)
                return new JObject { ["ok"] = false, ["error"] = "Async TaskCompletionSource unavailable for advance_day_peer." };
            if (!Context.IsWorldReady || Game1.player == null)
                return new JObject { ["ok"] = false, ["error"] = "Peer day advance requires `inWorld=true`." };
            if (_activePeerDayAdvanceJob != null)
                return new JObject { ["ok"] = false, ["error"] = "Another peer day-advance operation is already in progress." };

            int days = Math.Clamp(req.Value<int?>("days") ?? 1, 1, 56);
            _activePeerDayAdvanceJob = new PendingPeerDayAdvanceJob(days, tcs);
            return null;
        }

        private void TickPeerDayAdvanceJob()
        {
            var job = _activePeerDayAdvanceJob;
            if (job == null)
                return;

            job.TotalElapsedTicks++;
            if (job.TotalElapsedTicks > Math.Max(1800, job.TotalDays * 900))
            {
                _activePeerDayAdvanceJob = null;
                job.Tcs.TrySetResult(new JObject { ["ok"] = false, ["error"] = "Timed out waiting for multiplayer new-day sync on client." });
                return;
            }

            try
            {
                bool taskBusy = NewDayTaskField?.GetValue(null) != null ||
                                (GameRunner.instance?.activeNewDayProcesses != null && GameRunner.instance.activeNewDayProcesses.Count > 0);

                if (job.InTransition)
                {
                    job.WaitTicks++;
                    DismissShippingMenusAllScreens();
                    if (!taskBusy && !Game1.newDay && Context.IsWorldReady && job.WaitTicks >= 6)
                    {
                        job.InTransition = false;
                        job.RemainingDays--;
                        ExitActiveMenusAllScreens();
                    }
                    return;
                }

                if (job.RemainingDays <= 0)
                {
                    _activePeerDayAdvanceJob = null;
                    job.Tcs.TrySetResult(new JObject
                    {
                        ["ok"] = true,
                        ["instance"] = InstanceName,
                        ["advancedDays"] = job.TotalDays,
                        ["date"] = $"Year {Game1.year} {Game1.currentSeason} {Game1.dayOfMonth}",
                        ["timeOfDay"] = Game1.timeOfDay
                    });
                    return;
                }

                if (!taskBusy && !Game1.newDay && Context.IsWorldReady && Game1.player != null)
                {
                    TriggerNewDayAcrossAllLocalScreens(saveOnNewDay: false);
                    job.InTransition = true;
                    job.WaitTicks = 0;
                }
            }
            catch (Exception ex)
            {
                _activePeerDayAdvanceJob = null;
                job.Tcs.TrySetResult(new JObject { ["ok"] = false, ["error"] = $"Peer day advance failed: {ex.Message}" });
            }
        }

        private static void TriggerNewDayAcrossAllLocalScreens(bool saveOnNewDay)
        {
            var runner = GameRunner.instance;
            if (runner?.gameInstances != null && runner.gameInstances.Count > 1)
            {
                Game1? saved = Game1.game1;
                if (saved != null)
                    GameRunner.SaveInstance(saved);
                try
                {
                    foreach (var inst in runner.gameInstances)
                    {
                        GameRunner.LoadInstance(inst);
                        if (Context.IsWorldReady && Game1.player != null)
                        {
                            Game1.exitActiveMenu();
                            Game1.saveOnNewDay = saveOnNewDay;
                            Game1.player.isInBed.Value = true;
                            Game1.NewDay(0f);
                        }
                        GameRunner.SaveInstance(inst);
                    }
                }
                finally
                {
                    if (saved != null)
                        GameRunner.LoadInstance(saved);
                }
                return;
            }

            Game1.exitActiveMenu();
            Game1.saveOnNewDay = saveOnNewDay;
            Game1.player.isInBed.Value = true;
            Game1.NewDay(0f);
        }

        private static void DismissShippingMenusAllScreens()
        {
            var runner = GameRunner.instance;
            if (runner?.gameInstances != null && runner.gameInstances.Count > 1)
            {
                Game1? saved = Game1.game1;
                if (saved != null)
                    GameRunner.SaveInstance(saved);
                try
                {
                    foreach (var inst in runner.gameInstances)
                    {
                        GameRunner.LoadInstance(inst);
                        if (Game1.activeClickableMenu is ShippingMenu shipMenu && shipMenu.okButton != null)
                        {
                            var pt = shipMenu.okButton.bounds.Center;
                            shipMenu.receiveLeftClick(pt.X, pt.Y, playSound: false);
                        }
                        else if (Game1.activeClickableMenu is ReadyCheckDialog rcd && !rcd.isCancelable())
                        {
                            rcd.confirm();
                        }
                        GameRunner.SaveInstance(inst);
                    }
                }
                finally
                {
                    if (saved != null)
                        GameRunner.LoadInstance(saved);
                }
                return;
            }

            if (Game1.activeClickableMenu is ShippingMenu singleShip && singleShip.okButton != null)
            {
                var pt = singleShip.okButton.bounds.Center;
                singleShip.receiveLeftClick(pt.X, pt.Y, playSound: false);
            }
            else if (Game1.activeClickableMenu is ReadyCheckDialog singleRcd && !singleRcd.isCancelable())
            {
                singleRcd.confirm();
            }
        }

        private static void ExitActiveMenusAllScreens()
        {
            var runner = GameRunner.instance;
            if (runner?.gameInstances != null && runner.gameInstances.Count > 1)
            {
                Game1? saved = Game1.game1;
                if (saved != null)
                    GameRunner.SaveInstance(saved);
                try
                {
                    foreach (var inst in runner.gameInstances)
                    {
                        GameRunner.LoadInstance(inst);
                        Game1.exitActiveMenu();
                        GameRunner.SaveInstance(inst);
                    }
                }
                finally
                {
                    if (saved != null)
                        GameRunner.LoadInstance(saved);
                }
                return;
            }

            Game1.exitActiveMenu();
        }

        private static bool IsAnyLocalScreenBusyWithNewDay()
        {
            if (NewDayTaskField?.GetValue(null) != null)
                return true;
            var runner = GameRunner.instance;
            if (runner?.activeNewDayProcesses != null && runner.activeNewDayProcesses.Count > 0)
                return true;
            if (runner?.gameInstances != null && runner.gameInstances.Count > 1)
            {
                Game1? saved = Game1.game1;
                if (saved != null)
                    GameRunner.SaveInstance(saved);
                try
                {
                    foreach (var inst in runner.gameInstances)
                    {
                        GameRunner.LoadInstance(inst);
                        if (Game1.newDay || !Context.IsWorldReady || Game1.activeClickableMenu is ShippingMenu)
                            return true;
                    }
                }
                finally
                {
                    if (saved != null)
                        GameRunner.LoadInstance(saved);
                }
                return false;
            }
            return Game1.newDay || !Context.IsWorldReady;
        }
    }
}
