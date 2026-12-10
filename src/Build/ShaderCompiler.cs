using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SdvKb.Validation;

namespace SdvKb.Build
{
    public sealed class ShaderCompileResult
    {
        public bool Success { get; set; }
        public bool Cached { get; set; }
        public string SourcePath { get; set; } = string.Empty;
        public string OutputPath { get; set; } = string.Empty;
        public string Profile { get; set; } = "OpenGL";
        public int ByteLength { get; set; }
        public int MgfxVersion { get; set; }
        public string Diagnostics { get; set; } = string.Empty;
    }

    /// <summary>
    /// 内置免安装 HLSL (.fx) 像素/顶点着色器编译器（内嵌 MonoGame 3.8.0.1641 原版对齐的 mgfxc + MojoShader）。
    ///
    /// 【当初为什么要写这个功能】：
    /// 星露谷物语 1.6（基于 MonoGame 3.8.0.1641 DesktopGL 跨平台 OpenGL 后端）在加载自定义 `Effect` 时，
    /// 既不能直接读取 `.fx` 文本，也不能加载新版 MonoGame 3.8.1+ (MGFX v10) 或 DirectX 的字节码，
    /// 必须先经 D3DCompiler 编译再由 MojoShader 转译为 **MGFX v9 OpenGL 字节码（`.mgfxo`）**。
    /// 以往用户或 AI 开发水波折射、菲涅尔反射、Bloom 泛光、高斯模糊、遮罩擦除等视觉模组时，因环境里没有匹配的
    /// `mgfxc` 工具链，只能拿五六个 `BlendState` 和逐行 `SpriteBatch` 切片硬凑，既费力又有画质上限。
    /// 因此将对齐星露谷 1.6 引擎版本的 `mgfxc 3.8.0.1641` 直接内嵌进单文件 worker 并在进程内调用：
    ///   1. `sdv-dev build` 自动将工程内全部 `*.fx` 编译为同目录同名 `.mgfxo`；
    ///   2. `sdv-dev check` 静态预编译校验 HLSL 语法与 OpenGL `ps_3_0`/`vs_3_0` 兼容性，进游戏前拦截着色器报错；
    ///   3. `sdv-dev shader` 支持单文件极速试编，零外部 `.NET SDK` 或全局工具依赖。
    /// </summary>
    public static class ShaderCompiler
    {
        private static readonly object InitLock = new object();
        private static readonly object InvokeLock = new object();
        private static MethodInfo? _mgfxcEntryPoint;
        private static string? _extractedDir;

        private static readonly string[] RequiredFiles =
        {
            "libmojoshader_64.dll",
            "CppNet.dll",
            "SharpDX.dll",
            "SharpDX.D3DCompiler.dll",
            "mgfxc.dll"
        };

        private static readonly HashSet<string> SkippedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "bin", "obj", ".git", ".vs", "releases", "dist", "node_modules"
        };

        /// <summary>
        /// 查找模组工程目录下所有需要编译的 `.fx` 着色器源文件（排除 `.fxh` 头文件与 `bin`/`obj`/`releases` 目录）。
        /// </summary>
        public static List<string> FindProjectShaderFiles(string modDir)
        {
            var list = new List<string>();
            if (string.IsNullOrWhiteSpace(modDir) || !Directory.Exists(modDir))
                return list;

            string root = Path.GetFullPath(modDir);
            foreach (var file in Directory.GetFiles(root, "*.fx", SearchOption.AllDirectories))
            {
                if (!file.EndsWith(".fx", StringComparison.OrdinalIgnoreCase))
                    continue; // Exclude `.fxh` include headers picked up by legacy 8.3 wildcard matching on Windows

                string rel = file.Substring(root.Length).TrimStart('\\', '/');
                string[] parts = rel.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Take(Math.Max(0, parts.Length - 1)).Any(p => SkippedDirs.Contains(p)))
                    continue;

                list.Add(file);
            }

