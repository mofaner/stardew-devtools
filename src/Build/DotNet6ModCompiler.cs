using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using SdvKb.Project;
using SdvKb.Validation;

namespace SdvKb.Build
{
    public sealed class ModBuildResult
    {
        public bool Success { get; set; }
        public bool IsContentPack { get; set; }
        public string UniqueId { get; set; } = string.Empty;
        public string ModName { get; set; } = string.Empty;
        public string OutputDllPath { get; set; } = string.Empty;
        public string DeployedPath { get; set; } = string.Empty;
        public List<string> DeployedPaths { get; set; } = new List<string>();
        public List<string> CompiledShaders { get; set; } = new List<string>();
        public List<string> LockedDeployFiles { get; set; } = new List<string>();
        public string? DeployNote { get; set; }
        public string CompilerOutput { get; set; } = string.Empty;
    }

    /// <summary>
    /// Built-in in-memory Roslyn C# compiler (`Microsoft.CodeAnalysis.CSharp`) paired with `BepInEx.AssemblyPublicizer`.
    /// Compiles SMAPI .NET 6.0 C# mods and dynamic `eval` snippets directly in memory against Stardew Valley's
    /// bundled .NET 6.0 BCL &amp; game assemblies — 100% free of Visual Studio, MSBuild, csc.exe, or .NET SDK on the target machine!
    /// </summary>
    public static class DotNet6ModCompiler
    {
        private static readonly JsonDocumentOptions JsoncOpts = new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        private static readonly HashSet<string> ExcludedFacadeOrNativeDlls = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "mscorlib.dll",
            "System.dll",
            "System.Core.dll",
            "System.Data.dll",
            "System.Drawing.dll",
            "System.Net.dll",
            "System.Numerics.dll",
            "System.Security.dll",
            "System.ServiceModel.Web.dll",
            "System.ServiceProcess.dll",
            "System.Transactions.dll",
            "System.Web.dll",
            "System.Windows.dll",
            "System.Xml.dll",
            "System.Xml.Linq.dll",
            "System.Xml.Serialization.dll",
            "WindowsBase.dll",
            "Microsoft.VisualBasic.dll",
            "Microsoft.VisualBasic.Core.dll",
            "SDL2.dll",
            "soft_oal.dll",
            "steam_api64.dll",
            "libSkiaSharp.dll",
            "liblwjgl_lz4.dll",
            "Galaxy64.dll",
            "GalaxyCSharpGlue.dll",
            "coreclr.dll",
            "clrjit.dll",
            "clretwrc.dll",
            "dbgshim.dll",
            "hostfxr.dll",
            "hostpolicy.dll",
            "mscordaccore.dll",
            "mscordbi.dll",
            "mscorrc.dll",
            "msquic.dll",
            "ucrtbase.dll"
        };

        internal const string IgnoresAccessChecksSource = @"
using System.Runtime.CompilerServices;
[assembly: IgnoresAccessChecksTo(""Stardew Valley"")]
[assembly: IgnoresAccessChecksTo(""StardewValley.GameData"")]
[assembly: IgnoresAccessChecksTo(""xTile"")]

namespace System.Runtime.CompilerServices
{
    [System.AttributeUsage(System.AttributeTargets.Assembly, AllowMultiple = true)]
    internal sealed class IgnoresAccessChecksToAttribute : System.Attribute
    {
        public string AssemblyName { get; }
        public IgnoresAccessChecksToAttribute(string assemblyName) => AssemblyName = assemblyName;
    }
}
";

        private sealed class CachedMemoryRefs
        {
            public string GamePath { get; set; } = string.Empty;
            public long DirTicksUtc { get; set; }
            public int RootDllCount { get; set; }
            public bool Publicized { get; set; }
            public Dictionary<string, MetadataReference> BySimpleName { get; set; } =
                new Dictionary<string, MetadataReference>(StringComparer.OrdinalIgnoreCase);
        }

