using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;
using HarmonyLib;
using Microsoft.Xna.Framework.Graphics;
using Newtonsoft.Json.Linq;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewValley;
using StardewValley.Menus;

namespace SdvDevBridge
{
    /// <summary>
    /// 面向热更的可回收程序集加载上下文（Collectible AssemblyLoadContext）：
    /// 1. `isCollectible: true` 允许在下一轮热更解绑 Harmony / 事件委托后由 GC 彻底卸载旧补丁或旧模组程序集，杜绝多次热更内存泄漏；
    /// 2. `Resolving` 优先解析目标模组当前正在运行的最新程序集实例（尤其是经过 Tier-2 重挂载后的新程序集），
    ///    防止回退绑定到 SMAPI 启动期加载但已退役的第 0 代同名程序集！
    /// </summary>
    internal sealed class CollectibleModLoadContext : AssemblyLoadContext
    {
        private readonly Assembly? _pinnedTargetModAssembly;

        public CollectibleModLoadContext(string name, Assembly? pinnedTargetModAssembly = null)
            : base(name, isCollectible: true)
        {
            _pinnedTargetModAssembly = pinnedTargetModAssembly;
            Resolving += OnResolving;
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (_pinnedTargetModAssembly != null &&
                string.Equals(_pinnedTargetModAssembly.GetName().Name, assemblyName.Name, StringComparison.OrdinalIgnoreCase))
            {
                return _pinnedTargetModAssembly;
            }

            // 必须在 `Load` 阶段优先拦截已发生过 Tier-2 重挂载的模组程序集；
            // 否则返回 null 时 CoreCLR 会直接命中 `AssemblyLoadContext.Default` 里冷启动加载的第 0 代旧程序集，跳过 `Resolving`！
            Assembly? remounted = ModEntry.TryGetRemountedAssembly(assemblyName.Name);
            if (remounted != null)
                return remounted;

            return null;
        }

        private Assembly? OnResolving(AssemblyLoadContext context, AssemblyName name)
        {
            if (_pinnedTargetModAssembly != null &&
                string.Equals(_pinnedTargetModAssembly.GetName().Name, name.Name, StringComparison.OrdinalIgnoreCase))
            {
                return _pinnedTargetModAssembly;
            }

            return ModEntry.ResolveLatestActiveAssembly(name.Name);
        }
    }

    public sealed partial class ModEntry
    {
        private const BindingFlags HotAllFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        private static int _hotReloadProbeSequence;
        private static int _appliedHotReloadGeneration;

        /// <summary>当前游戏进程自启动以来实际执行过的热更新（Tier-1/Tier-2/Shader 热刷）累计次数；`0` 代表纯净冷启动原生状态。</summary>
        internal static int AppliedHotReloadGeneration => Volatile.Read(ref _appliedHotReloadGeneration);

        private static readonly ConcurrentDictionary<string, CollectibleModLoadContext> _activeTier1PatchContexts =
            new ConcurrentDictionary<string, CollectibleModLoadContext>(StringComparer.OrdinalIgnoreCase);

        private static readonly ConcurrentDictionary<string, List<MethodBase>> _lastTier1PatchedOriginals =
            new ConcurrentDictionary<string, List<MethodBase>>(StringComparer.OrdinalIgnoreCase);

        private static readonly ConcurrentDictionary<string, CollectibleModLoadContext> _activeTier2RemountContexts =
            new ConcurrentDictionary<string, CollectibleModLoadContext>(StringComparer.OrdinalIgnoreCase);

        private static readonly ConcurrentDictionary<string, Assembly> _activeRemountedAssembliesBySimpleName =
            new ConcurrentDictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);

        internal static Assembly? TryGetRemountedAssembly(string? simpleName)
        {
            if (string.IsNullOrWhiteSpace(simpleName))
                return null;
            return _activeRemountedAssembliesBySimpleName.TryGetValue(simpleName!, out var activeRemounted)
                ? activeRemounted
                : null;
        }

        /// <summary>
        /// 供 `CollectibleEvalContext` 与 `CollectibleModLoadContext` 共享调用：
        /// 当某模组发生过 Tier-2 重挂载后，进程内同时存在旧 SMAPI 程序集与新重挂载程序集（同名），
        /// 此处优先返回最新重挂载的活跃 `Assembly`，使 `sdv-dev eval` 与后续 Tier-1 热补丁总能命中当前鲜活实例！
        /// </summary>
        internal static Assembly? ResolveLatestActiveAssembly(string? simpleName)
        {
            if (string.IsNullOrWhiteSpace(simpleName))
                return null;

            if (_activeRemountedAssembliesBySimpleName.TryGetValue(simpleName!, out var activeRemounted))
                return activeRemounted;

            return AppDomain.CurrentDomain.GetAssemblies()
                .LastOrDefault(a => !a.IsDynamic && string.Equals(a.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase));
        }

        private JObject HandleHotReloadProbe(JObject req)
        {
            string? uniqueId = req.Value<string>("uniqueId")?.Trim();
            if (string.IsNullOrWhiteSpace(uniqueId))
                return new JObject { ["ok"] = false, ["error"] = "Missing `uniqueId` for hot_reload_probe." };

            int curPid = Process.GetCurrentProcess().Id;
            string activeModsPath = Path.GetDirectoryName(Helper.DirectoryPath) ?? Path.Combine(Constants.GamePath, "Mods");

            IModInfo? modInfo = Helper.ModRegistry.Get(uniqueId!)
                ?? Helper.ModRegistry.GetAll().FirstOrDefault(m =>
                    string.Equals(m.Manifest.UniqueID?.Trim(), uniqueId, StringComparison.OrdinalIgnoreCase));

            if (modInfo == null)
            {
                var loadedCodeMods = new JArray(
                    Helper.ModRegistry.GetAll()
                        .Where(m => !m.IsContentPack)
                        .Select(m => m.Manifest.UniqueID)
                        .Take(25));
                return new JObject
                {
                    ["ok"] = true,
                    ["loaded"] = false,
                    ["uniqueId"] = uniqueId,
                    ["pid"] = curPid,
                    ["modsPath"] = activeModsPath,
                    ["probeReason"] = "not_found_in_mod_registry",
                    ["loadedModIds"] = loadedCodeMods
                };
            }

            string? dirPath = modInfo.GetType().GetProperty("DirectoryPath", HotAllFlags)?.GetValue(modInfo) as string;
            if (modInfo.IsContentPack)
            {
                return new JObject
                {
                    ["ok"] = true,
                    ["loaded"] = true,
                    ["isContentPack"] = true,
                    ["uniqueId"] = modInfo.Manifest.UniqueID,
                    ["directoryPath"] = dirPath
                };
            }

            object? rawModObj = modInfo.GetType().GetProperty("Mod", HotAllFlags)?.GetValue(modInfo);
            if (rawModObj == null)
            {
                var metaIface = modInfo.GetType().GetInterfaces().FirstOrDefault(i => i.Name == "IModMetadata");
                rawModObj = metaIface?.GetProperty("Mod", HotAllFlags)?.GetValue(modInfo);
            }

            Mod? modInstance = rawModObj as Mod;
            if (modInstance == null)
            {
                return new JObject
                {
                    ["ok"] = true,
                    ["loaded"] = false,
                    ["uniqueId"] = modInfo.Manifest.UniqueID,
                    ["directoryPath"] = dirPath,
                    ["pid"] = curPid,
                    ["modsPath"] = activeModsPath,
                    ["probeReason"] = rawModObj == null ? "mod_instance_null" : "mod_not_subclass_of_Mod",
                    ["modObjectType"] = rawModObj?.GetType().FullName
                };
            }

            Type entryType = modInstance.GetType();
            Assembly activeAsm = entryType.Assembly;
            object? apiObj = modInfo.GetType().GetProperty("Api", HotAllFlags)?.GetValue(modInfo);

            var dependentMods = new JArray();
            foreach (var other in Helper.ModRegistry.GetAll())
            {
                if (string.Equals(other.Manifest.UniqueID, modInfo.Manifest.UniqueID, StringComparison.OrdinalIgnoreCase))
                    continue;
                var deps = other.Manifest.Dependencies;
                if (deps != null && deps.Any(d => d != null && d.IsRequired && string.Equals(d.UniqueID, modInfo.Manifest.UniqueID, StringComparison.OrdinalIgnoreCase)))
                {
                    dependentMods.Add(other.Manifest.UniqueID);
                }
            }

            int nextGen = Interlocked.Increment(ref _hotReloadProbeSequence);
            return new JObject
            {
                ["ok"] = true,
                ["loaded"] = true,
                ["isContentPack"] = false,
                ["uniqueId"] = modInfo.Manifest.UniqueID,
                ["directoryPath"] = dirPath,
                ["activeAssemblyName"] = activeAsm.GetName().Name,
                ["activeModuleVersionId"] = entryType.Module.ModuleVersionId.ToString("N"),
                ["entryTypeFullName"] = entryType.FullName,
                ["hasProvidedApi"] = apiObj != null,
                ["dependentMods"] = dependentMods,
                ["generation"] = nextGen,
                ["appliedHotReloadGeneration"] = AppliedHotReloadGeneration
            };
        }

