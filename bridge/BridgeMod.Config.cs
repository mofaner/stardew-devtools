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
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using StardewModdingAPI;
using StardewValley;

namespace SdvDevBridge
{
    public sealed partial class ModEntry
    {
        #region 1. 免重启实时读写模组配置 (`sdv-dev config`)

        /// <summary>
        /// 实时读取或修改运行中模组的内存配置对象（同时兼容 C# SMAPI 模组与 Content Patcher 内容包）。
        ///
        /// 【当初为什么要写这个功能】：
        /// 在调试光影强度、Bloom 阈值、水面反射透明度或数值平衡时，以往每改一个 `float` 参数都要重新编译并重启游戏（耗时约 10 秒）。
        /// 通过在游戏主线程反射定位目标 C# 模组实例持有的 `Config` 属性/字段（或 CP 包的 `config.json`），可以直接在 0.05 秒内
        /// 修改内存中的配置值立即看到画面变化，并可选自动调用 `Helper.WriteConfig` 同步写回磁盘。
        /// </summary>
        private JObject HandleModConfig(JObject req)
        {
            string? modId = req.Value<string>("modId");
            if (string.IsNullOrWhiteSpace(modId))
                return new JObject { ["ok"] = false, ["error"] = "Missing target `modId` (e.g. `sdv-dev config Author.ModName`)." };

            IModInfo? modInfo = Helper.ModRegistry.Get(modId!);
            if (modInfo == null)
            {
                // 尝试按模组名或后缀大小写不敏感模糊匹配唯一项
                var fuzzy = Helper.ModRegistry.GetAll()
                    .Where(m => m.Manifest.UniqueID.EndsWith("." + modId, StringComparison.OrdinalIgnoreCase) ||
                                m.Manifest.Name.Equals(modId, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (fuzzy.Count == 1)
                    modInfo = fuzzy[0];
            }

            if (modInfo == null)
                return new JObject { ["ok"] = false, ["error"] = $"Mod `{modId}` is not loaded in current SMAPI session." };

            string resolvedId = modInfo.Manifest.UniqueID;
            string? filterKey = req.Value<string>("key");
            bool persist = req.Value<bool?>("save") ?? true;
            bool resetToDefault = req.Value<bool?>("reset") == true;
            JObject? updates = req["set"] as JObject;

            // 分支 A：Content Patcher 内容包 -> 读写或重置其目录下的 config.json 并触发 `patch reload <UniqueId>`
            if (modInfo.IsContentPack)
            {
                string? dirPath = TryGetModDirectoryPath(modInfo);
                if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath))
                    return new JObject { ["ok"] = false, ["error"] = $"Could not locate directory path for content pack `{resolvedId}`." };

                string cfgFile = Path.Combine(dirPath!, "config.json");
                if (resetToDefault)
                {
                    if (File.Exists(cfgFile))
                        File.Delete(cfgFile);
                    HandleConsoleCommand(new JObject { ["command"] = $"patch reload {resolvedId}" });
                    return new JObject
                    {
                        ["ok"] = true,
                        ["uniqueId"] = resolvedId,
                        ["modKind"] = "ContentPack",
                        ["resetToDefault"] = true,
                        ["configPath"] = cfgFile
                    };
                }

                JObject cpCfg = File.Exists(cfgFile)
                    ? JObject.Parse(File.ReadAllText(cfgFile, Encoding.UTF8))
                    : new JObject();

                var changed = new JObject();
                if (updates != null && updates.Count > 0)
                {
                    foreach (var kv in updates)
                    {
                        var existingProp = cpCfg.Properties().FirstOrDefault(p => p.Name.Equals(kv.Key, StringComparison.OrdinalIgnoreCase));
                        string targetPropName = existingProp?.Name ?? kv.Key;
                        cpCfg[targetPropName] = kv.Value;
                        changed[targetPropName] = kv.Value;
                    }

                    File.WriteAllText(cfgFile, cpCfg.ToString(Formatting.Indented), new UTF8Encoding(false));
                    HandleConsoleCommand(new JObject { ["command"] = $"patch reload {resolvedId}" });
                }

                return new JObject
                {
                    ["ok"] = true,
                    ["uniqueId"] = resolvedId,
                    ["modKind"] = "ContentPack",
                    ["configPath"] = cfgFile,
                    ["updated"] = changed.Count > 0 ? changed : null,
                    ["values"] = FilterJObjectByKey(cpCfg, filterKey)
                };
            }

            // 分支 B：C# SMAPI 模组 -> 反射获取 `IMod` 实例及其 `Config` / `_config` 对象
            IMod? modInstance = TryGetModInstance(modInfo);
            if (modInstance == null)
                return new JObject { ["ok"] = false, ["error"] = $"Could not access C# `IMod` instance for `{resolvedId}`." };

            var (cfgObj, holderMemberDesc) = TryLocateModConfigObject(modInstance);
            if (cfgObj == null)
            {
                return new JObject
                {
                    ["ok"] = false,
                    ["error"] = $"Mod `{resolvedId}` (`{modInstance.GetType().FullName}`) does not expose a recognizable Config field or property."
                };
            }

            var updatedFields = new JObject();
            // 一键恢复默认配置 (`sdv-dev config <ModId> --reset`)：
            // 直接反射 `new ModConfig()`，把所有公有可写属性与字段拷回当前内存 Config 实例（兼容子渲染器缓存了旧 Config 引用的情况），并落盘！
            if (resetToDefault)
            {
                object? freshCfg = Activator.CreateInstance(cfgObj.GetType());
                if (freshCfg == null)
                    return new JObject { ["ok"] = false, ["error"] = $"Could not instantiate default `{cfgObj.GetType().FullName}`." };

                CopyAllWritableConfigMembers(freshCfg, cfgObj);
            }

            if (updates != null && updates.Count > 0)
            {
                foreach (var kv in updates)
                {
                    if (!TrySetConfigMemberPath(cfgObj, kv.Key, kv.Value, out string resolvedMemberPath, out object? newTypedVal, out string? setErr))
                    {
                        return new JObject
                        {
                            ["ok"] = false,
                            ["uniqueId"] = resolvedId,
                            ["error"] = setErr ?? $"Failed to set `{kv.Key}` on `{cfgObj.GetType().Name}`."
                        };
                    }
                    updatedFields[resolvedMemberPath] = ToNonNullJsonToken(newTypedVal);
                }
            }

            if (resetToDefault || (updates != null && updates.Count > 0))
            {
                // 若模组定义了无参配置刷新钩子（如 ApplyConfig / OnConfigChanged / ReloadConfig），顺手触发使其派生缓存同步更新
                InvokeOptionalConfigHook(modInstance);

                if (persist)
                {
                    TryWriteSmapiModConfig(modInstance, cfgObj);
                }
            }

            JObject currentValues = DumpConfigMembersToJson(cfgObj, filterKey);
            return new JObject
            {
                ["ok"] = true,
                ["uniqueId"] = resolvedId,
                ["modKind"] = "CSharpMod",
                ["modEntryType"] = modInstance.GetType().FullName,
                ["configHolder"] = holderMemberDesc,
                ["configType"] = cfgObj.GetType().FullName,
                ["resetToDefault"] = resetToDefault ? true : (bool?)null,
                ["savedToDisk"] = (resetToDefault || (updates != null && updates.Count > 0)) ? persist : (bool?)null,
                ["updated"] = updatedFields.Count > 0 ? updatedFields : null,
                ["values"] = currentValues
            };
        }

