using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using SdvKb.Database;

namespace SdvKb
{
    /// <summary>
    /// `sdv-dev` CLI 主入口与声明式命令注册表。
    /// 每条命令自描述唯一规范参数集合（无重复同义词、无短参数别名），由统一入口强制校验并限定同命令作用域内的模糊纠错。
    /// </summary>
    public static partial class CliApp
    {
        private sealed class CommandSpec
        {
            public string Name { get; }
            public Func<string[], KbDatabase?, int> Handler { get; }
            public string[] ValueOptions { get; }
            public string[] BooleanFlags { get; }
            public string[] OptionalValueOptions { get; }
            public bool CustomOptionValidation { get; }
            public bool AllowPositional { get; }
            public string? UnexpectedPositionalHint { get; }

            public CommandSpec(
                string name,
                Func<string[], KbDatabase?, int> handler,
                string[]? valueOptions = null,
                string[]? booleanFlags = null,
                string[]? optionalValueOptions = null,
                bool customOptionValidation = false,
                bool allowPositional = true,
                string? unexpectedPositionalHint = null)
            {
                Name = name;
                Handler = handler;
                ValueOptions = valueOptions ?? Array.Empty<string>();
                BooleanFlags = booleanFlags ?? Array.Empty<string>();
                OptionalValueOptions = optionalValueOptions ?? Array.Empty<string>();
                CustomOptionValidation = customOptionValidation;
                AllowPositional = allowPositional;
                UnexpectedPositionalHint = unexpectedPositionalHint;
            }
        }

        private static readonly Dictionary<string, CommandSpec> Commands = BuildCommandRegistry();