        private JObject HandleHotReloadCSharp(JObject req)
        {
            var sw = Stopwatch.StartNew();
            string? uniqueId = req.Value<string>("uniqueId")?.Trim();
            string tier = (req.Value<string>("tier") ?? "patch").Trim().ToLowerInvariant();
            int generation = req.Value<int?>("generation") ?? Interlocked.Increment(ref _hotReloadProbeSequence);
            bool reloadMap = req.Value<bool?>("reloadMap") == true;

            if (string.IsNullOrWhiteSpace(uniqueId))
                return new JObject { ["ok"] = false, ["error"] = "Missing `uniqueId` for hot_reload_csharp." };

            IModInfo? modInfo = Helper.ModRegistry.Get(uniqueId!);
            if (modInfo == null)
                return new JObject { ["ok"] = false, ["error"] = $"Mod `{uniqueId}` is not loaded in this SMAPI session. Run `sdv-dev restart --project <ModDir>` once to load it." };

            Mod? oldMod = modInfo.GetType().GetProperty("Mod", HotAllFlags)?.GetValue(modInfo) as Mod;
            if (oldMod == null)
                return new JObject { ["ok"] = false, ["error"] = $"Mod `{uniqueId}` has no C# `Mod` entry instance." };

            // 1. 刷新 i18n 翻译缓存与显式指定的 GameContent 资源缓存
            bool reloadedTranslations = TryReloadSmapiTranslations();
            var invalidatedAssets = InvalidateRequestedAssets(req["assets"] as JArray, ref reloadMap);

            if (tier == "patch")
            {
                return ApplyTier1MethodHotPatch(
                    req,
                    modInfo,
                    oldMod,
                    uniqueId!,
                    generation,
                    reloadMap,
                    reloadedTranslations,
                    invalidatedAssets,
                    sw);
            }

            if (tier == "remount")
            {
                return ApplyTier2InstanceRemount(
                    req,
                    modInfo,
                    oldMod,
                    uniqueId!,
                    generation,
                    reloadMap,
                    reloadedTranslations,
                    invalidatedAssets,
                    sw);
            }

            return new JObject { ["ok"] = false, ["error"] = $"Unsupported hot-reload tier `{tier}`." };
        }

        private JObject ApplyTier1MethodHotPatch(
            JObject req,
            IModInfo modInfo,
            Mod liveMod,
            string uniqueId,
            int generation,
            bool reloadMap,
            bool reloadedTranslations,
            List<string> invalidatedAssets,
            Stopwatch sw)
        {
            string hotHarmonyId = $"SdvDev.HotReload.{uniqueId}";
            var hotHarmony = new Harmony(hotHarmonyId);

            // 先撤销上一轮 Tier-1 热补丁并释放旧补丁 Collectible ALC，使连续 N 次修改与代码回退都能相对同一 MVID 基线幂等叠加！
            _lastTier1PatchedOriginals.TryRemove(uniqueId, out var previouslyPatchedMethods);
            try { hotHarmony.UnpatchAll(hotHarmonyId); } catch { }
            if (_activeTier1PatchContexts.TryRemove(uniqueId, out var prevPatchAlc))
            {
                try { prevPatchAlc.Unload(); } catch { }
            }

            var patchedMethodsOut = new JArray();
            var newlyPatchedOriginals = new List<MethodBase>();
            var patchArr = req["patches"] as JArray;
            string? patchAsmB64 = req.Value<string>("patchAssemblyBase64");

            if (patchArr != null && patchArr.Count > 0 && !string.IsNullOrWhiteSpace(patchAsmB64))
            {
                byte[] patchBytes = Convert.FromBase64String(patchAsmB64!);
                Assembly targetModAsm = liveMod.GetType().Assembly;
                var patchAlc = new CollectibleModLoadContext($"SdvHotPatch_{uniqueId}_{generation}", targetModAsm);

                try
                {
                    using var ms = new MemoryStream(patchBytes, writable: false);
                    Assembly patchAsm = patchAlc.LoadFromStream(ms);

                    foreach (var item in patchArr.OfType<JObject>())
                    {
                        string targetType = item.Value<string>("TargetClrTypeName") ?? item.Value<string>("targetClrTypeName") ?? string.Empty;
                        string targetMethod = item.Value<string>("TargetMethodName") ?? item.Value<string>("targetMethodName") ?? string.Empty;
                        bool isStatic = item.Value<bool?>("IsStatic") ?? item.Value<bool?>("isStatic") ?? false;
                        var paramTypesTok = (item["ParameterClrTypes"] ?? item["parameterClrTypes"]) as JArray;
                        var paramTypes = paramTypesTok?.Values<string>().Where(s => s != null).Select(s => s!).ToList() ?? new List<string>();
                        string patchContainer = item.Value<string>("PatchContainerTypeName") ?? item.Value<string>("patchContainerTypeName") ?? string.Empty;
                        string prefixName = item.Value<string>("PrefixMethodName") ?? item.Value<string>("prefixMethodName") ?? string.Empty;

                        MethodBase? origMethod = ResolveTargetMethodForHotPatch(targetModAsm, targetType, targetMethod, isStatic, paramTypes);
                        if (origMethod == null)
                        {
                            throw new MissingMethodException($"Target method `{targetType}.{targetMethod}` not found in loaded assembly `{targetModAsm.GetName().Name}`.");
                        }

                        Type? containerType = patchAsm.GetType(patchContainer, throwOnError: false);
                        MethodInfo? prefixMethod = containerType?.GetMethod(prefixName, BindingFlags.Public | BindingFlags.Static);
                        if (prefixMethod == null)
                        {
                            throw new MissingMethodException($"Generated prefix `{patchContainer}.{prefixName}` not found in patch assembly.");
                        }

                        var hmPrefix = new HarmonyMethod(prefixMethod) { priority = Priority.First };
                        hotHarmony.Patch(origMethod, prefix: hmPrefix);
                        newlyPatchedOriginals.Add(origMethod);
                        patchedMethodsOut.Add($"{origMethod.DeclaringType?.Name}.{origMethod.Name}");
                    }

                    _activeTier1PatchContexts[uniqueId] = patchAlc;
                    _lastTier1PatchedOriginals[uniqueId] = newlyPatchedOriginals;
                }
                catch (Exception ex)
                {
                    try { hotHarmony.UnpatchAll(hotHarmonyId); } catch { }
                    try { patchAlc.Unload(); } catch { }
                    return new JObject
                    {
                        ["ok"] = false,
                        ["stage"] = "harmony_hot_patch",
                        ["error"] = $"Failed applying Tier-1 method patch: {ex.Message}",
                        ["stack"] = ex.ToString()
                    };
                }
            }

            // 【防 CoreCLR JIT 内联吞补丁关键机制】：
            // 若被 Tier-1 热替换的方法本身是一个短小的 `[HarmonyPrefix]`/`[HarmonyPostfix]`/`[HarmonyFinalizer]`（如 `Postfix` 仅几字节 IL），
            // 外层被补丁的目标方法在首次生成 `DynamicMethod` 时可能已将该小函数 JIT 内联进外层包装器机器码中！
            // 此刻 `hotHarmony.Patch(origMethod)` 已为 `origMethod` 钉上 `NoInlining` 标记并改写入口跳转，
            // 只需对引用了 `origMethod` 的外层 Harmony 目标执行一次 `PatchProcessor.Patch()` 重新生成包装器即可立即解除旧内联！
            var affectedHarmonyPatchMethods = new HashSet<MethodBase>();
            if (previouslyPatchedMethods != null)
            {
                foreach (var pm in previouslyPatchedMethods) affectedHarmonyPatchMethods.Add(pm);
            }
            foreach (var nm in newlyPatchedOriginals) affectedHarmonyPatchMethods.Add(nm);
            if (affectedHarmonyPatchMethods.Count > 0)
            {
                RefreshOuterHarmonyTargetsUsingPatchMethods(hotHarmony, affectedHarmonyPatchMethods);
            }

            // 同步热刷新 `.mgfxo` Effect 实例、自动重建持有旧 Effect/EffectParameter 的包装对象，并触发可选的模组自定义 `OnHotReloaded()` 钩子
            var reloadedShaders = new List<string>();
            var reboundWrappers = new List<string>();
            HotReloadModShadersInMemory(modInfo, req["compiledShaders"] as JArray, reloadedShaders, reboundWrappers, out string? shaderHook);
            string? hotHook = TryInvokeOptionalModHook(liveMod, "OnHotReloaded");
            string? reloadedLocation = MaybeReloadCurrentLocationMap(reloadMap);
            int appliedGen = Interlocked.Increment(ref _appliedHotReloadGeneration);

            sw.Stop();
            Monitor.Log(
                $"[HotReload Tier-1] Patched {patchedMethodsOut.Count} method(s), {reloadedShaders.Count} shader(s), {reboundWrappers.Count} wrapper(s) on `{uniqueId}` in {sw.Elapsed.TotalMilliseconds:0.0} ms (state preserved).",
                LogLevel.Info);

            return new JObject
            {
                ["ok"] = true,
                ["mode"] = "hot_patch_methods",
                ["tier"] = "patch",
                ["uniqueId"] = uniqueId,
                ["hotReloadGeneration"] = appliedGen,
                ["activeAssemblyName"] = liveMod.GetType().Assembly.GetName().Name,
                ["activeModuleVersionId"] = liveMod.GetType().Module.ModuleVersionId.ToString("N"),
                ["patchedMethodCount"] = patchedMethodsOut.Count,
                ["patchedMethods"] = patchedMethodsOut,
                ["reloadedShaders"] = reloadedShaders.Count > 0 ? new JArray(reloadedShaders) : null,
                ["reboundShaderWrappers"] = new JArray(reboundWrappers),
                ["shaderReloadHook"] = shaderHook,
                ["hotReloadHook"] = hotHook,
                ["reloadedTranslations"] = reloadedTranslations,
                ["invalidatedAssets"] = new JArray(invalidatedAssets),
                ["reloadedLocation"] = reloadedLocation,
                ["statePreserved"] = true,
                ["inGameElapsedMs"] = Math.Round(sw.Elapsed.TotalMilliseconds, 2)
            };
        }

