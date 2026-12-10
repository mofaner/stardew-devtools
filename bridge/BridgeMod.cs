using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewModdingAPI.Utilities;
using StardewValley;
using StardewValley.Buffs;
using StardewValley.Characters;
using StardewValley.Menus;
using StardewValley.Network;
using StardewValley.Pathfinding;
using StardewValley.TerrainFeatures;
using StardewValley.Tools;
using SObject = StardewValley.Object;

namespace SdvDevBridge
{
    internal sealed class PendingPipeCommand
    {
        public JObject Request { get; }
        public TaskCompletionSource<JObject> Tcs { get; } = new TaskCompletionSource<JObject>(TaskCreationOptions.RunContinuationsAsynchronously);

        public PendingPipeCommand(JObject request)
        {
            Request = request;
        }
    }

    internal sealed class PendingScreenCapture
    {
        public string OutputPath { get; }
        public int TargetScreenId { get; }
        public bool IncludeUiLayout { get; }
        public long QueuedTick { get; }
        public bool ReadyForRender { get; set; }
        public TaskCompletionSource<JObject> Tcs { get; }

        public PendingScreenCapture(string outputPath, int targetScreenId, bool includeUiLayout, long queuedTick, TaskCompletionSource<JObject> tcs)
        {
            OutputPath = outputPath;
            TargetScreenId = targetScreenId;
            IncludeUiLayout = includeUiLayout;
            QueuedTick = queuedTick;
            Tcs = tcs;
        }
    }

    internal sealed class PendingCheckpointRestore
    {
        public string Name { get; set; } = string.Empty;
        public string Location { get; set; } = "Farm";
        public int TileX { get; set; } = 64;
        public int TileY { get; set; } = 15;
        public int Facing { get; set; } = 2;
        public int TimeOfDay { get; set; } = 600;
        public float Stamina { get; set; } = 270f;
        public int Health { get; set; } = 100;
        public int WaitTicks { get; set; }
        public bool WarpIssued { get; set; }
        public TaskCompletionSource<JObject>? Tcs { get; set; }
    }

    internal sealed class PendingDayAdvanceJob
    {
        public int TotalDays { get; }
        public int RemainingDays { get; set; }
        public bool SaveOnNewDay { get; }
        public bool OriginalSaveOnNewDay { get; }
        public bool InTransition { get; set; }
        public int WaitTicks { get; set; }
        public JArray ChangesSummary { get; }
        public TaskCompletionSource<JObject> Tcs { get; }

        public PendingDayAdvanceJob(int days, bool saveOnNewDay, bool origSave, JArray summary, TaskCompletionSource<JObject> tcs)
        {
            TotalDays = days;
            RemainingDays = days;
            SaveOnNewDay = saveOnNewDay;
            OriginalSaveOnNewDay = origSave;
            ChangesSummary = summary;
            Tcs = tcs;
        }
    }

    internal sealed class CollectibleEvalContext : AssemblyLoadContext
    {
        public CollectibleEvalContext() : base("SdvDevEval", isCollectible: true)
        {
            Resolving += OnResolving;
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            // 若目标程序集已走过 Tier-2 热重挂载，必须在 `Load` 阶段优先返回新程序集；
            // 否则返回 null 会让 CoreCLR 直接命中 `AssemblyLoadContext.Default` 里冷启动加载的旧版同名程序集，导致新增类型报 `TypeLoadException`。
            Assembly? remounted = ModEntry.TryGetRemountedAssembly(assemblyName.Name);
            if (remounted != null)
                return remounted;

            return null;
        }

        private static Assembly? OnResolving(AssemblyLoadContext context, AssemblyName name)
        {
            return ModEntry.ResolveLatestActiveAssembly(name.Name);
        }
    }

    internal sealed class ProfileSampleEntry
    {
        public string Kind { get; set; } = "Event"; // Event or Harmony
        public string ModId { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public long Calls;
        public long TotalTicks;
        public long MaxTicks;
    }

    internal static class TemporaryProfilerHooks
    {
        public static volatile bool Active;
        public static Dictionary<MethodBase, ProfileSampleEntry> Entries = new Dictionary<MethodBase, ProfileSampleEntry>();
        private static readonly object Sync = new object();

        public static void SamplePrefix(MethodBase __originalMethod, out long __state)
        {
            __state = Active ? Stopwatch.GetTimestamp() : 0L;
        }

        public static void SamplePostfix(MethodBase __originalMethod, long __state)
        {
            if (__state == 0L || !Active || __originalMethod == null)
                return;

            long elapsed = Stopwatch.GetTimestamp() - __state;
            if (Entries.TryGetValue(__originalMethod, out var entry))
            {
                lock (Sync)
                {
                    entry.Calls++;
                    entry.TotalTicks += elapsed;
                    if (elapsed > entry.MaxTicks)
                        entry.MaxTicks = elapsed;
                }
            }
        }
    }

    internal sealed class PendingProfileSession
    {
        public const string HarmonyOwnerId = "SdvDevBridge.TempProfiler";
        public double TargetSeconds { get; }
        public int TopCount { get; }
        public Stopwatch WallClock { get; } = Stopwatch.StartNew();
        public Harmony TempHarmony { get; } = new Harmony(HarmonyOwnerId);
        public List<long> FrameIntervalTicks { get; } = new List<long>(1024);
        public long LastRenderedTimestamp;
        public long StartAllocBytes { get; }
        public int StartGen0 { get; }
        public int StartGen1 { get; }
        public int StartGen2 { get; }
        public int HookedMethodCount { get; set; }
        public TaskCompletionSource<JObject> Tcs { get; }

        public PendingProfileSession(double targetSeconds, int topCount, TaskCompletionSource<JObject> tcs)
        {
            TargetSeconds = targetSeconds;
            TopCount = topCount;
            Tcs = tcs;
            StartAllocBytes = GC.GetTotalAllocatedBytes(precise: false);
            StartGen0 = GC.CollectionCount(0);
            StartGen1 = GC.CollectionCount(1);
            StartGen2 = GC.CollectionCount(2);
            LastRenderedTimestamp = Stopwatch.GetTimestamp();
        }
    }