        private static IMod? TryGetModInstance(IModInfo modInfo)
        {
            PropertyInfo? p = modInfo.GetType().GetProperty("Mod", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            return p?.GetValue(modInfo) as IMod;
        }

        private static string? TryGetModDirectoryPath(IModInfo modInfo)
        {
            PropertyInfo? p = modInfo.GetType().GetProperty("DirectoryPath", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            return p?.GetValue(modInfo) as string;
        }

        private static (object? ConfigObj, string HolderDesc) TryLocateModConfigObject(IMod modInstance)
        {
            Type modType = modInstance.GetType();
            const BindingFlags AllFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

            // 1. 优先匹配命名为 Config / _config / ModConfig / Settings 的属性或字段
            string[] preferredNames = { "Config", "_config", "config", "ModConfig", "_modConfig", "Settings", "_settings" };
            foreach (var name in preferredNames)
            {
                PropertyInfo? prop = modType.GetProperty(name, AllFlags);
                if (prop != null && prop.CanRead && prop.GetIndexParameters().Length == 0 && IsCandidateConfigType(prop.PropertyType))
                {
                    object? v = prop.GetValue(prop.GetMethod!.IsStatic ? null : modInstance);
                    if (v != null)
                        return (v, $"{modType.Name}.{prop.Name}");
                }

                FieldInfo? field = modType.GetField(name, AllFlags);
                if (field != null && IsCandidateConfigType(field.FieldType))
                {
                    object? v = field.GetValue(field.IsStatic ? null : modInstance);
                    if (v != null)
                        return (v, $"{modType.Name}.{field.Name}");
                }
            }

            // 2. 次优匹配：类型名以 Config 或 Settings 结尾的任意实例/静态字段或属性
            foreach (var prop in modType.GetProperties(AllFlags))
            {
                if (!prop.CanRead || prop.GetIndexParameters().Length > 0)
                    continue;
                if (prop.PropertyType.Name.EndsWith("Config", StringComparison.OrdinalIgnoreCase) ||
                    prop.PropertyType.Name.EndsWith("Settings", StringComparison.OrdinalIgnoreCase))
                {
                    object? v = prop.GetValue(prop.GetMethod!.IsStatic ? null : modInstance);
                    if (v != null)
                        return (v, $"{modType.Name}.{prop.Name}");
                }
            }

            foreach (var field in modType.GetFields(AllFlags))
            {
                if (field.FieldType.Name.EndsWith("Config", StringComparison.OrdinalIgnoreCase) ||
                    field.FieldType.Name.EndsWith("Settings", StringComparison.OrdinalIgnoreCase))
                {
                    object? v = field.GetValue(field.IsStatic ? null : modInstance);
                    if (v != null)
                        return (v, $"{modType.Name}.{field.Name}");
                }
            }

            return (null, string.Empty);
        }

        private static bool IsCandidateConfigType(Type t)
        {
            if (t.IsPrimitive || t == typeof(string) || typeof(IModHelper).IsAssignableFrom(t) || typeof(IMonitor).IsAssignableFrom(t))
                return false;
            if (t.Namespace != null && (t.Namespace.StartsWith("System.", StringComparison.Ordinal) || t.Namespace.StartsWith("StardewModdingAPI", StringComparison.Ordinal)))
                return false;
            return t.IsClass;
        }

        private static bool TrySetConfigMemberPath(
            object rootConfig,
            string dottedPath,
            JToken? rawToken,
            out string resolvedPath,
            out object? assignedValue,
            out string? error)
        {
            resolvedPath = dottedPath;
            assignedValue = null;
            error = null;

            string[] segments = dottedPath.Split(new[] { '.' }, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0)
            {
                error = "Empty config property name.";
                return false;
            }

            object current = rootConfig;
            var canonicalParts = new List<string>();

            for (int i = 0; i < segments.Length - 1; i++)
            {
                var (member, memberType, canonicalName) = FindReadableWritableMember(current.GetType(), segments[i], requireWrite: false);
                if (member == null || memberType == null)
                {
                    error = $"Nested config section `{segments[i]}` not found on `{current.GetType().Name}`.";
                    return false;
                }
                object? next = GetMemberValue(member, current);
                if (next == null)
                {
                    error = $"Nested config section `{canonicalName}` is null.";
                    return false;
                }
                canonicalParts.Add(canonicalName);
                current = next;
            }

            string leafSeg = segments[segments.Length - 1];
            var (leafMember, leafType, leafCanonical) = FindReadableWritableMember(current.GetType(), leafSeg, requireWrite: true);
            if (leafMember == null || leafType == null)
            {
                string validProps = string.Join(", ", GetPublicConfigMemberNames(current.GetType()));
                error = $"Config property `{leafSeg}` not found (or read-only) on `{current.GetType().Name}`. Available: {validProps}";
                return false;
            }

            if (!TryConvertConfigValue(rawToken, leafType, out object? converted, out string? convErr))
            {
                error = $"Cannot convert `{rawToken}` to `{leafType.Name}` for `{leafCanonical}`: {convErr}";
                return false;
            }

            SetMemberValue(leafMember, current, converted);
            canonicalParts.Add(leafCanonical);
            resolvedPath = string.Join(".", canonicalParts);
            assignedValue = converted;
            return true;
        }

        private static (MemberInfo? Member, Type? ValueType, string CanonicalName) FindReadableWritableMember(Type type, string name, bool requireWrite)
        {
            const BindingFlags Flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase;
            PropertyInfo? prop = type.GetProperty(name, Flags);
            if (prop != null && prop.CanRead && (!requireWrite || prop.CanWrite))
                return (prop, prop.PropertyType, prop.Name);

            FieldInfo? field = type.GetField(name, Flags);
            if (field != null && (!requireWrite || !field.IsInitOnly))
                return (field, field.FieldType, field.Name);

            return (null, null, name);
        }

        private static List<string> GetPublicConfigMemberNames(Type type)
        {
            var names = new List<string>();
            foreach (var p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (p.CanRead && p.GetIndexParameters().Length == 0)
                    names.Add($"{p.Name} ({p.PropertyType.Name})");
            }
            foreach (var f in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!f.IsStatic && !f.IsInitOnly)
                    names.Add($"{f.Name} ({f.FieldType.Name})");
            }
            return names;
        }

        private static object? GetMemberValue(MemberInfo m, object instance) =>
            m is PropertyInfo p ? p.GetValue(instance) : ((FieldInfo)m).GetValue(instance);

        private static void SetMemberValue(MemberInfo m, object instance, object? value)
        {
            if (m is PropertyInfo p)
                p.SetValue(instance, value);
            else if (m is FieldInfo f)
                f.SetValue(instance, value);
        }

        private static bool TryConvertConfigValue(JToken? tok, Type targetType, out object? converted, out string? err)
        {
            converted = null;
            err = null;

            Type underlying = Nullable.GetUnderlyingType(targetType) ?? targetType;
            if (tok == null || tok.Type == JTokenType.Null)
            {
                if (!targetType.IsValueType || Nullable.GetUnderlyingType(targetType) != null)
                    return true;
                err = "Value type cannot be null.";
                return false;
            }

            string rawStr = tok.Type == JTokenType.String ? (tok.Value<string>() ?? string.Empty) : tok.ToString(Formatting.None);

            try
            {
                if (underlying == typeof(string))
                {
                    converted = rawStr;
                    return true;
                }
                if (underlying == typeof(bool))
                {
                    if (tok.Type == JTokenType.Boolean) { converted = tok.Value<bool>(); return true; }
                    if (rawStr == "1" || rawStr.Equals("true", StringComparison.OrdinalIgnoreCase) || rawStr.Equals("on", StringComparison.OrdinalIgnoreCase))
                    { converted = true; return true; }
                    if (rawStr == "0" || rawStr.Equals("false", StringComparison.OrdinalIgnoreCase) || rawStr.Equals("off", StringComparison.OrdinalIgnoreCase))
                    { converted = false; return true; }
                }
                if (underlying == typeof(int))
                {
                    converted = int.Parse(rawStr, CultureInfo.InvariantCulture);
                    return true;
                }
                if (underlying == typeof(float))
                {
                    converted = float.Parse(rawStr.TrimEnd('f', 'F'), CultureInfo.InvariantCulture);
                    return true;
                }
                if (underlying == typeof(double))
                {
                    converted = double.Parse(rawStr.TrimEnd('d', 'D'), CultureInfo.InvariantCulture);
                    return true;
                }
                if (underlying.IsEnum)
                {
                    converted = Enum.Parse(underlying, rawStr, ignoreCase: true);
                    return true;
                }
                if (underlying == typeof(Color))
                {
                    if (TryParseHexOrRgbColor(rawStr, out Color c))
                    {
                        converted = c;
                        return true;
                    }
                }
                if (underlying.FullName == "StardewModdingAPI.Utilities.KeybindList")
                {
                    MethodInfo? parseMethod = underlying.GetMethod("Parse", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null);
                    if (parseMethod != null)
                    {
                        converted = parseMethod.Invoke(null, new object[] { rawStr });
                        return true;
                    }
                }

                converted = tok.ToObject(targetType);
                return true;
            }
            catch (Exception ex)
            {
                err = ex.InnerException?.Message ?? ex.Message;
                return false;
            }
        }

        private static bool TryParseHexOrRgbColor(string raw, out Color color)
        {
            color = Color.White;
            string s = raw.Trim().TrimStart('#');
            if (s.Length == 6 && uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
            {
                color = new Color((int)((rgb >> 16) & 0xFF), (int)((rgb >> 8) & 0xFF), (int)(rgb & 0xFF), 255);
                return true;
            }
            if (s.Length == 8 && uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgba))
            {
                color = new Color((int)((rgba >> 24) & 0xFF), (int)((rgba >> 16) & 0xFF), (int)((rgba >> 8) & 0xFF), (int)(rgba & 0xFF));
                return true;
            }
            var parts = raw.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 3 &&
                int.TryParse(parts[0], out int r) &&
                int.TryParse(parts[1], out int g) &&
                int.TryParse(parts[2], out int b))
            {
                int a = parts.Length >= 4 && int.TryParse(parts[3], out int av) ? av : 255;
                color = new Color(r, g, b, a);
                return true;
            }
            return false;
        }