        private JObject ApplyTier2InstanceRemount(
            JObject req,
            IModInfo modInfo,
            Mod oldMod,
            string uniqueId,
            int generation,
            bool reloadMap,
            bool reloadedTranslations,
            List<string> invalidatedAssets,
            Stopwatch sw)
        {
            string? fullAsmB64 = req.Value<string>("fullAssemblyBase64");
            if (string.IsNullOrWhiteSpace(fullAsmB64))
                return new JObject { ["ok"] = false, ["error"] = "Missing `fullAssemblyBase64` for Tier-2 remount." };

            byte[] peBytes = Convert.FromBase64String(fullAsmB64!);
            string? fullPdbB64 = req.Value<string>("fullPdbBase64");
            byte[]? pdbBytes = !string.IsNullOrWhiteSpace(fullPdbB64) ? Convert.FromBase64String(fullPdbB64!) : null;

            // 1. 先在独立的可回收 ALC 中加载新程序集并验证入口类型，确保万无一失后再解绑旧实例！
            var newAlc = new CollectibleModLoadContext($"SdvHotRemount_{uniqueId}_{generation}");
            Assembly newAsm;
            Type? newEntryType;
            try
            {
                using var peStream = new MemoryStream(peBytes, writable: false);
                using var pdbStream = pdbBytes != null && pdbBytes.Length > 0 ? new MemoryStream(pdbBytes, writable: false) : null;
                newAsm = pdbStream != null
                    ? newAlc.LoadFromStream(peStream, pdbStream)
                    : newAlc.LoadFromStream(peStream);

                newEntryType = newAsm.GetTypes().FirstOrDefault(t => !t.IsAbstract && typeof(Mod).IsAssignableFrom(t));
                if (newEntryType == null || newEntryType.GetConstructor(Type.EmptyTypes) == null)
                {
                    newAlc.Unload();
                    return new JObject
                    {
                        ["ok"] = false,
                        ["stage"] = "remount_load",
                        ["error"] = $"No concrete `StardewModdingAPI.Mod` subclass with parameterless constructor found in `{newAsm.GetName().Name}`."
                    };
                }
            }
            catch (Exception ex)
            {
                try { newAlc.Unload(); } catch { }
                return new JObject
                {
                    ["ok"] = false,
                    ["stage"] = "remount_load",
                    ["error"] = $"Failed loading remount assembly: {ex.Message}"
                };
            }

            Assembly oldModAsm = oldMod.GetType().Assembly;

            // 2. 彻底解绑旧模组实例的 Harmony 补丁（含 Tier-1 补丁、默认 UniqueID 补丁及任何声明在 oldModAsm 内的自定义 Harmony ID 补丁）
            int unpatchedHarmonyCount = UnpatchAllHarmonyOwnedByMod(uniqueId, oldModAsm);

            // 3. 彻底移除 SMAPI EventManager 中属于该模组的全部事件处理器，并重置 `CachedHandlers = null` 与 `HasListeners`
            int removedEventsCount = UnsubscribeAllSmapiEventsForMod(modInfo, uniqueId);

            // 4. 移除 SMAPI CommandManager 中由该模组注册的控制台命令，防止重跑 `Entry()` 时抛重名异常
            int removedCommandsCount = RemoveAllConsoleCommandsForMod(modInfo, uniqueId);

            // 5. 若安装了 GenericModConfigMenu (GMCM)，自动注销旧配置菜单以便 `GameLaunched` 重放时干净重建
            bool unregisteredGmcm = TryUnregisterGmcmForMod(oldMod.ModManifest);

            // 6. 关闭正由旧程序集持有的活动菜单或 HUD 悬浮组件，避免旧类型 UI 继续收发帧更新
            bool closedStaleMenu = CleanupStaleMenusFromAssembly(oldModAsm);

            // 7. 释放旧实例持有的非共享 GPU 资源（Effect / RenderTarget2D）及自定义 Dispose(true)
            int disposedGpuResources = DisposeStandaloneModGpuFields(oldMod);
            TryInvokeModDisposeOverride(oldMod);

            if (_activeTier1PatchContexts.TryRemove(uniqueId, out var oldPatchAlc))
            {
                try { oldPatchAlc.Unload(); } catch { }
            }
            _lastTier1PatchedOriginals.TryRemove(uniqueId, out _);
            if (_activeTier2RemountContexts.TryRemove(uniqueId, out var oldRemountAlc))
            {
                try { oldRemountAlc.Unload(); } catch { }
            }

            // 8. 实例化新 `Mod` 并挂载进 SMAPI `ModMetadata`，复刻 `SCore` 启动与进档生命周期重放！
            Mod newMod;
            var replayedEvents = new JArray();
            var replayWarnings = new JArray();
            try
            {
                _activeTier2RemountContexts[uniqueId] = newAlc;
                string? simpleAsmName = newAsm.GetName().Name;
                if (!string.IsNullOrEmpty(simpleAsmName))
                    _activeRemountedAssembliesBySimpleName[simpleAsmName!] = newAsm;

                newMod = (Mod)Activator.CreateInstance(newEntryType)!;
                typeof(Mod).GetProperty(nameof(Mod.ModManifest), HotAllFlags)?.SetValue(newMod, oldMod.ModManifest);
                typeof(Mod).GetProperty(nameof(Mod.Helper), HotAllFlags)?.SetValue(newMod, oldMod.Helper);
                typeof(Mod).GetProperty(nameof(Mod.Monitor), HotAllFlags)?.SetValue(newMod, oldMod.Monitor);

                BindNewModInstanceToMetadata(modInfo, newMod);

                PushRunningModContext(modInfo, () =>
                {
                    newMod.Entry(newMod.Helper);
                });

                object? newApi = null;
                PushRunningModContext(modInfo, () =>
                {
                    newApi = newMod.GetApi();
                });
                modInfo.GetType().GetMethod("SetApi", HotAllFlags)?.Invoke(modInfo, new[] { newApi });

                // 仅向【当前被重挂载模组】新注册的处理器定向重放生命周期事件，绝不惊动其他已加载模组！
                if (ReplayLifecycleEventToSingleMod(modInfo, uniqueId, "GameLaunched", new GameLaunchedEventArgs(), out string? glErr))
                    replayedEvents.Add("GameLaunched");
                else if (glErr != null)
                    replayWarnings.Add(glErr);

                if (Context.IsWorldReady)
                {
                    if (ReplayLifecycleEventToSingleMod(modInfo, uniqueId, "SaveLoaded", new SaveLoadedEventArgs(), out string? slErr))
                        replayedEvents.Add("SaveLoaded");
                    else if (slErr != null)
                        replayWarnings.Add(slErr);

                    if (ReplayLifecycleEventToSingleMod(modInfo, uniqueId, "DayStarted", new DayStartedEventArgs(), out string? dsErr))
                        replayedEvents.Add("DayStarted");
                    else if (dsErr != null)
                        replayWarnings.Add(dsErr);
                }
            }
            catch (Exception ex)
            {
                return new JObject
                {
                    ["ok"] = false,
                    ["stage"] = "remount_entry",
                    ["error"] = $"Mod remount failed during Entry/lifecycle replay: {ex.Message}",
                    ["stack"] = ex.ToString()
                };
            }

            var reloadedShaders = new List<string>();
            var reboundWrappers = new List<string>();
            HotReloadModShadersInMemory(modInfo, req["compiledShaders"] as JArray, reloadedShaders, reboundWrappers, out string? shaderHook);
            string? hotHook = TryInvokeOptionalModHook(newMod, "OnHotReloaded");
            string? reloadedLocation = MaybeReloadCurrentLocationMap(reloadMap);
            int appliedGen = Interlocked.Increment(ref _appliedHotReloadGeneration);

            // 触发一次轻量非阻塞代数回收提示，加速刚解绑的 Collectible ALC 释放
            GC.Collect(0, GCCollectionMode.Optimized, blocking: false);

            sw.Stop();
            Monitor.Log(
                $"[HotReload Tier-2] Remounted `{uniqueId}` (gen #{generation}, unpatched={unpatchedHarmonyCount}, eventsCleaned={removedEventsCount}, replayed=[{string.Join(",", replayedEvents)}]) in {sw.Elapsed.TotalMilliseconds:0.0} ms.",
                LogLevel.Info);

            return new JObject
            {
                ["ok"] = true,
                ["mode"] = "hot_remount_instance",
                ["tier"] = "remount",
                ["uniqueId"] = uniqueId,
                ["generation"] = generation,
                ["hotReloadGeneration"] = appliedGen,
                ["activeAssemblyName"] = newAsm.GetName().Name,
                ["activeModuleVersionId"] = newMod.GetType().Module.ModuleVersionId.ToString("N"),
                ["unpatchedHarmonyMethods"] = unpatchedHarmonyCount,
                ["removedEventHandlers"] = removedEventsCount,
                ["removedConsoleCommands"] = removedCommandsCount,
                ["unregisteredGmcm"] = unregisteredGmcm,
                ["closedStaleMenu"] = closedStaleMenu,
                ["disposedGpuFields"] = disposedGpuResources,
                ["replayedLifecycleEvents"] = replayedEvents,
                ["replayWarnings"] = replayWarnings.Count > 0 ? replayWarnings : null,
                ["reloadedShaders"] = reloadedShaders.Count > 0 ? new JArray(reloadedShaders) : null,
                ["reboundShaderWrappers"] = new JArray(reboundWrappers),
                ["shaderReloadHook"] = shaderHook,
                ["hotReloadHook"] = hotHook,
                ["reloadedTranslations"] = reloadedTranslations,
                ["invalidatedAssets"] = new JArray(invalidatedAssets),
                ["reloadedLocation"] = reloadedLocation,
                ["statePreserved"] = false,
                ["inGameElapsedMs"] = Math.Round(sw.Elapsed.TotalMilliseconds, 2)
            };
        }

