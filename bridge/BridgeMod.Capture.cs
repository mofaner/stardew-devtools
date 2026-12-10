using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using StardewModdingAPI;
using StardewValley;

namespace SdvDevBridge
{
    internal sealed class TourStopSpec
    {
        public string RawSpec { get; set; } = string.Empty;
        public string Location { get; set; } = string.Empty;
        public int? X { get; set; }
        public int? Y { get; set; }
        public int? TimeOfDay { get; set; }
        public string? Label { get; set; }
    }

    /// <summary>
    /// 多帧截图异步状态机任务（驱动 `--ab-compare` 光影开关同帧位左右对比图、`--burst` / `--pan` 动态四宫格拼图 与 `--tour` 多站巡检总览图）。
    /// </summary>
    internal sealed class PendingMultiFrameCapture
    {
        public int TargetScreenId { get; set; }
        public string Mode { get; set; } = "burst"; // "ab_compare" | "burst" | "single_zoom" | "tour"
        public string OutputPath { get; set; } = string.Empty;
        public TaskCompletionSource<JObject>? Tcs { get; set; }

        // 通用帧采集控制
        public int TargetFrames { get; set; } = 4;
        public int IntervalTicks { get; set; } = 15;
        public int TicksUntilNextCapture { get; set; }
        public bool ReadyForRenderCapture { get; set; }
        public int TotalElapsedTicks { get; set; }
        public List<(int Width, int Height, Color[] Pixels, string Badge)> CapturedFrames { get; } =
            new List<(int, int, Color[], string)>();

        // 镜头平移测试（`--pan dx,dy`）状态保存与还原
        public int PanDxPerTick { get; set; }
        public int PanDyPerTick { get; set; }
        public bool SavedViewportState { get; set; }
        public bool OrigViewportFreeze { get; set; }
        public int OrigViewportX { get; set; }
        public int OrigViewportY { get; set; }

        // 临时镜头缩放保存与还原（供 `screenshot --zoom <val>` 拍完自动恢复原视野）
        public float? TempZoom { get; set; }
        public float? OrigZoomToRestore { get; set; }

        // A/B 对比（`--ab-compare <ModId>`）状态保存与还原
        public string TargetModId { get; set; } = string.Empty;
        public string ToggleMechanism { get; set; } = string.Empty; // "config_bool" | "display_events"
        public string ToggleLabel { get; set; } = string.Empty;
        public object? ConfigInstance { get; set; }
        public MemberInfo? BoolMember { get; set; }
        public bool OrigBoolValue { get; set; }
        public List<(IList HandlerList, object Entry, int OriginalIndex)> TemporarilyRemovedHandlers { get; } =
            new List<(IList, object, int)>();

        // 多场景自动巡检（`--tour`）状态机与无敌保护还原
        public List<TourStopSpec> TourStops { get; } = new List<TourStopSpec>();
        public JArray TourResults { get; } = new JArray();
        public int CurrentTourIndex { get; set; }
        public bool TourWarpIssued { get; set; }
        public int TourPostWarpTicks { get; set; }
        public int TourEventCleans { get; set; }
        public int? DefaultTourTime { get; set; }
        public bool TempGodMode { get; set; }
        public int SavedHealth { get; set; }
        public float SavedStamina { get; set; }
        public int SavedTimeOfDay { get; set; }
    }

    /// <summary>
    /// 整窗分屏合图抓拍任务（`sdv-dev screenshot --screen all --out <png>`）：
    /// 挂在 `GameRunner.Draw(GameTime)` 末尾（即全部分屏执行完 `DrawSplitScreenWindow()` 后、`Present()` 之前），
    /// 直接抓取真实合成到主 BackBuffer 的完整 2P/3P/4P 分屏画面。
    /// </summary>
    internal sealed class PendingCompositeScreenCapture
    {
        public string OutputPath { get; }
        public long QueuedTick { get; }
        public bool ReadyForDrawCapture { get; set; }
        public TaskCompletionSource<JObject> Tcs { get; }

        public PendingCompositeScreenCapture(string outputPath, long queuedTick, TaskCompletionSource<JObject> tcs)
        {
            OutputPath = Path.GetFullPath(outputPath);
            QueuedTick = queuedTick;
            Tcs = tcs;
        }
    }

    public sealed partial class ModEntry
    {
        private static volatile PendingCompositeScreenCapture? _activeCompositeCapture;
        private static bool _compositeCaptureHarmonyPatched;
        private static Harmony? _compositeCaptureHarmony;

        private void EnqueueCompositeSplitScreenCapture(string outPath, TaskCompletionSource<JObject> tcs)
        {
            if (_activeCompositeCapture != null)
            {
                tcs.TrySetResult(new JObject { ["ok"] = false, ["error"] = "Another composite split-screen capture is already in progress." });
                return;
            }

            EnsureCompositeCaptureHook();
            _activeCompositeCapture = new PendingCompositeScreenCapture(outPath, _tickCounter, tcs);
        }

        private static void EnsureCompositeCaptureHook()
        {
            if (_compositeCaptureHarmonyPatched)
                return;
            _compositeCaptureHarmonyPatched = true;

            try
            {
                MethodInfo? drawMethod = typeof(GameRunner).GetMethod(
                    "Draw",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                    null,
                    new[] { typeof(GameTime) },
                    null);
                if (drawMethod != null)
                {
                    _compositeCaptureHarmony = new Harmony("SdvDevBridge.CompositeCapture");
                    _compositeCaptureHarmony.Patch(
                        drawMethod,
                        postfix: new HarmonyMethod(typeof(ModEntry), nameof(GameRunnerDrawCompositeCapturePostfix)));
                }
            }
            catch { }
        }

        private void TickCompositeSplitScreenCapture()
        {
            var cap = _activeCompositeCapture;
            if (cap == null)
                return;

            long waited = _tickCounter - cap.QueuedTick;
            bool midTransition = Game1.isWarping || Game1.locationRequest != null ||
                (Game1.fadeToBlack && Game1.fadeToBlackAlpha > 0.05f && !Game1.killScreen);
            if (!midTransition || waited >= 35)
            {
                cap.ReadyForDrawCapture = true;
            }
            if (waited > 55 && _activeCompositeCapture == cap)
            {
                _activeCompositeCapture = null;
                cap.Tcs.TrySetResult(CaptureCompositeBackBufferImmediate(cap.OutputPath));
            }
        }

        private static void GameRunnerDrawCompositeCapturePostfix()
        {
            var cap = _activeCompositeCapture;
            if (cap == null || !cap.ReadyForDrawCapture)
                return;

            _activeCompositeCapture = null;
            cap.Tcs.TrySetResult(CaptureCompositeBackBufferImmediate(cap.OutputPath));
        }

