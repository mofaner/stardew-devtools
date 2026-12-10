using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;
using SdvKb.Project;
using SdvKb.Validation;

namespace SdvKb.Build
{
    public sealed class HotReloadBaseline
    {
        public string UniqueId { get; set; } = string.Empty;
        public string AssemblyName { get; set; } = string.Empty;
        public string ModuleVersionId { get; set; } = string.Empty;
        public string SourceFingerprint { get; set; } = string.Empty;
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
        public Dictionary<string, HotBaselineTypeEntry> Types { get; set; } =
            new Dictionary<string, HotBaselineTypeEntry>(StringComparer.Ordinal);
    }

    public sealed class HotBaselineTypeEntry
    {
        public string FullTypeName { get; set; } = string.Empty;
        public string StructuralHash { get; set; } = string.Empty;
        public Dictionary<string, HotBaselineMethodEntry> Methods { get; set; } =
            new Dictionary<string, HotBaselineMethodEntry>(StringComparer.Ordinal);
    }

    public sealed class HotBaselineMethodEntry
    {
        public string SignatureKey { get; set; } = string.Empty;
        public string MethodName { get; set; } = string.Empty;
        public bool IsStatic { get; set; }
        public string AttributesHash { get; set; } = string.Empty;
        public string BodyHash { get; set; } = string.Empty;
    }

    public sealed class HotMethodPatchDescriptor
    {
        public string TargetClrTypeName { get; set; } = string.Empty;
        public string TargetMethodName { get; set; } = string.Empty;
        public bool IsStatic { get; set; }
        public List<string> ParameterClrTypes { get; set; } = new List<string>();
        public string PatchContainerTypeName { get; set; } = string.Empty;
        public string PrefixMethodName { get; set; } = string.Empty;
    }

    public sealed class HotReloadCompileResult
    {
        public bool Success { get; set; }
        public string Stage { get; set; } = string.Empty;
        public string ErrorMessage { get; set; } = string.Empty;
        public List<ValidationIssue> ValidationIssues { get; set; } = new List<ValidationIssue>();
        public List<string> CompiledShaders { get; set; } = new List<string>();

        /// <summary>"patch" (Tier 1: ~0.15s 原地函数热补丁) 或 "remount" (Tier 2: ~0.3s 可回收 ALC 全实例重挂载)</summary>
        public string SelectedTier { get; set; } = "remount";
        public string TierReason { get; set; } = string.Empty;

        public string UniqueId { get; set; } = string.Empty;
        public string EntryDllFileName { get; set; } = string.Empty;
        public string AssemblyName { get; set; } = string.Empty;

        // Tier-1 ("patch") 载荷：可能为空（例如将此前热改过的函数改回与基线完全一致时，只需卸载旧热补丁即可恢复原状）
        public byte[]? PatchAssemblyBytes { get; set; }
        public List<HotMethodPatchDescriptor> PatchMethods { get; set; } = new List<HotMethodPatchDescriptor>();
        public List<string> AddedHelperMethodNames { get; set; } = new List<string>();

        // 完整新模组编译产物：既用于 Tier-2 内存重挂载，也用于在热更成功后无锁回写磁盘 DLL 及更新新 MVID 基线
        public byte[]? FullAssemblyBytes { get; set; }
        public byte[]? FullPdbBytes { get; set; }
        public string NewModuleVersionId { get; set; } = string.Empty;
        public HotReloadBaseline? PendingNewBaseline { get; set; }
    }

    /// <summary>
    /// 双层零重启 C# 热更编译器（Two-Tier Zero-Restart C# Hot-Reload Compiler）：
    ///
    /// - Tier 1 (`patch`, ~0.15s，零状态丢失)：
    ///   以当前运行中程序集的 `ModuleVersionId (MVID)` 为锚点对比函数级 AST 基线。
    ///   当仅修改了普通实例/静态方法（含 `[HarmonyPrefix]`/`[HarmonyPostfix]` 补丁函数体）或新增了辅助方法，
    ///   且类字段、配置项、`Entry()` 生命周期订阅与 `[HarmonyPatch]` 目标特性未变时：
    ///   借助 Roslyn `SemanticModel` 将目标函数体自动重写为静态实现函数 + 基于位置参数（`__0, __1, ...`）的 Harmony Prefix 拦截器，
    ///   引用内存中 Publicize 后的当前运行程序集镜像并注入 `[assembly: IgnoresAccessChecksTo]` 秒编微型补丁集。
    ///   模组的 `ModEntry` 实例、`PerScreen` GPU `RenderTarget2D` 缓存、正打开的自定义菜单与世界状态 100% 原地保留！
    ///
    /// - Tier 2 (`remount`, ~0.3s，结构变更自动升级)：
    ///   当新增了类/字段/`ModConfig` 属性、修改了 `Entry()` 事件绑定或新增了 `[HarmonyPatch]` 时，
    ///   自动升级为完整内存重编 + `CollectibleAssemblyLoadContext` 旧实例解绑与新实例重挂载。
    /// </summary>
    internal static class CSharpHotReloadCompiler
    {
        private static readonly JsonDocumentOptions JsoncOpts = new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        private static string GetBaselinesDir()
        {
            string dir = Path.Combine(KbConfig.DataDir, "hot-reload-baselines");
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static string SanitizeFileToken(string raw)
        {
            var sb = new StringBuilder(raw.Length);
            foreach (char c in raw)
            {
                sb.Append(char.IsLetterOrDigit(c) || c == '.' || c == '_' || c == '-' ? c : '_');
            }
            return sb.ToString();
        }

        public static string ExtractModuleVersionId(byte[] peBytes)
        {
            using var ms = new MemoryStream(peBytes, writable: false);
            using var pe = new PEReader(ms);
            var mr = pe.GetMetadataReader();
            Guid mvid = mr.GetGuid(mr.GetModuleDefinition().Mvid);
            return mvid.ToString("N");
        }

        public static string ExtractAssemblySimpleName(byte[] peBytes, string fallbackName)
        {
            try
            {
                using var ms = new MemoryStream(peBytes, writable: false);
                using var pe = new PEReader(ms);
                var mr = pe.GetMetadataReader();
                string name = mr.GetString(mr.GetAssemblyDefinition().Name);
                return !string.IsNullOrWhiteSpace(name) ? name : fallbackName;
            }
            catch
            {
                return fallbackName;
            }
        }

        public static void SaveBaselineSnapshot(
            string modDir,
            string uniqueId,
            string assemblyName,
            byte[] compiledPeBytes,
            IEnumerable<string> csFiles,
            DotNet6ModCompiler.CsprojCompilerSettings csprojOpts)
        {
            if (compiledPeBytes == null || compiledPeBytes.Length == 0 || string.IsNullOrWhiteSpace(uniqueId))
                return;

            string mvid = ExtractModuleVersionId(compiledPeBytes);
            var parseOpts = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
            var trees = csFiles
                .Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f, Encoding.UTF8), parseOpts, path: f, encoding: Encoding.UTF8))
                .ToList();

