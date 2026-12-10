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
    public sealed partial class ModEntry
    {
        private JObject HandlePlayerCommand(JObject req)
        {
            if (!Context.IsWorldReady || Game1.player == null)
                return new JObject { ["ok"] = false, ["error"] = "World is not loaded yet (`inWorld=false`)." };

            Farmer p = Game1.player;
            var applied = new JArray();

            bool? invOpt = req.Value<bool?>("invincible");
            if (invOpt.HasValue)
            {
                if (invOpt.Value)
                {
                    _godModeScreenIds.Add(Context.ScreenId);
                    EnforceGodModeTick(p);
                    applied.Add("invincible=on");
                }
                else
                {
                    _godModeScreenIds.Remove(Context.ScreenId);
                    p.temporarilyInvincible = false;
                    p.temporaryInvincibilityTimer = 0;
                    p.currentTemporaryInvincibilityDuration = 0;
                    applied.Add("invincible=off");
                }
            }

            if (req.Value<bool?>("heal") == true)
            {
                Game1.killScreen = false;
                p.health = p.maxHealth;
                p.Stamina = p.MaxStamina;
                applied.Add("healed");
            }

            JToken? speedTok = req["speed"];
            if (speedTok != null && speedTok.Type != JTokenType.Null)
            {
                string rawSpd = speedTok.ToString().Trim();
                if (rawSpd.Equals("off", StringComparison.OrdinalIgnoreCase) ||
                    rawSpd == "0")
                {
                    p.buffs.Remove(DevSpeedBuffId);
                    applied.Add("speed=0");
                }
                else if (float.TryParse(rawSpd.TrimStart('+'), NumberStyles.Float, CultureInfo.InvariantCulture, out float spdVal))
                {
                    if (Math.Abs(spdVal) < 0.01f)
                    {
                        p.buffs.Remove(DevSpeedBuffId);
                        applied.Add("speed=0");
                    }
                    else
                    {
                        var fx = new BuffEffects();
                        fx.Speed.Value = spdVal;
                        var buff = new Buff(
                            id: DevSpeedBuffId,
                            source: "sdv-dev",
                            displaySource: "sdv-dev",
                            duration: Buff.ENDLESS,
                            effects: fx,
                            displayName: $"Dev Speed ({(spdVal >= 0 ? "+" : "")}{spdVal:0.#})");
                        p.applyBuff(buff);
                        applied.Add($"speed={(spdVal >= 0 ? "+" : "")}{spdVal:0.#}");
                    }
                }
                else
                {
                    return new JObject { ["ok"] = false, ["error"] = $"Invalid `--speed {rawSpd}` (expected number like `+5` / `-2` or `off`)." };
                }
            }

            var res = BuildPlayerJson();
            if (applied.Count > 0)
                res["applied"] = applied;
            return res;
        }

        private JObject BuildPlayerJson()
        {
            if (!Context.IsWorldReady || Game1.player == null)
                return new JObject { ["ok"] = false, ["error"] = "World is not loaded yet (`inWorld=false`)." };

            var p = Game1.player;
            var inv = new JArray();
            for (int i = 0; i < p.Items.Count; i++)
            {
                var it = p.Items[i];
                if (it == null)
                    continue;
                inv.Add(new JObject
                {
                    ["slot"] = i,
                    ["qualifiedItemId"] = it.QualifiedItemId,
                    ["itemId"] = it.ItemId,
                    ["name"] = it.Name,
                    ["displayName"] = it.DisplayName,
                    ["stack"] = it.Stack,
                    ["quality"] = it.Quality,
                    ["category"] = it.Category
                });
            }

            return new JObject
            {
                ["ok"] = true,
                ["name"] = p.Name,
                ["farmName"] = p.farmName.Value,
                ["location"] = Game1.currentLocation?.NameOrUniqueName,
                ["tile"] = new JObject { ["x"] = p.TilePoint.X, ["y"] = p.TilePoint.Y },
                ["money"] = p.Money,
                ["stamina"] = p.Stamina,
                ["maxStamina"] = p.MaxStamina,
                ["health"] = p.health,
                ["maxHealth"] = p.maxHealth,
                ["invincible"] = _godModeScreenIds.Contains(Context.ScreenId),
                ["addedSpeed"] = p.buffs.Speed,
                ["skills"] = new JObject
                {
                    ["farming"] = p.FarmingLevel,
                    ["mining"] = p.MiningLevel,
                    ["foraging"] = p.ForagingLevel,
                    ["fishing"] = p.FishingLevel,
                    ["combat"] = p.CombatLevel
                },
                ["inventoryCount"] = inv.Count,
                ["inventory"] = inv
            };
        }

        private JObject BuildUiJson(int maxComponents = 80)
        {
            IClickableMenu? menu = Game1.activeClickableMenu;
            if (menu is TitleMenu && TitleMenu.subMenu != null)
                menu = TitleMenu.subMenu;

            if (menu == null)
                return new JObject { ["ok"] = true, ["hasActiveMenu"] = false };

            menu.populateClickableComponentList();
            var comps = new JArray();
            if (menu.allClickableComponents != null)
            {
                foreach (var c in menu.allClickableComponents.Where(c => c != null && c.visible).Take(maxComponents))
                {
                    comps.Add(new JObject
                    {
                        ["myID"] = c.myID,
                        ["name"] = c.name,
                        ["label"] = c.label,
                        ["region"] = c.region,
                        ["upNeighborID"] = c.upNeighborID,
                        ["downNeighborID"] = c.downNeighborID,
                        ["leftNeighborID"] = c.leftNeighborID,
                        ["rightNeighborID"] = c.rightNeighborID,
                        ["hoverText"] = (c as ClickableTextureComponent)?.hoverText,
                        ["bounds"] = new JObject
                        {
                            ["x"] = c.bounds.X,
                            ["y"] = c.bounds.Y,
                            ["w"] = c.bounds.Width,
                            ["h"] = c.bounds.Height,
                            ["centerX"] = c.bounds.Center.X,
                            ["centerY"] = c.bounds.Center.Y
                        }
                    });
                }
            }

            var res = new JObject
            {
                ["ok"] = true,
                ["hasActiveMenu"] = true,
                ["menuType"] = menu.GetType().FullName,
                ["uiViewport"] = new JObject
                {
                    ["width"] = Game1.uiViewport.Width,
                    ["height"] = Game1.uiViewport.Height
                },
                ["bounds"] = new JObject
                {
                    ["x"] = menu.xPositionOnScreen,
                    ["y"] = menu.yPositionOnScreen,
                    ["width"] = menu.width,
                    ["height"] = menu.height
                },
                ["components"] = comps
            };

            if (menu is DialogueBox db)
            {
                res["currentDialogue"] = db.getCurrentString();
                res["isQuestion"] = db.isQuestion;
                if (db.responses != null)
                {
                    var rArr = new JArray();
                    for (int i = 0; i < db.responses.Length; i++)
                    {
                        rArr.Add(new JObject
                        {
                            ["index"] = i,
                            ["responseKey"] = db.responses[i].responseKey,
                            ["responseText"] = db.responses[i].responseText
                        });
                    }
                    res["responses"] = rArr;
                }
            }
            else if (menu is ShopMenu shop)
            {
                var shopArr = new JArray();
                foreach (var salable in shop.forSale.Take(40))
                {
                    shop.itemPriceAndStock.TryGetValue(salable, out var stockInfo);
                    shopArr.Add(new JObject
                    {
                        ["qualifiedItemId"] = (salable as Item)?.QualifiedItemId,
                        ["name"] = salable.Name,
                        ["displayName"] = salable.DisplayName,
                        ["price"] = stockInfo?.Price ?? 0,
                        ["stock"] = stockInfo?.Stock ?? 0
                    });
                }
                res["shopId"] = shop.ShopId;
                res["forSale"] = shopArr;
            }

            return res;
        }

        private JObject HandleUiClick(JObject req)
        {
            IClickableMenu? menu = Game1.activeClickableMenu;
            if (menu is TitleMenu && TitleMenu.subMenu != null)
                menu = TitleMenu.subMenu;

            if (menu == null)
                return new JObject { ["ok"] = false, ["error"] = "No active menu to click." };

            if (req.Value<bool?>("close") == true)
            {
                string closedType = menu.GetType().Name;
                menu.exitThisMenu();
                // 确保 DialogueBox 等带渐隐收缩动画的菜单在同帧立即解绑，防止数帧后动画结束时误清空后续紧接着打开的新菜单
                if (ReferenceEquals(Game1.activeClickableMenu, menu))
                {
                    Game1.activeClickableMenu = null;
                    Game1.dialogueUp = false;
                }
                else if (Game1.activeClickableMenu is TitleMenu && ReferenceEquals(TitleMenu.subMenu, menu))
                {
                    TitleMenu.subMenu = null;
                }
                return new JObject { ["ok"] = true, ["message"] = $"Closed `{closedType}`." };
            }

            if (menu is DialogueBox db)
            {
                // Fast-forward DialogueBox intro transition, typewriter text, & 750ms safetyTimer lock so CLI clicks NEVER no-op!
                db.transitioning = false;
                db.safetyTimer = 0;
                db.questionFinishPauseTimer = 0;
                string curDialogueText = db.getCurrentString() ?? string.Empty;
                db.characterIndexInDialogue = Math.Max(0, curDialogueText.Length);

                int? respIdx = req.Value<int?>("responseIndex");
                if (respIdx.HasValue)
                {
                    if (!db.isQuestion || db.responses == null || db.responses.Length == 0)
                        return new JObject { ["ok"] = false, ["error"] = "Active `DialogueBox` is not a question dialogue with selectable responses." };
                    if (respIdx.Value < 0 || respIdx.Value >= db.responses.Length)
                        return new JObject { ["ok"] = false, ["error"] = $"Response index {respIdx.Value} is out of range (valid `0..{db.responses.Length - 1}`)." };

                    string chosenResponseText = db.responses[respIdx.Value].responseText;
                    string chosenResponseKey = db.responses[respIdx.Value].responseKey;
                    db.selectedResponse = respIdx.Value;
                    if (db.responseCC != null && respIdx.Value < db.responseCC.Count)
                    {
                        var pt = db.responseCC[respIdx.Value].bounds.Center;
                        db.receiveLeftClick(pt.X, pt.Y, playSound: true);
                    }
                    else
                    {
                        db.receiveLeftClick(db.xPositionOnScreen + 32, db.yPositionOnScreen + 32, playSound: true);
                    }
                    return new JObject
                    {
                        ["ok"] = true,
                        ["clickedResponseIndex"] = respIdx.Value,
                        ["clickedResponseKey"] = chosenResponseKey,
                        ["clickedResponse"] = chosenResponseText
                    };
                }
            }

            int? x = req.Value<int?>("x");
            int? y = req.Value<int?>("y");
            int? compId = req.Value<int?>("componentId");
            string? matchText = req.Value<string>("match");

            menu.populateClickableComponentList();
            if (compId.HasValue && menu.allClickableComponents != null)
            {
                var c = menu.allClickableComponents.FirstOrDefault(cc => cc != null && cc.myID == compId.Value);
                if (c == null)
                    return new JObject { ["ok"] = false, ["error"] = $"Component with myID={compId.Value} not found." };
                x = c.bounds.Center.X;
                y = c.bounds.Center.Y;
            }
            else if (!string.IsNullOrWhiteSpace(matchText) && menu.allClickableComponents != null)
            {
                var c = menu.allClickableComponents.FirstOrDefault(cc =>
                    cc != null && cc.visible &&
                    ((cc.name != null && cc.name.IndexOf(matchText, StringComparison.OrdinalIgnoreCase) >= 0) ||
                     (cc.label != null && cc.label.IndexOf(matchText, StringComparison.OrdinalIgnoreCase) >= 0) ||
                     ((cc as ClickableTextureComponent)?.hoverText?.IndexOf(matchText, StringComparison.OrdinalIgnoreCase) >= 0)));
                if (c == null)
                    return new JObject { ["ok"] = false, ["error"] = $"No visible component matched `{matchText}`." };
                x = c.bounds.Center.X;
                y = c.bounds.Center.Y;
            }

            if (!x.HasValue || !y.HasValue)
                return new JObject { ["ok"] = false, ["error"] = "Specify `--id`, `--match`, `--response`, `--close`, or `--xy x,y`." };

            menu.performHoverAction(x.Value, y.Value);
            menu.receiveLeftClick(x.Value, y.Value, playSound: true);
            return new JObject
            {
                ["ok"] = true,
                ["menuType"] = menu.GetType().FullName,
                ["clickedX"] = x.Value,
                ["clickedY"] = y.Value
            };
        }

        private JObject? HandleWarp(JObject req, TaskCompletionSource<JObject>? tcs)
        {
            if (!Context.IsWorldReady || Game1.player == null)
                return new JObject { ["ok"] = false, ["error"] = "World is not loaded (`inWorld=false`)." };

            string? locQuery = req.Value<string>("location");
            if (string.IsNullOrWhiteSpace(locQuery))
                return new JObject { ["ok"] = false, ["error"] = "Missing target `location` name." };

            GameLocation? loc = FindLocationFlexible(locQuery!);
            if (loc == null)
                return new JObject { ["ok"] = false, ["error"] = $"Location `{locQuery}` not found in `Game1.locations`." };

            int facing = req.Value<int?>("facing") ?? 2;
            int? rx = req.Value<int?>("x");
            int? ry = req.Value<int?>("y");
            bool explicitCoords = rx.HasValue && ry.HasValue;
            bool skipEvents = req.Value<bool?>("skipEvents") ?? explicitCoords;

            bool isDedicatedTestSave = !string.IsNullOrEmpty(Constants.SaveFolderName) &&
                Constants.SaveFolderName.StartsWith("SdvDevTest_", StringComparison.OrdinalIgnoreCase);
            bool isFestivalDay = Utility.isFestivalDay(Game1.dayOfMonth, Game1.season) ||
                (Game1.weatherIcon == 1 && !string.IsNullOrEmpty(Game1.whereIsTodaysFest));
            bool bypassFestival = req.Value<bool?>("bypassFestival") ?? (skipEvents || isDedicatedTestSave);

            int tx, ty;
            if (explicitCoords)
            {
                tx = rx!.Value;
                ty = ry!.Value;
            }
            else
            {
                var autoTile = FindSafeLandingTile(loc);
                tx = autoTile.X;
                ty = autoTile.Y;
            }

            string originLoc = Game1.currentLocation?.NameOrUniqueName ?? string.Empty;
            Point originTile = Game1.player.TilePoint;

            var preSkippedIds = new List<string>();
            if (skipEvents && (Game1.eventUp || Game1.CurrentEvent != null || Game1.currentLocation?.currentEvent != null))
            {
                AbortCurrentEventForWarp(loc, tx, ty, facing, preSkippedIds);
            }

            // 彻底清理前序残留的卡死锁（如被打空血医院黑屏 `killScreen`、门垫半途 `_isWarping`、`pauseTime`、`messagePause`、`globalFade`）
            ClearResidualLocksBeforeWarp();

            // 【节庆封路与节庆地图劫持绕过机制 (`--bypass-festival` / 测试沙盒默认生效)】：
            // 春 13 蛋蛋节等节日当天，原版有两重拦截：
            //   1) `Game1.warpFarmer` 在开场前 (`timeOfDay < 900`) 检查 `weatherIcon == 1 && whereIsTodaysFest == loc` 直接弹 `"今天的节庆还在布置"` 拒绝切图；
            //   2) 开场时段 (`900..1400`) `GameLocation.checkForEvents -> Event.tryToLoadFestival` 会直接载入节庆活动覆盖地图并锁死玩家。
            // 临时保存并清空 `whereIsTodaysFest` + 抑制 `tryToLoadFestival` 直至切图落地后再无损还原，既能正常进 `Town` 摆火把测阴影，又不污染存档节庆状态！
            string? savedFestLoc = null;
            int? savedWeatherIcon = null;
            bool didBypassFestival = false;
            if (bypassFestival && isFestivalDay)
            {
                EnsureFestivalBypassHookPatched();
                savedFestLoc = Game1.whereIsTodaysFest;
                savedWeatherIcon = Game1.weatherIcon;
                _suppressFestivalLoadDuringWarp = true;
                Game1.whereIsTodaysFest = null;
                if (Game1.weatherIcon == 1)
                    Game1.weatherIcon = 2;
                didBypassFestival = true;
            }

            try
            {
                Game1.warpFarmer(loc.NameOrUniqueName, tx, ty, facing);
            }
            catch
            {
                if (didBypassFestival)
                {
                    _suppressFestivalLoadDuringWarp = false;
                    Game1.whereIsTodaysFest = savedFestLoc;
                    if (savedWeatherIcon.HasValue) Game1.weatherIcon = savedWeatherIcon.Value;
                }
                throw;
            }

            // 注意：`ScreenFade.UpdateFade` 要求 `fadeToBlackAlpha > 1.1f`（严格大于 1.1）且 `fadeIn == true`、`!messagePause`、`pauseTime == 0f` 才会执行切图回调！
            if (Game1.isWarping || Game1.locationRequest != null)
            {
                FastForwardWarpFade();
                if (tcs != null && _activeWarpJob == null)
                {
                    var job = new PendingWarpJob(Context.ScreenId, originLoc, originTile, loc.NameOrUniqueName, tx, ty, facing, explicitCoords, skipEvents, tcs)
                    {
                        IsFestivalDay = isFestivalDay,
                        BypassedFestival = didBypassFestival,
                        SavedFestivalLocation = savedFestLoc,
                        SavedWeatherIcon = savedWeatherIcon
                    };
                    if (preSkippedIds.Count > 0)
                    {
                        job.CleanedEventCount += preSkippedIds.Count;
                        job.SkippedEventIds.AddRange(preSkippedIds);
                    }
                    _activeWarpJob = job;
                    return null;
                }
            }

            if (didBypassFestival)
            {
                _suppressFestivalLoadDuringWarp = false;
                Game1.whereIsTodaysFest = savedFestLoc;
                if (savedWeatherIcon.HasValue) Game1.weatherIcon = savedWeatherIcon.Value;
            }

            return BuildVerifiedWarpResult(originLoc, originTile, loc.NameOrUniqueName, tx, ty, facing, preSkippedIds, isFestivalDay, didBypassFestival);
        }

        private static void EnsureFestivalBypassHookPatched()
        {
            if (_festivalHookPatched)
                return;
            _festivalHookPatched = true;
            try
            {
                var hm = new Harmony("SdvDevBridge.FestivalBypass");
                MethodInfo? target = typeof(Event).GetMethod(
                    "tryToLoadFestival",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                    null,
                    new[] { typeof(string), typeof(Event).MakeByRefType() },
                    null);
                if (target != null)
                {
                    hm.Patch(target, prefix: new HarmonyMethod(typeof(ModEntry), nameof(TryLoadFestivalPrefix)));
                }
            }
            catch { }
        }

        private static bool TryLoadFestivalPrefix(ref Event? ev, ref bool __result)
        {
            if (_suppressFestivalLoadDuringWarp)
            {
                ev = null;
                __result = false;
                return false;
            }
            return true;
        }

        internal static void ClearResidualLocksBeforeWarp()
        {
            Game1.killScreen = false;
            Game1.pauseTime = 0f;
            Game1.messagePause = false;
            Game1.dialogueUp = false;
            Game1.globalFade = false;
            Game1.nonWarpFade = false;
            Game1.fadeToBlack = false;
            Game1.fadeToBlackAlpha = 0f;
            Game1.fadeIn = true;
            Game1.locationRequest = null;
            try { GameIsWarpingField?.SetValue(null, false); } catch { }

            if (Game1.activeClickableMenu != null)
            {
                Game1.exitActiveMenu();
                Game1.activeClickableMenu = null;
            }

            if (Game1.player != null)
            {
                if (Game1.player.health <= 0)
                    Game1.player.health = Math.Max(10, Game1.player.maxHealth / 2);
                if (Game1.player.Stamina <= 0f)
                    Game1.player.Stamina = Math.Max(20f, Game1.player.MaxStamina / 2f);
                Game1.player.completelyStopAnimatingOrDoingAction();
                Game1.player.CanMove = true;
                Game1.player.freezePause = 0;
            }
        }

        internal static void FastForwardWarpFade()
        {
            Game1.pauseTime = 0f;
            Game1.messagePause = false;
            Game1.fadeIn = true;
            Game1.fadeToBlackAlpha = 1.25f;
            Game1.fadeToBlack = true;
            Game1.nonWarpFade = false;
        }

        private static bool IsExpectedWarpDestination(string requestedLoc, string actualLoc)
        {
            if (string.Equals(requestedLoc, actualLoc, StringComparison.OrdinalIgnoreCase))
                return true;

            // 兼容原版被动节日临时替换地图（如冬季夜市 Beach -> BeachNightMarket）
            if (actualLoc.StartsWith(requestedLoc, StringComparison.OrdinalIgnoreCase) &&
                actualLoc.IndexOf("NightMarket", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
            return false;
        }

        private JObject BuildVerifiedWarpResult(
            string originLoc,
            Point originTile,
            string requestedLoc,
            int requestedX,
            int requestedY,
            int requestedFacing,
            List<string> skippedIds,
            bool isFestivalDay = false,
            bool bypassedFestival = false)
        {
            string actualLoc = Game1.currentLocation?.NameOrUniqueName ?? string.Empty;
            int actualX = Game1.player?.TilePoint.X ?? requestedX;
            int actualY = Game1.player?.TilePoint.Y ?? requestedY;
            int actualFacing = Game1.player?.FacingDirection ?? requestedFacing;
            Event? finalEvt = Game1.CurrentEvent ?? Game1.currentLocation?.currentEvent;
            bool eventActive = Game1.eventUp || finalEvt != null;

            bool matchedTarget = IsExpectedWarpDestination(requestedLoc, actualLoc);
            bool stayedAtOrigin = !matchedTarget &&
                string.Equals(actualLoc, originLoc, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(requestedLoc, originLoc, StringComparison.OrdinalIgnoreCase);
            bool redirected = !matchedTarget && !stayedAtOrigin;

            var res = new JObject
            {
                ["ok"] = !stayedAtOrigin,
                ["screenIndex"] = Context.ScreenId,
                ["requestedLocation"] = requestedLoc,
                ["location"] = actualLoc,
                ["targetX"] = actualX,
                ["targetY"] = actualY,
                ["facing"] = actualFacing,
                ["redirected"] = redirected,
                ["isFestivalDay"] = isFestivalDay,
                ["eventActive"] = eventActive,
                ["eventId"] = finalEvt?.id
            };

            if (bypassedFestival)
                res["bypassedFestival"] = true;

            if (stayedAtOrigin)
            {
                res["warpFailed"] = true;
                res["error"] = $"Warp to `{requestedLoc}` did not take effect — player remained in `{actualLoc}` at ({actualX},{actualY}) (check festival setup lock or mod warp restriction).";
            }
            else if (redirected)
            {
                res["warning"] = $"Warp to `{requestedLoc}` was redirected to `{actualLoc}` ({actualX},{actualY}) by game or mod logic.";
            }

            if (skippedIds.Count > 0)
            {
                res["skippedEventId"] = skippedIds[0];
                if (skippedIds.Count > 1)
                    res["skippedEventIds"] = new JArray(skippedIds);
            }
            return res;
        }

        /// <summary>
        /// 驱动异步切图落地与进图自动触发剧情 (`CurrentEvent`) 的无残留清理：
        ///
        /// 【当初为什么要写这个机制及原版二段传送坑说明】：
        /// 1. 在新测试档调 `sdv-dev warp Town 45,71` 或 `Beach 38,14` 时，原版 `performWarpFarmer -> resetForPlayerEntry -> checkForEvents()`
        ///    会自动拉起进图剧情（如刘易斯社区中心 `611439`、威利送鱼竿 `739330`），把 `eventUp`/`viewportFreeze` 锁死并把玩家和镜头拽离目标格；
        /// 2. 原版 `Event.exitEvent()` 并不会立即清理 `currentLocation.currentEvent`，而是设 `eventOver = true` 等下一帧 `Game1.eventFinished()`；
        ///    且 `Game1.eventFinished()` 内部会**再次调用 `warpFarmer(exitLocation, positionBeforeEvent.X, positionBeforeEvent.Y, ...)`**！
        ///    因此必须先将 `exitLocation` 与 `positionBeforeEvent` 对齐至 `(TargetX, TargetY)`，再连续执行 `exitEvent() + eventFinished()`，
        ///    并等该收尾传送彻底落地后固定玩家坐标与 `Game1.UpdateViewPort(true, player.StandingPixel)`。
        /// </summary>
        private void TickActiveWarpJob()
        {
            var wj = _activeWarpJob;
            if (wj == null)
                return;

            wj.TicksElapsed++;
            if ((Game1.isWarping || Game1.locationRequest != null) && wj.TicksElapsed <= 90)
            {
                FastForwardWarpFade();
                return;
            }

            // 留 1 tick 让 SMAPI `Player.Warped` 上的 Mod 剧情/结界重定向逻辑也执行完毕再核验状态
            if (wj.PostWarpSettleTicks < 1 && wj.TicksElapsed <= 90)
            {
                wj.PostWarpSettleTicks++;
                return;
            }

            Event? activeEvt = Game1.CurrentEvent ?? Game1.currentLocation?.currentEvent;
            if (wj.SkipEvents && (activeEvt != null || Game1.eventUp) && wj.CleanedEventCount < 4 && wj.TicksElapsed <= 90)
            {
                GameLocation? dstLoc = FindLocationFlexible(wj.TargetLocation) ?? Game1.currentLocation;
                AbortCurrentEventForWarp(dstLoc, wj.TargetX, wj.TargetY, wj.Facing, wj.SkippedEventIds);
                wj.CleanedEventCount++;
                wj.PostWarpSettleTicks = 0;

                if (Game1.isWarping || Game1.locationRequest != null)
                {
                    FastForwardWarpFade();
                    return;
                }
            }

            _activeWarpJob = null;

            if (wj.BypassedFestival)
            {
                _suppressFestivalLoadDuringWarp = false;
                Game1.whereIsTodaysFest = wj.SavedFestivalLocation;
                if (wj.SavedWeatherIcon.HasValue)
                    Game1.weatherIcon = wj.SavedWeatherIcon.Value;
            }

            if (wj.SkipEvents && Game1.player != null)
            {
                GameLocation? expectedLoc = FindLocationFlexible(wj.TargetLocation);
                if (expectedLoc != null && Game1.currentLocation == expectedLoc)
                {
                    Game1.player.setTileLocation(new Vector2(wj.TargetX, wj.TargetY));
                    Game1.player.faceDirection(wj.Facing);
                }

                if (wj.CleanedEventCount > 0)
                {
                    Game1.eventUp = false;
                    Game1.eventOver = false;
                    Game1.displayHUD = true;
                    Game1.viewportFreeze = false;
                    Game1.player.CanMove = true;
                    Game1.player.freezePause = 0;
                }

                Game1.UpdateViewPort(true, Game1.player.StandingPixel);
            }
            else if (Game1.player != null && !Game1.eventUp)
            {
                Game1.UpdateViewPort(true, Game1.player.StandingPixel);
            }

            Game1.globalFade = false;
            Game1.nonWarpFade = false;
            Game1.fadeToBlack = false;
            Game1.fadeToBlackAlpha = 0f;
            Game1.fadeIn = false;

            wj.Tcs.TrySetResult(BuildVerifiedWarpResult(
                wj.OriginLocation,
                wj.OriginTile,
                wj.TargetLocation,
                wj.TargetX,
                wj.TargetY,
                wj.Facing,
                wj.SkippedEventIds,
                wj.IsFestivalDay,
                wj.BypassedFestival));
        }

        private static void AbortCurrentEventForWarp(GameLocation? dstLoc, int targetX, int targetY, int facing, List<string> recordedIds)
        {
            Event? evt = Game1.CurrentEvent ?? Game1.currentLocation?.currentEvent;
            if (evt != null)
            {
                string evtId = !string.IsNullOrWhiteSpace(evt.id) ? evt.id : "custom";
                if (!recordedIds.Contains(evtId))
                    recordedIds.Add(evtId);

                if (dstLoc != null)
                    evt.exitLocation = new LocationRequest(dstLoc.NameOrUniqueName, dstLoc.isStructure.Value, dstLoc);
                if (Game1.player != null)
                {
                    Game1.player.positionBeforeEvent = new Vector2(targetX, targetY);
                    Game1.player.orientationBeforeEvent = facing;
                }

                try { evt.exitEvent(); } catch { }
            }

            try
            {
                if (Game1.player != null)
                {
                    Game1.player.positionBeforeEvent = new Vector2(targetX, targetY);
                    Game1.player.orientationBeforeEvent = facing;
                }
                Game1.eventFinished();
            }
            catch
            {
                if (Game1.currentLocation != null)
                {
                    try { Game1.currentLocation.currentEvent?.cleanup(); } catch { }
                    Game1.currentLocation.currentEvent = null;
                }
                Game1.eventUp = false;
                Game1.eventOver = false;
                Game1.displayHUD = true;
                Game1.viewportFreeze = false;
            }
        }

        private JObject HandleMapScreenshot(JObject req)
        {
            if (!Context.IsWorldReady || Game1.currentLocation == null)
                return new JObject { ["ok"] = false, ["error"] = "Map screenshot requires `inWorld=true`." };

            string? outPath = req.Value<string>("outPath");
            if (string.IsNullOrWhiteSpace(outPath))
                return new JObject { ["ok"] = false, ["error"] = "Missing `outPath` for screenshot." };

            float scale = req.Value<float?>("scale") ?? 1.0f;
            if (scale <= 0.05f) scale = 0.25f;
            if (scale > 2.0f) scale = 2.0f;

            string tempShotId = $"sdv_dev_shot_{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}";
            string? writtenFile = Game1.game1.takeMapScreenshot(scale, tempShotId, null);
            string shotsDir = Game1.game1.GetScreenshotFolder(createIfMissing: true);

            string? srcPng = null;
            if (!string.IsNullOrWhiteSpace(writtenFile))
            {
                string cand1 = Path.IsPathRooted(writtenFile) ? writtenFile! : Path.Combine(shotsDir, writtenFile!);
                if (File.Exists(cand1))
                    srcPng = cand1;
                else if (File.Exists(cand1 + ".png"))
                    srcPng = cand1 + ".png";
            }
            if (srcPng == null)
            {
                string cand2 = Path.Combine(shotsDir, tempShotId + ".png");
                if (File.Exists(cand2))
                    srcPng = cand2;
            }

            if (srcPng == null || !File.Exists(srcPng))
                return new JObject { ["ok"] = false, ["error"] = $"takeMapScreenshot failed to write PNG in `{shotsDir}`." };

            string fullOut = Path.GetFullPath(outPath!);
            string? outDir = Path.GetDirectoryName(fullOut);
            if (!string.IsNullOrEmpty(outDir))
                Directory.CreateDirectory(outDir);

            File.Copy(srcPng, fullOut, overwrite: true);
            try
            {
                if (!string.Equals(Path.GetFullPath(srcPng), fullOut, StringComparison.OrdinalIgnoreCase))
                    File.Delete(srcPng);
            }
            catch { }

            return new JObject
            {
                ["ok"] = true,
                ["mode"] = "map",
                ["location"] = Game1.currentLocation.NameOrUniqueName,
                ["scale"] = scale,
                ["outputPng"] = fullOut
            };
        }

        private JObject HandleReloadAssets(JObject req)
        {
            string? uniqueId = req.Value<string>("uniqueId");
            bool reloadMap = req.Value<bool?>("reloadMap") ?? false;
            var invalidated = new List<string>();
            var reloadedShaders = new List<string>();
            var reboundWrappers = new List<string>();
            string? shaderHookCalled = null;

            // 同步热刷新 C# 模组已加载的 `.mgfxo` Effect 实例（及关联参数绑定包装类）或触发 Content Patcher 的 `patch reload`
            if (!string.IsNullOrWhiteSpace(uniqueId))
            {
                var modInfo = Helper.ModRegistry.Get(uniqueId!);
                if (modInfo == null || modInfo.IsContentPack)
                {
                    HandleConsoleCommand(new JObject { ["command"] = $"patch reload {uniqueId}" });
                }
                else
                {
                    HotReloadModShadersInMemory(modInfo, req["compiledShaders"] as JArray, reloadedShaders, reboundWrappers, out shaderHookCalled);
                    if (reloadedShaders.Count > 0 || shaderHookCalled != null)
                        Interlocked.Increment(ref _appliedHotReloadGeneration);
                }
            }

            if (req["assets"] is JArray assetsArr)
            {
                foreach (var rawAsset in assetsArr.Values<string>())
                {
                    if (string.IsNullOrWhiteSpace(rawAsset))
                        continue;

                    string asset = rawAsset!.Trim().Replace('\\', '/');
                    if (asset.EndsWith(".tmx", StringComparison.OrdinalIgnoreCase) || asset.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                        asset = Path.ChangeExtension(asset, null) ?? asset;

                    bool any = Helper.GameContent.InvalidateCache(asset);
                    if (!any)
                    {
                        Helper.GameContent.InvalidateCache(info =>
                            info.NameWithoutLocale.IsEquivalentTo(asset) ||
                            info.NameWithoutLocale.BaseName.EndsWith("/" + asset, StringComparison.OrdinalIgnoreCase));
                    }

                    invalidated.Add(asset);
                    if (asset.StartsWith("Maps/", StringComparison.OrdinalIgnoreCase) ||
                        asset.IndexOf("tilesheet", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        reloadMap = true;
                    }
                }
            }

            string? reloadedLocation = null;
            if (reloadMap && Context.IsWorldReady && Game1.currentLocation != null)
            {
                var loc = Game1.currentLocation;
                loc.reloadMap();
                loc.updateDoors();
                loc.updateWarps();
                loc.resetForPlayerEntry();
                reloadedLocation = loc.NameOrUniqueName;
            }

            return new JObject
            {
                ["ok"] = true,
                ["uniqueId"] = uniqueId,
                ["invalidatedAssets"] = new JArray(invalidated),
                ["reloadedShaders"] = reloadedShaders.Count > 0 ? new JArray(reloadedShaders) : null,
                ["reboundShaderWrappers"] = reboundWrappers.Count > 0 ? new JArray(reboundWrappers) : new JArray(),
                ["shaderReloadHook"] = shaderHookCalled,
                ["reloadedLocation"] = reloadedLocation
            };
        }

        private JObject HandleMapFindSpace(JObject req)
        {
            if (!Context.IsWorldReady)
                return new JObject { ["ok"] = false, ["error"] = "map-find-space requires `inWorld=true` so Content Patcher & SVE map edits are active." };

            string? locName = req.Value<string>("location") ?? Game1.currentLocation?.NameOrUniqueName;
            if (string.IsNullOrWhiteSpace(locName))
                return new JObject { ["ok"] = false, ["error"] = "Specify a target `location`." };

            GameLocation? loc = FindLocationFlexible(locName!);
            if (loc == null || loc.Map == null)
                return new JObject { ["ok"] = false, ["error"] = $"Location `{locName}` not found or has no loaded Map." };

            int reqW = Math.Max(1, req.Value<int?>("width") ?? 4);
            int reqH = Math.Max(1, req.Value<int?>("height") ?? 4);
            int limit = Math.Max(1, req.Value<int?>("limit") ?? 10);
            int? nearX = req.Value<int?>("nearX");
            int? nearY = req.Value<int?>("nearY");

            var backLayer = loc.Map.GetLayer("Back");
            int mapW = backLayer?.LayerWidth ?? loc.Map.DisplayWidth / 64;
            int mapH = backLayer?.LayerHeight ?? loc.Map.DisplayHeight / 64;

            // Collect reserved Warp buffers (1-tile margin) & NPC schedule walking routes in this location!
            var warpBuffer = new HashSet<Point>();
            foreach (var w in loc.warps)
            {
                int cx = Math.Max(0, Math.Min(mapW - 1, w.X));
                int cy = Math.Max(0, Math.Min(mapH - 1, w.Y));
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                        warpBuffer.Add(new Point(cx + dx, cy + dy));
            }

            var npcRouteTiles = CollectNpcScheduleRouteTiles(loc);

            bool[,] clear = new bool[mapW, mapH];
            var buildingsLayer = loc.Map.GetLayer("Buildings");
            CollisionMask blockMask = CollisionMask.All & ~CollisionMask.Farmers & ~CollisionMask.Characters;

            for (int y = 0; y < mapH; y++)
            {
                for (int x = 0; x < mapW; x++)
                {
                    var pt = new Point(x, y);
                    if (warpBuffer.Contains(pt) || npcRouteTiles.Contains(pt))
                        continue;
                    if (loc.isWaterTile(x, y))
                        continue;
                    if (!loc.isTilePassable(new xTile.Dimensions.Location(x, y), Game1.viewport))
                        continue;
                    if (loc.IsTileBlockedBy(new Vector2(x, y), blockMask))
                        continue;

                    // Also skip tiles with existing Action / TouchAction properties
                    string? act = loc.doesTileHaveProperty(x, y, "Action", "Buildings");
                    string? tact = loc.doesTileHaveProperty(x, y, "TouchAction", "Back");
                    if (!string.IsNullOrEmpty(act) || !string.IsNullOrEmpty(tact))
                        continue;
                    if (buildingsLayer != null && buildingsLayer.Tiles[x, y] != null)
                        continue;

                    clear[x, y] = true;
                }
            }

            var rawCandidates = new List<(int X, int Y, double Score)>();
            for (int y = 1; y + reqH < mapH; y++)
            {
                for (int x = 1; x + reqW < mapW; x++)
                {
                    bool allOk = true;
                    for (int dy = 0; dy < reqH && allOk; dy++)
                    {
                        for (int dx = 0; dx < reqW; dx++)
                        {
                            if (!clear[x + dx, y + dy])
                            {
                                allOk = false;
                                break;
                            }
                        }
                    }

                    if (!allOk)
                        continue;

                    double dist = 0;
                    if (nearX.HasValue && nearY.HasValue)
                    {
                        double cx = x + reqW / 2.0;
                        double cy = y + reqH / 2.0;
                        dist = Math.Sqrt((cx - nearX.Value) * (cx - nearX.Value) + (cy - nearY.Value) * (cy - nearY.Value));
                    }
                    else
                    {
                        double cx = x + reqW / 2.0;
                        double cy = y + reqH / 2.0;
                        dist = Math.Sqrt((cx - mapW / 2.0) * (cx - mapW / 2.0) + (cy - mapH / 2.0) * (cy - mapH / 2.0));
                    }

                    rawCandidates.Add((x, y, dist));
                }
            }

            // Non-overlapping greedy selection so returned spots are distinct regions across the map
            var chosen = new JArray();
            var occupiedRects = new List<Rectangle>();
            foreach (var cand in rawCandidates.OrderBy(c => c.Score))
            {
                var r = new Rectangle(cand.X, cand.Y, reqW, reqH);
                if (occupiedRects.Any(o => o.Intersects(r)))
                    continue;

                occupiedRects.Add(r);
                chosen.Add(new JObject
                {
                    ["x"] = cand.X,
                    ["y"] = cand.Y,
                    ["width"] = reqW,
                    ["height"] = reqH,
                    ["center"] = $"{cand.X + reqW / 2},{cand.Y + reqH / 2}",
                    ["distanceScore"] = Math.Round(cand.Score, 1)
                });

                if (chosen.Count >= limit)
                    break;
            }

            return new JObject
            {
                ["ok"] = true,
                ["location"] = loc.NameOrUniqueName,
                ["mapSize"] = $"{mapW}x{mapH}",
                ["requestedSize"] = $"{reqW}x{reqH}",
                ["avoidedWarpBufferTiles"] = warpBuffer.Count,
                ["avoidedNpcScheduleTiles"] = npcRouteTiles.Count,
                ["candidateCount"] = chosen.Count,
                ["candidates"] = chosen
            };
        }

        private static HashSet<Point> CollectNpcScheduleRouteTiles(GameLocation targetLoc)
        {
            var points = new HashSet<Point>();
            string locName = targetLoc.NameOrUniqueName;

            foreach (var loc in Game1.locations)
            {
                foreach (var ch in loc.characters)
                {
                    if (ch == null)
                        continue;
                    if (string.Equals(loc.NameOrUniqueName, locName, StringComparison.OrdinalIgnoreCase))
                        points.Add(ch.TilePoint);

                    var sched = ch.Schedule;
                    if (sched == null)
                        continue;

                    foreach (var entry in sched.Values)
                    {
                        if (entry == null)
                            continue;
                        if (string.Equals(entry.targetLocationName, locName, StringComparison.OrdinalIgnoreCase))
                        {
                            points.Add(entry.targetTile);
                            if (entry.route != null)
                            {
                                foreach (var pt in entry.route)
                                    points.Add(pt);
                            }
                        }
                    }
                }
            }

            return points;
        }

        private static GameLocation? FindLocationFlexible(string locQuery)
        {
            var exact = Game1.getLocationFromName(locQuery);
            if (exact != null)
                return exact;

            return Game1.locations.FirstOrDefault(l =>
                string.Equals(l.NameOrUniqueName, locQuery, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(l.Name, locQuery, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// 无显式坐标时，从地图中心向外螺旋寻找真正可站立的安全地面格：
        /// 1) 若自定义地图尚未懒加载，先 `reloadMap()` 确保拿到真实宽高而非缺省 20x20；
        /// 2) 强制要求 `Back.Tiles[x, y] != null`（原版 `isTilePassable` 在无图块的纯黑虚空处也会返回 true！）；
        /// 3) 排除水面、`Buildings` 阻挡层、大型家具/建筑碰撞以及门口 `Warp` / `TouchAction` 触发格，避免一落地又被门垫弹飞。
        /// </summary>
        internal static Point FindSafeLandingTile(GameLocation loc)
        {
            if (loc.Map == null)
            {
                try { loc.reloadMap(); } catch { }
            }

            var back = loc.Map?.GetLayer("Back");
            var buildings = loc.Map?.GetLayer("Buildings");
            int w = back?.LayerWidth ?? (loc.Map != null ? Math.Max(4, loc.Map.DisplayWidth / 64) : 20);
            int h = back?.LayerHeight ?? (loc.Map != null ? Math.Max(4, loc.Map.DisplayHeight / 64) : 20);
            int cx = w / 2;
            int cy = h / 2;

            var warpTiles = new HashSet<Point>();
            if (loc.warps != null)
            {
                foreach (var wp in loc.warps)
                    warpTiles.Add(new Point(wp.X, wp.Y));
            }

            CollisionMask blockMask = CollisionMask.All & ~CollisionMask.Farmers & ~CollisionMask.Characters;
            int maxRadius = Math.Max(w, h);

            for (int pass = 0; pass < 2; pass++)
            {
                for (int radius = 0; radius < maxRadius; radius++)
                {
                    for (int dy = -radius; dy <= radius; dy++)
                    {
                        for (int dx = -radius; dx <= radius; dx++)
                        {
                            if (Math.Abs(dx) != radius && Math.Abs(dy) != radius)
                                continue;

                            int x = cx + dx;
                            int y = cy + dy;
                            if (x < 1 || y < 1 || x >= w - 1 || y >= h - 1)
                                continue;

                            // 第一轮严格要求存在非空 Back 地板图块且避开门口触发格
                            if (back != null && back.Tiles[x, y] == null)
                                continue;
                            if (pass == 0 && buildings != null && buildings.Tiles[x, y] != null)
                                continue;
                            if (pass == 0 && warpTiles.Contains(new Point(x, y)))
                                continue;
                            if (loc.isWaterTile(x, y))
                                continue;
                            if (!loc.isTilePassable(new xTile.Dimensions.Location(x, y), Game1.viewport))
                                continue;
                            if (loc.IsTileBlockedBy(new Vector2(x, y), blockMask))
                                continue;

                            if (pass == 0)
                            {
                                string? touch = loc.doesTileHaveProperty(x, y, "TouchAction", "Back");
                                if (!string.IsNullOrEmpty(touch) && touch.IndexOf("Warp", StringComparison.OrdinalIgnoreCase) >= 0)
                                    continue;
                            }

                            return new Point(x, y);
                        }
                    }
                }
            }
            return new Point(cx, cy);
        }

        private JObject HandleEvalAssembly(JObject req)
        {
            string? b64 = req.Value<string>("assemblyBase64");
            if (string.IsNullOrWhiteSpace(b64))
                return new JObject { ["ok"] = false, ["error"] = "Missing assemblyBase64." };

            byte[] rawBytes = Convert.FromBase64String(b64!);
            var alc = new CollectibleEvalContext();
            try
            {
                using var ms = new MemoryStream(rawBytes);
                Assembly asm = alc.LoadFromStream(ms);
                Type? entryType = asm.GetType("SdvEvalDynamic.EvalEntry");
                MethodInfo? execMethod = entryType?.GetMethod("Execute", BindingFlags.Public | BindingFlags.Static);
                if (execMethod == null)
                    return new JObject { ["ok"] = false, ["error"] = "EvalEntry.Execute not found in compiled snippet." };

                object? val = execMethod.Invoke(null, new object?[] { Helper, Monitor });
                var jsonSettings = new JsonSerializerSettings
                {
                    ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
                    MaxDepth = 5,
                    Error = (s, args) => { args.ErrorContext.Handled = true; }
                };

                JToken serialized;
                if (val == null)
                    serialized = JValue.CreateNull();
                else if (val is string || val.GetType().IsPrimitive || val is decimal)
                    serialized = JToken.FromObject(val);
                else
                    serialized = JToken.Parse(JsonConvert.SerializeObject(val, jsonSettings));

                return new JObject
                {
                    ["ok"] = true,
                    ["resultType"] = val?.GetType().FullName ?? "null",
                    ["result"] = serialized
                };
            }
            catch (TargetInvocationException tie) when (tie.InnerException != null)
            {
                return new JObject
                {
                    ["ok"] = false,
                    ["error"] = tie.InnerException.Message,
                    ["exceptionType"] = tie.InnerException.GetType().FullName,
                    ["stack"] = tie.InnerException.ToString()
                };
            }
            finally
            {
                alc.Unload();
            }
        }

        private JObject HandleConsoleCommand(JObject req)
        {
            string? rawCmd = req.Value<string>("command");
            if (string.IsNullOrWhiteSpace(rawCmd))
                return new JObject { ["ok"] = false, ["error"] = "Empty console command." };

            try
            {
                Assembly smapiAsm = typeof(Mod).Assembly;
                Type? sCoreType = smapiAsm.GetType("StardewModdingAPI.Framework.SCore");
                PropertyInfo? instProp = sCoreType?.GetProperty("Instance", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
                object? sCore = instProp?.GetValue(null);
                FieldInfo? cmdMgrField = sCoreType?.GetField("CommandManager", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                object? cmdMgr = cmdMgrField?.GetValue(sCore);

                if (cmdMgr != null)
                {
                    FieldInfo? rawQueueField = sCoreType?.GetField("RawCommandQueue", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                    object? rawQueue = rawQueueField?.GetValue(sCore);
                    MethodInfo? addMethod = rawQueue?.GetType().GetMethod("Add", new[] { typeof(string) })
                                         ?? rawQueue?.GetType().GetMethod("Enqueue", new[] { typeof(string) });
                    if (rawQueue != null && addMethod != null)
                    {
                        addMethod.Invoke(rawQueue, new object[] { rawCmd! });
                        return new JObject { ["ok"] = true, ["queuedCommand"] = rawCmd };
                    }

                    var parts = rawCmd!.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    MethodInfo? trigger = cmdMgr.GetType().GetMethod("Trigger", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (trigger != null && parts.Length > 0)
                    {
                        bool handled = (bool)(trigger.Invoke(cmdMgr, new object[] { parts[0], parts.Skip(1).ToArray() }) ?? false);
                        return new JObject { ["ok"] = handled, ["command"] = parts[0], ["handled"] = handled };
                    }
                }

                if (rawCmd!.StartsWith("debug ", StringComparison.OrdinalIgnoreCase))
                {
                    string debugSub = rawCmd.Substring(6).Trim();
                    Game1.game1.parseDebugInput(debugSub);
                    return new JObject { ["ok"] = true, ["executedDebug"] = debugSub };
                }

                return new JObject { ["ok"] = false, ["error"] = "Could not locate SMAPI CommandManager queue." };
            }
            catch (Exception ex)
            {
                return new JObject { ["ok"] = false, ["error"] = ex.Message };
            }
        }

        private JObject HandleLoadSave(JObject req)
        {
            string? saveFolder = req.Value<string>("save");
            if (string.IsNullOrWhiteSpace(saveFolder))
                return new JObject { ["ok"] = false, ["error"] = "Missing `save` folder name." };

            string savesRoot = Constants.SavesPath;
            string savePath = Path.Combine(savesRoot, saveFolder!);
            if (!Directory.Exists(savePath))
                return new JObject { ["ok"] = false, ["error"] = $"Save folder `{savePath}` does not exist." };

            if (Context.IsWorldReady)
            {
                _pendingAutoLoadSave = saveFolder;
                _autoLoadWaitTicks = 0;
                Game1.ExitToTitle();
                return new JObject { ["ok"] = true, ["message"] = $"Returning to title and auto-loading `{saveFolder}`..." };
            }

            SaveGame.Load(saveFolder!);
            Game1.exitActiveMenu();
            return new JObject { ["ok"] = true, ["message"] = $"Loading save `{saveFolder}`..." };
        }

        /// <summary>
        /// Loads or initializes the dedicated reusable test save slot `SdvDevTest_999999999`.
        /// Unlike pure saveOnNewDay=false sessions where `Constants.CurrentSavePath` is null (which crashes SVE/SpaceCore/JsonAssets),
        /// this creates a single dedicated test folder on disk so `Constants.CurrentSavePath` is always valid while never touching personal saves!
        /// </summary>
        private void LoadOrCreateDedicatedTestWorld(string farmerName, string farmName, bool forceReset)
        {
            string dedicatedDir = Path.Combine(Constants.SavesPath, DedicatedTestSaveFolder);
            string saveInfoFile = Path.Combine(dedicatedDir, "SaveGameInfo");

            if (forceReset && Directory.Exists(dedicatedDir))
            {
                try { Directory.Delete(dedicatedDir, recursive: true); } catch { }
            }

            if (!forceReset && File.Exists(saveInfoFile))
            {
                Monitor.Log($"Loading existing dedicated test save `{DedicatedTestSaveFolder}`...", LogLevel.Info);
                TitleMenu.subMenu = null;
                SaveGame.Load(DedicatedTestSaveFolder);
                Game1.exitActiveMenu();
                return;
            }

            if (Directory.Exists(dedicatedDir) && !File.Exists(saveInfoFile))
            {
                // Clean any partial empty folder so SaveGame.Save() doesn't suffix `2` onto farmName
                try { Directory.Delete(dedicatedDir, recursive: true); } catch { }
            }

            Monitor.Log($"Creating dedicated reusable test save `{DedicatedTestSaveFolder}` (`{farmerName}` / `{farmName} Farm`)...", LogLevel.Info);

            Game1.uniqueIDForThisGame = DedicatedTestUniqueId;
            Game1.player.Name = farmerName;
            Game1.player.displayName = farmerName;
            Game1.player.farmName.Value = farmName;
            Game1.player.favoriteThing.Value = "Modding";
            Game1.player.isCustomized.Value = true;
            Game1.whichFarm = Farm.default_layout;

            TitleMenu.subMenu = null;
            Game1.game1.loadForNewGame();
            Game1.uniqueIDForThisGame = DedicatedTestUniqueId;

            // saveOnNewDay = true ensures Game1.NewDay(0f) writes SaveGameInfo & save XML BEFORE SMAPI's SaveLoaded event fires!
            Game1.saveOnNewDay = true;
            Game1.player.eventsSeen.Add("60367");
            Game1.player.currentLocation = Utility.getHomeOfFarmer(Game1.player);
            Game1.player.Position = new Vector2(9f, 9f) * 64f;
            Game1.player.isInBed.Value = true;
            Game1.NewDay(0f);
            Game1.exitActiveMenu();
            Game1.setGameMode(3);
        }

        private static readonly FieldInfo? NewDayTaskField =
            typeof(Game1).GetField("_newDayTask", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);

        private void TickDayAdvanceJob()
        {
            var job = _activeDayAdvanceJob;
            if (job == null)
                return;

            try
            {
                bool taskBusy = IsAnyLocalScreenBusyWithNewDay();

                if (job.InTransition)
                {
                    job.WaitTicks++;
                    // 分屏/联机模式下所有分屏都会弹 ShippingMenu，必须逐屏自动点掉 okButton 才能通过 newDaySync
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
                    Game1.saveOnNewDay = job.OriginalSaveOnNewDay;
                    _activeDayAdvanceJob = null;
                    job.Tcs.TrySetResult(new JObject
                    {
                        ["ok"] = true,
                        ["advancedDays"] = job.TotalDays,
                        ["date"] = $"Year {Game1.year} {Game1.currentSeason} {Game1.dayOfMonth}",
                        ["timeOfDay"] = Game1.timeOfDay,
                        ["weather"] = Game1.netWorldState?.Value?.GetWeatherForLocation("Default")?.Weather,
                        ["applied"] = job.ChangesSummary
                    });
                    return;
                }

                if (!taskBusy && !Game1.newDay && Context.IsWorldReady && Game1.player != null)
                {
                    // 本地分屏模式下必须让全部分屏实例一起进入睡眠并调用 NewDay(0f)，否则主屏会在 newDaySync.barrier("start") 永久卡死
                    TriggerNewDayAcrossAllLocalScreens(job.SaveOnNewDay);
                    job.InTransition = true;
                    job.WaitTicks = 0;
                }
            }
            catch (Exception ex)
            {
                Game1.saveOnNewDay = job.OriginalSaveOnNewDay;
                _activeDayAdvanceJob = null;
                job.Tcs.TrySetResult(new JObject
                {
                    ["ok"] = false,
                    ["error"] = $"Day advance failed: {ex.Message}",
                    ["stack"] = ex.ToString()
                });
            }
        }
    }
}