            list.Sort(StringComparer.OrdinalIgnoreCase);
            return list;
        }

        /// <summary>
        /// 编译工程内全部 `.fx` 为同目录 `.mgfxo`（供 `sdv-dev build` / `reload` / `reload-assets` / `shader <Dir>` 调用）。
        /// 默认启用基于 `.fx` + 递归 `#include`（`.fxh`/`.hlsli`）内容 SHA-256 的增量缓存：
        /// 未改动的超大着色器（如 100KB+ 后期光影着色器）0ms 跳过 `mgfxc`，仅重编真正改动过的文件。
        /// </summary>
        public static (bool AllSucceeded, List<string> CompiledOutputs, List<string> ErrorMessages) CompileAllInProject(
            string modDir,
            bool forceRecompile = false)
        {
            var fxFiles = FindProjectShaderFiles(modDir);
            var outputs = new List<string>();
            var errors = new List<string>();
            if (fxFiles.Count == 0)
                return (true, outputs, errors);

            string root = Path.GetFullPath(modDir);
            foreach (var fx in fxFiles)
            {
                string outMgfxo = Path.ChangeExtension(fx, ".mgfxo");
                var res = CompileShaderFile(fx, outMgfxo, forceRecompile: forceRecompile);
                string relFx = fx.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                    ? fx.Substring(root.Length).TrimStart('\\', '/').Replace('\\', '/')
                    : Path.GetFileName(fx);

                if (!res.Success)
                {
                    errors.Add($"[ERROR] {relFx}: {CleanDiag(res.Diagnostics)}");
                }
                else
                {
                    string relOut = outMgfxo.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                        ? outMgfxo.Substring(root.Length).TrimStart('\\', '/').Replace('\\', '/')
                        : outMgfxo;
                    outputs.Add(relOut);
                }
            }

            return (errors.Count == 0, outputs, errors);
        }

        /// <summary>
        /// 对工程内所有 `.fx` 执行离线静态语法/MojoShader 预编译检查（供 `sdv-dev check` 调用，不污染工作区文件）。
        ///
        /// 【增量防卡死优化】：
        /// 对 100KB+ 复杂 HLSL 着色器，冷跑一次 `D3DCompile + MojoShader` 可达 80~100 秒；
        /// 若 `.fx` 及其全部递归 `#include` 头文件的内容 SHA-256 已命中本地编译缓存，或同目录 `.mgfxo` 魔数合法且严格更新于源码（且无旧内容戳冲突），
        /// 直接 1ms 放行，不再重复调用 `mgfxc` 编完就删；同时仍准确检测缺失 `.mgfxo` 或 `.mgfxo` 落后于 `.fx` 的 `WARN`。
        /// </summary>
        public static void ValidateModShaders(string modDir, List<ValidationIssue> issues)
        {
            var fxFiles = FindProjectShaderFiles(modDir);
            if (fxFiles.Count == 0)
                return;

            string root = Path.GetFullPath(modDir);
            string tempDir = Path.Combine(GetSafeNativeCacheRoot(), "shader-check-tmp");
            Directory.CreateDirectory(tempDir);

            foreach (var fx in fxFiles)
            {
                string relFx = fx.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                    ? fx.Substring(root.Length).TrimStart('\\', '/').Replace('\\', '/')
                    : Path.GetFileName(fx);

                string expectedMgfxo = Path.ChangeExtension(fx, ".mgfxo");
                var (inputHash, maxSrcUtc) = ComputeShaderDependencyHash(fx, "OpenGL", defines: null, debug: false);
                string cacheMgfxo = GetShaderCacheFilePath(inputHash);

                bool alreadyVerifiedFresh = false;
                bool siblingMatchesCurrentHash = false;

                if (IsValidMgfxFile(cacheMgfxo, out _, out _))
                {
                    alreadyVerifiedFresh = true;
                    siblingMatchesCurrentHash = IsSiblingMgfxoUpToDateForHash(expectedMgfxo, inputHash, cacheMgfxo, maxSrcUtc);
                }
                else if (CanTrustPreexistingSiblingMgfxo(expectedMgfxo, inputHash, maxSrcUtc))
                {
                    // 兼容此前已编好但尚未写入 shader-cache 的存量 `.mgfxo`：顺手回填缓存，后续秒过
                    SeedShaderCacheFromOutput(expectedMgfxo, inputHash);
                    alreadyVerifiedFresh = true;
                    siblingMatchesCurrentHash = true;
                }

                if (alreadyVerifiedFresh)
                {
                    if (!File.Exists(expectedMgfxo))
                    {
                        issues.Add(new ValidationIssue
                        {
                            Severity = "WARN",
                            File = relFx,
                            Message = $"Shader source `{relFx}` is valid HLSL, but compiled `{Path.GetFileName(expectedMgfxo)}` does not exist yet. Run `sdv-dev build` to generate `.mgfxo`."
                        });
                    }
                    else if (!siblingMatchesCurrentHash)
                    {
                        issues.Add(new ValidationIssue
                        {
                            Severity = "WARN",
                            File = relFx,
                            Message = $"Compiled `{Path.GetFileName(expectedMgfxo)}` is older than `{relFx}`. Run `sdv-dev build` to refresh shader bytecode."
                        });
                    }
                    continue;
                }

                string tmpOut = Path.Combine(tempDir, Guid.NewGuid().ToString("N") + ".mgfxo");
                try
                {
                    var res = CompileShaderFile(fx, tmpOut, forceRecompile: true, writeOutputStamp: false);
                    if (!res.Success)
                    {
                        issues.Add(new ValidationIssue
                        {
                            Severity = "ERROR",
                            File = relFx,
                            Message = $"HLSL / OpenGL MojoShader compilation failed: {CleanDiag(res.Diagnostics)}"
                        });
                    }
                    else
                    {
                        // Remind if sibling .mgfxo hasn't been built yet or is older than .fx / #include sources
                        if (!File.Exists(expectedMgfxo))
                        {
                            issues.Add(new ValidationIssue
                            {
                                Severity = "WARN",
                                File = relFx,
                                Message = $"Shader source `{relFx}` is valid HLSL, but compiled `{Path.GetFileName(expectedMgfxo)}` does not exist yet. Run `sdv-dev build` to generate `.mgfxo`."
                            });
                        }
                        else if (!IsSiblingMgfxoUpToDateForHash(expectedMgfxo, inputHash, cacheMgfxo, maxSrcUtc))
                        {
                            issues.Add(new ValidationIssue
                            {
                                Severity = "WARN",
                                File = relFx,
                                Message = $"Compiled `{Path.GetFileName(expectedMgfxo)}` is older than `{relFx}`. Run `sdv-dev build` to refresh shader bytecode."
                            });
                        }
                    }
                }
                finally
                {
                    try { if (File.Exists(tmpOut)) File.Delete(tmpOut); } catch { }
                }
            }
        }

        /// <summary>
        /// 将单个 `.fx` HLSL 着色器编译为星露谷 1.6 MonoGame DesktopGL 兼容的 `.mgfxo` 字节码。
        /// 支持按 `.fx` + 递归 `#include`（`.fxh`/`.hlsli`）内容 SHA-256 命中增量缓存（`forceRecompile: true` 可强制重编）。
        /// </summary>
        public static ShaderCompileResult CompileShaderFile(
            string fxPath,
            string? outMgfxoPath = null,
            string? defines = null,
            bool debug = false,
            bool forceRecompile = false,
            bool writeOutputStamp = true)
        {
            // 星露谷 1.6 固定运行在 MonoGame 3.8.0.1641 DesktopGL (OpenGL)，编成 DX11 进游戏必崩，因此固定 OpenGL
            var result = new ShaderCompileResult
            {
                Profile = "OpenGL"
            };

            if (string.IsNullOrWhiteSpace(fxPath) || !File.Exists(fxPath))
            {
                result.Diagnostics = $"Shader source file not found: `{fxPath}`.";
                return result;
            }

            string fullFx = Path.GetFullPath(fxPath);
            string fullOut = string.IsNullOrWhiteSpace(outMgfxoPath)
                ? Path.ChangeExtension(fullFx, ".mgfxo")
                : Path.GetFullPath(outMgfxoPath!);

            result.SourcePath = fullFx;
            result.OutputPath = fullOut;

            var (inputHash, maxSrcUtc) = ComputeShaderDependencyHash(fullFx, result.Profile, defines, debug);
            string cacheMgfxo = GetShaderCacheFilePath(inputHash);

            if (!forceRecompile)
            {
                // 1. 精确内容哈希缓存命中（兼容修改后回滚、跨 build/reload/check 零重编）
                if (IsValidMgfxFile(cacheMgfxo, out int cachedLen, out int cachedVer))
                {
                    string? parentDir = Path.GetDirectoryName(fullOut);
                    if (!string.IsNullOrEmpty(parentDir))
                        Directory.CreateDirectory(parentDir);

                    if (!FilesAreByteIdentical(cacheMgfxo, fullOut))
                    {
                        File.Copy(cacheMgfxo, fullOut, overwrite: true);
                    }
                    if (writeOutputStamp)
                        WriteOutputStamp(fullOut, inputHash);

                    result.Success = true;
                    result.Cached = true;
                    result.ByteLength = cachedLen;
                    result.MgfxVersion = cachedVer;
                    result.Diagnostics = "Up-to-date (cached by content SHA-256).";
                    return result;
                }

                // 2. 兼容存量已编译好的同目录 `.mgfxo`（未写入过 stamp 且严格晚于源码及全部 #include 至少 2 秒）
                if (CanTrustPreexistingSiblingMgfxo(fullOut, inputHash, maxSrcUtc) &&
                    IsValidMgfxFile(fullOut, out int existingLen, out int existingVer))
                {
                    SeedShaderCacheFromOutput(fullOut, inputHash);
                    if (writeOutputStamp)
                        WriteOutputStamp(fullOut, inputHash);

                    result.Success = true;
                    result.Cached = true;
                    result.ByteLength = existingLen;
                    result.MgfxVersion = existingVer;
                    result.Diagnostics = "Up-to-date (seeded cache from existing .mgfxo).";
                    return result;
                }
            }

            MethodInfo entry = EnsureMgfxcLoaded();

            string? outParent = Path.GetDirectoryName(fullOut);
            if (!string.IsNullOrEmpty(outParent))
                Directory.CreateDirectory(outParent);

            string stagingOut = fullOut + ".compiling";
            try { if (File.Exists(stagingOut)) File.Delete(stagingOut); } catch { }

            // 若源路径或输出路径含中文/特殊字符，D3DCompileFromFile / MojoShader 底层可能受路径字符集影响；
            // 自动拷贝源目录中的 .fx/.fxh 到纯 ASCII 临时目录编译后再拷回目标路径，100% 兼容中文路径！
            bool needsAsciiStage = ContainsNonAscii(fullFx) || ContainsNonAscii(stagingOut);
            string? asciiStageDir = null;
            string effectiveIn = fullFx;
            string effectiveOut = stagingOut;

            try
            {
                if (needsAsciiStage)
                {
                    // 【修复中文路径下子目录 #include "common/noise.fxh" 漏拷问题】：
                    // 向上定位模组根目录（含 manifest.json）作为拷贝基准根，递归保留全部子目录相对层级拷贝 .fx/.fxh/.hlsl/.hlsli，
                    // 确保无论是 `#include "common/noise.fxh"` 还是 `#include "../shared/util.fxh"` 都能在 ASCII 临时目录原样命中！
                    asciiStageDir = Path.Combine(GetSafeNativeCacheRoot(), "fx-stage-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                    Directory.CreateDirectory(asciiStageDir);

                    string copyRoot = FindShaderContextRoot(fullFx);
                    foreach (var shaderFile in Directory.GetFiles(copyRoot, "*.*", SearchOption.AllDirectories))
                    {
                        string ext = Path.GetExtension(shaderFile);
                        if (!ext.Equals(".fx", StringComparison.OrdinalIgnoreCase) &&
                            !ext.Equals(".fxh", StringComparison.OrdinalIgnoreCase) &&
                            !ext.Equals(".hlsl", StringComparison.OrdinalIgnoreCase) &&
                            !ext.Equals(".hlsli", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        string rel = Path.GetRelativePath(copyRoot, shaderFile);
                        string[] relParts = rel.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
                        if (relParts.Take(Math.Max(0, relParts.Length - 1)).Any(p => SkippedDirs.Contains(p)))
                            continue;

                        string stagedTarget = Path.Combine(asciiStageDir, rel);
                        string? stagedParent = Path.GetDirectoryName(stagedTarget);
                        if (!string.IsNullOrEmpty(stagedParent))
                            Directory.CreateDirectory(stagedParent);
                        File.Copy(shaderFile, stagedTarget, overwrite: true);
                    }

                    string relFxFromRoot = Path.GetRelativePath(copyRoot, fullFx);
                    effectiveIn = Path.Combine(asciiStageDir, relFxFromRoot);
                    effectiveOut = Path.Combine(asciiStageDir, "__compiled_out.mgfxo");
                }

                var cliArgs = new List<string>
                {
                    effectiveIn,
                    effectiveOut,
                    $"/Profile:{result.Profile}"
                };
                if (!string.IsNullOrWhiteSpace(defines))
                    cliArgs.Add($"/Defines:{defines!.Trim()}");
                if (debug)
                    cliArgs.Add("/Debug");

                int exitCode;
                string capturedOut;
                lock (InvokeLock)
                {
                    TextWriter origOut = Console.Out;
                    TextWriter origErr = Console.Error;
                    using var swOut = new StringWriter();
                    using var swErr = new StringWriter();
                    try
                    {
                        Console.SetOut(swOut);
                        Console.SetError(swErr);
                        object? ret = entry.Invoke(null, new object[] { cliArgs.ToArray() });
                        exitCode = ret is int rc ? rc : 1;
                    }
                    catch (TargetInvocationException tie) when (tie.InnerException != null)
                    {
                        exitCode = 1;
                        swErr.WriteLine(tie.InnerException.Message);
                    }
                    finally
                    {
                        Console.SetOut(origOut);
                        Console.SetError(origErr);
                    }

                    var sb = new StringBuilder();
                    if (swErr.GetStringBuilder().Length > 0)
                        sb.AppendLine(swErr.ToString().Trim());
                    if (swOut.GetStringBuilder().Length > 0)
                        sb.AppendLine(swOut.ToString().Trim());
                    capturedOut = sb.ToString().Trim();
                }

                if (exitCode != 0 || !File.Exists(effectiveOut))
                {
                    // Replace staged temp path back with user's original fx path for clean error reporting
                    if (asciiStageDir != null)
                        capturedOut = capturedOut.Replace(effectiveIn, fullFx);
                    result.Success = false;
                    result.Diagnostics = string.IsNullOrWhiteSpace(capturedOut)
                        ? $"mgfxc exited with code {exitCode}."
                        : capturedOut;
                    return result;
                }

                byte[] bytes = File.ReadAllBytes(effectiveOut);
                if (bytes.Length < 8 || bytes[0] != (byte)'M' || bytes[1] != (byte)'G' || bytes[2] != (byte)'F' || bytes[3] != (byte)'X')
                {
                    result.Success = false;
                    result.Diagnostics = "Compiled output did not contain a valid MGFX header.";
                    return result;
                }

                File.Move(effectiveOut, fullOut, overwrite: true);
                SaveShaderCacheBytes(inputHash, bytes);
                if (writeOutputStamp)
                    WriteOutputStamp(fullOut, inputHash);

                result.Success = true;
                result.ByteLength = bytes.Length;
                result.MgfxVersion = bytes[4];
                result.Diagnostics = capturedOut;
                return result;
            }
            finally
            {
                try { if (File.Exists(stagingOut)) File.Delete(stagingOut); } catch { }
                if (asciiStageDir != null)
                {
                    try { Directory.Delete(asciiStageDir, recursive: true); } catch { }
                }
            }
        }

        private static MethodInfo EnsureMgfxcLoaded()
        {
            lock (InitLock)
            {
                if (_mgfxcEntryPoint != null)
                    return _mgfxcEntryPoint;

                string dir = EnsureMgfxcFilesOnDisk();
                _extractedDir = dir;

                // Load native MojoShader x64 DLL first so P/Invoke inside mgfxc resolves immediately
                string mojoPath = Path.Combine(dir, "libmojoshader_64.dll");
                NativeLibrary.Load(mojoPath);

                // Must load into AssemblyLoadContext.Default so MonoGame.Effect.ShaderProfile's
                // AppDomain type scan discovers OpenGLShaderProfile & DirectX11ShaderProfile!
                foreach (var dll in new[] { "CppNet.dll", "SharpDX.dll", "SharpDX.D3DCompiler.dll", "mgfxc.dll" })
                {
                    AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(dir, dll));
                }

                Assembly? mgfxcAsm = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => string.Equals(a.GetName().Name, "mgfxc", StringComparison.OrdinalIgnoreCase));

                if (mgfxcAsm?.EntryPoint == null)
                    throw new InvalidOperationException("Failed to initialize embedded MonoGame Effect Compiler (`mgfxc.dll`).");

                _mgfxcEntryPoint = mgfxcAsm.EntryPoint;
                return _mgfxcEntryPoint;
            }
        }

        private static string EnsureMgfxcFilesOnDisk()
        {
            string targetDir = Path.Combine(GetSafeNativeCacheRoot(), "mgfxc-3.8.0.1641");
            bool allExist = RequiredFiles.All(f => File.Exists(Path.Combine(targetDir, f)));
            if (allExist)
                return targetDir;

            Directory.CreateDirectory(targetDir);

            // 1. Primary path: extract from embedded `MgfxcBundle.zip` inside single-file `sdv-dev-worker.exe`
            var asm = typeof(ShaderCompiler).Assembly;
            using Stream? zipStream = asm.GetManifestResourceStream("MgfxcBundle.zip");
            if (zipStream != null)
            {
                using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);
                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name))
                        continue;
                    string dst = Path.Combine(targetDir, entry.Name);
                    entry.ExtractToFile(dst, overwrite: true);
                }
                return targetDir;
            }

            // 2. Local unbundled dev fallback: check repo `tools/mgfxc-3.8.0`
            string devToolsDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "tools", "mgfxc-3.8.0"));
            if (!Directory.Exists(devToolsDir))
                devToolsDir = Path.Combine(AppContext.BaseDirectory, "tools", "mgfxc-3.8.0");

            if (Directory.Exists(devToolsDir) && RequiredFiles.All(f => File.Exists(Path.Combine(devToolsDir, f))))
            {
                foreach (var f in RequiredFiles)
                    File.Copy(Path.Combine(devToolsDir, f), Path.Combine(targetDir, f), overwrite: true);
                return targetDir;
            }

            throw new FileNotFoundException("Embedded `MgfxcBundle.zip` not found and `tools/mgfxc-3.8.0` missing. Run `build.ps1`.");
        }

        private static string GetSafeNativeCacheRoot()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!ContainsNonAscii(localAppData))
                return Path.Combine(localAppData, "sdv-dev");

            try
            {
                string progData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "sdv-dev");
                Directory.CreateDirectory(progData);
                return progData;
            }
            catch
            {
                return Path.Combine(localAppData, "sdv-dev");
            }
        }

        private static string FindShaderContextRoot(string fullFxPath)
        {
            string fallbackDir = Path.GetDirectoryName(fullFxPath)!;
            DirectoryInfo? cur = new DirectoryInfo(fallbackDir);
            for (int depth = 0; depth < 5 && cur != null; depth++)
            {
                if (File.Exists(Path.Combine(cur.FullName, "manifest.json")))
                    return cur.FullName;
                cur = cur.Parent;
            }
            return fallbackDir;
        }

        private static bool ContainsNonAscii(string s)
        {
            foreach (char c in s)
            {
                if (c > 127 || c == '&' || c == ';' || c == '\'' || c == '#')
                    return true;
            }
            return false;
        }

        private static readonly Regex IncludeDirectiveRegex = new Regex(
            @"^\s*#\s*include\s*[""<]([^"">]+)["">]",
            RegexOptions.Multiline | RegexOptions.Compiled);

        private static string GetShaderCacheDirectory()
        {
            string dir = Path.Combine(GetSafeNativeCacheRoot(), "shader-cache");
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static string GetShaderCacheFilePath(string inputHashHex) =>
            Path.Combine(GetShaderCacheDirectory(), $"{inputHashHex}.mgfxo");

        private static string GetOutputStampPath(string fullOutPath)
        {
            byte[] pBytes = Encoding.UTF8.GetBytes(Path.GetFullPath(fullOutPath).ToLowerInvariant());
            string pHash = Convert.ToHexString(SHA256.HashData(pBytes)).ToLowerInvariant().Substring(0, 16);
            return Path.Combine(GetShaderCacheDirectory(), $"out-{pHash}.stamp");
        }

        private static (string InputHashHex, DateTime MaxSourceWriteUtc) ComputeShaderDependencyHash(
            string fullFxPath,
            string profile,
            string? defines,
            bool debug)
        {
            string contextRoot = FindShaderContextRoot(fullFxPath);
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var orderedFiles = new List<string>();
            CollectShaderIncludesRecursive(fullFxPath, contextRoot, visited, orderedFiles);
            orderedFiles.Sort(StringComparer.OrdinalIgnoreCase);

            DateTime maxWriteUtc = DateTime.MinValue;
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            AppendUtf8(hasher, $"mgfxc-3.8.0.1641|profile={profile}|defines={defines?.Trim() ?? ""}|debug={debug}\n");

            foreach (var f in orderedFiles)
            {
                try
                {
                    DateTime wt = File.GetLastWriteTimeUtc(f);
                    if (wt > maxWriteUtc)
                        maxWriteUtc = wt;

                    string rel = f.StartsWith(contextRoot, StringComparison.OrdinalIgnoreCase)
                        ? f.Substring(contextRoot.Length).TrimStart('\\', '/').Replace('\\', '/')
                        : Path.GetFileName(f);
                    AppendUtf8(hasher, $"FILE:{rel.ToLowerInvariant()}\n");
                    byte[] raw = File.ReadAllBytes(f);
                    hasher.AppendData(raw);
                    AppendUtf8(hasher, "\n---END---\n");
                }
                catch { }
            }

            string hex = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            return (hex, maxWriteUtc);
        }

        private static void CollectShaderIncludesRecursive(
            string filePath,
            string contextRoot,
            HashSet<string> visited,
            List<string> orderedFiles)
        {
            string full = Path.GetFullPath(filePath);
            if (!File.Exists(full) || !visited.Add(full))
                return;

            orderedFiles.Add(full);
            string text;
            try { text = File.ReadAllText(full, Encoding.UTF8); }
            catch { return; }

            string curDir = Path.GetDirectoryName(full) ?? contextRoot;
            foreach (Match m in IncludeDirectiveRegex.Matches(text))
            {
                string incRel = m.Groups[1].Value.Trim().Replace('/', Path.DirectorySeparatorChar);
                if (string.IsNullOrEmpty(incRel))
                    continue;

                string cand1 = Path.GetFullPath(Path.Combine(curDir, incRel));
                if (File.Exists(cand1))
                {
                    CollectShaderIncludesRecursive(cand1, contextRoot, visited, orderedFiles);
                    continue;
                }

                string cand2 = Path.GetFullPath(Path.Combine(contextRoot, incRel));
                if (File.Exists(cand2))
                {
                    CollectShaderIncludesRecursive(cand2, contextRoot, visited, orderedFiles);
                }
            }
        }

        private static void AppendUtf8(IncrementalHash hasher, string text)
        {
            byte[] b = Encoding.UTF8.GetBytes(text);
            hasher.AppendData(b);
        }

        private static bool IsValidMgfxFile(string path, out int byteLength, out int version)
        {
            byteLength = 0;
            version = 0;
            try
            {
                if (!File.Exists(path))
                    return false;
                var fi = new FileInfo(path);
                if (fi.Length < 8)
                    return false;
                byte[] hdr = new byte[8];
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Read(hdr, 0, 8) < 8)
                        return false;
                }
                if (hdr[0] != (byte)'M' || hdr[1] != (byte)'G' || hdr[2] != (byte)'F' || hdr[3] != (byte)'X')
                    return false;
                byteLength = (int)fi.Length;
                version = hdr[4];
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool FilesAreByteIdentical(string pathA, string pathB)
        {
            try
            {
                if (!File.Exists(pathA) || !File.Exists(pathB))
                    return false;
                var fa = new FileInfo(pathA);
                var fb = new FileInfo(pathB);
                if (fa.Length != fb.Length)
                    return false;
                byte[] ba = File.ReadAllBytes(pathA);
                byte[] bb = File.ReadAllBytes(pathB);
                return ba.AsSpan().SequenceEqual(bb);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsSiblingMgfxoUpToDateForHash(string siblingMgfxo, string inputHash, string cacheMgfxo, DateTime maxSrcUtc)
        {
            if (!IsValidMgfxFile(siblingMgfxo, out _, out _))
                return false;
            if (File.Exists(cacheMgfxo) && FilesAreByteIdentical(siblingMgfxo, cacheMgfxo))
                return true;

            // 若 stamp 明确记录过上次写入该 `.mgfxo` 的输入哈希，必须完全一致才算最新
            if (TryReadOutputStamp(siblingMgfxo, out string? stampedInputHash, out long stampedTicks))
            {
                long curTicks = File.GetLastWriteTimeUtc(siblingMgfxo).Ticks;
                if (curTicks == stampedTicks)
                    return string.Equals(stampedInputHash, inputHash, StringComparison.OrdinalIgnoreCase);
            }

            return File.GetLastWriteTimeUtc(siblingMgfxo) > maxSrcUtc.AddSeconds(2);
        }

        private static bool CanTrustPreexistingSiblingMgfxo(string siblingMgfxo, string currentInputHash, DateTime maxSrcUtc)
        {
            if (!IsValidMgfxFile(siblingMgfxo, out _, out _))
                return false;

            // 若我们自己此前已对该路径写过 stamp，且 `.mgfxo` 自上次编译后未被外部工具替换，
            // 则严格按内容哈希判断（避免同 15ms 时间戳粒度下刚改过 `.fx` 却误命中旧 `.mgfxo`！）
            if (TryReadOutputStamp(siblingMgfxo, out string? stampedInputHash, out long stampedTicks))
            {
                long curTicks = File.GetLastWriteTimeUtc(siblingMgfxo).Ticks;
                if (curTicks == stampedTicks)
                    return string.Equals(stampedInputHash, currentInputHash, StringComparison.OrdinalIgnoreCase);
            }

            // 未登记过 stamp 或由外部工具新近重新生成：严格要求 `.mgfxo` 至少比 `.fx` 及全部 `#include` 晚 2 秒
            return File.GetLastWriteTimeUtc(siblingMgfxo) > maxSrcUtc.AddSeconds(2);
        }

        private static bool TryReadOutputStamp(string fullOutPath, out string? inputHash, out long mgfxoTicks)
        {
            inputHash = null;
            mgfxoTicks = 0;
            try
            {
                string sp = GetOutputStampPath(fullOutPath);
                if (!File.Exists(sp))
                    return false;
                string[] parts = File.ReadAllText(sp, Encoding.UTF8).Trim().Split('|');
                if (parts.Length >= 2 && long.TryParse(parts[1], out long ticks))
                {
                    inputHash = parts[0];
                    mgfxoTicks = ticks;
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static void WriteOutputStamp(string fullOutPath, string inputHash)
        {
            try
            {
                if (!File.Exists(fullOutPath))
                    return;
                long ticks = File.GetLastWriteTimeUtc(fullOutPath).Ticks;
                File.WriteAllText(GetOutputStampPath(fullOutPath), $"{inputHash}|{ticks}", new UTF8Encoding(false));
            }
            catch { }
        }

        private static void SeedShaderCacheFromOutput(string existingMgfxoPath, string inputHash)
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(existingMgfxoPath);
                SaveShaderCacheBytes(inputHash, bytes);
            }
            catch { }
        }

        private static void SaveShaderCacheBytes(string inputHash, byte[] bytes)
        {
            try
            {
                string dst = GetShaderCacheFilePath(inputHash);
                string tmp = dst + ".tmp." + Guid.NewGuid().ToString("N").Substring(0, 6);
                File.WriteAllBytes(tmp, bytes);
                File.Move(tmp, dst, overwrite: true);
                PruneShaderCacheIfOversized();
            }
            catch { }
        }

        private static void PruneShaderCacheIfOversized()
        {
            try
            {
                string dir = GetShaderCacheDirectory();
                var cachedFiles = Directory.GetFiles(dir, "*.mgfxo", SearchOption.TopDirectoryOnly);
                if (cachedFiles.Length <= 80)
                    return;

                foreach (var oldFile in cachedFiles.OrderByDescending(File.GetLastWriteTimeUtc).Skip(64))
                {
                    try { File.Delete(oldFile); } catch { }
                }
            }
            catch { }
        }

        private static string CleanDiag(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return "Unknown shader compilation error.";
            var lines = raw.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .Where(l => !l.StartsWith("Compiled '", StringComparison.OrdinalIgnoreCase))
                .ToList();
            return lines.Count > 0 ? string.Join(" | ", lines) : raw.Trim();
        }
    }
}
