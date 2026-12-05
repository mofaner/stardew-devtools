using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using SdvKb.Daemon;

namespace SdvKb.Build
{
    public sealed class NexusPublishOptions
    {
        public string ZipPath { get; set; } = string.Empty;
        public string? OptionalModDir { get; set; }
        public string? ExplicitApiKey { get; set; }
        public string? ApiBaseOverride { get; set; }
        public string? ExplicitNexusModId { get; set; }
        public string? ExplicitFileId { get; set; }
        public string? VersionOverride { get; set; }
        public string? DisplayFileName { get; set; }
        public string? FileDescription { get; set; }
        public string? Changelog { get; set; }
        public string Category { get; set; } = "main"; // main | optional | miscellaneous | update
        public string GameDomain { get; set; } = "stardewvalley";
        public bool ArchiveExistingFile { get; set; } = true;
        public bool UpdateModVersion { get; set; } = true;
        public bool CreateNewFileChain { get; set; }
        public bool DryRun { get; set; }
        public bool ForceSameVersion { get; set; }
    }

    public sealed class NexusPublishResult
    {
        public bool Ok { get; set; }
        public bool DryRun { get; set; }
        public string GameDomain { get; set; } = "stardewvalley";
        public string NexusModId { get; set; } = string.Empty;
        public string GlobalModId { get; set; } = string.Empty;
        public string RemoteModName { get; set; } = string.Empty;
        public string RemoteModStatus { get; set; } = string.Empty;
        public string? RemotePreviousModVersion { get; set; }
        public string? TargetFileId { get; set; }
        public string? PreviousFileVersion { get; set; }
        public string TargetAction { get; set; } = string.Empty; // update_existing_file_chain | create_first_mod_file
        public string PublishedVersion { get; set; } = string.Empty;
        public string DisplayFileName { get; set; } = string.Empty;
        public string Category { get; set; } = "main";
        public bool ArchivedPreviousFile { get; set; }
        public bool UpdatedModPageVersion { get; set; }
        public bool ChangelogSubmitted { get; set; }
        public string? CreatedVersionId { get; set; }
        public string? UploadId { get; set; }
        public string ModPageUrl { get; set; } = string.Empty;
        public string ApiKeySource { get; set; } = string.Empty;
        public ModPackageResult? Package { get; set; }
    }

    /// <summary>
    /// 通过 Nexus Mods 官方公开 Upload API v3 (`https://api.nexusmods.com/v3`，与官方 GitHub Action `Nexus-Mods/upload-action` 同源接口)
    /// 实现已建页模组的 `1 -> N` 免浏览器、免人机验证一键直传更新：
    ///
    /// 【设计原则：纯 `.zip` 原样直传，绝不二次触发编译或静态检查】：
    /// - 构建与静态校验归属 `sdv-dev build` / `check` / `pack`；`publish` 只接收已经准备好的 `.zip` 成品包并原封不动上传；
    /// - 直接从 `.zip` 包内的 `manifest.json` 只读提取 `"UpdateKeys": ["Nexus:56176"]`、`"Version"`、`"Name"` 与顶层目录名，无需依赖源码目录或游戏目录；
    /// - 自动换取 v3 全局 `mod_id`、自动定位当前 `main` 主文件更新链 `file_id`（无主文件时自动回退 `POST /mod-files` 创建首包）；
    /// - 走 S3 预签名分片上传 (`/uploads/multipart` -> `PUT` 分片取 `ETag` -> XML 合并 -> `/finalise` -> 轮询 `available`)；
    /// - 调 `POST /mod-files/{file_id}/versions` 发布新版本、默认归档旧版 (`archive_existing_file: true`) 并同步更新主页版本号 (`update_mod_version: true`)；
    /// - 若提供了 `--changelog` / `--changelog-file`，同步写入 `/mods/{global_mod_id}/changelogs`。
    /// </summary>
    public static class NexusPublisher
    {
        public const int MaxDescriptionLength = 255;

        private static readonly JsonDocumentOptions JsoncReadOpts = new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        private sealed class ZipManifestCandidate
        {
            public string EntryPath { get; init; } = string.Empty;
            public int Depth { get; init; }
            public string TopFolder { get; init; } = string.Empty;
            public string UniqueId { get; init; } = string.Empty;
            public string ModName { get; init; } = string.Empty;
            public string Version { get; init; } = string.Empty;
            public string? NexusId { get; init; }
            public bool IsContentPack { get; init; }
        }

