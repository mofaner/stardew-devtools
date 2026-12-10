using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Newtonsoft.Json.Linq;
using StardewModdingAPI;
using StardewValley;

namespace SdvDevBridge
{
    internal sealed class PendingBenchSession
    {
        public const string HarmonyOwnerId = "SdvDevBridge.TempBench";
        public int TargetScreenId { get; set; }
        public int TargetTicks { get; set; } = 300;
        public int WarmupTicksRemaining { get; set; } = 3;
        public int SampledUpdateTicks { get; set; }
        public string? WalkDir { get; set; }
        public SButton? ActiveMoveButton { get; set; }
        public float? TempZoom { get; set; }
        public float? OrigZoomToRestore { get; set; }
        public float MeasuredZoom { get; set; } = 1.0f;
        public string MeasuredScreenSize { get; set; } = string.Empty;
        public string MeasuredRenderTargetSize { get; set; } = string.Empty;
        public string MeasuredViewportSize { get; set; } = string.Empty;
        public bool TempGodMode { get; set; }
        public bool Uncapped { get; set; }
        public bool SavedFixedTimeStep { get; set; }
        public bool SavedVsync { get; set; }
        public TimeSpan SavedInactiveSleep { get; set; }
        public int SavedHealth { get; set; }
        public float SavedStamina { get; set; }
        public Point TileBefore { get; set; }
        public string? LocationBefore { get; set; }

        public Harmony TempHarmony { get; } = new Harmony(HarmonyOwnerId);
        public Stopwatch WallClock { get; } = new Stopwatch();
        public List<long> FrameIntervalTicks { get; } = new List<long>(1024);
        public List<long> DrawDurationTicks { get; } = new List<long>(1024);
        public List<long> UpdateDurationTicks { get; } = new List<long>(1024);
        public List<long> PresentWaitDurationTicks { get; } = new List<long>(1024);
        public Dictionary<int, List<long>> PerScreenDrawTicks { get; } = new Dictionary<int, List<long>>();
        public Dictionary<int, List<long>> PerScreenUpdateTicks { get; } = new Dictionary<int, List<long>>();
        public int ActiveScreenCount { get; set; } = 1;
        public long CurrentFrameUpdateTicks;
        public long LastDrawEndTimestamp;
        public long StartAllocBytes;
        public int StartGen0;
        public int StartGen1;
        public int StartGen2;
        public long StartLockContentions;
        public long StartLohBytes;
        public long FirstChanceExceptionCount;
        public ConcurrentDictionary<string, ExceptionSampleBucket> ExceptionBuckets { get; } = new ConcurrentDictionary<string, ExceptionSampleBucket>(StringComparer.Ordinal);
        public TaskCompletionSource<JObject>? Tcs { get; set; }
    }

    internal sealed class ExceptionSampleBucket
    {
        public long Count;
        public string SampleMessage = string.Empty;
    }

    public sealed partial class ModEntry
    {
        private static volatile PendingBenchSession? _activeBenchSession;
        [ThreadStatic]
        private static bool _inBenchExceptionHandler;
        private static string? _cachedGpuRenderer;
        private static bool _cachedIsIntegratedGpu;

        /// <summary>
        /// 采样窗内零残留采集进程内 CLR 异常抛出计数（替代外部 `dotnet-counters` 的 Exception Count，
        /// 并直接记录异常类型与首个样本消息以便秒查每帧暗抛异常导致的卡顿）。
        /// 不调用 `StackTrace` 避免在异常风暴下二次放大开销；用 `[ThreadStatic]` 防止重入死循环。
        /// </summary>
        private static void OnBenchFirstChanceException(object? sender, FirstChanceExceptionEventArgs e)
        {
            var s = _activeBenchSession;
            if (s == null || s.WarmupTicksRemaining > 0 || _inBenchExceptionHandler)
                return;

            _inBenchExceptionHandler = true;
            try
            {
                Interlocked.Increment(ref s.FirstChanceExceptionCount);
                Exception? ex = e.Exception;
                if (ex == null)
                    return;

                string key = ex.GetType().FullName ?? ex.GetType().Name;
                if (s.ExceptionBuckets.TryGetValue(key, out var existing))
                {
                    Interlocked.Increment(ref existing.Count);
                }
                else if (s.ExceptionBuckets.Count < 64)
                {
                    string msg = ex.Message ?? string.Empty;
                    if (msg.Length > 120)
                        msg = msg.Substring(0, 120) + "...";
                    var bucket = s.ExceptionBuckets.GetOrAdd(key, _ => new ExceptionSampleBucket { SampleMessage = msg });
                    Interlocked.Increment(ref bucket.Count);
                }
            }
            catch
            {
                // 绝不从 FirstChanceException 回调向外抛异常
            }
            finally
            {
                _inBenchExceptionHandler = false;
            }
        }

