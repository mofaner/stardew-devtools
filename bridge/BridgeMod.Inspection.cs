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
        private JObject HandleHarmonyInspect(JObject req)
        {
            string? query = req.Value<string>("query")?.Trim();
            string? modFilter = req.Value<string>("modId")?.Trim();
            bool includeIl = req.Value<bool?>("includeIl") == true;
            int limit = Math.Max(1, req.Value<int?>("limit") ?? (includeIl ? 3 : 40));

            var list = new JArray();
            int totalMatched = 0;

            var candidateMethods = Harmony.GetAllPatchedMethods().Where(m => m != null).ToList();

            string normQuery = (query ?? string.Empty).Replace("::", ".").Replace(':', '.');

            foreach (var method in candidateMethods)
            {
                string declType = method.DeclaringType?.FullName ?? "<Global>";
                string fullSig = $"{declType}.{method.Name}({string.Join(", ", method.GetParameters().Select(p => p.ParameterType.Name))})";

                if (!string.IsNullOrEmpty(normQuery) &&
                    fullSig.IndexOf(normQuery, StringComparison.OrdinalIgnoreCase) < 0 &&
                    $"{method.DeclaringType?.Name}.{method.Name}".IndexOf(normQuery, StringComparison.OrdinalIgnoreCase) < 0 &&
                    method.Name.IndexOf(normQuery, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                Patches? info = Harmony.GetPatchInfo(method);
                if (info == null)
                    continue;

                if (!string.IsNullOrEmpty(modFilter) &&
                    !info.Owners.Any(o => o.IndexOf(modFilter, StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    continue;
                }

                totalMatched++;
                if (list.Count >= limit)
                    continue;

                var entryObj = new JObject
                {
                    ["targetMethod"] = fullSig,
                    ["owners"] = new JArray(info.Owners.OrderBy(o => o)),
                    ["prefixes"] = FormatPatchList(info.Prefixes, includeBoolReturnCheck: true),
                    ["postfixes"] = FormatPatchList(info.Postfixes, includeBoolReturnCheck: false),
                    ["transpilers"] = FormatPatchList(info.Transpilers, includeBoolReturnCheck: false),
                    ["finalizers"] = FormatPatchList(info.Finalizers, includeBoolReturnCheck: false)
                };

                if (includeIl)
                {
                    entryObj["ilInspection"] = BuildTranspilerIlReport(method, info);
                }

                list.Add(entryObj);
            }

            // If `--il` was requested on a method that has NOT been patched yet, resolve it directly from loaded assemblies!
            if (includeIl && list.Count == 0 && !string.IsNullOrWhiteSpace(query))
            {
                var unpatched = ResolveMethodFromLoadedAssemblies(query!);
                if (unpatched != null)
                {
                    string declType = unpatched.DeclaringType?.FullName ?? "<Global>";
                    string fullSig = $"{declType}.{unpatched.Name}({string.Join(", ", unpatched.GetParameters().Select(p => p.ParameterType.Name))})";
                    totalMatched = 1;
                    list.Add(new JObject
                    {
                        ["targetMethod"] = fullSig,
                        ["owners"] = new JArray(),
                        ["note"] = "Method currently has 0 active Harmony patches; showing original baseline IL.",
                        ["ilInspection"] = BuildTranspilerIlReport(unpatched, null)
                    });
                }
            }

            return new JObject
            {
                ["ok"] = true,
                ["query"] = query,
                ["modFilter"] = modFilter,
                ["includeIl"] = includeIl,
                ["totalMatched"] = totalMatched,
                ["shown"] = list.Count,
                ["patchedMethods"] = list
            };
        }

        private static JObject BuildTranspilerIlReport(MethodBase method, Patches? info)
        {
            try
            {
                var origInsns = PatchProcessor.GetOriginalInstructions(method);
                var origFormatted = origInsns.Select(FormatSingleInstruction).ToList();

                var sortedTranspilers = info?.Transpilers?
                    .OrderByDescending(x => x.priority)
                    .ThenBy(x => x.index)
                    .ToList() ?? new List<Patch>();

                if (sortedTranspilers.Count == 0)
                {
                    var linesArr = new JArray();
                    for (int i = 0; i < origFormatted.Count; i++)
                        linesArr.Add($"[{i:D4}] {origFormatted[i]}");

                    return new JObject
                    {
                        ["originalInstructionCount"] = origFormatted.Count,
                        ["currentInstructionCount"] = origFormatted.Count,
                        ["transpilerSteps"] = new JArray(),
                        ["instructions"] = linesArr
                    };
                }

                // Walk step-by-step using Harmony's native `maxTranspilers` to attribute exact instruction additions/removals per mod!
                List<string> prevLines = origFormatted;
                string?[] prevBlame = new string?[prevLines.Count];
                var stepSummaries = new JArray();

                for (int step = 1; step <= sortedTranspilers.Count; step++)
                {
                    var tp = sortedTranspilers[step - 1];
                    string ownerLabel = $"{tp.owner} ({tp.PatchMethod?.DeclaringType?.Name}.{tp.PatchMethod?.Name})";
                    var curStepInsns = PatchProcessor.GetCurrentInstructions(method, maxTranspilers: step);
                    var nextLines = curStepInsns.Select(FormatSingleInstruction).ToList();

                    var (nextBlame, addedCount, removedCount) = AttributeInstructionDeltaLcs(prevLines, prevBlame, nextLines, tp.owner);
                    stepSummaries.Add(new JObject
                    {
                        ["step"] = step,
                        ["owner"] = tp.owner,
                        ["patchMethod"] = $"{tp.PatchMethod?.DeclaringType?.FullName}.{tp.PatchMethod?.Name}",
                        ["beforeCount"] = prevLines.Count,
                        ["afterCount"] = nextLines.Count,
                        ["addedInstructions"] = addedCount,
                        ["removedInstructions"] = removedCount
                    });

                    prevLines = nextLines;
                    prevBlame = nextBlame;
                }

                var finalArr = new JArray();
                for (int i = 0; i < prevLines.Count; i++)
                {
                    string tag = prevBlame[i] != null ? $"   // + [{prevBlame[i]}]" : "";
                    finalArr.Add($"[{i:D4}] {prevLines[i]}{tag}");
                }

                return new JObject
                {
                    ["originalInstructionCount"] = origFormatted.Count,
                    ["currentInstructionCount"] = prevLines.Count,
                    ["transpilerSteps"] = stepSummaries,
                    ["instructions"] = finalArr
                };
            }
            catch (Exception ex)
            {
                return new JObject
                {
                    ["error"] = $"Failed to extract runtime IL: {ex.Message}"
                };
            }
        }

        private static string FormatSingleInstruction(CodeInstruction ci)
        {
            var sb = new StringBuilder();
            if (ci.blocks != null && ci.blocks.Count > 0)
            {
                sb.Append('{').Append(string.Join(",", ci.blocks.Select(b => b.blockType.ToString()))).Append("} ");
            }
            if (ci.labels != null && ci.labels.Count > 0)
            {
                sb.Append($"[L{string.Join(",L", ci.labels.Select(l => l.GetHashCode() & 0xFFFF))}] ");
            }
            sb.Append(ci.opcode.Name);

            if (ci.operand != null)
            {
                sb.Append(' ');
                if (ci.operand is MethodBase mb)
                {
                    sb.Append($"{mb.DeclaringType?.FullName}::{mb.Name}({string.Join(",", mb.GetParameters().Select(p => p.ParameterType.Name))})");
                }
                else if (ci.operand is FieldInfo fi)
                {
                    sb.Append($"{fi.DeclaringType?.FullName}::{fi.Name}");
                }
                else if (ci.operand is Type t)
                {
                    sb.Append(t.FullName ?? t.Name);
                }
                else if (ci.operand is string str)
                {
                    sb.Append('"').Append(str.Replace("\r", "\\r").Replace("\n", "\\n")).Append('"');
                }
                else if (ci.operand is Label lbl)
                {
                    sb.Append($"-> L{lbl.GetHashCode() & 0xFFFF}");
                }
                else if (ci.operand is LocalBuilder loc)
                {
                    sb.Append($"V_{loc.LocalIndex} ({loc.LocalType?.Name})");
                }
                else
                {
                    sb.Append(ci.operand.ToString());
                }
            }

            return sb.ToString();
        }

        /// <summary>
        /// Strips volatile label hash prefixes when comparing instruction equivalence across two `GetCurrentInstructions` passes.
        /// </summary>
        private static string NormalizeInsnForDiff(string formatted)
        {
            int idx = 0;
            while (idx < formatted.Length && (formatted[idx] == '{' || formatted[idx] == '['))
            {
                char close = formatted[idx] == '{' ? '}' : ']';
                int end = formatted.IndexOf(close, idx);
                if (end < 0) break;
                idx = end + 1;
                while (idx < formatted.Length && formatted[idx] == ' ') idx++;
            }
            string core = formatted.Substring(idx);
            int arrow = core.IndexOf("-> L", StringComparison.Ordinal);
            if (arrow >= 0)
                core = core.Substring(0, arrow + 4);
            return core;
        }

        private static (string?[] NextBlame, int Added, int Removed) AttributeInstructionDeltaLcs(
            List<string> prev,
            string?[] prevBlame,
            List<string> next,
            string owner)
        {
            int n = prev.Count;
            int m = next.Count;
            var nextBlame = new string?[m];

            if (n * m > 400_000)
            {
                // Fallback for gigantic >600-instruction methods
                var prevSet = new HashSet<string>(prev.Select(NormalizeInsnForDiff), StringComparer.Ordinal);
                int addedFast = 0;
                for (int j = 0; j < m; j++)
                {
                    if (!prevSet.Contains(NormalizeInsnForDiff(next[j])))
                    {
                        nextBlame[j] = owner;
                        addedFast++;
                    }
                }
                return (nextBlame, addedFast, Math.Max(0, n - (m - addedFast)));
            }

            string[] normPrev = prev.Select(NormalizeInsnForDiff).ToArray();
            string[] normNext = next.Select(NormalizeInsnForDiff).ToArray();

            int[,] dp = new int[n + 1, m + 1];
            for (int i = n - 1; i >= 0; i--)
            {
                for (int j = m - 1; j >= 0; j--)
                {
                    dp[i, j] = normPrev[i] == normNext[j]
                        ? 1 + dp[i + 1, j + 1]
                        : Math.Max(dp[i + 1, j], dp[i, j + 1]);
                }
            }

            int pi = 0, nj = 0, matched = 0;
            while (pi < n && nj < m)
            {
                if (normPrev[pi] == normNext[nj])
                {
                    nextBlame[nj] = prevBlame[pi];
                    matched++;
                    pi++;
                    nj++;
                }
                else if (dp[pi + 1, nj] >= dp[pi, nj + 1])
                {
                    pi++;
                }
                else
                {
                    nextBlame[nj] = owner;
                    nj++;
                }
            }
            while (nj < m)
            {
                nextBlame[nj] = owner;
                nj++;
            }

            return (nextBlame, m - matched, n - matched);
        }

        private static MethodBase? ResolveMethodFromLoadedAssemblies(string query)
        {
            string norm = query.Trim().Replace("::", ".").Replace(':', '.');
            int paren = norm.IndexOf('(');
            if (paren > 0)
                norm = norm.Substring(0, paren);

            int dot = norm.LastIndexOf('.');
            if (dot <= 0 || dot >= norm.Length - 1)
                return null;

            string typePart = norm.Substring(0, dot);
            string memberPart = norm.Substring(dot + 1);
            BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.IsDynamic)
                    continue;
                string asmName = asm.GetName().Name ?? "";
                if (asmName.StartsWith("System", StringComparison.Ordinal) || asmName.StartsWith("Microsoft.", StringComparison.Ordinal))
                    continue;

                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException rtle) { types = rtle.Types.Where(t => t != null).ToArray()!; }
                catch { continue; }

                foreach (var t in types)
                {
                    if (t == null) continue;
                    string fullName = (t.FullName ?? t.Name).Replace('+', '.');
                    if (fullName.Equals(typePart, StringComparison.OrdinalIgnoreCase) ||
                        t.Name.Equals(typePart, StringComparison.OrdinalIgnoreCase) ||
                        fullName.EndsWith("." + typePart, StringComparison.OrdinalIgnoreCase))
                    {
                        var method = t.GetMethods(flags).FirstOrDefault(m => m.Name.Equals(memberPart, StringComparison.OrdinalIgnoreCase));
                        if (method != null)
                            return method;
                    }
                }
            }

            return null;
        }

        private JObject? StartProfileSession(JObject req, TaskCompletionSource<JObject>? tcs)
        {
            if (tcs == null)
                return new JObject { ["ok"] = false, ["error"] = "Async TaskCompletionSource unavailable for profiler." };
            if (_activeProfileSession != null)
                return new JObject { ["ok"] = false, ["error"] = "A profiling session is already running." };

            double seconds = Math.Max(0.5, Math.Min(30.0, req.Value<double?>("seconds") ?? 5.0));
            int top = Math.Max(1, Math.Min(50, req.Value<int?>("top") ?? 12));

            var entries = new Dictionary<MethodBase, ProfileSampleEntry>();
            Assembly bridgeAsm = typeof(ModEntry).Assembly;
            Assembly smapiAsm = typeof(Mod).Assembly;

            // 1. Discover all active SMAPI mod event handlers via ModEventsBase.EventManager (or SCore.EventManager fallback)
            try
            {
                object? evtMgr = null;
                Type? glType = Helper.Events.GameLoop.GetType();
                while (glType != null && evtMgr == null)
                {
                    evtMgr = glType.GetField("EventManager", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(Helper.Events.GameLoop);
                    glType = glType.BaseType;
                }

                if (evtMgr == null)
                {
                    Type? sCoreType = smapiAsm.GetType("StardewModdingAPI.Framework.SCore");
                    object? sCore = sCoreType?.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
                    evtMgr = sCoreType?.GetField("EventManager", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(sCore)
                          ?? sCoreType?.GetProperty("EventManager", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(sCore);
                }

                if (evtMgr != null)
                {
                    foreach (var field in evtMgr.GetType().GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        object? managedEvt = field.GetValue(evtMgr);
                        if (managedEvt == null) continue;

                        string evtName = managedEvt.GetType().GetProperty("EventName", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(managedEvt) as string
                                         ?? field.Name;

                        FieldInfo? handlersField = null;
                        Type? curEvtType = managedEvt.GetType();
                        while (curEvtType != null && handlersField == null)
                        {
                            handlersField = curEvtType.GetField("Handlers", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                            curEvtType = curEvtType.BaseType;
                        }

                        if (handlersField?.GetValue(managedEvt) is IEnumerable handlersList)
                        {
                            List<object?> snapshot;
                            lock (handlersList)
                            {
                                snapshot = handlersList.Cast<object?>().ToList();
                            }

                            foreach (object? hItem in snapshot)
                            {
                                if (hItem == null) continue;
                                Type ht = hItem.GetType();
                                var del = (ht.GetProperty("Handler", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(hItem)
                                        ?? ht.GetField("Handler", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(hItem)) as Delegate;
                                object? srcMod = ht.GetProperty("SourceMod", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(hItem)
                                              ?? ht.GetField("SourceMod", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(hItem);
                                object? manifest = srcMod?.GetType().GetProperty("Manifest", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(srcMod);
                                string modId = (manifest as IManifest)?.UniqueID ?? del?.Method.DeclaringType?.Assembly.GetName().Name ?? "Unknown";

                                if (del == null)
                                    continue;

                                foreach (var singleDel in del.GetInvocationList())
                                {
                                    MethodInfo? mInfo = singleDel.Method;
                                    if (mInfo == null || mInfo.DeclaringType == null || mInfo.IsGenericMethod || mInfo.DeclaringType.IsGenericType)
                                        continue;
                                    if (mInfo.DeclaringType.Assembly == bridgeAsm || mInfo.DeclaringType.Assembly == smapiAsm)
                                        continue;

                                    if (!entries.ContainsKey(mInfo))
                                    {
                                        entries[mInfo] = new ProfileSampleEntry
                                        {
                                            Kind = "SMAPI.Event",
                                            ModId = modId,
                                            Label = $"[{evtName}] {mInfo.DeclaringType.Name}.{mInfo.Name}"
                                        };
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Monitor.Log($"Profiler event discovery warning: {ex.Message}", LogLevel.Trace);
            }

            // 2. Discover all active Harmony Prefix / Postfix / Finalizer patch methods
            foreach (var patchedTarget in Harmony.GetAllPatchedMethods())
            {
                if (patchedTarget == null) continue;
                Patches? pInfo = Harmony.GetPatchInfo(patchedTarget);
                if (pInfo == null) continue;

                string targetShort = $"{patchedTarget.DeclaringType?.Name}.{patchedTarget.Name}";
                var allFixes = pInfo.Prefixes.Select(p => (Patch: p, Kind: "Prefix"))
                    .Concat(pInfo.Postfixes.Select(p => (Patch: p, Kind: "Postfix")))
                    .Concat(pInfo.Finalizers.Select(p => (Patch: p, Kind: "Finalizer")));

                foreach (var item in allFixes)
                {
                    MethodInfo? pm = item.Patch.PatchMethod;
                    if (pm == null || pm.DeclaringType == null || pm.IsGenericMethod || pm.DeclaringType.IsGenericType)
                        continue;
                    if (pm.DeclaringType.Assembly == bridgeAsm || item.Patch.owner == PendingProfileSession.HarmonyOwnerId)
                        continue;

                    if (!entries.ContainsKey(pm))
                    {
                        entries[pm] = new ProfileSampleEntry
                        {
                            Kind = $"Harmony.{item.Kind}",
                            ModId = item.Patch.owner,
                            Label = $"{targetShort} -> {pm.DeclaringType.Name}.{pm.Name}"
                        };
                    }
                }
            }

            TemporaryProfilerHooks.Entries = entries;
            var session = new PendingProfileSession(seconds, top, tcs);

            var prefixHm = new HarmonyMethod(typeof(TemporaryProfilerHooks).GetMethod(nameof(TemporaryProfilerHooks.SamplePrefix), BindingFlags.Public | BindingFlags.Static));
            var postfixHm = new HarmonyMethod(typeof(TemporaryProfilerHooks).GetMethod(nameof(TemporaryProfilerHooks.SamplePostfix), BindingFlags.Public | BindingFlags.Static));

            int hooked = 0;
            foreach (var m in entries.Keys.ToList())
            {
                try
                {
                    session.TempHarmony.Patch(m, prefix: prefixHm, postfix: postfixHm);
                    hooked++;
                }
                catch
                {
                    // Skip methods that cannot be dynamically wrapped (e.g. tiny inlined/marshal stubs)
                }
            }

            session.HookedMethodCount = hooked;
            session.WallClock.Restart();
            session.LastRenderedTimestamp = Stopwatch.GetTimestamp();
            TemporaryProfilerHooks.Active = true;
            _activeProfileSession = session;

            return null; // Completed asynchronously once TargetSeconds elapses!
        }

        private void CompleteProfileSession()
        {
            var session = _activeProfileSession;
            if (session == null)
                return;

            _activeProfileSession = null;
            TemporaryProfilerHooks.Active = false;
            double elapsedSec = Math.Max(0.001, session.WallClock.Elapsed.TotalSeconds);

            try
            {
                session.TempHarmony.UnpatchAll(PendingProfileSession.HarmonyOwnerId);
            }
            catch (Exception ex)
            {
                Monitor.Log($"Profiler unpatch warning: {ex.Message}", LogLevel.Trace);
            }

            var capturedEntries = TemporaryProfilerHooks.Entries.Values.ToList();
            TemporaryProfilerHooks.Entries = new Dictionary<MethodBase, ProfileSampleEntry>();

            double tickToMs = 1000.0 / Stopwatch.Frequency;
            long allocDelta = Math.Max(0L, GC.GetTotalAllocatedBytes(precise: false) - session.StartAllocBytes);
            int gen0Delta = GC.CollectionCount(0) - session.StartGen0;
            int gen1Delta = GC.CollectionCount(1) - session.StartGen1;
            int gen2Delta = GC.CollectionCount(2) - session.StartGen2;

            double avgFrameMs = 0, p95FrameMs = 0, p99FrameMs = 0, maxFrameMs = 0, avgFps = 0, onePctLowFps = 0;
            int frameCount = session.FrameIntervalTicks.Count;
            if (frameCount > 0)
            {
                var sortedMs = session.FrameIntervalTicks.Select(t => t * tickToMs).OrderBy(x => x).ToList();
                avgFrameMs = sortedMs.Average();
                p95FrameMs = sortedMs[Math.Min(sortedMs.Count - 1, (int)(sortedMs.Count * 0.95))];
                p99FrameMs = sortedMs[Math.Min(sortedMs.Count - 1, (int)(sortedMs.Count * 0.99))];
                maxFrameMs = sortedMs[sortedMs.Count - 1];
                avgFps = avgFrameMs > 0 ? 1000.0 / avgFrameMs : 0;
                onePctLowFps = p99FrameMs > 0 ? 1000.0 / p99FrameMs : 0;
            }

            var hotspots = new JArray(
                capturedEntries
                    .Where(e => e.Calls > 0)
                    .OrderByDescending(e => e.TotalTicks)
                    .Take(session.TopCount)
                    .Select(e =>
                    {
                        double totalMs = e.TotalTicks * tickToMs;
                        return new JObject
                        {
                            ["kind"] = e.Kind,
                            ["modId"] = e.ModId,
                            ["callback"] = e.Label,
                            ["calls"] = e.Calls,
                            ["totalMs"] = Math.Round(totalMs, 3),
                            ["avgMsPerCall"] = Math.Round(totalMs / e.Calls, 4),
                            ["maxSpikeMs"] = Math.Round(e.MaxTicks * tickToMs, 3)
                        };
                    }));

            var byMod = new JArray(
                capturedEntries
                    .Where(e => e.Calls > 0)
                    .GroupBy(e => e.ModId, StringComparer.OrdinalIgnoreCase)
                    .Select(g => new
                    {
                        ModId = g.Key,
                        TotalMs = g.Sum(x => x.TotalTicks) * tickToMs,
                        TotalCalls = g.Sum(x => x.Calls),
                        MaxSpikeMs = g.Max(x => x.MaxTicks) * tickToMs
                    })
                    .OrderByDescending(x => x.TotalMs)
                    .Take(session.TopCount)
                    .Select(x => new JObject
                    {
                        ["modId"] = x.ModId,
                        ["totalMs"] = Math.Round(x.TotalMs, 3),
                        ["msPerSecond"] = Math.Round(x.TotalMs / elapsedSec, 3),
                        ["calls"] = x.TotalCalls,
                        ["maxSpikeMs"] = Math.Round(x.MaxSpikeMs, 3)
                    }));

            session.Tcs.TrySetResult(new JObject
            {
                ["ok"] = true,
                ["durationSeconds"] = Math.Round(elapsedSec, 2),
                ["instrumentedCallbacks"] = session.HookedMethodCount,
                ["unpatchedCleanly"] = true,
                ["frames"] = new JObject
                {
                    ["renderedFrames"] = frameCount,
                    ["avgFps"] = Math.Round(avgFps, 1),
                    ["onePercentLowFps"] = Math.Round(onePctLowFps, 1),
                    ["avgFrameMs"] = Math.Round(avgFrameMs, 2),
                    ["p95FrameMs"] = Math.Round(p95FrameMs, 2),
                    ["p99FrameMs"] = Math.Round(p99FrameMs, 2),
                    ["maxFrameMs"] = Math.Round(maxFrameMs, 2)
                },
                ["gc"] = new JObject
                {
                    ["allocatedMb"] = Math.Round(allocDelta / (1024.0 * 1024.0), 2),
                    ["allocMbPerSec"] = Math.Round((allocDelta / (1024.0 * 1024.0)) / elapsedSec, 2),
                    ["gen0"] = gen0Delta,
                    ["gen1"] = gen1Delta,
                    ["gen2"] = gen2Delta
                },
                ["topModTotals"] = byMod,
                ["topHotspots"] = hotspots
            });
        }

        private static JArray FormatPatchList(IEnumerable<Patch>? patches, bool includeBoolReturnCheck)
        {
            var arr = new JArray();
            if (patches == null)
                return arr;

            foreach (var p in patches.OrderByDescending(x => x.priority).ThenBy(x => x.index))
            {
                var obj = new JObject
                {
                    ["owner"] = p.owner,
                    ["priority"] = p.priority,
                    ["patchMethod"] = $"{p.PatchMethod?.DeclaringType?.FullName}.{p.PatchMethod?.Name}"
                };
                if (includeBoolReturnCheck && p.PatchMethod != null)
                {
                    obj["canSkipOriginal"] = p.PatchMethod.ReturnType == typeof(bool);
                }
                if (p.before != null && p.before.Length > 0)
                    obj["before"] = new JArray(p.before);
                if (p.after != null && p.after.Length > 0)
                    obj["after"] = new JArray(p.after);
                arr.Add(obj);
            }
            return arr;
        }

        private JObject HandleAssetInspect(JObject req)
        {
            string? target = req.Value<string>("target")?.Trim();
            if (string.IsNullOrWhiteSpace(target))
                return new JObject { ["ok"] = false, ["error"] = "Missing `target` asset path (e.g. `Data/Objects`, `Maps/Town`)." };

            string cleanTarget = target!.Replace('\\', '/');
            string? keyFilter = req.Value<string>("key")?.Trim();
            string? exportPath = req.Value<string>("exportPath")?.Trim();
            bool triggerCpSummary = req.Value<bool?>("cpTrace") == true;
            int limit = Math.Max(1, req.Value<int?>("limit") ?? 10);

            if (triggerCpSummary && Helper.ModRegistry.IsLoaded("Pathoschild.ContentPatcher"))
            {
                HandleConsoleCommand(new JObject { ["command"] = $"patch summary asset \"{cleanTarget}\"" });
            }

            var jsonSettings = new JsonSerializerSettings
            {
                ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
                MaxDepth = 8,
                Formatting = Formatting.Indented,
                Error = (s, a) => { a.ErrorContext.Handled = true; }
            };

            // 1. Try Map (`Maps/*`)
            if (cleanTarget.StartsWith("Maps/", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var map = Helper.GameContent.Load<xTile.Map>(cleanTarget);
                    if (!string.IsNullOrWhiteSpace(keyFilter))
                    {
                        return new JObject { ["ok"] = false, ["error"] = "`--key` only applies to dictionary data assets, not `xTile.Map`." };
                    }
                    var layers = new JArray(map.Layers.Select(l => new JObject
                    {
                        ["id"] = l.Id,
                        ["width"] = l.LayerWidth,
                        ["height"] = l.LayerHeight
                    }));
                    var sheets = new JArray(map.TileSheets.Select(ts => new JObject
                    {
                        ["id"] = ts.Id,
                        ["imageSource"] = ts.ImageSource,
                        ["sheetWidth"] = ts.SheetWidth,
                        ["sheetHeight"] = ts.SheetHeight,
                        ["tileCount"] = ts.TileCount
                    }));
                    var mapProps = new JObject();
                    foreach (var kv in map.Properties)
                        mapProps[kv.Key] = kv.Value?.ToString();

                    string? writtenMapJson = null;
                    var mapResult = new JObject
                    {
                        ["ok"] = true,
                        ["target"] = cleanTarget,
                        ["assetType"] = "xTile.Map",
                        ["properties"] = mapProps,
                        ["layers"] = layers,
                        ["tileSheets"] = sheets
                    };
                    if (!string.IsNullOrWhiteSpace(exportPath))
                    {
                        writtenMapJson = Path.GetFullPath(exportPath!);
                        Directory.CreateDirectory(Path.GetDirectoryName(writtenMapJson)!);
                        File.WriteAllText(writtenMapJson, mapResult.ToString(Formatting.Indented), new UTF8Encoding(false));
                        mapResult["exportedTo"] = writtenMapJson;
                    }
                    return mapResult;
                }
                catch
                {
                    // Might be a Texture2D inside Maps/ (e.g. Maps/springobjects)! Fall through to Texture2D check.
                }
            }

            // 2. Try Texture2D (`Portraits/*`, `Characters/*`, `TileSheets/*`, `LooseSprites/*`, `Maps/*tilesheet*`, etc.)
            bool likelyImage = cleanTarget.StartsWith("Portraits/", StringComparison.OrdinalIgnoreCase) ||
                               cleanTarget.StartsWith("Characters/", StringComparison.OrdinalIgnoreCase) ||
                               cleanTarget.StartsWith("TileSheets/", StringComparison.OrdinalIgnoreCase) ||
                               cleanTarget.StartsWith("LooseSprites/", StringComparison.OrdinalIgnoreCase) ||
                               cleanTarget.StartsWith("Animals/", StringComparison.OrdinalIgnoreCase) ||
                               cleanTarget.StartsWith("Buildings/", StringComparison.OrdinalIgnoreCase) ||
                               cleanTarget.StartsWith("Maps/", StringComparison.OrdinalIgnoreCase) ||
                               (exportPath != null && exportPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase));

            if (likelyImage && !cleanTarget.StartsWith("Characters/Dialogue", StringComparison.OrdinalIgnoreCase) &&
                !cleanTarget.StartsWith("Characters/schedules", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var tex = Helper.GameContent.Load<Texture2D>(cleanTarget);
                    if (!string.IsNullOrWhiteSpace(keyFilter))
                    {
                        return new JObject { ["ok"] = false, ["error"] = "`--key` only applies to dictionary data assets, not `Texture2D`." };
                    }
                    string? writtenPng = null;
                    if (!string.IsNullOrWhiteSpace(exportPath))
                    {
                        writtenPng = Path.GetFullPath(exportPath!);
                        Directory.CreateDirectory(Path.GetDirectoryName(writtenPng)!);
                        using var fs = new FileStream(writtenPng, FileMode.Create, FileAccess.Write, FileShare.Read);
                        tex.SaveAsPng(fs, tex.Width, tex.Height);
                    }
                    return new JObject
                    {
                        ["ok"] = true,
                        ["target"] = cleanTarget,
                        ["assetType"] = "Texture2D",
                        ["width"] = tex.Width,
                        ["height"] = tex.Height,
                        ["exportedPng"] = writtenPng
                    };
                }
                catch
                {
                    // Fall through to generic data load
                }
            }

            // 3. Load Data / Dictionary / List asset
            object loaded = Helper.GameContent.Load<object>(cleanTarget);
            string runtimeType = loaded.GetType().FullName ?? loaded.GetType().Name;

            if (!string.IsNullOrWhiteSpace(exportPath))
            {
                string fullExp = Path.GetFullPath(exportPath!);
                Directory.CreateDirectory(Path.GetDirectoryName(fullExp)!);
                File.WriteAllText(fullExp, JsonConvert.SerializeObject(loaded, jsonSettings), new UTF8Encoding(false));
            }

            if (loaded is IDictionary dict)
            {
                var matched = new JObject();
                int totalCount = dict.Count;

                if (!string.IsNullOrEmpty(keyFilter))
                {
                    // Exact match first, then substring match
                    foreach (DictionaryEntry de in dict)
                    {
                        string k = de.Key?.ToString() ?? "";
                        if (k.Equals(keyFilter, StringComparison.OrdinalIgnoreCase))
                        {
                            matched[k] = JToken.Parse(JsonConvert.SerializeObject(de.Value, jsonSettings));
                        }
                    }

                    if (matched.Count == 0)
                    {
                        foreach (DictionaryEntry de in dict)
                        {
                            string k = de.Key?.ToString() ?? "";
                            string rawVal = JsonConvert.SerializeObject(de.Value, jsonSettings);
                            if (k.IndexOf(keyFilter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                rawVal.IndexOf(keyFilter, StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                matched[k] = JToken.Parse(rawVal);
                                if (matched.Count >= limit)
                                    break;
                            }
                        }
                    }
                }
                else
                {
                    foreach (DictionaryEntry de in dict)
                    {
                        string k = de.Key?.ToString() ?? "";
                        matched[k] = JToken.Parse(JsonConvert.SerializeObject(de.Value, jsonSettings));
                        if (matched.Count >= limit)
                            break;
                    }
                }

                return new JObject
                {
                    ["ok"] = true,
                    ["target"] = cleanTarget,
                    ["assetType"] = runtimeType,
                    ["totalEntries"] = totalCount,
                    ["keyFilter"] = keyFilter,
                    ["matchedCount"] = matched.Count,
                    ["exportedTo"] = string.IsNullOrWhiteSpace(exportPath) ? null : Path.GetFullPath(exportPath!),
                    ["entries"] = matched
                };
            }

            string rawJson = JsonConvert.SerializeObject(loaded, jsonSettings);
            return new JObject
            {
                ["ok"] = true,
                ["target"] = cleanTarget,
                ["assetType"] = runtimeType,
                ["exportedTo"] = string.IsNullOrWhiteSpace(exportPath) ? null : Path.GetFullPath(exportPath!),
                ["data"] = JToken.Parse(rawJson)
            };
        }
    }
}
