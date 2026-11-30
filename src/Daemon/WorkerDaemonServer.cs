using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SdvKb.Database;
using SdvKb.Indexers;

namespace SdvKb.Daemon
{
    public static class WorkerDaemonServer
    {
        // 升级为 SDVD4 协议：
        // 1) 每次请求携带磁盘上 `sdv-dev-worker.exe` 的修改时间+体积指纹 (`SelfWorkerStamp`)，重编后自动淘汰旧守护进程；
        // 2) 新增 `FrameAccepted` 即时握手确认帧 + `BusyFallbackExitCode` 无阻塞忙时旁路回退：
        //    - 正常空闲时，守护进程在 1.8s 内抢到 `ExecLock` 立即回发 `FrameAccepted`，客户端确认连接健康后等待结果；
        //    - 若前序长命令（如 150s 的 `restart` 或锁文件操作）正占用 `ExecLock`，新进来的 `check`/`build`/`api` 等请求在 1.8s 内
        //      立即收到 `BusyFallbackExitCode` 并无感回退至客户端本地直跑，彻底根除“守护进程偶发堵死 90 秒被迫敲 `daemon-stop`”的顽疾！
        private const string ProtocolMagic = "SDVD4";
        private const int StaleDaemonExitCode = -32099;
        private const int BusyFallbackExitCode = -32098;
        private const byte FrameFinalResult = 0;
        private const byte FrameProgressStderr = 1;
        private const byte FrameAccepted = 2;
        private static readonly long SelfWorkerStamp = ComputeSelfBinaryStamp();
        private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(10);

        private static readonly object ExecLock = new object();
        private static readonly AsyncLocal<Action<string>?> ActiveProgressSink = new AsyncLocal<Action<string>?>();
        private static DateTime _lastActivityUtc = DateTime.UtcNow;
        private static readonly DateTime _startedAtUtc = DateTime.UtcNow;
        private static int _activeRequests;
        private static int _servedCount;
        private static int _prewarmScheduled;
        private static volatile bool _prewarmCompleted;

        public static bool IsRunningInDaemon { get; private set; }
        public static bool IsAutoSpawnedEphemeral { get; private set; }

        private static KbDatabase? _warmDb;
        private static string _warmDbPath = string.Empty;
        private static DateTime _warmDbWriteUtc;

        public static string ComputeUserToken()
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

        public static string GetDaemonPipeName()
        {
            return $"sdv-dev-daemon-{ComputeUserToken()}";
        }