        public static string MaskApiKey(string? key)
        {
            if (string.IsNullOrWhiteSpace(key))
                return "(not set)";
            string trimmed = key!.Trim();
            if (trimmed.Length <= 8)
                return new string('*', trimmed.Length);
            return $"{trimmed.Substring(0, 4)}...{trimmed.Substring(trimmed.Length - 4)} (len={trimmed.Length})";
        }

        public static string BuildMissingZipErrorMessage(string? candidateModDir)
        {
            string? latestZip = null;
            if (!string.IsNullOrWhiteSpace(candidateModDir) && Directory.Exists(candidateModDir))
            {
                string relDir = Path.Combine(Path.GetFullPath(candidateModDir!), "releases");
                if (Directory.Exists(relDir))
                {
                    latestZip = Directory.GetFiles(relDir, "*.zip", SearchOption.TopDirectoryOnly)
                        .OrderByDescending(File.GetLastWriteTimeUtc)
                        .FirstOrDefault();
                }
            }

            if (!string.IsNullOrEmpty(latestZip))
            {
                return $"`sdv-dev publish` requires an explicit `.zip` archive (`sdv-dev publish \"{latestZip}\"` or `--zip <Archive.zip>`) " +
                       "and does not re-run build or static checks. Pass that `.zip` directly, or run `sdv-dev pack` first if you need a fresh archive.";
            }

            return "`sdv-dev publish` requires an explicit `.zip` archive (`sdv-dev publish <Archive.zip>` or `--zip <Archive.zip>`) " +
                   "and does not re-run build or static checks. Build your archive first (e.g. `sdv-dev pack <ModDir>`), then pass the generated `.zip` to `sdv-dev publish`.";
        }

        private static string? TryExtractNexusIdFromJsonRoot(JsonElement root)
        {
            foreach (var p in root.EnumerateObject())
            {
                if (!p.Name.Equals("UpdateKeys", StringComparison.OrdinalIgnoreCase) || p.Value.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var item in p.Value.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                        continue;
                    string raw = item.GetString()?.Trim() ?? string.Empty;
                    var m = Regex.Match(raw, @"^Nexus\s*:\s*(\d+)", RegexOptions.IgnoreCase);
                    if (m.Success)
                    {
                        string num = m.Groups[1].Value;
                        if (long.TryParse(num, out long parsed) && parsed > 0)
                            return num;
                    }
                }
            }
            return null;
        }

        private static string? GetCaseInsensitiveString(JsonElement root, string propName)
        {
            foreach (var p in root.EnumerateObject())
            {
                if (p.Name.Equals(propName, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                    return p.Value.GetString();
            }
            return null;
        }

        private static bool HasCaseInsensitiveProperty(JsonElement root, string propName)
        {
            foreach (var p in root.EnumerateObject())
            {
                if (p.Name.Equals(propName, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind != JsonValueKind.Null)
                    return true;
            }
            return false;
        }

        private static string? TryExtractNexusIdFromDiskManifest(string? modDir)
        {
            if (string.IsNullOrWhiteSpace(modDir))
                return null;
            string manifestPath = Path.Combine(Path.GetFullPath(modDir!), "manifest.json");
            if (!File.Exists(manifestPath))
                return null;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8), JsoncReadOpts);
                return TryExtractNexusIdFromJsonRoot(doc.RootElement);
            }
            catch
            {
                return null;
            }
        }

        private static (ModPackageResult PackageInfo, string? DetectedNexusId) InspectPrebuiltZipArchive(
            string rawZipPath,
            string? versionOverride,
            string? optionalModDir)
        {
            if (string.IsNullOrWhiteSpace(rawZipPath))
                throw new ArgumentException(BuildMissingZipErrorMessage(optionalModDir));

            string fullZipPath = Path.GetFullPath(rawZipPath);
            if (Directory.Exists(fullZipPath))
                throw new ArgumentException(BuildMissingZipErrorMessage(fullZipPath));

            if (!File.Exists(fullZipPath))
                throw new FileNotFoundException($"Archive `{fullZipPath}` does not exist.");

            var fileEntries = new List<string>();
            var topFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var manifests = new List<ZipManifestCandidate>();

            using (var zip = ZipFile.OpenRead(fullZipPath))
            {
                foreach (var entry in zip.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name))
                        continue;

                    string norm = entry.FullName.Replace('\\', '/').TrimStart('/');
                    if (string.IsNullOrEmpty(norm))
                        continue;

                    fileEntries.Add(norm);
                    string[] parts = norm.Split('/', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2)
                        topFolders.Add(parts[0]);

                    if (entry.Name.Equals("manifest.json", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            using var s = entry.Open();
                            using var sr = new StreamReader(s, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                            string rawJson = sr.ReadToEnd();
                            using var doc = JsonDocument.Parse(rawJson, JsoncReadOpts);
                            var root = doc.RootElement;
                            if (root.ValueKind == JsonValueKind.Object)
                            {
                                manifests.Add(new ZipManifestCandidate
                                {
                                    EntryPath = norm,
                                    Depth = parts.Length,
                                    TopFolder = parts.Length >= 2 ? parts[0] : string.Empty,
                                    UniqueId = GetCaseInsensitiveString(root, "UniqueID")?.Trim() ?? string.Empty,
                                    ModName = GetCaseInsensitiveString(root, "Name")?.Trim() ?? string.Empty,
                                    Version = GetCaseInsensitiveString(root, "Version")?.Trim() ?? string.Empty,
                                    NexusId = TryExtractNexusIdFromJsonRoot(root),
                                    IsContentPack = HasCaseInsensitiveProperty(root, "ContentPackFor")
                                });
                            }
                        }
                        catch
                        {
                            // Ignore malformed secondary manifest if another valid manifest exists
                        }
                    }
                }
            }

