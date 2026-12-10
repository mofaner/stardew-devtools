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
        private JObject HandleInteract(JObject req)
        {
            if (!Context.IsWorldReady || Game1.player == null || Game1.currentLocation == null)
                return new JObject { ["ok"] = false, ["error"] = "World interaction requires `inWorld=true`." };

            Farmer who = Game1.player;
            GameLocation loc = Game1.currentLocation;
            string mode = req.Value<string>("mode")?.ToLowerInvariant() ?? "right_click";
            int? rx = req.Value<int?>("x");
            int? ry = req.Value<int?>("y");

            // Default to the tile directly in front of the player if x,y omitted!
            Point targetPt;
            if (rx.HasValue && ry.HasValue)
            {
                targetPt = new Point(rx.Value, ry.Value);
            }
            else
            {
                Vector2 grab = who.GetGrabTile();
                targetPt = new Point((int)grab.X, (int)grab.Y);
            }

            int x = targetPt.X;
            int y = targetPt.Y;
            Vector2 tileVec = new Vector2(x, y);
            bool moveAdjacent = req.Value<bool?>("moveAdjacent") ?? true;

            if (moveAdjacent && (Math.Abs(who.TilePoint.X - x) > 1 || Math.Abs(who.TilePoint.Y - y) > 1 || (who.TilePoint.X == x && who.TilePoint.Y == y)))
            {
                PositionPlayerAdjacentToTile(loc, who, x, y);
            }
            else
            {
                FacePlayerTowardTile(who, x, y);
            }

            switch (mode)
            {
                case "place":
                {
                    string? itemSpec = req.Value<string>("item")?.Trim();
                    if (string.IsNullOrWhiteSpace(itemSpec))
                        return new JObject { ["ok"] = false, ["error"] = "Missing `--place <ItemId>`." };

                    var (itemId, count, quality) = ParseItemSpec(itemSpec!);
                    Item? created = ItemRegistry.Create(itemId, count, quality, allowNull: true);
                    if (created == null)
                        return new JObject { ["ok"] = false, ["error"] = $"Could not resolve item `{itemId}` via `ItemRegistry.Create`." };

                    if (!(created is SObject sObj))
                        return new JObject { ["ok"] = false, ["error"] = $"Item `{created.QualifiedItemId}` ({created.GetType().Name}) is not a placeable `StardewValley.Object`." };

                    bool placed = sObj.placementAction(loc, x * 64, y * 64, who);
                    loc.objects.TryGetValue(tileVec, out var placedObj);

                    return new JObject
                    {
                        ["ok"] = placed,
                        ["mode"] = "place",
                        ["placed"] = placed,
                        ["location"] = loc.NameOrUniqueName,
                        ["tile"] = new JObject { ["x"] = x, ["y"] = y },
                        ["objectAtTile"] = SummarizeWorldObject(placedObj)
                    };
                }

                case "drop_in":
                {
                    string? itemSpec = req.Value<string>("item")?.Trim();
                    if (string.IsNullOrWhiteSpace(itemSpec))
                        return new JObject { ["ok"] = false, ["error"] = "Missing `--drop-in <ItemId[:count[:quality]]>`." };

                    var (itemId, count, quality) = ParseItemSpec(itemSpec!);
                    Item? dropItem = ItemRegistry.Create(itemId, count, quality, allowNull: true);
                    if (dropItem == null)
                        return new JObject { ["ok"] = false, ["error"] = $"Could not resolve input item `{itemId}`." };

                    // Ensure item is temporarily in Farmer's active slot if 1.6 MachineDataUtility deducts from Farmer inventory!
                    int injectedSlot = -1;
                    int prevToolIdx = who.CurrentToolIndex;
                    for (int i = 0; i < who.Items.Count; i++)
                    {
                        if (who.Items[i] == null)
                        {
                            who.Items[i] = dropItem;
                            who.CurrentToolIndex = i;
                            injectedSlot = i;
                            break;
                        }
                    }

                    bool accepted = false;
                    SObject? machineObj = null;
                    string? targetDesc = null;

                    try
                    {
                        if (loc.objects.TryGetValue(tileVec, out machineObj) && machineObj != null)
                        {
                            targetDesc = $"{machineObj.QualifiedItemId} ({machineObj.DisplayName})";
                            accepted = machineObj.performObjectDropInAction(dropItem, probe: false, who);
                        }
                        else
                        {
                            var bld = loc.getBuildingAt(tileVec);
                            if (bld != null)
                            {
                                targetDesc = $"Building:{bld.buildingType.Value}";
                                accepted = bld.performActiveObjectDropInAction(who, probe: false);
                            }
                            else
                            {
                                return new JObject { ["ok"] = false, ["error"] = $"No machine object or building found at ({x},{y}) in `{loc.NameOrUniqueName}`." };
                            }
                        }
                    }
                    finally
                    {
                        // Clean up temporary slot if unconsumed or restore tool index
                        if (injectedSlot >= 0)
                        {
                            if (!accepted || (who.Items[injectedSlot] != null && who.Items[injectedSlot].Stack <= 0))
                                who.Items[injectedSlot] = null;
                            else if (accepted && ReferenceEquals(who.Items[injectedSlot], dropItem) && dropItem.Stack == count)
                            {
                                // Legacy C# machine that didn't consume from who.Items directly: clean temporary slot
                                who.Items[injectedSlot] = null;
                            }
                        }
                        who.CurrentToolIndex = prevToolIdx;
                    }

                    return new JObject
                    {
                        ["ok"] = accepted,
                        ["mode"] = "drop_in",
                        ["accepted"] = accepted,
                        ["inputItem"] = $"{dropItem.QualifiedItemId}x{count}",
                        ["target"] = targetDesc,
                        ["tile"] = new JObject { ["x"] = x, ["y"] = y },
                        ["machineStateAfter"] = SummarizeWorldObject(machineObj)
                    };
                }

                case "use_tool":
                {
                    string? toolSpec = req.Value<string>("tool")?.Trim();
                    if (string.IsNullOrWhiteSpace(toolSpec))
                        return new JObject { ["ok"] = false, ["error"] = "Missing `--use-tool <Hoe|Pickaxe|Axe|WateringCan|Scythe|ItemId>`." };

                    int power = Math.Max(1, req.Value<int?>("power") ?? 1);
                    Tool? tool = ResolveOrCreateTool(who, toolSpec!);
                    if (tool == null)
                        return new JObject { ["ok"] = false, ["error"] = $"Could not resolve tool `{toolSpec}`." };

                    if (tool is WateringCan wc && wc.WaterLeft <= 0)
                        wc.WaterLeft = wc.waterCanMax;

                    int px = x * 64 + 32;
                    int py = y * 64 + 32;
                    who.lastClick = new Vector2(px, py);

                    if (tool is MeleeWeapon weapon && !weapon.isScythe())
                    {
                        weapon.DoDamage(loc, x * 64, y * 64, who.FacingDirection, power, who);
                    }
                    else
                    {
                        tool.DoFunction(loc, px, py, power, who);
                    }

                    loc.objects.TryGetValue(tileVec, out var objAfter);
                    loc.terrainFeatures.TryGetValue(tileVec, out var tfAfter);
                    string? tfDesc = tfAfter != null
                        ? (tfAfter is HoeDirt hd ? $"HoeDirt(state={hd.state.Value}, crop={hd.crop?.indexOfHarvest.Value})" : tfAfter.GetType().Name)
                        : null;

                    return new JObject
                    {
                        ["ok"] = true,
                        ["mode"] = "use_tool",
                        ["tool"] = tool.Name,
                        ["location"] = loc.NameOrUniqueName,
                        ["tile"] = new JObject { ["x"] = x, ["y"] = y },
                        ["terrainFeatureAfter"] = tfDesc,
                        ["objectAfter"] = SummarizeWorldObject(objAfter)
                    };
                }

                case "right_click":
                default:
                {
                    var beforeCounts = SnapshotInventoryCounts(who);
                    loc.objects.TryGetValue(tileVec, out var objBefore);

                    var xLoc = new xTile.Dimensions.Location(x, y);
                    bool handled = loc.checkAction(xLoc, Game1.viewport, who);
                    if (!handled && objBefore != null)
                    {
                        handled = objBefore.checkForAction(who, justCheckingForActivity: false);
                    }

                    var afterCounts = SnapshotInventoryCounts(who);
                    var deltaArr = new JArray();
                    foreach (var kv in afterCounts)
                    {
                        beforeCounts.TryGetValue(kv.Key, out int prev);
                        if (kv.Value != prev)
                            deltaArr.Add($"{(kv.Value > prev ? "+" : "")}{kv.Value - prev} {kv.Key}");
                    }
                    foreach (var kv in beforeCounts)
                    {
                        if (!afterCounts.ContainsKey(kv.Key))
                            deltaArr.Add($"-{kv.Value} {kv.Key}");
                    }

                    loc.objects.TryGetValue(tileVec, out var objAfter);
                    IClickableMenu? menuAfter = Game1.activeClickableMenu;

                    return new JObject
                    {
                        ["ok"] = true,
                        ["mode"] = "right_click",
                        ["handled"] = handled,
                        ["location"] = loc.NameOrUniqueName,
                        ["playerTile"] = new JObject { ["x"] = who.TilePoint.X, ["y"] = who.TilePoint.Y, ["facing"] = who.FacingDirection },
                        ["targetTile"] = new JObject { ["x"] = x, ["y"] = y },
                        ["activeMenuAfter"] = menuAfter?.GetType().FullName,
                        ["dialogueAfter"] = (menuAfter as DialogueBox)?.getCurrentString(),
                        ["inventoryDelta"] = deltaArr,
                        ["objectStateAfter"] = SummarizeWorldObject(objAfter)
                    };
                }
            }
        }

        private static JObject? SummarizeWorldObject(SObject? obj)
        {
            if (obj == null)
                return null;
            return new JObject
            {
                ["qualifiedItemId"] = obj.QualifiedItemId,
                ["name"] = obj.Name,
                ["displayName"] = obj.DisplayName,
                ["readyForHarvest"] = obj.readyForHarvest.Value,
                ["minutesUntilReady"] = obj.MinutesUntilReady,
                ["heldObject"] = obj.heldObject.Value?.QualifiedItemId,
                ["heldObjectName"] = obj.heldObject.Value?.DisplayName,
                ["heldStack"] = obj.heldObject.Value?.Stack
            };
        }

        private static Dictionary<string, int> SnapshotInventoryCounts(Farmer who)
        {
            var dict = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var it in who.Items)
            {
                if (it == null) continue;
                string key = $"{it.QualifiedItemId} ({it.DisplayName})";
                dict.TryGetValue(key, out int cur);
                dict[key] = cur + it.Stack;
            }
            return dict;
        }

        private static (string ItemId, int Count, int Quality) ParseItemSpec(string spec)
        {
            var parts = spec.Split(':');
            string id = parts[0].Trim();
            int count = parts.Length >= 2 && int.TryParse(parts[1], out int c) ? Math.Max(1, c) : 1;
            int qual = parts.Length >= 3 && int.TryParse(parts[2], out int q) ? q : 0;
            return (id, count, qual);
        }

        private static Tool? ResolveOrCreateTool(Farmer who, string spec)
        {
            // 精确匹配类型名/物品名/QualifiedItemId（禁用 `IndexOf` 子串匹配，避免背包里 `Pickaxe` 排在 `Axe` 前导致 `--use-tool Axe` 误命中 `Pickaxe`，也防止缩写绕过）
            bool wantsScythe = spec.Equals("scythe", StringComparison.OrdinalIgnoreCase);
            var fromInv = who.Items.OfType<Tool>().FirstOrDefault(t =>
                t.GetType().Name.Equals(spec, StringComparison.OrdinalIgnoreCase) ||
                t.Name.Equals(spec, StringComparison.OrdinalIgnoreCase) ||
                t.QualifiedItemId.Equals(spec, StringComparison.OrdinalIgnoreCase) ||
                (wantsScythe && t is MeleeWeapon mw && mw.isScythe()));
            if (fromInv != null)
                return fromInv;

            return spec.ToLowerInvariant() switch
            {
                "hoe" => new Hoe(),
                "pickaxe" => new Pickaxe(),
                "axe" => new Axe(),
                "wateringcan" => new WateringCan(),
                "scythe" => ItemRegistry.Create("(W)47", allowNull: true) as Tool,
                _ => ItemRegistry.Create(spec, allowNull: true) as Tool
            };
        }

        private static void PositionPlayerAdjacentToTile(GameLocation loc, Farmer who, int tx, int ty)
        {
            // Candidate standing tiles around (tx, ty): South facing Up(0), North facing Down(2), West facing Right(1), East facing Left(3)
            var candidates = new (int X, int Y, int Facing)[]
            {
                (tx, ty + 1, 0),
                (tx, ty - 1, 2),
                (tx - 1, ty, 1),
                (tx + 1, ty, 3)
            };

            foreach (var c in candidates)
            {
                if (!loc.isWaterTile(c.X, c.Y) && loc.isTilePassable(new xTile.Dimensions.Location(c.X, c.Y), Game1.viewport))
                {
                    who.setTileLocation(new Vector2(c.X, c.Y));
                    who.FacingDirection = c.Facing;
                    return;
                }
            }

            who.setTileLocation(new Vector2(tx, ty + 1));
            who.FacingDirection = 0;
        }

        private static void FacePlayerTowardTile(Farmer who, int tx, int ty)
        {
            int dx = tx - who.TilePoint.X;
            int dy = ty - who.TilePoint.Y;
            if (Math.Abs(dx) >= Math.Abs(dy))
            {
                if (dx > 0) who.FacingDirection = 1;
                else if (dx < 0) who.FacingDirection = 3;
            }
            else
            {
                if (dy > 0) who.FacingDirection = 2;
                else if (dy < 0) who.FacingDirection = 0;
            }
        }

        private JObject HandleEventPlay(JObject req)
        {
            if (!Context.IsWorldReady || Game1.player == null)
                return new JObject { ["ok"] = false, ["error"] = "Event sandbox requires `inWorld=true`." };

            string mode = req.Value<string>("mode")?.ToLowerInvariant() ?? "play";

            if (mode == "status")
            {
                var ev = Game1.CurrentEvent;
                if (ev == null)
                    return new JObject { ["ok"] = true, ["eventActive"] = false, ["eventUp"] = Game1.eventUp };

                var actors = new JArray();
                if (ev.actors != null)
                {
                    foreach (var a in ev.actors)
                    {
                        actors.Add(new JObject
                        {
                            ["name"] = a.Name,
                            ["tileX"] = a.TilePoint.X,
                            ["tileY"] = a.TilePoint.Y,
                            ["facing"] = a.FacingDirection
                        });
                    }
                }

                return new JObject
                {
                    ["ok"] = true,
                    ["eventActive"] = true,
                    ["id"] = ev.id,
                    ["isFestival"] = ev.isFestival,
                    ["currentCommandIndex"] = ev.CurrentCommand,
                    ["totalCommands"] = ev.eventCommands?.Length ?? 0,
                    ["currentCommand"] = ev.GetCurrentCommand(),
                    ["skippable"] = ev.skippable,
                    ["skipped"] = ev.skipped,
                    ["activeDialogue"] = (Game1.activeClickableMenu as DialogueBox)?.getCurrentString(),
                    ["actors"] = actors
                };
            }

            if (mode == "skip")
            {
                var ev = Game1.CurrentEvent;
                if (ev == null)
                    return new JObject { ["ok"] = true, ["message"] = "No active event to skip." };

                Game1.exitActiveMenu();
                if (ev.skippable)
                    ev.skipEvent();
                else
                    ev.exitEvent();

                return new JObject { ["ok"] = true, ["skippedEventId"] = ev.id };
            }

            if (mode == "step")
            {
                if (Game1.activeClickableMenu is DialogueBox db)
                {
                    db.receiveLeftClick(db.xPositionOnScreen + 40, db.yPositionOnScreen + 40, playSound: true);
                    return new JObject { ["ok"] = true, ["stepped"] = "dialogue_click", ["currentCommand"] = Game1.CurrentEvent?.GetCurrentCommand() };
                }

                var ev = Game1.CurrentEvent;
                if (ev == null)
                    return new JObject { ["ok"] = false, ["error"] = "No active event to step." };

                ev.CurrentCommand++;
                return new JObject
                {
                    ["ok"] = true,
                    ["stepped"] = "increment_command",
                    ["currentCommandIndex"] = ev.CurrentCommand,
                    ["currentCommand"] = ev.GetCurrentCommand()
                };
            }

            string locName = req.Value<string>("location") ?? Game1.currentLocation?.NameOrUniqueName ?? "Town";
            GameLocation? loc = FindLocationFlexible(locName);
            if (loc == null)
                return new JObject { ["ok"] = false, ["error"] = $"Location `{locName}` not found." };

            string? rawScript = req.Value<string>("script");
            string? eventId = req.Value<string>("eventId");
            bool keepSeen = req.Value<bool?>("keepSeen") == true;

            if (string.IsNullOrWhiteSpace(rawScript))
            {
                if (string.IsNullOrWhiteSpace(eventId))
                    return new JObject { ["ok"] = false, ["error"] = "Provide either `eventId` or raw `script`." };

                string assetPath = $"Data/Events/{loc.Name}";
                Dictionary<string, string> eventsDict;
                try
                {
                    eventsDict = Helper.GameContent.Load<Dictionary<string, string>>(assetPath);
                }
                catch (Exception ex)
                {
                    return new JObject { ["ok"] = false, ["error"] = $"Could not load `{assetPath}`: {ex.Message}" };
                }

                string? matchedKey = eventsDict.Keys.FirstOrDefault(k =>
                    k.Equals(eventId, StringComparison.OrdinalIgnoreCase) ||
                    k.StartsWith(eventId + "/", StringComparison.OrdinalIgnoreCase));

                if (matchedKey == null)
                {
                    return new JObject
                    {
                        ["ok"] = false,
                        ["error"] = $"Event ID `{eventId}` not found in `{assetPath}` (available count: {eventsDict.Count})."
                    };
                }

                rawScript = eventsDict[matchedKey];
                if (!keepSeen)
                {
                    Game1.player.eventsSeen.Remove(eventId!);
                }
            }

            // Exit any prior event/menu cleanly first
            Game1.exitActiveMenu();
            if (Game1.CurrentEvent != null)
            {
                Game1.CurrentEvent.exitEvent();
                Game1.eventUp = false;
            }

            if (Game1.currentLocation != loc)
            {
                Point safe = FindSafeLandingTile(loc);
                Game1.player.currentLocation = loc;
                Game1.currentLocation = loc;
                Game1.player.setTileLocation(new Vector2(safe.X, safe.Y));
                loc.resetForPlayerEntry();
            }

            string effectiveId = string.IsNullOrWhiteSpace(eventId) ? "sdv_dev_preview" : eventId!;
            var newEvt = new Event(rawScript!, $"Data/Events/{loc.Name}", effectiveId, Game1.player);
            loc.startEvent(newEvt);

            return new JObject
            {
                ["ok"] = true,
                ["location"] = loc.NameOrUniqueName,
                ["eventId"] = effectiveId,
                ["commandCount"] = newEvt.eventCommands?.Length ?? 0,
                ["firstCommand"] = newEvt.GetCurrentCommand()
            };
        }

        private JObject? HandleWorldControl(JObject req, TaskCompletionSource<JObject>? tcs)
        {
            if (!Context.IsWorldReady || Game1.player == null)
                return new JObject { ["ok"] = false, ["error"] = "World control requires `inWorld=true`." };

            var applied = new JArray();

            // 1. Season / Day / Year
            bool dateMutated = false;
            string? seasonStr = req.Value<string>("season")?.Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(seasonStr))
            {
                if (Enum.TryParse<Season>(seasonStr, ignoreCase: true, out var parsedSeason))
                {
                    Game1.season = parsedSeason;
                    Game1.setGraphicsForSeason();
                    dateMutated = true;
                    applied.Add($"season={Game1.currentSeason}");
                }
                else
                {
                    return new JObject { ["ok"] = false, ["error"] = $"Invalid season `{seasonStr}` (expected spring, summer, fall, winter)." };
                }
            }

            int? dayVal = req.Value<int?>("day");
            if (dayVal.HasValue)
            {
                Game1.dayOfMonth = Math.Max(1, Math.Min(28, dayVal.Value));
                dateMutated = true;
                applied.Add($"day={Game1.dayOfMonth}");
            }

            int? yearVal = req.Value<int?>("year");
            if (yearVal.HasValue && yearVal.Value >= 1)
            {
                Game1.year = yearVal.Value;
                dateMutated = true;
                applied.Add($"year={Game1.year}");
            }

            // 【当初为什么要在这里同步刷新节日与天气图标状态】：
            // 当存档原本停在节日当天（如春 13 复活节、秋 16 展览会）时，`Game1.weatherIcon` 会被设为 `1`（代表右上角时钟显示节日小旗）。
            // 如果此时用 `world --day 9 --time ...` 直接跳到非节日日期却没调 `Game1.updateWeatherIcon()`，
            // 下方 `performTenMinuteClockUpdate()` 看到残留的 `weatherIcon == 1` 就会去硬读不存在的 `Data\Festivals\spring9.xnb` 崩溃报错！
            if (dateMutated)
            {
                Game1.whereIsTodaysFest = null;
                try { Game1.UpdatePassiveFestivalStates(); } catch { }
                Game1.updateWeatherIcon();
            }

            // 2. Weather (1.6 LocationWeather + ApplyWeatherForNewDay) — 先于 `--time` 执行，确保时钟刷新时已处于目标天气与图标状态
            string? weatherRaw = req.Value<string>("weather")?.Trim();
            if (!string.IsNullOrEmpty(weatherRaw))
            {
                string? wId = weatherRaw!.ToLowerInvariant() switch
                {
                    "sun" => "Sun",
                    "rain" => "Rain",
                    "storm" => "Storm",
                    "wind" => "Wind",
                    "snow" => "Snow",
                    "greenrain" => "GreenRain",
                    _ => null
                };
                if (wId == null)
                {
                    return new JObject { ["ok"] = false, ["error"] = $"Invalid `--weather {weatherRaw}` (expected `sun`, `rain`, `storm`, `wind`, `snow`, or `greenrain`)." };
                }

                string ctxId = Game1.currentLocation?.GetLocationContextId() ?? "Default";
                foreach (var targetCtx in new[] { "Default", ctxId }.Distinct())
                {
                    var lw = Game1.netWorldState.Value.GetWeatherForLocation(targetCtx);
                    lw.WeatherForTomorrow = wId;
                    lw.InitializeDayWeather();
                    // 【关键引擎细节】：原版 `LocationWeather.InitializeDayWeather()` 只赋 `Weather = WeatherForTomorrow`，
                    // 并把 `IsRaining`/`IsLightning`/`IsSnowing`/`IsDebrisWeather`/`IsGreenRain` 全部清为 `false`！
                    // 必须参照 `LocationWeather.UpdateDailyWeather` 同步置位对应的 NetBool，否则 `Game1.ApplyWeatherForNewDay()` 与 `IsRainingHere()` 全为 false、一滴雨都不会下！
                    switch (wId)
                    {
                        case "Rain":
                            lw.IsRaining = true;
                            break;
                        case "Storm":
                            lw.IsRaining = true;
                            lw.IsLightning = true;
                            break;
                        case "GreenRain":
                            lw.IsGreenRain = true; // setter 内部自动同时置 IsRaining = true
                            break;
                        case "Wind":
                            lw.IsDebrisWeather = true;
                            break;
                        case "Snow":
                            lw.IsSnowing = true;
                            break;
                    }
                }
                Game1.ApplyWeatherForNewDay();
                Game1.updateWeatherIcon();
                try { Game1.updateRaindropPosition(); } catch { }

                // 切回晴天且未显式传 flash 时，自动清除当前分屏残留的雷电闪烁定格
                if (wId == "Sun" && (req["flash"] == null || req["flash"]!.Type == JTokenType.Null))
                {
                    _pinnedFlashByScreen.Remove(Context.ScreenId);
                    Game1.flashAlpha = 0f;
                }
                applied.Add($"weather={wId}");
            }

            // 2.5 Lightning Flash (`--flash <0..1>` | `--flash off`) — 定格雷暴闪电瞬间（按分屏 instanceId 隔离维持，防 0.1f/frame 衰减）
            JToken? flashTok = req["flash"];
            if (flashTok != null && flashTok.Type != JTokenType.Null)
            {
                string rawFlash = flashTok.ToString().Trim();
                if (rawFlash.Equals("off", StringComparison.OrdinalIgnoreCase))
                {
                    _pinnedFlashByScreen.Remove(Context.ScreenId);
                    Game1.flashAlpha = 0f;
                    applied.Add("flash=0");
                }
                else if (float.TryParse(rawFlash, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedFlash))
                {
                    if (parsedFlash <= 0.001f)
                    {
                        _pinnedFlashByScreen.Remove(Context.ScreenId);
                        Game1.flashAlpha = 0f;
                        applied.Add("flash=0");
                    }
                    else
                    {
                        float clampedFlash = Math.Clamp(parsedFlash, 0f, 1.5f);
                        _pinnedFlashByScreen[Context.ScreenId] = clampedFlash;
                        Game1.flashAlpha = clampedFlash;
                        applied.Add($"flash={clampedFlash:0.##}");
                    }
                }
                else
                {
                    return new JObject { ["ok"] = false, ["error"] = $"Invalid `--flash` value `{rawFlash}` (expected `0..1`, e.g. `0.95`, or `off`)." };
                }
            }

            // 3. Time of day
            int? timeVal = req.Value<int?>("time");
            if (timeVal.HasValue)
            {
                // 二次兜底：若此前外部代码把 weatherIcon 留在了 1（节日）但当天并非节日，立即纠正图标避免加载假节日 XNB
                if (Game1.weatherIcon == 1 && !Utility.isFestivalDay())
                {
                    Game1.whereIsTodaysFest = null;
                    Game1.updateWeatherIcon();
                }

                int clamped = Math.Max(600, Math.Min(2600, timeVal.Value));
                Game1.timeOfDay = Utility.ModifyTime(clamped, -10);
                Game1.performTenMinuteClockUpdate();
                Game1.timeOfDay = clamped;
                Game1.gameTimeInterval = 0;
                applied.Add($"time={Game1.timeOfDay}");
            }

            // 4. Money
            int? moneyVal = req.Value<int?>("money");
            if (moneyVal.HasValue)
            {
                Game1.player.Money = Math.Max(0, moneyVal.Value);
                applied.Add($"money={Game1.player.Money}");
            }

            // 5. Friendship (`NPC:Points`, e.g. `Abigail:1000`)
            string? friendSpec = req.Value<string>("friendship");
            if (!string.IsNullOrWhiteSpace(friendSpec))
            {
                var parts = friendSpec!.Split(':');
                if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int pts))
                {
                    return new JObject { ["ok"] = false, ["error"] = $"Invalid `--friendship {friendSpec}` (expected `<NpcName>:<Points>`, e.g. `Abigail:1000`)." };
                }
                string npcName = parts[0].Trim();
                if (!Game1.player.friendshipData.TryGetValue(npcName, out var fData))
                {
                    fData = new Friendship(pts);
                    Game1.player.friendshipData[npcName] = fData;
                }
                else
                {
                    fData.Points = pts;
                }
                applied.Add($"friendship[{npcName}]={pts}");
            }

            // 6. Add Item via 1.6 ItemRegistry.Create (`(O)74:5:4` or `74`)
            string? itemSpec = req.Value<string>("addItem");
            if (!string.IsNullOrWhiteSpace(itemSpec))
            {
                var parts = itemSpec!.Split(':');
                string itemId = parts[0].Trim();
                int count = parts.Length >= 2 && int.TryParse(parts[1], out int ic) ? Math.Max(1, ic) : 1;
                int quality = parts.Length >= 3 && int.TryParse(parts[2], out int iq) ? iq : 0;

                Item? created = ItemRegistry.Create(itemId, count, quality, allowNull: true);
                if (created == null)
                    return new JObject { ["ok"] = false, ["error"] = $"Item `{itemId}` could not be resolved by `ItemRegistry.Create`." };

                Game1.player.addItemToInventoryBool(created);
                applied.Add($"addedItem={created.QualifiedItemId}x{count}(q={quality})");
            }

            // 7. Mailbox injection
            string? mailId = req.Value<string>("mail")?.Trim();
            if (!string.IsNullOrEmpty(mailId))
            {
                if (!Game1.player.mailbox.Contains(mailId!))
                    Game1.player.mailbox.Add(mailId!);
                applied.Add($"mailbox+={mailId}");
            }

            // 7.5 Camera Zoom (`--zoom <0.35..3.0>`)
            // 【当初为什么要原生封装 `--zoom`】：
            // 以往手写 `eval` 只改 `Game1.options.desiredBaseZoomLevel = 0.8f` 却没调用 `SetWindowSize` 重建 `Game1.screen` 离屏缓冲，
            // 会导致 `Game1.viewport` 与 `Game1.screen` 尺寸失配，在画面右侧 `uv.x > 0.8` 处撕裂出一条假竖线，误导着色器排查！
            float? zoomReq = req.Value<float?>("zoom");
            if (zoomReq.HasValue && zoomReq.Value > 0.05f)
            {
                ApplyCameraZoomAndRebuildScreen(zoomReq.Value);
                applied.Add($"zoom={Game1.options.zoomLevel:0.##} (screen={Game1.game1.screen?.Width}x{Game1.game1.screen?.Height})");
            }

            // 8. Multi-day overnight pipeline (`--advance-days N`)
            int advDays = req.Value<int?>("advanceDays") ?? 0;
            if (advDays > 0 && tcs != null)
            {
                if (_activeDayAdvanceJob != null)
                    return new JObject { ["ok"] = false, ["error"] = "Another day-advance operation is already in progress." };

                bool saveFlag = false;
                _activeDayAdvanceJob = new PendingDayAdvanceJob(
                    Math.Min(56, advDays),
                    saveFlag,
                    Game1.saveOnNewDay,
                    applied,
                    tcs);
                return null; // Completed asynchronously across UpdateTicked frames!
            }

            string curCtxId = Game1.currentLocation?.GetLocationContextId() ?? "Default";
            bool hasPinnedFlash = _pinnedFlashByScreen.TryGetValue(Context.ScreenId, out float pinnedFlashVal);
            return new JObject
            {
                ["ok"] = true,
                ["date"] = $"Year {Game1.year} {Game1.currentSeason} {Game1.dayOfMonth}",
                ["season"] = Game1.currentSeason,
                ["day"] = Game1.dayOfMonth,
                ["timeOfDay"] = Game1.timeOfDay,
                ["weather"] = Game1.netWorldState?.Value?.GetWeatherForLocation(curCtxId)?.Weather
                              ?? Game1.netWorldState?.Value?.GetWeatherForLocation("Default")?.Weather,
                ["isRaining"] = Game1.isRaining,
                ["isLightning"] = Game1.isLightning,
                ["isSnowing"] = Game1.isSnowing,
                ["isDebrisWeather"] = Game1.isDebrisWeather,
                ["isGreenRain"] = Game1.isGreenRain,
                ["flashAlpha"] = Math.Round(hasPinnedFlash ? pinnedFlashVal : Game1.flashAlpha, 3),
                ["pinnedFlash"] = hasPinnedFlash ? Math.Round(pinnedFlashVal, 3) : (double?)null,
                ["zoom"] = Math.Round(Game1.options.zoomLevel, 3),
                ["viewport"] = $"{Game1.viewport.Width}x{Game1.viewport.Height}",
                ["screenBuffer"] = Game1.game1?.screen != null ? $"{Game1.game1.screen.Width}x{Game1.game1.screen.Height}" : null,
                ["money"] = Game1.player.Money,
                ["applied"] = applied
            };
        }

        private static string GetCheckpointsRoot()
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string dir = Path.Combine(home, ".local", "share", "sdv-dev", "checkpoints");
            Directory.CreateDirectory(dir);
            return dir;
        }

        /// <summary>
        /// 桥接端与 CLI 同构校验快照名：严禁空白名回退为 `quick`，
        /// 并阻断路径分隔符、`.`/`..` 及纯点号，避免越界读写或删除 `checkpoints/` 外部目录。
        /// </summary>
        private static bool TryValidateCheckpointName(string? raw, out string sanitized, out string error)
        {
            sanitized = string.Empty;
            if (string.IsNullOrWhiteSpace(raw))
            {
                error = "Missing or empty checkpoint `name`.";
                return false;
            }

            string trimmed = raw!.Trim();
            if (trimmed.IndexOf('/') >= 0 || trimmed.IndexOf('\\') >= 0 || trimmed == "." || trimmed == ".." || string.IsNullOrEmpty(trimmed.Trim('.')))
            {
                error = $"Invalid checkpoint name `{raw}` (must be a single folder name without path separators or dot-only segments).";
                return false;
            }

            foreach (char c in Path.GetInvalidFileNameChars())
                trimmed = trimmed.Replace(c, '_');

            trimmed = trimmed.TrimEnd('.');
            if (string.IsNullOrWhiteSpace(trimmed) || trimmed == "." || trimmed == "..")
            {
                error = $"Invalid checkpoint name `{raw}`.";
                return false;
            }

            sanitized = trimmed;
            error = string.Empty;
            return true;
        }

        private JObject? HandleCheckpoint(JObject req, TaskCompletionSource<JObject>? tcs)
        {
            string op = req.Value<string>("op")?.ToLowerInvariant() ?? string.Empty;
            bool force = req.Value<bool?>("force") == true;
            string root = Path.GetFullPath(GetCheckpointsRoot());

            if (op != "save" && op != "load")
            {
                return new JObject { ["ok"] = false, ["error"] = $"Unsupported bridge checkpoint op `{op}` (expected `save` or `load`)." };
            }

            if (!TryValidateCheckpointName(req.Value<string>("name"), out string name, out string nameErr))
            {
                return new JObject { ["ok"] = false, ["error"] = nameErr };
            }

            string cpDir = Path.GetFullPath(Path.Combine(root, name));
            if (!cpDir.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return new JObject { ["ok"] = false, ["error"] = $"Invalid checkpoint name `{name}` (resolves outside checkpoints directory)." };
            }

            if (op == "save")
            {
                if (!Context.IsWorldReady || Game1.player == null || string.IsNullOrEmpty(Constants.SaveFolderName) || string.IsNullOrEmpty(Constants.CurrentSavePath))
                {
                    return new JObject { ["ok"] = false, ["error"] = "Cannot save checkpoint when `inWorld=false`." };
                }

                string saveFolder = Constants.SaveFolderName!;
                string savePath = Constants.CurrentSavePath!;

                // Drain vanilla SaveGame.getSaveEnumerator() synchronously on main thread (~80-150ms) to flush all live world/machine/inventory state!
                var prevCulture = System.Threading.Thread.CurrentThread.CurrentCulture;
                try
                {
                    System.Threading.Thread.CurrentThread.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
                    IEnumerator<int> saveEnum = SaveGame.getSaveEnumerator();
                    while (saveEnum.MoveNext())
                    {
                    }
                }
                finally
                {
                    System.Threading.Thread.CurrentThread.CurrentCulture = prevCulture;
                    SaveGame.IsProcessing = false;
                }

                if (Directory.Exists(cpDir))
                    Directory.Delete(cpDir, recursive: true);
                Directory.CreateDirectory(cpDir);

                string filesDir = Path.Combine(cpDir, "savefiles");
                Directory.CreateDirectory(filesDir);
                foreach (var f in Directory.GetFiles(savePath))
                {
                    string fn = Path.GetFileName(f);
                    if (fn.EndsWith("_old", StringComparison.OrdinalIgnoreCase) || fn.StartsWith("SaveGameInfo_old", StringComparison.OrdinalIgnoreCase))
                        continue;
                    File.Copy(f, Path.Combine(filesDir, fn), overwrite: true);
                }

                var meta = new JObject
                {
                    ["name"] = name,
                    ["createdAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    ["saveFolderName"] = saveFolder,
                    ["year"] = Game1.year,
                    ["season"] = Game1.currentSeason,
                    ["dayOfMonth"] = Game1.dayOfMonth,
                    ["date"] = $"Year {Game1.year} {Game1.currentSeason} {Game1.dayOfMonth}",
                    ["timeOfDay"] = Game1.timeOfDay,
                    ["location"] = Game1.currentLocation?.NameOrUniqueName ?? "Farm",
                    ["tileX"] = Game1.player.TilePoint.X,
                    ["tileY"] = Game1.player.TilePoint.Y,
                    ["facing"] = Game1.player.FacingDirection,
                    ["money"] = Game1.player.Money,
                    ["stamina"] = Game1.player.Stamina,
                    ["health"] = Game1.player.health
                };
                File.WriteAllText(Path.Combine(cpDir, "checkpoint-meta.json"), meta.ToString(Formatting.Indented), Encoding.UTF8);

                return new JObject
                {
                    ["ok"] = true,
                    ["op"] = "save",
                    ["checkpoint"] = meta
                };
            }
            else if (op == "load")
            {
                string metaFile = Path.Combine(cpDir, "checkpoint-meta.json");
                string filesDir = Path.Combine(cpDir, "savefiles");
                if (!File.Exists(metaFile) || !Directory.Exists(filesDir))
                {
                    return new JObject { ["ok"] = false, ["error"] = $"Checkpoint `{name}` does not exist. Run `sdv-dev checkpoint list`." };
                }

                var meta = JObject.Parse(File.ReadAllText(metaFile, Encoding.UTF8));
                string targetSaveFolder = meta.Value<string>("saveFolderName") ?? DedicatedTestSaveFolder;
                if (!force && !targetSaveFolder.StartsWith("SdvDevTest_", StringComparison.OrdinalIgnoreCase))
                {
                    return new JObject
                    {
                        ["ok"] = false,
                        ["error"] = $"Checkpoint `{name}` targets non-test save `{targetSaveFolder}`. Pass `--force` if authorized to overwrite that save slot."
                    };
                }

                string savesRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "StardewValley", "Saves");
                string dstSaveDir = Path.Combine(savesRoot, targetSaveFolder);
                Directory.CreateDirectory(dstSaveDir);

                foreach (var f in Directory.GetFiles(filesDir))
                {
                    File.Copy(f, Path.Combine(dstSaveDir, Path.GetFileName(f)), overwrite: true);
                }

                _pendingCheckpointRestore = new PendingCheckpointRestore
                {
                    Name = name,
                    Location = meta.Value<string>("location") ?? "Farm",
                    TileX = meta.Value<int?>("tileX") ?? 64,
                    TileY = meta.Value<int?>("tileY") ?? 15,
                    Facing = meta.Value<int?>("facing") ?? 2,
                    TimeOfDay = meta.Value<int?>("timeOfDay") ?? 600,
                    Stamina = meta.Value<float?>("stamina") ?? 270f,
                    Health = meta.Value<int?>("health") ?? 100,
                    Tcs = tcs
                };

                Game1.exitActiveMenu();
                SaveGame.Load(targetSaveFolder);
                return tcs != null ? null : new JObject { ["ok"] = true, ["op"] = "load", ["restoring"] = name };
            }

            return new JObject { ["ok"] = false, ["error"] = $"Unsupported checkpoint op `{op}`." };
        }

        private void TickCheckpointRestore()
        {
            var job = _pendingCheckpointRestore;
            if (job == null)
                return;

            job.WaitTicks++;
            if (!Context.IsWorldReady || Game1.player == null || Game1.currentLocation == null)
            {
                if (job.WaitTicks > 600)
                {
                    _pendingCheckpointRestore = null;
                    job.Tcs?.TrySetResult(new JObject { ["ok"] = false, ["error"] = $"Timed out restoring checkpoint `{job.Name}`." });
                }
                return;
            }

            if (!job.WarpIssued)
            {
                job.WarpIssued = true;
                Game1.timeOfDay = job.TimeOfDay;
                Game1.player.Stamina = job.Stamina;
                Game1.player.health = job.Health;

                if (!string.Equals(Game1.currentLocation.NameOrUniqueName, job.Location, StringComparison.OrdinalIgnoreCase) ||
                    Game1.player.TilePoint.X != job.TileX || Game1.player.TilePoint.Y != job.TileY)
                {
                    Game1.warpFarmer(job.Location, job.TileX, job.TileY, job.Facing);
                    if (Game1.isWarping || Game1.locationRequest != null)
                    {
                        Game1.fadeToBlackAlpha = 1.1f;
                        Game1.fadeToBlack = true;
                        Game1.nonWarpFade = false;
                        return;
                    }
                }
                else
                {
                    Game1.player.faceDirection(job.Facing);
                }
            }

            if ((Game1.isWarping || Game1.locationRequest != null) && job.WaitTicks < 660)
                return;

            _pendingCheckpointRestore = null;
            Game1.fadeToBlack = false;
            Game1.fadeToBlackAlpha = 0f;
            Game1.timeOfDay = job.TimeOfDay;
            Game1.gameTimeInterval = 0;
            Game1.player.faceDirection(job.Facing);

            job.Tcs?.TrySetResult(new JObject
            {
                ["ok"] = true,
                ["op"] = "load",
                ["checkpoint"] = job.Name,
                ["date"] = $"Year {Game1.year} {Game1.currentSeason} {Game1.dayOfMonth}",
                ["timeOfDay"] = Game1.timeOfDay,
                ["location"] = Game1.currentLocation?.NameOrUniqueName,
                ["tileX"] = Game1.player.TilePoint.X,
                ["tileY"] = Game1.player.TilePoint.Y,
                ["facing"] = Game1.player.FacingDirection,
                ["money"] = Game1.player.Money
            });
        }

        private JObject HandleScheduleCheck(JObject req)
        {
            if (!Context.IsWorldReady)
                return new JObject { ["ok"] = false, ["error"] = "Live `schedule-check` requires `inWorld=true`." };

            string? npcQuery = req.Value<string>("npc");
            string? keyFilter = req.Value<string>("key");
            if (string.IsNullOrWhiteSpace(npcQuery))
                return new JObject { ["ok"] = false, ["error"] = "Specify NPC name (e.g. `sdv-dev schedule-check Abigail`)." };

            NPC? npc = Utility.fuzzyCharacterSearch(npcQuery!, must_be_villager: false);
            if (npc == null)
            {
                foreach (var loc in Game1.locations)
                {
                    npc = loc.characters.FirstOrDefault(c => c != null && c.Name.Equals(npcQuery, StringComparison.OrdinalIgnoreCase));
                    if (npc != null) break;
                }
            }

            if (npc == null)
                return new JObject { ["ok"] = false, ["error"] = $"NPC `{npcQuery}` not found in loaded world." };

            var rawSchedules = npc.getMasterScheduleRawData();
            if (rawSchedules == null || rawSchedules.Count == 0)
            {
                return new JObject
                {
                    ["ok"] = true,
                    ["npc"] = npc.Name,
                    ["scheduleKeyCount"] = 0,
                    ["note"] = $"NPC `{npc.Name}` has no master schedule entries in `Characters/schedules/{npc.Name}`."
                };
            }

            var results = new JArray();
            int brokenCount = 0;

            foreach (var kv in rawSchedules)
            {
                if (!string.IsNullOrWhiteSpace(keyFilter) && !kv.Key.Equals(keyFilter, StringComparison.OrdinalIgnoreCase))
                    continue;

                Dictionary<int, SchedulePathDescription>? parsed = null;
                string? parseErr = null;
                try
                {
                    parsed = npc.parseMasterSchedule(kv.Key, kv.Value);
                }
                catch (Exception ex)
                {
                    parseErr = ex.Message;
                }

                var legsArr = new JArray();
                if (parsed != null)
                {
                    foreach (var leg in parsed.OrderBy(p => p.Key))
                    {
                        var desc = leg.Value;
                        int stepCount = desc?.route?.Count ?? 0;
                        Point? finalStep = stepCount > 0 ? desc!.route.Last() : (Point?)null;
                        bool reachedExact = finalStep.HasValue && desc != null && finalStep.Value == desc.targetTile;
                        if (stepCount == 0)
                            brokenCount++;

                        legsArr.Add(new JObject
                        {
                            ["time"] = leg.Key,
                            ["targetLocation"] = desc?.targetLocationName,
                            ["targetTile"] = desc != null ? $"{desc.targetTile.X},{desc.targetTile.Y}" : null,
                            ["facing"] = desc?.facingDirection,
                            ["animation"] = string.IsNullOrEmpty(desc?.endOfRouteBehavior) ? null : desc!.endOfRouteBehavior,
                            ["routeSteps"] = stepCount,
                            ["reachedTargetTile"] = reachedExact,
                            ["status"] = stepCount == 0 ? "UNREACHABLE_OR_EMPTY_ROUTE" : (reachedExact ? "OK" : "PARTIAL_PATH")
                        });
                    }
                }
                else if (parseErr != null)
                {
                    brokenCount++;
                }

                results.Add(new JObject
                {
                    ["scheduleKey"] = kv.Key,
                    ["rawScript"] = kv.Value,
                    ["parseError"] = parseErr,
                    ["legCount"] = legsArr.Count,
                    ["legs"] = legsArr
                });
            }

            return new JObject
            {
                ["ok"] = brokenCount == 0,
                ["npc"] = npc.Name,
                ["defaultMap"] = npc.DefaultMap,
                ["defaultTile"] = $"{(int)(npc.DefaultPosition.X / 64f)},{(int)(npc.DefaultPosition.Y / 64f)}",
                ["brokenLegCount"] = brokenCount,
                ["schedules"] = results
            };
        }
    }
}