        private static void TryWriteSmapiModConfig(IMod modInstance, object cfgObj)
        {
            try
            {
                MethodInfo? genericWrite = typeof(IModHelper).GetMethods()
                    .FirstOrDefault(m => m.Name == "WriteConfig" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1);
                genericWrite?.MakeGenericMethod(cfgObj.GetType()).Invoke(modInstance.Helper, new[] { cfgObj });
            }
            catch { }
        }

        private static void InvokeOptionalConfigHook(IMod modInstance)
        {
            string[] hookNames = { "OnConfigChanged", "ApplyConfig", "ReloadConfig", "RefreshConfig" };
            foreach (var name in hookNames)
            {
                MethodInfo? m = modInstance.GetType().GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (m != null)
                {
                    try { m.Invoke(modInstance, null); } catch { }
                    break;
                }
            }
        }

        private static JObject DumpConfigMembersToJson(object cfgObj, string? filterKey)
        {
            var result = new JObject();
            Type t = cfgObj.GetType();
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!p.CanRead || p.GetIndexParameters().Length > 0)
                    continue;
                if (!string.IsNullOrWhiteSpace(filterKey) && p.Name.IndexOf(filterKey!, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                try
                {
                    object? v = p.GetValue(cfgObj);
                    result[p.Name] = ToNonNullJsonToken(v);
                }
                catch { }
            }
            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                if (f.IsStatic)
                    continue;
                if (!string.IsNullOrWhiteSpace(filterKey) && f.Name.IndexOf(filterKey!, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                try
                {
                    object? v = f.GetValue(cfgObj);
                    result[f.Name] = ToNonNullJsonToken(v);
                }
                catch { }
            }
            return result;
        }

        private static JToken ToNonNullJsonToken(object? val)
        {
            if (val == null)
                return JValue.CreateNull();
            object mapped = SerializeConfigScalarOrObj(val);
            return JToken.FromObject(mapped);
        }

        private static object SerializeConfigScalarOrObj(object val)
        {
            if (val is Enum || val.GetType().FullName == "StardewModdingAPI.Utilities.KeybindList")
                return val.ToString() ?? string.Empty;
            if (val is Color c)
                return $"#{c.R:X2}{c.G:X2}{c.B:X2}{(c.A == 255 ? "" : c.A.ToString("X2"))}";
            return val;
        }

        private static JObject FilterJObjectByKey(JObject src, string? filterKey)
        {
            if (string.IsNullOrWhiteSpace(filterKey))
                return src;
            var dst = new JObject();
            foreach (var p in src.Properties())
            {
                if (p.Name.IndexOf(filterKey!, StringComparison.OrdinalIgnoreCase) >= 0)
                    dst[p.Name] = p.Value;
            }
            return dst;
        }

        #endregion
    }
}