        private static JObject CaptureCompositeBackBufferImmediate(string outPath)
        {
            try
            {
                string fullOut = Path.GetFullPath(outPath);
                string? parent = Path.GetDirectoryName(fullOut);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);

                GraphicsDevice gd = Game1.graphics.GraphicsDevice;
                int w = gd.PresentationParameters.BackBufferWidth;
                int h = gd.PresentationParameters.BackBufferHeight;
                Color[] pixels = new Color[w * h];
                gd.GetBackBufferData(pixels);
                for (int i = 0; i < pixels.Length; i++)
                    pixels[i].A = 255;

                using (var tex = new Texture2D(gd, w, h, mipmap: false, SurfaceFormat.Color))
                {
                    tex.SetData(pixels);
                    using var fs = new FileStream(fullOut, FileMode.Create, FileAccess.Write, FileShare.Read);
                    tex.SaveAsPng(fs, w, h);
                }

                var screensArr = new JArray();
                var runner = GameRunner.instance;
                if (runner?.gameInstances != null)
                {
                    for (int i = 0; i < runner.gameInstances.Count; i++)
                    {
                        var inst = runner.gameInstances[i];
                        var rw = inst.localMultiplayerWindow;
                        screensArr.Add(new JObject
                        {
                            ["screenIndex"] = i,
                            ["instanceId"] = inst.instanceId,
                            ["bounds"] = new JObject
                            {
                                ["x"] = rw.X,
                                ["y"] = rw.Y,
                                ["w"] = rw.Width,
                                ["h"] = rw.Height
                            }
                        });
                    }
                }

                var res = new JObject
                {
                    ["ok"] = true,
                    ["mode"] = "screen",
                    ["screen"] = "all",
                    ["screenCount"] = runner?.gameInstances?.Count ?? 1,
                    ["outputPng"] = fullOut,
                    ["width"] = w,
                    ["height"] = h,
                    ["source"] = "CompositeBackBuffer",
                    ["screens"] = screensArr
                };
                AttachScreenshotDiagnostics(res, pixels);
                return res;
            }
            catch (Exception ex)
            {
                return new JObject
                {
                    ["ok"] = false,
                    ["error"] = $"Composite split-screen capture failed: {ex.Message}"
                };
            }
        }

        #region 2. 一键 A/B 光影对比截图 (`--ab-compare`) 与动态时序连拍四宫格 (`--burst` / `--pan`)

        /// <summary>
        /// 启动多帧视觉验收采集任务：
        ///
        /// 【当初为什么要写这两个功能】：
        /// 1. `--ab-compare <ModId>`：做光影/滤镜/水面着色器验收时，靠分别手动改配置截两张图不仅慢，而且时间流逝、云影飘动、
        ///    NPC 走动会导致两张图画面对不上。本功能在同一游戏时刻自动将模组设为关闭截左图、设为开启跑 2 ticks 截右图、
        ///    随后无痕恢复原状态并拼成左右对比 PNG（优先切换模组布尔开关以兼容 Harmony 补丁，无开关模组自动回退临时摘除 Display 委托）。
        /// 2. `--burst` / `--pan`：静态单帧截图看不出“水面波纹不随时间流动”、“粒子卡死”或“移动镜头时离屏 RenderTarget 未清空留残影”。
        ///    按确定性游戏 Tick 间隔（默认每 15 ticks）连续抓取多帧（可选同步平滑平移镜头）并合成带帧标/Tick 角标的 2×2 四宫格，
        ///    让多模态 AI 读一张 PNG 就能直接审出动态节奏与拖影问题。
        /// </summary>
        private JObject? StartMultiFrameCapture(JObject req, TaskCompletionSource<JObject>? tcs)
        {
            if (_activeMultiFrameCapture != null)
                return new JObject { ["ok"] = false, ["error"] = "Another multi-frame screenshot capture is already in progress." };

            string? outPath = req.Value<string>("outPath");
            if (string.IsNullOrWhiteSpace(outPath))
                return new JObject { ["ok"] = false, ["error"] = "Missing `outPath` for screenshot." };

            string capMode = req.Value<string>("captureMode")?.ToLowerInvariant() ?? "burst";
            var job = new PendingMultiFrameCapture
            {
                TargetScreenId = Context.ScreenId,
                Mode = capMode,
                OutputPath = Path.GetFullPath(outPath!),
                Tcs = tcs
            };

            float? reqZoom = req.Value<float?>("zoom");
            if (reqZoom.HasValue && reqZoom.Value > 0.05f && Game1.options != null)
            {
                job.OrigZoomToRestore = Game1.options.desiredBaseZoomLevel;
                job.TempZoom = reqZoom.Value;
                ApplyCameraZoomAndRebuildScreen(reqZoom.Value);
            }

            if (capMode == "single_zoom")
            {
                // 切换完 zoom 重建 Game1.screen 后必须至少跑过 1 帧完整 Draw，才能抓到新视野下的无接缝画面！
                job.TargetFrames = 1;
                job.IntervalTicks = 1;
                job.TicksUntilNextCapture = 1;
                _activeMultiFrameCapture = job;
                return tcs != null ? null : new JObject { ["ok"] = true, ["started"] = "single_zoom" };
            }
            else if (capMode == "ab_compare")
            {
                string? rawTarget = req.Value<string>("abMod");
                if (string.IsNullOrWhiteSpace(rawTarget))
                    return new JObject { ["ok"] = false, ["error"] = "Missing target mod ID for `--ab-compare <ModId[:BoolProp]>`." };

                string modId = rawTarget!;
                string? explicitToggleProp = null;
                int colon = modId.IndexOf(':');
                if (colon > 0 && colon < modId.Length - 1)
                {
                    explicitToggleProp = modId.Substring(colon + 1);
                    modId = modId.Substring(0, colon);
                }

                if (!SetupAbCompareToggle(job, modId, explicitToggleProp, out string? setupErr))
                    return new JObject { ["ok"] = false, ["error"] = setupErr };

                // 第一阶段：先切到 OFF（原版对照态），等待 2 ticks 让渲染缓存刷新后截取左图
                SetAbModActiveState(job, active: false);
                job.TargetFrames = 2;
                job.IntervalTicks = 2;
                job.TicksUntilNextCapture = 2;
                _activeMultiFrameCapture = job;
                return tcs != null ? null : new JObject { ["ok"] = true, ["started"] = "ab_compare" };
            }
            else if (capMode == "tour")
            {
                if (!Context.IsWorldReady || Game1.player == null)
                    return new JObject { ["ok"] = false, ["error"] = "`screenshot --tour` requires `inWorld=true`." };

                if (req["tourStops"] is not JArray stopsArr || stopsArr.Count == 0)
                    return new JObject { ["ok"] = false, ["error"] = "No tour stops specified for `screenshot --tour`." };

                foreach (var item in stopsArr.OfType<JObject>())
                {
                    string? locName = item.Value<string>("location")?.Trim();
                    if (string.IsNullOrWhiteSpace(locName))
                        continue;
                    job.TourStops.Add(new TourStopSpec
                    {
                        RawSpec = item.Value<string>("raw") ?? locName!,
                        Location = locName!,
                        X = item.Value<int?>("x"),
                        Y = item.Value<int?>("y"),
                        TimeOfDay = item.Value<int?>("time"),
                        Label = item.Value<string>("label")
                    });
                }

                if (job.TourStops.Count == 0)
                    return new JObject { ["ok"] = false, ["error"] = "No valid locations parsed for `screenshot --tour`." };

                job.TargetFrames = job.TourStops.Count;
                job.IntervalTicks = Math.Clamp(req.Value<int?>("settleTicks") ?? 4, 2, 60);
                job.DefaultTourTime = req.Value<int?>("time");
                job.TempGodMode = true;
                job.SavedHealth = Game1.player.health;
                job.SavedStamina = Game1.player.Stamina;
                job.SavedTimeOfDay = Game1.timeOfDay;
                EnforceGodModeTick(Game1.player);

                _activeMultiFrameCapture = job;
                return tcs != null ? null : new JObject { ["ok"] = true, ["started"] = "tour", ["stopCount"] = job.TourStops.Count };
            }
            else
            {
                int frames = Math.Clamp(req.Value<int?>("burstFrames") ?? 4, 2, 9);
                int intervalTicks = Math.Clamp(req.Value<int?>("intervalTicks") ?? 15, 1, 300);
                int panDx = req.Value<int?>("panDx") ?? 0;
                int panDy = req.Value<int?>("panDy") ?? 0;

                job.TargetFrames = frames;
                job.IntervalTicks = intervalTicks;
                job.PanDxPerTick = panDx;
                job.PanDyPerTick = panDy;
                job.TicksUntilNextCapture = 0; // 第 1 帧立即在当前帧截取 (t=+0t)
                job.ReadyForRenderCapture = true;

                if ((panDx != 0 || panDy != 0) && Context.IsWorldReady)
                {
                    job.SavedViewportState = true;
                    job.OrigViewportFreeze = Game1.viewportFreeze;
                    job.OrigViewportX = Game1.viewport.X;
                    job.OrigViewportY = Game1.viewport.Y;
                    Game1.viewportFreeze = true;
                }

                _activeMultiFrameCapture = job;
                return tcs != null ? null : new JObject { ["ok"] = true, ["started"] = "burst" };
            }
        }