            if (fileEntries.Count == 0)
                throw new InvalidDataException($"Archive `{fullZipPath}` contains 0 files.");

            var primary = manifests
                .OrderBy(m => string.IsNullOrEmpty(m.NexusId) ? 1 : 0)
                .ThenBy(m => m.Depth)
                .ThenBy(m => m.IsContentPack ? 1 : 0)
                .ThenBy(m => m.EntryPath, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();

            string zipStem = Path.GetFileNameWithoutExtension(fullZipPath);
            string uniqueId = primary?.UniqueId ?? string.Empty;
            string modName = !string.IsNullOrWhiteSpace(primary?.ModName) ? primary!.ModName : zipStem;

            string? resolvedVer = !string.IsNullOrWhiteSpace(versionOverride)
                ? versionOverride!.Trim()
                : primary?.Version;

            if (!string.IsNullOrWhiteSpace(resolvedVer) &&
                (resolvedVer!.IndexOf("REPLACE_ME_WITH_VERSION", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 resolvedVer.IndexOf("%ProjectVersion%", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 resolvedVer.Contains("$(")))
            {
                throw new InvalidOperationException(
                    $"`manifest.json` inside `{Path.GetFileName(fullZipPath)}` still has unexpanded version placeholder `{resolvedVer}`. " +
                    "Re-package the mod properly (e.g. `sdv-dev pack`) or pass `--version <SemVer>` explicitly.");
            }

            if (string.IsNullOrWhiteSpace(resolvedVer))
            {
                var verMatch = Regex.Match(zipStem, @"\b(\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?)\b");
                if (verMatch.Success)
                    resolvedVer = verMatch.Groups[1].Value;
            }

            if (string.IsNullOrWhiteSpace(resolvedVer))
            {
                throw new InvalidOperationException(
                    $"Could not determine release version from `{Path.GetFileName(fullZipPath)}`. Pass `--version <SemVer>` explicitly.");
            }

            string archiveRootFolder;
            string singleTop = topFolders.Count == 1 ? topFolders.First() : (primary?.TopFolder ?? string.Empty);
            if (!string.IsNullOrWhiteSpace(singleTop) && singleTop.All(ch => ch >= 32 && ch <= 126))
            {
                archiveRootFolder = singleTop;
            }
            else
            {
                archiveRootFolder = ModPackager.ResolveAsciiArchiveFolderName(
                    modName,
                    uniqueId,
                    !string.IsNullOrWhiteSpace(singleTop) ? singleTop : zipStem);
            }

            var fi = new FileInfo(fullZipPath);
            fileEntries.Sort(StringComparer.OrdinalIgnoreCase);

            var packInfo = new ModPackageResult
            {
                Ok = true,
                UniqueId = uniqueId,
                ModName = modName,
                Version = resolvedVer!,
                ArchiveRootFolder = archiveRootFolder,
                OutputZip = fullZipPath,
                ZipSizeBytes = fi.Length,
                Sha256 = ModPackager.ComputeSha256Hex(fullZipPath),
                FileCount = fileEntries.Count,
                PackagedFiles = fileEntries
            };

            string? detectedNexusId = primary?.NexusId
                ?? manifests.Select(m => m.NexusId).FirstOrDefault(id => !string.IsNullOrEmpty(id))
                ?? TryExtractNexusIdFromDiskManifest(optionalModDir);

            return (packInfo, detectedNexusId);
        }

        public static NexusPublishResult PublishUpdate(NexusPublishOptions opts)
        {
            string category = NormalizeCategory(opts.Category);
            if (!string.IsNullOrEmpty(opts.FileDescription) && opts.FileDescription!.Length > MaxDescriptionLength)
            {
                throw new ArgumentException(
                    $"`--description` is {opts.FileDescription.Length} characters, exceeding Nexus API v3's {MaxDescriptionLength}-character limit. " +
                    "Use `--description` for a short file summary and `--changelog` / `--changelog-file` for full release notes.");
            }

            // Step 1: Read metadata directly from the specified `.zip` archive (zero re-compilation, zero static checks!)
            var (packRes, detectedNexusId) = InspectPrebuiltZipArchive(opts.ZipPath, opts.VersionOverride, opts.OptionalModDir);
            string zipPath = packRes.OutputZip;
            string targetVersion = packRes.Version;

            var (apiKey, keySource) = KbConfig.ResolveNexusApiKey(opts.ExplicitApiKey);
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                throw new InvalidOperationException(
                    "Nexus Mods Personal API Key is not configured. Save it once via `sdv-dev publish --set-key <YOUR_PERSONAL_API_KEY>` " +
                    "(from Nexus Mods -> Site Preferences -> API Access -> Personal API Key), or set `NEXUS_API_KEY`.");
            }

            string? nexusModId = !string.IsNullOrWhiteSpace(opts.ExplicitNexusModId)
                ? opts.ExplicitNexusModId!.Trim()
                : detectedNexusId;

            if (string.IsNullOrWhiteSpace(nexusModId))
            {
                throw new InvalidOperationException(
                    $"Could not find a valid `\"Nexus:<ModId>\"` entry in `manifest.json -> UpdateKeys` inside `{Path.GetFileName(zipPath)}` " +
                    "(e.g. `\"UpdateKeys\": [\"Nexus:56176\"]`). Add its numeric ID to `UpdateKeys` before packing, or pass `--nexus-id <id>`.");
            }

            if (!Regex.IsMatch(nexusModId!, @"^\d+$") || nexusModId == "0")
                throw new ArgumentException($"Invalid numeric Nexus mod ID `{nexusModId}`.");

            string apiBase = (!string.IsNullOrWhiteSpace(opts.ApiBaseOverride)
                ? opts.ApiBaseOverride!.Trim()
                : (Environment.GetEnvironmentVariable("NEXUSMODS_API_BASE")?.Trim() ?? "https://api.nexusmods.com/v3")).TrimEnd('/');
            using var apiHttp = CreateNexusApiClient(apiKey!);
            using var s3Http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };

            // Step 2: Query mod metadata (`GET /games/{game_domain}/mods/{game_scoped_id}`) -> obtain v3 global `mod_id` & `main_file_version`
            using JsonDocument modDoc = SendApiJson(apiHttp, HttpMethod.Get, $"{apiBase}/games/{Uri.EscapeDataString(opts.GameDomain)}/mods/{Uri.EscapeDataString(nexusModId)}", null);
            JsonElement modData = GetDataRoot(modDoc.RootElement);

            string globalModId = GetRequiredString(modData, "id", "Mod.id");
            string remoteModName = GetOptionalString(modData, "name") ?? packRes.ModName;
            string remoteStatus = GetOptionalString(modData, "status") ?? "unknown";
            string? remoteModVer = GetOptionalString(modData, "version");

            // Step 3: Auto-resolve target `file_id` update chain (unless `--file-id` or `--new-file` was specified)
            string? targetFileId = !string.IsNullOrWhiteSpace(opts.ExplicitFileId) ? opts.ExplicitFileId!.Trim() : null;
            string? previousFileVersion = null;
            string? existingChainName = null;

            if (string.IsNullOrEmpty(targetFileId) && !opts.CreateNewFileChain && category == "main")
            {
                if (modData.TryGetProperty("main_file_version", out var mfv) && mfv.ValueKind == JsonValueKind.Object)
                {
                    string? mainVerId = GetOptionalString(mfv, "id");
                    if (!string.IsNullOrWhiteSpace(mainVerId))
                    {
                        using JsonDocument verDoc = SendApiJson(apiHttp, HttpMethod.Get, $"{apiBase}/mod-file-versions/{Uri.EscapeDataString(mainVerId!)}", null);
                        JsonElement verData = GetDataRoot(verDoc.RootElement);
                        previousFileVersion = GetOptionalString(verData, "version");
                        if (verData.TryGetProperty("file", out var fileObj) && fileObj.ValueKind == JsonValueKind.Object)
                        {
                            targetFileId = GetOptionalString(fileObj, "id");
                            existingChainName = GetOptionalString(fileObj, "name");
                        }
                    }
                }

                // Fallback: inspect `/mods/{id}/files` if `main_file_version` was null (e.g., pending scan or unpublished page)
                if (string.IsNullOrEmpty(targetFileId))
                {
                    using JsonDocument filesDoc = SendApiJson(apiHttp, HttpMethod.Get, $"{apiBase}/mods/{Uri.EscapeDataString(globalModId)}/files", null);
                    JsonElement filesData = GetDataRoot(filesDoc.RootElement);
                    if (filesData.TryGetProperty("mod_files", out var mfArr) && mfArr.ValueKind == JsonValueKind.Array)
                    {
                        JsonElement? bestActive = null;
                        DateTime bestTime = DateTime.MinValue;
                        foreach (var mf in mfArr.EnumerateArray())
                        {
                            bool isActive = mf.TryGetProperty("is_active", out var actEl) && actEl.ValueKind == JsonValueKind.True;
                            if (!isActive)
                                continue;
                            DateTime uploadedAt = DateTime.MinValue;
                            string? ts = GetOptionalString(mf, "last_file_uploaded_at");
                            if (!string.IsNullOrEmpty(ts))
                                DateTime.TryParse(ts, out uploadedAt);
                            if (bestActive == null || uploadedAt >= bestTime)
                            {
                                bestActive = mf;
                                bestTime = uploadedAt;
                            }
                        }

                        if (bestActive.HasValue)
                        {
                            targetFileId = GetOptionalString(bestActive.Value, "id");
                            existingChainName = GetOptionalString(bestActive.Value, "name");
                        }
                    }
                }
            }

            if (!opts.ForceSameVersion &&
                !string.IsNullOrEmpty(targetFileId) &&
                !string.IsNullOrEmpty(previousFileVersion) &&
                string.Equals(previousFileVersion, targetVersion, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Remote Nexus file chain (file_id={targetFileId}) on `Nexus:{nexusModId}` is already at version `{previousFileVersion}`. " +
                    "Bump `\"Version\"` in `manifest.json` (or `.csproj`) before publishing, or pass `--force` to upload the same version string anyway.");
            }

            string displayFileName = ResolveDisplayFileName(opts.DisplayFileName, existingChainName, previousFileVersion, packRes.ArchiveRootFolder, targetVersion);
            bool willArchiveOld = !string.IsNullOrEmpty(targetFileId) && opts.ArchiveExistingFile && category == "main";
            bool willUpdateModVer = opts.UpdateModVersion && category == "main";
            string modPageUrl = $"https://www.nexusmods.com/{opts.GameDomain}/mods/{nexusModId}";

            var result = new NexusPublishResult
            {
                Ok = true,
                DryRun = opts.DryRun,
                GameDomain = opts.GameDomain,
                NexusModId = nexusModId,
                GlobalModId = globalModId,
                RemoteModName = remoteModName,
                RemoteModStatus = remoteStatus,
                RemotePreviousModVersion = remoteModVer,
                TargetFileId = targetFileId,
                PreviousFileVersion = previousFileVersion,
                TargetAction = !string.IsNullOrEmpty(targetFileId) ? "update_existing_file_chain" : "create_first_mod_file",
                PublishedVersion = targetVersion,
                DisplayFileName = displayFileName,
                Category = category,
                ArchivedPreviousFile = willArchiveOld,
                UpdatedModPageVersion = willUpdateModVer,
                ModPageUrl = modPageUrl,
                ApiKeySource = keySource,
                Package = packRes
            };

            if (opts.DryRun)
                return result;

            // Step 4: Initiate multipart upload (`POST /uploads/multipart`)
            long fileSizeBytes = new FileInfo(zipPath).Length;
            string zipFileName = Path.GetFileName(zipPath);
            if (fileSizeBytes >= 10 * 1024 * 1024)
            {
                WorkerDaemonServer.EmitStreamingProgress(
                    $"[sdv-dev publish] Uploading `{zipFileName}` ({Math.Round(fileSizeBytes / (1024.0 * 1024.0), 1)} MB) to Nexus:{nexusModId} ({remoteModName})...");
            }

            using JsonDocument initDoc = SendApiJson(apiHttp, HttpMethod.Post, $"{apiBase}/uploads/multipart", new
            {
                filename = zipFileName,
                size_bytes = fileSizeBytes.ToString()
            });
            JsonElement initData = GetDataRoot(initDoc.RootElement);
            string uploadId = GetRequiredString(initData, "id", "uploads/multipart.id");
            string completePresignedUrl = GetRequiredString(initData, "complete_presigned_url", "complete_presigned_url");
            long partSizeBytes = ParseLongFlexible(initData, "part_size_bytes", fallback: Math.Max(5 * 1024 * 1024L, fileSizeBytes));

            var partUrls = new List<string>();
            if (initData.TryGetProperty("part_presigned_urls", out var urlsEl) && urlsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var u in urlsEl.EnumerateArray())
                {
                    string? urlStr = u.GetString();
                    if (!string.IsNullOrWhiteSpace(urlStr))
                        partUrls.Add(urlStr!);
                }
            }
            if (partUrls.Count == 0)
                throw new InvalidOperationException("Nexus API `/uploads/multipart` returned 0 `part_presigned_urls`.");