    internal sealed class PendingWarpJob
    {
        public int TargetScreenId { get; }
        public string OriginLocation { get; }
        public Point OriginTile { get; }
        public string TargetLocation { get; }
        public int TargetX { get; }
        public int TargetY { get; }
        public int Facing { get; }
        public bool ExplicitCoords { get; }
        public bool SkipEvents { get; }
        public int TicksElapsed { get; set; }
        public int PostWarpSettleTicks { get; set; }
        public int CleanedEventCount { get; set; }
        public List<string> SkippedEventIds { get; } = new List<string>();
        public bool IsFestivalDay { get; set; }
        public bool BypassedFestival { get; set; }
        public string? SavedFestivalLocation { get; set; }
        public int? SavedWeatherIcon { get; set; }
        public TaskCompletionSource<JObject> Tcs { get; }

        public PendingWarpJob(int targetScreenId, string originLocation, Point originTile, string targetLocation, int x, int y, int facing, bool explicitCoords, bool skipEvents, TaskCompletionSource<JObject> tcs)
        {
            TargetScreenId = targetScreenId;
            OriginLocation = originLocation;
            OriginTile = originTile;
            TargetLocation = targetLocation;
            TargetX = x;
            TargetY = y;
            Facing = facing;
            ExplicitCoords = explicitCoords;
            SkipEvents = skipEvents;
            Tcs = tcs;
        }
    }

    internal sealed class PendingWaitJob
    {
        public int TargetScreenId { get; }
        public int TargetTicks { get; }
        public bool UntilReady { get; }
        public long StartTick { get; }
        public int WaitedTicks { get; set; }
        public TaskCompletionSource<JObject> Tcs { get; }

        public PendingWaitJob(int targetScreenId, int targetTicks, bool untilReady, long startTick, TaskCompletionSource<JObject> tcs)
        {
            TargetScreenId = targetScreenId;
            TargetTicks = targetTicks;
            UntilReady = untilReady;
            StartTick = startTick;
            Tcs = tcs;
        }
    }

    public sealed partial class ModEntry : Mod
    {
        public const string DedicatedTestSaveFolder = "SdvDevTest_999999999";
        public const ulong DedicatedTestUniqueId = 999999999UL;
        private const string DevSpeedBuffId = "sdv_dev_speed";

        private static readonly FieldInfo? GameIsWarpingField =
            typeof(Game1).GetField("_isWarping", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);

        private readonly ConcurrentQueue<PendingPipeCommand> _mainThreadQueue = new ConcurrentQueue<PendingPipeCommand>();
        private readonly ConcurrentQueue<PendingScreenCapture> _screenCaptureQueue = new ConcurrentQueue<PendingScreenCapture>();
        private PendingDayAdvanceJob? _activeDayAdvanceJob;
        private PendingProfileSession? _activeProfileSession;
        private PendingWarpJob? _activeWarpJob;
        private PendingWaitJob? _activeWaitJob;
        private PendingCheckpointRestore? _pendingCheckpointRestore;
        private PendingMultiFrameCapture? _activeMultiFrameCapture;
        private CancellationTokenSource? _cts;
        private string? _pendingAutoLoadSave;
        private int _autoLoadWaitTicks;
        private bool _useDedicatedTestWorld;
        private bool _resetDedicatedTestWorld;
        private bool _automationBackgroundMode;
        private bool _hideConsoleOnly;
        private bool _launchNoFocus;
        private readonly HashSet<int> _godModeScreenIds = new HashSet<int>();
        private readonly Dictionary<int, float> _pinnedFlashByScreen = new Dictionary<int, float>();
        private DateTime _lastBridgeActivityUtc = DateTime.UtcNow;
        private int _idleTimeoutMinutes;
        private bool _explicitIdleTimeoutConfigured;
        private static volatile bool _suppressFestivalLoadDuringWarp;
        private static bool _festivalHookPatched;
        private long _tickCounter;

        public static string ComputeUserToken()
        {
            string raw = (Environment.UserName ?? "default").Trim().ToLowerInvariant();
            byte[] bytes = Encoding.UTF8.GetBytes(raw);
            uint hash = 2166136261u;
            for (int i = 0; i < bytes.Length; i++)
            {
                hash ^= bytes[i];
                hash *= 16777619u;
            }
            return $"u{hash:x8}";
        }