        private void TickMultiFrameCapture()
        {
            var job = _activeMultiFrameCapture;
            if (job == null)
                return;

            job.TotalElapsedTicks++;

            if (job.Mode == "tour")
            {
                TickTourCaptureStep(job);
                return;
            }

            // 超时兜底（例如窗口意外最小化未触发 Display.Rendered 时直接走即时缓冲抓取）
            if (job.TotalElapsedTicks > job.TargetFrames * (job.IntervalTicks + 40) + 120)
            {
                CaptureMultiFrameStepOnRendered();
                return;
            }

            if (job.ReadyForRenderCapture)
                return;

            // 镜头平移测试模式下，每 Tick 按设定像素步进移动 Game1.viewport 以检测动态残影与视差偏移
            if (job.Mode == "burst" && (job.PanDxPerTick != 0 || job.PanDyPerTick != 0) && Context.IsWorldReady && Game1.currentLocation?.Map != null)
            {
                int maxW = Math.Max(0, Game1.currentLocation.Map.DisplayWidth - Game1.viewport.Width);
                int maxH = Math.Max(0, Game1.currentLocation.Map.DisplayHeight - Game1.viewport.Height);
                Game1.viewport.X = Math.Clamp(Game1.viewport.X + job.PanDxPerTick, 0, maxW);
                Game1.viewport.Y = Math.Clamp(Game1.viewport.Y + job.PanDyPerTick, 0, maxH);
            }

            if (job.TicksUntilNextCapture > 0)
                job.TicksUntilNextCapture--;

            if (job.TicksUntilNextCapture <= 0)
                job.ReadyForRenderCapture = true;
        }

        private void CaptureMultiFrameStepOnRendered()
        {
            var job = _activeMultiFrameCapture;
            if (job == null)
                return;

            job.ReadyForRenderCapture = false;

            try
            {
                if (!TryGrabCurrentScreenPixels(out int w, out int h, out Color[] pixels, out string? grabErr))
                {
                    FinishAndCleanupMultiFrameJob(job, new JObject { ["ok"] = false, ["error"] = grabErr ?? "Failed to read screen pixels." });
                    return;
                }

                if (job.Mode == "single_zoom")
                {
                    bool includeUi = false;
                    JObject singleRes = CaptureScreenBufferImmediate(job.OutputPath, includeUi);
                    singleRes["zoom"] = Math.Round(Game1.options.zoomLevel, 3);
                    FinishAndCleanupMultiFrameJob(job, singleRes);
                    return;
                }
                else if (job.Mode == "ab_compare")
                {
                    if (job.CapturedFrames.Count == 0)
                    {
                        job.CapturedFrames.Add((w, h, pixels, $"OFF | VANILLA ({job.ToggleLabel}=false)"));
                        // 切换到 ON（开启目标模组效果），跑 2 ticks 后抓右图
                        SetAbModActiveState(job, active: true);
                        job.TicksUntilNextCapture = 2;
                        return;
                    }
                    else
                    {
                        job.CapturedFrames.Add((w, h, pixels, $"ON | {job.TargetModId} ({job.ToggleLabel}=true)"));
                        RestoreAbModOriginalState(job);
                        JObject resp = SaveStitchedMultiFramePng(job);
                        FinishAndCleanupMultiFrameJob(job, resp);
                        return;
                    }
                }
                else if (job.Mode == "tour")
                {
                    var stop = job.TourStops[job.CurrentTourIndex];
                    string actualLoc = Game1.currentLocation?.NameOrUniqueName ?? stop.Location;
                    int tx = Game1.player?.TilePoint.X ?? (stop.X ?? 0);
                    int ty = Game1.player?.TilePoint.Y ?? (stop.Y ?? 0);
                    bool redirected = !string.Equals(actualLoc, stop.Location, StringComparison.OrdinalIgnoreCase);
                    var (meanLum, isBlack) = ComputeFrameLuminanceStats(pixels);

                    string statusTag = isBlack ? " [BLACK]" : (redirected ? $" [->{actualLoc}]" : string.Empty);
                    string badge = $"#{job.CurrentTourIndex + 1} {(stop.Label ?? actualLoc)} ({tx},{ty}) {Game1.timeOfDay:D4}{statusTag}";
                    job.CapturedFrames.Add((w, h, pixels, badge));
                    job.TourResults.Add(new JObject
                    {
                        ["index"] = job.CurrentTourIndex + 1,
                        ["requestedLocation"] = stop.Location,
                        ["location"] = actualLoc,
                        ["tile"] = $"{tx},{ty}",
                        ["timeOfDay"] = Game1.timeOfDay,
                        ["redirected"] = redirected,
                        ["meanLuminance"] = meanLum,
                        ["isBlackFrame"] = isBlack
                    });

                    job.CurrentTourIndex++;
                    job.TourWarpIssued = false;
                    job.TourPostWarpTicks = 0;
                    job.TourEventCleans = 0;

                    if (job.CurrentTourIndex >= job.TourStops.Count)
                    {
                        JObject resp = SaveStitchedMultiFramePng(job);
                        FinishAndCleanupMultiFrameJob(job, resp);
                    }
                    return;
                }
                else
                {
                    int idx = job.CapturedFrames.Count + 1;
                    int relTicks = (idx - 1) * job.IntervalTicks;
                    string vpTag = (job.PanDxPerTick != 0 || job.PanDyPerTick != 0)
                        ? $" vp=({Game1.viewport.X},{Game1.viewport.Y})"
                        : string.Empty;
                    job.CapturedFrames.Add((w, h, pixels, $"F{idx}/{job.TargetFrames} +{relTicks}t{vpTag}"));

                    if (job.CapturedFrames.Count >= job.TargetFrames)
                    {
                        JObject resp = SaveStitchedMultiFramePng(job);
                        FinishAndCleanupMultiFrameJob(job, resp);
                        return;
                    }

                    job.TicksUntilNextCapture = job.IntervalTicks;
                }
            }
            catch (Exception ex)
            {
                FinishAndCleanupMultiFrameJob(job, new JObject { ["ok"] = false, ["error"] = $"Multi-frame capture failed: {ex.Message}" });
            }
        }