            // Step 5: Upload file chunks to S3 presigned URLs & collect ETags
            var uploadedParts = UploadMultipartChunksToPresignedUrls(s3Http, zipPath, partUrls, partSizeBytes);

            // Step 6: Complete S3 multipart assembly (`POST complete_presigned_url` with XML) & call `/uploads/{id}/finalise`
            CompleteMultipartXml(s3Http, completePresignedUrl, uploadedParts);
            using (SendApiJson(apiHttp, HttpMethod.Post, $"{apiBase}/uploads/{Uri.EscapeDataString(uploadId)}/finalise", null)) { }

            // Step 7: Poll `GET /uploads/{id}` until `state == "available"`
            WaitForUploadAvailable(apiHttp, apiBase, uploadId);
            result.UploadId = uploadId;

            // Step 8: Attach finalised upload as new version on existing file chain (`POST /mod-files/{id}/versions`) or create first file (`POST /mod-files`)
            if (!string.IsNullOrEmpty(targetFileId))
            {
                var versionBody = new Dictionary<string, object?>
                {
                    ["upload_id"] = uploadId,
                    ["name"] = displayFileName,
                    ["version"] = targetVersion,
                    ["file_category"] = category,
                    ["archive_existing_file"] = willArchiveOld,
                    ["update_mod_version"] = willUpdateModVer
                };
                if (!string.IsNullOrWhiteSpace(opts.FileDescription))
                    versionBody["description"] = opts.FileDescription!.Trim();

                using JsonDocument createVerDoc = SendApiJson(
                    apiHttp,
                    HttpMethod.Post,
                    $"{apiBase}/mod-files/{Uri.EscapeDataString(targetFileId!)}/versions",
                    versionBody);
                JsonElement verCreatedData = GetDataRoot(createVerDoc.RootElement);
                if (verCreatedData.TryGetProperty("version", out var vNode) && vNode.ValueKind == JsonValueKind.Object)
                    result.CreatedVersionId = GetOptionalString(vNode, "id");
            }
            else
            {
                var newFileBody = new Dictionary<string, object?>
                {
                    ["upload_id"] = uploadId,
                    ["mod_id"] = globalModId,
                    ["name"] = displayFileName,
                    ["version"] = targetVersion,
                    ["file_category"] = category,
                    ["primary_mod_manager_download"] = category == "main",
                    ["allow_mod_manager_download"] = true,
                    ["show_requirements_pop_up"] = false,
                    ["update_mod_version"] = willUpdateModVer
                };
                if (!string.IsNullOrWhiteSpace(opts.FileDescription))
                    newFileBody["description"] = opts.FileDescription!.Trim();

                using JsonDocument createFileDoc = SendApiJson(apiHttp, HttpMethod.Post, $"{apiBase}/mod-files", newFileBody);
                JsonElement fileCreatedData = GetDataRoot(createFileDoc.RootElement);
                if (fileCreatedData.TryGetProperty("file", out var fNode) && fNode.ValueKind == JsonValueKind.Object)
                    result.TargetFileId = GetOptionalString(fNode, "id");
                if (fileCreatedData.TryGetProperty("version", out var vNode) && vNode.ValueKind == JsonValueKind.Object)
                    result.CreatedVersionId = GetOptionalString(vNode, "id");
            }