        private static Dictionary<string, CommandSpec> BuildCommandRegistry()
        {
            var specs = new CommandSpec[]
            {
                // 1. 知识检索与源码检视
                new("sync", (a, _) => RunSync(a),
                    valueOptions: new[] { "--game-path", "--db", "--docs-out" },
                    booleanFlags: new[] { "--unpack", "--offline", "--docs-only" },
                    allowPositional: false),
                new("status", RunStatus,
                    valueOptions: new[] { "--game-path", "--db" },
                    allowPositional: false),
                new("api", RunApiSearch,
                    valueOptions: new[] { "--kind", "--asm", "--limit", "--db" },
                    booleanFlags: new[] { "--json" }),
                new("decompile", RunDecompile,
                    valueOptions: new[] { "--lines", "--game-path", "--grep", "--context" },
                    booleanFlags: new[] { "--full" }),
                new("schema", RunSchema,
                    valueOptions: new[] { "--limit", "--db" },
                    booleanFlags: new[] { "--list", "--json" }),
                new("data", RunData,
                    valueOptions: new[] { "--asset", "--limit", "--db" },
                    booleanFlags: new[] { "--list", "--json" }),
                new("doc", RunDocs,
                    valueOptions: new[] { "--cat", "--limit", "--db" },
                    booleanFlags: new[] { "--list", "--json" }),

                // 2. 工程构建、着色器编译、依赖管理、静态体检与发版
                new("deps", (a, _) => RunDeps(a), customOptionValidation: true),
                new("new", (a, _) => RunNewMod(a),
                    valueOptions: new[] { "--name", "--author", "--out" }),
                new("gen-gmcm", (a, _) => RunGenGmcm(a),
                    valueOptions: new[] { "--config" }),
                new("shader", (a, _) => RunShaderCompile(a),
                    valueOptions: new[] { "--out", "--defines" },
                    booleanFlags: new[] { "--debug", "--force" }),
                new("check", (a, _) => RunCheck(a),
                    valueOptions: new[] { "--game-path" },
                    booleanFlags: new[] { "--json" }),
                new("build", (a, _) => RunBuild(a),
                    valueOptions: new[] { "--game-path", "--mods-path" },
                    booleanFlags: new[] { "--deploy" }),
                new("pack", (a, _) => RunPack(a),
                    valueOptions: new[] { "--out" }),
                new("publish", (a, _) => RunPublish(a),
                    valueOptions: new[]
                    {
                        "--set-key", "--api-key",
                        "--nexus-id", "--file-id", "--version",
                        "--file-name", "--description", "--changelog", "--changelog-file",
                        "--category"
                    },
                    booleanFlags: new[]
                    {
                        "--key-status", "--clear-key",
                        "--no-archive", "--no-update-version", "--new-file",
                        "--dry-run", "--force"
                    }),

                // 3. 地图、精灵图与贴图工具链
                new("tilesheet", (a, _) => RunTilesheet(a),
                    valueOptions: new[] { "--game-path", "--out", "--tile-size", "--zoom" },
                    booleanFlags: new[] { "--grid" }),
                new("sprite", (a, _) => RunSprite(a),
                    valueOptions: new[] { "--game-path", "--out", "--preset", "--cell", "--zoom" },
                    booleanFlags: new[] { "--no-bbox" }),
                new("map", (a, _) => RunMap(a), customOptionValidation: true),

                // 4. 实机自动化控制、免重启热更/调参、视觉验证与性能探针
                new("live", (a, _) => RunLiveStatus(a),
                    valueOptions: new[] { "--instance" },
                    allowPositional: false),
                new("saves", (_, _) => RunSaves(), allowPositional: false),
                new("window", (a, _) => RunWindowControl(a),
                    valueOptions: new[] { "--mode", "--vsync", "--size", "--instance" },
                    booleanFlags: new[] { "--show", "--background", "--no-console", "--show-console", "--focus", "--maximize" },
                    allowPositional: false),
                new("start", (a, _) => RunStart(a),
                    valueOptions: new[]
                    {
                        "--game-path", "--save", "--project", "--mods-path",
                        "--extra-mods", "--timeout", "--idle-timeout",
                        "--window-mode", "--vsync", "--size"
                    },
                    booleanFlags: new[]
                    {
                        "--reset-test-world", "--background", "--show-console", "--focus", "--hold", "--maximize"
                    },
                    allowPositional: false),
                new("restart", (a, _) => RunRestart(a),
                    valueOptions: new[]
                    {
                        "--game-path", "--project", "--save", "--mods-path",
                        "--extra-mods", "--timeout", "--idle-timeout",
                        "--window-mode", "--vsync", "--size"
                    },
                    booleanFlags: new[]
                    {
                        "--reset-test-world", "--force",
                        "--focus", "--background", "--show-console", "--hold", "--maximize"
                    },
                    allowPositional: false),
                new("reload", (a, _) => RunReload(a),
                    valueOptions: new[] { "--game-path", "--project", "--id", "--assets", "--tier", "--out", "--instance" },
                    booleanFlags: new[] { "--assets-only", "--reload-map", "--force", "--dry-run" },
                    allowPositional: false,
                    unexpectedPositionalHint: "Pass `--project <ModDir>` or `--id <ModId>`."),
                new("config", (a, _) => RunModConfig(a),
                    valueOptions: new[] { "--get", "--instance" },
                    booleanFlags: new[] { "--reset", "--no-save" }),
                new("screenshot", (a, _) => RunScreenshot(a),
                    valueOptions: new[]
                    {
                        "--mode", "--out", "--scale", "--zoom", "--screen", "--instance",
                        "--ab-compare", "--interval-ticks", "--pan",
                        "--at", "--time", "--weather", "--season", "--flash", "--tour", "--tour-file", "--settle-ticks"
                    },
                    booleanFlags: new[] { "--ui-overlay", "--godmode" },
                    optionalValueOptions: new[] { "--burst" },
                    allowPositional: false,
                    unexpectedPositionalHint: "Use `--out <shot.png>`."),
                new("env", (a, _) => RunEnv(a),
                    valueOptions: new[]
                    {
                        "--season", "--day", "--year", "--time",
                        "--weather", "--flash", "--money", "--friendship", "--add-item",
                        "--mail", "--advance-days", "--zoom", "--screen", "--instance"
                    },
                    allowPositional: false),
                new("input", (a, _) => RunInput(a),
                    valueOptions: new[]
                    {
                        "--hold", "--press", "--move", "--aim-tile",
                        "--click", "--scroll",
                        "--ticks", "--interval-ticks", "--settle-ticks",
                        "--out", "--screen", "--instance"
                    },
                    booleanFlags: new[] { "--gamepad" },
                    allowPositional: false,
                    unexpectedPositionalHint: "Use `--press <Seq>` or `--hold <Buttons>` (add `--gamepad` for controller mode)."),
                new("warp", (a, _) => RunWarp(a),
                    valueOptions: new[] { "--facing", "--screen", "--instance" },
                    booleanFlags: new[] { "--allow-events", "--no-bypass-festival" }),
                new("wait", (a, _) => RunWait(a),
                    valueOptions: new[] { "--ticks", "--screen", "--instance" },
                    booleanFlags: new[] { "--until-ready" },
                    allowPositional: false,
                    unexpectedPositionalHint: "Use `--ticks <N>` or `--until-ready`."),
                new("eval", (a, _) => RunEval(a),
                    valueOptions: new[] { "--game-path", "--file", "--code", "--screen", "--instance" },
                    booleanFlags: new[] { "--stdin" },
                    allowPositional: false,
                    unexpectedPositionalHint: "Pass inline C# via `--code \"<C#>\"`, or use `--file` / `--stdin`."),
                new("cmd", (a, _) => RunConsoleCmd(a), customOptionValidation: true),
                new("player", (a, _) => RunPlayer(a),
                    valueOptions: new[] { "--speed", "--screen", "--instance" },
                    booleanFlags: new[] { "--heal" },
                    optionalValueOptions: new[] { "--godmode" },
                    allowPositional: false),
                new("ui", (a, _) => RunUi(a),
                    valueOptions: new[] { "--id", "--match", "--response", "--xy", "--screen", "--instance" },
                    booleanFlags: new[] { "--close" },
                    allowPositional: false),
                new("logs", (a, _) => RunLogs(a),
                    valueOptions: new[] { "--level", "--tail", "--instance" },
                    allowPositional: false),
                new("menu", (a, _) => RunMenu(a),
                    valueOptions: new[] { "--instance" },
                    allowPositional: false),
                new("stop", (a, _) => RunStop(a),
                    valueOptions: new[] { "--instance" },
                    booleanFlags: new[] { "--force" },
                    allowPositional: false),
                new("bench", (a, _) => RunBench(a),
                    valueOptions: new[] { "--ticks", "--walk-dir", "--zoom", "--screen", "--instance", "--ab" },
                    booleanFlags: new[] { "--godmode", "--uncapped" },
                    allowPositional: false),
                new("profile", (a, _) => RunProfile(a),
                    valueOptions: new[] { "--mode", "--seconds", "--top", "--instance" },
                    allowPositional: false),
                new("asset", (a, _) => RunAsset(a),
                    valueOptions: new[] { "--key", "--out", "--limit", "--instance" },
                    booleanFlags: new[] { "--cp-trace" }),
                new("harmony", (a, _) => RunHarmony(a),
                    valueOptions: new[] { "--mod", "--limit", "--instance" },
                    booleanFlags: new[] { "--il" }),

                // 5. 高级专项
                new("checkpoint", (a, _) => RunCheckpoint(a),
                    booleanFlags: new[] { "--force" }),
                new("event-play", (a, _) => RunEventPlay(a),
                    valueOptions: new[] { "--script", "--file", "--screen", "--instance" },
                    booleanFlags: new[] { "--skip", "--step", "--keep-seen", "--stdin" }),
                new("schedule-check", (a, _) => RunScheduleCheck(a),
                    valueOptions: new[] { "--key", "--instance" }),
                new("mp", (a, _) => RunMultiplayer(a), customOptionValidation: true),
                new("interact", (a, _) => RunInteract(a),
                    valueOptions: new[] { "--place", "--drop-in", "--use-tool", "--power", "--screen", "--instance" },
                    booleanFlags: new[] { "--no-move", "--right-click" })
            };

            var dict = new Dictionary<string, CommandSpec>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in specs)
                dict[s.Name] = s;
            return dict;
        }