        [DllImport("opengl32.dll", EntryPoint = "glGetString")]
        private static extern IntPtr GlGetString(uint name);

        [DllImport("opengl32.dll", EntryPoint = "glFinish")]
        private static extern void GlFinish();

        private static readonly Regex IntegratedGpuRegex = new Regex(
            @"Intel|UHD|Iris|RaptorLake|AlderLake|TigerLake|Radeon\(TM\)\s*Graphics|Vega\s*\d+|Apple\s*M",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        internal static (string GpuRenderer, bool IsIntegratedGpu) ProbeGpuInfo()
        {
            if (_cachedGpuRenderer != null)
                return (_cachedGpuRenderer, _cachedIsIntegratedGpu);

            string renderer = "Unknown";
            try
            {
                IntPtr ptr = GlGetString(0x1F01); // GL_RENDERER
                if (ptr != IntPtr.Zero)
                {
                    string? raw = Marshal.PtrToStringAnsi(ptr);
                    if (!string.IsNullOrWhiteSpace(raw))
                        renderer = raw!.Trim();
                }
            }
            catch { }

            _cachedGpuRenderer = renderer;
            _cachedIsIntegratedGpu = !string.Equals(renderer, "Unknown", StringComparison.OrdinalIgnoreCase)
                && IntegratedGpuRegex.IsMatch(renderer);
            return (_cachedGpuRenderer, _cachedIsIntegratedGpu);
        }

        /// <summary>
        /// 原生进程内帧率与渲染/逻辑耗时压测引擎（`sdv-dev bench`）。
        ///
        /// 【当初为什么要做原生 `bench` 命令】：
        /// 1. 在外部 PowerShell 用 `Stopwatch` 包住 `sdv-dev wait --ticks 180` 测帧率时，会把进程启动和命名管道往返延迟混进去，
        ///    且根本拿不到真实的 `Game1._draw`（含全屏后处理 Shader 与 `renderScreenBuffer`）耗时、`Game1._update` 耗时、`P99/1% Low` 和 GC 代际增量；
        /// 2. 切缩放压测高分辨率视野（如 `--zoom 1.05` 或 `0.75`）时，直接手写 `eval "Game1.options.zoomLevel = ..."` 会撞上只读属性编译报错 `CS0200`。
        ///    这里直接在桥接层安全重建 `@Game1.screen` 缓冲、跑完预热帧再挂载零残留 Harmony 计时探针，测完自动恢复原缩放与站位状态並完整卸载补丁。
        /// </summary>
        private JObject? StartBenchSession(JObject req, TaskCompletionSource<JObject>? tcs)
        {
            if (tcs == null)
                return new JObject { ["ok"] = false, ["error"] = "Async TaskCompletionSource is required for `bench`." };

            if (_activeBenchSession != null || _activeProfileSession != null)
                return new JObject { ["ok"] = false, ["error"] = "Another `bench` or `profile` session is already running." };

            int targetTicks = Math.Clamp(req.Value<int?>("ticks") ?? 300, 10, 3600);
            string? walkDir = req.Value<string>("walkDir")?.Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(walkDir) &&
                walkDir != "right" && walkDir != "left" && walkDir != "up" && walkDir != "down" && walkDir != "circle")
            {
                return new JObject { ["ok"] = false, ["error"] = $"Invalid `--walk-dir {walkDir}` (expected `right`, `left`, `up`, `down`, or `circle`)." };
            }
            float? zoomReq = req.Value<float?>("zoom");
            bool reqGod = req.Value<bool?>("godmode") ?? !string.IsNullOrEmpty(walkDir);
            bool uncapped = req.Value<bool?>("uncapped") == true;

            var session = new PendingBenchSession
            {
                TargetScreenId = Context.ScreenId,
                ActiveScreenCount = GameRunner.instance?.gameInstances?.Count ?? 1,
                TargetTicks = targetTicks,
                WarmupTicksRemaining = (zoomReq.HasValue || uncapped) ? 6 : 3,
                WalkDir = string.IsNullOrEmpty(walkDir) ? null : walkDir,
                TempZoom = zoomReq,
                Uncapped = uncapped,
                Tcs = tcs
            };

            if (uncapped)
            {
                if (GameRunner.instance != null)
                {
                    session.SavedFixedTimeStep = GameRunner.instance.IsFixedTimeStep;
                    session.SavedInactiveSleep = GameRunner.instance.InactiveSleepTime;
                    GameRunner.instance.IsFixedTimeStep = false;
                    GameRunner.instance.InactiveSleepTime = TimeSpan.Zero;
                }
                if (Game1.graphics != null)
                {
                    session.SavedVsync = Game1.graphics.SynchronizeWithVerticalRetrace;
                    if (Game1.graphics.SynchronizeWithVerticalRetrace)
                    {
                        Game1.graphics.SynchronizeWithVerticalRetrace = false;
                        Game1.graphics.ApplyChanges();
                    }
                }
            }

            if (Context.IsWorldReady && Game1.player != null)
            {
                session.TileBefore = Game1.player.TilePoint;
                session.LocationBefore = Game1.currentLocation?.NameOrUniqueName;
                if (reqGod && !_godModeScreenIds.Contains(Context.ScreenId))
                {
                    session.TempGodMode = true;
                    session.SavedHealth = Game1.player.health;
                    session.SavedStamina = Game1.player.Stamina;
                    EnforceGodModeTick(Game1.player);
                }
            }

            if (zoomReq.HasValue && zoomReq.Value > 0.05f && Game1.options != null)
            {
                session.OrigZoomToRestore = Game1.options.desiredBaseZoomLevel;
                ApplyCameraZoomAndRebuildScreen(zoomReq.Value);
            }

            if (!string.IsNullOrEmpty(session.WalkDir))
            {
                EnsureInputSimulationHooks();
                if (_sInputOverrideButtonMethod == null && Game1.input != null)
                {
                    _sInputOverrideButtonMethod = Game1.input.GetType().GetMethod(
                        "OverrideButton",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        null,
                        new[] { typeof(SButton), typeof(bool) },
                        null);
                }
            }

            const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            MethodInfo? updateMethod = typeof(Game1).GetMethod("_update", Flags, null, new[] { typeof(GameTime) }, null);
            MethodInfo? drawMethod = typeof(Game1).GetMethod("_draw", Flags, null, new[] { typeof(GameTime), typeof(RenderTarget2D) }, null);
            MethodInfo? runnerDrawMethod = typeof(GameRunner).GetMethod("Draw", Flags, null, new[] { typeof(GameTime) }, null);

            var updPre = new HarmonyMethod(typeof(ModEntry), nameof(BenchUpdatePrefix));
            var updPost = new HarmonyMethod(typeof(ModEntry), nameof(BenchUpdatePostfix));
            var drwPre = new HarmonyMethod(typeof(ModEntry), nameof(BenchDrawPrefix));
            var drwPost = new HarmonyMethod(typeof(ModEntry), nameof(BenchDrawPostfix));
            var runnerPre = new HarmonyMethod(typeof(ModEntry), nameof(BenchRunnerDrawPrefix));
            var runnerPost = new HarmonyMethod(typeof(ModEntry), nameof(BenchRunnerDrawPostfix));

            if (updateMethod != null)
                session.TempHarmony.Patch(updateMethod, prefix: updPre, postfix: updPost);
            if (drawMethod != null)
                session.TempHarmony.Patch(drawMethod, prefix: drwPre, postfix: drwPost);
            if (runnerDrawMethod != null)
                session.TempHarmony.Patch(runnerDrawMethod, prefix: runnerPre, postfix: runnerPost);

            CaptureBenchViewportMetrics(session);
            _activeBenchSession = session;
            return null;
        }