        private static void RefreshOuterHarmonyTargetsUsingPatchMethods(Harmony harmonyInstance, HashSet<MethodBase> modifiedPatchMethods)
        {
            List<MethodBase> allPatched;
            try
            {
                allPatched = Harmony.GetAllPatchedMethods().Where(m => m != null && !modifiedPatchMethods.Contains(m)).ToList();
            }
            catch
            {
                return;
            }

            foreach (var outerTarget in allPatched)
            {
                Patches? info;
                try { info = Harmony.GetPatchInfo(outerTarget); }
                catch { continue; }
                if (info == null)
                    continue;

                bool usesAny = (info.Prefixes != null && info.Prefixes.Any(p => p?.PatchMethod != null && modifiedPatchMethods.Contains(p.PatchMethod))) ||
                               (info.Postfixes != null && info.Postfixes.Any(p => p?.PatchMethod != null && modifiedPatchMethods.Contains(p.PatchMethod))) ||
                               (info.Finalizers != null && info.Finalizers.Any(p => p?.PatchMethod != null && modifiedPatchMethods.Contains(p.PatchMethod)));
                if (usesAny)
                {
                    try
                    {
                        harmonyInstance.CreateProcessor(outerTarget).Patch();
                    }
                    catch { }
                }
            }
        }

        private static MethodBase? ResolveTargetMethodForHotPatch(
            Assembly modAssembly,
            string targetClrTypeName,
            string targetMethodName,
            bool isStatic,
            List<string> paramClrTypes)
        {
            Type? declType = modAssembly.GetType(targetClrTypeName, throwOnError: false, ignoreCase: false);
            if (declType == null)
                return null;

            BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly |
                                 (isStatic ? BindingFlags.Static : BindingFlags.Instance);

            var candidates = declType.GetMethods(flags)
                .Where(m => m.Name == targetMethodName && !m.IsGenericMethod && m.GetParameters().Length == paramClrTypes.Count)
                .ToList();

            if (candidates.Count == 0)
                return null;
            if (candidates.Count == 1)
                return candidates[0];

            foreach (var cand in candidates)
            {
                var ps = cand.GetParameters();
                bool match = true;
                for (int i = 0; i < ps.Length; i++)
                {
                    if (!string.Equals(FormatRuntimeParameterTypeName(ps[i].ParameterType), paramClrTypes[i], StringComparison.Ordinal))
                    {
                        match = false;
                        break;
                    }
                }
                if (match)
                    return cand;
            }

            return candidates[0];
        }

        private static string FormatRuntimeParameterTypeName(Type t)
        {
            if (t.IsByRef)
                return FormatRuntimeParameterTypeName(t.GetElementType()!) + "&";
            if (t.IsArray)
            {
                int rank = t.GetArrayRank();
                string suffix = rank == 1 ? "[]" : "[" + new string(',', rank - 1) + "]";
                return FormatRuntimeParameterTypeName(t.GetElementType()!) + suffix;
            }
            if (t.IsGenericType)
            {
                Type def = t.GetGenericTypeDefinition();
                string defName = def.FullName ?? def.Name;
                string args = string.Join(",", t.GetGenericArguments().Select(FormatRuntimeParameterTypeName));
                return $"{defName}[{args}]";
            }
            return t.FullName ?? t.Name;
        }

        private static int UnpatchAllHarmonyOwnedByMod(string uniqueId, Assembly oldModAsm)
        {
            int touched = 0;
            try
            {
                string tier1Id = $"SdvDev.HotReload.{uniqueId}";
                new Harmony(tier1Id).UnpatchAll(tier1Id);
            }
            catch { }

            var cleaner = new Harmony($"SdvDev.Cleaner.{uniqueId}");
            List<MethodBase> allPatched;
            try
            {
                allPatched = Harmony.GetAllPatchedMethods().Where(m => m != null).ToList();
            }
            catch
            {
                return 0;
            }

            foreach (var target in allPatched)
            {
                Patches? info;
                try { info = Harmony.GetPatchInfo(target); }
                catch { continue; }
                if (info == null)
                    continue;

                var toRemove = new List<MethodInfo>();
                CollectModPatches(info.Prefixes, uniqueId, oldModAsm, toRemove);
                CollectModPatches(info.Postfixes, uniqueId, oldModAsm, toRemove);
                CollectModPatches(info.Transpilers, uniqueId, oldModAsm, toRemove);
                CollectModPatches(info.Finalizers, uniqueId, oldModAsm, toRemove);

                if (toRemove.Count > 0)
                {
                    touched++;
                    foreach (var patchMethod in toRemove)
                    {
                        try { cleaner.Unpatch(target, patchMethod); } catch { }
                    }
                }
            }

            return touched;
        }

        private static void CollectModPatches(
            System.Collections.ObjectModel.ReadOnlyCollection<Patch>? list,
            string uniqueId,
            Assembly oldModAsm,
            List<MethodInfo> sink)
        {
            if (list == null)
                return;
            foreach (var p in list)
            {
                if (p?.PatchMethod == null)
                    continue;
                if (string.Equals(p.owner, uniqueId, StringComparison.OrdinalIgnoreCase) ||
                    p.PatchMethod.DeclaringType?.Assembly == oldModAsm)
                {
                    if (!sink.Contains(p.PatchMethod))
                        sink.Add(p.PatchMethod);
                }
            }
        }

        private static object? GetSmapiSCoreInstance()
        {
            Type? scoreType = typeof(Mod).Assembly.GetType("StardewModdingAPI.Framework.SCore", throwOnError: false);
            return scoreType?.GetProperty("Instance", HotAllFlags)?.GetValue(null);
        }

        /// <summary>
        /// 扫描 SMAPI `SCore.EventManager` 下的全部 `ManagedEvent&lt;T&gt;` 实例，精准剔除属于目标模组的事件回调。
        /// 关键：SMAPI `ManagedEvent.Raise()` 读取的是 `CachedHandlers` 快照数组并检查 `HasListeners`，
        /// 因此移除 `Handlers` 列表项后必须同步置 `CachedHandlers = null`、`HasListeners = Handlers.Count != 0`、`HasRemovedHandlers = true`！
        /// </summary>
        private static int UnsubscribeAllSmapiEventsForMod(IModInfo modInfo, string uniqueId)
        {
            object? score = GetSmapiSCoreInstance();
            object? eventManager = score?.GetType().GetField("EventManager", HotAllFlags)?.GetValue(score);
            if (eventManager == null)
                return 0;

            int removedTotal = 0;
            foreach (var field in eventManager.GetType().GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                object? managedEvt = field.GetValue(eventManager);
                if (managedEvt == null)
                    continue;

                Type evtType = managedEvt.GetType();
                FieldInfo? handlersField = evtType.GetField("Handlers", HotAllFlags);
                if (handlersField?.GetValue(managedEvt) is not IList handlersList)
                    continue;

                lock (handlersList)
                {
                    int removedHere = 0;
                    for (int i = handlersList.Count - 1; i >= 0; i--)
                    {
                        object? entry = handlersList[i];
                        if (entry == null)
                            continue;
                        if (IsHandlerOwnedByMod(entry, modInfo, uniqueId))
                        {
                            handlersList.RemoveAt(i);
                            removedHere++;
                        }
                    }

                    if (removedHere > 0)
                    {
                        removedTotal += removedHere;
                        evtType.GetField("CachedHandlers", HotAllFlags)?.SetValue(managedEvt, null);
                        evtType.GetField("HasRemovedHandlers", HotAllFlags)?.SetValue(managedEvt, true);
                        evtType.GetProperty("HasListeners", HotAllFlags)?.SetValue(managedEvt, handlersList.Count != 0);
                    }
                }
            }

            return removedTotal;
        }