        public static int Run(string[] args, KbDatabase? sharedDb = null)
        {
            if (args.Length == 0 ||
                string.Equals(args[0], "-h", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(args[0], "--help", StringComparison.OrdinalIgnoreCase))
            {
                PrintHelp(null);
                return 0;
            }

            if (string.Equals(args[0], "-v", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(args[0], "--version", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Length > 1)
                    throw new ArgumentException($"Unexpected argument `{args[1]}` for `sdv-dev {args[0]}`.");
                string ver = typeof(CliApp).Assembly.GetName().Version?.ToString(3) ?? "1.9.0";
                Console.WriteLine($"sdv-dev {ver}");
                return 0;
            }

            string cmd = args[0].ToLowerInvariant();
            string[] rest = args.Skip(1).ToArray();

            if (cmd == "help")
            {
                PrintHelp(rest.Length > 0 ? string.Join(" ", rest) : null);
                return 0;
            }

            if (HasFlag(rest, "-h", "--help"))
            {
                if (cmd == "map" && rest.Length > 0 && !rest[0].StartsWith("-", StringComparison.Ordinal))
                    PrintHelp($"map {rest[0]}");
                else
                    PrintHelp(cmd);
                return 0;
            }

            if (!Commands.TryGetValue(cmd, out var spec))
                return UnknownCommand(cmd);

            if (!spec.CustomOptionValidation)
            {
                EnsureCommandOptions(
                    cmd,
                    rest,
                    spec.ValueOptions,
                    spec.BooleanFlags,
                    spec.OptionalValueOptions,
                    spec.AllowPositional,
                    spec.UnexpectedPositionalHint);
            }

            return spec.Handler(rest, sharedDb);
        }

        private static T WithDatabase<T>(KbConfig cfg, KbDatabase? sharedDb, Func<KbDatabase, T> fn)
        {
            if (sharedDb != null &&
                Path.GetFullPath(cfg.DbPath).Equals(Path.GetFullPath(sharedDb.DbPath), StringComparison.OrdinalIgnoreCase))
            {
                return fn(sharedDb);
            }

            EnsureDbInitialized(cfg);
            using var db = new KbDatabase(cfg.DbPath);
            return fn(db);
        }

        private static void EnsureDbInitialized(KbConfig cfg)
        {
            if (!File.Exists(cfg.DbPath))
                throw new InvalidOperationException($"Knowledge base not found at `{cfg.DbPath}`. Run `sdv-dev sync` first.");
        }

        private static void PrintJson<T>(T obj)
        {
            Console.WriteLine(JsonSerializer.Serialize(obj, JsonDefaults.Pretty));
        }

        private static int UnknownCommand(string cmd)
        {
            string? suggestion = FindBestCandidate(cmd, Commands.Keys);
            string hint = suggestion != null ? $" Did you mean `{suggestion}`?" : string.Empty;
            Console.Error.WriteLine($"Unknown subcommand: `{cmd}`.{hint} Run `sdv-dev help` to view all commands.");
            return 1;
        }

        /// <summary>
        /// 逐命令精确校验开关合法性、值选项必填值、重复选项与无位置参数命令的多余裸词：
        /// - <paramref name="valueOptions"/>：必须携带后置值的选项（自动跳过紧跟的值 token，防止 `--changelog "- Fixed..."` 被误判为未知开关；缺值或紧跟另一个开关直接报错）；
        /// - <paramref name="booleanFlags"/>：纯布尔开关；
        /// - <paramref name="optionalValueOptions"/>：既可作纯布尔也可带值的开关（如 `--burst [4]`、`--godmode [off]`）；
        /// - <paramref name="allowPositional"/>：为 `false` 时拒绝任何多余裸位置参数，杜绝忘写 `--` 被静默吞掉。
        /// </summary>
        private static void EnsureCommandOptions(
            string cmd,
            string[] args,
            string[]? valueOptions = null,
            string[]? booleanFlags = null,
            string[]? optionalValueOptions = null,
            bool allowPositional = true,
            string? unexpectedPositionalHint = null)
        {
            var valSet = new HashSet<string>(valueOptions ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            var optValSet = new HashSet<string>(optionalValueOptions ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            var allowed = new HashSet<string>(valSet, StringComparer.OrdinalIgnoreCase);
            if (booleanFlags != null)
            {
                foreach (var bf in booleanFlags)
                    allowed.Add(bf);
            }
            foreach (var ov in optValSet)
                allowed.Add(ov);

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (!LooksLikeOptionToken(a))
                {
                    if (!allowPositional)
                    {
                        string hint = !string.IsNullOrWhiteSpace(unexpectedPositionalHint)
                            ? $" {unexpectedPositionalHint}"
                            : $" Run `sdv-dev {cmd} --help` to view valid options.";
                        throw new ArgumentException($"Unexpected positional argument `{a}` for `sdv-dev {cmd}`.{hint}");
                    }
                    continue;
                }

                if (!allowed.Contains(a))
                {
                    string hint = BuildOptionSuggestionHint(a, allowed);
                    throw new ArgumentException($"Unknown option `{a}` for `sdv-dev {cmd}`.{hint} Run `sdv-dev {cmd} --help` to view valid options.");
                }

                if (!seen.Add(a))
                {
                    throw new ArgumentException($"Duplicate option `{a}` for `sdv-dev {cmd}`.");
                }

                if (valSet.Contains(a))
                {
                    if (i + 1 >= args.Length)
                    {
                        throw new ArgumentException($"Option `{a}` requires a value for `sdv-dev {cmd}`.");
                    }
                    if (allowed.Contains(args[i + 1]))
                    {
                        throw new ArgumentException($"Option `{a}` requires a value before `{args[i + 1]}` for `sdv-dev {cmd}`.");
                    }
                    // 禁止将空白字符串当“未传参”静默忽略（例如 `--tour "   "`、`--weather "   "`、`--screen ""`）
                    if (string.IsNullOrWhiteSpace(args[i + 1]))
                    {
                        throw new ArgumentException($"Option `{a}` requires a non-empty value for `sdv-dev {cmd}`.");
                    }
                    i++;
                }
                else if (optValSet.Contains(a) && i + 1 < args.Length && !LooksLikeOptionToken(args[i + 1]))
                {
                    if (string.IsNullOrWhiteSpace(args[i + 1]))
                    {
                        throw new ArgumentException($"Option `{a}` received an empty value for `sdv-dev {cmd}`; omit the value to use its default.");
                    }
                    i++;
                }
            }
        }

        private static bool LooksLikeOptionToken(string token)
        {
            if (string.IsNullOrEmpty(token) || token.Length == 1 || token[0] != '-' || char.IsWhiteSpace(token[1]))
                return false;
            return !double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
        }

        private static bool TryGetOptionalSwitchValue(string[] args, string name, out string? value)
        {
            value = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (!args[i].Equals(name, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (i + 1 < args.Length && !LooksLikeOptionToken(args[i + 1]))
                    value = args[i + 1];
                return true;
            }
            return false;
        }

        private static string BuildOptionSuggestionHint(string unknownOpt, IEnumerable<string> candidates)
        {
            string? fuzzy = FindBestCandidate(unknownOpt, candidates.Where(c => c.Length >= 3));
            return fuzzy != null ? $" Did you mean `{fuzzy}`?" : string.Empty;
        }

        private static string? FindBestCandidate(string input, IEnumerable<string> candidates)
        {
            string normIn = input.Trim().ToLowerInvariant().TrimStart('-');
            if (normIn.Length == 0)
                return null;

            string? best = null;
            int bestScore = int.MaxValue;

            foreach (var cand in candidates)
            {
                string normCand = cand.Trim().ToLowerInvariant().TrimStart('-');
                if (normCand.Length == 0)
                    continue;

                if (normCand.Contains(normIn, StringComparison.Ordinal) || normIn.Contains(normCand, StringComparison.Ordinal))
                {
                    int lenDiff = Math.Abs(normCand.Length - normIn.Length);
                    if (lenDiff < bestScore)
                    {
                        bestScore = lenDiff;
                        best = cand;
                    }
                    continue;
                }

                int dist = ComputeLevenshteinDistance(normIn, normCand);
                int threshold = normIn.Length <= 4 ? 1 : (normIn.Length <= 7 ? 2 : 3);
                if (dist <= threshold && dist < bestScore)
                {
                    bestScore = dist;
                    best = cand;
                }
            }

            return best;
        }

        private static int ComputeLevenshteinDistance(string a, string b)
        {
            int n = a.Length, m = b.Length;
            int[,] dp = new int[n + 1, m + 1];
            for (int i = 0; i <= n; i++) dp[i, 0] = i;
            for (int j = 0; j <= m; j++) dp[0, j] = j;
            for (int i = 1; i <= n; i++)
            {
                for (int j = 1; j <= m; j++)
                {
                    int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    dp[i, j] = Math.Min(Math.Min(dp[i - 1, j] + 1, dp[i, j - 1] + 1), dp[i - 1, j - 1] + cost);
                }
            }
            return dp[n, m];
        }

        private static bool HasFlag(string[] args, params string[] names) =>
            args.Any(a => names.Any(n => a.Equals(n, StringComparison.OrdinalIgnoreCase)));

        private static string? GetOption(string[] args, params string[] names)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (names.Any(n => args[i].Equals(n, StringComparison.OrdinalIgnoreCase)))
                    return args[i + 1];
            }
            return null;
        }

        private static int GetIntOption(string[] args, string name, int defaultValue, int minValue = 1, int? maxValue = null)
        {
            int? parsed = GetOptionalIntOption(args, name, minValue, maxValue);
            return parsed ?? defaultValue;
        }

        private static int? GetOptionalIntOption(string[] args, string name, int? minValue = null, int? maxValue = null)
        {
            string? val = GetOption(args, name);
            if (val == null)
                return null;
            if (!int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ||
                (minValue.HasValue && parsed < minValue.Value) ||
                (maxValue.HasValue && parsed > maxValue.Value))
            {
                string rangeHint = (minValue, maxValue) switch
                {
                    (int min, int max) => $"integer in {min}..{max}",
                    (int min, null) => min == 1 ? "positive integer (>= 1)" : $"integer >= {min}",
                    (null, int max) => $"integer <= {max}",
                    _ => "integer"
                };
                throw new ArgumentException($"Invalid `{name} {val}` (expected {rangeHint}).");
            }
            return parsed;
        }

        private static float? GetOptionalFloatOption(string[] args, string name, float? minValue = null, float? maxValue = null, bool exclusiveMin = false)
        {
            string? val = GetOption(args, name);
            if (val == null)
                return null;
            if (!float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed) ||
                float.IsNaN(parsed) || float.IsInfinity(parsed) ||
                (minValue.HasValue && (exclusiveMin ? parsed <= minValue.Value : parsed < minValue.Value)) ||
                (maxValue.HasValue && parsed > maxValue.Value))
            {
                string rangeHint = (minValue, maxValue) switch
                {
                    (float min, float max) => $"number in {min.ToString(CultureInfo.InvariantCulture)}..{max.ToString(CultureInfo.InvariantCulture)}",
                    (float min, null) => exclusiveMin
                        ? $"number > {min.ToString(CultureInfo.InvariantCulture)}"
                        : $"number >= {min.ToString(CultureInfo.InvariantCulture)}",
                    _ => "number"
                };
                throw new ArgumentException($"Invalid `{name} {val}` (expected {rangeHint}).");
            }
            return parsed;
        }

        private static double? GetOptionalDoubleOption(string[] args, string name, double? minValue = null, double? maxValue = null, bool exclusiveMin = false)
        {
            string? val = GetOption(args, name);
            if (val == null)
                return null;
            if (!double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) ||
                double.IsNaN(parsed) || double.IsInfinity(parsed) ||
                (minValue.HasValue && (exclusiveMin ? parsed <= minValue.Value : parsed < minValue.Value)) ||
                (maxValue.HasValue && parsed > maxValue.Value))
            {
                string rangeHint = minValue.HasValue
                    ? (exclusiveMin ? $"number > {minValue.Value.ToString(CultureInfo.InvariantCulture)}" : $"number >= {minValue.Value.ToString(CultureInfo.InvariantCulture)}")
                    : "number";
                throw new ArgumentException($"Invalid `{name} {val}` (expected {rangeHint}).");
            }
            return parsed;
        }

