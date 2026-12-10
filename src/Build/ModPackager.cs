using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SdvKb.Project;
using SdvKb.Validation;

namespace SdvKb.Build
{
    public sealed class ModPackageResult
    {
        public bool Ok { get; set; }
        public string UniqueId { get; set; } = string.Empty;
        public string ModName { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string ArchiveRootFolder { get; set; } = string.Empty;
        public string OutputZip { get; set; } = string.Empty;
        public long ZipSizeBytes { get; set; }
        public string Sha256 { get; set; } = string.Empty;
        public int FileCount { get; set; }
        public List<string> PackagedFiles { get; set; } = new List<string>();
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? ExcludedByConfig { get; set; }
        public List<ValidationIssue> Warnings { get; set; } = new List<ValidationIssue>();
    }

    /// <summary>
    /// Packages a built Stardew Valley mod directory into a clean Nexus / CurseForge / ModDrop
    /// standard `.zip` archive with a single top-level ASCII mod folder and zero source/temp/config/doc artifacts.
    /// 职责边界：纯打包工具，不隐式触发编译（`sdv-dev build`）或静态体检（`sdv-dev check`）；
    /// 内置排除源码/脚本/文档（含任意层级 `.md` 与 `docs/`）/设计源文件，并支持在 `sdv-project.json` 中通过 `packExclude` 追加项目级排除规则。
    /// </summary>
    public static class ModPackager
    {
        private static readonly JsonDocumentOptions JsoncOpts = new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        private static readonly HashSet<string> ExcludedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            // 源码、工程与构建临时文件（`.fx`/`.fxh`/`.hlsl` 仅保留编译产物 `.mgfxo`）
            ".cs", ".csproj", ".sln", ".user", ".pdb", ".suo", ".rsp", ".tmp", ".bak", ".orig", ".log", ".fx", ".fxh", ".hlsl", ".hlsli",
            // 开发者文档与设计工程源文件（星露谷/SMAPI/CP 运行期均不读取，防止开发文档与大体积工程稿混入玩家发布包）
            ".md", ".markdown", ".psd", ".aseprite", ".ase", ".xcf", ".kra", ".blend", ".blend1",
            // 可执行脚本与二进制文件：严禁打包进发布 zip，防止上传 Nexus Mods 时触发 VirusTotal / 安全扫描误报毒
            ".ps1", ".psm1", ".psd1", ".ps1xml",
            ".bat", ".cmd", ".vbs", ".vbe", ".wsf", ".wsh", ".hta", ".reg", ".inf",
            ".exe", ".com", ".msi", ".msp", ".scr", ".pif", ".lnk", ".url", ".cpl", ".jar",
            ".sh", ".bash", ".zsh", ".command",
            ".py", ".pyc", ".pyw", ".rb", ".pl", ".php", ".js", ".mjs", ".cjs", ".ts"
        };

        private static readonly HashSet<string> ExcludedFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "config.json",
            "sdv-project.json",
            "sdv-project.local.json",
            ".gitignore",
            ".gitattributes",
            ".editorconfig",
            "Thumbs.db",
            ".DS_Store"
        };