        public static string GetPipeName()
        {
            return $"sdv-dev-bridge-{ComputeUserToken()}";
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetConsoleOutputCP(uint wCodePageID);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetConsoleCP(uint wCodePageID);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetStdHandle(int nStdHandle);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern unsafe bool GetCurrentConsoleFontEx(IntPtr hConsoleOutput, int bMaximumWindow, ref CONSOLE_FONT_INFOEX lpConsoleCurrentFontEx);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern unsafe bool SetCurrentConsoleFontEx(IntPtr hConsoleOutput, int bMaximumWindow, ref CONSOLE_FONT_INFOEX lpConsoleCurrentFontEx);

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private unsafe struct CONSOLE_FONT_INFOEX
        {
            public uint cbSize;
            public uint nFont;
            public short dwFontSizeX;
            public short dwFontSizeY;
            public uint FontFamily;
            public uint FontWeight;
            public fixed char FaceName[32];
        }

        private static unsafe void EnsureModernUtf8Console()
        {
            try
            {
                if (!System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
                    return;

                SetConsoleOutputCP(65001);
                SetConsoleCP(65001);
                Console.OutputEncoding = new UTF8Encoding(false);

                IntPtr hOut = GetStdHandle(-11);
                if (hOut == IntPtr.Zero || hOut == new IntPtr(-1))
                    return;

                var cur = new CONSOLE_FONT_INFOEX { cbSize = (uint)sizeof(CONSOLE_FONT_INFOEX) };
                if (!GetCurrentConsoleFontEx(hOut, 0, ref cur))
                    return;

                string face;
                {
                    int len = 0;
                    while (len < 32 && cur.FaceName[len] != '\0') len++;
                    face = new string(cur.FaceName, 0, len);
                }

                if (string.IsNullOrWhiteSpace(face)
                    || face.Equals("Terminal", StringComparison.OrdinalIgnoreCase)
                    || face.Equals("__DefaultTTFont__", StringComparison.OrdinalIgnoreCase)
                    || face.IndexOf("宋体", StringComparison.OrdinalIgnoreCase) >= 0
                    || face.IndexOf("SimSun", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    SetConsoleFontFace(hOut, "Cascadia Mono", 18);
                    var verify = new CONSOLE_FONT_INFOEX { cbSize = (uint)sizeof(CONSOLE_FONT_INFOEX) };
                    if (GetCurrentConsoleFontEx(hOut, 0, ref verify))
                    {
                        int vLen = 0;
                        while (vLen < 32 && verify.FaceName[vLen] != '\0') vLen++;
                        string vFace = new string(verify.FaceName, 0, vLen);
                        if (!vFace.StartsWith("Cascadia", StringComparison.OrdinalIgnoreCase))
                            SetConsoleFontFace(hOut, "Consolas", 18);
                    }
                }
            }
            catch { }
        }

        private static unsafe void SetConsoleFontFace(IntPtr hOut, string faceName, short height)
        {
            var next = new CONSOLE_FONT_INFOEX
            {
                cbSize = (uint)sizeof(CONSOLE_FONT_INFOEX),
                dwFontSizeY = height,
                FontFamily = 54,
                FontWeight = 400
            };
            int max = Math.Min(faceName.Length, 31);
            for (int i = 0; i < max; i++)
                next.FaceName[i] = faceName[i];
            next.FaceName[max] = '\0';
            SetCurrentConsoleFontEx(hOut, 0, ref next);
        }

        public override void Entry(IModHelper helper)
        {
            EnsureModernUtf8Console();

            InstanceName = NormalizeInstanceName(Environment.GetEnvironmentVariable("SDV_DEV_INSTANCE"));
            _pendingLanJoinAddress = Environment.GetEnvironmentVariable("SDV_DEV_JOIN_LAN")?.Trim();
            string? rawLanName = Environment.GetEnvironmentVariable("SDV_DEV_AUTO_JOIN_NAME")?.Trim();
            if (string.Equals(rawLanName, "__NO_AUTO_JOIN__", StringComparison.OrdinalIgnoreCase))
            {
                _pendingLanAutoJoin = false;
                _pendingLanFarmerName = null;
            }
            else
            {
                _pendingLanAutoJoin = true;
                _pendingLanFarmerName = rawLanName;
            }
            InstanceRole = (!string.IsNullOrWhiteSpace(_pendingLanJoinAddress) || InstanceName != "host") ? "client" : "host";

            _automationBackgroundMode = Environment.GetEnvironmentVariable("SDV_DEV_AUTOMATION") == "1";
            _hideConsoleOnly = Environment.GetEnvironmentVariable("SDV_DEV_HIDE_CONSOLE") == "1";
            _launchNoFocus = Environment.GetEnvironmentVariable("SDL_WINDOW_NO_ACTIVATION_WHEN_SHOWN") == "1";
            _pendingAutoLoadSave = Environment.GetEnvironmentVariable("SDV_DEV_AUTOLOAD_SAVE");
            _lastBridgeActivityUtc = DateTime.UtcNow;

            string? rawIdleEnv = Environment.GetEnvironmentVariable("SDV_DEV_IDLE_TIMEOUT_MIN");
            if (!string.IsNullOrWhiteSpace(rawIdleEnv) && int.TryParse(rawIdleEnv, out int parsedIdle) && parsedIdle >= 0)
            {
                _idleTimeoutMinutes = parsedIdle;
                _explicitIdleTimeoutConfigured = true;
            }
            else if (Environment.GetEnvironmentVariable("SDV_DEV_BACKGROUND") == "1")
            {
                _idleTimeoutMinutes = 25;
            }

            if (!string.IsNullOrEmpty(_pendingAutoLoadSave) || !string.IsNullOrWhiteSpace(_pendingLanJoinAddress))
                _automationBackgroundMode = true;

            if (string.Equals(_pendingAutoLoadSave, "__NEW_TEST_SAVE__", StringComparison.OrdinalIgnoreCase))
            {
                _pendingAutoLoadSave = null;
                _useDedicatedTestWorld = true;
            }
            else if (string.Equals(_pendingAutoLoadSave, "__RESET_TEST_SAVE__", StringComparison.OrdinalIgnoreCase))
            {
                _pendingAutoLoadSave = null;
                _useDedicatedTestWorld = true;
                _resetDedicatedTestWorld = true;
            }

            helper.Events.GameLoop.GameLaunched += OnGameLaunched;
            helper.Events.GameLoop.UpdateTicked += OnUpdateTicked;
            helper.Events.Display.RenderingWorld += OnRenderingWorld;
            helper.Events.Display.RenderedWorld += OnRenderedWorldPinFlash;
            helper.Events.Display.Rendered += OnDisplayRendered;
            SetupModMessageTelemetry();
            RegisterInstanceMetadataFile();
            AppDomain.CurrentDomain.ProcessExit += (_, _) => UnregisterInstanceMetadataFile();

            _cts = new CancellationTokenSource();
            Task.Run(() => PipeServerLoopAsync(_cts.Token));
            Monitor.Log($"SdvDevBridge listening on named pipe `{GetActivePipeName()}` (instance={InstanceName}, role={InstanceRole}, automationMode={_automationBackgroundMode}).", LogLevel.Trace);
        }

        private void OnGameLaunched(object? sender, GameLaunchedEventArgs e)
        {
            // Only disable pauseWhenOutOfFocus when launched in AI automation mode (SDV_DEV_AUTOMATION=1)!
            if (_automationBackgroundMode && Game1.options != null)
                Game1.options.pauseWhenOutOfFocus = false;

            ApplyStartupWindowPolicy();
        }

        private void OnUpdateTicked(object? sender, UpdateTickedEventArgs e)
        {
            _tickCounter++;

            if (_automationBackgroundMode && Game1.options != null && Game1.options.pauseWhenOutOfFocus)
                Game1.options.pauseWhenOutOfFocus = false;

            // 维持无敌锁血模式（按分屏 instanceId 隔离，互不串扰）
            if ((_godModeScreenIds.Contains(Context.ScreenId) ||
                (_activeMultiFrameCapture != null && _activeMultiFrameCapture.TempGodMode && _activeMultiFrameCapture.TargetScreenId == Context.ScreenId)) &&
                Context.IsWorldReady && Game1.player != null)
            {
                EnforceGodModeTick(Game1.player);
            }

            // TitleMenu 首帧可能会重新居中窗口（CenterOnDisplay），前 120 ticks（以及 SetWindowSize 缩放恢复后）持续对齐前后台/无控制台窗口策略
            if (Context.ScreenId == 0 && ((_tickCounter <= 120 && (_tickCounter % 15 == 1)) || _reapplyBackgroundAfterZoomRestore))
            {
                _reapplyBackgroundAfterZoomRestore = false;
                ApplyStartupWindowPolicy();
            }

            // 客机启动自动连接本地 LAN 服务器（127.0.0.1:24642）
            TickStartupLanClientJoin();

            // 推进本地分屏新农夫与 LAN 客机的自动选槽/捏脸入场状态机（运行在目标分屏 instanceId 上）
            if (_activeFarmhandJoinJob != null && Context.ScreenId == _activeFarmhandJoinJob.TargetInstanceId)
            {
                TickAutoJoinFarmhand();
            }

            // Handle startup auto-load once TitleMenu is ready
            if (Context.ScreenId == 0 && (!string.IsNullOrEmpty(_pendingAutoLoadSave) || _useDedicatedTestWorld) && Game1.activeClickableMenu is TitleMenu)
            {
                _autoLoadWaitTicks++;
                if (_autoLoadWaitTicks >= 20)
                {
                    if (_useDedicatedTestWorld)
                    {
                        bool forceReset = _resetDedicatedTestWorld;
                        _useDedicatedTestWorld = false;
                        _resetDedicatedTestWorld = false;
                        LoadOrCreateDedicatedTestWorld("SdvTester", "SdvDevTest", forceReset);
                    }
                    else if (!string.IsNullOrEmpty(_pendingAutoLoadSave))
                    {
                        string saveToLoad = _pendingAutoLoadSave!;
                        _pendingAutoLoadSave = null;
                        Monitor.Log($"Auto-loading save `{saveToLoad}`...", LogLevel.Info);
                        SaveGame.Load(saveToLoad);
                        Game1.exitActiveMenu();
                    }
                }
            }

            // 换图渐隐中自动多等几帧（最多 35 ticks）让黑幕消退后再允许 Display.Rendered 抓拍；若超过 55 ticks 仍未渲染（如最小化窗口）则走即时兜底
            if (_screenCaptureQueue.TryPeek(out var pendingShot) &&
                Context.ScreenId == pendingShot.TargetScreenId)
            {
                long waited = _tickCounter - pendingShot.QueuedTick;
                bool midTransition = Game1.isWarping || Game1.locationRequest != null ||
                    (Game1.fadeToBlack && Game1.fadeToBlackAlpha > 0.05f && !Game1.killScreen);
                if (!midTransition || waited >= 35)
                {
                    pendingShot.ReadyForRender = true;
                }
                if (waited > 55 && _screenCaptureQueue.TryDequeue(out var expiredShot))
                {
                    expiredShot.Tcs.TrySetResult(CaptureScreenBufferImmediate(expiredShot.OutputPath, expiredShot.IncludeUiLayout));
                }
            }

            if (_activeCompositeCapture != null && Context.ScreenId == 0)
            {
                TickCompositeSplitScreenCapture();
            }

            if (_activeWaitJob != null && Context.ScreenId == _activeWaitJob.TargetScreenId)
            {
                TickActiveWaitJob();
            }

            if (_pendingCheckpointRestore != null && Context.ScreenId == 0)
            {
                TickCheckpointRestore();
            }

            if (_activeMultiFrameCapture != null && Context.ScreenId == _activeMultiFrameCapture.TargetScreenId)
            {
                TickMultiFrameCapture();
            }

            if (ActiveInputSimInstance != null && Context.ScreenId == ActiveInputSimInstance.TargetScreenId)
            {
                TickInputSimulation();
            }

            // Tick-driven authentic multi-day overnight progression (`sdv-dev world --advance-days N`)
            if (_activeDayAdvanceJob != null && Context.ScreenId == 0)
            {
                TickDayAdvanceJob();
            }

            if (_activePeerDayAdvanceJob != null && Context.ScreenId == 0)
            {
                TickPeerDayAdvanceJob();
            }

            if (_activeWarpJob != null && Context.ScreenId == _activeWarpJob.TargetScreenId)
            {
                TickActiveWarpJob();
            }

            if (_activeBenchSession != null)
            {
                TickBenchSession();
            }

            if (_activeProfileSession != null && Context.ScreenId == 0 && _activeProfileSession.WallClock.Elapsed.TotalSeconds >= _activeProfileSession.TargetSeconds)
            {
                CompleteProfileSession();
            }

            // 隐藏后台窗口空闲超时自毁守望（防止异常中断后离屏隐藏的 StardewModdingAPI.exe 长期静默泄露内存与显存；绝不关闭非 SdvDevTest_ 的个人存档！）
            if (Context.ScreenId == 0)
            {
                bool busyWithAsyncJob = _activeWaitJob != null || _pendingCheckpointRestore != null ||
                                        _activeMultiFrameCapture != null || ActiveInputSimInstance != null ||
                                        _activeDayAdvanceJob != null || _activePeerDayAdvanceJob != null ||
                                        _activeFarmhandJoinJob != null || _activeWarpJob != null ||
                                        _activeProfileSession != null || _activeBenchSession != null ||
                                        _activeCompositeCapture != null;
                if (busyWithAsyncJob)
                {
                    _lastBridgeActivityUtc = DateTime.UtcNow;
                }
                else if (_idleTimeoutMinutes > 0 && (_hiddenBackgroundWindow || _explicitIdleTimeoutConfigured) && (_tickCounter % 300 == 0))
                {
                    bool inPersonalSave = Context.IsWorldReady &&
                                          !string.IsNullOrEmpty(Constants.SaveFolderName) &&
                                          !Constants.SaveFolderName.StartsWith("SdvDevTest_", StringComparison.OrdinalIgnoreCase);
                    if (!inPersonalSave && (DateTime.UtcNow - _lastBridgeActivityUtc).TotalMinutes >= _idleTimeoutMinutes)
                    {
                        Monitor.Log($"Hidden automation game session idle for {_idleTimeoutMinutes} min; auto-exiting cleanly.", LogLevel.Info);
                        Game1.quit = true;
                    }
                }
            }

            if (Context.ScreenId != 0)
                return;

            while (_mainThreadQueue.TryDequeue(out var item))
            {
                try
                {
                    string action = item.Request.Value<string>("action")?.ToLowerInvariant() ?? "status";
                    if (action == "screenshot" && string.Equals(item.Request.Value<string>("mode"), "screen", StringComparison.OrdinalIgnoreCase))
                    {
                        string? outPath = item.Request.Value<string>("outPath");
                        string? rawScreen = item.Request["screen"]?.ToString()?.Trim();
                        if (string.IsNullOrWhiteSpace(outPath))
                        {
                            item.Tcs.TrySetResult(new JObject { ["ok"] = false, ["error"] = "Missing `outPath` for screenshot." });
                        }
                        else if (string.Equals(rawScreen, "all", StringComparison.OrdinalIgnoreCase))
                        {
                            EnqueueCompositeSplitScreenCapture(outPath!, item.Tcs);
                        }
                        else if (!TryResolveScreenInstance(item.Request["screen"], out _, out _, out int targetInstanceId, out string? shotScreenErr))
                        {
                            item.Tcs.TrySetResult(new JObject { ["ok"] = false, ["error"] = shotScreenErr });
                        }
                        else
                        {
                            bool incUi = item.Request.Value<bool?>("uiOverlay") == true;
                            _screenCaptureQueue.Enqueue(new PendingScreenCapture(outPath!, targetInstanceId, incUi, _tickCounter, item.Tcs));
                        }
                        continue;
                    }

                    JObject? resp = ExecuteWithScreenContext(item.Request, item.Tcs);
                    if (resp != null)
                        item.Tcs.TrySetResult(resp);
                }
                catch (Exception ex)
                {
                    Monitor.Log($"Bridge command failed:\n{ex}", LogLevel.Error);
                    item.Tcs.TrySetResult(new JObject
                    {
                        ["ok"] = false,
                        ["error"] = ex.Message,
                        ["stack"] = ex.ToString()
                    });
                }
            }
        }

        private void OnRenderingWorld(object? sender, RenderingWorldEventArgs e)
        {
            if (_pinnedFlashByScreen.TryGetValue(Context.ScreenId, out float pinned) && pinned > 0f)
            {
                Game1.flashAlpha = pinned;
            }
        }

        [EventPriority(EventPriority.High + 1000)]
        private void OnRenderedWorldPinFlash(object? sender, RenderedWorldEventArgs e)
        {
            // 原版 `Game1.DrawWorld` 末尾在触发 `RenderedWorld` 之前执行了 `flashAlpha -= 0.1f`；
            // 在高优先级 `RenderedWorld` 开头立即补回精确设定值，确保挂载在 `RenderedWorld` 上的自定义光影 Shader 读到无衰减的 `flashAlpha`！
            if (_pinnedFlashByScreen.TryGetValue(Context.ScreenId, out float pinned) && pinned > 0f)
            {
                Game1.flashAlpha = pinned;
            }
        }

        private void OnDisplayRendered(object? sender, RenderedEventArgs e)
        {
            if (_activeProfileSession != null && Context.ScreenId == 0)
            {
                long now = Stopwatch.GetTimestamp();
                long delta = now - _activeProfileSession.LastRenderedTimestamp;
                _activeProfileSession.LastRenderedTimestamp = now;
                if (delta > 0)
                    _activeProfileSession.FrameIntervalTicks.Add(delta);
            }

            while (_screenCaptureQueue.TryPeek(out var peekCap) && peekCap.TargetScreenId == Context.ScreenId && peekCap.ReadyForRender)
            {
                if (_screenCaptureQueue.TryDequeue(out var cap))
                {
                    cap.Tcs.TrySetResult(CaptureScreenBufferImmediate(cap.OutputPath, cap.IncludeUiLayout));
                }
            }

            if (_activeMultiFrameCapture != null && Context.ScreenId == _activeMultiFrameCapture.TargetScreenId && _activeMultiFrameCapture.ReadyForRenderCapture)
            {
                CaptureMultiFrameStepOnRendered();
            }

            if (ActiveInputSimInstance != null && Context.ScreenId == ActiveInputSimInstance.TargetScreenId && ActiveInputSimInstance.WaitingForFinalRender)
            {
                CaptureInputSimScreenshotOnRendered();
            }
        }

        private JObject CaptureScreenBufferImmediate(string outPath, bool includeUiLayout = false)
        {
            try
            {
                string fullOut = Path.GetFullPath(outPath);
                string? parent = Path.GetDirectoryName(fullOut);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);

                RenderTarget2D? worldTarget = Game1.game1?.screen;
                RenderTarget2D? uiTarget = Game1.game1?.uiScreen;

                // Composite world RenderTarget2D + uiScreen RenderTarget2D so active menus, HUD & dialogues are ALWAYS visible in PNG!
                if (worldTarget != null && !worldTarget.IsDisposed)
                {
                    if (uiTarget != null && !uiTarget.IsDisposed)
                    {
                        GraphicsDevice gdComp = Game1.graphics.GraphicsDevice;
                        int outW = uiTarget.Width;
                        int outH = uiTarget.Height;
                        using var compositeRt = new RenderTarget2D(gdComp, outW, outH, false, SurfaceFormat.Color, DepthFormat.None);
                        RenderTargetBinding[] prevTargets = gdComp.GetRenderTargets();
                        try
                        {
                            gdComp.SetRenderTarget(compositeRt);
                            gdComp.Clear(Color.Black);
                            using (var sb = new SpriteBatch(gdComp))
                            {
                                sb.Begin(SpriteSortMode.Immediate, BlendState.AlphaBlend, SamplerState.PointClamp);
                                sb.Draw(worldTarget, new Rectangle(0, 0, outW, outH), Color.White);
                                sb.Draw(uiTarget, new Rectangle(0, 0, outW, outH), Color.White);
                                sb.End();
                            }
                        }
                        finally
                        {
                            gdComp.SetRenderTargets(prevTargets);
                        }

                        using (var fs = new FileStream(fullOut, FileMode.Create, FileAccess.Write, FileShare.Read))
                        {
                            compositeRt.SaveAsPng(fs, outW, outH);
                        }

                        Color[] compPixels = new Color[outW * outH];
                        compositeRt.GetData(compPixels);

                        var compRes = new JObject
                        {
                            ["ok"] = true,
                            ["mode"] = "screen",
                            ["outputPng"] = fullOut,
                            ["width"] = outW,
                            ["height"] = outH,
                            ["source"] = "Game1.screen+uiScreen"
                        };
                        AttachScreenshotDiagnostics(compRes, compPixels);
                        if (includeUiLayout)
                            compRes["uiLayout"] = BuildUiJson(maxComponents: 200);
                        return compRes;
                    }

                    using (var fs = new FileStream(fullOut, FileMode.Create, FileAccess.Write, FileShare.Read))
                    {
                        worldTarget.SaveAsPng(fs, worldTarget.Width, worldTarget.Height);
                    }
                    Color[] worldPixels = new Color[worldTarget.Width * worldTarget.Height];
                    worldTarget.GetData(worldPixels);
                    var wRes = new JObject
                    {
                        ["ok"] = true,
                        ["mode"] = "screen",
                        ["outputPng"] = fullOut,
                        ["width"] = worldTarget.Width,
                        ["height"] = worldTarget.Height,
                        ["source"] = "Game1.screen"
                    };
                    AttachScreenshotDiagnostics(wRes, worldPixels);
                    if (includeUiLayout)
                        wRes["uiLayout"] = BuildUiJson(maxComponents: 200);
                    return wRes;
                }

                // Fallback: capture GraphicsDevice backbuffer directly
                GraphicsDevice gd = Game1.graphics.GraphicsDevice;
                int w = gd.PresentationParameters.BackBufferWidth;
                int h = gd.PresentationParameters.BackBufferHeight;
                Color[] pixels = new Color[w * h];
                gd.GetBackBufferData(pixels);
                // Ensure opaque alpha on backbuffer capture
                for (int i = 0; i < pixels.Length; i++)
                    pixels[i].A = 255;

                using var tex = new Texture2D(gd, w, h, mipmap: false, SurfaceFormat.Color);
                tex.SetData(pixels);
                using (var fs = new FileStream(fullOut, FileMode.Create, FileAccess.Write, FileShare.Read))
                {
                    tex.SaveAsPng(fs, w, h);
                }

                var bbRes = new JObject
                {
                    ["ok"] = true,
                    ["mode"] = "screen",
                    ["outputPng"] = fullOut,
                    ["width"] = w,
                    ["height"] = h,
                    ["source"] = "BackBuffer"
                };
                AttachScreenshotDiagnostics(bbRes, pixels);
                return bbRes;
            }
            catch (Exception ex)
            {
                return new JObject
                {
                    ["ok"] = false,
                    ["error"] = $"Screen capture failed: {ex.Message}"
                };
            }
        }

        private async Task PipeServerLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                NamedPipeServerStream? server = null;
                try
                {
                    var pipeSecurity = new PipeSecurity();
                    var currentUser = WindowsIdentity.GetCurrent().User;
                    if (currentUser != null)
                    {
                        pipeSecurity.AddAccessRule(new PipeAccessRule(currentUser, PipeAccessRights.FullControl, AccessControlType.Allow));
                    }

                    server = NamedPipeServerStreamAcl.Create(
                        GetActivePipeName(),
                        PipeDirection.InOut,
                        maxNumberOfServerInstances: 4,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous,
                        inBufferSize: 65536,
                        outBufferSize: 65536,
                        pipeSecurity);

                    await server.WaitForConnectionAsync(token).ConfigureAwait(false);

                    using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: true);
                    using var writer = new StreamWriter(server, new UTF8Encoding(false), bufferSize: 8192, leaveOpen: true) { AutoFlush = true };

                    string? line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        _lastBridgeActivityUtc = DateTime.UtcNow;
                        var req = JObject.Parse(line);
                        var pending = new PendingPipeCommand(req);
                        _mainThreadQueue.Enqueue(pending);

                        var completed = await Task.WhenAny(pending.Tcs.Task, Task.Delay(90000, token)).ConfigureAwait(false);
                        JObject resp = completed == pending.Tcs.Task
                            ? await pending.Tcs.Task.ConfigureAwait(false)
                            : new JObject { ["ok"] = false, ["error"] = "Main thread execution timed out after 90s." };

                        await writer.WriteLineAsync(resp.ToString(Formatting.None)).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Monitor.Log($"Pipe loop error: {ex.Message}", LogLevel.Trace);
                    await Task.Delay(150, token).ConfigureAwait(false);
                }
                finally
                {
                    try { server?.Dispose(); } catch { }
                }
            }
        }