        private static void CaptureBenchViewportMetrics(PendingBenchSession session)
        {
            if (Game1.options != null)
                session.MeasuredZoom = Game1.options.zoomLevel;

            GraphicsDevice? gd = Game1.graphics?.GraphicsDevice;
            if (gd != null)
            {
                session.MeasuredScreenSize = $"{gd.PresentationParameters.BackBufferWidth}x{gd.PresentationParameters.BackBufferHeight}";
            }

            RenderTarget2D? screenRt = Game1.game1?.screen;
            session.MeasuredRenderTargetSize = screenRt != null && !screenRt.IsDisposed
                ? $"{screenRt.Width}x{screenRt.Height}"
                : session.MeasuredScreenSize;
            session.MeasuredViewportSize = $"{Game1.viewport.Width}x{Game1.viewport.Height}";
        }

        private static void BenchUpdatePrefix(out long __state)
        {
            var s = _activeBenchSession;
            __state = (s != null && s.WarmupTicksRemaining <= 0)
                ? Stopwatch.GetTimestamp()
                : 0L;
        }

        private static void BenchUpdatePostfix(long __state)
        {
            if (__state == 0L)
                return;
            var s = _activeBenchSession;
            if (s == null)
                return;

            long elapsed = Stopwatch.GetTimestamp() - __state;
            if (elapsed >= 0)
            {
                int sid = Context.ScreenId;
                if (!s.PerScreenUpdateTicks.TryGetValue(sid, out var list))
                {
                    list = new List<long>(512);
                    s.PerScreenUpdateTicks[sid] = list;
                }
                list.Add(elapsed);
                s.CurrentFrameUpdateTicks += elapsed;
            }
        }