        private static readonly HashSet<string> ExcludedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "bin", "obj", ".git", ".vs", ".idea", ".vscode", ".tests", "tests", "test",
            "docs", "doc", "scripts", "tools", "screenshots",
            "releases", "dist", "node_modules", "__pycache__"
        };

        public static ModPackageResult PackageMod(
            string modDir,
            string? explicitOutZip = null,
            bool forceAsciiFolder = true)
        {
            string fullModDir = Path.GetFullPath(modDir);
            if (!Directory.Exists(fullModDir))
                throw new DirectoryNotFoundException($"Mod directory `{fullModDir}` does not exist.");

            string manifestPath = Path.Combine(fullModDir, "manifest.json");
            if (!File.Exists(manifestPath))
                throw new FileNotFoundException($"Missing `manifest.json` in `{fullModDir}`.");

            // 职责边界：`pack` 只做纯打包，绝不隐式触发编译（`sdv-dev build`）或静态检查（`sdv-dev check`）。
            var warnings = new List<ValidationIssue>();

            string resolvedCsprojVer = DotNet6ModCompiler.ResolveProjectSemVerFromCsproj(fullModDir);
            string rawManifestText = File.ReadAllText(manifestPath, System.Text.Encoding.UTF8);
            string materializedManifestText = DotNet6ModCompiler.ReplaceManifestVersionTokens(rawManifestText, resolvedCsprojVer);

            string modName;
            string version;
            string uniqueId;
            string? entryDll;
            using (var doc = JsonDocument.Parse(materializedManifestText, JsoncOpts))
            {
                var root = doc.RootElement;
                modName = GetStringProp(root, "Name") ?? Path.GetFileName(fullModDir);
                version = GetStringProp(root, "Version") ?? "1.0.0";
                uniqueId = GetStringProp(root, "UniqueID") ?? modName;
                entryDll = GetStringProp(root, "EntryDll");
            }

            if (!string.IsNullOrWhiteSpace(entryDll))
            {
                string expectedDll = Path.Combine(fullModDir, entryDll!);
                if (!File.Exists(expectedDll))
                {
                    throw new FileNotFoundException(
                        $"Missing compiled EntryDll `{entryDll}` in `{fullModDir}`. Run `sdv-dev build \"{fullModDir}\"` first, then run `sdv-dev pack`.");
                }
            }

            string cleanFolder = forceAsciiFolder
                ? ResolveAsciiArchiveFolderName(modName, uniqueId, fullModDir)
                : SanitizeFileName(modName);
            if (string.IsNullOrWhiteSpace(cleanFolder))
                cleanFolder = SanitizeFileName(uniqueId);

            string outZipPath;
            if (!string.IsNullOrWhiteSpace(explicitOutZip))
            {
                outZipPath = Path.GetFullPath(explicitOutZip!);
                if (Directory.Exists(outZipPath))
                    outZipPath = Path.Combine(outZipPath, $"{cleanFolder} {version}.zip");
            }
            else
            {
                string releasesDir = Path.Combine(fullModDir, "releases");
                Directory.CreateDirectory(releasesDir);
                outZipPath = Path.Combine(releasesDir, $"{cleanFolder} {version}.zip");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(outZipPath)!);
            if (File.Exists(outZipPath))
                File.Delete(outZipPath);

            // 读取 `sdv-project.json`（含 `sdv-project.local.json`）中的项目级自定义打包排除规则 `packExclude`
            var projCfg = ModDependencyResolver.LoadProjectConfig(fullModDir, includeLocalOverrides: true);
            var customExcludeRules = CompilePackExcludeRules(projCfg.PackExclude);
            var excludedByConfig = new List<string>();

            var filesToPack = new List<(string DiskPath, string ZipEntryPath)>();
            CollectPackableFiles(fullModDir, fullModDir, cleanFolder, outZipPath, customExcludeRules, filesToPack, excludedByConfig);

            using (var fs = new FileStream(outZipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                foreach (var item in filesToPack.OrderBy(f => f.ZipEntryPath, StringComparer.OrdinalIgnoreCase))
                {
                    if (Path.GetFileName(item.DiskPath).Equals("manifest.json", StringComparison.OrdinalIgnoreCase) &&
                        item.DiskPath.Equals(manifestPath, StringComparison.OrdinalIgnoreCase) &&
                        materializedManifestText != rawManifestText)
                    {
                        var mfEntry = archive.CreateEntry(item.ZipEntryPath, CompressionLevel.Optimal);
                        using var entryStream = mfEntry.Open();
                        using var sw = new StreamWriter(entryStream, new System.Text.UTF8Encoding(false));
                        sw.Write(materializedManifestText);
                        continue;
                    }
                    archive.CreateEntryFromFile(item.DiskPath, item.ZipEntryPath, CompressionLevel.Optimal);
                }
            }

            var zipInfo = new FileInfo(outZipPath);
            string sha256 = ComputeSha256Hex(outZipPath);

            return new ModPackageResult
            {
                Ok = true,
                UniqueId = uniqueId,
                ModName = modName,
                Version = version,
                ArchiveRootFolder = cleanFolder,
                OutputZip = outZipPath,
                ZipSizeBytes = zipInfo.Length,
                Sha256 = sha256,
                FileCount = filesToPack.Count,
                PackagedFiles = filesToPack.Select(f => f.ZipEntryPath).OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList(),
                ExcludedByConfig = excludedByConfig.Count > 0 ? excludedByConfig.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList() : null,
                Warnings = warnings
            };
        }

        private sealed class PackExcludeRule
        {
            public bool DirectoryOnly { get; init; }
            public bool HasSlash { get; init; }
            public string RawNormalized { get; init; } = string.Empty;
            public Regex Matcher { get; init; } = null!;
        }

        private static List<PackExcludeRule> CompilePackExcludeRules(IEnumerable<string>? patterns)
        {
            var rules = new List<PackExcludeRule>();
            if (patterns == null)
                return rules;

            foreach (var raw in patterns)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;
                string norm = raw.Trim().Replace('\\', '/');
                while (norm.StartsWith("./", StringComparison.Ordinal))
                    norm = norm.Substring(2);
                norm = norm.TrimStart('/');
                if (string.IsNullOrEmpty(norm))
                    continue;

                bool dirOnly = norm.EndsWith("/", StringComparison.Ordinal);
                if (dirOnly)
                    norm = norm.TrimEnd('/');
                if (string.IsNullOrEmpty(norm))
                    continue;

                bool hasSlash = norm.IndexOf('/') >= 0;
                rules.Add(new PackExcludeRule
                {
                    DirectoryOnly = dirOnly,
                    HasSlash = hasSlash,
                    RawNormalized = norm,
                    Matcher = BuildGlobRegex(norm)
                });
            }
            return rules;
        }

        private static Regex BuildGlobRegex(string glob)
        {
            var sb = new System.Text.StringBuilder("^");
            for (int i = 0; i < glob.Length; i++)
            {
                char c = glob[i];
                if (c == '*')
                {
                    if (i + 1 < glob.Length && glob[i + 1] == '*')
                    {
                        if (i + 2 < glob.Length && glob[i + 2] == '/')
                        {
                            sb.Append("(?:.*/)?");
                            i += 2;
                        }
                        else
                        {
                            sb.Append(".*");
                            i++;
                        }
                    }
                    else
                    {
                        sb.Append("[^/]*");
                    }
                }
                else if (c == '?')
                {
                    sb.Append("[^/]");
                }
                else
                {
                    sb.Append(Regex.Escape(c.ToString()));
                }
            }
            sb.Append('$');
            return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.Compiled);
        }

        private static bool MatchesPackExclude(string relPath, bool isDirectory, List<PackExcludeRule> rules)
        {
            if (rules.Count == 0)
                return false;

            string leaf = relPath.IndexOf('/') >= 0 ? relPath.Substring(relPath.LastIndexOf('/') + 1) : relPath;

            foreach (var rule in rules)
            {
                if (rule.DirectoryOnly)
                {
                    if (isDirectory)
                    {
                        if (rule.HasSlash ? rule.Matcher.IsMatch(relPath) : (rule.Matcher.IsMatch(relPath) || rule.Matcher.IsMatch(leaf)))
                            return true;
                    }
                    else
                    {
                        // 文件位于被排除目录前缀下（如 `wip/` 命中 `wip/a.png`）
                        if (relPath.StartsWith(rule.RawNormalized + "/", StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                    continue;
                }

                if (rule.HasSlash)
                {
                    if (rule.Matcher.IsMatch(relPath))
                        return true;
                    if (!isDirectory && relPath.StartsWith(rule.RawNormalized + "/", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                else
                {
                    if (rule.Matcher.IsMatch(relPath) || rule.Matcher.IsMatch(leaf))
                        return true;
                }
            }
            return false;
        }

        private static void CollectPackableFiles(
            string modRoot,
            string currentDir,
            string archiveRootName,
            string outputZipFullPath,
            List<PackExcludeRule> customExcludeRules,
            List<(string DiskPath, string ZipEntryPath)> dest,
            List<string> excludedByConfig)
        {
            foreach (var file in Directory.GetFiles(currentDir))
            {
                if (Path.GetFullPath(file).Equals(outputZipFullPath, StringComparison.OrdinalIgnoreCase))
                    continue;

                string fileName = Path.GetFileName(file);
                string ext = Path.GetExtension(file);
                if (fileName.IndexOf(".old_locked_", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    fileName.EndsWith(".hotreload_latest", StringComparison.OrdinalIgnoreCase) ||
                    ExcludedFileNames.Contains(fileName) ||
                    ExcludedExtensions.Contains(ext))
                {
                    continue;
                }

                string rel = file.Substring(modRoot.Length).TrimStart('\\', '/').Replace('\\', '/');
                if (MatchesPackExclude(rel, isDirectory: false, customExcludeRules))
                {
                    excludedByConfig.Add(rel);
                    continue;
                }

                dest.Add((file, $"{archiveRootName}/{rel}"));
            }

            foreach (var sub in Directory.GetDirectories(currentDir))
            {
                string dirName = Path.GetFileName(sub);
                if (dirName.StartsWith(".", StringComparison.Ordinal) || ExcludedDirectories.Contains(dirName))
                    continue;

                string relDir = sub.Substring(modRoot.Length).TrimStart('\\', '/').Replace('\\', '/');
                if (MatchesPackExclude(relDir, isDirectory: true, customExcludeRules))
                {
                    excludedByConfig.Add(relDir + "/");
                    continue;
                }

                CollectPackableFiles(modRoot, sub, archiveRootName, outputZipFullPath, customExcludeRules, dest, excludedByConfig);
            }
        }

        /// <summary>
        /// 为 Nexus Mods / Vortex / 跨平台玩家生成纯 ASCII 英文压缩包顶层目录名：
        /// 例如 `"Sample Mod (示例模组·演示版)"` -> 提取英文前缀 `"Sample Mod"`；
        /// 若 `Name` 为纯中文（如 `"示例模组"`），自动取 `UniqueID` 后半段 `"SampleMod"`，彻底杜绝海外系统解压乱码。
        /// </summary>
        public static string ResolveAsciiArchiveFolderName(string modName, string uniqueId, string fullModDir)
        {
            string asciiFromName = ExtractCleanAsciiTitle(modName);
            if (asciiFromName.Length >= 3)
                return asciiFromName;

            if (!string.IsNullOrWhiteSpace(uniqueId))
            {
                int dot = uniqueId.LastIndexOf('.');
                string tail = dot >= 0 && dot < uniqueId.Length - 1 ? uniqueId.Substring(dot + 1) : uniqueId;
                string asciiTail = ExtractCleanAsciiTitle(tail);
                if (asciiTail.Length >= 2)
                    return asciiTail;
            }

            string dirLeaf = ExtractCleanAsciiTitle(Path.GetFileName(fullModDir.TrimEnd('\\', '/')));
            return dirLeaf.Length >= 2 ? dirLeaf : "StardewMod";
        }

        private static string ExtractCleanAsciiTitle(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return string.Empty;

            // 先剥离带非 ASCII 字符的括号副标题，如 `(示例模组...)` 或 `（中文说明）`
            string noParens = Regex.Replace(raw, @"[\(\[\{（【][^)\]\}）】]*[^\x00-\x7F][^)\]\}）】]*[\)\]\}）】]", " ");
            var sb = new System.Text.StringBuilder(noParens.Length);
            foreach (char ch in noParens)
            {
                if (ch >= 32 && ch <= 126 && "<>:\"/\\|?*".IndexOf(ch) < 0)
                    sb.Append(ch);
                else
                    sb.Append(' ');
            }

            string collapsed = Regex.Replace(sb.ToString(), @"\s+", " ").Trim(' ', '-', '_', '.', '(', ')', '[', ']');
            return collapsed;
        }

        private static string SanitizeFileName(string raw)
        {
            string cleaned = Regex.Replace(raw.Trim(), @"[<>:""/\\|?*]+", "").Trim();
            return Regex.Replace(cleaned, @"\s+", " ");
        }

        internal static string ComputeSha256Hex(string path)
        {
            using var sha = SHA256.Create();
            using var fs = File.OpenRead(path);
            byte[] hash = sha.ComputeHash(fs);
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }

        private static string? GetStringProp(JsonElement root, string name)
        {
            foreach (var p in root.EnumerateObject())
            {
                if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                    return p.Value.GetString();
            }
            return null;
        }
    }
}