        private static bool ReplayLifecycleEventToSingleMod<TEventArgs>(
            IModInfo modInfo,
            string uniqueId,
            string eventFieldName,
            TEventArgs args,
            out string? errorSummary)
        {
            errorSummary = null;
            object? score = GetSmapiSCoreInstance();
            object? eventManager = score?.GetType().GetField("EventManager", HotAllFlags)?.GetValue(score);
            if (eventManager == null)
                return false;

            object? managedEvt = eventManager.GetType().GetField(eventFieldName, HotAllFlags)?.GetValue(eventManager);
            if (managedEvt == null)
                return false;

            if (managedEvt.GetType().GetField("Handlers", HotAllFlags)?.GetValue(managedEvt) is not IList handlersList)
                return false;

            var modDelegates = new List<Delegate>();
            lock (handlersList)
            {
                foreach (object? entry in handlersList)
                {
                    if (entry != null && IsHandlerOwnedByMod(entry, modInfo, uniqueId))
                    {
                        if (entry.GetType().GetProperty("Handler", HotAllFlags)?.GetValue(entry) is Delegate del)
                            modDelegates.Add(del);
                    }
                }
            }

            if (modDelegates.Count == 0)
                return false;

            foreach (var del in modDelegates)
            {
                try
                {
                    PushRunningModContext(modInfo, () =>
                    {
                        del.DynamicInvoke(null, args);
                    });
                }
                catch (Exception ex)
                {
                    Exception inner = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                    errorSummary = $"{eventFieldName}: {inner.Message}";
                }
            }

            return true;
        }

