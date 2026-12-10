using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace SdvDevClient
{
    /// <summary>
    /// Zero-NuGet-dependency thin CLI launcher (`sdv-dev.exe`).
    /// Forwards commands over a binary Named Pipe to the 10-minute auto-idle warm worker (`sdv-dev-worker.exe`),
    /// captures piped stdin for `eval --stdin`, and automatically shuts down the daemon before `sync` or `daemon-stop`.
    /// </summary>
    internal static class ClientProgram
    {
        private const string ProtocolMagic = "SDVD4";
        private const int StaleDaemonExitCode = -32099;
        private const int BusyFallbackExitCode = -32098;
        private const byte FrameFinalResult = 0;
        private const byte FrameProgressStderr = 1;
        private const byte FrameAccepted = 2;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetConsoleOutputCP(uint wCodePageID);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetConsoleCP(uint wCodePageID);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetStdHandle(int nStdHandle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern unsafe bool GetCurrentConsoleFontEx(IntPtr hConsoleOutput, int bMaximumWindow, ref CONSOLE_FONT_INFOEX lpConsoleCurrentFontEx);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern unsafe bool SetCurrentConsoleFontEx(IntPtr hConsoleOutput, int bMaximumWindow, ref CONSOLE_FONT_INFOEX lpConsoleCurrentFontEx);

        [StructLayout(LayoutKind.Sequential)]
        private unsafe struct CONSOLE_FONT_INFOEX
        {
            public uint cbSize;
            public uint nFont;
            public short dwFontSizeX;
            public short dwFontSizeY;
            public uint FontFamily;
            public uint FontWeight;
            public fixed char FaceName[32];
        }

        public static int Main(string[] args)
        {
            TryEnableWin10Utf8Console();
            EnsureSafeBundleExtractDir();

            string first = args.Length > 0 ? args[0].ToLowerInvariant() : string.Empty;

            if (first == "--init-console")
            {
                TryUpgradeModernConsoleStyle();
                return 0;
            }

            if (first == "daemon")
            {
                string sub = args.Length > 1 ? args[1].ToLowerInvariant() : string.Empty;
                if (string.IsNullOrEmpty(sub) || sub == "-h" || sub == "--help")
                {
                    PrintDaemonUsage();
                    return 0;
                }
                if (sub == "stop" || sub == "status" || sub == "start")
                {
                    if (args.Length > 2)
                    {
                        if (string.Equals(args[2], "-h", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(args[2], "--help", StringComparison.OrdinalIgnoreCase))
                        {
                            PrintDaemonUsage();
                            return 0;
                        }
                        Console.Error.WriteLine($"[ERROR] Unexpected argument `{args[2]}` for `sdv-dev daemon {sub}`.");
                        return 1;
                    }
                }
                if (sub == "stop")
                {
                    bool wasRunning = StopDaemonAndWait();
                    Console.WriteLine(wasRunning ? "Stopped running sdv-dev warm daemon." : "sdv-dev daemon was not running.");
                    return 0;
                }
                if (sub == "status")
                {
                    string statusWorker = ResolveWorkerExePath();
                    long expectedStamp = GetWorkerBinaryStamp(statusWorker);
                    if (TrySendToDaemon("PING", Environment.CurrentDirectory, Array.Empty<string>(), expectedStamp, connectTimeoutMs: 250, handshakeTimeoutMs: 1200, out int code, out string so, out string se) &&
                        code != StaleDaemonExitCode && code != BusyFallbackExitCode)
                    {
                        if (!string.IsNullOrEmpty(so)) Console.Out.Write(so);
                        if (!string.IsNullOrEmpty(se)) Console.Error.Write(se);
                        return code;
                    }
                    Console.WriteLine("sdv-dev warm daemon is not running (idle / stopped).");
                    return 0;
                }
                if (sub == "start")
                {
                    string startWorker = ResolveWorkerExePath();
                    if (!File.Exists(startWorker))
                    {
                        Console.Error.WriteLine($"[ERROR] Worker executable not found: {startWorker}");
                        return 1;
                    }
                    return RunWorkerDirect(startWorker, new[] { "--daemon" });
                }

                Console.Error.WriteLine($"[ERROR] Unknown `daemon` subcommand `{args[1]}` (expected `status`, `stop`, or `start`). Run `sdv-dev help daemon`.");
                return 1;
            }

            string workerExe = ResolveWorkerExePath();
            if (!File.Exists(workerExe))
            {
                Console.Error.WriteLine($"[ERROR] Worker executable not found: {workerExe}");
                return 1;
            }

            // Capture piped standard input for `sdv-dev eval --stdin` or `sdv-dev event-play --stdin` before forwarding over Named Pipe!
            // Named Pipe 直接以 length-prefixed UTF-8 字符串数组传递 args，天然保留引号与换行，无需 base64 中转。
            if ((first == "eval" || first == "event-play") && ShouldCaptureStdin(first, args))
            {
                string stdinText = Console.In.ReadToEnd();
                var expanded = new List<string>(args.Length + 2);
                foreach (var a in args)
                {
                    if (!string.Equals(a, "--stdin", StringComparison.OrdinalIgnoreCase))
                        expanded.Add(a);
                }
                expanded.Add(first == "eval" ? "--code" : "--script");
                expanded.Add(stdinText);
                args = expanded.ToArray();
            }

            // `sync` stops daemon first so sdv-dev.db is 100% unlocked, then streams console output directly.
            if (first == "sync")
            {
                StopDaemonAndWait();
                return RunWorkerDirect(workerExe, args);
            }

            // `publish` 依赖调用方进程环境变量（`NEXUS_API_KEY` / `NEXUSMODS_API_KEY` / `NEXUSMODS_API_BASE` / `NEXUSMODS_POLL_MS`），
            // 且不访问 SQLite 知识库或 ILSpy 缓存；因 `SDVD4` 热驻管道不透传环境变量，直接本地运行 worker 既零损失又彻底避免环境变量失效。
            if (first == "publish")
            {
                return RunWorkerDirect(workerExe, args);
            }

            // `start --hold` / `restart --hold` 专为宿主原生 `IsDaemon: true` 后台任务设计：
            // 直接在前台进程内运行 worker（内部同时在后台线程承载热驻管道服务），就绪瞬间立即 Flush 输出 JSON，
            // 随后持续驻留维持宿主 Job Object 不断连，直到 `sdv-dev stop` 或隐藏窗口空闲超时自退！
            if ((first == "start" || first == "restart") && HasHoldFlag(args))
            {
                return RunWorkerDirect(workerExe, args);
            }

            // Route through active daemon when alive; automatically evict & respawn if `sdv-dev-worker.exe` on disk was rebuilt!
            string cwd = Environment.CurrentDirectory;
            long workerStamp = GetWorkerBinaryStamp(workerExe);
            if (IsDaemonAlive())
            {
                if (TrySendToDaemon("EXEC", cwd, args, workerStamp, connectTimeoutMs: 1500, handshakeTimeoutMs: 2800, out int exitCode, out string stdout, out string stderr))
                {
                    if (exitCode == BusyFallbackExitCode)
                    {
                        // 守护进程正在跑其他长任务，无需杀掉 daemon，直接在本进程内无阻塞回退执行！
                        return RunWorkerDirect(workerExe, args);
                    }
                    if (exitCode != StaleDaemonExitCode)
                    {
                        if (!string.IsNullOrEmpty(stdout)) Console.Out.Write(stdout);
                        if (!string.IsNullOrEmpty(stderr)) Console.Error.Write(stderr);
                        return exitCode;
                    }
                    // 旧版 worker 已收到自退指令，确保其彻底释放互斥锁后走下方新拉起逻辑
                    StopDaemonAndWait();
                }
                else
                {
                    // 守护进程在 2.8s 硬握手超时内未响应（或旧协议不兼容）：自动清理僵死旧 daemon 并直接回退本地执行，绝不死等 90 秒！
                    StopDaemonAndWait(maxGraceMs: 600);
                    return RunWorkerDirect(workerExe, args);
                }
            }

            // No daemon alive: spawn background auto-idle daemon (attempting CREATE_BREAKAWAY_FROM_JOB so even
            // `start`/`restart` run inside a job-detached warm daemon when the parent Job permits breakaway!)
            if (SpawnBackgroundDaemon(workerExe, autoSpawned: true))
            {
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 2500)
                {
                    Thread.Sleep(8);
                    if (!IsDaemonAlive())
                        continue;
                    if (TrySendToDaemon("EXEC", cwd, args, workerStamp, connectTimeoutMs: 400, handshakeTimeoutMs: 2500, out int exitCode, out string stdout, out string stderr))
                    {
                        if (exitCode == BusyFallbackExitCode)
                            return RunWorkerDirect(workerExe, args);
                        if (exitCode != StaleDaemonExitCode)
                        {
                            if (!string.IsNullOrEmpty(stdout)) Console.Out.Write(stdout);
                            if (!string.IsNullOrEmpty(stderr)) Console.Error.Write(stderr);
                            return exitCode;
                        }
                    }
                }
            }

            // Graceful fallback: execute worker directly if pipe connection couldn't be established
            return RunWorkerDirect(workerExe, args);
        }

        private static void PrintDaemonUsage()
        {
            Console.WriteLine("# sdv-dev daemon — 热驻加速守护进程管理");
            Console.WriteLine();
            Console.WriteLine("用法：");
            Console.WriteLine("  sdv-dev daemon status     查看后台热驻守护进程状态");
            Console.WriteLine("  sdv-dev daemon stop       停止运行中的守护进程");
            Console.WriteLine("  sdv-dev daemon start      前台启动常驻守护进程（供 AI 宿主 IsDaemon: true 跨轮保活使用）");
        }

        private static bool HasHoldFlag(string[] args)
        {
            for (int i = 1; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--hold", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// 仅在显式传入 `--stdin` 且其余参数均合法无冲突时才读取标准输入：
        /// 1) 统一 `eval` 与 `event-play` 必须显式 `--stdin`（消除管道重定向隐式双轨）；
        /// 2) 若存在未知选项、缺值、重复选项、冲突动作或多余位置参数，立即返回 `false` 交由 worker 报精确错误，防止交互终端先卡死在 `Console.In.ReadToEnd()`。
        /// </summary>
        private static bool ShouldCaptureStdin(string first, string[] args)
        {
            bool explicitStdin = false;
            int positionalCount = 0;
            bool isEval = string.Equals(first, "eval", StringComparison.OrdinalIgnoreCase);

            var valOpts = isEval
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "--game-path", "--file", "--code", "--screen", "--instance" }
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "--script", "--file", "--screen", "--instance" };
            var boolFlags = isEval
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "--stdin" }
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "--skip", "--step", "--keep-seen", "--stdin" };
            var allowed = new HashSet<string>(valOpts, StringComparer.OrdinalIgnoreCase);
            foreach (var bf in boolFlags)
                allowed.Add(bf);

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < args.Length; i++)
            {
                string a = args[i];
                if (string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                bool looksLikeOpt = a.Length > 1 && a[0] == '-' && !char.IsWhiteSpace(a[1]);
                if (!looksLikeOpt)
                {
                    positionalCount++;
                    // `eval` 不接受位置参数；`event-play --stdin` 最多接受 1 个 `<Location>` 位置参数
                    if (isEval || positionalCount > 1)
                        return false;
                    continue;
                }

                if (!allowed.Contains(a) || !seen.Add(a))
                    return false;

                if (string.Equals(a, "--stdin", StringComparison.OrdinalIgnoreCase))
                {
                    explicitStdin = true;
                    continue;
                }

                if (string.Equals(a, "--skip", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a, "--step", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a, "--file", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a, "--code", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a, "--script", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (valOpts.Contains(a))
                {
                    if (i + 1 >= args.Length || allowed.Contains(args[i + 1]))
                        return false;
                    i++;
                }
            }

            return explicitStdin;
        }

        private static bool IsDaemonAlive()
        {
            if (Mutex.TryOpenExisting($"Local\\{GetDaemonPipeName()}-mutex", out var existing))
            {
                existing.Dispose();
                return true;
            }
            return false;
        }

        private static void TryEnableWin10Utf8Console()
        {
            try
            {
                if (!Console.IsOutputRedirected)
                    SetConsoleOutputCP(65001);
                if (!Console.IsInputRedirected)
                    SetConsoleCP(65001);
            }
            catch { }

            try
            {
                Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                Console.InputEncoding = Encoding.UTF8;
            }
            catch { }
        }

        private static unsafe void TryUpgradeModernConsoleStyle()
        {
            const int STD_OUTPUT_HANDLE = -11;
            const int STD_ERROR_HANDLE = -12;
            const uint ENABLE_VIRTUAL_TERMINAL_PROCESSING = 0x0004;

            try
            {
                IntPtr hOut = GetStdHandle(STD_OUTPUT_HANDLE);
                if (hOut != IntPtr.Zero && hOut != new IntPtr(-1))
                {
                    if (GetConsoleMode(hOut, out uint outMode))
                        SetConsoleMode(hOut, outMode | ENABLE_VIRTUAL_TERMINAL_PROCESSING);

                    var cur = new CONSOLE_FONT_INFOEX { cbSize = (uint)sizeof(CONSOLE_FONT_INFOEX) };
                    if (GetCurrentConsoleFontEx(hOut, 0, ref cur))
                    {
                        string face = ReadFixedFaceName(ref cur);
                        bool isLegacyOrCjk = string.IsNullOrWhiteSpace(face)
                            || face.Equals("Terminal", StringComparison.OrdinalIgnoreCase)
                            || face.Equals("__DefaultTTFont__", StringComparison.OrdinalIgnoreCase)
                            || face.IndexOf("宋体", StringComparison.OrdinalIgnoreCase) >= 0
                            || face.IndexOf("SimSun", StringComparison.OrdinalIgnoreCase) >= 0;

                        if (isLegacyOrCjk)
                        {
                            TrySetConsoleFontFace(hOut, "Cascadia Mono", 18);
                            var verify = new CONSOLE_FONT_INFOEX { cbSize = (uint)sizeof(CONSOLE_FONT_INFOEX) };
                            if (!GetCurrentConsoleFontEx(hOut, 0, ref verify)
                                || !ReadFixedFaceName(ref verify).StartsWith("Cascadia", StringComparison.OrdinalIgnoreCase))
                            {
                                TrySetConsoleFontFace(hOut, "Consolas", 18);
                            }
                        }
                    }
                }

                IntPtr hErr = GetStdHandle(STD_ERROR_HANDLE);
                if (hErr != IntPtr.Zero && hErr != new IntPtr(-1) && GetConsoleMode(hErr, out uint errMode))
                {
                    SetConsoleMode(hErr, errMode | ENABLE_VIRTUAL_TERMINAL_PROCESSING);
                }
            }
            catch { }
        }

        private static unsafe string ReadFixedFaceName(ref CONSOLE_FONT_INFOEX info)
        {
            fixed (char* p = info.FaceName)
            {
                int len = 0;
                while (len < 32 && p[len] != '\0') len++;
                return new string(p, 0, len);
            }
        }

        private static unsafe void TrySetConsoleFontFace(IntPtr hOut, string faceName, short height)
        {
            var next = new CONSOLE_FONT_INFOEX
            {
                cbSize = (uint)sizeof(CONSOLE_FONT_INFOEX),
                nFont = 0,
                dwFontSizeX = 0,
                dwFontSizeY = height,
                FontFamily = 54,
                FontWeight = 400
            };
            int max = Math.Min(faceName.Length, 31);
            for (int i = 0; i < max; i++)
                next.FaceName[i] = faceName[i];
            next.FaceName[max] = '\0';
            SetCurrentConsoleFontEx(hOut, 0, ref next);
        }

        private static void EnsureSafeBundleExtractDir()
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR")))
                    return;

                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                bool hasNonAsciiOrSpecial = false;
                foreach (char ch in localAppData)
                {
                    if (ch > 127 || ch == '&' || ch == ';' || ch == '\'' || ch == '#')
                    {
                        hasNonAsciiOrSpecial = true;
                        break;
                    }
                }

                // Prefer ASCII C:\ProgramData\sdv-dev\bundle-<token> when user profile contains Chinese/special chars on Win10,
                // and otherwise %LOCALAPPDATA%\sdv-dev\bundle so Windows Storage Sense never deletes e_sqlite3.dll mid-session!
                if (hasNonAsciiOrSpecial)
                {
                    try
                    {
                        string progData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                        if (!string.IsNullOrWhiteSpace(progData))
                        {
                            string sharedCache = Path.Combine(progData, "sdv-dev", $"bundle-{ComputeUserToken()}");
                            Directory.CreateDirectory(sharedCache);
                            Environment.SetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR", sharedCache);
                            return;
                        }
                    }
                    catch { }
                }

                if (!string.IsNullOrWhiteSpace(localAppData))
                {
                    string userCache = Path.Combine(localAppData, "sdv-dev", "bundle");
                    Directory.CreateDirectory(userCache);
                    Environment.SetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR", userCache);
                }
            }
            catch { }
        }

        private static string ComputeUserToken()
        {
            string raw = (Environment.UserName ?? "default").Trim().ToLowerInvariant();
            byte[] bytes = Encoding.UTF8.GetBytes(raw);
            uint hash = 2166136261u;
            for (int i = 0; i < bytes.Length; i++)
            {
                hash ^= bytes[i];
                hash *= 16777619u;
            }
            return $"u{hash:x8}";
        }

        private static string GetDaemonPipeName()
        {
            return $"sdv-dev-daemon-{ComputeUserToken()}";
        }

        private static string ResolveWorkerExePath()
        {
            // Prefer co-located `sdv-dev-worker.exe` right beside `sdv-dev.exe` (2-file portable layout in ~/.local/bin or dist/)
            string coLocated = Path.Combine(AppContext.BaseDirectory, "sdv-dev-worker.exe");
            if (File.Exists(coLocated))
                return coLocated;

            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string binWorker = Path.Combine(home, ".local", "bin", "sdv-dev-worker.exe");
            if (File.Exists(binWorker))
                return binWorker;

            return Path.Combine(home, ".local", "lib", "sdv-dev", "sdv-dev-worker.exe");
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO
        {
            public int cb;
            public string lpReserved;
            public string lpDesktop;
            public string lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcessW(
            string? lpApplicationName,
            StringBuilder lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string? lpCurrentDirectory,
            ref STARTUPINFO lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        private static bool SpawnBackgroundDaemon(string workerExe, bool autoSpawned = true)
        {
            try
            {
                const uint CREATE_NO_WINDOW = 0x08000000;
                const uint CREATE_NEW_PROCESS_GROUP = 0x00000200;
                const uint CREATE_BREAKAWAY_FROM_JOB = 0x01000000;
                const int ERROR_ACCESS_DENIED = 5;

                var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>() };
                var cmdLine = new StringBuilder($"{QuoteWindowsArg(workerExe)} --daemon");
                string? workDir = Path.GetDirectoryName(workerExe);
                uint baseFlags = CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP;

                // 优先尝试脱离当前临时命令行作业组，若成功 breakaway 则已彻底独立，无需打 `--auto-spawned` 受限标记；
                // 无权限（宿主沙盒禁止 breakaway）时自动降级为普通创建，并在 autoSpawned=true 时标记 `--auto-spawned` 以便 `start` 准确给出保活指引。
                bool ok = CreateProcessW(
                    workerExe,
                    cmdLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    bInheritHandles: false,
                    dwCreationFlags: baseFlags | CREATE_BREAKAWAY_FROM_JOB,
                    IntPtr.Zero,
                    workDir,
                    ref si,
                    out var pi);

                if (!ok && Marshal.GetLastWin32Error() == ERROR_ACCESS_DENIED)
                {
                    string fallbackArgs = autoSpawned ? "--daemon --auto-spawned" : "--daemon";
                    cmdLine = new StringBuilder($"{QuoteWindowsArg(workerExe)} {fallbackArgs}");
                    ok = CreateProcessW(
                        workerExe,
                        cmdLine,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        bInheritHandles: false,
                        dwCreationFlags: baseFlags,
                        IntPtr.Zero,
                        workDir,
                        ref si,
                        out pi);
                }

                if (ok)
                {
                    if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
                    if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
                }
                return ok;
            }
            catch
            {
                return false;
            }
        }

        private static string GetDaemonPidFilePath()
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "sdv-dev");
            return Path.Combine(dir, $"{GetDaemonPipeName()}.pid");
        }

        public static bool StopDaemonAndWait(int maxGraceMs = 2000)
        {
            // 先在发 SHUTDOWN 前读取独立 daemon 的精确 PID 文件（严禁按进程名通杀全部 `sdv-dev-worker`，否则会误杀正在保活的 `start --hold` 进程！）
            int daemonPid = 0;
            string pidFile = GetDaemonPidFilePath();
            try
            {
                if (File.Exists(pidFile))
                    int.TryParse(File.ReadAllText(pidFile).Trim(), out daemonPid);
            }
            catch { }

            bool signaled = TrySendToDaemon("SHUTDOWN", Environment.CurrentDirectory, Array.Empty<string>(), expectedWorkerStamp: 0L, connectTimeoutMs: 200, handshakeTimeoutMs: 500, out _, out _, out _);

            if (daemonPid <= 0)
            {
                // 等待互斥锁自行释放即可，绝不通杀其他 worker 实例
                var swMutex = Stopwatch.StartNew();
                while (swMutex.ElapsedMilliseconds < maxGraceMs)
                {
                    if (!IsDaemonAlive())
                        return true;
                    Thread.Sleep(40);
                }
                return signaled;
            }

            Process? daemonProc = null;
            try { daemonProc = Process.GetProcessById(daemonPid); }
            catch { return true; }

            using (daemonProc)
            {
                try
                {
                    string pName = daemonProc.ProcessName;
                    if (!pName.StartsWith("sdv-dev", StringComparison.OrdinalIgnoreCase))
                        return signaled;

                    if (daemonProc.WaitForExit(maxGraceMs))
                        return true;

                    daemonProc.Kill();
                    daemonProc.WaitForExit(1500);
                }
                catch { }
            }
            return true;
        }

        private static long GetWorkerBinaryStamp(string workerExePath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(workerExePath) || !File.Exists(workerExePath))
                    return 0L;
                var fi = new FileInfo(workerExePath);
                return fi.LastWriteTimeUtc.Ticks ^ (fi.Length * 397L);
            }
            catch
            {
                return 0L;
            }
        }

        private static bool TrySendToDaemon(
            string mode,
            string cwd,
            string[] args,
            long expectedWorkerStamp,
            int connectTimeoutMs,
            int handshakeTimeoutMs,
            out int exitCode,
            out string stdout,
            out string stderr)
        {
            exitCode = 1;
            stdout = string.Empty;
            stderr = string.Empty;

            try
            {
                // 必须启用 PipeOptions.Asynchronous，使 Windows 底层创建 Overlapped 管道句柄，从而让首帧握手超时取消 (CancellationToken) 精确到毫秒生效！
                using var pipe = new NamedPipeClientStream(".", GetDaemonPipeName(), PipeDirection.InOut, PipeOptions.Asynchronous);
                pipe.Connect(connectTimeoutMs);

                using var bw = new BinaryWriter(pipe, new UTF8Encoding(false), leaveOpen: true);
                bw.Write(ProtocolMagic);
                bw.Write(expectedWorkerStamp);
                bw.Write(mode);
                bw.Write(cwd ?? string.Empty);
                bw.Write(args.Length);
                for (int i = 0; i < args.Length; i++)
                    bw.Write(args[i] ?? string.Empty);
                bw.Flush();

                byte[] firstByteBuf = new byte[1];
                using (var handshakeCts = new CancellationTokenSource(handshakeTimeoutMs))
                {
                    int readCount = pipe.ReadAsync(firstByteBuf, 0, 1, handshakeCts.Token).GetAwaiter().GetResult();
                    if (readCount != 1)
                        return false;
                }

                using var br = new BinaryReader(pipe, Encoding.UTF8, leaveOpen: true);
                byte frameType = firstByteBuf[0];

                if (frameType == FrameAccepted)
                {
                    frameType = br.ReadByte();
                }

                while (true)
                {
                    if (frameType == FrameProgressStderr)
                    {
                        string progressLine = br.ReadString();
                        if (!string.IsNullOrEmpty(progressLine))
                        {
                            Console.Error.WriteLine(progressLine);
                            Console.Error.Flush();
                        }
                        frameType = br.ReadByte();
                        continue;
                    }

                    if (frameType != FrameFinalResult)
                        return false;

                    exitCode = br.ReadInt32();
                    stdout = br.ReadString();
                    stderr = br.ReadString();
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        private static int RunWorkerDirect(string workerExe, string[] args)
        {
            var sbArgs = new StringBuilder();
            for (int i = 0; i < args.Length; i++)
            {
                if (i > 0) sbArgs.Append(' ');
                sbArgs.Append(QuoteWindowsArg(args[i]));
            }

            var psi = new ProcessStartInfo
            {
                FileName = workerExe,
                Arguments = sbArgs.ToString(),
                WorkingDirectory = Environment.CurrentDirectory,
                UseShellExecute = false
            };

            using var proc = Process.Start(psi)!;
            proc.WaitForExit();
            return proc.ExitCode;
        }

        private static string QuoteWindowsArg(string arg)
        {
            if (string.IsNullOrEmpty(arg))
                return "\"\"";
            if (arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '\"' }) < 0)
                return arg;

            var sb = new StringBuilder();
            sb.Append('\"');
            for (int i = 0; ; i++)
            {
                int numBackslashes = 0;
                while (i < arg.Length && arg[i] == '\\')
                {
                    i++;
                    numBackslashes++;
                }

                if (i == arg.Length)
                {
                    sb.Append('\\', numBackslashes * 2);
                    break;
                }
                else if (arg[i] == '\"')
                {
                    sb.Append('\\', numBackslashes * 2 + 1);
                    sb.Append('\"');
                }
                else
                {
                    sb.Append('\\', numBackslashes);
                    sb.Append(arg[i]);
                }
            }
            sb.Append('\"');
            return sb.ToString();
        }
    }
}