        private bool _reapplyBackgroundAfterZoomRestore;

        private void FinishAndCleanupMultiFrameJob(PendingMultiFrameCapture job, JObject result)
        {
            _activeMultiFrameCapture = null;

            if (job.Mode == "ab_compare")
            {
                try { RestoreAbModOriginalState(job); } catch { }
            }

            if (job.TempGodMode && !_godModeScreenIds.Contains(Context.ScreenId) && Game1.player != null)
            {
                Game1.player.temporarilyInvincible = false;
                Game1.player.temporaryInvincibilityTimer = 0;
                Game1.player.currentTemporaryInvincibilityDuration = 0;
                if (job.SavedHealth > 0)
                    Game1.player.health = Math.Min(Game1.player.maxHealth, job.SavedHealth);
                if (job.SavedStamina > 0f)
                    Game1.player.Stamina = Math.Min(Game1.player.MaxStamina, job.SavedStamina);
            }

            if (job.SavedViewportState)
            {
                Game1.viewportFreeze = job.OrigViewportFreeze;
                Game1.viewport.X = job.OrigViewportX;
                Game1.viewport.Y = job.OrigViewportY;
            }

            if (job.OrigZoomToRestore.HasValue && Game1.options != null)
            {
                // 【关键时序防崩点】：
                // FinishAndCleanupMultiFrameJob 在 Display.Rendered 回调中触发，此时 Game1.Draw 尚未执行末尾的
                // `renderScreenBuffer(target_screen)`！若在此处直接调 SetWindowSize 重建并释放旧 `@Game1.screen`，
                // 当帧末尾就会抛 `ObjectDisposedException: Can't draw texture '@Game1.screen' because it's disposed`。
                // 因此这里只写回 `desiredBaseZoomLevel`，交由下一帧 `Game1._update` 开头原生安全触发 `refreshWindowSettings()`！
                float origZoom = Math.Clamp(job.OrigZoomToRestore.Value, 0.35f, 3.0f);
                Game1.options.desiredBaseZoomLevel = origZoom;
                Game1.options.localCoopBaseZoomLevel = origZoom;
                Game1.forceSnapOnNextViewportUpdate = true;
                if (_hiddenBackgroundWindow)
                    _reapplyBackgroundAfterZoomRestore = true;
            }

            job.Tcs?.TrySetResult(result);
        }

        /// <summary>
        /// 在 `UpdateTicked` 安全阶段规范调整游戏镜头缩放系数 (`0.35..3.0`)，并调用 `Game1.SetWindowSize` 同步重建 `@Game1.screen` 离屏缓冲与 `viewport`。
        ///
        /// 【当初为什么要封装这个方法】：
        /// 星露谷 1.6 的世界渲染先画到 `@Game1.screen` (`RenderTarget2D`，尺寸 = 窗口宽高 / `zoomLevel`)，再放大贴回主屏。
        /// 如果只改 `desiredBaseZoomLevel = 0.80f` 而不调 `SetWindowSize`（或没同步 `baseZoomLevel`），`viewport` 变大了但 `Game1.screen` 还停在 `1280x720`，
        /// 就会在画面右侧 `uv.x > 0.80` 处撕裂出一条假黑边/重复纹理接缝，误导着色器开发者以为是 Shader 算错了 UV！
        /// </summary>
        /// <summary>
        /// 获取主窗口真实客户区/BackBuffer 尺寸（严禁在分屏下把单屏裁切后的 `localMultiplayerWindow` 当整窗尺寸传入 `SetWindowSize`）。
        /// </summary>
        internal static (int Width, int Height) GetMainWindowBackBufferSize()
        {
            int winW = Game1.graphics?.PreferredBackBufferWidth ?? 0;
            int winH = Game1.graphics?.PreferredBackBufferHeight ?? 0;
            if (winW <= 0 || winH <= 0)
            {
                var gd = Game1.graphics?.GraphicsDevice;
                if (gd != null)
                {
                    winW = gd.PresentationParameters.BackBufferWidth;
                    winH = gd.PresentationParameters.BackBufferHeight;
                }
            }
            return (Math.Max(1280, winW), Math.Max(720, winH));
        }