            // Step 9: Push changelog entry (`POST /mods/{id}/changelogs`) if provided
            if (!string.IsNullOrWhiteSpace(opts.Changelog))
            {
                string cleanChangelog = opts.Changelog!.Replace("\r\n", "\n").Trim();
                if (cleanChangelog.Length > 0)
                {
                    using (SendApiJson(
                        apiHttp,
                        HttpMethod.Post,
                        $"{apiBase}/mods/{Uri.EscapeDataString(globalModId)}/changelogs",
                        new
                        {
                            version = targetVersion,
                            changelog = cleanChangelog
                        }))
                    {
                    }
                    result.ChangelogSubmitted = true;
                }
            }

            return result;
        }

        private static string ResolveDisplayFileName(
            string? explicitDisplayName,
            string? existingChainName,
            string? previousFileVersion,
            string archiveRootFolder,
            string targetVersion)
        {
            if (!string.IsNullOrWhiteSpace(explicitDisplayName))
                return explicitDisplayName!.Trim();

            if (!string.IsNullOrWhiteSpace(existingChainName))
            {
                string chain = existingChainName!.Trim();
                // 若原文件链标题里带有旧版本号（如 `Lumina Valley 4.0.0`），自动替换为新版本号；若本身是固定名（如 `Lumina Valley`），保持原名一致！
                if (!string.IsNullOrWhiteSpace(previousFileVersion) &&
                    chain.IndexOf(previousFileVersion!, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return Regex.Replace(chain, Regex.Escape(previousFileVersion!), targetVersion, RegexOptions.IgnoreCase);
                }
                return chain;
            }

            return archiveRootFolder;
        }

        private static string NormalizeCategory(string? raw)
        {
            string c = (raw ?? "main").Trim().ToLowerInvariant();
            return c switch
            {
                "main" => "main",
                "optional" or "opt" => "optional",
                "misc" or "miscellaneous" => "miscellaneous",
                "update" => "update",
                _ => throw new ArgumentException($"Unsupported Nexus file category `{raw}` (expected `main`, `optional`, or `miscellaneous`).")
            };
        }

        private static List<(int PartNumber, string ETag)> UploadMultipartChunksToPresignedUrls(
            HttpClient s3Http,
            string zipPath,
            List<string> partUrls,
            long partSizeBytes)
        {
            var results = new List<(int PartNumber, string ETag)>(partUrls.Count);
            using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            long totalLen = fs.Length;

            for (int i = 0; i < partUrls.Count; i++)
            {
                int partNum = i + 1;
                long offset = i * partSizeBytes;
                int bytesToRead = (int)Math.Min(partSizeBytes, Math.Max(0L, totalLen - offset));
                byte[] buffer = new byte[bytesToRead];
                fs.Seek(offset, SeekOrigin.Begin);
                int readTotal = 0;
                while (readTotal < bytesToRead)
                {
                    int r = fs.Read(buffer, readTotal, bytesToRead - readTotal);
                    if (r <= 0) break;
                    readTotal += r;
                }

                string? etag = null;
                Exception? lastErr = null;
                for (int attempt = 1; attempt <= 3; attempt++)
                {
                    try
                    {
                        using var req = new HttpRequestMessage(HttpMethod.Put, partUrls[i]);
                        var content = new ByteArrayContent(buffer, 0, readTotal);
                        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                        content.Headers.ContentLength = readTotal;
                        req.Content = content;

                        using var resp = s3Http.SendAsync(req).GetAwaiter().GetResult();
                        if (!resp.IsSuccessStatusCode)
                        {
                            string body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                            throw new InvalidOperationException($"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}: {body}");
                        }

                        etag = resp.Headers.ETag?.Tag;
                        if (string.IsNullOrEmpty(etag) && resp.Headers.TryGetValues("ETag", out var rawEtags))
                            etag = rawEtags.FirstOrDefault();

                        if (string.IsNullOrWhiteSpace(etag))
                            throw new InvalidOperationException($"Part {partNum} upload returned no `ETag` header.");

                        etag = etag!.Trim().Trim('"');
                        break;
                    }
                    catch (Exception ex)
                    {
                        lastErr = ex;
                        if (attempt < 3)
                            Thread.Sleep(500 * attempt);
                    }
                }

                if (string.IsNullOrEmpty(etag))
                    throw new InvalidOperationException($"Failed uploading multipart chunk {partNum}/{partUrls.Count}: {lastErr?.Message}", lastErr);

                results.Add((partNum, etag!));
                if (partUrls.Count > 1)
                {
                    WorkerDaemonServer.EmitStreamingProgress($"[sdv-dev publish] Uploaded chunk {partNum}/{partUrls.Count} ({readTotal} bytes)");
                }
            }

            return results;
        }

        private static void CompleteMultipartXml(HttpClient s3Http, string completeUrl, List<(int PartNumber, string ETag)> parts)
        {
            var sb = new StringBuilder();
            sb.AppendLine("<CompleteMultipartUpload>");
            foreach (var p in parts.OrderBy(x => x.PartNumber))
            {
                sb.AppendLine("  <Part>");
                sb.AppendLine($"    <PartNumber>{p.PartNumber}</PartNumber>");
                sb.AppendLine($"    <ETag>{System.Security.SecurityElement.Escape(p.ETag)}</ETag>");
                sb.AppendLine("  </Part>");
            }
            sb.Append("</CompleteMultipartUpload>");

            using var req = new HttpRequestMessage(HttpMethod.Post, completeUrl)
            {
                Content = new StringContent(sb.ToString(), Encoding.UTF8, "application/xml")
            };
            using var resp = s3Http.SendAsync(req).GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode)
            {
                string errText = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                throw new InvalidOperationException($"Failed to complete multipart upload (HTTP {(int)resp.StatusCode}): {errText}");
            }
        }