        private JObject? ExecuteWithScreenContext(JObject req, TaskCompletionSource<JObject> tcs)
        {
            if (!TryResolveScreenInstance(req["screen"], out Game1? chosen, out int screenIndex, out _, out string? screenErr))
            {
                return new JObject { ["ok"] = false, ["error"] = screenErr };
            }

            bool explicitScreen = req["screen"] != null && req["screen"]!.Type != JTokenType.Null && !string.IsNullOrWhiteSpace(req["screen"]!.ToString());
            Game1? origGame = Game1.game1;
            if (explicitScreen && chosen != null && origGame != null && origGame != chosen)
            {
                GameRunner.SaveInstance(origGame);
                GameRunner.LoadInstance(chosen);
                try
                {
                    JObject? inner = ExecuteOnMainThread(req, tcs);
                    if (inner != null)
                    {
                        inner["screenIndex"] = screenIndex;
                        inner["instanceId"] = chosen.instanceId;
                    }
                    return inner;
                }
                finally
                {
                    GameRunner.SaveInstance(chosen);
                    GameRunner.LoadInstance(origGame);
                }
            }

            return ExecuteOnMainThread(req, tcs);
        }

        private static bool TryParseScreenSelector(JToken? tok, out int? screenIndex, out string? error)
        {
            screenIndex = null;
            error = null;
            if (tok == null || tok.Type == JTokenType.Null)
                return true;
            if (tok.Type == JTokenType.Integer)
            {
                int iv = tok.Value<int>();
                if (iv < 0)
                {
                    error = $"Invalid `--screen {iv}` (expected `host`, `farmhand`, or a non-negative screen index).";
                    return false;
                }
                screenIndex = iv;
                return true;
            }
            string s = tok.ToString().Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(s))
                return true;
            if (s == "host")
            {
                screenIndex = 0;
                return true;
            }
            if (s == "farmhand")
            {
                screenIndex = 1;
                return true;
            }
            if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx) && idx >= 0)
            {
                screenIndex = idx;
                return true;
            }
            error = $"Invalid `--screen {tok}` (expected `host`, `farmhand`, or a non-negative screen index).";
            return false;
        }

        private JObject? ExecuteOnMainThread(JObject req, TaskCompletionSource<JObject>? tcs = null)
        {
            string action = req.Value<string>("action")?.ToLowerInvariant() ?? "status";

            switch (action)
            {
                case "status":
                    return BuildStatusJson();
                case "player":
                    return HandlePlayerCommand(req);
                case "wait_ticks":
                    return StartWaitJob(req, tcs);
                case "ui":
                    return BuildUiJson();
                case "ui_click":
                    return HandleUiClick(req);
                case "eval_asm":
                    return HandleEvalAssembly(req);
                case "console_cmd":
                    return HandleConsoleCommand(req);
                case "reload_assets":
                    return HandleReloadAssets(req);
                case "hot_reload_probe":
                    return HandleHotReloadProbe(req);
                case "hot_reload_csharp":
                    return HandleHotReloadCSharp(req);
                case "warp":
                    return HandleWarp(req, tcs);
                case "screenshot":
                    return HandleMapScreenshot(req);
                case "map_find_space":
                    return HandleMapFindSpace(req);
                case "harmony_inspect":
                    return HandleHarmonyInspect(req);
                case "asset_inspect":
                    return HandleAssetInspect(req);
                case "event_play":
                    return HandleEventPlay(req);
                case "world_control":
                    return HandleWorldControl(req, tcs);
                case "bench":
                    return StartBenchSession(req, tcs);
                case "mp_control":
                    return HandleMultiplayerControl(req, tcs);
                case "advance_day_peer":
                    return StartPeerDayAdvanceJob(req, tcs);
                case "interact":
                    return HandleInteract(req);
                case "profile":
                    return StartProfileSession(req, tcs);
                case "checkpoint":
                    return HandleCheckpoint(req, tcs);
                case "schedule_check":
                    return HandleScheduleCheck(req);
                case "mod_config":
                    return HandleModConfig(req);
                case "screenshot_advanced":
                    return StartMultiFrameCapture(req, tcs);
                case "input_simulate":
                    return StartInputSimulation(req, tcs);
                case "window_control":
                    return HandleWindowControl(req);
                case "self_restart":
                    return HandleSelfRestart(req);
                case "load_save":
                    return HandleLoadSave(req);
                case "new_test_save":
                    string fName = req.Value<string>("farmer") ?? "SdvTester";
                    string farm = req.Value<string>("farm") ?? "SdvDevTest";
                    bool reset = req.Value<bool?>("reset") == true;
                    if (Context.IsWorldReady)
                    {
                        _useDedicatedTestWorld = true;
                        _resetDedicatedTestWorld = reset;
                        _autoLoadWaitTicks = 0;
                        Game1.ExitToTitle();
                        return new JObject { ["ok"] = true, ["message"] = $"Returning to title and loading dedicated test save `{DedicatedTestSaveFolder}`..." };
                    }
                    LoadOrCreateDedicatedTestWorld(fName, farm, reset);
                    return new JObject { ["ok"] = true, ["saveFolder"] = DedicatedTestSaveFolder, ["message"] = $"Loading dedicated test save `{DedicatedTestSaveFolder}`..." };
                case "exit_to_title":
                    Game1.ExitToTitle();
                    return new JObject { ["ok"] = true, ["message"] = "Exiting to title screen without saving." };
                case "quit":
                    UnregisterInstanceMetadataFile();
                    Game1.quit = true;
                    return new JObject { ["ok"] = true, ["message"] = "Shutting down game." };
                default:
                    return new JObject { ["ok"] = false, ["error"] = $"Unknown bridge action `{action}`." };
            }
        }

        private JObject BuildStatusJson()
        {
            var mods = Helper.ModRegistry.GetAll()
                .Select(m => new JObject
                {
                    ["uniqueId"] = m.Manifest.UniqueID,
                    ["name"] = m.Manifest.Name,
                    ["version"] = m.Manifest.Version.ToString(),
                    ["isContentPack"] = m.IsContentPack
                })
                .ToList();

            string activeModsPath = Path.GetDirectoryName(Helper.DirectoryPath) ?? Path.Combine(Constants.GamePath, "Mods");
            string defaultModsPath = Path.Combine(Constants.GamePath, "Mods");
            bool isIsolated = !string.Equals(
                Path.GetFullPath(activeModsPath).TrimEnd('\\', '/'),
                Path.GetFullPath(defaultModsPath).TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase);

            string? activeMenu = Game1.activeClickableMenu?.GetType().FullName;
            if (Game1.activeClickableMenu is TitleMenu && TitleMenu.subMenu != null)
                activeMenu += $" (subMenu: {TitleMenu.subMenu.GetType().FullName})";

            var winInfo = InspectCurrentWindowState();
            var obj = new JObject
            {
                ["ok"] = true,
                ["bridgeConnected"] = true,
                ["pid"] = Process.GetCurrentProcess().Id,
                ["instance"] = InstanceName,
                ["role"] = InstanceRole,
                ["pipeName"] = GetActivePipeName(),
                ["logPath"] = CachedSmapiLogPath ?? ResolveOwnSmapiLogPath(),
                ["gameVersion"] = Game1.version,
                ["smapiVersion"] = Constants.ApiVersion.ToString(),
                ["gpuRenderer"] = ProbeGpuInfo().GpuRenderer,
                ["isIntegratedGpu"] = ProbeGpuInfo().IsIntegratedGpu,
                ["modsPath"] = activeModsPath,
                ["isolatedMods"] = isIsolated,
                ["backgroundMode"] = _hiddenBackgroundWindow,
                ["hideConsole"] = _hideConsoleOnly,
                ["idleTimeoutMinutes"] = _idleTimeoutMinutes > 0 && (_hiddenBackgroundWindow || _explicitIdleTimeoutConfigured) ? _idleTimeoutMinutes : (int?)null,
                ["windowVisible"] = winInfo.Value<bool?>("windowVisible") ?? !_hiddenBackgroundWindow,
                ["consoleVisible"] = winInfo.Value<bool?>("consoleVisible") ?? (!_hiddenBackgroundWindow && !_hideConsoleOnly),
                ["windowMode"] = winInfo["windowMode"],
                ["windowMaximized"] = winInfo["windowMaximized"],
                ["vsyncEnabled"] = winInfo["vsyncEnabled"],
                ["clientSize"] = winInfo["clientSize"],
                ["windowBounds"] = winInfo["windowBounds"],
                ["desktopName"] = winInfo["desktopName"],
                ["onInteractiveDesktop"] = winInfo["onInteractiveDesktop"],
                ["inWorld"] = Context.IsWorldReady,
                ["isPlayerFree"] = Context.IsPlayerFree,
                ["isMultiplayer"] = Context.IsMultiplayer,
                ["isSplitScreen"] = Context.IsSplitScreen,
                ["isMainPlayer"] = Context.IsMainPlayer,
                ["isOnHostComputer"] = Context.IsOnHostComputer,
                ["hasRemotePlayers"] = Context.HasRemotePlayers,
                ["serverListening"] = Game1.server != null && Game1.server.canAcceptIPConnections(),
                ["eventActive"] = Game1.eventUp || Game1.CurrentEvent != null || Game1.currentLocation?.currentEvent != null,
                ["activeEventId"] = (Game1.CurrentEvent ?? Game1.currentLocation?.currentEvent)?.id,
                ["screenCount"] = GameRunner.instance?.gameInstances?.Count ?? 1,
                ["saveFolderName"] = Constants.SaveFolderName,
                ["currentSavePath"] = Constants.CurrentSavePath,
                ["activeMenu"] = activeMenu,
                ["loadedModCount"] = mods.Count,
                ["mods"] = new JArray(mods)
            };

            if (Context.IsWorldReady && Game1.player != null)
            {
                obj["playerName"] = Game1.player.Name;
                obj["uniqueMultiplayerId"] = Game1.player.UniqueMultiplayerID.ToString(CultureInfo.InvariantCulture);
                obj["farmName"] = Game1.player.farmName.Value;
                obj["location"] = Game1.currentLocation?.NameOrUniqueName;
                obj["tileX"] = Game1.player.TilePoint.X;
                obj["tileY"] = Game1.player.TilePoint.Y;
                obj["date"] = $"Year {Game1.year} {Game1.currentSeason} {Game1.dayOfMonth}";
                obj["timeOfDay"] = Game1.timeOfDay;
                obj["money"] = Game1.player.Money;
                obj["stamina"] = Game1.player.Stamina;
                obj["maxStamina"] = Game1.player.MaxStamina;
                obj["health"] = Game1.player.health;
                obj["maxHealth"] = Game1.player.maxHealth;
                obj["invincible"] = _godModeScreenIds.Contains(Context.ScreenId);
                obj["killScreen"] = Game1.killScreen;
            }

            return obj;
        }

        private static void EnforceGodModeTick(Farmer p)
        {
            Game1.killScreen = false;
            if (p.health < p.maxHealth)
                p.health = p.maxHealth;
            if (p.Stamina < p.MaxStamina)
                p.Stamina = p.MaxStamina;
            p.temporarilyInvincible = true;
            p.temporaryInvincibilityTimer = 0;
            p.currentTemporaryInvincibilityDuration = 999999;
            p.flashDuringThisTemporaryInvincibility = false;
        }

        internal static (double MeanLuminance, bool IsBlackFrame) ComputeFrameLuminanceStats(Color[] pixels)
        {
            if (pixels == null || pixels.Length == 0)
                return (0.0, true);

            // 步进采样（约 16K~64K 样本点，耗时 < 0.2ms）精准计算平均感知亮度与非黑像素比例
            int step = Math.Max(1, pixels.Length / 32768);
            double sumLum = 0.0;
            int nonDark = 0;
            int count = 0;
            for (int i = 0; i < pixels.Length; i += step)
            {
                Color c = pixels[i];
                double lum = 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B;
                sumLum += lum;
                if (c.R > 8 || c.G > 8 || c.B > 8)
                    nonDark++;
                count++;
            }

            double mean = count > 0 ? sumLum / count : 0.0;
            double nonDarkRatio = count > 0 ? (double)nonDark / count : 0.0;
            bool isBlack = mean < 2.5 && nonDarkRatio < 0.01;
            return (Math.Round(mean, 2), isBlack);
        }

        internal static void AttachScreenshotDiagnostics(JObject res, Color[] pixels)
        {
            var (meanLum, isBlack) = ComputeFrameLuminanceStats(pixels);
            bool evtActive = Game1.eventUp || Game1.CurrentEvent != null || Game1.currentLocation?.currentEvent != null;
            string? menuName = Game1.activeClickableMenu?.GetType().Name;

            res["meanLuminance"] = meanLum;
            res["isBlackFrame"] = isBlack;
            res["stateFlags"] = new JObject
            {
                ["fadeToBlack"] = Game1.fadeToBlack,
                ["fadeAlpha"] = Math.Round(Game1.fadeToBlackAlpha, 2),
                ["killScreen"] = Game1.killScreen,
                ["eventActive"] = evtActive,
                ["activeMenu"] = menuName
            };

            if (isBlack || Game1.killScreen || (Game1.fadeToBlack && Game1.fadeToBlackAlpha > 0.5f))
            {
                var reasons = new List<string>();
                if (Game1.killScreen) reasons.Add("killScreen=true (player fainted / knocked out)");
                if (Game1.fadeToBlack && Game1.fadeToBlackAlpha > 0.5f) reasons.Add($"fadeToBlackAlpha={Game1.fadeToBlackAlpha:F2}");
                if (evtActive) reasons.Add("eventActive=true");
                if (menuName != null) reasons.Add($"activeMenu={menuName}");
                string reasonSuffix = reasons.Count > 0 ? $" ({string.Join(", ", reasons)})" : string.Empty;
                res["warning"] = $"Captured frame is nearly pure black or obscured (meanLuminance={meanLum}){reasonSuffix}.";
            }
        }

        private JObject? StartWaitJob(JObject req, TaskCompletionSource<JObject>? tcs)
        {
            int ticks = Math.Clamp(req.Value<int?>("ticks") ?? 20, 1, 3600);
            bool untilReady = req.Value<bool?>("untilReady") == true;
            if (tcs == null)
                return new JObject { ["ok"] = false, ["error"] = "Async TaskCompletionSource unavailable for wait_ticks." };

            if (_activeWaitJob != null)
                return new JObject { ["ok"] = false, ["error"] = "Another `wait` operation is already running." };

            _activeWaitJob = new PendingWaitJob(Context.ScreenId, ticks, untilReady, _tickCounter, tcs);
            return null;
        }

        private void TickActiveWaitJob()
        {
            var job = _activeWaitJob;
            if (job == null)
                return;

            job.WaitedTicks++;
            bool readyNow = Context.IsWorldReady &&
                            !Game1.isWarping &&
                            Game1.locationRequest == null &&
                            (!Game1.fadeToBlack || Game1.fadeToBlackAlpha <= 0.02f) &&
                            !Game1.killScreen;

            bool done = job.UntilReady
                ? (readyNow || job.WaitedTicks >= job.TargetTicks)
                : (job.WaitedTicks >= job.TargetTicks);

            if (!done)
                return;

            _activeWaitJob = null;
            int curScreenIdx = GameRunner.instance?.gameInstances?.IndexOf(Game1.game1) ?? 0;
            job.Tcs.TrySetResult(new JObject
            {
                ["ok"] = !job.UntilReady || readyNow,
                ["screenIndex"] = curScreenIdx,
                ["instanceId"] = Context.ScreenId,
                ["waitedTicks"] = job.WaitedTicks,
                ["ready"] = readyNow,
                ["tickCounter"] = _tickCounter,
                ["inWorld"] = Context.IsWorldReady,
                ["isPlayerFree"] = Context.IsPlayerFree,
                ["location"] = Game1.currentLocation?.NameOrUniqueName,
                ["timeOfDay"] = Game1.timeOfDay
            });
        }
    }
}