        private static void BenchDrawPrefix(out long __state)
        {
            var s = _activeBenchSession;
            __state = (s != null && s.WarmupTicksRemaining <= 0)
                ? Stopwatch.GetTimestamp()
                : 0L;
        }

        private static void BenchDrawPostfix(long __state)
        {
            if (__state == 0L)
                return;
            var s = _activeBenchSession;
            if (s == null)
                return;

            long elapsed = Stopwatch.GetTimestamp() - __state;
            if (elapsed >= 0)
            {
                int sid = Context.ScreenId;
                if (!s.PerScreenDrawTicks.TryGetValue(sid, out var list))
                {
                    list = new List<long>(512);
                    s.PerScreenDrawTicks[sid] = list;
                }
                list.Add(elapsed);
            }
        }

        /// <summary>
        /// 统一在 `GameRunner.Draw` 入口与出口测完整一帧渲染耗时（涵盖全部分屏 `_draw` 与 `DrawSplitScreenWindow()` 合成），
        /// 防止 2P/3P/4P 分屏模式下把其余分屏的绘制时间错算进 `presentWaitMs`。
        /// </summary>
        private static void BenchRunnerDrawPrefix(out long __state)
        {
            var s = _activeBenchSession;
            __state = (s != null && s.WarmupTicksRemaining <= 0)
                ? Stopwatch.GetTimestamp()
                : 0L;
        }

        private static void BenchRunnerDrawPostfix(long __state)
        {
            if (__state == 0L)
                return;
            var s = _activeBenchSession;
            if (s == null)
                return;

            if (s.Uncapped)
            {
                // `--uncapped` 模式下强制 GPU 管线完成当前帧光栅化与后处理，使 `drawMs` 反映真实 GPU+CPU 渲染总开销而非仅驱动提交时间
                try { GlFinish(); } catch { }
            }

            long now = Stopwatch.GetTimestamp();
            long drawElapsed = now - __state;
            if (drawElapsed >= 0)
                s.DrawDurationTicks.Add(drawElapsed);

            long frameUpdateTicks = s.CurrentFrameUpdateTicks;
            if (frameUpdateTicks > 0)
                s.UpdateDurationTicks.Add(frameUpdateTicks);

            if (s.LastDrawEndTimestamp > 0)
            {
                long interval = now - s.LastDrawEndTimestamp;
                if (interval > 0)
                {
                    s.FrameIntervalTicks.Add(interval);
                    long presentTicks = Math.Max(0L, interval - Math.Max(0L, drawElapsed) - frameUpdateTicks);
                    s.PresentWaitDurationTicks.Add(presentTicks);
                }
            }
            s.CurrentFrameUpdateTicks = 0L;
            s.LastDrawEndTimestamp = now;
        }

        private void TickBenchSession()
        {
            var session = _activeBenchSession;
            if (session == null || Context.ScreenId != session.TargetScreenId)
                return;

            if (session.TempGodMode && Context.IsWorldReady && Game1.player != null)
            {
                EnforceGodModeTick(Game1.player);
            }

            if (!string.IsNullOrEmpty(session.WalkDir) && Context.IsWorldReady && Game1.input != null && _sInputOverrideButtonMethod != null)
            {
                SButton desired = ResolveWalkButton(session.WalkDir!, session.SampledUpdateTicks);
                if (session.ActiveMoveButton.HasValue && session.ActiveMoveButton.Value != desired)
                {
                    try { _sInputOverrideButtonMethod.Invoke(Game1.input, new object[] { session.ActiveMoveButton.Value, false }); } catch { }
                }
                session.ActiveMoveButton = desired;
                try { _sInputOverrideButtonMethod.Invoke(Game1.input, new object[] { desired, true }); } catch { }
            }

            if (session.WarmupTicksRemaining > 0)
            {
                session.WarmupTicksRemaining--;
                if (session.WarmupTicksRemaining == 0)
                {
                    CaptureBenchViewportMetrics(session);
                    session.StartAllocBytes = GC.GetTotalAllocatedBytes(precise: false);
                    session.StartGen0 = GC.CollectionCount(0);
                    session.StartGen1 = GC.CollectionCount(1);
                    session.StartGen2 = GC.CollectionCount(2);
                    session.StartLockContentions = System.Threading.Monitor.LockContentionCount;
                    var startGcInfo = GC.GetGCMemoryInfo();
                    session.StartLohBytes = startGcInfo.GenerationInfo.Length > 3
                        ? startGcInfo.GenerationInfo[3].SizeAfterBytes
                        : 0L;
                    AppDomain.CurrentDomain.FirstChanceException += OnBenchFirstChanceException;
                    session.CurrentFrameUpdateTicks = 0L;
                    session.LastDrawEndTimestamp = Stopwatch.GetTimestamp();
                    session.WallClock.Restart();
                }
                return;
            }

            session.SampledUpdateTicks++;
            if (session.SampledUpdateTicks >= session.TargetTicks)
            {
                CompleteBenchSession(session);
            }
        }

