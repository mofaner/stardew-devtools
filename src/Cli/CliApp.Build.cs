using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using SdvKb.Build;
using SdvKb.Live;
using SdvKb.Project;
using SdvKb.Validation;

namespace SdvKb
{
    public static partial class CliApp
    {
        private static int RunDeps(string[] args)
        {
            if (args.Length == 0 || args[0].StartsWith("-", StringComparison.Ordinal))
            {
                EnsureCommandOptions("deps", args, new[] { "--project", "--game-path" }, new[] { "--offline" }, allowPositional: false);
                var cfg = KbConfig.Load(GetOption(args, "--game-path"));
                string project = GetOption(args, "--project") ?? Directory.GetCurrentDirectory();
                bool offline = HasFlag(args, "--offline");
                var resolved = ModDependencyResolver.ResolveProjectDependencies(project, cfg.GamePath, allowGitHubDownload: !offline);
                PrintJson(new
                {
                    ok = resolved.MissingRequired.Count == 0,
                    projectDir = resolved.ProjectDir,
                    modUniqueId = resolved.ModUniqueId,
                    resolvedPrerequisites = resolved.ResolvedMods.Select(m => new
                    {
                        uniqueId = m.UniqueId,
                        name = m.Name,
                        version = m.Version,
                        source = m.Source,
                        entryDll = m.EntryDllFullPath
                    }).ToList(),
                    compileReferenceDlls = resolved.CompileReferenceDlls,
                    missingRequired = resolved.MissingRequired,
                    missingOptional = resolved.MissingOptional,
                    notes = resolved.Notes
                });
                return resolved.MissingRequired.Count == 0 ? 0 : 1;
            }

            string sub = args[0].ToLowerInvariant();
            string[] subRest = args.Skip(1).ToArray();

            switch (sub)
            {
                case "list":
                {
                    EnsureCommandOptions("deps list", subRest, new[] { "--game-path" });
                    var cfg = KbConfig.Load(GetOption(subRest, "--game-path"));
                    string filter = GetPositionalQuery(subRest, "--game-path");
                    var availDict = ModDependencyResolver.ScanAvailableMods(cfg.GamePath);
                    string expanded = string.IsNullOrWhiteSpace(filter) ? "" : ModDependencyResolver.ExpandQueryAlias(filter, availDict);
                    var all = availDict.Values
                        .Where(m => string.IsNullOrWhiteSpace(filter) ||
                                    m.UniqueId.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    m.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    (!string.IsNullOrEmpty(expanded) && m.UniqueId.IndexOf(expanded, StringComparison.OrdinalIgnoreCase) >= 0))
                        .OrderBy(m => m.UniqueId, StringComparer.OrdinalIgnoreCase)
                        .Select(m => new
                        {
                            uniqueId = m.UniqueId,
                            name = m.Name,
                            version = m.Version,
                            hasDll = !string.IsNullOrEmpty(m.EntryDll),
                            source = m.Source,
                            directory = m.DirectoryPath
                        })
                        .ToList();
                    PrintJson(new { ok = true, count = all.Count, mods = all });
                    return 0;
                }

                case "add":
                {
                    EnsureCommandOptions(
                        "deps add",
                        subRest,
                        new[] { "--project", "--game-path", "--github", "--min-version" },
                        new[] { "--optional", "--no-ref" });
                    var cfg = KbConfig.Load(GetOption(subRest, "--game-path"));
                    string project = GetOption(subRest, "--project") ?? Directory.GetCurrentDirectory();
                    string target = GetPositionalQuery(subRest, "--project", "--game-path", "--github", "--min-version");
                    if (string.IsNullOrWhiteSpace(target))
                    {
                        PrintHelp("deps");
                        return 1;
                    }
                    bool optional = HasFlag(subRest, "--optional");
                    bool noRef = HasFlag(subRest, "--no-ref");
                    string? gh = GetOption(subRest, "--github");
                    string? minVer = GetOption(subRest, "--min-version");

                    var res = ModDependencyResolver.AddDependencyToProject(
                        project,
                        target,
                        cfg.GamePath,
                        isRequired: !optional,
                        referenceDll: !noRef,
                        explicitGitHubRepo: gh,
                        minVersionOverride: minVer);
                    PrintJson(res);
                    return 0;
                }

                case "remove":
                {
                    EnsureCommandOptions("deps remove", subRest, new[] { "--project", "--game-path" });
                    var cfg = KbConfig.Load(GetOption(subRest, "--game-path"));
                    string project = GetOption(subRest, "--project") ?? Directory.GetCurrentDirectory();
                    string target = GetPositionalQuery(subRest, "--project", "--game-path");
                    if (string.IsNullOrWhiteSpace(target))
                    {
                        PrintHelp("deps");
                        return 1;
                    }
                    PrintJson(ModDependencyResolver.RemoveDependencyFromProject(project, target, cfg.GamePath));
                    return 0;
                }

                case "api":
                {
                    EnsureCommandOptions("deps api", subRest, new[] { "--game-path", "--lines" });
                    var cfg = KbConfig.Load(GetOption(subRest, "--game-path"));
                    int maxLines = GetIntOption(subRest, "--lines", 260);
                    var pos = GetPositionalList(subRest, "--game-path", "--lines");
                    if (pos.Count == 0)
                    {
                        PrintHelp("deps");
                        return 1;
                    }
                    string modQuery = pos[0];
                    string? typeFilter = pos.Count > 1 ? string.Join(".", pos.Skip(1)) : null;
                    Console.WriteLine(ModDependencyResolver.InspectModProvidedApi(modQuery, cfg.GamePath, typeFilter, maxLines));
                    return 0;
                }

                default:
                    throw new ArgumentException($"Unknown `deps` subcommand `{sub}` (expected `list`, `add`, `remove`, `api`, or omit subcommand to resolve project dependencies). Run `sdv-dev help deps`.");
            }
        }