        private static void WaitForUploadAvailable(HttpClient apiHttp, string apiBase, string uploadId)
        {
            int pollDelayMs = int.TryParse(Environment.GetEnvironmentVariable("NEXUSMODS_POLL_MS"), out int customMs) && customMs > 10
                ? customMs
                : 1500;

            for (int attempt = 0; attempt < 60; attempt++)
            {
                using JsonDocument doc = SendApiJson(apiHttp, HttpMethod.Get, $"{apiBase}/uploads/{Uri.EscapeDataString(uploadId)}", null);
                JsonElement data = GetDataRoot(doc.RootElement);
                string state = GetOptionalString(data, "state") ?? "unknown";
                if (state.Equals("available", StringComparison.OrdinalIgnoreCase))
                    return;

                if (state.Equals("failed", StringComparison.OrdinalIgnoreCase) ||
                    state.Equals("rejected", StringComparison.OrdinalIgnoreCase) ||
                    state.Equals("error", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Nexus upload `{uploadId}` entered terminal failure state `{state}`.");
                }

                if (attempt >= 3 && attempt % 3 == 0)
                {
                    WorkerDaemonServer.EmitStreamingProgress($"[sdv-dev publish] Waiting for Nexus upload scan/verification (state={state})...");
                }
                int sleepMs = Math.Min((int)(pollDelayMs * Math.Pow(1.35, Math.Min(attempt, 8))), 12000);
                Thread.Sleep(sleepMs);
            }

            throw new TimeoutException($"Timed out waiting for Nexus upload `{uploadId}` to become `available`.");
        }

        private static HttpClient CreateNexusApiClient(string apiKey)
        {
            string ver = typeof(NexusPublisher).Assembly.GetName().Version?.ToString(3) ?? "1.5.0";
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            client.DefaultRequestHeaders.Add("apikey", apiKey);
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"stardew-devtools/{ver} (Nexus-Mods-API-v3)");
            return client;
        }