        private static SButton ResolveWalkButton(string walkDir, int tick)
        {
            return walkDir switch
            {
                "left" => SButton.A,
                "up" => SButton.W,
                "down" => SButton.S,
                "circle" => ((tick / 30) % 4) switch
                {
                    0 => SButton.D,
                    1 => SButton.S,
                    2 => SButton.A,
                    _ => SButton.W
                },
                _ => SButton.D
            };
        }

        private void CompleteBenchSession(PendingBenchSession session)
        {
            _activeBenchSession = null;
            AppDomain.CurrentDomain.FirstChanceException -= OnBenchFirstChanceException;
            session.WallClock.Stop();
            double elapsedSec = Math.Max(0.001, session.WallClock.Elapsed.TotalSeconds);

            try
            {
                session.TempHarmony.UnpatchAll(PendingBenchSession.HarmonyOwnerId);
            }
            catch (Exception ex)
            {
                Monitor.Log($"Bench unpatch warning: {ex.Message}", LogLevel.Trace);
            }

            if (session.ActiveMoveButton.HasValue && Game1.input != null && _sInputOverrideButtonMethod != null)
            {
                try { _sInputOverrideButtonMethod.Invoke(Game1.input, new object[] { session.ActiveMoveButton.Value, false }); } catch { }
                session.ActiveMoveButton = null;
            }

            if (session.TempGodMode && !_godModeScreenIds.Contains(Context.ScreenId) && Game1.player != null)
            {
                Game1.player.temporarilyInvincible = false;
                Game1.player.temporaryInvincibilityTimer = 0;
                Game1.player.currentTemporaryInvincibilityDuration = 0;
                if (session.SavedHealth > 0)
                    Game1.player.health = Math.Min(Game1.player.maxHealth, session.SavedHealth);
                if (session.SavedStamina > 0f)
                    Game1.player.Stamina = Math.Min(Game1.player.MaxStamina, session.SavedStamina);
            }

            CaptureBenchViewportMetrics(session);

            if (session.OrigZoomToRestore.HasValue && Game1.options != null)
            {
                ApplyCameraZoomAndRebuildScreen(session.OrigZoomToRestore.Value);
            }

            double tickToMs = 1000.0 / Stopwatch.Frequency;
            long allocDelta = Math.Max(0L, GC.GetTotalAllocatedBytes(precise: false) - session.StartAllocBytes);
            int gen0 = GC.CollectionCount(0) - session.StartGen0;
            int gen1 = GC.CollectionCount(1) - session.StartGen1;
            int gen2 = GC.CollectionCount(2) - session.StartGen2;
            long lockContentions = Math.Max(0L, System.Threading.Monitor.LockContentionCount - session.StartLockContentions);
            var endGcInfo = GC.GetGCMemoryInfo();
            double heapMb = endGcInfo.HeapSizeBytes / (1024.0 * 1024.0);
            double committedMb = endGcInfo.TotalCommittedBytes / (1024.0 * 1024.0);
            double fragmentedMb = endGcInfo.FragmentedBytes / (1024.0 * 1024.0);
            double gcPauseTimePct = endGcInfo.PauseTimePercentage;
            double gen2Mb = endGcInfo.GenerationInfo.Length > 2 ? endGcInfo.GenerationInfo[2].SizeAfterBytes / (1024.0 * 1024.0) : 0.0;
            long endLohBytes = endGcInfo.GenerationInfo.Length > 3 ? endGcInfo.GenerationInfo[3].SizeAfterBytes : 0L;
            double lohMb = endLohBytes / (1024.0 * 1024.0);
            double lohDeltaMb = (endLohBytes - session.StartLohBytes) / (1024.0 * 1024.0);
            double pohMb = endGcInfo.GenerationInfo.Length > 4 ? endGcInfo.GenerationInfo[4].SizeAfterBytes / (1024.0 * 1024.0) : 0.0;
            long totalExceptions = Interlocked.Read(ref session.FirstChanceExceptionCount);
            double exceptionsPerSec = totalExceptions / elapsedSec;
            var topExceptionsArr = new JArray();
            string? topExceptionType = null;
            if (totalExceptions > 0)
            {
                foreach (var kv in session.ExceptionBuckets.OrderByDescending(k => Interlocked.Read(ref k.Value.Count)).Take(8))
                {
                    long cnt = Interlocked.Read(ref kv.Value.Count);
                    if (cnt <= 0)
                        continue;
                    topExceptionType ??= kv.Key;
                    topExceptionsArr.Add(new JObject
                    {
                        ["type"] = kv.Key,
                        ["count"] = cnt,
                        ["sampleMessage"] = kv.Value.SampleMessage
                    });
                }
            }

            var (avgFrameMs, p95FrameMs, p99FrameMs, maxFrameMs) = ComputeTimingPercentilesMs(session.FrameIntervalTicks, tickToMs);
            var (avgDrawMs, p95DrawMs, p99DrawMs, maxDrawMs) = ComputeTimingPercentilesMs(session.DrawDurationTicks, tickToMs);
            var (avgUpdateMs, p95UpdateMs, p99UpdateMs, maxUpdateMs) = ComputeTimingPercentilesMs(session.UpdateDurationTicks, tickToMs);
            var (_, p95PresentSampleMs, _, _) = ComputeTimingPercentilesMs(session.PresentWaitDurationTicks, tickToMs);

            // MonoGame DesktopGL (OpenGL) 下，`Game1._draw` 只反映 CPU 渲染命令提交耗时；
            // 真正的 GPU 管线冲洗等待与有边框窗口 DWM / VSync 垂直同步分频阻塞（如 165Hz 屏锁 41.25 FPS）全部落在 `GraphicsDevice.Present()` 中！
            double presentWaitMs = Math.Max(0.0, avgFrameMs - avgDrawMs - avgUpdateMs);
            double p95PresentWaitMs = session.PresentWaitDurationTicks.Count > 0
                ? p95PresentSampleMs
                : Math.Max(0.0, p95FrameMs - avgDrawMs - avgUpdateMs);

            int renderedFrames = session.DrawDurationTicks.Count;
            double avgFps = avgFrameMs > 0
                ? 1000.0 / avgFrameMs
                : (renderedFrames > 0 ? renderedFrames / elapsedSec : session.SampledUpdateTicks / elapsedSec);
            double onePctLowFps = p99FrameMs > 0 ? 1000.0 / p99FrameMs : avgFps;
            double allocMbPerSec = (allocDelta / (1024.0 * 1024.0)) / elapsedSec;

            GetDisplayModeAndVsyncSnapshot(
                out string windowMode,
                out bool vsyncEnabled,
                out bool isFixedTimeStep,
                out bool isWindowActive);

            if (session.Uncapped)
            {
                try
                {
                    if (GameRunner.instance != null)
                    {
                        GameRunner.instance.IsFixedTimeStep = session.SavedFixedTimeStep;
                        GameRunner.instance.InactiveSleepTime = session.SavedInactiveSleep;
                    }
                    if (Game1.graphics != null && Game1.graphics.SynchronizeWithVerticalRetrace != session.SavedVsync)
                    {
                        Game1.graphics.SynchronizeWithVerticalRetrace = session.SavedVsync;
                        Game1.graphics.ApplyChanges();
                    }
                }
                catch (Exception ex)
                {
                    Monitor.Log($"Bench restore uncapped settings warning: {ex.Message}", LogLevel.Trace);
                }
            }

            var (gpuRenderer, isIntegratedGpu) = ProbeGpuInfo();

            int hotReloadGen = AppliedHotReloadGeneration;
            string bottleneck = "NONE";
            var warnings = new JArray();

            if (!isWindowActive && avgFps < 55.0)
            {
                warnings.Add("窗口当前未聚焦 (`isWindowActive=false`)，可能触发系统或显卡驱动后台限帧；若需测量前台满血帧率可先执行 `sdv-dev window --show --focus`。");
            }

            if (avgDrawMs >= 12.0)
            {
                bottleneck = "DRAW_BOUND";
                warnings.Add($"CPU 渲染提交耗时偏高 (`drawMs={avgDrawMs:0.00}ms >= 12ms`)，建议执行 `sdv-dev profile` 排查 `Rendered*` 回调与批次切换开销。");
            }
            else if (avgUpdateMs >= 8.0)
            {
                bottleneck = "UPDATE_BOUND";
            }

            if (avgUpdateMs >= 8.0)
            {
                warnings.Add($"主线程逻辑更新耗时偏高 (`updateMs={avgUpdateMs:0.00}ms >= 8ms`)，建议执行 `sdv-dev profile` 排查 `UpdateTicked` 与 Harmony 补丁热点。");
            }

            if (avgFps < 55.0 && (avgDrawMs + avgUpdateMs) < 10.0 && presentWaitMs > 8.0)
            {
                if (bottleneck == "NONE")
                    bottleneck = "PRESENT_OR_VSYNC_STALL";
                warnings.Add(
                    $"帧间隔 (`frameMs={avgFrameMs:0.0}ms`, `{avgFps:0.0} FPS`) 主要阻塞在 `Present()` 等待 (`presentWaitMs={presentWaitMs:0.0}ms`)，而 CPU `drawMs+updateMs` 仅 {(avgDrawMs + avgUpdateMs):0.00}ms：可能是高刷屏有边框窗口触发了 Windows DWM 垂直同步分频锁（建议关闭窗口 VSync：`sdv-dev window --vsync off` 或切无边框 `--mode borderless`），或 GPU 显存带宽饱和。");
            }

            if (allocMbPerSec >= 4.0)
            {
                warnings.Add($"检测到高频托管内存分配 (`allocMbPerSec={allocMbPerSec:0.00} MB/s`, `gcGen0={gen0}`)，建议执行 `sdv-dev profile --mode alloc` 零崩溃定位具体分配类型、调用方模组与调用栈。");
            }

            if (gcPauseTimePct >= 5.0)
            {
                warnings.Add($"GC 停顿时间占比偏高 (`gcPauseTimePct={gcPauseTimePct:0.00}%`)，建议结合 `sdv-dev profile --mode alloc` 查窗口内 STW 停顿明细并削减高频短命/LOH 分配。");
            }

            if (lohDeltaMb >= 2.0)
            {
                warnings.Add($"采样期间大对象堆（LOH）持续增长 (`+{lohDeltaMb:0.00} MB`, 当前 `{lohMb:0.00} MB`)，疑似每帧分配 >=85KB 数组/纹理缓冲区未复用。");
            }

            if (exceptionsPerSec >= 10.0)
            {
                warnings.Add($"检测到高频托管异常抛出 (`exceptions={totalExceptions}`, `{exceptionsPerSec:0.0}/s`, 首要类型 `{topExceptionType ?? "Unknown"}`)，请排查热路径中靠 `try/catch` 吞掉的异常。");
            }

            if (lockContentions >= 50)
            {
                warnings.Add($"检测到显著线程锁竞争 (`lockContentions={lockContentions}`)，请检查主线程与后台线程共享锁粒度。");
            }

            if (hotReloadGen > 0)
            {
                warnings.Add("当前会话包含热重载补丁，改功能/看画面无需重启，但发版前最终性能签收建议冷启动复核。");
            }

            var clrObj = new JObject
            {
                ["heapMb"] = Math.Round(heapMb, 2),
                ["committedMb"] = Math.Round(committedMb, 2),
                ["fragmentedMb"] = Math.Round(fragmentedMb, 2),
                ["gen2Mb"] = Math.Round(gen2Mb, 2),
                ["lohMb"] = Math.Round(lohMb, 2),
                ["lohDeltaMb"] = Math.Round(lohDeltaMb, 2),
                ["pohMb"] = Math.Round(pohMb, 2),
                ["gcPauseTimePct"] = Math.Round(gcPauseTimePct, 2),
                ["lockContentions"] = lockContentions,
                ["exceptions"] = totalExceptions,
                ["exceptionsPerSec"] = Math.Round(exceptionsPerSec, 1),
                ["threadCount"] = ThreadPool.ThreadCount,
                ["threadPoolPending"] = ThreadPool.PendingWorkItemCount
            };
            if (topExceptionsArr.Count > 0)
                clrObj["topExceptions"] = topExceptionsArr;

            var resp = new JObject
            {
                ["ok"] = true,
                ["ticks"] = session.SampledUpdateTicks,
                ["renderedFrames"] = renderedFrames,
                ["durationSeconds"] = Math.Round(elapsedSec, 3),
                ["avgFps"] = Math.Round(avgFps, 1),
                ["onePercentLowFps"] = Math.Round(onePctLowFps, 1),
                ["frameMs"] = Math.Round(avgFrameMs, 2),
                ["p95FrameMs"] = Math.Round(p95FrameMs, 2),
                ["p99FrameMs"] = Math.Round(p99FrameMs, 2),
                ["maxFrameMs"] = Math.Round(maxFrameMs, 2),
                ["drawMs"] = Math.Round(avgDrawMs, 3),
                ["p95DrawMs"] = Math.Round(p95DrawMs, 3),
                ["p99DrawMs"] = Math.Round(p99DrawMs, 3),
                ["maxDrawMs"] = Math.Round(maxDrawMs, 3),
                ["updateMs"] = Math.Round(avgUpdateMs, 3),
                ["p95UpdateMs"] = Math.Round(p95UpdateMs, 3),
                ["p99UpdateMs"] = Math.Round(p99UpdateMs, 3),
                ["maxUpdateMs"] = Math.Round(maxUpdateMs, 3),
                ["presentWaitMs"] = Math.Round(presentWaitMs, 3),
                ["p95PresentWaitMs"] = Math.Round(p95PresentWaitMs, 3),
                ["gcGen0"] = gen0,
                ["gcGen1"] = gen1,
                ["gcGen2"] = gen2,
                ["allocatedMb"] = Math.Round(allocDelta / (1024.0 * 1024.0), 2),
                ["allocMbPerSec"] = Math.Round(allocMbPerSec, 2),
                ["clr"] = clrObj,
                ["windowMode"] = windowMode,
                ["vsyncEnabled"] = vsyncEnabled,
                ["isFixedTimeStep"] = isFixedTimeStep,
                ["uncapped"] = session.Uncapped,
                ["gpuRenderer"] = gpuRenderer,
                ["isIntegratedGpu"] = isIntegratedGpu,
                ["isWindowActive"] = isWindowActive,
                ["hotReloadGeneration"] = hotReloadGen,
                ["bottleneck"] = bottleneck,
                ["warnings"] = warnings,
                ["zoom"] = Math.Round(session.MeasuredZoom, 3),
                ["screenCount"] = GameRunner.instance?.gameInstances?.Count ?? session.ActiveScreenCount,
                ["screenSize"] = session.MeasuredScreenSize,
                ["renderTargetSize"] = session.MeasuredRenderTargetSize,
                ["viewportSize"] = session.MeasuredViewportSize,
                ["walkDir"] = session.WalkDir,
                ["location"] = Game1.currentLocation?.NameOrUniqueName ?? session.LocationBefore
            };

            int curScreenCount = GameRunner.instance?.gameInstances?.Count ?? session.ActiveScreenCount;
            if (curScreenCount > 1 || session.PerScreenDrawTicks.Count > 1)
            {
                var perScreenArr = new JArray();
                var allSids = session.PerScreenDrawTicks.Keys.Union(session.PerScreenUpdateTicks.Keys).OrderBy(x => x).ToList();
                foreach (int sid in allSids)
                {
                    session.PerScreenDrawTicks.TryGetValue(sid, out var dList);
                    session.PerScreenUpdateTicks.TryGetValue(sid, out var uList);
                    var (sAvgD, sP95D, _, _) = ComputeTimingPercentilesMs(dList ?? new List<long>(), tickToMs);
                    var (sAvgU, sP95U, _, _) = ComputeTimingPercentilesMs(uList ?? new List<long>(), tickToMs);
                    perScreenArr.Add(new JObject
                    {
                        ["instanceId"] = sid,
                        ["drawMs"] = Math.Round(sAvgD, 3),
                        ["p95DrawMs"] = Math.Round(sP95D, 3),
                        ["updateMs"] = Math.Round(sAvgU, 3),
                        ["p95UpdateMs"] = Math.Round(sP95U, 3)
                    });
                }
                resp["perScreen"] = perScreenArr;
            }

            if (Context.IsWorldReady && Game1.player != null)
            {
                resp["tileBefore"] = $"{session.TileBefore.X},{session.TileBefore.Y}";
                resp["tileAfter"] = $"{Game1.player.TilePoint.X},{Game1.player.TilePoint.Y}";
            }

            session.Tcs?.TrySetResult(resp);
        }

        private static (double Avg, double P95, double P99, double Max) ComputeTimingPercentilesMs(List<long> rawStopwatchTicks, double tickToMs)
        {
            if (rawStopwatchTicks == null || rawStopwatchTicks.Count == 0)
                return (0, 0, 0, 0);

            var sorted = rawStopwatchTicks.Select(t => t * tickToMs).OrderBy(x => x).ToList();
            double avg = sorted.Average();
            double p95 = sorted[Math.Min(sorted.Count - 1, (int)(sorted.Count * 0.95))];
            double p99 = sorted[Math.Min(sorted.Count - 1, (int)(sorted.Count * 0.99))];
            double max = sorted[sorted.Count - 1];
            return (avg, p95, p99, max);
        }
    }
}