        private static readonly object RefCacheLock = new object();
        private static CachedMemoryRefs? _memRefCacheNormal;
        private static CachedMemoryRefs? _memRefCachePublicized;
        private static readonly Dictionary<string, (DateTime WriteUtc, MetadataReference Ref)> ExtraModRefCache =
            new Dictionary<string, (DateTime, MetadataReference)>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 在 `sdv-dev start --project <ModDir>` 冷启动前按时间戳增量检查工程是否需要重新编译：
        /// - 若 C# 模组 `EntryDll` 缺失，或任意 `.cs` / `*.csproj` 比现有 `EntryDll` 更新，则自动编译并刷新基线快照（编译失败直接阻断启动，杜绝静默加载旧 DLL）；
        /// - 若 C# 源码未变动，则跳过 Roslyn 编译仅增量编译过期的 `.fx` 着色器（约 1ms 零开销）；
        /// - 职责边界：不隐式跑 `check`（与 `build`/`restart`/`reload` 保持一致）。
        /// </summary>
        public static bool EnsureProjectBuiltIfStale(string modDir, string gamePath)
        {
            string fullModDir = Path.GetFullPath(modDir);
            string manifestPath = Path.Combine(fullModDir, "manifest.json");
            if (!File.Exists(manifestPath))
                return false;

            var manifest = ModDependencyResolver.ParseManifestFile(manifestPath);
            if (manifest == null)
                return false;

            if (string.IsNullOrWhiteSpace(manifest.EntryDll))
            {
                var (cpShadersOk, _, cpShaderErrs) = ShaderCompiler.CompileAllInProject(fullModDir);
                if (!cpShadersOk)
                    throw new InvalidOperationException($"Shader compilation failed before start:\n{string.Join("\n", cpShaderErrs)}");
                return false;
            }

            var csprojOpts = ParseOptionalCsprojSettings(fullModDir);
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
                    return !IsExcludedByCsprojRemove(rel, csprojOpts.RemovedCompilePatterns);
                })
                .ToList();

            if (csFiles.Count == 0)
            {
                var (binShadersOk, _, binShaderErrs) = ShaderCompiler.CompileAllInProject(fullModDir);
                if (!binShadersOk)
                    throw new InvalidOperationException($"Shader compilation failed before start:\n{string.Join("\n", binShaderErrs)}");
                return false;
            }

            string outDll = Path.Combine(fullModDir, manifest.EntryDll!);
            bool needsCSharpBuild = !File.Exists(outDll);
            if (!needsCSharpBuild)
            {
                DateTime dllWriteUtc = File.GetLastWriteTimeUtc(outDll);
                foreach (var cs in csFiles)
                {
                    if (File.GetLastWriteTimeUtc(cs) > dllWriteUtc)
                    {
                        needsCSharpBuild = true;
                        break;
                    }
                }
                if (!needsCSharpBuild)
                {
                    foreach (var csproj in Directory.GetFiles(fullModDir, "*.csproj", SearchOption.TopDirectoryOnly))
                    {
                        if (File.GetLastWriteTimeUtc(csproj) > dllWriteUtc)
                        {
                            needsCSharpBuild = true;
                            break;
                        }
                    }
                }
            }

            if (needsCSharpBuild)
            {
                var buildRes = BuildAndOptionallyDeploy(fullModDir, gamePath, deploy: false);
                if (!buildRes.Success)
                {
                    throw new InvalidOperationException($"C# Mod compilation failed before start:\n{buildRes.CompilerOutput}");
                }
                return true;
            }

            var (shadersOk, _, shaderErrs) = ShaderCompiler.CompileAllInProject(fullModDir);
            if (!shadersOk)
                throw new InvalidOperationException($"Shader compilation failed before start:\n{string.Join("\n", shaderErrs)}");
            return false;
        }

        public static ModBuildResult BuildAndOptionallyDeploy(
            string modDir,
            string gamePath,
            bool deploy,
            string? targetModsRootOverride = null,
            bool publicize = true,
            IEnumerable<string>? additionalDeployRoots = null)
        {
            var res = new ModBuildResult();
            string fullModDir = Path.GetFullPath(modDir);
            string manifestPath = Path.Combine(fullModDir, "manifest.json");
            if (!File.Exists(manifestPath))
                throw new FileNotFoundException($"manifest.json not found in `{fullModDir}`.");

            string? entryDll = null;
            using (var doc = JsonDocument.Parse(File.ReadAllText(manifestPath), JsoncOpts))
            {
                var root = doc.RootElement;
                res.ModName = GetProp(root, "Name") ?? Path.GetFileName(fullModDir);
                res.UniqueId = GetProp(root, "UniqueID") ?? res.ModName;
                entryDll = GetProp(root, "EntryDll");
                if (string.IsNullOrWhiteSpace(entryDll))
                    res.IsContentPack = true;
            }

            string effectiveModsRoot = string.IsNullOrWhiteSpace(targetModsRootOverride)
                ? Path.Combine(gamePath, "Mods")
                : Path.GetFullPath(targetModsRootOverride!);

            // 自动编译工程内全部 HLSL `.fx` 像素/顶点着色器为 `.mgfxo`（当初为突破无 mgfxc 无法制作真实水波折射/泛光/模糊等自定义 Effect 的瓶颈而加）
            var (shadersOk, compiledShaders, shaderErrors) = ShaderCompiler.CompileAllInProject(fullModDir);
            res.CompiledShaders = compiledShaders;
            if (!shadersOk)
            {
                res.Success = false;
                res.CompilerOutput = string.Join("\n", shaderErrors);
                return res;
            }

            if (res.IsContentPack)
            {
                res.Success = true;
                if (deploy)
                {
                    ExecuteMultiRootDeploy(fullModDir, res, effectiveModsRoot, additionalDeployRoots);
                }
                return res;
            }

            var csprojOpts = ParseOptionalCsprojSettings(fullModDir);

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
                    return !IsExcludedByCsprojRemove(rel, csprojOpts.RemovedCompilePatterns);
                })
                .ToList();

            if (csFiles.Count == 0)
                throw new InvalidOperationException($"No .cs source files found in `{fullModDir}` for EntryDll `{entryDll}`.");

            string outDll = Path.Combine(fullModDir, entryDll!);
            string outPdb = Path.ChangeExtension(outDll, ".pdb");
            string stagingDll = outDll + ".building.dll";
            string stagingPdb = outPdb + ".building.pdb";

            var extraRefPaths = new List<string>(FindLocalModDllReferences(fullModDir, outDll));
            try
            {
                var depRes = ModDependencyResolver.ResolveProjectDependencies(fullModDir, gamePath, allowGitHubDownload: true);
                foreach (var depDll in depRes.CompileReferenceDlls)
                {
                    if (!depDll.Equals(outDll, StringComparison.OrdinalIgnoreCase) &&
                        !extraRefPaths.Contains(depDll, StringComparer.OrdinalIgnoreCase))
                    {
                        extraRefPaths.Add(depDll);
                    }
                }
            }
            catch
            {
            }

            try
            {
                var (ok, output) = CompileSourcesToFiles(
                    gamePath,
                    csFiles,
                    stagingDll,
                    stagingPdb,
                    includeLoadedMods: false,
                    extraReferences: extraRefPaths,
                    publicize: publicize,
                    outXmlDocPath: null,
                    csprojSettings: csprojOpts,
                    assemblyNameOverride: Path.GetFileNameWithoutExtension(outDll));

                if (!ok)
                {
                    res.Success = false;
                    res.CompilerOutput = output;
                    return res;
                }

                // 职责边界：静态检查（含 [HarmonyPatch] 目标与签名验签）仅由 `sdv-dev check` 触发，`build` 只做纯编译与部署。
                byte[] compiledPeBytes = File.ReadAllBytes(stagingDll);
                MoveFileLockTolerant(stagingDll, outDll, out bool outDllWasLocked, out bool outDllBlocked);
                if (File.Exists(stagingPdb))
                {
                    MoveFileLockTolerant(stagingPdb, outPdb, out _, out _);
                }

                res.Success = true;
                res.CompilerOutput = output.TrimEnd();
                res.OutputDllPath = outDll;

                // 保存当前编译产物的 MVID + 函数级 AST 基线快照与参考镜像，使后续 `sdv-dev reload --project <ModDir>` 可精确识别“仅改函数体”并走 0.15s Tier-1 原地热补丁！
                try
                {
                    CSharpHotReloadCompiler.SaveBaselineSnapshot(
                        fullModDir,
                        res.UniqueId,
                        Path.GetFileNameWithoutExtension(entryDll!),
                        compiledPeBytes,
                        csFiles,
                        csprojOpts);
                }
                catch { }
                if (outDllBlocked)
                {
                    res.LockedDeployFiles.Add(outDll);
                    res.DeployNote = "Output DLL is locked by running SMAPI process; use `sdv-dev reload --project <ModDir>` for zero-restart C# hot-reload (or `sdv-dev restart`).";
                }
                else if (outDllWasLocked)
                {
                    res.DeployNote = "Output DLL replaced via lock-safe rename while game is running; run `sdv-dev reload --project <ModDir>` to hot-apply C# changes without restarting.";
                }

                if (deploy)
                {
                    ExecuteMultiRootDeploy(fullModDir, res, effectiveModsRoot, additionalDeployRoots);
                }
                return res;
            }
            finally
            {
                try { if (File.Exists(stagingDll)) File.Delete(stagingDll); } catch { }
                try { if (File.Exists(stagingPdb)) File.Delete(stagingPdb); } catch { }
            }
        }

        /// <summary>
        /// 支持单次 `build --deploy` 同时无锁增量同步多个目标根目录（如真实 `<GamePath>\Mods` 与 `isolated-mods`）：
        ///
        /// 【当初为什么要支持多目标同步部署】：
        /// 实战中 AI 在 `isolated-mods` 隔离沙盒里跑自动化测试，同时玩家自己又会从 Steam 启动真实 `Mods\` 目录看效果；
        /// 若 `build --deploy` 只刷其中一边，AI 每次改完代码或 `assets/` / `i18n/` 就得手写一串 `Copy-Item` 双边拷文件。
        /// </summary>
        private static void ExecuteMultiRootDeploy(
            string fullModDir,
            ModBuildResult res,
            string primaryModsRoot,
            IEnumerable<string>? additionalDeployRoots)
        {
            var roots = new List<string> { Path.GetFullPath(primaryModsRoot) };
            if (additionalDeployRoots != null)
            {
                foreach (var r in additionalDeployRoots)
                {
                    if (string.IsNullOrWhiteSpace(r))
                        continue;
                    string fullR = Path.GetFullPath(r).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (!roots.Any(x => x.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Equals(fullR, StringComparison.OrdinalIgnoreCase)))
                    {
                        roots.Add(fullR);
                    }
                }
            }

            foreach (var root in roots)
            {
                string deployed = DeployModFolderToModsRoot(fullModDir, root, res.UniqueId, res.LockedDeployFiles, out bool sawLiveLock);
                res.DeployedPaths.Add(deployed);
                if (res.LockedDeployFiles.Count > 0)
                {
                    res.DeployNote = $"Target binary locked by running SMAPI process ({res.LockedDeployFiles.Count} file(s) deferred). Run `sdv-dev restart --project \"{fullModDir}\"` for lock-free hot swap.";
                }
                else if (sawLiveLock && string.IsNullOrEmpty(res.DeployNote))
                {
                    res.DeployNote = "Deployed via lock-safe rename while SMAPI is running; C# assembly changes take effect on next `sdv-dev restart`.";
                }
            }

            res.DeployedPath = res.DeployedPaths.FirstOrDefault() ?? string.Empty;
        }

        /// <summary>
        /// 判断指定 Mods 根目录下是否已存在给定模组（按 `manifest.json` 的 `UniqueID` 或同名文件夹匹配）。
        /// </summary>
        public static bool ModsRootContainsMod(string modsRoot, string uniqueId, string fallbackFolderName)
        {
            if (string.IsNullOrWhiteSpace(modsRoot) || !Directory.Exists(modsRoot))
                return false;

            if (Directory.Exists(Path.Combine(modsRoot, fallbackFolderName)) ||
                Directory.Exists(Path.Combine(modsRoot, uniqueId)))
            {
                return true;
            }

            foreach (var sub in Directory.GetDirectories(modsRoot))
            {
                string mf = Path.Combine(sub, "manifest.json");
                if (!File.Exists(mf))
                    continue;
                try
                {
                    var parsed = ModDependencyResolver.ParseManifestFile(mf);
                    if (parsed != null && parsed.UniqueId.Equals(uniqueId, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch { }
            }
            return false;
        }

        internal sealed class CsprojCompilerSettings
        {
            public HashSet<string> DefineConstants { get; } = new HashSet<string>(StringComparer.Ordinal);
            public List<string> RemovedCompilePatterns { get; } = new List<string>();
            public bool AllowUnsafe { get; set; } = true;
            public bool ImplicitUsings { get; set; }
            public List<string> ExtraGlobalUsingLines { get; } = new List<string>();
        }

        internal static CsprojCompilerSettings ParseOptionalCsprojSettings(string modDir)
        {
            var settings = new CsprojCompilerSettings { AllowUnsafe = true };
            settings.DefineConstants.Add("TRACE");

            try
            {
                var csprojFile = Directory.GetFiles(modDir, "*.csproj", SearchOption.TopDirectoryOnly).FirstOrDefault();
                if (csprojFile == null)
                    return settings;

                var xdoc = XDocument.Load(csprojFile);
                foreach (var dc in xdoc.Descendants().Where(e => e.Name.LocalName.Equals("DefineConstants", StringComparison.OrdinalIgnoreCase)))
                {
                    foreach (var sym in (dc.Value ?? "").Split(new[] { ';', ',', ' ', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (!sym.StartsWith("$(", StringComparison.Ordinal))
                            settings.DefineConstants.Add(sym.Trim());
                    }
                }

                foreach (var au in xdoc.Descendants().Where(e => e.Name.LocalName.Equals("AllowUnsafeBlocks", StringComparison.OrdinalIgnoreCase)))
                {
                    if (bool.TryParse(au.Value?.Trim(), out bool allow))
                        settings.AllowUnsafe = allow;
                }

                foreach (var iu in xdoc.Descendants().Where(e => e.Name.LocalName.Equals("ImplicitUsings", StringComparison.OrdinalIgnoreCase)))
                {
                    string v = (iu.Value ?? "").Trim();
                    if (v.Equals("enable", StringComparison.OrdinalIgnoreCase) || v.Equals("true", StringComparison.OrdinalIgnoreCase))
                        settings.ImplicitUsings = true;
                    else if (v.Equals("disable", StringComparison.OrdinalIgnoreCase) || v.Equals("false", StringComparison.OrdinalIgnoreCase))
                        settings.ImplicitUsings = false;
                }

                foreach (var u in xdoc.Descendants().Where(e => e.Name.LocalName.Equals("Using", StringComparison.OrdinalIgnoreCase)))
                {
                    string? inc = u.Attribute("Include")?.Value?.Trim();
                    if (string.IsNullOrWhiteSpace(inc))
                        continue;
                    bool isStatic = string.Equals(u.Attribute("Static")?.Value?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
                    string? alias = u.Attribute("Alias")?.Value?.Trim();
                    if (!string.IsNullOrWhiteSpace(alias))
                        settings.ExtraGlobalUsingLines.Add($"global using {alias} = global::{inc};");
                    else if (isStatic)
                        settings.ExtraGlobalUsingLines.Add($"global using static global::{inc};");
                    else
                        settings.ExtraGlobalUsingLines.Add($"global using global::{inc};");
                }

                foreach (var comp in xdoc.Descendants().Where(e => e.Name.LocalName.Equals("Compile", StringComparison.OrdinalIgnoreCase)))
                {
                    string? rem = comp.Attribute("Remove")?.Value;
                    if (!string.IsNullOrWhiteSpace(rem))
                    {
                        foreach (var pat in rem!.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            string clean = pat.Trim().Replace('\\', '/').TrimStart('/');
                            if (!string.IsNullOrEmpty(clean))
                                settings.RemovedCompilePatterns.Add(clean);
                        }
                    }
                }
            }
            catch { }

            return settings;
        }

        internal static bool IsExcludedByCsprojRemove(string relSlashPath, List<string> patterns)
        {
            foreach (var pat in patterns)
            {
                if (pat.EndsWith("/**", StringComparison.Ordinal) || pat.EndsWith("/*", StringComparison.Ordinal))
                {
                    string prefix = pat.Substring(0, pat.IndexOf("/*", StringComparison.Ordinal) + 1);
                    if (relSlashPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                else if (pat.Contains('*'))
                {
                    string regexPat = "^" + Regex.Escape(pat).Replace("\\*\\*", ".*").Replace("\\*", "[^/]*") + "$";
                    if (Regex.IsMatch(relSlashPath, regexPat, RegexOptions.IgnoreCase))
                        return true;
                }
                else if (relSlashPath.Equals(pat, StringComparison.OrdinalIgnoreCase) ||
                         relSlashPath.StartsWith(pat.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        public static (bool Success, string Output) CompileSourcesToFiles(
            string gamePath,
            IEnumerable<string> sourceFiles,
            string outDllPath,
            string? outPdbPath,
            bool includeLoadedMods,
            IEnumerable<string>? extraReferences,
            bool publicize = true,
            string? outXmlDocPath = null,
            object? csprojSettings = null,
            string? assemblyNameOverride = null)
        {
            var cfg = csprojSettings as CsprojCompilerSettings;
            var parseOpts = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
            if (cfg != null && cfg.DefineConstants.Count > 0)
            {
                parseOpts = parseOpts.WithPreprocessorSymbols(cfg.DefineConstants);
            }
            var syntaxTrees = new List<SyntaxTree>();
            bool hasTargetFrameworkAttr = false;
            bool hasIgnoresAccessChecks = false;

            foreach (var csFile in sourceFiles)
            {
                string srcText = File.ReadAllText(csFile, Encoding.UTF8);
                if (srcText.Contains("TargetFrameworkAttribute") || srcText.Contains("TargetFramework("))
                    hasTargetFrameworkAttr = true;
                if (srcText.Contains("IgnoresAccessChecksToAttribute"))
                    hasIgnoresAccessChecks = true;

                syntaxTrees.Add(CSharpSyntaxTree.ParseText(srcText, parseOpts, path: csFile, encoding: Encoding.UTF8));
            }

            if (cfg != null && (cfg.ImplicitUsings || cfg.ExtraGlobalUsingLines.Count > 0))
            {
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

                syntaxTrees.Add(CSharpSyntaxTree.ParseText(guSb.ToString(), parseOpts, path: "_ImplicitGlobalUsings.g.cs", encoding: Encoding.UTF8));
            }

            if (!hasTargetFrameworkAttr)
            {
                const string tfmSource = "using System.Runtime.Versioning;\n[assembly: TargetFramework(\".NETCoreApp,Version=v6.0\", FrameworkDisplayName = \".NET 6.0\")]\n";
                syntaxTrees.Add(CSharpSyntaxTree.ParseText(tfmSource, parseOpts, path: "_TargetFramework.g.cs", encoding: Encoding.UTF8));
            }

            if (publicize && !hasIgnoresAccessChecks)
            {
                syntaxTrees.Add(CSharpSyntaxTree.ParseText(IgnoresAccessChecksSource, parseOpts, path: "_IgnoresAccessChecks.g.cs", encoding: Encoding.UTF8));
            }

            var references = CollectReferencesInMemory(gamePath, includeLoadedMods, extraReferences, publicize);
            string asmName = !string.IsNullOrWhiteSpace(assemblyNameOverride)
                ? assemblyNameOverride!
                : Path.GetFileNameWithoutExtension(outDllPath);

            var (ok, peBytes, pdbBytes, xmlBytes, diagText) = EmitCompilationInMemory(
                asmName,
                syntaxTrees,
                references,
                emitPdb: !string.IsNullOrEmpty(outPdbPath),
                emitXmlDocs: !string.IsNullOrEmpty(outXmlDocPath),
                allowUnsafe: cfg?.AllowUnsafe ?? true);

            if (!ok || peBytes == null)
                return (false, diagText);

            string? outDir = Path.GetDirectoryName(outDllPath);
            if (!string.IsNullOrEmpty(outDir))
                Directory.CreateDirectory(outDir);

            File.WriteAllBytes(outDllPath, peBytes);
            if (!string.IsNullOrEmpty(outPdbPath) && pdbBytes != null && pdbBytes.Length > 0)
                File.WriteAllBytes(outPdbPath!, pdbBytes);
            if (!string.IsNullOrEmpty(outXmlDocPath) && xmlBytes != null && xmlBytes.Length > 0)
                File.WriteAllBytes(outXmlDocPath!, xmlBytes);

            return (true, diagText);
        }

        public static (bool Success, byte[]? AssemblyBytes, string CompilerErrors, string PreparedSource) CompileEvalSnippetToBytes(
            string code,
            string gamePath,
            string? activeModsRootOverride = null)
        {
            string prepared = WrapEvalCode(code);
            var parseOpts = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
            var trees = new List<SyntaxTree>
            {
                CSharpSyntaxTree.ParseText(prepared, parseOpts, path: "EvalSnippet.cs", encoding: Encoding.UTF8),
                CSharpSyntaxTree.ParseText(IgnoresAccessChecksSource, parseOpts, path: "_IgnoresAccessChecks.g.cs", encoding: Encoding.UTF8)
            };

            var extraModRefs = new List<string>();
            bool hasExplicitModsRoot = !string.IsNullOrWhiteSpace(activeModsRootOverride) && Directory.Exists(activeModsRootOverride);
            if (hasExplicitModsRoot)
            {
                CollectModEntryDllsFromRoot(activeModsRootOverride!, extraModRefs);
            }

            // Only scan default `<GamePath>\Mods` when no explicit/isolated activeModsRootOverride was supplied!
            var refs = CollectReferencesInMemory(gamePath, includeLoadedMods: !hasExplicitModsRoot, extraModRefs, publicize: true);
            string uniqueAsmName = "SdvEvalDynamic_" + Guid.NewGuid().ToString("N");
            var (ok, peBytes, _, _, diagText) = EmitCompilationInMemory(uniqueAsmName, trees, refs, emitPdb: false, emitXmlDocs: false);

            if (!ok || peBytes == null)
                return (false, null, diagText, prepared);

            return (true, peBytes, string.Empty, prepared);
        }

        internal static (bool Success, byte[]? PeBytes, byte[]? PdbBytes, byte[]? XmlBytes, string DiagnosticsText) EmitCompilationInMemory(
            string assemblyName,
            IEnumerable<SyntaxTree> syntaxTrees,
            IEnumerable<MetadataReference> references,
            bool emitPdb,
            bool emitXmlDocs,
            bool allowUnsafe = true)
        {
            var compOpts = new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release,
                nullableContextOptions: NullableContextOptions.Enable,
                allowUnsafe: allowUnsafe,
                deterministic: true,
                assemblyIdentityComparer: DesktopAssemblyIdentityComparer.Default,
                specificDiagnosticOptions: new[]
                {
                    new KeyValuePair<string, ReportDiagnostic>("CS1701", ReportDiagnostic.Suppress),
                    new KeyValuePair<string, ReportDiagnostic>("CS1702", ReportDiagnostic.Suppress),
                    new KeyValuePair<string, ReportDiagnostic>("CS8032", ReportDiagnostic.Suppress),
                    new KeyValuePair<string, ReportDiagnostic>("CS1591", ReportDiagnostic.Suppress)
                });

            var compilation = CSharpCompilation.Create(
                assemblyName,
                syntaxTrees,
                references,
                compOpts);

            using var peStream = new MemoryStream();
            using var pdbStream = emitPdb ? new MemoryStream() : null;
            using var xmlStream = emitXmlDocs ? new MemoryStream() : null;
            var emitOpts = emitPdb
                ? new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb)
                : null;

            EmitResult emitResult = compilation.Emit(
                peStream,
                pdbStream: pdbStream,
                xmlDocumentationStream: xmlStream,
                options: emitOpts);

            var sb = new StringBuilder();
            foreach (var d in emitResult.Diagnostics)
            {
                if (d.Severity == DiagnosticSeverity.Error || (!emitResult.Success && d.Severity == DiagnosticSeverity.Warning))
                    sb.AppendLine(d.ToString());
            }

            if (!emitResult.Success)
                return (false, null, null, null, sb.ToString().Trim());

            return (true, peStream.ToArray(), pdbStream?.ToArray(), xmlStream?.ToArray(), sb.ToString().Trim());
        }

        private static string WrapEvalCode(string rawCode)
        {
            var defaultUsings = new List<string>
            {
                "using System;",
                "using System.Collections;",
                "using System.Collections.Generic;",
                "using System.IO;",
                "using System.Linq;",
                "using System.Reflection;",
                "using System.Text;",
                "using Microsoft.Xna.Framework;",
                "using Microsoft.Xna.Framework.Graphics;",
                "using StardewModdingAPI;",
                "using StardewModdingAPI.Utilities;",
                "using StardewValley;",
                "using StardewValley.Characters;",
                "using StardewValley.Locations;",
                "using StardewValley.Menus;",
                "using StardewValley.Objects;",
                "using StardewValley.TerrainFeatures;",
                "using StardewValley.Tools;",
                "using xTile;",
                "using xTile.Dimensions;",
                "using xTile.Layers;",
                "using xTile.ObjectModel;",
                "using xTile.Tiles;",
                "using SObject = StardewValley.Object;"
            };

            var extraUsings = new List<string>();
            var remainingLines = new List<string>();
            bool stillInHeader = true;

            foreach (var rawLine in rawCode.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
            {
                string t = rawLine.Trim();
                if (stillInHeader)
                {
                    if (string.IsNullOrEmpty(t) || t.StartsWith("//", StringComparison.Ordinal))
                    {
                        remainingLines.Add(rawLine);
                        continue;
                    }
                    if (Regex.IsMatch(t, @"^using\s+(?:static\s+)?[A-Za-z_][A-Za-z0-9_.]*(?:\s*=\s*[A-Za-z_][A-Za-z0-9_.<>]*)?\s*;$"))
                    {
                        if (!defaultUsings.Any(u => u.Equals(t, StringComparison.Ordinal)) &&
                            !extraUsings.Any(u => u.Equals(t, StringComparison.Ordinal)))
                        {
                            extraUsings.Add(t);
                        }
                        continue;
                    }
                    stillInHeader = false;
                }
                remainingLines.Add(rawLine);
            }

            string trimmed = string.Join("\n", remainingLines).Trim();
            bool hasReturn = Regex.IsMatch(trimmed, @"\breturn\b");
            bool hasSemicolon = trimmed.EndsWith(";", StringComparison.Ordinal) || trimmed.EndsWith("}", StringComparison.Ordinal);

            string body;
            if (hasReturn)
            {
                body = hasSemicolon ? trimmed : trimmed + ";";
            }
            else if (!trimmed.Contains(";") && !trimmed.StartsWith("if ", StringComparison.Ordinal) &&
                     !trimmed.StartsWith("for ", StringComparison.Ordinal) && !trimmed.StartsWith("foreach ", StringComparison.Ordinal) &&
                     !trimmed.StartsWith("while ", StringComparison.Ordinal) && !trimmed.StartsWith("using ", StringComparison.Ordinal))
            {
                body = $"return ({trimmed});";
            }
            else
            {
                body = (hasSemicolon ? trimmed : trimmed + ";") + "\nreturn \"OK\";";
            }

            string allUsings = string.Join("\n", defaultUsings.Concat(extraUsings));
            return $@"{allUsings}

[assembly: System.Runtime.Versioning.TargetFramework("".NETCoreApp,Version=v6.0"", FrameworkDisplayName = "".NET 6.0"")]

namespace SdvEvalDynamic
{{
    public static class EvalEntry
    {{
        public static object? Execute(IModHelper Helper, IMonitor Monitor)
        {{
            Farmer Player = Game1.player;
            GameLocation Location = Game1.currentLocation;
            {body}
        }}
    }}
}}
";
        }

        internal static List<MetadataReference> CollectReferencesInMemory(
            string gamePath,
            bool includeLoadedMods,
            IEnumerable<string>? extraReferences,
            bool publicize)
        {
            var bySimpleName = GetCachedBaseMemoryReferences(gamePath, publicize);

            var modDllPaths = new List<string>();
            if (includeLoadedMods)
            {
                CollectModEntryDllsFromRoot(Path.Combine(gamePath, "Mods"), modDllPaths);
            }
            if (extraReferences != null)
            {
                modDllPaths.AddRange(extraReferences);
            }

            foreach (var modDll in modDllPaths)
            {
                if (!File.Exists(modDll))
                    continue;
                string simple = Path.GetFileNameWithoutExtension(modDll);
                if (bySimpleName.ContainsKey(simple) && includeLoadedMods && (extraReferences == null || !extraReferences.Contains(modDll, StringComparer.OrdinalIgnoreCase)))
                    continue;

                var mref = GetOrLoadModReferenceZeroLock(modDll);
                if (mref != null)
                    bySimpleName[simple] = mref;
            }

            return bySimpleName.Values.ToList();
        }

        private static Dictionary<string, MetadataReference> GetCachedBaseMemoryReferences(string gamePath, bool publicize)
        {
            string fullGame = Path.GetFullPath(gamePath);
            string[] rootDlls = Directory.GetFiles(fullGame, "*.dll");
            long dirTicks = Directory.GetLastWriteTimeUtc(fullGame).Ticks;
            int dllCount = rootDlls.Length;

            lock (RefCacheLock)
            {
                var slot = publicize ? _memRefCachePublicized : _memRefCacheNormal;
                if (slot != null &&
                    slot.GamePath.Equals(fullGame, StringComparison.OrdinalIgnoreCase) &&
                    slot.DirTicksUtc == dirTicks &&
                    slot.RootDllCount == dllCount)
                {
                    return new Dictionary<string, MetadataReference>(slot.BySimpleName, StringComparer.OrdinalIgnoreCase);
                }

                var pathBySimple = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var dll in rootDlls)
                {
                    string fileName = Path.GetFileName(dll);
                    if (fileName.StartsWith("api-ms-win-", StringComparison.OrdinalIgnoreCase) ||
                        fileName.EndsWith(".Native.dll", StringComparison.OrdinalIgnoreCase) ||
                        ExcludedFacadeOrNativeDlls.Contains(fileName))
                    {
                        continue;
                    }
                    pathBySimple[Path.GetFileNameWithoutExtension(fileName)] = dll;
                }

                string smapiInternal = Path.Combine(fullGame, "smapi-internal");
                foreach (var name in new[] { "0Harmony.dll", "SMAPI.Toolkit.CoreInterfaces.dll", "Newtonsoft.Json.dll" })
                {
                    string p = Path.Combine(smapiInternal, name);
                    if (File.Exists(p))
                        pathBySimple[Path.GetFileNameWithoutExtension(name)] = p;
                }

                if (publicize)
                {
                    PublicizedAssemblyCache.ApplyPublicizedReferences(fullGame, pathBySimple);
                }

                var computed = new Dictionary<string, MetadataReference>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in pathBySimple)
                {
                    var mref = TryCreateMetadataReferenceZeroLock(kv.Value);
                    if (mref != null)
                        computed[kv.Key] = mref;
                }

                var createdSlot = new CachedMemoryRefs
                {
                    GamePath = fullGame,
                    DirTicksUtc = dirTicks,
                    RootDllCount = dllCount,
                    Publicized = publicize,
                    BySimpleName = computed
                };

                if (publicize)
                    _memRefCachePublicized = createdSlot;
                else
                    _memRefCacheNormal = createdSlot;

                return new Dictionary<string, MetadataReference>(computed, StringComparer.OrdinalIgnoreCase);
            }
        }

        private static MetadataReference? GetOrLoadModReferenceZeroLock(string dllPath)
        {
            string full = Path.GetFullPath(dllPath);
            string hotSidecar = full + ".hotreload_latest";
            string readPath = full;
            if (File.Exists(hotSidecar))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(hotSidecar) >= File.GetLastWriteTimeUtc(full))
                        readPath = hotSidecar;
                }
                catch { }
            }

            DateTime writeUtc = File.GetLastWriteTimeUtc(readPath);
            lock (RefCacheLock)
            {
                if (ExtraModRefCache.TryGetValue(readPath, out var hit) && hit.WriteUtc == writeUtc)
                    return hit.Ref;

                var created = TryCreateMetadataReferenceZeroLock(readPath);
                if (created != null)
                    ExtraModRefCache[readPath] = (writeUtc, created);
                return created;
            }
        }

        private static MetadataReference? TryCreateMetadataReferenceZeroLock(string dllPath)
        {
            try
            {
                byte[] bytes = ReadBytesZeroLock(dllPath);
                using var ms = new MemoryStream(bytes, writable: false);
                using var pe = new PEReader(ms);
                if (!pe.HasMetadata)
                    return null;

                return MetadataReference.CreateFromImage(bytes, filePath: dllPath);
            }
            catch
            {
                return null;
            }
        }

        internal static byte[] ReadBytesZeroLock(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            byte[] buf = new byte[fs.Length];
            int offset = 0;
            while (offset < buf.Length)
            {
                int r = fs.Read(buf, offset, buf.Length - offset);
                if (r <= 0) break;
                offset += r;
            }
            return buf;
        }

        internal static IEnumerable<string> FindLocalModDllReferences(string modDir, string outputDllPath)
        {
            string libDir = Path.Combine(modDir, "lib");
            if (!Directory.Exists(libDir))
                return Array.Empty<string>();
            return Directory.GetFiles(libDir, "*.dll")
                .Where(f => !f.Equals(outputDllPath, StringComparison.OrdinalIgnoreCase));
        }

        private static void CollectModEntryDllsFromRoot(string modsDir, List<string> targetList)
        {
            if (!Directory.Exists(modsDir))
                return;
            foreach (var manifest in Directory.GetFiles(modsDir, "manifest.json", SearchOption.AllDirectories))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(manifest), JsoncOpts);
                    string? entryDll = GetProp(doc.RootElement, "EntryDll");
                    if (!string.IsNullOrWhiteSpace(entryDll))
                    {
                        string modDll = Path.Combine(Path.GetDirectoryName(manifest)!, entryDll!);
                        string simple = Path.GetFileNameWithoutExtension(modDll);
                        if (File.Exists(modDll) && !simple.Equals("SdvDevBridge", StringComparison.OrdinalIgnoreCase))
                        {
                            targetList.Add(modDll);
                        }
                    }
                }
                catch
                {
                }
            }
        }

        public static string DeployModFolder(string sourceModDir, string gamePath, string fallbackFolderName)
        {
            return DeployModFolderToModsRoot(sourceModDir, Path.Combine(gamePath, "Mods"), fallbackFolderName);
        }

        /// <summary>
        /// 将构建好的模组目录同步部署到目标 `Mods`（或 `isolated-mods`）根目录。
        ///
        /// 【当初为什么要改成差量覆盖 + `.old_locked` 改名腾空，而不是 `Directory.Delete`】：
        /// 当玩家在前台开着游戏看实时效果时，`Mods/<Mod>/<Mod>.dll` 正被 `StardewModdingAPI.exe` 映射锁定，
        /// 直接 `Directory.Delete` 或直接 `File.Copy(overwrite: true)` 会当场抛 `UnauthorizedAccessException: Access to the path '*.dll' is denied`。
        /// 利用 Windows NTFS 允许对正在运行的已加载 `.dll`/`.pdb` 执行同卷重命名 (`File.Move`) 的特性：
        /// 遇到文件锁时自动把旧 DLL 改名为 `*.old_locked_*` 腾出原文件名再写入新 DLL（并在下次解锁时顺手清理旧备份），
        /// 从而让后台 `sdv-dev build --deploy` 在游戏开着时也永远不会报错。
        /// </summary>
        public static string DeployModFolderToModsRoot(string sourceModDir, string modsRoot, string fallbackFolderName)
        {
            return DeployModFolderToModsRoot(sourceModDir, modsRoot, fallbackFolderName, null, out _);
        }

        public static string DeployModFolderToModsRoot(
            string sourceModDir,
            string modsRoot,
            string fallbackFolderName,
            List<string>? lockedFilesOut,
            out bool sawLiveLockedRename)
        {
            sawLiveLockedRename = false;
            Directory.CreateDirectory(modsRoot);

            string targetDir = ResolveExistingOrDefaultTargetModDir(sourceModDir, modsRoot, fallbackFolderName);
            if (Path.GetFullPath(sourceModDir).TrimEnd('\\', '/').Equals(Path.GetFullPath(targetDir).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                return targetDir;

            Directory.CreateDirectory(targetDir);
            CleanupUnlockedOldBinaries(targetDir);
            PruneDeletedFilesInTarget(sourceModDir, targetDir);
            string resolvedProjectVer = ResolveProjectSemVerFromCsproj(sourceModDir);
            CopyModTreeLockTolerant(sourceModDir, targetDir, skipBinaries: false, resolvedProjectVer: resolvedProjectVer, lockedFilesOut: lockedFilesOut, ref sawLiveLockedRename);
            return targetDir;
        }

        public static string DeployAssetsOnlyToModsRoot(string sourceModDir, string modsRoot, string fallbackFolderName)
        {
            Directory.CreateDirectory(modsRoot);

            string targetDir = ResolveExistingOrDefaultTargetModDir(sourceModDir, modsRoot, fallbackFolderName);
            if (!Path.GetFullPath(sourceModDir).TrimEnd('\\', '/').Equals(Path.GetFullPath(targetDir).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(targetDir);
                CleanupUnlockedOldBinaries(targetDir);
                string resolvedProjectVer = ResolveProjectSemVerFromCsproj(sourceModDir);
                bool dummyLocked = false;
                CopyModTreeLockTolerant(sourceModDir, targetDir, skipBinaries: true, resolvedProjectVer: resolvedProjectVer, lockedFilesOut: null, ref dummyLocked);
            }
            return targetDir;
        }

        /// <summary>
        /// 从模组目录的 `.csproj`（或父级 `Directory.Build.props`）提取 `<Version>` / `<VersionPrefix>`，
        /// 用于在部署或打包 Pathoschild `ModBuildConfig` 模板工程时自动替换 `manifest.json` 中的 `REPLACE_ME_WITH_VERSION` / `%ProjectVersion%`。
        /// </summary>
        public static string ResolveProjectSemVerFromCsproj(string modDir)
        {
            try
            {
                var candidates = new List<string>();
                if (Directory.Exists(modDir))
                    candidates.AddRange(Directory.GetFiles(modDir, "*.csproj", SearchOption.TopDirectoryOnly));

                string? cur = modDir;
                for (int depth = 0; depth < 4 && !string.IsNullOrEmpty(cur); depth++)
                {
                    string props = Path.Combine(cur!, "Directory.Build.props");
                    if (File.Exists(props))
                        candidates.Add(props);
                    cur = Path.GetDirectoryName(cur);
                }

                foreach (var xmlPath in candidates)
                {
                    try
                    {
                        var xdoc = XDocument.Load(xmlPath);
                        foreach (var elName in new[] { "Version", "VersionPrefix", "AssemblyVersion" })
                        {
                            var vEl = xdoc.Descendants().FirstOrDefault(e => e.Name.LocalName.Equals(elName, StringComparison.OrdinalIgnoreCase));
                            string? val = vEl?.Value?.Trim();
                            if (!string.IsNullOrWhiteSpace(val) && !val!.Contains("$("))
                            {
                                // 归一化四段式 AssemblyVersion (如 1.2.3.0 -> 1.2.3)
                                var m4 = Regex.Match(val, @"^(\d+\.\d+\.\d+)\.\d+$");
                                return m4.Success ? m4.Groups[1].Value : val;
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }

            return "1.0.0";
        }

        public static string ReplaceManifestVersionTokens(string rawManifestJson, string resolvedSemVer)
        {
            if (string.IsNullOrEmpty(rawManifestJson))
                return rawManifestJson;

            if (rawManifestJson.IndexOf("REPLACE_ME_WITH_VERSION", StringComparison.OrdinalIgnoreCase) < 0 &&
                rawManifestJson.IndexOf("%ProjectVersion%", StringComparison.OrdinalIgnoreCase) < 0 &&
                rawManifestJson.IndexOf("$(Version)", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return rawManifestJson;
            }

            string updated = Regex.Replace(rawManifestJson, "REPLACE_ME_WITH_VERSION", resolvedSemVer, RegexOptions.IgnoreCase);
            updated = Regex.Replace(updated, "%ProjectVersion%", resolvedSemVer, RegexOptions.IgnoreCase);
            updated = Regex.Replace(updated, @"\$\(Version\)", resolvedSemVer, RegexOptions.IgnoreCase);
            return updated;
        }

        internal static string ResolveExistingOrDefaultTargetModDir(string sourceModDir, string modsRoot, string fallbackFolderName)
        {
            string folderName = Path.GetFileName(sourceModDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(folderName) || folderName.Equals("src", StringComparison.OrdinalIgnoreCase))
                folderName = Regex.Replace(fallbackFolderName, @"[^a-zA-Z0-9._\- ]+", "_");

            // 优先在目标 modsRoot 中按 manifest.json UniqueID 精确对齐。
            // 【性能防卡死关键优化】：严禁对拥有 SVE/RSV 等数万张 PNG/TMX 的 `Mods\` 目录跑 `SearchOption.AllDirectories`！
            // 只扫描顶层与第二层模组包目录（跳过 `assets`/`i18n`/`.` 目录），耗时从几十秒降至 < 2ms。
            string manifestSrc = Path.Combine(sourceModDir, "manifest.json");
            if (File.Exists(manifestSrc) && Directory.Exists(modsRoot))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(manifestSrc), JsoncOpts);
                    string? uid = GetProp(doc.RootElement, "UniqueID");
                    if (!string.IsNullOrWhiteSpace(uid))
                    {
                        foreach (var mf in EnumerateShallowModManifests(modsRoot))
                        {
                            try
                            {
                                using var d2 = JsonDocument.Parse(File.ReadAllText(mf), JsoncOpts);
                                if (string.Equals(GetProp(d2.RootElement, "UniqueID"), uid, StringComparison.OrdinalIgnoreCase))
                                    return Path.GetDirectoryName(mf)!;
                            }
                            catch { }
                        }
                    }
                }
                catch { }
            }

            return Path.Combine(modsRoot, folderName);
        }

        private static IEnumerable<string> EnumerateShallowModManifests(string modsRoot)
        {
            string[] level1;
            try { level1 = Directory.GetDirectories(modsRoot); }
            catch { yield break; }

            foreach (var d1 in level1)
            {
                string n1 = Path.GetFileName(d1);
                if (n1.StartsWith(".", StringComparison.Ordinal))
                    continue;

                string mf1 = Path.Combine(d1, "manifest.json");
                if (File.Exists(mf1))
                {
                    yield return mf1;
                    continue;
                }

                // 兼容整合包分组子目录（如 `Stardew Valley Expanded/[CP] Stardew Valley Expanded/manifest.json`）
                string[] level2;
                try { level2 = Directory.GetDirectories(d1); }
                catch { continue; }

                foreach (var d2 in level2)
                {
                    string n2 = Path.GetFileName(d2);
                    if (n2.StartsWith(".", StringComparison.Ordinal) ||
                        n2.Equals("assets", StringComparison.OrdinalIgnoreCase) ||
                        n2.Equals("i18n", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string mf2 = Path.Combine(d2, "manifest.json");
                    if (File.Exists(mf2))
                        yield return mf2;
                }
            }
        }

        private static void CleanupUnlockedOldBinaries(string targetDir)
        {
            if (!Directory.Exists(targetDir))
                return;
            foreach (var oldFile in Directory.GetFiles(targetDir, "*.old_locked_*", SearchOption.AllDirectories))
            {
                try { File.Delete(oldFile); } catch { /* 仍被当前运行中的进程占用，留待下次清理 */ }
            }
            foreach (var hotSidecar in Directory.GetFiles(targetDir, "*.hotreload_latest", SearchOption.AllDirectories))
            {
                try { File.Delete(hotSidecar); } catch { }
            }
        }

        private static void PruneDeletedFilesInTarget(string srcDir, string dstDir)
        {
            if (!Directory.Exists(dstDir))
                return;

            foreach (var dstFile in Directory.GetFiles(dstDir))
            {
                string fn = Path.GetFileName(dstFile);
                // 保留运行期生成的 config.json 及正在被游戏进程占用的 .old_locked_* 替身文件
                if (fn.Equals("config.json", StringComparison.OrdinalIgnoreCase) ||
                    fn.IndexOf(".old_locked_", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    continue;
                }

                string srcEquiv = Path.Combine(srcDir, fn);
                if (!File.Exists(srcEquiv))
                {
                    try { File.Delete(dstFile); } catch { }
                }
            }

            foreach (var dstSub in Directory.GetDirectories(dstDir))
            {
                string subName = Path.GetFileName(dstSub);
                string srcSub = Path.Combine(srcDir, subName);
                if (!Directory.Exists(srcSub))
                {
                    try { Directory.Delete(dstSub, recursive: true); } catch { }
                }
                else
                {
                    PruneDeletedFilesInTarget(srcSub, dstSub);
                }
            }
        }

        private static void CopyModTreeLockTolerant(
            string srcDir,
            string dstDir,
            bool skipBinaries,
            string? resolvedProjectVer,
            List<string>? lockedFilesOut,
            ref bool sawLiveLockedRename)
        {
            Directory.CreateDirectory(dstDir);

            foreach (var file in Directory.GetFiles(srcDir))
            {
                string fileName = Path.GetFileName(file);
                string ext = Path.GetExtension(file).ToLowerInvariant();
                if (ext == ".cs" || ext == ".csproj" || ext == ".sln" || ext == ".user" ||
                    ext == ".suo" || ext == ".zip" || ext == ".nupkg" || ext == ".bak" || ext == ".tmp" || ext == ".log" ||
                    ext == ".fx" || ext == ".fxh" || ext == ".hlsl" || ext == ".hlsli" ||
                    ext == ".md" || ext == ".markdown" || ext == ".psd" || ext == ".aseprite" || ext == ".ase" || ext == ".xcf")
                {
                    continue;
                }
                if (fileName.IndexOf(".old_locked_", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    fileName.EndsWith(".hotreload_latest", StringComparison.OrdinalIgnoreCase) ||
                    fileName.Equals("sdv-project.json", StringComparison.OrdinalIgnoreCase) ||
                    fileName.Equals("sdv-project.local.json", StringComparison.OrdinalIgnoreCase) ||
                    fileName.Equals(".gitignore", StringComparison.OrdinalIgnoreCase) ||
                    fileName.Equals(".gitattributes", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (skipBinaries && (ext == ".dll" || ext == ".pdb" || ext == ".exe"))
                    continue;

                string dstPath = Path.Combine(dstDir, fileName);
                if (fileName.Equals("manifest.json", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(resolvedProjectVer))
                {
                    string rawMf = File.ReadAllText(file, Encoding.UTF8);
                    string replacedMf = ReplaceManifestVersionTokens(rawMf, resolvedProjectVer!);
                    if (!ReferenceEquals(rawMf, replacedMf) && replacedMf != rawMf)
                    {
                        File.WriteAllText(dstPath, replacedMf, new UTF8Encoding(false));
                        continue;
                    }
                }
                CopySingleFileWithLockedRenameFallback(file, dstPath, out bool renamedLocked, out bool blockedLocked);
                if (renamedLocked)
                    sawLiveLockedRename = true;
                if (blockedLocked)
                    lockedFilesOut?.Add(dstPath);
            }

            foreach (var sub in Directory.GetDirectories(srcDir))
            {
                string name = Path.GetFileName(sub);
                if (name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(".vs", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(".idea", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(".vscode", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("tests", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("test", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(".tests", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("docs", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("doc", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("scripts", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("tools", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("screenshots", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("releases", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("dist", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("__pycache__", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                CopyModTreeLockTolerant(sub, Path.Combine(dstDir, name), skipBinaries, resolvedProjectVer, lockedFilesOut, ref sawLiveLockedRename);
            }
        }

        internal static void MoveFileLockTolerant(string srcFile, string dstFile, out bool renamedLocked, out bool blockedByLock)
        {
            renamedLocked = false;
            blockedByLock = false;
            try
            {
                File.Move(srcFile, dstFile, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                if (!File.Exists(dstFile))
                    throw;

                string suffix = $"{Environment.TickCount64}_{Guid.NewGuid().ToString("N").Substring(0, 6)}";
                string backupLocked = $"{dstFile}.old_locked_{suffix}";
                try
                {
                    File.Move(dstFile, backupLocked);
                    File.Move(srcFile, dstFile, overwrite: true);
                    renamedLocked = true;
                }
                catch (Exception ex2) when (ex2 is IOException || ex2 is UnauthorizedAccessException)
                {
                    blockedByLock = true;
                }
            }
        }

        private static void CopySingleFileWithLockedRenameFallback(string srcFile, string dstFile, out bool renamedLocked, out bool blockedByLock)
        {
            renamedLocked = false;
            blockedByLock = false;
            try
            {
                File.Copy(srcFile, dstFile, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                if (!File.Exists(dstFile))
                    throw;

                // 目标文件正被运行中的游戏进程映射占用：尝试同目录改名为 `.old_locked_<suffix>` 腾出路径后再写入新文件；
                // 若被安全软件或独占句柄完全锁死，绝不阻塞等待，立即标记为 blockedByLock 提示使用 `sdv-dev restart`！
                string suffix = $"{Environment.TickCount64}_{Guid.NewGuid().ToString("N").Substring(0, 6)}";
                string backupLocked = $"{dstFile}.old_locked_{suffix}";
                try
                {
                    File.Move(dstFile, backupLocked);
                    File.Copy(srcFile, dstFile, overwrite: true);
                    renamedLocked = true;
                }
                catch (Exception ex2) when (ex2 is IOException || ex2 is UnauthorizedAccessException)
                {
                    blockedByLock = true;
                }
            }
        }

        private static string? GetProp(JsonElement obj, string name)
        {
            if (obj.ValueKind != JsonValueKind.Object)
                return null;
            foreach (var p in obj.EnumerateObject())
            {
                if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                    return p.Value.GetString();
            }
            return null;
        }
    }
}