            var baseline = BuildBaselineFromSyntaxTrees(uniqueId, assemblyName, mvid, trees);
            baseline.SourceFingerprint = ComputeProjectCSharpFingerprint(modDir);
            CommitBaselineSnapshot(baseline, compiledPeBytes);
        }

        /// <summary>
        /// 计算工程内全部参与编译的 `.cs` 与 `.csproj` 文件的合并 SHA-256 指纹（扫 2 万行 C# 仅 ~5ms）。
        /// 用于在 `sdv-dev reload` 时快速判定“本次仅改动了 `.fx`/`.fxh`/非代码资产、未改任何 C# 源码”，
        /// 从而自动秒切 0.2s 纯着色器与资产热刷通道，彻底免去无意义的 Roslyn 重编译与热更代数递增。
        /// </summary>
        public static string ComputeProjectCSharpFingerprint(string modDir)
        {
            string fullModDir = Path.GetFullPath(modDir);
            var csprojOpts = DotNet6ModCompiler.ParseOptionalCsprojSettings(fullModDir);
            var files = new List<string>();

            foreach (var csproj in Directory.GetFiles(fullModDir, "*.csproj", SearchOption.TopDirectoryOnly))
                files.Add(csproj);

            foreach (var f in Directory.GetFiles(fullModDir, "*.cs", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(fullModDir, f).Replace('\\', '/');
                if (rel.StartsWith("bin/", StringComparison.OrdinalIgnoreCase) ||
                    rel.StartsWith("obj/", StringComparison.OrdinalIgnoreCase) ||
                    rel.StartsWith(".git/", StringComparison.OrdinalIgnoreCase) ||
                    rel.StartsWith(".tests/", StringComparison.OrdinalIgnoreCase) ||
                    rel.StartsWith("releases/", StringComparison.OrdinalIgnoreCase) ||
                    DotNet6ModCompiler.IsExcludedByCsprojRemove(rel, csprojOpts.RemovedCompilePatterns))
                {
                    continue;
                }
                files.Add(f);
            }

            files.Sort(StringComparer.OrdinalIgnoreCase);
            using var inc = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var f in files)
            {
                string rel = Path.GetRelativePath(fullModDir, f).Replace('\\', '/').ToLowerInvariant();
                inc.AppendData(Encoding.UTF8.GetBytes(rel));
                inc.AppendData(new byte[] { 0 });
                inc.AppendData(File.ReadAllBytes(f));
                inc.AppendData(new byte[] { 0xFF });
            }
            return Convert.ToHexString(inc.GetHashAndReset());
        }

        public static void RecordLastAppliedCSharpFingerprint(string uniqueId, string activeMvid, int generation, string sourceFingerprint)
        {
            if (string.IsNullOrWhiteSpace(uniqueId) || string.IsNullOrWhiteSpace(activeMvid) || string.IsNullOrWhiteSpace(sourceFingerprint))
                return;
            try
            {
                string stampPath = Path.Combine(GetBaselinesDir(), $"{SanitizeFileToken(uniqueId)}.last-applied-cs.txt");
                File.WriteAllText(stampPath, $"{activeMvid}|{generation}|{sourceFingerprint}", new UTF8Encoding(false));
            }
            catch { }
        }

        public static bool IsProjectCSharpUnchangedForRunningSession(string modDir, string uniqueId, string? activeMvid, int generation, out string currentFingerprint)
        {
            currentFingerprint = ComputeProjectCSharpFingerprint(modDir);
            if (string.IsNullOrWhiteSpace(activeMvid) || string.IsNullOrWhiteSpace(currentFingerprint))
                return false;

            // 1) 命中最近一次热更后记录的精确 `(activeMvid, generation, fingerprint)`（支持已执行多轮 Tier-1 热更后仅改 `.fx`）
            try
            {
                string stampPath = Path.Combine(GetBaselinesDir(), $"{SanitizeFileToken(uniqueId)}.last-applied-cs.txt");
                if (File.Exists(stampPath))
                {
                    string[] parts = File.ReadAllText(stampPath, Encoding.UTF8).Trim().Split('|');
                    if (parts.Length == 3 &&
                        parts[0].Equals(activeMvid, StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(parts[1], out int recGen) && recGen == generation &&
                        parts[2].Equals(currentFingerprint, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            catch { }

            // 2) 冷启动首次基线（generation <= 1）：直接比对磁盘基线快照中记录的 `SourceFingerprint`
            if (generation <= 1)
            {
                try
                {
                    string jsonPath = Path.Combine(GetBaselinesDir(), $"{SanitizeFileToken(uniqueId)}.{activeMvid}.baseline.json");
                    if (File.Exists(jsonPath))
                    {
                        var bl = JsonSerializer.Deserialize<HotReloadBaseline>(File.ReadAllText(jsonPath, Encoding.UTF8));
                        if (bl != null && !string.IsNullOrWhiteSpace(bl.SourceFingerprint) &&
                            bl.SourceFingerprint.Equals(currentFingerprint, StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }
                catch { }
            }

            return false;
        }

        public const int MaxRetainedBaselinesPerMod = 16;

        public static void CommitBaselineSnapshot(HotReloadBaseline baseline, byte[] compiledPeBytes, string? explicitProtectedMvid = null)
        {
            string dir = GetBaselinesDir();
            string safeId = SanitizeFileToken(baseline.UniqueId);
            string basePrefix = $"{safeId}.{baseline.ModuleVersionId}";
            string jsonPath = Path.Combine(dir, basePrefix + ".baseline.json");
            string dllPath = Path.Combine(dir, basePrefix + ".dll");

            File.WriteAllBytes(dllPath, compiledPeBytes);
            File.WriteAllText(
                jsonPath,
                JsonSerializer.Serialize(baseline, JsonDefaults.Compact),
                new UTF8Encoding(false));

            // 保留同一 UniqueID 最近 16 个版本的基线快照，并强制豁免保护当前运行中 SMAPI 会话正在使用的 activeMvid！
            // （防止游戏长开期间连续跑超过 16 次 `sdv-dev build` 把当前活跃程序集的基线冲掉而丢失 Tier-1 增量锚点）
            try
            {
                string? activeMvid = !string.IsNullOrWhiteSpace(explicitProtectedMvid)
                    ? explicitProtectedMvid
                    : TryProbeActiveRunningMvid(baseline.UniqueId);

                string? protectedJsonName = !string.IsNullOrWhiteSpace(activeMvid)
                    ? $"{safeId}.{activeMvid}.baseline.json"
                    : null;
                string currentJsonName = Path.GetFileName(jsonPath);

                var oldBaselines = Directory.GetFiles(dir, $"{safeId}.*.baseline.json")
                    .Select(p => new FileInfo(p))
                    .Where(fi =>
                        !fi.Name.Equals(currentJsonName, StringComparison.OrdinalIgnoreCase) &&
                        (protectedJsonName == null || !fi.Name.Equals(protectedJsonName, StringComparison.OrdinalIgnoreCase)))
                    .OrderByDescending(fi => fi.LastWriteTimeUtc)
                    .Skip(MaxRetainedBaselinesPerMod - 1)
                    .ToList();

                foreach (var oldFi in oldBaselines)
                {
                    string stem = oldFi.FullName.Substring(0, oldFi.FullName.Length - ".baseline.json".Length);
                    try { oldFi.Delete(); } catch { }
                    try { if (File.Exists(stem + ".dll")) File.Delete(stem + ".dll"); } catch { }
                }
            }
            catch { }
        }

        private static string? TryProbeActiveRunningMvid(string uniqueId)
        {
            try
            {
                if (Live.LiveGameController.FindRunningSmapiProcess() == null)
                    return null;

                string req = JsonSerializer.Serialize(new { action = "hot_reload_probe", uniqueId });
                var (connected, respJson, _) = Live.BridgeClient.TrySendJson(req, connectTimeoutMs: 350);
                if (!connected || string.IsNullOrWhiteSpace(respJson))
                    return null;

                using var doc = JsonDocument.Parse(respJson);
                if (doc.RootElement.TryGetProperty("activeModuleVersionId", out var mvEl) && mvEl.ValueKind == JsonValueKind.String)
                    return mvEl.GetString();
            }
            catch { }
            return null;
        }

        public static (string? AssemblyName, string? ModuleVersionId) TryGetLatestBaselineInfo(string uniqueId)
        {
            if (string.IsNullOrWhiteSpace(uniqueId))
                return (null, null);

            try
            {
                string dir = GetBaselinesDir();
                string safeId = SanitizeFileToken(uniqueId);
                var latest = Directory.GetFiles(dir, $"{safeId}.*.baseline.json")
                    .Select(p => new FileInfo(p))
                    .OrderByDescending(fi => fi.LastWriteTimeUtc)
                    .FirstOrDefault();

                if (latest == null)
                    return (null, null);

                var baseline = JsonSerializer.Deserialize<HotReloadBaseline>(File.ReadAllText(latest.FullName, Encoding.UTF8));
                return (baseline?.AssemblyName, baseline?.ModuleVersionId);
            }
            catch
            {
                return (null, null);
            }
        }

        private static (HotReloadBaseline? Baseline, byte[]? ActiveDllBytes) TryLoadBaseline(
            string uniqueId,
            string? activeMvid,
            string? fallbackDeployedDllPath)
        {
            if (string.IsNullOrWhiteSpace(uniqueId) || string.IsNullOrWhiteSpace(activeMvid))
                return (null, null);

            string dir = GetBaselinesDir();
            string safeId = SanitizeFileToken(uniqueId);
            string basePrefix = Path.Combine(dir, $"{safeId}.{activeMvid}");
            string jsonPath = basePrefix + ".baseline.json";
            string dllPath = basePrefix + ".dll";

            if (!File.Exists(jsonPath))
                return (null, null);

            try
            {
                var baseline = JsonSerializer.Deserialize<HotReloadBaseline>(File.ReadAllText(jsonPath, Encoding.UTF8));
                byte[]? dllBytes = null;
                if (File.Exists(dllPath))
                {
                    dllBytes = DotNet6ModCompiler.ReadBytesZeroLock(dllPath);
                }
                else if (!string.IsNullOrWhiteSpace(fallbackDeployedDllPath) && File.Exists(fallbackDeployedDllPath))
                {
                    byte[] cand = DotNet6ModCompiler.ReadBytesZeroLock(fallbackDeployedDllPath!);
                    if (string.Equals(ExtractModuleVersionId(cand), activeMvid, StringComparison.OrdinalIgnoreCase))
                        dllBytes = cand;
                }
                return (baseline, dllBytes);
            }
            catch
            {
                return (null, null);
            }
        }

        public static HotReloadCompileResult CompileHotReloadPayload(
            string modDir,
            string gamePath,
            string activeModsRoot,
            string? activeAssemblyName,
            string? activeModuleVersionId,
            string? loadedModDirectory,
            string requestedTier,
            int generation)
        {
            var result = new HotReloadCompileResult();
            string fullModDir = Path.GetFullPath(modDir);
            string manifestPath = Path.Combine(fullModDir, "manifest.json");
            if (!File.Exists(manifestPath))
            {
                result.Stage = "manifest";
                result.ErrorMessage = $"manifest.json not found in `{fullModDir}`.";
                return result;
            }

            string? uniqueId;
            string? entryDll;
            using (var doc = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8), JsoncOpts))
            {
                uniqueId = GetJsonString(doc.RootElement, "UniqueID");
                entryDll = GetJsonString(doc.RootElement, "EntryDll");
            }

            if (string.IsNullOrWhiteSpace(uniqueId) || string.IsNullOrWhiteSpace(entryDll))
            {
                result.Stage = "manifest";
                result.ErrorMessage = "Target project is missing `UniqueID` or `EntryDll` in manifest.json.";
                return result;
            }

            result.UniqueId = uniqueId!;
            result.EntryDllFileName = entryDll!;
            result.AssemblyName = Path.GetFileNameWithoutExtension(entryDll!);

            // 1. 先编译全部 `.fx -> .mgfxo`，确保新旧代码引用的着色器资源率先就绪并校验通过
            var (shadersOk, compiledShaders, shaderErrors) = ShaderCompiler.CompileAllInProject(fullModDir);
            result.CompiledShaders = compiledShaders;
            if (!shadersOk)
            {
                result.Stage = "shader_compile";
                result.ErrorMessage = string.Join("\n", shaderErrors);
                return result;
            }

            // 2. 收集源码并先在内存完成全量 C# 编译 + Harmony 补丁验签（Tier 3 安全闸门：任何编译错误或错误补丁签名都在触碰运行中游戏前直接拦截！）
            var csprojOpts = DotNet6ModCompiler.ParseOptionalCsprojSettings(fullModDir);
            var csFiles = Directory.GetFiles(fullModDir, "*.cs", SearchOption.AllDirectories)
                .Where(f =>
                {
                    string rel = f.Substring(fullModDir.Length).TrimStart('\\', '/').Replace('\\', '/');
                    if (rel.StartsWith("obj/", StringComparison.OrdinalIgnoreCase) ||
                        rel.StartsWith("bin/", StringComparison.OrdinalIgnoreCase) ||
                        rel.Contains("/obj/", StringComparison.OrdinalIgnoreCase) ||
                        rel.Contains("/bin/", StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                    return !DotNet6ModCompiler.IsExcludedByCsprojRemove(rel, csprojOpts.RemovedCompilePatterns);
                })
                .ToList();

            if (csFiles.Count == 0)
            {
                result.Stage = "csharp_compile";
                result.ErrorMessage = $"No .cs source files found in `{fullModDir}`.";
                return result;
            }

            var parseOpts = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
            var userSyntaxTrees = new List<SyntaxTree>(csFiles.Count);
            bool hasTargetFrameworkAttr = false;
            bool hasIgnoresAccessChecks = false;

            foreach (var csFile in csFiles)
            {
                string src = File.ReadAllText(csFile, Encoding.UTF8);
                if (src.Contains("TargetFrameworkAttribute") || src.Contains("TargetFramework("))
                    hasTargetFrameworkAttr = true;
                if (src.Contains("IgnoresAccessChecksToAttribute"))
                    hasIgnoresAccessChecks = true;
                userSyntaxTrees.Add(CSharpSyntaxTree.ParseText(src, parseOpts, path: csFile, encoding: Encoding.UTF8));
            }

            var allSyntaxTrees = new List<SyntaxTree>(userSyntaxTrees);
            string globalUsingsSource = BuildGlobalUsingsSource(csprojOpts);
            if (!string.IsNullOrEmpty(globalUsingsSource))
            {
                allSyntaxTrees.Add(CSharpSyntaxTree.ParseText(globalUsingsSource, parseOpts, path: "_ImplicitGlobalUsings.g.cs", encoding: Encoding.UTF8));
            }
            if (!hasTargetFrameworkAttr)
            {
                const string tfmSource = "using System.Runtime.Versioning;\n[assembly: TargetFramework(\".NETCoreApp,Version=v6.0\", FrameworkDisplayName = \".NET 6.0\")]\n";
                allSyntaxTrees.Add(CSharpSyntaxTree.ParseText(tfmSource, parseOpts, path: "_TargetFramework.g.cs", encoding: Encoding.UTF8));
            }
            if (!hasIgnoresAccessChecks)
            {
                allSyntaxTrees.Add(CSharpSyntaxTree.ParseText(DotNet6ModCompiler.IgnoresAccessChecksSource, parseOpts, path: "_IgnoresAccessChecks.g.cs", encoding: Encoding.UTF8));
            }

            string outDllPath = Path.Combine(fullModDir, entryDll!);
            var extraRefPaths = CollectModExtraReferences(fullModDir, outDllPath, gamePath);
            var baseRefs = DotNet6ModCompiler.CollectReferencesInMemory(gamePath, includeLoadedMods: false, extraReferences: extraRefPaths, publicize: true);

            var compOpts = new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release,
                nullableContextOptions: NullableContextOptions.Enable,
                allowUnsafe: csprojOpts.AllowUnsafe,
                deterministic: true,
                assemblyIdentityComparer: DesktopAssemblyIdentityComparer.Default,
                specificDiagnosticOptions: new[]
                {
                    new KeyValuePair<string, ReportDiagnostic>("CS1701", ReportDiagnostic.Suppress),
                    new KeyValuePair<string, ReportDiagnostic>("CS1702", ReportDiagnostic.Suppress),
                    new KeyValuePair<string, ReportDiagnostic>("CS8032", ReportDiagnostic.Suppress),
                    new KeyValuePair<string, ReportDiagnostic>("CS1591", ReportDiagnostic.Suppress)
                });

            var fullCompilation = CSharpCompilation.Create(result.AssemblyName, allSyntaxTrees, baseRefs, compOpts);
            byte[] fullPeBytes;
            byte[] fullPdbBytes;
            using (var peMs = new MemoryStream())
            using (var pdbMs = new MemoryStream())
            {
                var emitRes = fullCompilation.Emit(
                    peMs,
                    pdbMs,
                    options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));

                if (!emitRes.Success)
                {
                    var errSb = new StringBuilder();
                    foreach (var d in emitRes.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error))
                        errSb.AppendLine(d.ToString());
                    result.Stage = "csharp_compile";
                    result.ErrorMessage = errSb.ToString().Trim();
                    return result;
                }

                fullPeBytes = peMs.ToArray();
                fullPdbBytes = pdbMs.ToArray();
            }

            // 职责边界：静态检查（含 Harmony 验签与目录体检）仅由 `sdv-dev check` 触发，热更只校验 `.fx` 与 C# 编译通过即可直接进入 Tier-1/Tier-2 分层热更。
            string newMvid = ExtractModuleVersionId(fullPeBytes);
            var nextBaseline = BuildBaselineFromSyntaxTrees(uniqueId!, result.AssemblyName, newMvid, userSyntaxTrees);

            result.FullAssemblyBytes = fullPeBytes;
            result.FullPdbBytes = fullPdbBytes;
            result.NewModuleVersionId = newMvid;
            result.PendingNewBaseline = nextBaseline;

            string normTier = (requestedTier ?? "auto").Trim().ToLowerInvariant();
            if (normTier == "remount" || normTier == "full")
            {
                result.Success = true;
                result.SelectedTier = "remount";
                result.TierReason = "Explicit `--tier remount` requested.";
                return result;
            }

            // 3. 尝试 Tier-1（原地方法体 + 新增辅助函数热补丁）判定与微型补丁集编译
            string? fallbackLoadedDll = !string.IsNullOrWhiteSpace(loadedModDirectory)
                ? Path.Combine(loadedModDirectory!, entryDll!)
                : null;
            var (baseline, activeDllBytes) = TryLoadBaseline(uniqueId!, activeModuleVersionId, fallbackLoadedDll);

            if (baseline == null || activeDllBytes == null)
            {
                string missingMsg = $"No AST baseline snapshot found for currently loaded assembly MVID `{activeModuleVersionId ?? "unknown"}`.";
                if (normTier == "patch")
                {
                    result.Stage = "tier1_eligibility";
                    result.ErrorMessage = missingMsg + " Run once with `--tier auto` or `--tier remount` to establish baseline.";
                    return result;
                }

                result.Success = true;
                result.SelectedTier = "remount";
                result.TierReason = missingMsg + " Escalating once to Tier-2 remount to establish baseline.";
                return result;
            }

            if (TryBuildTier1PatchAssembly(
                baseline,
                nextBaseline,
                activeDllBytes,
                activeAssemblyName ?? baseline.AssemblyName,
                userSyntaxTrees,
                globalUsingsSource,
                fullCompilation,
                baseRefs,
                csprojOpts.AllowUnsafe,
                generation,
                out byte[]? patchBytes,
                out var patchDescriptors,
                out var addedHelpers,
                out string tier1Reason))
            {
                result.Success = true;
                result.SelectedTier = "patch";
                result.TierReason = tier1Reason;
                result.PatchAssemblyBytes = patchBytes;
                result.PatchMethods = patchDescriptors;
                result.AddedHelperMethodNames = addedHelpers;
                return result;
            }

            if (normTier == "patch")
            {
                result.Stage = "tier1_eligibility";
                result.ErrorMessage = $"Changes cannot be applied via `--tier patch`: {tier1Reason}";
                return result;
            }

            result.Success = true;
            result.SelectedTier = "remount";
            result.TierReason = $"Auto-escalated to Tier-2 remount: {tier1Reason}";
            return result;
        }

        private static bool TryBuildTier1PatchAssembly(
            HotReloadBaseline baseline,
            HotReloadBaseline currentAst,
            byte[] activeDllBytes,
            string activeAssemblyName,
            List<SyntaxTree> userSyntaxTrees,
            string globalUsingsSource,
            CSharpCompilation fullCompilation,
            List<MetadataReference> baseRefs,
            bool allowUnsafe,
            int generation,
            out byte[]? patchAssemblyBytes,
            out List<HotMethodPatchDescriptor> patchDescriptors,
            out List<string> addedHelperNames,
            out string reason)
        {
            patchAssemblyBytes = null;
            patchDescriptors = new List<HotMethodPatchDescriptor>();
            addedHelperNames = new List<string>();

            // A. 检查类型集合与类结构（字段、属性、事件、构造函数、类级特性）是否完全一致
            foreach (var kv in baseline.Types)
            {
                if (!currentAst.Types.TryGetValue(kv.Key, out var curType))
                {
                    reason = $"Type `{kv.Key}` was removed or renamed.";
                    return false;
                }
                if (!string.Equals(kv.Value.StructuralHash, curType.StructuralHash, StringComparison.Ordinal))
                {
                    reason = $"Structural layout (fields/properties/constructors/attributes) changed on `{kv.Key}`.";
                    return false;
                }
            }

            foreach (var kv in currentAst.Types)
            {
                if (!baseline.Types.ContainsKey(kv.Key))
                {
                    reason = $"New type `{kv.Key}` was added.";
                    return false;
                }
            }

            // B. 建立当前 AST 中所有 MethodDeclarationSyntax 的索引，找出修改过的方法与新增的辅助方法
            var methodDeclsByTypeAndSig = new Dictionary<(string FullType, string SigKey), MethodDeclarationSyntax>();
            foreach (var tree in userSyntaxTrees)
            {
                var root = (CompilationUnitSyntax)tree.GetRoot();
                foreach (var methodDecl in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
                {
                    if (methodDecl.Parent is TypeDeclarationSyntax parentType)
                    {
                        string fullType = GetSyntaxFullTypeName(parentType);
                        string sigKey = BuildMethodSignatureKey(methodDecl);
                        methodDeclsByTypeAndSig[(fullType, sigKey)] = methodDecl;
                    }
                }
            }

            var modifiedMethods = new List<(MethodDeclarationSyntax Syntax, IMethodSymbol Symbol)>();
            var addedMethods = new List<(MethodDeclarationSyntax Syntax, IMethodSymbol Symbol)>();

            foreach (var kv in baseline.Types)
            {
                string fullType = kv.Key;
                var baseType = kv.Value;
                var curType = currentAst.Types[fullType];

                foreach (var baseM in baseType.Methods)
                {
                    if (!curType.Methods.TryGetValue(baseM.Key, out var curM))
                    {
                        reason = $"Method `{baseM.Value.MethodName}` on `{fullType}` was removed or changed signature.";
                        return false;
                    }

                    if (!string.Equals(baseM.Value.AttributesHash, curM.AttributesHash, StringComparison.Ordinal))
                    {
                        reason = $"Attributes changed on `{fullType}.{curM.MethodName}`.";
                        return false;
                    }

                    if (!string.Equals(baseM.Value.BodyHash, curM.BodyHash, StringComparison.Ordinal))
                    {
                        if (!methodDeclsByTypeAndSig.TryGetValue((fullType, baseM.Key), out var mSyntax))
                        {
                            reason = $"Could not locate syntax node for modified method `{fullType}.{curM.MethodName}`.";
                            return false;
                        }
                        var sem = fullCompilation.GetSemanticModel(mSyntax.SyntaxTree);
                        if (sem.GetDeclaredSymbol(mSyntax) is not IMethodSymbol mSym)
                        {
                            reason = $"Could not resolve symbol for `{fullType}.{curM.MethodName}`.";
                            return false;
                        }
                        if (!CheckMethodEligibleForTier1(mSyntax, mSym, isNewlyAdded: false, out reason))
                            return false;

                        modifiedMethods.Add((mSyntax, mSym));
                    }
                }

                foreach (var curM in curType.Methods)
                {
                    if (!baseType.Methods.ContainsKey(curM.Key))
                    {
                        if (!methodDeclsByTypeAndSig.TryGetValue((fullType, curM.Key), out var mSyntax))
                        {
                            reason = $"Could not locate syntax node for added method `{fullType}.{curM.Value.MethodName}`.";
                            return false;
                        }
                        var sem = fullCompilation.GetSemanticModel(mSyntax.SyntaxTree);
                        if (sem.GetDeclaredSymbol(mSyntax) is not IMethodSymbol mSym)
                        {
                            reason = $"Could not resolve symbol for added method `{fullType}.{curM.Value.MethodName}`.";
                            return false;
                        }
                        if (!CheckMethodEligibleForTier1(mSyntax, mSym, isNewlyAdded: true, out reason))
                            return false;

                        addedMethods.Add((mSyntax, mSym));
                    }
                }
            }

            // 如果当前源码与已加载程序集的基线完全一致（例如用户改回原代码），直接返回空补丁列表让 Bridge 卸载之前的 Tier-1 补丁即可！
            if (modifiedMethods.Count == 0)
            {
                reason = "All method bodies match baseline assembly; clearing any prior hot-patches.";
                return true;
            }

            // B2. 向上传播短小可内联方法的模组内调用方（防止 Release JIT 启动期已将 <80 token 的非虚小函数内联进上层调用方机器码而绕过入口跳板！）
            if (!PropagateInlinableCallersInMod(userSyntaxTrees, fullCompilation, modifiedMethods, out string inlineEscalateReason))
            {
                reason = inlineEscalateReason;
                return false;
            }

            // C. 生成 Tier-1 微型补丁源码并针对 Publicize 后的当前运行程序集镜像编译
            var addedStaticMap = new Dictionary<IMethodSymbol, string>(SymbolEqualityComparer.Default);
            for (int i = 0; i < addedMethods.Count; i++)
            {
                var (_, sym) = addedMethods[i];
                addedHelperNames.Add($"{sym.ContainingType.Name}.{sym.Name}");
                if (sym.IsStatic)
                {
                    addedStaticMap[sym] = $"global::SdvHotPatchGen_{generation}.__HotAddedStatics.AddedStatic_{i}_{sym.Name}";
                }
            }

            string realActiveAsmName = ExtractAssemblySimpleName(activeDllBytes, activeAssemblyName);
            var fileUsings = CollectDistinctUsingDirectives(userSyntaxTrees);
            var patchSb = new StringBuilder(8192);
            patchSb.AppendLine("// <auto-generated by sdv-dev Tier-1 C# Hot-Reload />");
            patchSb.AppendLine("#nullable disable");
            foreach (var u in fileUsings)
                patchSb.AppendLine(u);
            patchSb.AppendLine("using System.Runtime.CompilerServices;");
            patchSb.AppendLine($"[assembly: IgnoresAccessChecksTo(\"{EscapeStringLiteral(realActiveAsmName)}\")]");
            patchSb.AppendLine();
            patchSb.AppendLine($"namespace SdvHotPatchGen_{generation}");
            patchSb.AppendLine("{");

            // 1) 输出新增实例辅助方法（作为 `this FullType __self` 扩展方法）与新增静态辅助方法
            patchSb.AppendLine("    public static class __HotAddedInstanceExtensions");
            patchSb.AppendLine("    {");
            for (int i = 0; i < addedMethods.Count; i++)
            {
                var (mSyntax, mSym) = addedMethods[i];
                if (mSym.IsStatic)
                    continue;
                var sem = fullCompilation.GetSemanticModel(mSyntax.SyntaxTree);
                patchSb.AppendLine(EmitRewrittenMethodSource(mSyntax, mSym, sem, addedStaticMap, $"AddedInst_{i}_{mSym.Name}", emitAsExtension: true));
            }
            patchSb.AppendLine("    }");

            patchSb.AppendLine("    public static class __HotAddedStatics");
            patchSb.AppendLine("    {");
            for (int i = 0; i < addedMethods.Count; i++)
            {
                var (mSyntax, mSym) = addedMethods[i];
                if (!mSym.IsStatic)
                    continue;
                var sem = fullCompilation.GetSemanticModel(mSyntax.SyntaxTree);
                patchSb.AppendLine(EmitRewrittenMethodSource(mSyntax, mSym, sem, addedStaticMap, $"AddedStatic_{i}_{mSym.Name}", emitAsExtension: false));
            }
            patchSb.AppendLine("    }");

            // 2) 输出被修改方法的静态实现 + Harmony 位置参数 Prefix 包装器
            string patchContainerClrName = $"SdvHotPatchGen_{generation}.__HotMethodPatches";
            patchSb.AppendLine("    public static class __HotMethodPatches");
            patchSb.AppendLine("    {");
            for (int i = 0; i < modifiedMethods.Count; i++)
            {
                var (mSyntax, mSym) = modifiedMethods[i];
                var sem = fullCompilation.GetSemanticModel(mSyntax.SyntaxTree);
                string implName = $"HotImpl_{i}_{SanitizeIdentifier(mSym.Name)}";
                string prefixName = $"HotPrefix_{i}_{SanitizeIdentifier(mSym.Name)}";

                patchSb.AppendLine(EmitRewrittenMethodSource(mSyntax, mSym, sem, addedStaticMap, implName, emitAsExtension: false));
                patchSb.AppendLine(EmitHarmonyPrefixWrapper(mSym, implName, prefixName));

                patchDescriptors.Add(new HotMethodPatchDescriptor
                {
                    TargetClrTypeName = GetClrMetadataTypeName(mSym.ContainingType),
                    TargetMethodName = mSym.Name,
                    IsStatic = mSym.IsStatic,
                    ParameterClrTypes = mSym.Parameters.Select(p => GetClrParameterTypeName(p)).ToList(),
                    PatchContainerTypeName = patchContainerClrName,
                    PrefixMethodName = prefixName
                });
            }
            patchSb.AppendLine("    }");
            patchSb.AppendLine("}");

            byte[] publicizedActiveDll = PublicizedAssemblyCache.PublicizeAssemblyBytesInMemory(activeDllBytes);
            var patchRefs = new List<MetadataReference>(baseRefs.Count + 1);
            foreach (var r in baseRefs)
            {
                // 过滤掉可能同名的外部引用，避免与当前运行模组的内存镜像冲突
                if (r is PortableExecutableReference per &&
                    !string.IsNullOrEmpty(per.FilePath) &&
                    string.Equals(Path.GetFileNameWithoutExtension(per.FilePath), activeAssemblyName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                patchRefs.Add(r);
            }
            patchRefs.Add(MetadataReference.CreateFromImage(publicizedActiveDll));

            var parseOpts = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
            var patchTrees = new List<SyntaxTree>
            {
                CSharpSyntaxTree.ParseText(patchSb.ToString(), parseOpts, path: "_HotPatch.g.cs", encoding: Encoding.UTF8),
                CSharpSyntaxTree.ParseText(DotNet6ModCompiler.IgnoresAccessChecksSource, parseOpts, path: "_IgnoresAccessChecks.g.cs", encoding: Encoding.UTF8)
            };
            if (!string.IsNullOrEmpty(globalUsingsSource))
            {
                patchTrees.Add(CSharpSyntaxTree.ParseText(globalUsingsSource, parseOpts, path: "_ImplicitGlobalUsings.g.cs", encoding: Encoding.UTF8));
            }

            string patchAsmName = $"SdvHotPatch_{SanitizeIdentifier(activeAssemblyName)}_Gen{generation}";
            var (ok, peBytes, _, _, diagText) = DotNet6ModCompiler.EmitCompilationInMemory(
                patchAsmName,
                patchTrees,
                patchRefs,
                emitPdb: false,
                emitXmlDocs: false,
                allowUnsafe: allowUnsafe);

            if (!ok || peBytes == null)
            {
                reason = $"Tier-1 method rewrite required full context ({FirstLine(diagText)}).";
                return false;
            }

            patchAssemblyBytes = peBytes;
            reason = $"In-place hot-patched {modifiedMethods.Count} method(s)" +
                     (addedMethods.Count > 0 ? $" + {addedMethods.Count} helper(s)" : string.Empty) +
                     " with zero instance state loss.";
            return true;
        }

        private static bool PropagateInlinableCallersInMod(
            List<SyntaxTree> userSyntaxTrees,
            CSharpCompilation compilation,
            List<(MethodDeclarationSyntax Syntax, IMethodSymbol Symbol)> modifiedMethods,
            out string escalateReason)
        {
            escalateReason = string.Empty;
            var modifiedSet = new HashSet<IMethodSymbol>(modifiedMethods.Select(m => m.Symbol), SymbolEqualityComparer.Default);
            var callersByCallee = new Dictionary<IMethodSymbol, List<(SyntaxNode CallerDecl, ISymbol CallerSym)>>(SymbolEqualityComparer.Default);

            foreach (var tree in userSyntaxTrees)
            {
                var sem = compilation.GetSemanticModel(tree);
                var root = (CompilationUnitSyntax)tree.GetRoot();
                foreach (var memberDecl in root.DescendantNodes().Where(n =>
                    n is MethodDeclarationSyntax || n is ConstructorDeclarationSyntax || n is AccessorDeclarationSyntax))
                {
                    ISymbol? callerSym = sem.GetDeclaredSymbol(memberDecl);
                    if (callerSym == null)
                        continue;

                    foreach (var inv in memberDecl.DescendantNodes().OfType<InvocationExpressionSyntax>())
                    {
                        var targetSym = (sem.GetSymbolInfo(inv).Symbol ?? sem.GetSymbolInfo(inv).CandidateSymbols.FirstOrDefault()) as IMethodSymbol;
                        if (targetSym == null)
                            continue;
                        targetSym = targetSym.OriginalDefinition;
                        if (!SymbolEqualityComparer.Default.Equals(targetSym.ContainingAssembly, compilation.Assembly))
                            continue;

                        if (!callersByCallee.TryGetValue(targetSym, out var list))
                        {
                            list = new List<(SyntaxNode, ISymbol)>();
                            callersByCallee[targetSym] = list;
                        }
                        list.Add((memberDecl, callerSym));
                    }
                }
            }

            var queue = new Queue<(MethodDeclarationSyntax Syntax, IMethodSymbol Symbol)>(modifiedMethods);
            int hops = 0;
            while (queue.Count > 0 && hops < 32)
            {
                hops++;
                var (curSyntax, curSym) = queue.Dequeue();

                // 仅当方法非虚（或所在类 sealed / 方法 static / private）且方法体较小（<= 90 个词法 Token，处于 CoreCLR Release JIT 内联半径内）时才需向上传染调用方
                bool potentiallyInlined = (!curSym.IsVirtual && !curSym.IsOverride && !curSym.IsAbstract) || curSym.IsSealed || curSym.ContainingType.IsSealed;
                int bodyTokens = (curSyntax.Body?.DescendantTokens().Count() ?? 0) + (curSyntax.ExpressionBody?.DescendantTokens().Count() ?? 0);
                if (!potentiallyInlined || bodyTokens > 90)
                    continue;

                if (!callersByCallee.TryGetValue(curSym.OriginalDefinition, out var callers))
                    continue;

                foreach (var (callerDecl, callerSym) in callers)
                {
                    if (callerDecl is not MethodDeclarationSyntax callerMethodSyntax || callerSym is not IMethodSymbol callerMethodSym)
                    {
                        escalateReason = $"Inlinable method `{curSym.ContainingType.Name}.{curSym.Name}` is called from constructor/accessor `{callerSym.Name}`.";
                        return false;
                    }

                    if (modifiedSet.Contains(callerMethodSym))
                        continue;

                    if (!CheckMethodEligibleForTier1(callerMethodSyntax, callerMethodSym, isNewlyAdded: false, out string whyNot))
                    {
                        escalateReason = $"Inlinable method `{curSym.ContainingType.Name}.{curSym.Name}` is inlined into `{callerMethodSym.Name}` ({whyNot})";
                        return false;
                    }

                    modifiedSet.Add(callerMethodSym);
                    var entry = (callerMethodSyntax, callerMethodSym);
                    modifiedMethods.Add(entry);
                    queue.Enqueue(entry);
                }
            }

            return true;
        }

        private static bool CheckMethodEligibleForTier1(
            MethodDeclarationSyntax mSyntax,
            IMethodSymbol mSym,
            bool isNewlyAdded,
            out string reason)
        {
            reason = string.Empty;
            string label = $"{mSym.ContainingType.Name}.{mSym.Name}";

            if (mSym.ContainingType.TypeKind != TypeKind.Class)
            {
                reason = $"`{label}` is declared on non-class type `{mSym.ContainingType.Name}`.";
                return false;
            }

            for (INamedTypeSymbol? t = mSym.ContainingType; t != null; t = t.ContainingType)
            {
                if (t.IsGenericType)
                {
                    reason = $"`{label}` is inside generic type `{t.Name}`.";
                    return false;
                }
            }

            if (mSym.IsGenericMethod || mSym.IsAbstract || mSym.IsExtern || (mSyntax.Body == null && mSyntax.ExpressionBody == null))
            {
                reason = $"`{label}` is generic, abstract, extern, or bodyless.";
                return false;
            }

            if (mSym.ExplicitInterfaceImplementations.Length > 0)
            {
                reason = $"`{label}` is an explicit interface implementation.";
                return false;
            }

            if (mSym.IsAsync)
            {
                reason = $"`{label}` is an `async` state-machine method.";
                return false;
            }

            if (mSyntax.DescendantNodes().OfType<YieldStatementSyntax>().Any())
            {
                reason = $"`{label}` is an iterator (`yield`) state-machine method.";
                return false;
            }

            if (mSyntax.DescendantNodes().OfType<BaseExpressionSyntax>().Any())
            {
                reason = $"`{label}` invokes `base.` non-virtually.";
                return false;
            }

            foreach (var p in mSym.Parameters)
            {
                if (p.RefKind != RefKind.None && p.RefKind != RefKind.Ref && p.RefKind != RefKind.Out)
                {
                    reason = $"`{label}` uses `{p.RefKind}` parameter `{p.Name}`.";
                    return false;
                }
                if (p.Type.TypeKind == TypeKind.Pointer || p.Type.TypeKind == TypeKind.FunctionPointer || p.Type.IsRefLikeType)
                {
                    reason = $"`{label}` uses pointer or ref-struct parameter `{p.Name}`.";
                    return false;
                }
            }

            // `Mod.Entry(IModHelper)` 负责注册 SMAPI 事件、命令与 Harmony 补丁，一旦变更必须走 Tier-2 解绑旧事件并重挂载！
            if (mSym.Name == "Entry" && InheritsFromSmapiMod(mSym.ContainingType))
            {
                reason = $"`{label}` modifies SMAPI lifecycle/event wiring in `Mod.Entry`.";
                return false;
            }

            // `[HarmonyTranspiler]` 只在 `PatchAll` 时运行一次，原地改方法体不会重新转译目标 IL，必须走 Tier-2 重新应用补丁！
            bool hasTranspilerAttr = mSym.GetAttributes().Any(a =>
                a.AttributeClass?.Name.IndexOf("HarmonyTranspiler", StringComparison.OrdinalIgnoreCase) >= 0);
            bool classHasHarmonyAttr = mSym.ContainingType.GetAttributes().Any(a =>
                a.AttributeClass?.Name.IndexOf("HarmonyPatch", StringComparison.OrdinalIgnoreCase) >= 0);
            if (hasTranspilerAttr || (classHasHarmonyAttr && mSym.Name == "Transpiler"))
            {
                reason = $"`{label}` is a Harmony IL Transpiler requiring target re-patching.";
                return false;
            }

            if (isNewlyAdded)
            {
                if (mSym.IsOverride || mSym.IsVirtual)
                {
                    reason = $"Newly added method `{label}` is `virtual`/`override` (changes vtable).";
                    return false;
                }
                if (mSym.GetAttributes().Any(a => a.AttributeClass?.Name.IndexOf("Harmony", StringComparison.OrdinalIgnoreCase) >= 0) ||
                    (classHasHarmonyAttr && (mSym.Name == "Prefix" || mSym.Name == "Postfix" || mSym.Name == "Finalizer" || mSym.Name == "TargetMethod")))
                {
                    reason = $"Newly added method `{label}` introduces a new Harmony hook.";
                    return false;
                }
            }

            return true;
        }

        private static bool InheritsFromSmapiMod(INamedTypeSymbol type)
        {
            for (INamedTypeSymbol? cur = type.BaseType; cur != null; cur = cur.BaseType)
            {
                if (cur.Name == "Mod" && cur.ContainingNamespace?.ToDisplayString() == "StardewModdingAPI")
                    return true;
            }
            return false;
        }

        private static string EmitRewrittenMethodSource(
            MethodDeclarationSyntax mSyntax,
            IMethodSymbol mSym,
            SemanticModel semanticModel,
            Dictionary<IMethodSymbol, string> addedStaticMap,
            string emittedMethodName,
            bool emitAsExtension)
        {
            var rewriter = new HotMethodSyntaxRewriter(semanticModel, addedStaticMap);
            string retType = mSym.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            string ownerType = mSym.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

            var paramParts = new List<string>();
            if (!mSym.IsStatic)
            {
                paramParts.Add(emitAsExtension ? $"this {ownerType} __self" : $"{ownerType} __self");
            }

            for (int i = 0; i < mSym.Parameters.Length; i++)
            {
                var pSym = mSym.Parameters[i];
                var pSyntax = mSyntax.ParameterList.Parameters[i];
                string refMod = pSym.RefKind switch
                {
                    RefKind.Ref => "ref ",
                    RefKind.Out => "out ",
                    _ => string.Empty
                };
                string paramsMod = pSym.IsParams ? "params " : string.Empty;
                string pType = pSym.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                string defaultClause = string.Empty;
                if (pSyntax.Default != null)
                {
                    var rewrittenDefault = (EqualsValueClauseSyntax)rewriter.Visit(pSyntax.Default)!;
                    defaultClause = " " + rewrittenDefault.ToFullString().Trim();
                }
                paramParts.Add($"{paramsMod}{refMod}{pType} @{pSym.Name}{defaultClause}");
            }

            string unsafeMod = mSyntax.Modifiers.Any(m => m.IsKind(SyntaxKind.UnsafeKeyword)) ? "unsafe " : string.Empty;
            string methodNameOut = emitAsExtension ? $"@{mSym.Name}" : emittedMethodName;
            var sb = new StringBuilder();
            sb.Append($"        public static {unsafeMod}{retType} {methodNameOut}({string.Join(", ", paramParts)})");

            if (mSyntax.Body != null)
            {
                var rewrittenBody = (BlockSyntax)rewriter.Visit(mSyntax.Body)!;
                sb.AppendLine();
                sb.AppendLine(rewrittenBody.ToFullString());
            }
            else if (mSyntax.ExpressionBody != null)
            {
                var rewrittenArrow = (ArrowExpressionClauseSyntax)rewriter.Visit(mSyntax.ExpressionBody)!;
                sb.Append(' ');
                sb.Append(rewrittenArrow.ToFullString().Trim());
                sb.AppendLine(";");
            }

            return sb.ToString();
        }

        /// <summary>
        /// 生成 Harmony Prefix 拦截函数：
        /// 统一使用 Harmony 位置参数注入（`__0, __1, ...`）而非原参数名，原因有二：
        /// 1. 即使开发者在热更时顺手把参数 `int x` 改名为 `int val`，位置参数依然 100% 绑定成功；
        /// 2. 当被热更的方法本身就是 Harmony 补丁函数（如 `Postfix(int v, ref int __result)`，返回 `void`）时，
        ///    若 Prefix 也声明参数名 `__result`，Harmony 会误将其当成目标函数的返回值注入而抛异常；用 `__1` 按位置绑定则完美兼容！
        /// </summary>
        private static string EmitHarmonyPrefixWrapper(IMethodSymbol mSym, string implMethodName, string prefixMethodName)
        {
            string ownerType = mSym.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            string retType = mSym.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

            var prefixParams = new List<string>();
            var callArgs = new List<string>();

            if (!mSym.IsStatic)
            {
                prefixParams.Add($"{ownerType} __instance");
                callArgs.Add("__instance");
            }

            if (!mSym.ReturnsVoid)
            {
                prefixParams.Add($"ref {retType} __result");
            }

            for (int i = 0; i < mSym.Parameters.Length; i++)
            {
                var p = mSym.Parameters[i];
                string pType = p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                string refPrefix = p.RefKind switch
                {
                    RefKind.Ref => "ref ",
                    RefKind.Out => "out ",
                    _ => string.Empty
                };
                prefixParams.Add($"{refPrefix}{pType} __{i}");
                callArgs.Add($"{refPrefix}__{i}");
            }

            var sb = new StringBuilder();
            sb.AppendLine($"        public static bool {prefixMethodName}({string.Join(", ", prefixParams)})");
            sb.AppendLine("        {");
            if (mSym.ReturnsVoid)
            {
                sb.AppendLine($"            {implMethodName}({string.Join(", ", callArgs)});");
            }
            else
            {
                sb.AppendLine($"            __result = {implMethodName}({string.Join(", ", callArgs)});");
            }
            sb.AppendLine("            return false;");
            sb.AppendLine("        }");
            return sb.ToString();
        }

        private sealed class HotMethodSyntaxRewriter : CSharpSyntaxRewriter
        {
            private readonly SemanticModel _model;
            private readonly Dictionary<IMethodSymbol, string> _addedStatics;

            public HotMethodSyntaxRewriter(SemanticModel model, Dictionary<IMethodSymbol, string> addedStatics)
            {
                _model = model;
                _addedStatics = addedStatics;
            }

            public override SyntaxNode? VisitThisExpression(ThisExpressionSyntax node)
            {
                return SyntaxFactory.IdentifierName("__self").WithTriviaFrom(node);
            }

            public override SyntaxNode? VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
            {
                var sym = ResolveSymbol(node);
                if (sym is IMethodSymbol mSym && mSym.IsStatic && _addedStatics.TryGetValue(mSym.OriginalDefinition, out string? mappedStatic))
                {
                    return SyntaxFactory.ParseExpression(mappedStatic).WithTriviaFrom(node);
                }
                return base.VisitMemberAccessExpression(node);
            }

            public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
            {
                if (node.IsVar || IsMemberOrLabelPosition(node))
                    return base.VisitIdentifierName(node);

                var sym = ResolveSymbol(node);
                if (sym == null)
                    return base.VisitIdentifierName(node);

                switch (sym)
                {
                    case ILocalSymbol:
                    case IParameterSymbol:
                    case IRangeVariableSymbol:
                    case ILabelSymbol:
                    case INamespaceSymbol:
                    case ITypeParameterSymbol:
                        return node;

                    case IMethodSymbol localFn when localFn.MethodKind == MethodKind.LocalFunction:
                        return node;

                    case ITypeSymbol typeSym:
                        return SyntaxFactory.ParseTypeName(typeSym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))
                            .WithTriviaFrom(node);

                    case IMethodSymbol methodSym:
                        if (methodSym.IsStatic)
                        {
                            if (_addedStatics.TryGetValue(methodSym.OriginalDefinition, out string? mapped))
                                return SyntaxFactory.ParseExpression(mapped).WithTriviaFrom(node);

                            string owner = methodSym.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                            return SyntaxFactory.ParseExpression($"{owner}.@{node.Identifier.ValueText}").WithTriviaFrom(node);
                        }
                        return SyntaxFactory.ParseExpression($"__self.@{node.Identifier.ValueText}").WithTriviaFrom(node);

                    case IFieldSymbol fieldSym:
                        if (fieldSym.IsStatic || fieldSym.IsConst)
                        {
                            string owner = fieldSym.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                            return SyntaxFactory.ParseExpression($"{owner}.@{node.Identifier.ValueText}").WithTriviaFrom(node);
                        }
                        return SyntaxFactory.ParseExpression($"__self.@{node.Identifier.ValueText}").WithTriviaFrom(node);

                    case IPropertySymbol propSym:
                        if (propSym.IsStatic)
                        {
                            string owner = propSym.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                            return SyntaxFactory.ParseExpression($"{owner}.@{node.Identifier.ValueText}").WithTriviaFrom(node);
                        }
                        return SyntaxFactory.ParseExpression($"__self.@{node.Identifier.ValueText}").WithTriviaFrom(node);

                    case IEventSymbol evtSym:
                        if (evtSym.IsStatic)
                        {
                            string owner = evtSym.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                            return SyntaxFactory.ParseExpression($"{owner}.@{node.Identifier.ValueText}").WithTriviaFrom(node);
                        }
                        return SyntaxFactory.ParseExpression($"__self.@{node.Identifier.ValueText}").WithTriviaFrom(node);
                }

                return base.VisitIdentifierName(node);
            }

            public override SyntaxNode? VisitGenericName(GenericNameSyntax node)
            {
                var visited = (GenericNameSyntax)base.VisitGenericName(node)!;
                if (IsMemberOrLabelPosition(node))
                    return visited;

                var sym = ResolveSymbol(node);
                if (sym is ITypeSymbol typeSym)
                {
                    return SyntaxFactory.ParseTypeName(typeSym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))
                        .WithTriviaFrom(node);
                }
                if (sym is IMethodSymbol methodSym && methodSym.MethodKind != MethodKind.LocalFunction)
                {
                    string prefix = methodSym.IsStatic
                        ? methodSym.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
                        : "__self";
                    return SyntaxFactory.ParseExpression($"{prefix}.{visited.WithoutTrivia().ToFullString()}")
                        .WithTriviaFrom(node);
                }

                return visited;
            }

            private ISymbol? ResolveSymbol(SyntaxNode node)
            {
                var info = _model.GetSymbolInfo(node);
                return info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
            }

            private static bool IsMemberOrLabelPosition(SimpleNameSyntax node)
            {
                var parent = node.Parent;
                if (parent is MemberAccessExpressionSyntax ma && ma.Name == node)
                    return true;
                if (parent is MemberBindingExpressionSyntax mb && mb.Name == node)
                    return true;
                if (parent is QualifiedNameSyntax qn && qn.Right == node)
                    return true;
                if (parent is AliasQualifiedNameSyntax aqn && aqn.Name == node)
                    return true;
                if (parent is NameColonSyntax nc && nc.Name == node)
                    return true;
                if (parent is NameEqualsSyntax ne && ne.Name == node)
                    return true;
                // 对象初始化器 `new Foo { Bar = 1 }` 或 `with { Bar = 1 }` 中等号左边的 `Bar` 属于目标对象而非 `this`！
                if (parent is AssignmentExpressionSyntax assign &&
                    assign.Left == node &&
                    assign.Parent is InitializerExpressionSyntax init &&
                    (init.RawKind == (int)SyntaxKind.ObjectInitializerExpression || init.RawKind == (int)SyntaxKind.WithInitializerExpression))
                {
                    return true;
                }
                return false;
            }
        }

        private static HotReloadBaseline BuildBaselineFromSyntaxTrees(
            string uniqueId,
            string assemblyName,
            string mvid,
            IEnumerable<SyntaxTree> trees)
        {
            var baseline = new HotReloadBaseline
            {
                UniqueId = uniqueId,
                AssemblyName = assemblyName,
                ModuleVersionId = mvid,
                CreatedUtc = DateTime.UtcNow
            };

            var structPartsByType = new Dictionary<string, List<string>>(StringComparer.Ordinal);

            foreach (var tree in trees)
            {
                var root = (CompilationUnitSyntax)tree.GetRoot();
                foreach (var baseTypeDecl in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
                {
                    string fullType = GetSyntaxFullTypeName(baseTypeDecl);
                    if (!baseline.Types.TryGetValue(fullType, out var entry))
                    {
                        entry = new HotBaselineTypeEntry { FullTypeName = fullType };
                        baseline.Types[fullType] = entry;
                        structPartsByType[fullType] = new List<string>();
                    }

                    var parts = structPartsByType[fullType];
                    parts.Add("KIND:" + baseTypeDecl.GetType().Name);
                    parts.Add("ATTR:" + NormalizeSyntax(baseTypeDecl.AttributeLists));
                    parts.Add("MODS:" + string.Join(",", baseTypeDecl.Modifiers
                        .Select(m => m.ValueText)
                        .Where(m => m != "partial")
                        .OrderBy(m => m, StringComparer.Ordinal)));
                    if (baseTypeDecl.BaseList != null)
                        parts.Add("BASE:" + NormalizeSyntax(baseTypeDecl.BaseList));

                    if (baseTypeDecl is EnumDeclarationSyntax enumDecl)
                    {
                        foreach (var em in enumDecl.Members)
                            parts.Add("ENUM:" + NormalizeSyntax(em));
                        continue;
                    }

                    if (baseTypeDecl is TypeDeclarationSyntax typeDecl)
                    {
                        if (typeDecl.ParameterList != null)
                            parts.Add("PRIMARY_CTOR:" + NormalizeSyntax(typeDecl.ParameterList));
                        if (typeDecl.TypeParameterList != null)
                            parts.Add("TPARAMS:" + NormalizeSyntax(typeDecl.TypeParameterList));
                        foreach (var wc in typeDecl.ConstraintClauses)
                            parts.Add("WHERE:" + NormalizeSyntax(wc));

                        foreach (var member in typeDecl.Members)
                        {
                            switch (member)
                            {
                                case BaseTypeDeclarationSyntax:
                                    // 嵌套类型会在外层 DescendantNodes 循环中按自身完整路径独立统计
                                    break;
                                case MethodDeclarationSyntax mDecl:
                                    string sigKey = BuildMethodSignatureKey(mDecl);
                                    string attrNorm = NormalizeSyntax(mDecl.AttributeLists);
                                    string bodyNorm = (mDecl.Body != null ? NormalizeSyntax(mDecl.Body) : string.Empty) +
                                                      (mDecl.ExpressionBody != null ? NormalizeSyntax(mDecl.ExpressionBody) : string.Empty);
                                    entry.Methods[sigKey] = new HotBaselineMethodEntry
                                    {
                                        SignatureKey = sigKey,
                                        MethodName = mDecl.Identifier.ValueText,
                                        IsStatic = mDecl.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword)),
                                        AttributesHash = Sha256Short(attrNorm),
                                        BodyHash = Sha256Short(bodyNorm)
                                    };
                                    break;
                                default:
                                    // 字段、属性、事件、索引器、运算符、构造函数均计入类型结构哈希
                                    parts.Add("MEM:" + NormalizeSyntax(member));
                                    break;
                            }
                        }
                    }
                }

                foreach (var delDecl in root.DescendantNodes().OfType<DelegateDeclarationSyntax>())
                {
                    string fullDel = GetSyntaxFullDelegateName(delDecl);
                    baseline.Types[fullDel] = new HotBaselineTypeEntry
                    {
                        FullTypeName = fullDel,
                        StructuralHash = Sha256Short(NormalizeSyntax(delDecl))
                    };
                }
            }

            foreach (var kv in structPartsByType)
            {
                kv.Value.Sort(StringComparer.Ordinal);
                baseline.Types[kv.Key].StructuralHash = Sha256Short(string.Join("\n", kv.Value));
            }

            return baseline;
        }

        private static string GetSyntaxFullTypeName(BaseTypeDeclarationSyntax decl)
        {
            var segments = new List<string>();
            int arity = (decl as TypeDeclarationSyntax)?.TypeParameterList?.Parameters.Count ?? 0;
            segments.Add(arity > 0 ? $"{decl.Identifier.ValueText}`{arity}" : decl.Identifier.ValueText);

            for (SyntaxNode? p = decl.Parent; p != null; p = p.Parent)
            {
                if (p is BaseTypeDeclarationSyntax outerType)
                {
                    int outerArity = (outerType as TypeDeclarationSyntax)?.TypeParameterList?.Parameters.Count ?? 0;
                    segments.Add(outerArity > 0 ? $"{outerType.Identifier.ValueText}`{outerArity}" : outerType.Identifier.ValueText);
                }
                else if (p is BaseNamespaceDeclarationSyntax ns)
                {
                    segments.Add(ns.Name.ToString());
                }
            }

            segments.Reverse();
            return string.Join(".", segments);
        }

        private static string GetSyntaxFullDelegateName(DelegateDeclarationSyntax decl)
        {
            var segments = new List<string> { decl.Identifier.ValueText };
            for (SyntaxNode? p = decl.Parent; p != null; p = p.Parent)
            {
                if (p is BaseTypeDeclarationSyntax outerType)
                    segments.Add(outerType.Identifier.ValueText);
                else if (p is BaseNamespaceDeclarationSyntax ns)
                    segments.Add(ns.Name.ToString());
            }
            segments.Reverse();
            return string.Join(".", segments);
        }

        private static string BuildMethodSignatureKey(MethodDeclarationSyntax m)
        {
            bool isStatic = m.Modifiers.Any(mod => mod.IsKind(SyntaxKind.StaticKeyword));
            int arity = m.TypeParameterList?.Parameters.Count ?? 0;
            string ret = NormalizeSyntax(m.ReturnType);
            var paramSpecs = m.ParameterList.Parameters.Select(p =>
            {
                string mods = string.Join(" ", p.Modifiers.Select(x => x.ValueText));
                string pt = p.Type != null ? NormalizeSyntax(p.Type) : "var";
                return string.IsNullOrEmpty(mods) ? pt : $"{mods} {pt}";
            });
            return $"{(isStatic ? "static" : "inst")}|{ret}|{m.Identifier.ValueText}`{arity}({string.Join(",", paramSpecs)})";
        }

        private static string GetClrMetadataTypeName(INamedTypeSymbol type)
        {
            var nested = new Stack<string>();
            INamedTypeSymbol cur = type;
            while (cur.ContainingType != null)
            {
                nested.Push(cur.MetadataName);
                cur = cur.ContainingType;
            }
            string ns = cur.ContainingNamespace != null && !cur.ContainingNamespace.IsGlobalNamespace
                ? cur.ContainingNamespace.ToDisplayString() + "."
                : string.Empty;
            string root = ns + cur.MetadataName;
            return nested.Count == 0 ? root : root + "+" + string.Join("+", nested);
        }

        private static string GetClrParameterTypeName(IParameterSymbol p)
        {
            string baseName = GetClrSymbolTypeName(p.Type);
            return (p.RefKind == RefKind.Ref || p.RefKind == RefKind.Out || p.RefKind == RefKind.In)
                ? baseName + "&"
                : baseName;
        }

        private static string GetClrSymbolTypeName(ITypeSymbol t)
        {
            if (t is IArrayTypeSymbol arr)
            {
                string ranks = arr.Rank == 1 ? "[]" : "[" + new string(',', arr.Rank - 1) + "]";
                return GetClrSymbolTypeName(arr.ElementType) + ranks;
            }
            if (t is INamedTypeSymbol named)
            {
                string defName = GetClrMetadataTypeName(named.OriginalDefinition);
                if (!named.IsGenericType)
                    return defName;
                return $"{defName}[{string.Join(",", named.TypeArguments.Select(GetClrSymbolTypeName))}]";
            }
            return t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", string.Empty);
        }

        private static List<string> CollectDistinctUsingDirectives(IEnumerable<SyntaxTree> trees)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var list = new List<string>();
            foreach (var tree in trees)
            {
                var root = (CompilationUnitSyntax)tree.GetRoot();
                foreach (var u in root.DescendantNodes().OfType<UsingDirectiveSyntax>())
                {
                    // 跳过 `global using`（它们由 `_ImplicitGlobalUsings.g.cs` 单独承载）与带局部别名的冲突项保留普通/静态 using
                    if (u.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword))
                        continue;
                    string text = u.WithoutTrivia().ToFullString().Trim();
                    if (seen.Add(text))
                        list.Add(text);
                }
            }
            return list;
        }

        private static string BuildGlobalUsingsSource(DotNet6ModCompiler.CsprojCompilerSettings cfg)
        {
            if (!cfg.ImplicitUsings && cfg.ExtraGlobalUsingLines.Count == 0)
                return string.Empty;

            var guSb = new StringBuilder();
            if (cfg.ImplicitUsings)
            {
                guSb.AppendLine("global using global::System;");
                guSb.AppendLine("global using global::System.Collections.Generic;");
                guSb.AppendLine("global using global::System.IO;");
                guSb.AppendLine("global using global::System.Linq;");
                guSb.AppendLine("global using global::System.Net.Http;");
                guSb.AppendLine("global using global::System.Threading;");
                guSb.AppendLine("global using global::System.Threading.Tasks;");
            }
            foreach (var extraU in cfg.ExtraGlobalUsingLines)
                guSb.AppendLine(extraU);
            return guSb.ToString();
        }

        private static List<string> CollectModExtraReferences(string fullModDir, string outDllPath, string gamePath)
        {
            var extraRefPaths = new List<string>(DotNet6ModCompiler.FindLocalModDllReferences(fullModDir, outDllPath));
            try
            {
                var depRes = ModDependencyResolver.ResolveProjectDependencies(fullModDir, gamePath, allowGitHubDownload: false);
                foreach (var depDll in depRes.CompileReferenceDlls)
                {
                    if (!depDll.Equals(outDllPath, StringComparison.OrdinalIgnoreCase) &&
                        !extraRefPaths.Contains(depDll, StringComparer.OrdinalIgnoreCase))
                    {
                        extraRefPaths.Add(depDll);
                    }
                }
            }
            catch { }
            return extraRefPaths;
        }

        private static string NormalizeSyntax(SyntaxNode node)
        {
            var sb = new StringBuilder();
            foreach (var tok in node.DescendantTokens())
            {
                sb.Append(tok.Text);
                sb.Append(' ');
            }
            return sb.ToString();
        }

        private static string NormalizeSyntax<TNode>(SyntaxList<TNode> list) where TNode : SyntaxNode
        {
            if (list.Count == 0)
                return string.Empty;
            var sb = new StringBuilder();
            foreach (var n in list)
            {
                sb.Append(NormalizeSyntax(n));
                sb.Append('|');
            }
            return sb.ToString();
        }

        private static string Sha256Short(string input)
        {
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(input));
            return Convert.ToHexString(hash, 0, 12);
        }

        private static string SanitizeIdentifier(string raw)
        {
            var sb = new StringBuilder(raw.Length);
            foreach (char c in raw)
                sb.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
            return sb.ToString();
        }

        private static string EscapeStringLiteral(string s)
            => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

        private static string FirstLine(string s)
        {
            if (string.IsNullOrWhiteSpace(s))
                return "compilation error";
            int idx = s.IndexOfAny(new[] { '\r', '\n' });
            return idx > 0 ? s.Substring(0, idx).Trim() : s.Trim();
        }

        private static string? GetJsonString(JsonElement obj, string propName)
        {
            if (obj.ValueKind != JsonValueKind.Object)
                return null;
            foreach (var p in obj.EnumerateObject())
            {
                if (p.Name.Equals(propName, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                    return p.Value.GetString();
            }
            return null;
        }
    }
}