        private static int RunNewMod(string[] args)
        {
            string? name = GetOption(args, "--name");
            string author = GetOption(args, "--author") ?? "DevAuthor";
            string? outDir = GetOption(args, "--out");
            string type = GetPositionalQuery(args, "--name", "--author", "--out");

            if (string.IsNullOrWhiteSpace(type) || string.IsNullOrWhiteSpace(name))
            {
                PrintHelp("new");
                return 1;
            }

            string created = ModScaffolder.CreateModProject(type, name!, author, outDir);
            PrintJson(new { ok = true, template = type, projectDir = created });
            return 0;
        }

        private static int RunCheck(string[] args)
        {
            bool asJson = HasFlag(args, "--json");
            string? overrideGame = GetOption(args, "--game-path");
            string modPath = GetPositionalQuery(args, "--game-path");
            if (string.IsNullOrWhiteSpace(modPath))
                modPath = Directory.GetCurrentDirectory();

            var issues = ModValidator.ValidateModDirectory(modPath, overrideGame);
            if (asJson)
            {
                PrintJson(issues);
                return issues.Any(i => i.Severity == "ERROR") ? 1 : 0;
            }

            int errCount = issues.Count(i => i.Severity == "ERROR");
            int warnCount = issues.Count(i => i.Severity == "WARN");

            if (issues.Count == 0)
            {
                Console.WriteLine($"[PASS] `{modPath}` passed all static & 1.6 semantic checks (0 errors, 0 warnings).");
                return 0;
            }

            foreach (var issue in issues)
                Console.WriteLine($"[{issue.Severity}] {issue.File}: {issue.Message}");

            Console.WriteLine($"\nSummary: {errCount} error(s), {warnCount} warning(s).");
            return errCount > 0 ? 1 : 0;
        }