        private void ApplyCameraZoomAndRebuildScreen(float requestedZoom)
        {
            if (Game1.options == null || Game1.game1 == null)
                return;

            float clamped = Math.Clamp(requestedZoom, 0.35f, 3.0f);
            // 必须同时更新 desiredBaseZoomLevel 与 baseZoomLevel：
            // 1) SetWindowSize 内部读取 options.zoomLevel (= baseZoomLevel * zoomModifier) 来分配新 @Game1.screen；
            // 2) 两者对齐后，下一帧 Game1._update 不会再重复触发第二次 refreshWindowSettings()。
            Game1.options.desiredBaseZoomLevel = clamped;
            Game1.options.localCoopBaseZoomLevel = clamped;
            Game1.options.baseZoomLevel = clamped;

            var (winW, winH) = GetMainWindowBackBufferSize();

            // SetWindowSize 内部会自动按整窗宽高切分每个分屏的 localMultiplayerWindow 并按新 options.zoomLevel 重建 @Game1.screen、@Game1.uiScreen；
            // 分屏模式下必须对全部实例执行 SetWindowSize（并保持当前实例上下文），防止其它分屏的 RenderTarget 失配。
            var runner = GameRunner.instance;
            if (runner?.gameInstances != null && runner.gameInstances.Count > 1)
            {
                Game1 cur = Game1.game1;
                GameRunner.SaveInstance(cur);
                try
                {
                    foreach (var inst in runner.gameInstances)
                    {
                        GameRunner.LoadInstance(inst);
                        inst.SetWindowSize(winW, winH);
                        GameRunner.SaveInstance(inst);
                    }
                }
                finally
                {
                    GameRunner.LoadInstance(cur);
                }
            }
            else
            {
                Game1.game1.SetWindowSize(winW, winH);
            }

            if (_hiddenBackgroundWindow)
            {
                // SetWindowSize 内部的 graphics.ApplyChanges() 会让 SDL 把窗口移回桌面可见坐标，后台沙盒模式下立即重新钉回屏幕外
                ApplyBackgroundWindowModeIfRequested();
            }

            Game1.forceSnapOnNextViewportUpdate = true;
            if (Context.IsWorldReady && Game1.currentLocation != null)
            {
                Game1.panScreen(0, 0);
            }
        }