        private static bool IsHandlerOwnedByMod(object managedEventHandlerEntry, IModInfo targetModInfo, string uniqueId)
        {
            object? sourceMod = managedEventHandlerEntry.GetType().GetProperty("SourceMod", HotAllFlags)?.GetValue(managedEventHandlerEntry);
            if (sourceMod == null)
                return false;
            if (ReferenceEquals(sourceMod, targetModInfo))
                return true;
            if (sourceMod is IModInfo info && string.Equals(info.Manifest.UniqueID, uniqueId, StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }

        private static int RemoveAllConsoleCommandsForMod(IModInfo modInfo, string uniqueId)
        {
            object? score = GetSmapiSCoreInstance();
            object? cmdManager = score?.GetType().GetField("CommandManager", HotAllFlags)?.GetValue(score);
            if (cmdManager?.GetType().GetField("Commands", HotAllFlags)?.GetValue(cmdManager) is not IDictionary cmdDict)
                return 0;

            var keysToRemove = new List<object>();
            foreach (DictionaryEntry de in cmdDict)
            {
                object? cmdObj = de.Value;
                if (cmdObj == null)
                    continue;
                object? cmdMod = cmdObj.GetType().GetProperty("Mod", HotAllFlags)?.GetValue(cmdObj);
                if (ReferenceEquals(cmdMod, modInfo) ||
                    (cmdMod is IModInfo info && string.Equals(info.Manifest.UniqueID, uniqueId, StringComparison.OrdinalIgnoreCase)))
                {
                    keysToRemove.Add(de.Key);
                }
            }

            foreach (var key in keysToRemove)
            {
                cmdDict.Remove(key);
            }
            return keysToRemove.Count;
        }

        private bool TryUnregisterGmcmForMod(IManifest modManifest)
        {
            try
            {
                IModInfo? gmcmInfo = Helper.ModRegistry.Get("spacechase0.GenericModConfigMenu");
                if (gmcmInfo == null)
                    return false;

                object? gmcmApi = gmcmInfo.GetType().GetProperty("Api", HotAllFlags)?.GetValue(gmcmInfo);
                if (gmcmApi == null)
                    return false;

                MethodInfo? unregister = gmcmApi.GetType().GetMethod("Unregister", new[] { typeof(IManifest) });
                if (unregister == null)
                    return false;

                unregister.Invoke(gmcmApi, new object[] { modManifest });
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool CleanupStaleMenusFromAssembly(Assembly oldModAsm)
        {
            bool closedAny = false;
            if (Game1.activeClickableMenu != null && Game1.activeClickableMenu.GetType().Assembly == oldModAsm)
            {
                try { Game1.exitActiveMenu(); } catch { }
                Game1.activeClickableMenu = null;
                closedAny = true;
            }

            if (TitleMenu.subMenu != null && TitleMenu.subMenu.GetType().Assembly == oldModAsm)
            {
                TitleMenu.subMenu = null;
                closedAny = true;
            }

            if (Game1.onScreenMenus != null)
            {
                for (int i = Game1.onScreenMenus.Count - 1; i >= 0; i--)
                {
                    var hudMenu = Game1.onScreenMenus[i];
                    if (hudMenu != null && hudMenu.GetType().Assembly == oldModAsm)
                    {
                        Game1.onScreenMenus.RemoveAt(i);
                        closedAny = true;
                    }
                }
            }

            return closedAny;
        }

        private int DisposeStandaloneModGpuFields(Mod oldMod)
        {
            int count = 0;
            foreach (var f in oldMod.GetType().GetFields(HotAllFlags))
            {
                try
                {
                    object? val = f.IsStatic ? f.GetValue(null) : f.GetValue(oldMod);
                    if (val is RenderTarget2D rt && !rt.IsDisposed)
                    {
                        rt.Dispose();
                        count++;
                    }
                    else if (val is Effect fx && !fx.IsDisposed && fx.GetType() == typeof(Effect))
                    {
                        fx.Dispose();
                        count++;
                    }
                }
                catch (Exception ex)
                {
                    Monitor.Log($"[HotReload] Dispose old GPU resource `{f.Name}` skipped: {ex.Message}", LogLevel.Trace);
                }
            }
            return count;
        }

        private void TryInvokeModDisposeOverride(Mod oldMod)
        {
            try
            {
                MethodInfo? disp = oldMod.GetType().GetMethod("Dispose", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, new[] { typeof(bool) }, null);
                if (disp != null && disp.DeclaringType != typeof(Mod))
                {
                    disp.Invoke(oldMod, new object[] { true });
                }
            }
            catch (Exception ex)
            {
                Monitor.Log($"[HotReload] Old Mod.Dispose(true) invocation failed: {ex.Message}", LogLevel.Trace);
            }
        }

        private static void BindNewModInstanceToMetadata(IModInfo modInfo, Mod newMod)
        {
            Type metaType = modInfo.GetType();
            object? translations = metaType.GetProperty("Translations", HotAllFlags)?.GetValue(modInfo);
            MethodInfo? setMod = metaType.GetMethods(HotAllFlags)
                .FirstOrDefault(m => m.Name == "SetMod" && m.GetParameters().Length == 2 && typeof(IMod).IsAssignableFrom(m.GetParameters()[0].ParameterType));

            if (setMod != null && translations != null)
            {
                setMod.Invoke(modInfo, new[] { newMod, translations });
            }
            else
            {
                metaType.GetProperty("Mod", HotAllFlags)?.SetValue(modInfo, newMod);
            }
        }

        private static void PushRunningModContext(IModInfo modInfo, Action action)
        {
            object? stackObj = typeof(Context).GetProperty("HeuristicModsRunningCode", HotAllFlags)?.GetValue(null);
            MethodInfo? pushMethod = stackObj?.GetType().GetMethod("Push", HotAllFlags);
            MethodInfo? tryPopMethod = stackObj?.GetType().GetMethods(HotAllFlags).FirstOrDefault(m => m.Name == "TryPop" && m.GetParameters().Length == 1);

            bool pushed = false;
            if (stackObj != null && pushMethod != null)
            {
                try
                {
                    pushMethod.Invoke(stackObj, new object[] { modInfo });
                    pushed = true;
                }
                catch { }
            }

            try
            {
                action();
            }
            finally
            {
                if (pushed && stackObj != null && tryPopMethod != null)
                {
                    try { tryPopMethod.Invoke(stackObj, new object?[] { null }); } catch { }
                }
            }
        }

        private bool TryReloadSmapiTranslations()
        {
            try
            {
                object? score = GetSmapiSCoreInstance();
                MethodInfo? reloadNoArgs = score?.GetType().GetMethod("ReloadTranslations", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, Type.EmptyTypes, null);
                if (reloadNoArgs != null)
                {
                    reloadNoArgs.Invoke(score, null);
                    return true;
                }
            }
            catch (Exception ex)
            {
                Monitor.Log($"[HotReload] ReloadTranslations skipped: {ex.Message}", LogLevel.Trace);
            }
            return false;
        }

        private List<string> InvalidateRequestedAssets(JArray? assetsArr, ref bool reloadMap)
        {
            var invalidated = new List<string>();
            if (assetsArr == null)
                return invalidated;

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

            return invalidated;
        }

        private static string? MaybeReloadCurrentLocationMap(bool reloadMap)
        {
            if (reloadMap && Context.IsWorldReady && Game1.currentLocation != null)
            {
                var loc = Game1.currentLocation;
                loc.reloadMap();
                loc.updateDoors();
                loc.updateWarps();
                loc.resetForPlayerEntry();
                return loc.NameOrUniqueName;
            }
            return null;
        }

        private static string? TryInvokeOptionalModHook(Mod mod, string methodName)
        {
            try
            {
                MethodInfo? m = mod.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                if (m != null)
                {
                    m.Invoke(mod, null);
                    return $"{mod.GetType().Name}.{m.Name}()";
                }
            }
            catch { }
            return null;
        }

        private sealed class ReplacedShaderEntry
        {
            public object Owner { get; set; } = null!;
            public MemberInfo Member { get; set; } = null!;
            public string MemberName { get; set; } = string.Empty;
            public Effect? OldEffect { get; set; }
            public Effect NewEffect { get; set; } = null!;
            public HashSet<object> OldReferenceGraph { get; set; } = new HashSet<object>(ReferenceEqualityComparer.Instance);
        }

        /// <summary>
        /// 免重启原子热刷 C# 模组中的 `.mgfxo` 着色器 (`Effect`) 实例，并自动重建关联的参数缓存包装对象（如 `WaterShaderBindings` / `PostShaderBindings`）。
        ///
        /// 【为什么必须在 `Dispose()` 旧 `Effect` 之前自动重建包装对象】：
        /// 实战中光影模组为了省去每帧哈希查表，通常在启动期用 `new WaterShaderBindings(_waterEffect)` 缓存 `EffectParameter`、`EffectTechnique` 与 `EffectPass` 引用。
        /// 如果热重载只把 `_waterEffect` 换成新 `Effect` 并立即 `Dispose()` 旧 `Effect`，而未同步刷新 `_waterBindings`，
        /// 下一帧渲染调用旧 `EffectPass.Apply()` 会当场抛出 `NullReferenceException` 刷屏崩溃，且所有 `SetValue(...)` 都会写进已销毁的旧着色器！
        /// 因此这里在主线程渲染间隙（`UpdateTicked`）执行三步原子替换：
        ///   1. 在销毁 `oldFx` 前先提取 `{ oldFx } ∪ Parameters ∪ Techniques ∪ Passes` 引用图，并将 `Effect` 成员指向 `newFx`；
        ///   2. 扫描模组及子渲染器（含 `PerScreen&lt;T&gt;` 分屏缓存）的全部字段/属性：优先通过内部对象图精准匹配持有 `oldFx` 体系引用的包装实例，
        ///      其次按 `ctor(Effect)` + 命名前缀匹配（如 `_waterEffect` -> `_waterBindings`/`_waterParams`），自动调用 `new TBinding(newFx)` 原地回写（同时兼容裸缓存的 `EffectParameter`/`EffectTechnique` 字段）；
        ///   3. 待全部新 `Effect` 与新包装绑定就绪后，最后安全 `Dispose()` 旧 `Effect`。
        /// </summary>
        private void HotReloadModShadersInMemory(
            IModInfo modInfo,
            JArray? compiledShaderRels,
            List<string> reloadedOut,
            List<string> reboundWrappersOut,
            out string? hookCalled)
        {
            hookCalled = null;
            IMod? modInst = TryGetModInstance(modInfo);
            string? modDir = TryGetModDirectoryPath(modInfo);
            if (modInst == null || string.IsNullOrWhiteSpace(modDir) || !Directory.Exists(modDir))
                return;

            string[] hookNames = { "ReloadShaders", "ReloadEffects", "OnShadersReloaded", "OnAssetsReloaded", "ReloadAssets" };
            var targetObjects = CollectModOwnedInstances(modInst);

            foreach (var obj in targetObjects)
            {
                foreach (var hName in hookNames)
                {
                    MethodInfo? m = obj.GetType().GetMethod(hName, HotAllFlags, null, Type.EmptyTypes, null);
                    if (m != null)
                    {
                        m.Invoke(m.IsStatic ? null : obj, null);
                        hookCalled = $"{obj.GetType().Name}.{m.Name}()";
                        break;
                    }
                }
                if (hookCalled != null)
                    break;
            }

            var mgfxoFiles = Directory.GetFiles(modDir!, "*.mgfxo", SearchOption.AllDirectories);
            if (mgfxoFiles.Length == 0 || hookCalled != null)
                return;

            GraphicsDevice gd = Game1.graphics.GraphicsDevice;
            var replacedList = new List<ReplacedShaderEntry>();

            // 第一步：收集旧 Effect 引用图并将所有匹配的 Effect 字段/属性替换为新实例（暂不 Dispose 旧实例，以便安全比对旧参数引用）
            foreach (var obj in targetObjects)
            {
                Type t = obj.GetType();
                foreach (var f in t.GetFields(HotAllFlags))
                {
                    if (!typeof(Effect).IsAssignableFrom(f.FieldType) || (f.IsInitOnly && f.IsStatic))
                        continue;
                    string? matchedFile = MatchMgfxoForMemberName(f.Name, mgfxoFiles);
                    if (matchedFile == null)
                        continue;

                    Effect? oldFx = f.GetValue(f.IsStatic ? null : obj) as Effect;
                    var oldGraph = BuildOldEffectReferenceGraph(oldFx);
                    Effect newFx = new Effect(gd, File.ReadAllBytes(matchedFile));
                    f.SetValue(f.IsStatic ? null : obj, newFx);

                    replacedList.Add(new ReplacedShaderEntry
                    {
                        Owner = obj,
                        Member = f,
                        MemberName = f.Name,
                        OldEffect = oldFx,
                        NewEffect = newFx,
                        OldReferenceGraph = oldGraph
                    });
                    reloadedOut.Add($"{t.Name}.{f.Name} <- {Path.GetFileName(matchedFile)}");
                }

                foreach (var p in t.GetProperties(HotAllFlags))
                {
                    if (!p.CanRead || !p.CanWrite || p.GetIndexParameters().Length > 0 || !typeof(Effect).IsAssignableFrom(p.PropertyType))
                        continue;
                    string? matchedFile = MatchMgfxoForMemberName(p.Name, mgfxoFiles);
                    if (matchedFile == null)
                        continue;

                    bool isStatic = p.SetMethod?.IsStatic == true;
                    Effect? oldFx = p.GetValue(isStatic ? null : obj) as Effect;
                    var oldGraph = BuildOldEffectReferenceGraph(oldFx);
                    Effect newFx = new Effect(gd, File.ReadAllBytes(matchedFile));
                    p.SetValue(isStatic ? null : obj, newFx);

                    replacedList.Add(new ReplacedShaderEntry
                    {
                        Owner = obj,
                        Member = p,
                        MemberName = p.Name,
                        OldEffect = oldFx,
                        NewEffect = newFx,
                        OldReferenceGraph = oldGraph
                    });
                    reloadedOut.Add($"{t.Name}.{p.Name} <- {Path.GetFileName(matchedFile)}");
                }
            }

            if (replacedList.Count == 0)
                return;

            // 第二步：自动扫描并原地重建所有持有旧 Effect / EffectParameter / EffectTechnique 的包装类实例（以及前缀匹配的 ctor(Effect) 绑定字段）
            RebindShaderWrappersAndParameters(targetObjects, replacedList, reboundWrappersOut);

            // 第三步：所有新绑定原子切换完毕后，安全释放旧 Effect 非托管句柄
            foreach (var entry in replacedList)
            {
                if (entry.OldEffect != null && !ReferenceEquals(entry.OldEffect, entry.NewEffect))
                {
                    try { entry.OldEffect.Dispose(); } catch { }
                }
            }
        }

        private static HashSet<object> BuildOldEffectReferenceGraph(Effect? oldFx)
        {
            var set = new HashSet<object>(ReferenceEqualityComparer.Instance);
            if (oldFx == null)
                return set;

            set.Add(oldFx);
            try
            {
                if (oldFx.Parameters != null)
                {
                    foreach (EffectParameter? p in oldFx.Parameters)
                    {
                        if (p != null) set.Add(p);
                    }
                }
            }
            catch { }

            try
            {
                if (oldFx.Techniques != null)
                {
                    foreach (EffectTechnique? tech in oldFx.Techniques)
                    {
                        if (tech == null)
                            continue;
                        set.Add(tech);
                        if (tech.Passes != null)
                        {
                            foreach (EffectPass? pass in tech.Passes)
                            {
                                if (pass != null) set.Add(pass);
                            }
                        }
                    }
                }
            }
            catch { }

            return set;
        }

        private void RebindShaderWrappersAndParameters(
            List<object> targetObjects,
            List<ReplacedShaderEntry> replacedEffects,
            List<string> reboundOut)
        {
            var claimedSlots = new HashSet<string>(StringComparer.Ordinal);

            // 优先级 1：精准对象引用图匹配（内部持有 oldFx / oldFx.Parameters / oldFx.Techniques / oldFx.Passes 中任意引用）
            foreach (var rep in replacedEffects)
            {
                if (rep.OldReferenceGraph.Count == 0)
                    continue;

                foreach (var obj in targetObjects)
                {
                    Type ownerType = obj.GetType();
                    foreach (var f in ownerType.GetFields(HotAllFlags))
                    {
                        if (typeof(Effect).IsAssignableFrom(f.FieldType) || f.IsLiteral || (f.IsInitOnly && f.IsStatic))
                            continue;
                        if (IsCompilerBackingFieldForReplacedProperty(f, obj, replacedEffects))
                            continue;

                        string slotKey = $"{RuntimeHelpersKey(f.IsStatic ? null : obj)}::{ownerType.FullName}::{f.Name}";
                        if (claimedSlots.Contains(slotKey))
                            continue;

                        object? curVal;
                        try { curVal = f.GetValue(f.IsStatic ? null : obj); }
                        catch { continue; }
                        if (curVal == null)
                            continue;

                        if (curVal is EffectParameter oldParam && rep.OldReferenceGraph.Contains(oldParam))
                        {
                            try
                            {
                                f.SetValue(f.IsStatic ? null : obj, rep.NewEffect.Parameters?[oldParam.Name]);
                                claimedSlots.Add(slotKey);
                                reboundOut.Add($"{ownerType.Name}.{f.Name}");
                            }
                            catch { }
                            continue;
                        }

                        if (curVal is EffectTechnique oldTech && rep.OldReferenceGraph.Contains(oldTech))
                        {
                            try
                            {
                                f.SetValue(f.IsStatic ? null : obj, rep.NewEffect.Techniques?[oldTech.Name]);
                                claimedSlots.Add(slotKey);
                                reboundOut.Add($"{ownerType.Name}.{f.Name}");
                            }
                            catch { }
                            continue;
                        }

                        if (ObjectGraphReferencesAny(curVal, rep.OldReferenceGraph, maxDepth: 2))
                        {
                            try
                            {
                                if (TryRebindShaderWrapper(curVal.GetType(), curVal, rep.NewEffect, f.Name, rep.MemberName, out object? fresh) && fresh != null)
                                {
                                    if (!ReferenceEquals(fresh, curVal))
                                        f.SetValue(f.IsStatic ? null : obj, fresh);
                                    claimedSlots.Add(slotKey);
                                    reboundOut.Add($"{ownerType.Name}.{f.Name}");
                                }
                            }
                            catch (Exception ex)
                            {
                                Monitor.Log($"[HotReload] Rebind shader wrapper field `{ownerType.Name}.{f.Name}` failed: {ex.Message}", LogLevel.Trace);
                            }
                        }
                    }

                    foreach (var p in ownerType.GetProperties(HotAllFlags))
                    {
                        if (!p.CanRead || !p.CanWrite || p.GetIndexParameters().Length > 0 || typeof(Effect).IsAssignableFrom(p.PropertyType))
                            continue;

                        bool isStatic = p.SetMethod?.IsStatic == true;
                        string slotKey = $"{RuntimeHelpersKey(isStatic ? null : obj)}::{ownerType.FullName}::prop:{p.Name}";
                        if (claimedSlots.Contains(slotKey))
                            continue;

                        object? curVal;
                        try { curVal = p.GetValue(isStatic ? null : obj); }
                        catch { continue; }
                        if (curVal == null)
                            continue;

                        if (ObjectGraphReferencesAny(curVal, rep.OldReferenceGraph, maxDepth: 2))
                        {
                            try
                            {
                                if (TryRebindShaderWrapper(curVal.GetType(), curVal, rep.NewEffect, p.Name, rep.MemberName, out object? fresh) && fresh != null)
                                {
                                    if (!ReferenceEquals(fresh, curVal))
                                        p.SetValue(isStatic ? null : obj, fresh);
                                    claimedSlots.Add(slotKey);
                                    reboundOut.Add($"{ownerType.Name}.{p.Name}");
                                }
                            }
                            catch (Exception ex)
                            {
                                Monitor.Log($"[HotReload] Rebind shader wrapper property `{ownerType.Name}.{p.Name}` failed: {ex.Message}", LogLevel.Trace);
                            }
                        }
                    }
                }
            }

            // 优先级 2：`ctor(Effect)` + 字段名前缀匹配兜底（例如 `_waterEffect` -> `_waterParams` / `_waterBindings`，兼容此前为 null 或未存直接引用的包装类）
            foreach (var rep in replacedEffects)
            {
                string fxStem = NormalizeShaderWrapperStem(rep.MemberName);
                foreach (var obj in targetObjects)
                {
                    Type ownerType = obj.GetType();
                    foreach (var f in ownerType.GetFields(HotAllFlags))
                    {
                        if (typeof(Effect).IsAssignableFrom(f.FieldType) || f.IsLiteral || (f.IsInitOnly && f.IsStatic))
                            continue;

                        string slotKey = $"{RuntimeHelpersKey(f.IsStatic ? null : obj)}::{ownerType.FullName}::{f.Name}";
                        if (claimedSlots.Contains(slotKey))
                            continue;

                        if (!HasEffectWrapperConstructor(f.FieldType))
                            continue;

                        // 若对应的自动属性已被优先级 1 重建，跳过其编译器自动生成的 `<Prop>k__BackingField`
                        if (f.Name.StartsWith("<", StringComparison.Ordinal))
                        {
                            int gt = f.Name.IndexOf('>');
                            if (gt > 1)
                            {
                                string propName = f.Name.Substring(1, gt - 1);
                                string propKey = $"{RuntimeHelpersKey(f.IsStatic ? null : obj)}::{ownerType.FullName}::prop:{propName}";
                                if (claimedSlots.Contains(propKey))
                                    continue;
                            }
                        }

                        string wrapStem = NormalizeShaderWrapperStem(f.Name);
                        bool stemMatches = (!string.IsNullOrEmpty(fxStem) && !string.IsNullOrEmpty(wrapStem) &&
                                            (wrapStem.StartsWith(fxStem, StringComparison.OrdinalIgnoreCase) ||
                                             fxStem.StartsWith(wrapStem, StringComparison.OrdinalIgnoreCase)))
                                           || (replacedEffects.Count == 1 && CountEffectWrapperFields(ownerType) == 1);

                        if (!stemMatches)
                            continue;

                        try
                        {
                            object? existingVal = null;
                            try { existingVal = f.GetValue(f.IsStatic ? null : obj); } catch { }
                            if (TryRebindShaderWrapper(f.FieldType, existingVal, rep.NewEffect, FormatCleanMemberName(f.Name), rep.MemberName, out object? fresh) && fresh != null)
                            {
                                if (!ReferenceEquals(fresh, existingVal))
                                    f.SetValue(f.IsStatic ? null : obj, fresh);
                                claimedSlots.Add(slotKey);
                                reboundOut.Add($"{ownerType.Name}.{FormatCleanMemberName(f.Name)}");
                            }
                        }
                        catch (Exception ex)
                        {
                            Monitor.Log($"[HotReload] Fallback rebind shader wrapper `{ownerType.Name}.{f.Name}` failed: {ex.Message}", LogLevel.Trace);
                        }
                    }
                }
            }
        }

        private static bool IsCompilerBackingFieldForReplacedProperty(FieldInfo f, object owner, List<ReplacedShaderEntry> replaced)
        {
            if (!f.Name.StartsWith("<", StringComparison.Ordinal))
                return false;
            int gt = f.Name.IndexOf('>');
            if (gt <= 1)
                return false;
            string propName = f.Name.Substring(1, gt - 1);
            return replaced.Any(r => ReferenceEquals(r.Owner, owner) && string.Equals(r.MemberName, propName, StringComparison.Ordinal));
        }

        private static string FormatCleanMemberName(string fieldName)
        {
            if (fieldName.StartsWith("<", StringComparison.Ordinal))
            {
                int gt = fieldName.IndexOf('>');
                if (gt > 1)
                    return fieldName.Substring(1, gt - 1);
            }
            return fieldName;
        }

        private static int CountEffectWrapperFields(Type ownerType)
        {
            return ownerType.GetFields(HotAllFlags)
                .Count(f => !typeof(Effect).IsAssignableFrom(f.FieldType) && HasEffectWrapperConstructor(f.FieldType));
        }

        private static int RuntimeHelpersKey(object? obj)
            => obj == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);

        private static bool HasEffectWrapperConstructor(Type candidateType)
        {
            if (candidateType.IsAbstract || candidateType.IsInterface || candidateType.IsPrimitive || candidateType == typeof(string))
                return false;

            foreach (var ctor in candidateType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                var ps = ctor.GetParameters();
                if (ps.Length >= 1 && ps[0].ParameterType.IsAssignableFrom(typeof(Effect)) && ps[0].ParameterType != typeof(object))
                {
                    if (ps.Length == 1)
                        return true;
                    if (ps.Skip(1).All(p => p.HasDefaultValue || p.ParameterType == typeof(bool) || p.ParameterType == typeof(int) || p.ParameterType == typeof(string)))
                        return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 重建或原地重绑 Shader 参数包装类实例：
        /// 1) 若已有实例提供 `Rebind(Effect)` / `Reset(Effect)`，直接原地调用；
        /// 2) 优先使用单参数 `ctor(Effect)`；
        /// 3) 兼容多参数包装类（如 `WaterShaderBindings(Effect fx, bool handheld)`）：自动从旧实例同名字段/属性、
        ///    旧实例绑定的 `EffectTechnique.Name`、或成员名关键词还原剩余参数，确保拆分变体着色器热更后零悬空引用。
        /// </summary>
        private static bool TryRebindShaderWrapper(
            Type targetType,
            object? existingInstance,
            Effect newEffect,
            string memberName,
            string effectMemberName,
            out object? reboundInstance)
        {
            reboundInstance = null;
            if (targetType.IsAbstract || targetType.IsInterface || targetType.IsPrimitive || targetType == typeof(string))
                return false;

            if (existingInstance != null)
            {
                foreach (string methodName in new[] { "Rebind", "Reset" })
                {
                    MethodInfo? rebind = targetType.GetMethod(methodName, HotAllFlags, null, new[] { typeof(Effect) }, null);
                    if (rebind != null && !rebind.IsStatic)
                    {
                        rebind.Invoke(existingInstance, new object[] { newEffect });
                        reboundInstance = existingInstance;
                        return true;
                    }
                }
            }

            var ctors = targetType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Where(c =>
                {
                    var ps = c.GetParameters();
                    return ps.Length >= 1 && ps[0].ParameterType.IsAssignableFrom(typeof(Effect)) && ps[0].ParameterType != typeof(object);
                })
                .OrderBy(c => c.GetParameters().Length)
                .ToList();

            foreach (var ctor in ctors)
            {
                var ps = ctor.GetParameters();
                if (ps.Length == 1)
                {
                    reboundInstance = ctor.Invoke(new object[] { newEffect });
                    return true;
                }

                var invokeArgs = new object?[ps.Length];
                invokeArgs[0] = newEffect;
                bool allResolved = true;
                for (int i = 1; i < ps.Length; i++)
                {
                    if (!TryInferSecondaryCtorArg(ps[i], targetType, existingInstance, memberName, effectMemberName, out object? val))
                    {
                        allResolved = false;
                        break;
                    }
                    invokeArgs[i] = val;
                }

                if (allResolved)
                {
                    reboundInstance = ctor.Invoke(invokeArgs);
                    return true;
                }
            }

            return false;
        }

        private static bool TryInferSecondaryCtorArg(
            ParameterInfo param,
            Type wrapperType,
            object? existingInstance,
            string memberName,
            string effectMemberName,
            out object? value)
        {
            value = null;
            string pName = param.Name ?? string.Empty;

            // 1) 从旧 wrapper 实例读取同名字段/属性（忽略前导 `_` 与大小写）
            if (existingInstance != null && !string.IsNullOrEmpty(pName))
            {
                foreach (var f in wrapperType.GetFields(HotAllFlags))
                {
                    if (f.IsStatic || !param.ParameterType.IsAssignableFrom(f.FieldType))
                        continue;
                    string clean = f.Name.TrimStart('_');
                    if (clean.Equals(pName, StringComparison.OrdinalIgnoreCase) ||
                        clean.Equals("is" + pName, StringComparison.OrdinalIgnoreCase))
                    {
                        try { value = f.GetValue(existingInstance); return true; } catch { }
                    }
                }
                foreach (var prop in wrapperType.GetProperties(HotAllFlags))
                {
                    if (!prop.CanRead || prop.GetIndexParameters().Length > 0 || !param.ParameterType.IsAssignableFrom(prop.PropertyType))
                        continue;
                    if (prop.Name.Equals(pName, StringComparison.OrdinalIgnoreCase) ||
                        prop.Name.Equals("is" + pName, StringComparison.OrdinalIgnoreCase))
                    {
                        try { value = prop.GetValue(existingInstance); return true; } catch { }
                    }
                }
            }

            // 2) 对 bool 变体开关（如 `bool handheld` / `bool lite`）：优先看旧实例中缓存的 `EffectTechnique.Name` 是否含该参数名，其次看字段名/Effect 字段名
            if (param.ParameterType == typeof(bool) && !string.IsNullOrEmpty(pName))
            {
                if (existingInstance != null)
                {
                    bool foundAnyTech = false;
                    foreach (var f in wrapperType.GetFields(HotAllFlags))
                    {
                        if (f.IsStatic || !typeof(EffectTechnique).IsAssignableFrom(f.FieldType))
                            continue;
                        try
                        {
                            if (f.GetValue(existingInstance) is EffectTechnique tech && !string.IsNullOrEmpty(tech.Name))
                            {
                                foundAnyTech = true;
                                if (tech.Name.IndexOf(pName, StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    value = true;
                                    return true;
                                }
                            }
                        }
                        catch { }
                    }
                    if (foundAnyTech)
                    {
                        value = false;
                        return true;
                    }
                }

                value = (memberName.IndexOf(pName, StringComparison.OrdinalIgnoreCase) >= 0) ||
                        (effectMemberName.IndexOf(pName, StringComparison.OrdinalIgnoreCase) >= 0);
                return true;
            }

            if (param.HasDefaultValue)
            {
                value = param.DefaultValue;
                return true;
            }

            return false;
        }

        private static bool ObjectGraphReferencesAny(object root, HashSet<object> targetSet, int maxDepth)
        {
            if (targetSet.Contains(root))
                return true;
            if (maxDepth <= 0)
                return false;

            Type t = root.GetType();
            if (t.IsPrimitive || t.IsEnum || t == typeof(string) || typeof(Delegate).IsAssignableFrom(t))
                return false;

            if (root is IEnumerable enumerable && root is not string)
            {
                int checkedItems = 0;
                foreach (object? item in enumerable)
                {
                    if (++checkedItems > 64)
                        break;
                    if (item != null && ObjectGraphReferencesAny(item, targetSet, maxDepth - 1))
                        return true;
                }
            }

            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (f.FieldType.IsPrimitive || f.FieldType.IsEnum || f.FieldType == typeof(string))
                    continue;
                object? child;
                try { child = f.GetValue(root); }
                catch { continue; }
                if (child == null)
                    continue;
                if (targetSet.Contains(child))
                    return true;
                if (maxDepth > 1 && child.GetType().Assembly == t.Assembly && ObjectGraphReferencesAny(child, targetSet, maxDepth - 1))
                    return true;
            }

            return false;
        }

        private static List<object> CollectModOwnedInstances(IMod modInst)
        {
            var list = new List<object>();
            var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);

            void AddCandidate(object? candidate, Assembly modAsm, int depth)
            {
                if (candidate == null || !visited.Add(candidate))
                    return;
                list.Add(candidate);
                if (depth >= 2)
                    return;

                foreach (var f in candidate.GetType().GetFields(HotAllFlags))
                {
                    if (f.FieldType.IsPrimitive || f.FieldType.IsEnum || f.FieldType == typeof(string))
                        continue;

                    object? val;
                    try { val = f.GetValue(f.IsStatic ? null : candidate); }
                    catch { continue; }
                    if (val == null)
                        continue;

                    Type valType = val.GetType();
                    if (valType.Assembly == modAsm)
                    {
                        AddCandidate(val, modAsm, depth + 1);
                    }
                    else if (valType.IsGenericType &&
                             valType.FullName != null &&
                             valType.FullName.StartsWith("StardewModdingAPI.Utilities.PerScreen`1", StringComparison.Ordinal))
                    {
                        // 穿透展开 `PerScreen<ScreenGpuCache>` 中已激活的分屏缓存对象，使分屏渲染器内部的 `_waterEffect` 与 `_waterBindings` 同样能原子热刷！
                        try
                        {
                            MethodInfo? getActive = valType.GetMethod("GetActiveValues", BindingFlags.Public | BindingFlags.Instance);
                            if (getActive?.Invoke(val, null) is IEnumerable pairs)
                            {
                                foreach (object? kv in pairs)
                                {
                                    object? screenVal = kv?.GetType().GetProperty("Value")?.GetValue(kv);
                                    if (screenVal != null && screenVal.GetType().Assembly == modAsm)
                                        AddCandidate(screenVal, modAsm, depth + 1);
                                }
                            }
                        }
                        catch { }
                    }
                }
            }

            AddCandidate(modInst, modInst.GetType().Assembly, depth: 0);
            return list;
        }

        private static string? MatchMgfxoForMemberName(string memberName, string[] mgfxoFiles)
        {
            if (mgfxoFiles.Length == 1)
                return mgfxoFiles[0];

            string cleanMember = NormalizeShaderStem(memberName);
            foreach (var f in mgfxoFiles)
            {
                string stem = NormalizeShaderStem(Path.GetFileNameWithoutExtension(f));
                if (!string.IsNullOrEmpty(stem) && !string.IsNullOrEmpty(cleanMember) &&
                    (cleanMember.Contains(stem, StringComparison.OrdinalIgnoreCase) ||
                     stem.Contains(cleanMember, StringComparison.OrdinalIgnoreCase)))
                {
                    return f;
                }
            }
            return null;
        }

        private static string NormalizeShaderStem(string raw)
        {
            string s = FormatCleanMemberName(raw).Trim('_');
            foreach (var suffix in new[] { "Shader", "Effect", "Fx", "Pass" })
            {
                if (s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && s.Length > suffix.Length)
                    s = s.Substring(0, s.Length - suffix.Length);
            }
            return s.Replace("_", "");
        }

        private static string NormalizeShaderWrapperStem(string raw)
        {
            string s = FormatCleanMemberName(raw).Trim('_');
            bool trimmedAny = true;
            string[] suffixes =
            {
                "ShaderBindings", "ShaderBinding", "ShaderParams", "ShaderParameters", "ShaderUniforms", "ShaderWrapper", "ShaderCache",
                "EffectBindings", "EffectBinding", "EffectParams", "EffectParameters", "EffectUniforms", "EffectWrapper", "EffectCache",
                "Bindings", "Binding", "Parameters", "Params", "Uniforms", "Wrapper", "Handles", "Cache", "State",
                "Shader", "Effect", "Fx", "Pass"
            };
            while (trimmedAny)
            {
                trimmedAny = false;
                foreach (var suffix in suffixes)
                {
                    if (s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && s.Length > suffix.Length)
                    {
                        s = s.Substring(0, s.Length - suffix.Length).Trim('_');
                        trimmedAny = true;
                        break;
                    }
                }
            }
            return s.Replace("_", "");
        }
    }
}