        public static string GetDaemonPidFilePath()
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "sdv-dev");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, $"{GetDaemonPipeName()}.pid");
        }

        public static int RunDaemon(bool autoSpawned = false, bool writeKillablePidFile = true)
        {
            using var mutex = new Mutex(initiallyOwned: true, $"Local\\{GetDaemonPipeName()}-mutex", out bool createdNew);
            if (!createdNew)
            {
                return 0;
            }

            IsRunningInDaemon = true;
            IsAutoSpawnedEphemeral = autoSpawned;
            string pidFile = GetDaemonPidFilePath();
            if (writeKillablePidFile)
            {
                try { File.WriteAllText(pidFile, Process.GetCurrentProcess().Id.ToString()); } catch { }
            }
            else
            {
                // 当守护管道内嵌运行在 `start --hold` 宿主保活进程中时，不写 killable pid 文件，防止外部 `StopDaemonAndWait` 误杀保活宿主关闭 Job Object！
                try { if (File.Exists(pidFile)) File.Delete(pidFile); } catch { }
            }
            using var cts = new CancellationTokenSource();
            _lastActivityUtc = DateTime.UtcNow;

            // Note: Do NOT prewarm heavy ILSpy decompilers here at startup!
            // Startup immediately enters AcceptLoopAsync so the 1st query (`api`/`data`/`doc`) finishes with zero CPU/GC contention.
            // PrewarmMainAssemblies is scheduled lazily 350ms AFTER the first request completes while idle.

            // If explicitly started via `sdv-dev-worker --daemon` (IsDaemon: true) with no immediate request,
            // schedule gentle idle prewarm after 400ms if still idle.
            ScheduleDeferredIdlePrewarm(cts.Token, delayMs: 400);

            // 10-minute idle auto-exit watchdog
            // 【当初为什么要加游戏存活续命保护】：
            // 当 AI 以 `IsDaemon: true` 启动守护进程并拉起游戏后，若连续写代码/画贴图超过 10 分钟没敲 `sdv-dev`，
            // 旧逻辑会让守护进程超时自退，导致下次同步调用 `sdv-dev restart` 退化为在短命临时作业组里拉起游戏、命令结束即被宿主连坐杀死！
            // 因此只要检测到 `StardewModdingAPI` 仍在运行，自动刷新活跃时间戳，绝不在游戏运行期间自退。
            _ = Task.Run(async () =>
            {
                while (!cts.Token.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(15), cts.Token).ConfigureAwait(false);
                        if (Live.LiveGameController.FindRunningSmapiProcess() != null)
                        {
                            _lastActivityUtc = DateTime.UtcNow;
                            continue;
                        }
                        if (Volatile.Read(ref _activeRequests) == 0 && (DateTime.UtcNow - _lastActivityUtc) >= IdleTimeout)
                        {
                            cts.Cancel();
                            break;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            });

            try
            {
                // Run 4 concurrent pipe accept loops so lock-free `sdv-dev live` / `logs` queries ALWAYS return instantly
                // even while another client is waiting inside a 150s+ SVE/RSV `restart`!
                Task.WhenAll(
                    AcceptLoopAsync(cts),
                    AcceptLoopAsync(cts),
                    AcceptLoopAsync(cts),
                    AcceptLoopAsync(cts)
                ).GetAwaiter().GetResult();
            }
            finally
            {
                CleanupResources();
            }

            return 0;
        }

        private static void ScheduleDeferredIdlePrewarm(CancellationToken token, int delayMs)
        {
            if (_prewarmCompleted || Interlocked.CompareExchange(ref _prewarmScheduled, 1, 0) != 0)
                return;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delayMs, token).ConfigureAwait(false);

                    // Wait until any active foreground query finishes before touching CPU/GC
                    while (Volatile.Read(ref _activeRequests) > 0 && !token.IsCancellationRequested)
                    {
                        await Task.Delay(100, token).ConfigureAwait(false);
                    }
                    if (token.IsCancellationRequested)
                        return;

                    var cfg = KbConfig.Load();
                    lock (ExecLock)
                    {
                        EnsureWarmDb(cfg.DbPath);
                    }

                    if (!string.IsNullOrWhiteSpace(cfg.GamePath) && Directory.Exists(cfg.GamePath) && !token.IsCancellationRequested)
                    {
                        DecompileService.PrewarmMainAssemblies(cfg.GamePath);
                        _prewarmCompleted = true;
                    }
                }
                catch
                {
                }
            });
        }

        private static async Task AcceptLoopAsync(CancellationTokenSource cts)
        {
            var pipeSecurity = new PipeSecurity();
            var currentUser = WindowsIdentity.GetCurrent().User;
            if (currentUser != null)
            {
                pipeSecurity.AddAccessRule(new PipeAccessRule(currentUser, PipeAccessRights.FullControl, AccessControlType.Allow));
            }

            while (!cts.IsCancellationRequested)
            {
                NamedPipeServerStream? server = null;
                try
                {
                    server = NamedPipeServerStreamAcl.Create(
                        GetDaemonPipeName(),
                        PipeDirection.InOut,
                        maxNumberOfServerInstances: 8,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous,
                        inBufferSize: 65536,
                        outBufferSize: 65536,
                        pipeSecurity);

                    await server.WaitForConnectionAsync(cts.Token).ConfigureAwait(false);

                    _lastActivityUtc = DateTime.UtcNow;
                    Interlocked.Increment(ref _activeRequests);

                    try
                    {
                        using var br = new BinaryReader(server, Encoding.UTF8, leaveOpen: true);
                        using var bw = new BinaryWriter(server, new UTF8Encoding(false), leaveOpen: true);

                        string magic = br.ReadString();
                        if (magic != ProtocolMagic)
                        {
                            // 若旧版/新版协议不一致，旧守护进程直接退出让位给磁盘上的新 worker
                            cts.Cancel();
                            break;
                        }

                        long clientExpectedStamp = br.ReadInt64();
                        string mode = br.ReadString();
                        string cwd = br.ReadString();
                        int argc = br.ReadInt32();
                        string[] args = new string[argc];
                        for (int i = 0; i < argc; i++)
                            args[i] = br.ReadString();

                        if (mode != "SHUTDOWN" && clientExpectedStamp != 0L && SelfWorkerStamp != 0L && clientExpectedStamp != SelfWorkerStamp)
                        {
                            bw.Write(FrameFinalResult);
                            bw.Write(StaleDaemonExitCode);
                            bw.Write(string.Empty);
                            bw.Write(string.Empty);
                            bw.Flush();
                            cts.Cancel();
                            break;
                        }

                        if (mode == "SHUTDOWN")
                        {
                            bw.Write(FrameFinalResult);
                            bw.Write(0);
                            bw.Write("Shutting down daemon.\n");
                            bw.Write(string.Empty);
                            bw.Flush();
                            cts.Cancel();
                            break;
                        }

                        if (mode == "PING")
                        {
                            TimeSpan up = DateTime.UtcNow - _startedAtUtc;
                            bool gameAlive = Live.LiveGameController.FindRunningSmapiProcess() != null;
                            TimeSpan idleLeft = IdleTimeout - (DateTime.UtcNow - _lastActivityUtc);
                            if (idleLeft < TimeSpan.Zero) idleLeft = TimeSpan.Zero;
                            string idleDesc = gameAlive
                                ? "paused while game is running (10m after game stops)"
                                : $"in {idleLeft.TotalMinutes:F1} min (timeout=10m)";
                            string activeOp = Live.LiveGameController.ActiveLifecycleState ?? "idle";
                            string statusMsg =
                                $"Daemon PID      : {Process.GetCurrentProcess().Id}\n" +
                                $"Uptime          : {up.TotalMinutes:F1} min\n" +
                                $"Lifecycle State : {activeOp}\n" +
                                $"Idle Auto-Exit  : {idleDesc}\n" +
                                $"Served Queries  : {_servedCount}\n" +
                                $"Warm DB Open    : {_warmDb != null}\n" +
                                $"ILSpy Prewarmed : {_prewarmCompleted}\n";
                            bw.Write(FrameFinalResult);
                            bw.Write(0);
                            bw.Write(statusMsg);
                            bw.Write(string.Empty);
                            bw.Flush();
                            continue;
                        }

                        // 无锁只读快通道：当另一个终端正在跑长达 150 秒的大型拓展模组 `start`/`restart` 时，
                        // `sdv-dev live`、`logs` 与 `--version` 完全不抢 `ExecLock`，直接秒返实时加载阶段与最新 SMAPI 日志！
                        if (TryExecuteLockFreeReadOnly(args, out int fastCode, out string fastOut, out string fastErr))
                        {
                            _lastActivityUtc = DateTime.UtcNow;
                            Interlocked.Increment(ref _servedCount);
                            bw.Write(FrameFinalResult);
                            bw.Write(fastCode);
                            bw.Write(fastOut);
                            bw.Write(fastErr);
                            bw.Flush();
                            continue;
                        }

                        object pipeWriteSync = new object();
                        void StreamProgress(string line)
                        {
                            try
                            {
                                lock (pipeWriteSync)
                                {
                                    bw.Write(FrameProgressStderr);
                                    bw.Write(line);
                                    bw.Flush();
                                }
                            }
                            catch { }
                        }

                        // 非阻塞忙时回退机制：
                        // 1) 对生命周期命令 (`start`/`restart`/`stop`)，先立即回发 `FrameAccepted` 告知客户端连接健康，再排队等待生命周期锁；
                        // 2) 对其余全部命令（如 `check`/`build`/`api`/`screenshot` 等），最多只等 `ExecLock` 1.8 秒；
                        //    若守护进程正忙于长耗时操作，立即回发 `BusyFallbackExitCode`，由客户端自动转为本地进程内直跑（0 秒卡顿、无需 `daemon-stop`）！
                        string subCmd = args.Length > 0 ? args[0].ToLowerInvariant() : string.Empty;
                        bool isLifecycleCmd = subCmd == "start" || subCmd == "restart" || subCmd == "stop";
                        bool lockTaken = false;

                        try
                        {
                            if (isLifecycleCmd)
                            {
                                lock (pipeWriteSync)
                                {
                                    bw.Write(FrameAccepted);
                                    bw.Flush();
                                }
                                Monitor.Enter(ExecLock, ref lockTaken);
                            }
                            else
                            {
                                Monitor.TryEnter(ExecLock, millisecondsTimeout: 1800, ref lockTaken);
                                if (!lockTaken)
                                {
                                    lock (pipeWriteSync)
                                    {
                                        bw.Write(FrameFinalResult);
                                        bw.Write(BusyFallbackExitCode);
                                        bw.Write(string.Empty);
                                        bw.Write(string.Empty);
                                        bw.Flush();
                                    }
                                    continue;
                                }

                                lock (pipeWriteSync)
                                {
                                    bw.Write(FrameAccepted);
                                    bw.Flush();
                                }
                            }

                            (int code, string stdout, string stderr) = ExecuteCommandUnderLock(cwd, args, StreamProgress);
                            _lastActivityUtc = DateTime.UtcNow;

                            lock (pipeWriteSync)
                            {
                                bw.Write(FrameFinalResult);
                                bw.Write(code);
                                bw.Write(stdout);
                                bw.Write(stderr);
                                bw.Flush();
                            }
                        }
                        finally
                        {
                            if (lockTaken)
                                Monitor.Exit(ExecLock);
                        }
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _activeRequests);
                        // Trigger deferred prewarm 300ms after first request has completely flushed & returned
                        ScheduleDeferredIdlePrewarm(cts.Token, delayMs: 300);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    if (cts.IsCancellationRequested)
                        break;
                }
                finally
                {
                    try { server?.Dispose(); } catch { }
                }
            }
        }

        public static void EmitStreamingProgress(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
                return;

            var sink = ActiveProgressSink.Value;
            if (sink != null)
            {
                sink(line);
            }
            else
            {
                try
                {
                    Console.Error.WriteLine(line);
                    Console.Error.Flush();
                }
                catch { }
            }
        }

        private static bool TryExecuteLockFreeReadOnly(string[] args, out int code, out string stdout, out string stderr)
        {
            code = 0;
            stdout = string.Empty;
            stderr = string.Empty;

            if (args.Length == 0)
                return false;

            string sub = args[0].ToLowerInvariant();
            bool hasHelp = false;
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i].Equals("-h", StringComparison.OrdinalIgnoreCase) ||
                    args[i].Equals("--help", StringComparison.OrdinalIgnoreCase))
                {
                    hasHelp = true;
                    break;
                }
            }
            if (hasHelp)
                return false;

            try
            {
                if (sub == "live" || sub == "game-status")
                {
                    stdout = Live.LiveGameController.GetLiveStatusJson() + Environment.NewLine;
                    return true;
                }

                if (sub == "-v" || sub == "--version" || sub == "version")
                {
                    string ver = typeof(CliApp).Assembly.GetName().Version?.ToString(3) ?? "1.4.0";
                    stdout = $"sdv-dev {ver}{Environment.NewLine}";
                    return true;
                }

                if (sub == "logs")
                {
                    stdout = CliApp.FormatLogsLockFree(args);
                    return true;
                }
            }
            catch (Exception ex)
            {
                code = 1;
                stderr = $"[ERROR] {ex.Message}{Environment.NewLine}";
                return true;
            }

            return false;
        }

        private static (int ExitCode, string Stdout, string Stderr) ExecuteCommandUnderLock(string cwd, string[] args, Action<string>? progressSink = null)
        {
            _servedCount++;
            TextWriter origOut = Console.Out;
            TextWriter origErr = Console.Error;
            string origCwd = Environment.CurrentDirectory;
            ActiveProgressSink.Value = progressSink;

            using var swOut = new StringWriter();
            using var swErr = new StringWriter();

            try
            {
                if (!string.IsNullOrWhiteSpace(cwd) && Directory.Exists(cwd))
                    Environment.CurrentDirectory = cwd;

                Console.SetOut(swOut);
                Console.SetError(swErr);

                var cfg = KbConfig.Load();
                KbDatabase? db = EnsureWarmDb(cfg.DbPath);

                int code;
                try
                {
                    code = CliApp.Run(args, db);
                }
                catch (Exception ex)
                {
                    swErr.WriteLine($"[ERROR] {ex.Message}");
                    code = 1;
                }

                swOut.Flush();
                swErr.Flush();
                return (code, swOut.ToString(), swErr.ToString());
            }
            finally
            {
                ActiveProgressSink.Value = null;
                Console.SetOut(origOut);
                Console.SetError(origErr);
                try { Environment.CurrentDirectory = origCwd; } catch { }
            }
        }

        private static KbDatabase? EnsureWarmDb(string dbPath)
        {
            if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
                return null;

            DateTime writeUtc = File.GetLastWriteTimeUtc(dbPath);
            if (_warmDb != null && _warmDbPath.Equals(dbPath, StringComparison.OrdinalIgnoreCase) && _warmDbWriteUtc == writeUtc)
                return _warmDb;

            try { _warmDb?.Dispose(); } catch { }
            _warmDb = new KbDatabase(dbPath);
            _warmDbPath = dbPath;
            _warmDbWriteUtc = writeUtc;
            return _warmDb;
        }

        private static long ComputeSelfBinaryStamp()
        {
            try
            {
                string? selfPath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(selfPath) || !File.Exists(selfPath))
                    return 0L;
                var fi = new FileInfo(selfPath);
                return fi.LastWriteTimeUtc.Ticks ^ (fi.Length * 397L);
            }
            catch
            {
                return 0L;
            }
        }

        private static void CleanupResources()
        {
            try
            {
                string pidFile = GetDaemonPidFilePath();
                if (File.Exists(pidFile))
                    File.Delete(pidFile);
            }
            catch { }

            lock (ExecLock)
            {
                try { _warmDb?.Dispose(); } catch { }
                _warmDb = null;
                DecompileService.ClearCache();
            }
        }
    }
}