        private static JsonDocument SendApiJson(HttpClient apiHttp, HttpMethod method, string url, object? jsonBody)
        {
            using var req = new HttpRequestMessage(method, url);
            if (jsonBody != null)
            {
                string payload = JsonSerializer.Serialize(jsonBody, new JsonSerializerOptions
                {
                    DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
                });
                req.Content = new StringContent(payload, new UTF8Encoding(false), "application/json");
            }

            using var resp = apiHttp.SendAsync(req).GetAwaiter().GetResult();
            string respText = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();

            if (!resp.IsSuccessStatusCode)
            {
                int code = (int)resp.StatusCode;
                string hint = code switch
                {
                    401 or 403 => " (Check that your Nexus Personal API Key is valid and your account owns/manages this mod page)",
                    404 => " (Mod or file ID not found on Nexus Mods — verify `\"Nexus:<id>\"` in `manifest.json`)",
                    422 => " (Validation error from Nexus API v3 — check version/category/description constraints)",
                    _ => string.Empty
                };
                throw new InvalidOperationException($"Nexus API v3 `{method.Method} {url}` failed with HTTP {code}{hint}: {respText}");
            }

            return string.IsNullOrWhiteSpace(respText)
                ? JsonDocument.Parse("{}")
                : JsonDocument.Parse(respText);
        }

        private static JsonElement GetDataRoot(JsonElement root)
        {
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object)
                return d;
            return root;
        }

        private static string GetRequiredString(JsonElement obj, string propName, string label)
        {
            string? v = GetOptionalString(obj, propName);
            if (string.IsNullOrWhiteSpace(v))
                throw new InvalidDataException($"Nexus API v3 response missing expected field `{label}`.");
            return v!;
        }

        private static string? GetOptionalString(JsonElement obj, string propName)
        {
            if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(propName, out var el))
            {
                if (el.ValueKind == JsonValueKind.String)
                    return el.GetString();
                if (el.ValueKind == JsonValueKind.Number)
                    return el.GetRawText();
            }
            return null;
        }

        private static long ParseLongFlexible(JsonElement obj, string propName, long fallback)
        {
            if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(propName, out var el))
            {
                if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long lv))
                    return lv;
                if (el.ValueKind == JsonValueKind.String && long.TryParse(el.GetString(), out long sv))
                    return sv;
            }
            return fallback;
        }
    }
}