        private static void CopyAllWritableConfigMembers(object src, object dst)
        {
            Type t = src.GetType();
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0)
                {
                    try { p.SetValue(dst, p.GetValue(src)); } catch { }
                }
            }
            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!f.IsStatic && !f.IsInitOnly)
                {
                    try { f.SetValue(dst, f.GetValue(src)); } catch { }
                }
            }
        }

        private static bool TryGrabCurrentScreenPixels(out int width, out int height, out Color[] pixels, out string? error)
        {
            width = 0;
            height = 0;
            pixels = Array.Empty<Color>();
            error = null;

            GraphicsDevice gd = Game1.graphics.GraphicsDevice;
            RenderTarget2D? worldTarget = Game1.game1?.screen;
            RenderTarget2D? uiTarget = Game1.game1?.uiScreen;

            if (worldTarget != null && !worldTarget.IsDisposed)
            {
                if (uiTarget != null && !uiTarget.IsDisposed)
                {
                    width = uiTarget.Width;
                    height = uiTarget.Height;
                    using var compRt = new RenderTarget2D(gd, width, height, false, SurfaceFormat.Color, DepthFormat.None);
                    RenderTargetBinding[] prev = gd.GetRenderTargets();
                    try
                    {
                        gd.SetRenderTarget(compRt);
                        gd.Clear(Color.Black);
                        using var sb = new SpriteBatch(gd);
                        sb.Begin(SpriteSortMode.Immediate, BlendState.AlphaBlend, SamplerState.PointClamp);
                        sb.Draw(worldTarget, new Rectangle(0, 0, width, height), Color.White);
                        sb.Draw(uiTarget, new Rectangle(0, 0, width, height), Color.White);
                        sb.End();
                    }
                    finally
                    {
                        gd.SetRenderTargets(prev);
                    }

                    pixels = new Color[width * height];
                    compRt.GetData(pixels);
                    for (int i = 0; i < pixels.Length; i++) pixels[i].A = 255;
                    return true;
                }

                width = worldTarget.Width;
                height = worldTarget.Height;
                pixels = new Color[width * height];
                worldTarget.GetData(pixels);
                for (int i = 0; i < pixels.Length; i++) pixels[i].A = 255;
                return true;
            }

            width = gd.PresentationParameters.BackBufferWidth;
            height = gd.PresentationParameters.BackBufferHeight;
            pixels = new Color[width * height];
            gd.GetBackBufferData(pixels);
            for (int i = 0; i < pixels.Length; i++) pixels[i].A = 255;
            return true;
        }

        private void TickTourCaptureStep(PendingMultiFrameCapture job)
        {
            if (job.ReadyForRenderCapture)
            {
                // 若最小化导致超 45 ticks 未走 Display.Rendered，直接主动采集当前帧防止挂起
                if (job.TourPostWarpTicks > job.IntervalTicks + 45)
                {
                    CaptureMultiFrameStepOnRendered();
                }
                else
                {
                    job.TourPostWarpTicks++;
                }
                return;
            }

            while (job.CurrentTourIndex < job.TourStops.Count)
            {
                var stop = job.TourStops[job.CurrentTourIndex];
                if (!job.TourWarpIssued)
                {
                    GameLocation? dstLoc = FindLocationFlexible(stop.Location);
                    if (dstLoc == null)
                    {
                        job.TourResults.Add(new JObject
                        {
                            ["index"] = job.CurrentTourIndex + 1,
                            ["requestedLocation"] = stop.Location,
                            ["ok"] = false,
                            ["error"] = $"Location `{stop.Location}` not found in `Game1.locations`."
                        });
                        job.CurrentTourIndex++;
                        continue;
                    }

                    int tx, ty;
                    if (stop.X.HasValue && stop.Y.HasValue)
                    {
                        tx = stop.X.Value;
                        ty = stop.Y.Value;
                    }
                    else
                    {
                        Point safe = FindSafeLandingTile(dstLoc);
                        tx = safe.X;
                        ty = safe.Y;
                        stop.X = tx;
                        stop.Y = ty;
                    }

                    int targetTime = stop.TimeOfDay ?? job.DefaultTourTime ?? Game1.timeOfDay;
                    if (targetTime != Game1.timeOfDay)
                    {
                        Game1.timeOfDay = targetTime;
                        Game1.performTenMinuteClockUpdate();
                    }

                    var dummyIds = new List<string>();
                    if (Game1.eventUp || Game1.CurrentEvent != null || Game1.currentLocation?.currentEvent != null)
                        AbortCurrentEventForWarp(dstLoc, tx, ty, 2, dummyIds);

                    ClearResidualLocksBeforeWarp();
                    Game1.warpFarmer(dstLoc.NameOrUniqueName, tx, ty, 2);
                    if (Game1.isWarping || Game1.locationRequest != null)
                        FastForwardWarpFade();

                    job.TourWarpIssued = true;
                    job.TourPostWarpTicks = 0;
                    job.TourEventCleans = 0;
                    return;
                }

                if ((Game1.isWarping || Game1.locationRequest != null) && job.TourPostWarpTicks < 90)
                {
                    FastForwardWarpFade();
                    job.TourPostWarpTicks++;
                    return;
                }

                // 自动清掉进图触发的任何过场剧情锁
                Event? evt = Game1.CurrentEvent ?? Game1.currentLocation?.currentEvent;
                if ((evt != null || Game1.eventUp) && job.TourEventCleans < 4)
                {
                    GameLocation? dstLoc = FindLocationFlexible(stop.Location) ?? Game1.currentLocation;
                    AbortCurrentEventForWarp(dstLoc, stop.X ?? 10, stop.Y ?? 10, 2, new List<string>());
                    job.TourEventCleans++;
                    if (Game1.isWarping || Game1.locationRequest != null)
                        FastForwardWarpFade();
                    return;
                }

                if (job.TourPostWarpTicks == 0 && Game1.player != null)
                {
                    GameLocation? expectedLoc = FindLocationFlexible(stop.Location);
                    if (expectedLoc != null && Game1.currentLocation == expectedLoc && stop.X.HasValue && stop.Y.HasValue)
                    {
                        Game1.player.setTileLocation(new Vector2(stop.X.Value, stop.Y.Value));
                    }
                    Game1.globalFade = false;
                    Game1.nonWarpFade = false;
                    Game1.fadeToBlack = false;
                    Game1.fadeToBlackAlpha = 0f;
                    Game1.fadeIn = false;
                    Game1.displayHUD = true;
                    Game1.viewportFreeze = false;
                    Game1.UpdateViewPort(true, Game1.player.StandingPixel);
                }

                job.TourPostWarpTicks++;
                if (job.TourPostWarpTicks >= job.IntervalTicks)
                {
                    job.ReadyForRenderCapture = true;
                }
                return;
            }

            // 全部站点均未找到有效地图时的安全兜底
            if (job.CapturedFrames.Count == 0)
            {
                FinishAndCleanupMultiFrameJob(job, new JObject
                {
                    ["ok"] = false,
                    ["mode"] = "tour",
                    ["error"] = "None of the requested `--tour` locations existed in `Game1.locations`.",
                    ["stops"] = job.TourResults
                });
            }
            else
            {
                JObject resp = SaveStitchedMultiFramePng(job);
                FinishAndCleanupMultiFrameJob(job, resp);
            }
        }

        private JObject SaveStitchedMultiFramePng(PendingMultiFrameCapture job)
        {
            int count = job.CapturedFrames.Count;
            int rawCellW = job.CapturedFrames[0].Width;
            int rawCellH = job.CapturedFrames[0].Height;

            int cols, rows;
            if (job.Mode == "ab_compare" || count == 2)
            {
                cols = 2;
                rows = 1;
            }
            else if (count == 1)
            {
                cols = 1;
                rows = 1;
            }
            else if (count <= 4)
            {
                cols = 2;
                rows = (count + 1) / 2;
            }
            else if (count <= 9)
            {
                cols = 3;
                rows = (count + 2) / 3;
            }
            else
            {
                cols = 4;
                rows = (count + 3) / 4;
            }

            // 大批量巡检（如 9~24 站 SVE 地图拼图）时自动按比例限制总画布宽度 <= 3840px，避免生成数亿像素超大纹理爆内存
            int cellW = rawCellW;
            int cellH = rawCellH;
            if (cols * cellW > 3840)
            {
                double shrink = 3840.0 / (cols * rawCellW);
                cellW = Math.Max(320, (int)Math.Round(rawCellW * shrink));
                cellH = Math.Max(180, (int)Math.Round(rawCellH * shrink));
            }

            const int Gap = 6;
            const int HeaderH = 30;
            int totalW = cols * cellW + (cols - 1) * Gap;
            int totalH = rows * (cellH + HeaderH) + (rows - 1) * Gap;

            Color[] canvas = new Color[totalW * totalH];
            var bgBorder = new Color(22, 24, 30, 255);
            var headerBg = new Color(16, 18, 24, 255);
            Array.Fill(canvas, bgBorder);

            for (int idx = 0; idx < count; idx++)
            {
                int col = idx % cols;
                int row = idx / cols;
                int dstX = col * (cellW + Gap);
                int dstY = row * (cellH + HeaderH + Gap);

                // 顶部信息栏
                FillRectPixels(canvas, totalW, totalH, dstX, dstY, cellW, HeaderH, headerBg);
                Color badgeAccent = (job.Mode == "ab_compare" && idx == 0)
                    ? new Color(180, 190, 205, 255)
                    : new Color(110, 235, 160, 255);
                DrawPixelText5x7(canvas, totalW, totalH, dstX + 10, dstY + 8, job.CapturedFrames[idx].Badge, scale: 2, color: badgeAccent);

                // 拷贝帧图像（若中途分辨率变化则做最近邻采样安全拷贝）
                var frame = job.CapturedFrames[idx];
                int imgTop = dstY + HeaderH;
                for (int y = 0; y < cellH; y++)
                {
                    int srcY = frame.Height == cellH ? y : (y * frame.Height / cellH);
                    int srcRowOff = srcY * frame.Width;
                    int dstRowOff = (imgTop + y) * totalW + dstX;
                    if (frame.Width == cellW)
                    {
                        Array.Copy(frame.Pixels, srcRowOff, canvas, dstRowOff, cellW);
                    }
                    else
                    {
                        for (int x = 0; x < cellW; x++)
                        {
                            int srcX = x * frame.Width / cellW;
                            canvas[dstRowOff + x] = frame.Pixels[srcRowOff + srcX];
                        }
                    }
                }
            }

            string? outDir = Path.GetDirectoryName(job.OutputPath);
            if (!string.IsNullOrEmpty(outDir))
                Directory.CreateDirectory(outDir);

            GraphicsDevice gd = Game1.graphics.GraphicsDevice;
            using (var outTex = new Texture2D(gd, totalW, totalH, mipmap: false, SurfaceFormat.Color))
            {
                outTex.SetData(canvas);
                using var fs = new FileStream(job.OutputPath, FileMode.Create, FileAccess.Write, FileShare.Read);
                outTex.SaveAsPng(fs, totalW, totalH);
            }

            int blackFrameCount = 0;
            double lumSum = 0.0;
            foreach (var f in job.CapturedFrames)
            {
                var (mLum, isBlk) = ComputeFrameLuminanceStats(f.Pixels);
                lumSum += mLum;
                if (isBlk) blackFrameCount++;
            }

            var res = new JObject
            {
                ["ok"] = true,
                ["mode"] = job.Mode,
                ["outputPng"] = job.OutputPath,
                ["grid"] = $"{cols}x{rows}",
                ["frameCount"] = count,
                ["width"] = totalW,
                ["height"] = totalH,
                ["meanLuminance"] = Math.Round(lumSum / Math.Max(1, count), 2),
                ["isBlackFrame"] = blackFrameCount == count,
                ["blackFrameCount"] = blackFrameCount,
                ["labels"] = new JArray(job.CapturedFrames.Select(f => f.Badge))
            };

            if (job.Mode == "ab_compare")
            {
                res["targetMod"] = job.TargetModId;
                res["toggleMechanism"] = job.ToggleMechanism;
                res["toggleMember"] = job.ToggleLabel;
            }
            else if (job.Mode == "tour")
            {
                res["stops"] = job.TourResults;
                if (blackFrameCount > 0)
                    res["warning"] = $"{blackFrameCount} of {count} tour stop(s) produced a nearly black frame — inspect `stops` array.";
            }
            else
            {
                res["intervalTicks"] = job.IntervalTicks;
                if (job.PanDxPerTick != 0 || job.PanDyPerTick != 0)
                    res["panPerTick"] = $"{job.PanDxPerTick},{job.PanDyPerTick}";
            }

            return res;
        }

        private bool SetupAbCompareToggle(PendingMultiFrameCapture job, string modQuery, string? explicitProp, out string? error)
        {
            error = null;
            IModInfo? modInfo = Helper.ModRegistry.Get(modQuery);
            if (modInfo == null)
            {
                var fuzzy = Helper.ModRegistry.GetAll()
                    .Where(m => m.Manifest.UniqueID.EndsWith("." + modQuery, StringComparison.OrdinalIgnoreCase) ||
                                m.Manifest.Name.Equals(modQuery, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (fuzzy.Count == 1)
                    modInfo = fuzzy[0];
            }

            if (modInfo == null)
            {
                error = $"Mod `{modQuery}` is not loaded in current session.";
                return false;
            }

            job.TargetModId = modInfo.Manifest.UniqueID;
            IMod? modInst = TryGetModInstance(modInfo);

            // 优先寻找模组 Config 上的布尔总开关（同时兼容 SMAPI 事件渲染与 Harmony Patch 渲染！）
            if (modInst != null)
            {
                var (cfgObj, _) = TryLocateModConfigObject(modInst);
                if (cfgObj != null)
                {
                    MemberInfo? boolMember = FindAbBooleanToggleMember(cfgObj.GetType(), explicitProp);
                    if (boolMember != null)
                    {
                        job.ConfigInstance = cfgObj;
                        job.BoolMember = boolMember;
                        job.OrigBoolValue = (bool)(GetMemberValue(boolMember, cfgObj) ?? true);
                        job.ToggleMechanism = "config_bool";
                        job.ToggleLabel = boolMember.Name;
                        return true;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(explicitProp))
            {
                error = $"Boolean config property `{explicitProp}` was not found on mod `{job.TargetModId}`.";
                return false;
            }

            // 兜底方案：若模组没有 Config 布尔总开关，则支持临时挂起其在 SMAPI EventManager 注册的 Display 渲染事件处理器
            job.ToggleMechanism = "display_events";
            job.ToggleLabel = "DisplayEvents";
            return true;
        }

        private static MemberInfo? FindAbBooleanToggleMember(Type cfgType, string? explicitProp)
        {
            if (!string.IsNullOrWhiteSpace(explicitProp))
            {
                var (m, vt, _) = FindReadableWritableMember(cfgType, explicitProp!, requireWrite: true);
                return vt == typeof(bool) ? m : null;
            }

            string[] commonSwitchNames = { "Enabled", "EnableMod", "Enable", "IsEnabled", "ModEnabled", "Active", "EnableEffects", "EnableShader", "EnableLighting" };
            foreach (var cand in commonSwitchNames)
            {
                var (m, vt, _) = FindReadableWritableMember(cfgType, cand, requireWrite: true);
                if (m != null && vt == typeof(bool))
                    return m;
            }

            foreach (var p in cfgType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (p.PropertyType == typeof(bool) && p.CanRead && p.CanWrite &&
                    p.Name.StartsWith("Enable", StringComparison.OrdinalIgnoreCase))
                {
                    return p;
                }
            }

            return null;
        }

        private void SetAbModActiveState(PendingMultiFrameCapture job, bool active)
        {
            if (job.ToggleMechanism == "config_bool" && job.ConfigInstance != null && job.BoolMember != null)
            {
                SetMemberValue(job.BoolMember, job.ConfigInstance, active);
                IModInfo? info = Helper.ModRegistry.Get(job.TargetModId);
                IMod? modInst = info != null ? TryGetModInstance(info) : null;
                if (modInst != null)
                    InvokeOptionalConfigHook(modInst);
                return;
            }

            if (job.ToggleMechanism == "display_events")
            {
                if (!active)
                    SuspendModDisplayEventHandlers(job);
                else
                    RestoreSuspendedDisplayEventHandlers(job);
            }
        }

        private void RestoreAbModOriginalState(PendingMultiFrameCapture job)
        {
            if (job.ToggleMechanism == "config_bool" && job.ConfigInstance != null && job.BoolMember != null)
            {
                SetMemberValue(job.BoolMember, job.ConfigInstance, job.OrigBoolValue);
                IModInfo? info = Helper.ModRegistry.Get(job.TargetModId);
                IMod? modInst = info != null ? TryGetModInstance(info) : null;
                if (modInst != null)
                    InvokeOptionalConfigHook(modInst);
            }
            else if (job.ToggleMechanism == "display_events")
            {
                RestoreSuspendedDisplayEventHandlers(job);
            }
        }

        private void SuspendModDisplayEventHandlers(PendingMultiFrameCapture job)
        {
            if (job.TemporarilyRemovedHandlers.Count > 0)
                return;

            try
            {
                object displayEvents = Helper.Events.Display;
                FieldInfo? evMgrField = displayEvents.GetType().BaseType?.GetField("EventManager", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                object? evMgr = evMgrField?.GetValue(displayEvents);
                if (evMgr == null)
                    return;

                foreach (var f in evMgr.GetType().GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (!f.Name.StartsWith("Rendering", StringComparison.Ordinal) && !f.Name.StartsWith("Rendered", StringComparison.Ordinal))
                        continue;

                    object? managedEv = f.GetValue(evMgr);
                    FieldInfo? handlersField = managedEv?.GetType().GetField("Handlers", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (handlersField?.GetValue(managedEv) is not IList handlerList)
                        continue;

                    for (int i = handlerList.Count - 1; i >= 0; i--)
                    {
                        object? entry = handlerList[i];
                        if (entry == null)
                            continue;
                        PropertyInfo? srcModProp = entry.GetType().GetProperty("SourceMod", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        IModMetadataIdMatch(srcModProp?.GetValue(entry), job.TargetModId, out bool isMatch);
                        if (isMatch)
                        {
                            job.TemporarilyRemovedHandlers.Add((handlerList, entry, i));
                            handlerList.RemoveAt(i);
                        }
                    }
                }
            }
            catch { }
        }

        private static void IModMetadataIdMatch(object? modMeta, string expectedId, out bool matched)
        {
            matched = false;
            if (modMeta == null)
                return;
            PropertyInfo? mfProp = modMeta.GetType().GetProperty("Manifest", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (mfProp?.GetValue(modMeta) is IManifest mf && mf.UniqueID.Equals(expectedId, StringComparison.OrdinalIgnoreCase))
                matched = true;
        }

        private static void RestoreSuspendedDisplayEventHandlers(PendingMultiFrameCapture job)
        {
            for (int i = job.TemporarilyRemovedHandlers.Count - 1; i >= 0; i--)
            {
                var (list, entry, origIdx) = job.TemporarilyRemovedHandlers[i];
                int insertPos = Math.Clamp(origIdx, 0, list.Count);
                list.Insert(insertPos, entry);
            }
            job.TemporarilyRemovedHandlers.Clear();
        }

        #endregion

        #region 4. 轻量无依赖 5x7 像素等宽角标绘制器（用于 A/B 对比与四宫格顶部帧标签）

        private static void FillRectPixels(Color[] canvas, int canvasW, int canvasH, int rx, int ry, int rw, int rh, Color color)
        {
            int x0 = Math.Max(0, rx);
            int y0 = Math.Max(0, ry);
            int x1 = Math.Min(canvasW, rx + rw);
            int y1 = Math.Min(canvasH, ry + rh);
            for (int y = y0; y < y1; y++)
            {
                int row = y * canvasW;
                for (int x = x0; x < x1; x++)
                    canvas[row + x] = color;
            }
        }

        private static void DrawPixelText5x7(Color[] canvas, int canvasW, int canvasH, int startX, int startY, string text, int scale, Color color)
        {
            int curX = startX;
            foreach (char rawCh in text)
            {
                byte[] glyph = GetGlyph5x7(char.ToUpperInvariant(rawCh));
                for (int row = 0; row < 7; row++)
                {
                    byte bits = glyph[row];
                    for (int col = 0; col < 5; col++)
                    {
                        if (((bits >> (4 - col)) & 1) == 0)
                            continue;
                        FillRectPixels(canvas, canvasW, canvasH, curX + col * scale, startY + row * scale, scale, scale, color);
                    }
                }
                curX += 6 * scale;
                if (curX + 6 * scale >= canvasW)
                    break;
            }
        }

        private static byte[] GetGlyph5x7(char c) => c switch
        {
            'A' => new byte[] { 0x0E, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11 },
            'B' => new byte[] { 0x1E, 0x11, 0x11, 0x1E, 0x11, 0x11, 0x1E },
            'C' => new byte[] { 0x0E, 0x11, 0x10, 0x10, 0x10, 0x11, 0x0E },
            'D' => new byte[] { 0x1E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x1E },
            'E' => new byte[] { 0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x1F },
            'F' => new byte[] { 0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x10 },
            'G' => new byte[] { 0x0E, 0x11, 0x10, 0x17, 0x11, 0x11, 0x0F },
            'H' => new byte[] { 0x11, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11 },
            'I' => new byte[] { 0x0E, 0x04, 0x04, 0x04, 0x04, 0x04, 0x0E },
            'J' => new byte[] { 0x07, 0x02, 0x02, 0x02, 0x12, 0x12, 0x0C },
            'K' => new byte[] { 0x11, 0x12, 0x14, 0x18, 0x14, 0x12, 0x11 },
            'L' => new byte[] { 0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x1F },
            'M' => new byte[] { 0x11, 0x1B, 0x15, 0x15, 0x11, 0x11, 0x11 },
            'N' => new byte[] { 0x11, 0x19, 0x15, 0x13, 0x11, 0x11, 0x11 },
            'O' => new byte[] { 0x0E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E },
            'P' => new byte[] { 0x1E, 0x11, 0x11, 0x1E, 0x10, 0x10, 0x10 },
            'Q' => new byte[] { 0x0E, 0x11, 0x11, 0x11, 0x15, 0x12, 0x0D },
            'R' => new byte[] { 0x1E, 0x11, 0x11, 0x1E, 0x14, 0x12, 0x11 },
            'S' => new byte[] { 0x0F, 0x10, 0x10, 0x0E, 0x01, 0x01, 0x1E },
            'T' => new byte[] { 0x1F, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04 },
            'U' => new byte[] { 0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E },
            'V' => new byte[] { 0x11, 0x11, 0x11, 0x11, 0x11, 0x0A, 0x04 },
            'W' => new byte[] { 0x11, 0x11, 0x11, 0x15, 0x15, 0x1B, 0x11 },
            'X' => new byte[] { 0x11, 0x11, 0x0A, 0x04, 0x0A, 0x11, 0x11 },
            'Y' => new byte[] { 0x11, 0x11, 0x0A, 0x04, 0x04, 0x04, 0x04 },
            'Z' => new byte[] { 0x1F, 0x01, 0x02, 0x04, 0x08, 0x10, 0x1F },
            '0' => new byte[] { 0x0E, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0E },
            '1' => new byte[] { 0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E },
            '2' => new byte[] { 0x0E, 0x11, 0x01, 0x02, 0x04, 0x08, 0x1F },
            '3' => new byte[] { 0x1F, 0x02, 0x04, 0x02, 0x01, 0x11, 0x0E },
            '4' => new byte[] { 0x02, 0x06, 0x0A, 0x12, 0x1F, 0x02, 0x02 },
            '5' => new byte[] { 0x1F, 0x10, 0x1E, 0x01, 0x01, 0x11, 0x0E },
            '6' => new byte[] { 0x06, 0x08, 0x10, 0x1E, 0x11, 0x11, 0x0E },
            '7' => new byte[] { 0x1F, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08 },
            '8' => new byte[] { 0x0E, 0x11, 0x11, 0x0E, 0x11, 0x11, 0x0E },
            '9' => new byte[] { 0x0E, 0x11, 0x11, 0x0F, 0x01, 0x02, 0x0C },
            '+' => new byte[] { 0x00, 0x04, 0x04, 0x1F, 0x04, 0x04, 0x00 },
            '-' => new byte[] { 0x00, 0x00, 0x00, 0x1F, 0x00, 0x00, 0x00 },
            '=' => new byte[] { 0x00, 0x00, 0x1F, 0x00, 0x1F, 0x00, 0x00 },
            '/' => new byte[] { 0x01, 0x02, 0x02, 0x04, 0x08, 0x08, 0x10 },
            '|' => new byte[] { 0x04, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04 },
            ':' => new byte[] { 0x00, 0x04, 0x04, 0x00, 0x04, 0x04, 0x00 },
            '.' => new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x0C, 0x0C },
            ',' => new byte[] { 0x00, 0x00, 0x00, 0x00, 0x04, 0x04, 0x08 },
            '_' => new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x1F },
            '(' => new byte[] { 0x02, 0x04, 0x08, 0x08, 0x08, 0x04, 0x02 },
            ')' => new byte[] { 0x08, 0x04, 0x02, 0x02, 0x02, 0x04, 0x08 },
            ' ' => new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 },
            _   => new byte[] { 0x1F, 0x11, 0x02, 0x04, 0x00, 0x04, 0x00 }
        };

        #endregion
    }
}