        private static List<string> GetPositionalList(string[] args, params string[] optionsWithValues)
        {
            var optSet = new HashSet<string>(optionsWithValues, StringComparer.OrdinalIgnoreCase);
            var parts = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (optSet.Contains(a))
                {
                    i++;
                    continue;
                }
                if (LooksLikeOptionToken(a))
                    continue;
                parts.Add(a);
            }
            return parts;
        }

        private static string GetPositionalQuery(string[] args, params string[] optionsWithValues) =>
            string.Join(" ", GetPositionalList(args, optionsWithValues)).Trim();

        private static List<string> ParseCsvList(string? raw) =>
            string.IsNullOrWhiteSpace(raw)
                ? new List<string>()
                : raw!.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();

        private static string? ValidateScreenOption(string? raw, bool allowAll = false)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            string norm = raw!.Trim().ToLowerInvariant();
            if (norm == "host" || norm == "farmhand")
                return norm;
            if (allowAll && norm == "all")
                return "all";
            if (int.TryParse(norm, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx) && idx >= 0 && idx <= 3)
                return idx.ToString(CultureInfo.InvariantCulture);
            string expected = allowAll
                ? "`host`, `farmhand`, `all`, or a screen index `0..3`"
                : "`host`, `farmhand`, or a screen index `0..3`";
            throw new ArgumentException($"Invalid `--screen {raw}` (expected {expected}).");
        }

        private static string? ValidateInstanceOption(string? raw, bool allowAll = false)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            string norm = raw!.Trim().ToLowerInvariant();
            if (allowAll && norm == "all")
                return "all";
            return SdvKb.Live.BridgeClient.NormalizeInstanceName(norm);
        }

        private static string? NormalizeWeatherOption(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            string norm = raw!.Trim().ToLowerInvariant();
            return norm switch
            {
                "sun" => "Sun",
                "rain" => "Rain",
                "storm" => "Storm",
                "wind" => "Wind",
                "snow" => "Snow",
                "greenrain" => "GreenRain",
                _ => throw new ArgumentException($"Invalid `--weather {raw}` (expected `sun`, `rain`, `storm`, `wind`, `snow`, or `greenrain`).")
            };
        }

        private static string? NormalizeFlashOption(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            string trimmed = raw!.Trim();
            if (trimmed.Equals("off", StringComparison.OrdinalIgnoreCase))
                return "off";
            if (float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && !float.IsNaN(v) && !float.IsInfinity(v) && v >= 0f)
                return v.ToString(CultureInfo.InvariantCulture);
            throw new ArgumentException($"Invalid `--flash {raw}` (expected `0..1` e.g. `0.95`, or `off`).");
        }

        private static (int X, int Y)? ParsePoint2(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            var p = raw!.Split(',');
            if (p.Length == 2 &&
                int.TryParse(p[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int x) &&
                int.TryParse(p[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int y))
                return (x, y);
            return null;
        }

        private static (int X, int Y, int W, int H)? ParseRect4(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            var p = raw!.Split(',');
            if (p.Length == 4 &&
                int.TryParse(p[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int x) &&
                int.TryParse(p[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int y) &&
                int.TryParse(p[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int w) &&
                int.TryParse(p[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int h))
            {
                return (x, y, w, h);
            }
            return null;
        }
    }
}