        private static int RunBuild(string[] args)
        {
            bool deploy = HasFlag(args, "--deploy");
            string? explicitModsRoot = GetOption(args, "--mods-path");
            if (!deploy && !string.IsNullOrWhiteSpace(explicitModsRoot))
            {
                throw new ArgumentException("`--mods-path` only applies when `--deploy` is specified.");
            }
            string modPath = GetPositionalQuery(args, "--game-path", "--mods-path");
            if (string.IsNullOrWhiteSpace(modPath))
                modPath = Directory.GetCurrentDirectory();

            var cfg = KbConfig.Load(GetOption(args, "--game-path"));

            string? targetModsRoot = explicitModsRoot;
            if (deploy && string.IsNullOrWhiteSpace(targetModsRoot))
            {
                // 隔离边界原则：`build --deploy` 绝不触碰正式端 `<GamePath>\Mods\`，默认仅部署至隔离测试目录 `isolated-mods`（或当前活跃自定义隔离目录）
                string gameModsDir = Path.Combine(cfg.GamePath, "Mods");
                string isoModsDir = ModDependencyResolver.DefaultIsolatedModsRoot;
                string activeModsDir = LiveGameController.GetActiveModsRoot(cfg.GamePath);
                bool activeIsRealMods = Path.GetFullPath(activeModsDir).TrimEnd('\\', '/')
                    .Equals(Path.GetFullPath(gameModsDir).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
                targetModsRoot = activeIsRealMods ? isoModsDir : activeModsDir;
            }

            var res = DotNet6ModCompiler.BuildAndOptionallyDeploy(
                modPath,
                cfg.GamePath,
                deploy,
                targetModsRoot,
                publicize: true);
            PrintJson(res);
            return res.Success ? 0 : 1;
        }

        private static int RunShaderCompile(string[] args)
        {
            string? outPath = GetOption(args, "--out");
            string? defines = GetOption(args, "--defines");
            bool debug = HasFlag(args, "--debug");
            bool force = HasFlag(args, "--force");
            string target = GetPositionalQuery(args, "--out", "--defines");

            if (string.IsNullOrWhiteSpace(target))
            {
                PrintHelp("shader");
                return 1;
            }

            if (Directory.Exists(target))
            {
                if (!string.IsNullOrWhiteSpace(outPath) ||
                    !string.IsNullOrWhiteSpace(defines) ||
                    debug)
                {
                    throw new ArgumentException("Options `--out`, `--defines`, and `--debug` only apply when compiling a single `.fx` file, not a project directory.");
                }
                var (allOk, compiled, errs) = ShaderCompiler.CompileAllInProject(target, forceRecompile: force);
                PrintJson(new
                {
                    ok = allOk,
                    projectDir = Path.GetFullPath(target),
                    compiledCount = compiled.Count,
                    compiledShaders = compiled,
                    errors = errs
                });
                return allOk ? 0 : 1;
            }

            var single = ShaderCompiler.CompileShaderFile(target, outPath, defines, debug, forceRecompile: force);
            PrintJson(single);
            return single.Success ? 0 : 1;
        }

        private static int RunGenGmcm(string[] args)
        {
            string? configFile = GetOption(args, "--config");
            string modPath = GetPositionalQuery(args, "--config");
            if (string.IsNullOrWhiteSpace(modPath))
                modPath = Directory.GetCurrentDirectory();

            var res = GmcmGenerator.GenerateForProject(modPath, configFile);
            PrintJson(res);
            return 0;
        }

        private static int RunPack(string[] args)
        {
            string? outZip = GetOption(args, "--out");
            string modPath = GetPositionalQuery(args, "--out");
            if (string.IsNullOrWhiteSpace(modPath))
                modPath = Directory.GetCurrentDirectory();

            var res = ModPackager.PackageMod(modPath, outZip, forceAsciiFolder: true);
            PrintJson(res);
            return res.Ok ? 0 : 1;
        }

        private static int RunPublish(string[] args)
        {
            string[] valOpts =
            {
                "--set-key", "--api-key",
                "--nexus-id", "--file-id", "--version",
                "--file-name", "--description", "--changelog", "--changelog-file",
                "--category"
            };

            if (args.Length == 0)
            {
                PrintHelp("publish");
                return 1;
            }

            string? setKey = GetOption(args, "--set-key");
            bool clearKey = HasFlag(args, "--clear-key");
            bool keyStatus = HasFlag(args, "--key-status");
            int keyOps = (!string.IsNullOrWhiteSpace(setKey) ? 1 : 0) + (clearKey ? 1 : 0) + (keyStatus ? 1 : 0);
            if (keyOps > 1)
            {
                throw new ArgumentException("`--set-key`, `--clear-key`, and `--key-status` are mutually exclusive.");
            }
            if (keyOps == 1)
            {
                string zipToken = GetPositionalQuery(args, valOpts);
                bool hasUploadOpts = !string.IsNullOrWhiteSpace(zipToken)
                    || GetOption(args, "--nexus-id") != null
                    || GetOption(args, "--file-id") != null
                    || GetOption(args, "--version") != null
                    || GetOption(args, "--file-name") != null
                    || GetOption(args, "--description") != null
                    || GetOption(args, "--changelog") != null
                    || GetOption(args, "--changelog-file") != null
                    || GetOption(args, "--category") != null
                    || HasFlag(args, "--no-archive", "--no-update-version", "--new-file", "--dry-run", "--force")
                    || (!keyStatus && GetOption(args, "--api-key") != null);
                if (hasUploadOpts)
                {
                    throw new ArgumentException("Key management options (`--set-key`, `--clear-key`, `--key-status`) cannot be combined with archive upload options.");
                }
            }

            if (!string.IsNullOrWhiteSpace(setKey))
            {
                KbConfig.SaveNexusApiKey(setKey);
                PrintJson(new
                {
                    ok = true,
                    action = "set_key",
                    keyConfigured = true,
                    keyMask = NexusPublisher.MaskApiKey(setKey),
                    configPath = KbConfig.ConfigFilePath
                });
                return 0;
            }

            if (clearKey)
            {
                KbConfig.SaveNexusApiKey(null);
                PrintJson(new
                {
                    ok = true,
                    action = "clear_key",
                    keyConfigured = false,
                    configPath = KbConfig.ConfigFilePath
                });
                return 0;
            }

            if (keyStatus)
            {
                var (resolvedKey, src) = KbConfig.ResolveNexusApiKey(GetOption(args, "--api-key"));
                PrintJson(new
                {
                    ok = true,
                    keyConfigured = !string.IsNullOrWhiteSpace(resolvedKey),
                    source = src,
                    keyMask = NexusPublisher.MaskApiKey(resolvedKey),
                    configPath = KbConfig.ConfigFilePath
                });
                return 0;
            }

            string zipPath = GetPositionalQuery(args, valOpts);
            if (string.IsNullOrWhiteSpace(zipPath))
            {
                throw new ArgumentException(NexusPublisher.BuildMissingZipErrorMessage(Directory.GetCurrentDirectory()));
            }

            string? changelog = GetOption(args, "--changelog");
            string? changelogFile = GetOption(args, "--changelog-file");
            if (!string.IsNullOrWhiteSpace(changelog) && !string.IsNullOrWhiteSpace(changelogFile))
            {
                throw new ArgumentException("`--changelog` cannot be combined with `--changelog-file`.");
            }
            if (!string.IsNullOrWhiteSpace(changelogFile))
            {
                if (!File.Exists(changelogFile!))
                    throw new FileNotFoundException($"Changelog file not found: `{changelogFile}`.");
                changelog = File.ReadAllText(changelogFile!, Encoding.UTF8);
            }

            string? explicitFileId = GetOption(args, "--file-id");
            bool createNewFileChain = HasFlag(args, "--new-file");
            bool noArchive = HasFlag(args, "--no-archive");
            if (!string.IsNullOrWhiteSpace(explicitFileId) && createNewFileChain)
            {
                throw new ArgumentException("`--file-id` cannot be combined with `--new-file`.");
            }
            if (createNewFileChain && noArchive)
            {
                throw new ArgumentException("`--no-archive` cannot be combined with `--new-file`.");
            }

            var pubOpts = new NexusPublishOptions
            {
                ZipPath = zipPath,
                ExplicitApiKey = GetOption(args, "--api-key"),
                ExplicitNexusModId = GetOption(args, "--nexus-id"),
                ExplicitFileId = explicitFileId,
                VersionOverride = GetOption(args, "--version"),
                DisplayFileName = GetOption(args, "--file-name"),
                FileDescription = GetOption(args, "--description"),
                Changelog = changelog,
                Category = GetOption(args, "--category") ?? "main",
                GameDomain = "stardewvalley",
                ArchiveExistingFile = !noArchive,
                UpdateModVersion = !HasFlag(args, "--no-update-version"),
                CreateNewFileChain = createNewFileChain,
                DryRun = HasFlag(args, "--dry-run"),
                ForceSameVersion = HasFlag(args, "--force")
            };

            var res = NexusPublisher.PublishUpdate(pubOpts);
            PrintJson(res);
            return res.Ok ? 0 : 1;
        }
    }
}
