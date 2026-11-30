using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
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
        public long CurrentFrameUpdateTicks;
        public long LastDrawEndTimestamp;
        public long StartAllocBytes;
        public int StartGen0;
        public int StartGen1;
        public int StartGen2;
        public TaskCompletionSource<JObject>? Tcs { get; set; }
    }

    public sealed partial class ModEntry
    {
        private static volatile PendingBenchSession? _activeBenchSession;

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
            float? zoomReq = req.Value<float?>("zoom");
            bool reqGod = req.Value<bool?>("godmode") ?? !string.IsNullOrEmpty(walkDir);

            var session = new PendingBenchSession
            {
                TargetScreenId = Context.ScreenId,
                TargetTicks = targetTicks,
                WarmupTicksRemaining = zoomReq.HasValue ? 6 : 3,
                WalkDir = string.IsNullOrEmpty(walkDir) ? null : walkDir,
                TempZoom = zoomReq,
                Tcs = tcs
            };

            if (Context.IsWorldReady && Game1.player != null)
            {
                session.TileBefore = Game1.player.TilePoint;
                session.LocationBefore = Game1.currentLocation?.NameOrUniqueName;
                if (reqGod && !_godModeEnabled)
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

            var updPre = new HarmonyMethod(typeof(ModEntry), nameof(BenchUpdatePrefix));
            var updPost = new HarmonyMethod(typeof(ModEntry), nameof(BenchUpdatePostfix));
            var drwPre = new HarmonyMethod(typeof(ModEntry), nameof(BenchDrawPrefix));
            var drwPost = new HarmonyMethod(typeof(ModEntry), nameof(BenchDrawPostfix));

            if (updateMethod != null)
                session.TempHarmony.Patch(updateMethod, prefix: updPre, postfix: updPost);
            if (drawMethod != null)
                session.TempHarmony.Patch(drawMethod, prefix: drwPre, postfix: drwPost);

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
            __state = (s != null && s.WarmupTicksRemaining <= 0 && Context.ScreenId == s.TargetScreenId)
                ? Stopwatch.GetTimestamp()
                : 0L;
        }

        private static void BenchUpdatePostfix(long __state)
        {
            if (__state == 0L)
                return;
            var s = _activeBenchSession;
            if (s == null || Context.ScreenId != s.TargetScreenId)
                return;

            long elapsed = Stopwatch.GetTimestamp() - __state;
            if (elapsed >= 0)
            {
                s.UpdateDurationTicks.Add(elapsed);
                s.CurrentFrameUpdateTicks += elapsed;
            }
        }

        private static void BenchDrawPrefix(out long __state)
        {
            var s = _activeBenchSession;
            __state = (s != null && s.WarmupTicksRemaining <= 0 && Context.ScreenId == s.TargetScreenId)
                ? Stopwatch.GetTimestamp()
                : 0L;
        }

        private static void BenchDrawPostfix(long __state)
        {
            if (__state == 0L)
                return;
            var s = _activeBenchSession;
            if (s == null || Context.ScreenId != s.TargetScreenId)
                return;

            long now = Stopwatch.GetTimestamp();
            long drawElapsed = now - __state;
            if (drawElapsed >= 0)
                s.DrawDurationTicks.Add(drawElapsed);

            if (s.LastDrawEndTimestamp > 0)
            {
                long interval = now - s.LastDrawEndTimestamp;
                if (interval > 0)
                {
                    s.FrameIntervalTicks.Add(interval);
                    long presentTicks = Math.Max(0L, interval - Math.Max(0L, drawElapsed) - s.CurrentFrameUpdateTicks);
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
                "left" or "a" or "west" => SButton.A,
                "up" or "w" or "north" => SButton.W,
                "down" or "s" or "south" => SButton.S,
                "circle" or "loop" => ((tick / 30) % 4) switch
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

            if (session.TempGodMode && !_godModeEnabled && Game1.player != null)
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
                warnings.Add($"CPU 渲染提交耗时偏高 (`drawMs={avgDrawMs:0.2}ms >= 12ms`)，建议执行 `sdv-dev profile` 排查 `Rendered*` 回调与批次切换开销。");
            }
            else if (avgUpdateMs >= 8.0)
            {
                bottleneck = "UPDATE_BOUND";
            }

            if (avgUpdateMs >= 8.0)
            {
                warnings.Add($"主线程逻辑更新耗时偏高 (`updateMs={avgUpdateMs:0.2}ms >= 8ms`)，建议执行 `sdv-dev profile` 排查 `UpdateTicked` 与 Harmony 补丁热点。");
            }

            if (avgFps < 55.0 && (avgDrawMs + avgUpdateMs) < 10.0 && presentWaitMs > 8.0)
            {
                if (bottleneck == "NONE")
                    bottleneck = "PRESENT_OR_VSYNC_STALL";
                warnings.Add(
                    $"帧间隔 (`frameMs={avgFrameMs:0.1}ms`, `{avgFps:0.1} FPS`) 主要阻塞在 `Present()` 等待 (`presentWaitMs={presentWaitMs:0.1}ms`)，而 CPU `drawMs+updateMs` 仅 {(avgDrawMs + avgUpdateMs):0.2}ms：可能是高刷屏有边框窗口触发了 Windows DWM 垂直同步分频锁（建议关闭窗口 VSync：`sdv-dev window --vsync off` 或切无边框 `--mode borderless`），或 GPU 显存带宽饱和。");
            }

            if (allocMbPerSec >= 4.0)
            {
                warnings.Add($"检测到高频托管内存分配 (`allocMbPerSec={allocMbPerSec:0.2} MB/s`, `gcGen0={gen0}`)，建议排查每帧 LINQ、闭包捕获、装箱或临时集合分配。");
            }

            if (hotReloadGen > 0)
            {
                warnings.Add("当前会话包含热重载补丁，改功能/看画面无需重启，但发版前最终性能签收建议冷启动复核。");
            }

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
                ["windowMode"] = windowMode,
                ["vsyncEnabled"] = vsyncEnabled,
                ["isFixedTimeStep"] = isFixedTimeStep,
                ["isWindowActive"] = isWindowActive,
                ["hotReloadGeneration"] = hotReloadGen,
                ["bottleneck"] = bottleneck,
                ["warnings"] = warnings,
                ["zoom"] = Math.Round(session.MeasuredZoom, 3),
                ["screenSize"] = session.MeasuredScreenSize,
                ["renderTargetSize"] = session.MeasuredRenderTargetSize,
                ["viewportSize"] = session.MeasuredViewportSize,
                ["walkDir"] = session.WalkDir,
                ["location"] = Game1.currentLocation?.NameOrUniqueName ?? session.LocationBefore
            };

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
