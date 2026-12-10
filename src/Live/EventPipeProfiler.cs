using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace SdvKb.Live
{
    /// <summary>
    /// 零外部工具、零原生 DLL 依赖的纯托管 .NET EventPipe 采样与 NetTrace v4/v5 流式解析器。
    ///
    /// 【架构设计原因】：
    /// 1. 仓库坚持“纯新手裸机零依赖”红线，严禁依赖外置 `dotnet-trace.exe` 或打包 `.NET SDK`；
    /// 2. 微软官方 `Microsoft.Diagnostics.Tracing.TraceEvent` NuGet 会拖入 `msdia140.dll` 等原生 ETW/PDB 库，
    ///    导致单文件发布包暴涨 10~15 MB 并引入单文件解压风险；
    /// 3. 本类直接通过 Windows 诊断命名管道 `\\.\pipe\dotnet-diagnostic-{pid}` 讲 `DOTNET_IPC_V1` 协议
    ///    (`CollectTracing2` + `StopTracing`)，在内存中流式解析 NetTrace v4/v5 (`MetadataBlock`/`StackBlock`/`EventBlock`/`SPBlock`)：
    ///    - `Microsoft-DotNETCore-SampleProfiler` -> 1kHz 全调用栈 CPU 热点（覆盖方法内部子函数、BCL、Transpiler 与后台线程）
    ///    - `Microsoft-Windows-DotNETRuntime` (`GC|Loader|JIT`, Verbose) -> `GCAllocationTick` (~100KB) 内存分配类型与调用栈归因
    ///    - `requestRundown=true` -> 停采时自动吐出 `MethodDCEndVerbose`/`ModuleDCEnd` 还原全部托管方法与程序集名
    ///    - `CreateToolhelp32Snapshot` -> 原生模块地址表还原 `[native] nvoglv64.dll`/`opengl32.dll`/`coreclr.dll`
    /// </summary>
    public static class EventPipeProfiler
    {
        private static readonly byte[] IpcMagic = Encoding.ASCII.GetBytes("DOTNET_IPC_V1\0"); // 14 bytes
        private static readonly byte[] NetTraceMagic = Encoding.ASCII.GetBytes("Nettrace"); // 8 bytes

        private const byte CommandSetEventPipe = 0x02;
        private const byte CommandStopTracing = 0x01;
        private const byte CommandCollectTracing2 = 0x03;
        private const byte CommandSetServer = 0xFF;
        private const byte ServerCommandOk = 0x00;

        private const string ProviderSampleProfiler = "Microsoft-DotNETCore-SampleProfiler";
        private const string ProviderDotNetRuntime = "Microsoft-Windows-DotNETRuntime";
        private const string ProviderDotNetRundown = "Microsoft-Windows-DotNETRuntimeRundown";

        // CLR Runtime Keywords: GC (0x1) | Loader (0x8) | JIT (0x10)
        private const ulong ClrRuntimeKeywords = 0x1UL | 0x8UL | 0x10UL;

        public sealed class ProfileStackReport
        {
            public bool ok { get; set; } = true;
            public string mode { get; set; } = "stacks";
            public int pid { get; set; }
            public string instance { get; set; } = "host";
            public double durationSeconds { get; set; }
            public int resolvedMethods { get; set; }
            public int resolvedModules { get; set; }
            public double symbolizedFramePct { get; set; }
            public long droppedEvents { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public CpuSummary? cpu { get; set; }
            public GcPauseSummary gc { get; set; } = new GcPauseSummary();
            public AllocationSummary allocations { get; set; } = new AllocationSummary();
            public List<ThreadSummary> threads { get; set; } = new List<ThreadSummary>();
            public List<string> warnings { get; set; } = new List<string>();
        }

        public sealed class GcPauseSummary
        {
            public int gen0Count { get; set; }
            public int gen1Count { get; set; }
            public int gen2Count { get; set; }
            public int blockingGen2Count { get; set; }
            public int inducedCount { get; set; }
            public int pauseCount { get; set; }
            public double totalPauseMs { get; set; }
            public double windowPauseTimePct { get; set; }
            public double maxPauseMs { get; set; }
            public double p95PauseMs { get; set; }
            public List<GcPauseItem> topPauses { get; set; } = new List<GcPauseItem>();
        }

        public sealed class GcPauseItem
        {
            public uint gcNumber { get; set; }
            public int generation { get; set; }
            public string type { get; set; } = string.Empty;
            public string reason { get; set; } = string.Empty;
            public double pauseMs { get; set; }
            public double offsetSec { get; set; }
        }

        public sealed class CpuSummary
        {
            public int totalSamples { get; set; }
            public int activeSamples { get; set; }
            public int idleWaitSamples { get; set; }
            public List<AssemblyCpuItem> byAssembly { get; set; } = new List<AssemblyCpuItem>();
            public List<MethodCpuItem> topSelf { get; set; } = new List<MethodCpuItem>();
            public List<MethodInclusiveItem> topInclusive { get; set; } = new List<MethodInclusiveItem>();
        }

        public sealed class AssemblyCpuItem
        {
            public string assembly { get; set; } = string.Empty;
            public int selfSamples { get; set; }
            public double selfPct { get; set; }
            public int inclusiveSamples { get; set; }
            public double inclusivePct { get; set; }
        }

        public sealed class MethodCpuItem
        {
            public string method { get; set; } = string.Empty;
            public string assembly { get; set; } = string.Empty;
            public int selfSamples { get; set; }
            public double selfPct { get; set; }
            public double inclusivePct { get; set; }
            public string hottestCallStack { get; set; } = string.Empty;
        }

        public sealed class MethodInclusiveItem
        {
            public string method { get; set; } = string.Empty;
            public string assembly { get; set; } = string.Empty;
            public int inclusiveSamples { get; set; }
            public double inclusivePct { get; set; }
            public double selfPct { get; set; }
            public List<string> topCallees { get; set; } = new List<string>();
        }

        public sealed class AllocationSummary
        {
            public double totalSampledMb { get; set; }
            public double sampledMbPerSec { get; set; }
            public int tickCount { get; set; }
            public double lohSampledMb { get; set; }
            public double pohSampledMb { get; set; }
            public List<AllocCallerItem> byCaller { get; set; } = new List<AllocCallerItem>();
            public List<AllocTypeItem> byType { get; set; } = new List<AllocTypeItem>();
            public List<AllocSiteItem> topSites { get; set; } = new List<AllocSiteItem>();
        }

        public sealed class AllocCallerItem
        {
            public string assembly { get; set; } = string.Empty;
            public bool isThirdPartyMod { get; set; }
            public double sampledMb { get; set; }
            public double pct { get; set; }
            public int ticks { get; set; }
            public List<string> topMethods { get; set; } = new List<string>();
            public List<string> topTypes { get; set; } = new List<string>();
        }

        public sealed class AllocTypeItem
        {
            public string type { get; set; } = string.Empty;
            public double sampledMb { get; set; }
            public double pct { get; set; }
            public int ticks { get; set; }
            public string kind { get; set; } = "SOH";
            public List<string> topAllocators { get; set; } = new List<string>();
        }

        public sealed class AllocSiteItem
        {
            public string method { get; set; } = string.Empty;
            public string assembly { get; set; } = string.Empty;
            public double sampledMb { get; set; }
            public double pct { get; set; }
            public int ticks { get; set; }
            public List<string> topTypes { get; set; } = new List<string>();
            public string hottestCallStack { get; set; } = string.Empty;
        }

        public sealed class ThreadSummary
        {
            public ulong threadId { get; set; }
            public int activeCpuSamples { get; set; }
            public double activeCpuPct { get; set; }
            public int totalSamples { get; set; }
            public double allocSampledMb { get; set; }
            public bool isMainGameThread { get; set; }
        }

        public static ProfileStackReport Capture(
            int pid,
            double seconds,
            int top = 12,
            string instance = "host",
            int connectTimeoutMs = 5000,
            bool includeCpuSamples = true)
        {
            if (pid <= 0)
                throw new ArgumentException($"Invalid target process ID `{pid}`.");
            seconds = Math.Clamp(seconds, 0.5, 30.0);
            top = Math.Clamp(top, 1, 50);

            string pipeName = $"dotnet-diagnostic-{pid}";
            using var sessionPipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                sessionPipe.Connect(connectTimeoutMs);
            }
            catch (Exception ex) when (ex is TimeoutException || ex is IOException)
            {
                throw new InvalidOperationException(
                    $"Failed to connect to .NET EventPipe diagnostic pipe `\\\\.\\pipe\\{pipeName}` for PID {pid} ({ex.Message}). " +
                    "Ensure the target process is a live .NET 6+ process and `DOTNET_EnableDiagnostics` is not disabled.");
            }

            // `--mode alloc` 关闭 `Microsoft-DotNETCore-SampleProfiler`（不再每 1ms 异步 `SuspendEE` + `ntdll!RtlVirtualUnwind`），
            // 彻底规避 .NET 6 下 1000 Hz 异步栈回溯撞上高频 Harmony/MonoMod 改写函数入口跳板导致的 `0xC00000FF (STATUS_BAD_FUNCTION_TABLE)` / `0xC0000005` 原生崩溃，
            // 同时完整保留同步安全点触发的 `GCAllocationTick` 分配栈与 `GCStart`/`GCSuspendEEBegin`/`GCRestartEEEnd` STW 停顿明细！
            byte[] collectPacket = BuildCollectTracing2Packet(circularBufferMb: 64, requestRundown: true, includeCpuSamples: includeCpuSamples);
            sessionPipe.Write(collectPacket, 0, collectPacket.Length);
            sessionPipe.Flush();

            ulong sessionId = ReadCollectTracingResponse(sessionPipe);

            var collector = new TraceAccumulator();
            var sw = Stopwatch.StartNew();

            // 必须并发持续消费主管道的 NetTrace 数据流，否则操作系统管道缓冲区满后运行时会阻塞或丢弃事件。
            Exception? readerException = null;
            var readerTask = Task.Run(() =>
            {
                try
                {
                    using var buffered = new BufferedStream(sessionPipe, 65536);
                    var reader = new NetTraceStreamParser(buffered, collector);
                    reader.ParseToEnd();
                }
                catch (Exception ex)
                {
                    readerException = ex;
                }
            });

            // 用 `readerTask.Wait` 代替死睡 `Thread.Sleep`：一旦目标进程在采样中途原生崩溃断管，立刻提前感知而无需干等剩余秒数
            int durationMs = (int)Math.Round(seconds * 1000.0);
            bool endedEarly = readerTask.Wait(durationMs);
            sw.Stop();

            bool targetStillAlive = IsPidAliveForDiagnostics(pid, out int? exitCode);
            if (!endedEarly && targetStillAlive)
            {
                // 另开一条短连接向运行时发送 `StopTracing(sessionId)`，触发 `MethodDCEndVerbose`/`ModuleDCEnd` rundown 并在末尾关闭流。
                try
                {
                    SendStopTracing(pipeName, sessionId, connectTimeoutMs: 5000);
                }
                catch (Exception ex)
                {
                    targetStillAlive = IsPidAliveForDiagnostics(pid, out exitCode);
                    if (targetStillAlive)
                        collector.Warnings.Add($"StopTracing notice: {ex.Message}");
                }

                // 等待运行时吐完 rundown 符号表并收到 NetTrace EndOfStream(NullReference)
                int drainTimeoutMs = Math.Max(15_000, (int)Math.Ceiling(seconds * 1000) + 15_000);
                if (!readerTask.Wait(drainTimeoutMs))
                {
                    try { sessionPipe.Close(); } catch { }
                    collector.Warnings.Add("Timed out waiting for EventPipe rundown EOF; symbol resolution may be partial.");
                }
            }

            if (!targetStillAlive)
            {
                string codeHint = exitCode.HasValue ? $" (exitCode=0x{unchecked((uint)exitCode.Value):X8})" : string.Empty;
                string modeHint = includeCpuSamples
                    ? "This matches the known .NET 6 `SampleProfiler` 1000 Hz `SuspendEE` + `ntdll!RtlVirtualUnwind` conflict with high-frequency Harmony/MonoMod detour trampolines (`0xC00000FF` / `0xC0000005`). Use `sdv-dev profile --mode alloc` for crash-free EventPipe GC pauses & allocation attribution + `--mode callbacks` for CPU timing (or shorten `--seconds 2..3`)."
                    : "Target process terminated unexpectedly during EventPipe capture.";
                throw new InvalidOperationException(
                    $"Target process PID {pid} ({instance}) crashed/exited at {sw.Elapsed.TotalSeconds:0.0}s during `profile --mode {(includeCpuSamples ? "stacks" : "alloc")}`{codeHint}. {modeHint}",
                    readerException);
            }

            if (readerException != null && collector.CpuSamples.Count == 0 && collector.AllocSamples.Count == 0 && collector.GcEvents.Count == 0)
            {
                throw new InvalidOperationException($"EventPipe NetTrace stream parsing failed: {readerException.Message}", readerException);
            }
            if (readerException != null)
            {
                collector.Warnings.Add($"Stream terminated early after partial capture: {readerException.Message}");
            }

            var nativeModules = SnapshotNativeModules(pid);
            double elapsedSec = Math.Max(0.05, sw.Elapsed.TotalSeconds);
            return BuildReport(pid, instance, elapsedSec, top, collector, nativeModules, includeCpuSamples);
        }

        private static bool IsPidAliveForDiagnostics(int pid, out int? exitCode)
        {
            exitCode = null;
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (!LiveGameController.IsProcessActuallyAlive(proc))
                {
                    try { exitCode = proc.ExitCode; } catch { }
                    return false;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static byte[] BuildCollectTracing2Packet(uint circularBufferMb, bool requestRundown, bool includeCpuSamples)
        {
            using var payloadMs = new MemoryStream(256);
            using (var bw = new BinaryWriter(payloadMs, Encoding.Unicode, leaveOpen: true))
            {
                bw.Write(circularBufferMb);
                bw.Write(1U); // format = 1 (NetTrace V4/V5)
                bw.Write(requestRundown ? (byte)1 : (byte)0);
                bw.Write(includeCpuSamples ? 2U : 1U); // provider count

                if (includeCpuSamples)
                {
                    // Provider 1: 内置 CPU 1kHz 采样器（仅 `--mode stacks` 启用）
                    WriteProviderConfig(bw, keywords: 0UL, logLevel: 4U, ProviderSampleProfiler, arguments: null);
                }
                // CLR GCAllocationTick + GC 停顿生命周期 + 动态加载的 Module/JIT 方法
                WriteProviderConfig(bw, keywords: ClrRuntimeKeywords, logLevel: 5U, ProviderDotNetRuntime, arguments: null);
            }

            byte[] payload = payloadMs.ToArray();
            return WrapIpcMessage(CommandSetEventPipe, CommandCollectTracing2, payload);
        }

        private static void WriteProviderConfig(BinaryWriter bw, ulong keywords, uint logLevel, string name, string? arguments)
        {
            bw.Write(keywords);
            bw.Write(logLevel);
            WriteIpcString(bw, name);
            WriteIpcString(bw, arguments);
        }

        private static void WriteIpcString(BinaryWriter bw, string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                bw.Write(0U);
                return;
            }
            // DOTNET_IPC_V1 规范：string = uint(含 NUL 的 UTF-16 字符数) + UTF-16LE 字节 + \0\0
            bw.Write((uint)(value!.Length + 1));
            byte[] bytes = Encoding.Unicode.GetBytes(value);
            bw.Write(bytes);
            bw.Write((ushort)0);
        }

        private static byte[] WrapIpcMessage(byte commandSet, byte commandId, byte[] payload)
        {
            ushort totalSize = checked((ushort)(20 + payload.Length));
            byte[] packet = new byte[totalSize];
            Buffer.BlockCopy(IpcMagic, 0, packet, 0, 14);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(14, 2), totalSize);
            packet[16] = commandSet;
            packet[17] = commandId;
            packet[18] = 0;
            packet[19] = 0;
            if (payload.Length > 0)
                Buffer.BlockCopy(payload, 0, packet, 20, payload.Length);
            return packet;
        }

        private static ulong ReadCollectTracingResponse(Stream stream)
        {
            byte[] header = new byte[20];
            ReadExact(stream, header, 0, 20);
            for (int i = 0; i < 14; i++)
            {
                if (header[i] != IpcMagic[i])
                    throw new InvalidDataException("Unexpected response magic from .NET diagnostic pipe (expected DOTNET_IPC_V1).");
            }

            ushort totalSize = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(14, 2));
            byte cmdSet = header[16];
            byte cmdId = header[17];
            int payloadLen = totalSize - 20;
            byte[] payload = payloadLen > 0 ? new byte[payloadLen] : Array.Empty<byte>();
            if (payloadLen > 0)
                ReadExact(stream, payload, 0, payloadLen);

            if (cmdSet != CommandSetServer || cmdId != ServerCommandOk)
            {
                int hr = payloadLen >= 4 ? BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(0, 4)) : 0;
                throw new InvalidOperationException(
                    $"Diagnostic server rejected CollectTracing2 (commandSet=0x{cmdSet:X2}, commandId=0x{cmdId:X2}, hresult=0x{hr:X8}).");
            }

            if (payloadLen < 8)
                throw new InvalidDataException($"CollectTracing2 OK response payload too short ({payloadLen} bytes).");

            return BinaryPrimitives.ReadUInt64LittleEndian(payload.AsSpan(0, 8));
        }

        private static void SendStopTracing(string pipeName, ulong sessionId, int connectTimeoutMs)
        {
            using var stopPipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            stopPipe.Connect(connectTimeoutMs);
            byte[] payload = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(payload, sessionId);
            byte[] packet = WrapIpcMessage(CommandSetEventPipe, CommandStopTracing, payload);
            stopPipe.Write(packet, 0, packet.Length);
            stopPipe.Flush();

            byte[] respHeader = new byte[20];
            ReadExact(stopPipe, respHeader, 0, 20);
            ushort respSize = BinaryPrimitives.ReadUInt16LittleEndian(respHeader.AsSpan(14, 2));
            int rem = respSize - 20;
            if (rem > 0)
            {
                byte[] skip = new byte[rem];
                ReadExact(stopPipe, skip, 0, rem);
            }
        }

        private static void ReadExact(Stream stream, byte[] buffer, int offset, int count)
        {
            int readTotal = 0;
            while (readTotal < count)
            {
                int n = stream.Read(buffer, offset + readTotal, count - readTotal);
                if (n <= 0)
                    throw new EndOfStreamException($"Unexpected EOF while reading {count} bytes (got {readTotal}).");
                readTotal += n;
            }
        }

        // ==================== NetTrace v4 / v5 流式解析器 ====================

        private sealed class MetadataEntry
        {
            public int MetadataId;
            public string ProviderName = string.Empty;
            public int EventId;
            public int Version;
            public KnownEventKind Kind;
        }

        private enum KnownEventKind
        {
            Other = 0,
            CpuSample = 1,
            GcAllocationTick = 2,
            MethodLoadOrRundown = 3,
            ModuleLoadOrRundown = 4,
            DomainModuleLoadOrRundown = 5,
            GcStart = 6,
            GcEnd = 7,
            GcSuspendEEBegin = 8,
            GcRestartEEEnd = 9
        }

        private readonly struct GcLifecycleRecord
        {
            public readonly KnownEventKind Kind;
            public readonly ulong Timestamp;
            public readonly int Order;
            public readonly uint Count;
            public readonly uint Depth;
            public readonly uint Reason;
            public readonly uint GcType;

            public GcLifecycleRecord(KnownEventKind kind, ulong timestamp, int order, uint count, uint depth, uint reason, uint gcType)
            {
                Kind = kind;
                Timestamp = timestamp;
                Order = order;
                Count = count;
                Depth = depth;
                Reason = reason;
                GcType = gcType;
            }
        }

        private readonly struct ManagedMethodRange
        {
            public readonly ulong Start;
            public readonly ulong End;
            public readonly ulong ModuleId;
            public readonly string FullName;
            public readonly int Order;

            public ManagedMethodRange(ulong start, ulong end, ulong moduleId, string fullName, int order)
            {
                Start = start;
                End = end;
                ModuleId = moduleId;
                FullName = fullName;
                Order = order;
            }
        }

        private readonly struct CpuSampleRecord
        {
            public readonly ulong ThreadId;
            public readonly ulong[] Ips;

            public CpuSampleRecord(ulong threadId, ulong[] ips)
            {
                ThreadId = threadId;
                Ips = ips;
            }
        }

        private readonly struct AllocSampleRecord
        {
            public readonly ulong ThreadId;
            public readonly ulong Bytes;
            public readonly uint Kind;
            public readonly string TypeName;
            public readonly ulong[] Ips;

            public AllocSampleRecord(ulong threadId, ulong bytes, uint kind, string typeName, ulong[] ips)
            {
                ThreadId = threadId;
                Bytes = bytes;
                Kind = kind;
                TypeName = typeName;
                Ips = ips;
            }
        }

        private sealed class TraceAccumulator
        {
            public int PointerSize = 8;
            public ulong SyncTimeQpc;
            public long QpcFrequency = 10_000_000L;
            public long DroppedEvents;
            public readonly Dictionary<int, MetadataEntry> Metadata = new Dictionary<int, MetadataEntry>();
            public readonly Dictionary<uint, ulong[]> ActiveStacks = new Dictionary<uint, ulong[]>();
            public readonly Dictionary<ulong, uint> LastSeqByCaptureThread = new Dictionary<ulong, uint>();
            public readonly Dictionary<ulong, string> Modules = new Dictionary<ulong, string>();
            public readonly List<ManagedMethodRange> Methods = new List<ManagedMethodRange>(4096);
            public readonly List<CpuSampleRecord> CpuSamples = new List<CpuSampleRecord>(4096);
            public readonly List<AllocSampleRecord> AllocSamples = new List<AllocSampleRecord>(2048);
            public readonly List<GcLifecycleRecord> GcEvents = new List<GcLifecycleRecord>(256);
            public readonly List<string> Warnings = new List<string>();
        }

        /// <summary>
        /// 按 `NetTraceFormat_v5.md` 规范逐块解析 FastSerialization 对象流（`Trace`、`MetadataBlock`、`StackBlock`、`EventBlock`、`SPBlock`）。
        /// </summary>
        private sealed class NetTraceStreamParser
        {
            private const byte TagNullReference = 1;
            private const byte TagBeginPrivateObject = 5;
            private const byte TagEndObject = 6;

            private readonly Stream _stream;
            private readonly TraceAccumulator _acc;
            private long _pos;
            private byte[] _scratch = new byte[65536];

            public NetTraceStreamParser(Stream stream, TraceAccumulator acc)
            {
                _stream = stream;
                _acc = acc;
            }

            public void ParseToEnd()
            {
                // 1. Magic "Nettrace" (8 bytes)
                byte[] magic = ReadBytes(8);
                for (int i = 0; i < 8; i++)
                {
                    if (magic[i] != NetTraceMagic[i])
                        throw new InvalidDataException("Invalid NetTrace stream magic (expected 'Nettrace').");
                }

                // 2. FastSerialization stream header: int32(20) + "!FastSerialization.1"
                int fsLen = ReadInt32();
                if (fsLen <= 0 || fsLen > 256)
                    throw new InvalidDataException($"Unsupported NetTrace header (version/FastSerialization length={fsLen}).");
                string fsHeader = Encoding.UTF8.GetString(ReadBytes(fsLen));
                if (!fsHeader.StartsWith("!FastSerialization", StringComparison.Ordinal))
                    throw new InvalidDataException($"Unexpected FastSerialization header `{fsHeader}`.");

                // 3. Object loop until NullReference tag (1) or EOF
                while (true)
                {
                    int tagByte = ReadByteOrEof();
                    if (tagByte < 0 || tagByte == TagNullReference)
                        break;

                    if (tagByte != TagBeginPrivateObject)
                        throw new InvalidDataException($"Unexpected FastSerialization tag 0x{tagByte:X2} at stream offset {_pos - 1}.");

                    // Type object: BeginPrivateObject(5), NullReference(1), int version, int minReaderVersion, string typeName, EndObject(6)
                    byte typeStart = ReadByte();
                    if (typeStart != TagBeginPrivateObject)
                        throw new InvalidDataException($"Expected Type BeginPrivateObject (0x05), got 0x{typeStart:X2} at offset {_pos - 1}.");
                    byte typeOfType = ReadByte();
                    if (typeOfType != TagNullReference)
                        throw new InvalidDataException($"Expected Type NullReference (0x01), got 0x{typeOfType:X2} at offset {_pos - 1}.");

                    int version = ReadInt32();
                    _ = ReadInt32(); // minReaderVersion
                    int typeNameLen = ReadInt32();
                    if (typeNameLen < 0 || typeNameLen > 256)
                        throw new InvalidDataException($"Invalid NetTrace typeName length {typeNameLen}.");
                    string typeName = Encoding.UTF8.GetString(ReadBytes(typeNameLen));
                    byte typeEnd = ReadByte();
                    if (typeEnd != TagEndObject)
                        throw new InvalidDataException($"Expected Type EndObject (0x06), got 0x{typeEnd:X2} at offset {_pos - 1}.");

                    switch (typeName)
                    {
                        case "Trace":
                            ReadTraceObject(version);
                            break;
                        case "MetadataBlock":
                            ReadEventOrMetadataBlock(isMetadataBlock: true);
                            break;
                        case "EventBlock":
                            ReadEventOrMetadataBlock(isMetadataBlock: false);
                            break;
                        case "StackBlock":
                            ReadStackBlock();
                            break;
                        case "SPBlock":
                            ReadSequencePointBlock();
                            break;
                        default:
                            SkipUnknownBlock();
                            break;
                    }

                    byte objEnd = ReadByte();
                    if (objEnd != TagEndObject)
                        throw new InvalidDataException($"Expected Object EndObject (0x06) after `{typeName}`, got 0x{objEnd:X2} at offset {_pos - 1}.");
                }
            }

            private void ReadTraceObject(int version)
            {
                // SyncTimeUTC (16 bytes) + SyncTimeQPC (8) + QPCFrequency (8) + PointerSize (4) + ProcessId (4) + NumberOfProcessors (4) + ExpectedCPUSamplingRate (4) = 48 bytes
                byte[] buf = ReadBytes(48);
                _acc.SyncTimeQpc = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(16, 8));
                long qpcFreq = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(24, 8));
                if (qpcFreq > 0)
                    _acc.QpcFrequency = qpcFreq;
                int ptrSize = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(32, 4));
                _acc.PointerSize = (ptrSize == 4 || ptrSize == 8) ? ptrSize : 8;
                _ = version;
            }

            private void ReadStackBlock()
            {
                int blockSize = ReadInt32();
                Align4();
                if (blockSize <= 0)
                    return;

                EnsureScratch(blockSize);
                ReadInto(_scratch, blockSize);
                ReadOnlySpan<byte> span = _scratch.AsSpan(0, blockSize);
                if (blockSize < 8)
                    return;

                uint firstId = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(0, 4));
                int count = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(4, 4));
                int off = 8;
                int ptrSize = _acc.PointerSize;

                for (int i = 0; i < count && off + 4 <= blockSize; i++)
                {
                    int stackBytes = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(off, 4));
                    off += 4;
                    if (stackBytes < 0 || off + stackBytes > blockSize)
                        break;

                    int frameCount = stackBytes / ptrSize;
                    ulong[] ips = frameCount > 0 ? new ulong[frameCount] : Array.Empty<ulong>();
                    if (ptrSize == 8)
                    {
                        for (int f = 0; f < frameCount; f++)
                            ips[f] = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(off + f * 8, 8));
                    }
                    else
                    {
                        for (int f = 0; f < frameCount; f++)
                            ips[f] = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(off + f * 4, 4));
                    }
                    _acc.ActiveStacks[firstId + (uint)i] = ips;
                    off += stackBytes;
                }
            }

            private void ReadSequencePointBlock()
            {
                int blockSize = ReadInt32();
                Align4();
                if (blockSize > 0)
                {
                    EnsureScratch(blockSize);
                    ReadInto(_scratch, blockSize);
                    ReadOnlySpan<byte> span = _scratch.AsSpan(0, blockSize);
                    if (blockSize >= 12)
                    {
                        int threadCount = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(8, 4));
                        int off = 12;
                        for (int i = 0; i < threadCount && off + 12 <= blockSize; i++)
                        {
                            ulong tid = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(off, 8));
                            uint spSeq = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(off + 8, 4));
                            off += 12;
                            if (_acc.LastSeqByCaptureThread.TryGetValue(tid, out uint prevSeq) && spSeq > prevSeq + 1)
                            {
                                _acc.DroppedEvents += (long)(spSeq - prevSeq - 1);
                            }
                            _acc.LastSeqByCaptureThread[tid] = spSeq;
                        }
                    }
                }
                // SPBlock 是栈 ID 作用域屏障：后续 EventBlock 只能引用本 SPBlock 之后新出现的 StackBlock
                _acc.ActiveStacks.Clear();
            }

            private void SkipUnknownBlock()
            {
                int blockSize = ReadInt32();
                Align4();
                if (blockSize > 0)
                {
                    EnsureScratch(blockSize);
                    ReadInto(_scratch, blockSize);
                }
            }

            private void ReadEventOrMetadataBlock(bool isMetadataBlock)
            {
                int blockSize = ReadInt32();
                Align4();
                if (blockSize <= 0)
                    return;

                EnsureScratch(blockSize);
                ReadInto(_scratch, blockSize);
                ReadOnlySpan<byte> span = _scratch.AsSpan(0, blockSize);
                if (blockSize < 20)
                    return;

                short headerSize = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(0, 2));
                short flags = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(2, 2));
                bool compressed = (flags & 1) != 0;

                int off = headerSize;
                if (off < 20 || off > blockSize)
                    return;

                // 压缩块内的增量状态在每个 EventBlock / MetadataBlock 开头归零
                uint prevMetaId = 0;
                uint prevSeq = 0;
                ulong prevCaptureThreadId = 0;
                uint prevCaptureProc = 0;
                ulong prevThreadId = 0;
                uint prevStackId = 0;
                ulong prevTimestamp = 0;
                uint prevPayloadSize = 0;

                while (off < blockSize)
                {
                    uint metaId;
                    ulong threadId;
                    uint stackId;
                    ulong timestamp;
                    ReadOnlySpan<byte> payload;

                    if (compressed)
                    {
                        byte evtFlags = span[off++];
                        if ((evtFlags & 1) != 0)
                            prevMetaId = ReadVarUInt32(span, ref off);

                        if ((evtFlags & 2) != 0)
                        {
                            prevSeq += ReadVarUInt32(span, ref off);
                            prevCaptureThreadId = ReadVarUInt64(span, ref off);
                            prevCaptureProc = ReadVarUInt32(span, ref off);
                        }
                        if (prevMetaId != 0)
                            prevSeq++;

                        if ((evtFlags & 4) != 0)
                            prevThreadId = ReadVarUInt64(span, ref off);
                        if ((evtFlags & 8) != 0)
                            prevStackId = ReadVarUInt32(span, ref off);

                        prevTimestamp += ReadVarUInt64(span, ref off);

                        if ((evtFlags & 16) != 0)
                            off += 16; // ActivityId
                        if ((evtFlags & 32) != 0)
                            off += 16; // RelatedActivityId

                        if ((evtFlags & 128) != 0)
                            prevPayloadSize = ReadVarUInt32(span, ref off);

                        if (off + (int)prevPayloadSize > blockSize)
                            break;

                        metaId = prevMetaId;
                        threadId = prevThreadId;
                        stackId = prevStackId;
                        timestamp = prevTimestamp;
                        payload = span.Slice(off, (int)prevPayloadSize);
                        off += (int)prevPayloadSize;

                        if (!isMetadataBlock && metaId != 0)
                            TrackSequence(prevCaptureThreadId, prevSeq);
                        _ = prevCaptureProc;
                    }
                    else
                    {
                        if (off + 4 > blockSize)
                            break;
                        int eventSize = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(off, 4));
                        off += 4;
                        int eventStart = off;
                        if (eventSize < 76 || eventStart + eventSize > blockSize)
                            break;

                        uint rawMeta = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(off, 4));
                        metaId = rawMeta & 0x7FFFFFFFU;
                        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(off + 4, 4));
                        threadId = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(off + 8, 8));
                        ulong captureTid = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(off + 16, 8));
                        stackId = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(off + 28, 4));
                        timestamp = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(off + 32, 8));
                        uint payloadSize = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(off + 72, 4));

                        if (off + 76 + (int)payloadSize > blockSize)
                            break;

                        payload = span.Slice(off + 76, (int)payloadSize);
                        off = (eventStart + eventSize + 3) & ~3;

                        if (!isMetadataBlock && metaId != 0)
                            TrackSequence(captureTid, seq);
                    }

                    if (isMetadataBlock || metaId == 0)
                        ParseMetadataPayload(payload);
                    else
                        HandleEvent((int)metaId, threadId, stackId, timestamp, payload);
                }
            }

            private void TrackSequence(ulong captureTid, uint seq)
            {
                if (captureTid == 0 || seq == 0)
                    return;
                if (_acc.LastSeqByCaptureThread.TryGetValue(captureTid, out uint prev))
                {
                    if (prev > 0 && seq > prev + 1 && (seq - prev) < 1_000_000U)
                        _acc.DroppedEvents += (long)(seq - prev - 1);
                }
                _acc.LastSeqByCaptureThread[captureTid] = seq;
            }

            private void ParseMetadataPayload(ReadOnlySpan<byte> payload)
            {
                if (payload.Length < 24)
                    return;
                int off = 0;
                int definedId = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(off, 4));
                off += 4;
                string providerName = ReadUtf16Z(payload, ref off);
                if (off + 4 > payload.Length)
                    return;
                int eventId = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(off, 4));
                off += 4;
                _ = ReadUtf16Z(payload, ref off); // EventName
                if (off + 16 > payload.Length)
                    return;
                off += 8; // Keywords
                int version = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(off, 4));

                KnownEventKind kind = KnownEventKind.Other;
                if (providerName.Equals(ProviderSampleProfiler, StringComparison.OrdinalIgnoreCase))
                {
                    kind = KnownEventKind.CpuSample;
                }
                else if (providerName.Equals(ProviderDotNetRuntime, StringComparison.OrdinalIgnoreCase))
                {
                    if (eventId == 1) kind = KnownEventKind.GcStart;
                    else if (eventId == 2) kind = KnownEventKind.GcEnd;
                    else if (eventId == 3) kind = KnownEventKind.GcRestartEEEnd;
                    else if (eventId == 9) kind = KnownEventKind.GcSuspendEEBegin;
                    else if (eventId == 10) kind = KnownEventKind.GcAllocationTick;
                    else if (eventId == 143) kind = KnownEventKind.MethodLoadOrRundown;
                    else if (eventId == 152) kind = KnownEventKind.ModuleLoadOrRundown;
                    else if (eventId == 151) kind = KnownEventKind.DomainModuleLoadOrRundown;
                }
                else if (providerName.Equals(ProviderDotNetRundown, StringComparison.OrdinalIgnoreCase))
                {
                    if (eventId == 143 || eventId == 144) kind = KnownEventKind.MethodLoadOrRundown;
                    else if (eventId == 153 || eventId == 154) kind = KnownEventKind.ModuleLoadOrRundown;
                    else if (eventId == 151 || eventId == 152) kind = KnownEventKind.DomainModuleLoadOrRundown;
                }

                _acc.Metadata[definedId] = new MetadataEntry
                {
                    MetadataId = definedId,
                    ProviderName = providerName,
                    EventId = eventId,
                    Version = version,
                    Kind = kind
                };
            }

            private void HandleEvent(int metaId, ulong threadId, uint stackId, ulong timestamp, ReadOnlySpan<byte> payload)
            {
                if (!_acc.Metadata.TryGetValue(metaId, out var meta) || meta.Kind == KnownEventKind.Other)
                    return;

                switch (meta.Kind)
                {
                    case KnownEventKind.CpuSample:
                    {
                        if (stackId != 0 && _acc.ActiveStacks.TryGetValue(stackId, out var ips) && ips.Length > 0)
                            _acc.CpuSamples.Add(new CpuSampleRecord(threadId, ips));
                        break;
                    }

                    case KnownEventKind.GcStart:
                    {
                        uint count = 0, depth = 0, reason = 0, gcType = 0;
                        if (meta.Version >= 1 && payload.Length >= 16)
                        {
                            count = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
                            depth = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(4, 4));
                            reason = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(8, 4));
                            gcType = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(12, 4));
                        }
                        else if (payload.Length >= 8)
                        {
                            count = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
                            reason = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(4, 4));
                        }
                        _acc.GcEvents.Add(new GcLifecycleRecord(KnownEventKind.GcStart, timestamp, _acc.GcEvents.Count, count, depth, reason, gcType));
                        break;
                    }

                    case KnownEventKind.GcEnd:
                    {
                        uint count = 0, depth = 0;
                        if (meta.Version >= 1 && payload.Length >= 8)
                        {
                            count = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
                            depth = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(4, 4));
                        }
                        else if (payload.Length >= 6)
                        {
                            count = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
                            depth = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(4, 2));
                        }
                        _acc.GcEvents.Add(new GcLifecycleRecord(KnownEventKind.GcEnd, timestamp, _acc.GcEvents.Count, count, depth, 0, 0));
                        break;
                    }

                    case KnownEventKind.GcSuspendEEBegin:
                    {
                        uint reason = 0, count = 0;
                        if (meta.Version >= 1 && payload.Length >= 8)
                        {
                            reason = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
                            count = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(4, 4));
                        }
                        else if (payload.Length >= 2)
                        {
                            reason = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(0, 2));
                        }
                        _acc.GcEvents.Add(new GcLifecycleRecord(KnownEventKind.GcSuspendEEBegin, timestamp, _acc.GcEvents.Count, count, 0, reason, 0));
                        break;
                    }

                    case KnownEventKind.GcRestartEEEnd:
                    {
                        _acc.GcEvents.Add(new GcLifecycleRecord(KnownEventKind.GcRestartEEEnd, timestamp, _acc.GcEvents.Count, 0, 0, 0, 0));
                        break;
                    }

                    case KnownEventKind.GcAllocationTick:
                    {
                        if (payload.Length < 8)
                            return;
                        uint amount32 = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
                        uint allocKind = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(4, 4));
                        ulong bytes = amount32;
                        string typeName = "Unknown";

                        // V2 / V3 / V4 共享前部布局：+0 Amount32, +4 Kind, +8 ClrInstId(2), +10 Amount64(8), +18 TypeID(ptrSize), +18+ptrSize TypeName(UTF16Z)
                        int typeNameOff = 18 + _acc.PointerSize;
                        if (meta.Version >= 2 && payload.Length >= typeNameOff + 2)
                        {
                            ulong amount64 = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(10, 8));
                            if (amount64 > 0)
                                bytes = amount64;
                            int off = typeNameOff;
                            string parsedType = ReadUtf16Z(payload, ref off);
                            if (!string.IsNullOrEmpty(parsedType))
                                typeName = parsedType;
                        }

                        ulong[] ips = (stackId != 0 && _acc.ActiveStacks.TryGetValue(stackId, out var found))
                            ? found
                            : Array.Empty<ulong>();
                        _acc.AllocSamples.Add(new AllocSampleRecord(threadId, bytes, allocKind, typeName, ips));
                        break;
                    }

                    case KnownEventKind.MethodLoadOrRundown:
                    {
                        // +0 MethodID(8), +8 ModuleID(8), +16 StartAddr(8), +24 MethodSize(4), +28 Token(4), +32 Flags(4), +36 Namespace/Name/Sig
                        if (payload.Length < 38)
                            return;
                        ulong moduleId = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(8, 8));
                        ulong startAddr = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(16, 8));
                        uint methodSize = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(24, 4));
                        if (startAddr == 0 || methodSize == 0)
                            return;

                        int off = 36;
                        string ns = ReadUtf16Z(payload, ref off);
                        string name = ReadUtf16Z(payload, ref off);
                        string fullName = string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
                        if (string.IsNullOrEmpty(fullName))
                            return;

                        _acc.Methods.Add(new ManagedMethodRange(startAddr, startAddr + methodSize, moduleId, fullName, _acc.Methods.Count));
                        break;
                    }

                    case KnownEventKind.ModuleLoadOrRundown:
                    {
                        // +0 ModuleID(8), +8 AssemblyID(8), +16 Flags(4), +20 Reserved1(4), +24 ModuleILPath(UTF16Z)
                        if (payload.Length < 26)
                            return;
                        ulong moduleId = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(0, 8));
                        int off = 24;
                        string ilPath = ReadUtf16Z(payload, ref off);
                        RegisterModuleName(moduleId, ilPath);
                        break;
                    }

                    case KnownEventKind.DomainModuleLoadOrRundown:
                    {
                        // +0 ModuleID(8), +8 AssemblyID(8), +16 AppDomainID(8), +24 Flags(4), +28 Reserved1(4), +32 ModuleILPath(UTF16Z)
                        if (payload.Length < 34)
                            return;
                        ulong moduleId = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(0, 8));
                        int off = 32;
                        string ilPath = ReadUtf16Z(payload, ref off);
                        RegisterModuleName(moduleId, ilPath);
                        break;
                    }
                }
            }

            private void RegisterModuleName(ulong moduleId, string ilPath)
            {
                if (moduleId == 0 || string.IsNullOrWhiteSpace(ilPath))
                    return;
                string name = ilPath.Trim();
                int lastSep = name.LastIndexOfAny(new[] { '\\', '/' });
                if (lastSep >= 0 && lastSep < name.Length - 1)
                    name = name.Substring(lastSep + 1);
                if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    name = name.Substring(0, name.Length - 4);
                }
                if (!string.IsNullOrWhiteSpace(name))
                    _acc.Modules[moduleId] = name;
            }

            private static string ReadUtf16Z(ReadOnlySpan<byte> span, ref int off)
            {
                int start = off;
                while (off + 1 < span.Length)
                {
                    if (span[off] == 0 && span[off + 1] == 0)
                    {
                        string s = Encoding.Unicode.GetString(span.Slice(start, off - start));
                        off += 2;
                        return s;
                    }
                    off += 2;
                }
                return string.Empty;
            }

            private static uint ReadVarUInt32(ReadOnlySpan<byte> span, ref int off)
            {
                uint result = 0;
                int shift = 0;
                while (off < span.Length && shift < 35)
                {
                    byte b = span[off++];
                    result |= (uint)(b & 0x7F) << shift;
                    if ((b & 0x80) == 0)
                        break;
                    shift += 7;
                }
                return result;
            }

            private static ulong ReadVarUInt64(ReadOnlySpan<byte> span, ref int off)
            {
                ulong result = 0;
                int shift = 0;
                while (off < span.Length && shift < 70)
                {
                    byte b = span[off++];
                    result |= (ulong)(b & 0x7F) << shift;
                    if ((b & 0x80) == 0)
                        break;
                    shift += 7;
                }
                return result;
            }

            private void Align4()
            {
                int pad = (int)((4 - (_pos & 3)) & 3);
                if (pad > 0)
                    ReadInto(_scratch, pad);
            }

            private void EnsureScratch(int size)
            {
                if (_scratch.Length < size)
                {
                    int next = _scratch.Length;
                    while (next < size)
                        next = Math.Min(int.MaxValue, next * 2);
                    _scratch = new byte[Math.Max(size, next)];
                }
            }

            private int ReadByteOrEof()
            {
                int b = _stream.ReadByte();
                if (b >= 0)
                    _pos++;
                return b;
            }

            private byte ReadByte()
            {
                int b = _stream.ReadByte();
                if (b < 0)
                    throw new EndOfStreamException($"Unexpected EOF in NetTrace stream at offset {_pos}.");
                _pos++;
                return (byte)b;
            }

            private int ReadInt32()
            {
                ReadInto(_scratch, 4);
                return BinaryPrimitives.ReadInt32LittleEndian(_scratch.AsSpan(0, 4));
            }

            private byte[] ReadBytes(int count)
            {
                byte[] buf = new byte[count];
                ReadInto(buf, count);
                return buf;
            }

            private void ReadInto(byte[] dst, int count)
            {
                int total = 0;
                while (total < count)
                {
                    int n = _stream.Read(dst, total, count - total);
                    if (n <= 0)
                        throw new EndOfStreamException($"Unexpected EOF in NetTrace stream at offset {_pos} (need {count - total} more bytes).");
                    total += n;
                    _pos += n;
                }
            }
        }

        // ==================== 符号还原与热点聚合 ====================

        private readonly struct NativeModuleRange
        {
            public readonly ulong Start;
            public readonly ulong End;
            public readonly string Name;

            public NativeModuleRange(ulong start, ulong end, string name)
            {
                Start = start;
                End = end;
                Name = name;
            }
        }

        private sealed class ResolvedFrame
        {
            public string Method = string.Empty;
            public string Assembly = string.Empty;
            public bool IsNative;
            public bool IsUnknown;
            public bool IsRuntimeOrBcl;
            public bool IsEngineOrFramework;
        }

        private sealed class SymbolTable
        {
            private readonly ManagedMethodRange[] _managed;
            private readonly ulong[] _managedMaxEndPrefix;
            private readonly NativeModuleRange[] _native;
            private readonly Dictionary<ulong, string> _modules;
            private readonly Dictionary<ulong, ResolvedFrame> _cache = new Dictionary<ulong, ResolvedFrame>(4096);

            public int ManagedMethodCount => _managed.Length;
            public int ModuleCount => _modules.Count;

            public SymbolTable(List<ManagedMethodRange> managed, Dictionary<ulong, string> modules, List<NativeModuleRange> native)
            {
                // 同一起始地址按出现顺序保留最新（覆盖 Tier-0 -> Tier-1 重编或重载后的旧映射）
                _managed = managed.OrderBy(m => m.Start).ThenBy(m => m.Order).ToArray();
                _managedMaxEndPrefix = new ulong[_managed.Length];
                ulong curMax = 0;
                for (int i = 0; i < _managed.Length; i++)
                {
                    if (_managed[i].End > curMax)
                        curMax = _managed[i].End;
                    _managedMaxEndPrefix[i] = curMax;
                }
                _native = native.OrderBy(n => n.Start).ToArray();
                _modules = modules;
            }

            public ResolvedFrame Resolve(ulong ip)
            {
                if (_cache.TryGetValue(ip, out var cached))
                    return cached;

                var frame = ResolveUncached(ip);
                _cache[ip] = frame;
                return frame;
            }

            private ResolvedFrame ResolveUncached(ulong ip)
            {
                // 1. 二分定位最后一个 Start <= ip 的托管方法，并向前扫描可能的重叠区间（优先命中最新 Order）
                if (_managed.Length > 0)
                {
                    int lo = 0, hi = _managed.Length - 1, idx = -1;
                    while (lo <= hi)
                    {
                        int mid = lo + ((hi - lo) >> 1);
                        if (_managed[mid].Start <= ip)
                        {
                            idx = mid;
                            lo = mid + 1;
                        }
                        else
                        {
                            hi = mid - 1;
                        }
                    }

                    int bestIdx = -1;
                    int bestOrder = -1;
                    while (idx >= 0 && _managedMaxEndPrefix[idx] > ip)
                    {
                        ref readonly var m = ref _managed[idx];
                        if (ip >= m.Start && ip < m.End && m.Order > bestOrder)
                        {
                            bestIdx = idx;
                            bestOrder = m.Order;
                        }
                        idx--;
                    }

                    if (bestIdx >= 0)
                    {
                        ref readonly var m = ref _managed[bestIdx];
                        string asm = _modules.TryGetValue(m.ModuleId, out var modName) ? modName : "DynamicMethod";
                        bool isBcl = IsBclOrInfrastructureAssembly(asm, m.FullName);
                        return new ResolvedFrame
                        {
                            Method = m.FullName,
                            Assembly = asm,
                            IsNative = false,
                            IsUnknown = false,
                            IsRuntimeOrBcl = isBcl,
                            IsEngineOrFramework = isBcl || IsEngineOrFrameworkAssembly(asm)
                        };
                    }
                }

                // 2. 回退匹配进程原生模块（如 opengl32.dll / nvoglv64.dll / coreclr.dll / ntdll.dll）
                if (_native.Length > 0)
                {
                    int lo = 0, hi = _native.Length - 1, idx = -1;
                    while (lo <= hi)
                    {
                        int mid = lo + ((hi - lo) >> 1);
                        if (_native[mid].Start <= ip)
                        {
                            idx = mid;
                            lo = mid + 1;
                        }
                        else
                        {
                            hi = mid - 1;
                        }
                    }
                    if (idx >= 0 && ip >= _native[idx].Start && ip < _native[idx].End)
                    {
                        string mod = _native[idx].Name;
                        return new ResolvedFrame
                        {
                            Method = $"[native] {mod}",
                            Assembly = $"[native] {mod}",
                            IsNative = true,
                            IsUnknown = false,
                            IsRuntimeOrBcl = true,
                            IsEngineOrFramework = true
                        };
                    }
                }

                return new ResolvedFrame
                {
                    Method = $"[unknown] 0x{ip:X}",
                    Assembly = "[unknown]",
                    IsNative = true,
                    IsUnknown = true,
                    IsRuntimeOrBcl = true,
                    IsEngineOrFramework = true
                };
            }

            internal static bool IsBclOrInfrastructureAssembly(string asm, string fullName)
            {
                if (string.IsNullOrEmpty(asm))
                    return true;
                if (asm.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
                    asm.Equals("System", StringComparison.OrdinalIgnoreCase) ||
                    asm.Equals("mscorlib", StringComparison.OrdinalIgnoreCase) ||
                    asm.Equals("netstandard", StringComparison.OrdinalIgnoreCase) ||
                    asm.Equals("WindowsBase", StringComparison.OrdinalIgnoreCase) ||
                    asm.Equals("Microsoft.CSharp", StringComparison.OrdinalIgnoreCase) ||
                    asm.StartsWith("Microsoft.VisualBasic", StringComparison.OrdinalIgnoreCase) ||
                    asm.StartsWith("Microsoft.Extensions.", StringComparison.OrdinalIgnoreCase) ||
                    asm.StartsWith("Microsoft.Win32", StringComparison.OrdinalIgnoreCase) ||
                    asm.Equals("Newtonsoft.Json", StringComparison.OrdinalIgnoreCase) ||
                    asm.Equals("SdvDevBridge", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                if (fullName.StartsWith("System.", StringComparison.Ordinal) ||
                    fullName.StartsWith("Internal.", StringComparison.Ordinal))
                {
                    return true;
                }
                return false;
            }

            /// <summary>
            /// 判断程序集是否属于游戏引擎 / SMAPI（含 `smapi-internal` 全部内置组件）/ Harmony / 宿主运行时框架层（而非第三方模组）。
            /// `allocations.byCaller` 会穿透这些框架层，将诸如“SpaceCore / Automate 反复调 SMAPI `BaseContentManager.Load` / `SMAPI.Toolkit.PathUtilities`”
            /// 或“模组调原版 `SpriteText.drawString` 引发正则分配”统一合并归因到触发调用的第三方模组程序集与入口方法；
            /// 若整条调用栈上不存在第三方模组，再回退归属到原版/SMAPI 自身基线，确保各条目占比总和严格守恒于 100%。
            /// </summary>
            internal static bool IsEngineOrFrameworkAssembly(string asm)
            {
                if (string.IsNullOrEmpty(asm))
                    return true;
                return asm.Equals("StardewModdingAPI", StringComparison.OrdinalIgnoreCase) ||
                       asm.StartsWith("StardewModdingAPI.", StringComparison.OrdinalIgnoreCase) ||
                       asm.Equals("SMAPI.Toolkit", StringComparison.OrdinalIgnoreCase) ||
                       asm.StartsWith("SMAPI.Toolkit.", StringComparison.OrdinalIgnoreCase) ||
                       asm.Equals("Stardew Valley", StringComparison.OrdinalIgnoreCase) ||
                       asm.StartsWith("StardewValley.", StringComparison.OrdinalIgnoreCase) ||
                       asm.Equals("MonoGame.Framework", StringComparison.OrdinalIgnoreCase) ||
                       asm.Equals("xTile", StringComparison.OrdinalIgnoreCase) ||
                       asm.Equals("TMXTile", StringComparison.OrdinalIgnoreCase) ||
                       asm.Equals("BmFont", StringComparison.OrdinalIgnoreCase) ||
                       asm.Equals("CPExtBmFont", StringComparison.OrdinalIgnoreCase) ||
                       asm.Equals("SkiaSharp", StringComparison.OrdinalIgnoreCase) ||
                       asm.Equals("TextCopy", StringComparison.OrdinalIgnoreCase) ||
                       asm.Equals("Lidgren.Network", StringComparison.OrdinalIgnoreCase) ||
                       asm.Equals("Steamworks.NET", StringComparison.OrdinalIgnoreCase) ||
                       asm.StartsWith("GalaxyCSharp", StringComparison.OrdinalIgnoreCase) ||
                       asm.Equals("0Harmony", StringComparison.OrdinalIgnoreCase) ||
                       asm.StartsWith("MonoMod.", StringComparison.OrdinalIgnoreCase) ||
                       asm.StartsWith("Mono.Cecil", StringComparison.OrdinalIgnoreCase) ||
                       asm.Equals("Pintail", StringComparison.OrdinalIgnoreCase) ||
                       asm.StartsWith("Pintail.", StringComparison.OrdinalIgnoreCase) ||
                       asm.Equals("Nanoray.Pintail", StringComparison.OrdinalIgnoreCase) ||
                       asm.Equals("Pathoschild.Http.Client", StringComparison.OrdinalIgnoreCase) ||
                       asm.Equals("Markdig", StringComparison.OrdinalIgnoreCase) ||
                       asm.Equals("VdfConverter", StringComparison.OrdinalIgnoreCase) ||
                       asm.Equals("DynamicMethod", StringComparison.OrdinalIgnoreCase) ||
                       asm.Equals("Anonymously Hosted DynamicMethods Assembly", StringComparison.OrdinalIgnoreCase) ||
                       asm.StartsWith("Microsoft.PowerShell", StringComparison.OrdinalIgnoreCase) ||
                       asm.Equals("pwsh", StringComparison.OrdinalIgnoreCase);
            }
        }

        private sealed class MethodCpuAcc
        {
            public string Method = string.Empty;
            public string Assembly = string.Empty;
            public int SelfSamples;
            public int InclusiveSamples;
            public readonly Dictionary<string, int> CallStacks = new Dictionary<string, int>(StringComparer.Ordinal);
            public readonly Dictionary<string, int> Callees = new Dictionary<string, int>(StringComparer.Ordinal);
        }

        private sealed class AssemblyCpuAcc
        {
            public string Assembly = string.Empty;
            public int SelfSamples;
            public int InclusiveSamples;
        }

        private sealed class AllocTypeAcc
        {
            public string Type = string.Empty;
            public ulong Bytes;
            public int Ticks;
            public int LohTicks;
            public int PohTicks;
            public readonly Dictionary<string, ulong> Allocators = new Dictionary<string, ulong>(StringComparer.Ordinal);
        }

        private sealed class AllocSiteAcc
        {
            public string Method = string.Empty;
            public string Assembly = string.Empty;
            public ulong Bytes;
            public int Ticks;
            public readonly Dictionary<string, ulong> Types = new Dictionary<string, ulong>(StringComparer.Ordinal);
            public readonly Dictionary<string, ulong> CallStacks = new Dictionary<string, ulong>(StringComparer.Ordinal);
        }

        private sealed class AllocCallerAcc
        {
            public string Assembly = string.Empty;
            public bool IsThirdPartyMod;
            public ulong Bytes;
            public int Ticks;
            public readonly Dictionary<string, ulong> Methods = new Dictionary<string, ulong>(StringComparer.Ordinal);
            public readonly Dictionary<string, ulong> Types = new Dictionary<string, ulong>(StringComparer.Ordinal);
        }

        private sealed class ThreadAcc
        {
            public ulong ThreadId;
            public int TotalSamples;
            public int ActiveCpuSamples;
            public ulong AllocBytes;
            public bool SawGameLoop;
        }

        /// <summary>
        /// `Microsoft-DotNETCore-SampleProfiler` 是全线程挂钟采样器，会把休眠中的线程池/管道监听线程、SMAPI 控制台 `Console.ReadLine` 阻塞线程、
        /// 以及 MonoGame 60 FPS 固定步长限帧器的空等（`Game.Tick -> Thread.Sleep` / `Game.AdvanceElapsedTime`）一并采样进来，
        /// 导致这些空等样本占掉 90%+ 比例淹没真正的游戏/模组 CPU 热点。
        /// 仅过滤上述明确的空闲等待栈；若模组在自身回调内误调 `Thread.Sleep` / `Task.Wait` 阻塞主循环（父帧不是 `Game.Tick`），仍会作为活跃热点暴露出来！
        /// </summary>
        private static bool IsIdleBackgroundWaitStack(ResolvedFrame[] frames, bool onGameLoopThread)
        {
            if (frames.Length == 0)
                return false;

            // MonoGame 固定步长 60 FPS 帧间限速空等（`Game.Tick -> Thread.Sleep` 或末尾自旋 `Game.AdvanceElapsedTime`）
            if (frames[0].Method.Equals("Microsoft.Xna.Framework.Game.AdvanceElapsedTime", StringComparison.Ordinal))
                return true;
            if (frames[0].Method.Equals("System.Threading.Thread.Sleep", StringComparison.Ordinal) &&
                frames.Length >= 2 &&
                frames[1].Method.StartsWith("Microsoft.Xna.Framework.Game.Tick", StringComparison.Ordinal))
            {
                return true;
            }

            if (onGameLoopThread)
                return false;

            int checkDepth = Math.Min(frames.Length, 2);
            for (int i = 0; i < checkDepth; i++)
            {
                string m = frames[i].Method;
                if (m.Contains("GetQueuedCompletionStatus", StringComparison.Ordinal) ||
                    m.Contains("IOCompletionPoller.Poll", StringComparison.Ordinal) ||
                    m.Contains("LowLevelLifoSemaphore.WaitForSignal", StringComparison.Ordinal) ||
                    m.Contains("WaitHandle.WaitOne", StringComparison.Ordinal) ||
                    m.Contains("WaitHandle.WaitMultiple", StringComparison.Ordinal) ||
                    m.Contains("WaitHandle.WaitAny", StringComparison.Ordinal) ||
                    m.Contains("Monitor.Wait", StringComparison.Ordinal) ||
                    m.Contains("Monitor.ObjWait", StringComparison.Ordinal) ||
                    m.Contains("ManualResetEventSlim.Wait", StringComparison.Ordinal) ||
                    m.Contains("SemaphoreSlim.Wait", StringComparison.Ordinal) ||
                    m.Equals("System.Threading.Thread.Sleep", StringComparison.Ordinal) ||
                    m.Contains("WindowsConsoleStream.ReadFileNative", StringComparison.Ordinal) ||
                    m.Contains("ConsoleStream.Read", StringComparison.Ordinal) ||
                    m.Contains("ConnectNamedPipe", StringComparison.Ordinal) ||
                    m.Contains("WaitForConnection", StringComparison.Ordinal) ||
                    m.Contains("PortableThreadPool+GateThread", StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        private static ProfileStackReport BuildReport(
            int pid,
            string instance,
            double elapsedSec,
            int top,
            TraceAccumulator acc,
            List<NativeModuleRange> nativeModules,
            bool includeCpuSamples)
        {
            var symbols = new SymbolTable(acc.Methods, acc.Modules, nativeModules);
            long totalFrames = 0;
            long symbolizedFrames = 0;

            var methodAcc = new Dictionary<string, MethodCpuAcc>(StringComparer.Ordinal);
            var asmAcc = new Dictionary<string, AssemblyCpuAcc>(StringComparer.OrdinalIgnoreCase);
            var threadAcc = new Dictionary<ulong, ThreadAcc>();

            var seenMethods = new HashSet<string>(StringComparer.Ordinal);
            var seenAsms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            int activeCpuSamples = 0;
            int idleWaitSamples = 0;

            // 先预处理每条样本的栈帧，并识别出包含游戏主循环的线程，避免主线程卡在 Sleep/Wait 时被误过滤
            var resolvedCpuSamples = new List<(ulong ThreadId, ResolvedFrame[] Frames, bool IsGameLoop)>(acc.CpuSamples.Count);
            var gameLoopThreads = new HashSet<ulong>();
            foreach (var sample in acc.CpuSamples)
            {
                int n = sample.Ips.Length;
                if (n == 0)
                    continue;
                var frames = new ResolvedFrame[n];
                bool isGame = false;
                for (int i = 0; i < n; i++)
                {
                    var rf = symbols.Resolve(sample.Ips[i]);
                    frames[i] = rf;
                    totalFrames++;
                    if (!rf.IsUnknown)
                        symbolizedFrames++;
                    if (!isGame &&
                        (rf.Method.StartsWith("StardewValley.Game1.", StringComparison.Ordinal) ||
                         rf.Method.StartsWith("StardewValley.GameRunner.", StringComparison.Ordinal)))
                    {
                        isGame = true;
                    }
                }
                if (isGame)
                    gameLoopThreads.Add(sample.ThreadId);
                resolvedCpuSamples.Add((sample.ThreadId, frames, isGame));
            }

            // CoreCLR EventPipe StackBlock: ips[0] = 栈顶(叶/正在执行的函数)，ips[^1] = 栈底(线程入口)
            foreach (var (tid, frames, isGame) in resolvedCpuSamples)
            {
                if (!threadAcc.TryGetValue(tid, out var tAcc))
                {
                    tAcc = new ThreadAcc { ThreadId = tid };
                    threadAcc[tid] = tAcc;
                }
                tAcc.TotalSamples++;
                bool onGameThread = isGame || gameLoopThreads.Contains(tid);
                if (onGameThread)
                    tAcc.SawGameLoop = true;

                if (IsIdleBackgroundWaitStack(frames, onGameThread))
                {
                    idleWaitSamples++;
                    continue;
                }

                activeCpuSamples++;
                tAcc.ActiveCpuSamples++;

                int n = frames.Length;
                // Leaf (Self) frame
                var leaf = frames[0];
                string leafKey = $"{leaf.Assembly}!{leaf.Method}";
                if (!methodAcc.TryGetValue(leafKey, out var leafM))
                {
                    leafM = new MethodCpuAcc { Method = leaf.Method, Assembly = leaf.Assembly };
                    methodAcc[leafKey] = leafM;
                }
                leafM.SelfSamples++;
                string compactStack = FormatCompactCallStack(frames, maxFrames: 6);
                leafM.CallStacks[compactStack] = leafM.CallStacks.TryGetValue(compactStack, out int sc) ? sc + 1 : 1;

                if (!asmAcc.TryGetValue(leaf.Assembly, out var leafAsm))
                {
                    leafAsm = new AssemblyCpuAcc { Assembly = leaf.Assembly };
                    asmAcc[leaf.Assembly] = leafAsm;
                }
                leafAsm.SelfSamples++;

                // Inclusive frames (dedup per sample to handle recursion cleanly)
                seenMethods.Clear();
                seenAsms.Clear();
                for (int i = 0; i < n; i++)
                {
                    var f = frames[i];
                    string mk = $"{f.Assembly}!{f.Method}";
                    if (seenMethods.Add(mk))
                    {
                        if (!methodAcc.TryGetValue(mk, out var ma))
                        {
                            ma = new MethodCpuAcc { Method = f.Method, Assembly = f.Assembly };
                            methodAcc[mk] = ma;
                        }
                        ma.InclusiveSamples++;
                        if (i > 0)
                        {
                            string callee = ShortenMethodName(frames[i - 1].Method);
                            ma.Callees[callee] = ma.Callees.TryGetValue(callee, out int cc) ? cc + 1 : 1;
                        }
                    }

                    if (seenAsms.Add(f.Assembly))
                    {
                        if (!asmAcc.TryGetValue(f.Assembly, out var aa))
                        {
                            aa = new AssemblyCpuAcc { Assembly = f.Assembly };
                            asmAcc[f.Assembly] = aa;
                        }
                        aa.InclusiveSamples++;
                    }
                }
            }

            // 聚合 GCAllocationTick 分配归因（同时输出底层直接点 `topSites` 与穿透引擎/SMAPI 的调用方汇总 `byCaller`）
            ulong totalAllocBytes = 0;
            ulong lohAllocBytes = 0;
            ulong pohAllocBytes = 0;
            var allocCallers = new Dictionary<string, AllocCallerAcc>(StringComparer.OrdinalIgnoreCase);
            var allocTypes = new Dictionary<string, AllocTypeAcc>(StringComparer.Ordinal);
            var allocSites = new Dictionary<string, AllocSiteAcc>(StringComparer.Ordinal);

            foreach (var al in acc.AllocSamples)
            {
                totalAllocBytes += al.Bytes;
                if (al.Kind == 1) lohAllocBytes += al.Bytes;
                else if (al.Kind == 2) pohAllocBytes += al.Bytes;

                if (!threadAcc.TryGetValue(al.ThreadId, out var tAcc))
                {
                    tAcc = new ThreadAcc { ThreadId = al.ThreadId };
                    threadAcc[al.ThreadId] = tAcc;
                }
                tAcc.AllocBytes += al.Bytes;

                int n = al.Ips.Length;
                var frames = n > 0 ? new ResolvedFrame[n] : Array.Empty<ResolvedFrame>();
                ResolvedFrame? ownerFrame = null;
                ResolvedFrame? modCallerFrame = null;
                for (int i = 0; i < n; i++)
                {
                    var rf = symbols.Resolve(al.Ips[i]);
                    frames[i] = rf;
                    totalFrames++;
                    if (!rf.IsUnknown)
                        symbolizedFrames++;
                    if (ownerFrame == null && !rf.IsRuntimeOrBcl)
                        ownerFrame = rf;
                    if (modCallerFrame == null && !rf.IsEngineOrFramework)
                        modCallerFrame = rf;
                    if (!tAcc.SawGameLoop &&
                        (rf.Method.StartsWith("StardewValley.Game1.", StringComparison.Ordinal) ||
                         rf.Method.StartsWith("StardewValley.GameRunner.", StringComparison.Ordinal)))
                    {
                        tAcc.SawGameLoop = true;
                    }
                }
                if (ownerFrame == null && n > 0)
                    ownerFrame = frames[0];

                ResolvedFrame? callerFrame = modCallerFrame ?? ownerFrame;
                string callerAsm = callerFrame?.Assembly ?? "[unknown]";
                string callerMethodShort = ShortenMethodName(callerFrame?.Method ?? "[no-stack]");
                bool callerIsMod = modCallerFrame != null;

                if (!allocCallers.TryGetValue(callerAsm, out var callerAcc))
                {
                    callerAcc = new AllocCallerAcc { Assembly = callerAsm, IsThirdPartyMod = callerIsMod };
                    allocCallers[callerAsm] = callerAcc;
                }
                callerAcc.Bytes += al.Bytes;
                callerAcc.Ticks++;
                callerAcc.Methods[callerMethodShort] = callerAcc.Methods.TryGetValue(callerMethodShort, out ulong mb) ? mb + al.Bytes : al.Bytes;
                callerAcc.Types[al.TypeName] = callerAcc.Types.TryGetValue(al.TypeName, out ulong ctb) ? ctb + al.Bytes : al.Bytes;

                string ownerMethod = ownerFrame?.Method ?? "[no-stack]";
                string ownerAsm = ownerFrame?.Assembly ?? "[unknown]";
                string ownerKey = $"{ownerAsm}!{ownerMethod}";

                if (!allocTypes.TryGetValue(al.TypeName, out var at))
                {
                    at = new AllocTypeAcc { Type = al.TypeName };
                    allocTypes[al.TypeName] = at;
                }
                at.Bytes += al.Bytes;
                at.Ticks++;
                if (al.Kind == 1) at.LohTicks++;
                else if (al.Kind == 2) at.PohTicks++;
                string shortOwner = ShortenMethodName(ownerMethod);
                at.Allocators[shortOwner] = at.Allocators.TryGetValue(shortOwner, out ulong ob) ? ob + al.Bytes : al.Bytes;

                if (!allocSites.TryGetValue(ownerKey, out var site))
                {
                    site = new AllocSiteAcc { Method = ownerMethod, Assembly = ownerAsm };
                    allocSites[ownerKey] = site;
                }
                site.Bytes += al.Bytes;
                site.Ticks++;
                site.Types[al.TypeName] = site.Types.TryGetValue(al.TypeName, out ulong tb) ? tb + al.Bytes : al.Bytes;
                if (n > 0)
                {
                    string cStack = FormatCompactCallStack(frames, maxFrames: 6);
                    site.CallStacks[cStack] = site.CallStacks.TryGetValue(cStack, out ulong sb) ? sb + al.Bytes : al.Bytes;
                }
            }

            int totalCpu = acc.CpuSamples.Count;
            double cpuDiv = activeCpuSamples > 0 ? activeCpuSamples : 1.0;
            double allocDiv = totalAllocBytes > 0 ? totalAllocBytes : 1.0;

            var report = new ProfileStackReport
            {
                ok = true,
                mode = includeCpuSamples ? "stacks" : "alloc",
                pid = pid,
                instance = instance,
                durationSeconds = Math.Round(elapsedSec, 2),
                resolvedMethods = symbols.ManagedMethodCount,
                resolvedModules = symbols.ModuleCount,
                symbolizedFramePct = totalFrames > 0 ? Math.Round(symbolizedFrames * 100.0 / totalFrames, 1) : 100.0,
                droppedEvents = acc.DroppedEvents
            };

            if (includeCpuSamples)
            {
                report.cpu = new CpuSummary
                {
                    totalSamples = totalCpu,
                    activeSamples = activeCpuSamples,
                    idleWaitSamples = idleWaitSamples,
                    byAssembly = asmAcc.Values
                        .OrderByDescending(a => a.SelfSamples)
                        .ThenByDescending(a => a.InclusiveSamples)
                        .Take(top)
                        .Select(a => new AssemblyCpuItem
                        {
                            assembly = a.Assembly,
                            selfSamples = a.SelfSamples,
                            selfPct = Math.Round(a.SelfSamples * 100.0 / cpuDiv, 2),
                            inclusiveSamples = a.InclusiveSamples,
                            inclusivePct = Math.Round(a.InclusiveSamples * 100.0 / cpuDiv, 2)
                        })
                        .ToList(),
                    topSelf = methodAcc.Values
                        .Where(m => m.SelfSamples > 0)
                        .OrderByDescending(m => m.SelfSamples)
                        .Take(top)
                        .Select(m => new MethodCpuItem
                        {
                            method = m.Method,
                            assembly = m.Assembly,
                            selfSamples = m.SelfSamples,
                            selfPct = Math.Round(m.SelfSamples * 100.0 / cpuDiv, 2),
                            inclusivePct = Math.Round(m.InclusiveSamples * 100.0 / cpuDiv, 2),
                            hottestCallStack = m.CallStacks.OrderByDescending(kv => kv.Value).Select(kv => kv.Key).FirstOrDefault() ?? string.Empty
                        })
                        .ToList(),
                    topInclusive = methodAcc.Values
                        .Where(m => m.InclusiveSamples > 0 && !IsBoilerplateEntryFrame(m.Method))
                        .OrderByDescending(m => m.InclusiveSamples)
                        .ThenByDescending(m => m.SelfSamples)
                        .ThenByDescending(m => m.Callees.Count)
                        .Take(top)
                        .Select(m => new MethodInclusiveItem
                        {
                            method = m.Method,
                            assembly = m.Assembly,
                            inclusiveSamples = m.InclusiveSamples,
                            inclusivePct = Math.Round(m.InclusiveSamples * 100.0 / cpuDiv, 2),
                            selfPct = Math.Round(m.SelfSamples * 100.0 / cpuDiv, 2),
                            topCallees = m.Callees
                                .OrderByDescending(kv => kv.Value)
                                .Take(3)
                                .Select(kv => $"{kv.Key} ({Math.Round(kv.Value * 100.0 / cpuDiv, 1)}%)")
                                .ToList()
                        })
                        .ToList()
                };
            }

            report.gc = BuildGcPauseSummary(acc, elapsedSec, top);

            double totalAllocMb = totalAllocBytes / (1024.0 * 1024.0);
            report.allocations.totalSampledMb = Math.Round(totalAllocMb, 2);
            report.allocations.sampledMbPerSec = Math.Round(totalAllocMb / elapsedSec, 2);
            report.allocations.tickCount = acc.AllocSamples.Count;
            report.allocations.lohSampledMb = Math.Round(lohAllocBytes / (1024.0 * 1024.0), 2);
            report.allocations.pohSampledMb = Math.Round(pohAllocBytes / (1024.0 * 1024.0), 2);

            report.allocations.byCaller = allocCallers.Values
                .OrderByDescending(c => c.Bytes)
                .Take(top)
                .Select(c => new AllocCallerItem
                {
                    assembly = c.Assembly,
                    isThirdPartyMod = c.IsThirdPartyMod,
                    sampledMb = Math.Round(c.Bytes / (1024.0 * 1024.0), 2),
                    pct = Math.Round(c.Bytes * 100.0 / allocDiv, 1),
                    ticks = c.Ticks,
                    topMethods = c.Methods
                        .OrderByDescending(kv => kv.Value)
                        .Take(3)
                        .Select(kv => $"{kv.Key} ({Math.Round(kv.Value / (1024.0 * 1024.0), 2)} MB)")
                        .ToList(),
                    topTypes = c.Types
                        .OrderByDescending(kv => kv.Value)
                        .Take(3)
                        .Select(kv => $"{kv.Key} ({Math.Round(kv.Value / (1024.0 * 1024.0), 2)} MB)")
                        .ToList()
                })
                .ToList();

            report.allocations.byType = allocTypes.Values
                .OrderByDescending(t => t.Bytes)
                .Take(top)
                .Select(t => new AllocTypeItem
                {
                    type = t.Type,
                    sampledMb = Math.Round(t.Bytes / (1024.0 * 1024.0), 2),
                    pct = Math.Round(t.Bytes * 100.0 / allocDiv, 1),
                    ticks = t.Ticks,
                    kind = t.LohTicks > 0 ? (t.LohTicks == t.Ticks ? "LOH" : "SOH+LOH") : (t.PohTicks > 0 ? "POH" : "SOH"),
                    topAllocators = t.Allocators
                        .OrderByDescending(kv => kv.Value)
                        .Take(3)
                        .Select(kv => $"{kv.Key} ({Math.Round(kv.Value / (1024.0 * 1024.0), 2)} MB)")
                        .ToList()
                })
                .ToList();

            report.allocations.topSites = allocSites.Values
                .OrderByDescending(s => s.Bytes)
                .Take(top)
                .Select(s => new AllocSiteItem
                {
                    method = s.Method,
                    assembly = s.Assembly,
                    sampledMb = Math.Round(s.Bytes / (1024.0 * 1024.0), 2),
                    pct = Math.Round(s.Bytes * 100.0 / allocDiv, 1),
                    ticks = s.Ticks,
                    topTypes = s.Types
                        .OrderByDescending(kv => kv.Value)
                        .Take(3)
                        .Select(kv => $"{kv.Key} ({Math.Round(kv.Value / (1024.0 * 1024.0), 2)} MB)")
                        .ToList(),
                    hottestCallStack = s.CallStacks.OrderByDescending(kv => kv.Value).Select(kv => kv.Key).FirstOrDefault() ?? string.Empty
                })
                .ToList();

            report.threads = threadAcc.Values
                .OrderByDescending(t => t.ActiveCpuSamples)
                .ThenByDescending(t => t.AllocBytes)
                .ThenByDescending(t => t.TotalSamples)
                .Take(Math.Min(top, 8))
                .Select(t => new ThreadSummary
                {
                    threadId = t.ThreadId,
                    activeCpuSamples = t.ActiveCpuSamples,
                    activeCpuPct = Math.Round(t.ActiveCpuSamples * 100.0 / cpuDiv, 1),
                    totalSamples = t.TotalSamples,
                    allocSampledMb = Math.Round(t.AllocBytes / (1024.0 * 1024.0), 2),
                    isMainGameThread = t.SawGameLoop
                })
                .ToList();

            foreach (var w in acc.Warnings)
                report.warnings.Add(w);
            if (acc.DroppedEvents > 0)
                report.warnings.Add($"EventPipe dropped {acc.DroppedEvents} event(s) under heavy throughput; results remain statistically indicative.");
            if (report.allocations.lohSampledMb >= 1.0)
                report.warnings.Add($"Detected {report.allocations.lohSampledMb:0.00} MB of Large Object Heap (LOH) allocations; inspect `allocations.byType` entries tagged `LOH`.");
            if (report.gc.blockingGen2Count > 0)
                report.warnings.Add($"Detected {report.gc.blockingGen2Count} blocking Gen2 GC(s) (maxPauseMs={report.gc.maxPauseMs:0.00}ms); check `gc.topPauses` and `allocations.byCaller`.");
            if (report.gc.inducedCount > 0)
                report.warnings.Add($"Detected {report.gc.inducedCount} explicitly induced GC(s) (`GC.Collect`); avoid forced GC calls on game frames.");
            if (report.gc.maxPauseMs >= 16.0)
                report.warnings.Add($"Single GC Stop-The-World pause reached {report.gc.maxPauseMs:0.00}ms (>= 16ms 60 FPS frame budget), directly causing frame hitching / 1% Low drops.");

            return report;
        }

        /// <summary>
        /// 按 QPC 时间戳排序并配对采样窗口内真实的 `GCSuspendEEBegin (SuspendForGC/GCPrep) -> GCRestartEEEnd` 停顿区间，
        /// 结合 `GCStart`/`GCEnd` 精确统计各代次数、同步全停顿 Gen2、人为 `GC.Collect` 与最重 STW 停顿时间线，
        /// 避免将后台并发 Gen2 的 `GCEnd - GCStart` 跨度误报成主线程冻结耗时，也排除非 GC 原因（如 EventPipe rundown）引发的挂起。
        /// </summary>
        private static GcPauseSummary BuildGcPauseSummary(TraceAccumulator acc, double elapsedSec, int top)
        {
            var summary = new GcPauseSummary();
            if (acc.GcEvents.Count == 0)
                return summary;

            var ordered = acc.GcEvents.OrderBy(e => e.Timestamp).ThenBy(e => e.Order).ToList();
            double qpcFreq = acc.QpcFrequency > 0 ? acc.QpcFrequency : 10_000_000.0;
            ulong traceStartQpc = acc.SyncTimeQpc > 0 ? acc.SyncTimeQpc : ordered[0].Timestamp;

            var pauses = new List<GcPauseItem>();
            bool inGcSuspend = false;
            ulong suspendStartTs = 0;
            uint suspendReason = 0;
            GcLifecycleRecord? pauseGcStart = null;
            GcLifecycleRecord? pauseGcEnd = null;
            GcLifecycleRecord? activeBgGen2 = null;

            foreach (var ev in ordered)
            {
                switch (ev.Kind)
                {
                    case KnownEventKind.GcSuspendEEBegin:
                    {
                        // 仅统计 GC 相关挂起（1=SuspendForGC, 6=SuspendForGCPrep），忽略 Debugger / Shutdown / EventPipe 自身挂起
                        if (ev.Reason == 1 || ev.Reason == 6)
                        {
                            if (!inGcSuspend)
                            {
                                inGcSuspend = true;
                                suspendStartTs = ev.Timestamp;
                                suspendReason = ev.Reason;
                                pauseGcStart = null;
                                pauseGcEnd = null;
                            }
                        }
                        break;
                    }

                    case KnownEventKind.GcStart:
                    {
                        if (ev.Depth == 0) summary.gen0Count++;
                        else if (ev.Depth == 1) summary.gen1Count++;
                        else summary.gen2Count++;

                        if (ev.Depth >= 2 && ev.GcType == 0)
                            summary.blockingGen2Count++;
                        if (ev.Reason == 1 || ev.Reason == 7 || ev.Reason == 9)
                            summary.inducedCount++;
                        if (ev.GcType == 1)
                            activeBgGen2 = ev;

                        if (inGcSuspend)
                            pauseGcStart = ev;
                        break;
                    }

                    case KnownEventKind.GcEnd:
                    {
                        if (inGcSuspend)
                            pauseGcEnd = ev;
                        else if (activeBgGen2.HasValue && activeBgGen2.Value.Count == ev.Count)
                            activeBgGen2 = null;
                        break;
                    }

                    case KnownEventKind.GcRestartEEEnd:
                    {
                        if (!inGcSuspend)
                            break;

                        double pauseMs = ev.Timestamp >= suspendStartTs
                            ? (ev.Timestamp - suspendStartTs) * 1000.0 / qpcFreq
                            : 0.0;
                        double offsetSec = suspendStartTs >= traceStartQpc
                            ? (suspendStartTs - traceStartQpc) / qpcFreq
                            : 0.0;

                        uint gcNum = 0;
                        int gen = -1;
                        string gcTypeStr;
                        string reasonStr;

                        if (pauseGcStart.HasValue)
                        {
                            var st = pauseGcStart.Value;
                            gcNum = st.Count;
                            gen = (int)st.Depth;
                            gcTypeStr = FormatGcType(st.GcType);
                            reasonStr = FormatGcReason(st.Reason);
                        }
                        else if (pauseGcEnd.HasValue && activeBgGen2.HasValue && pauseGcEnd.Value.Count == activeBgGen2.Value.Count)
                        {
                            var bg = activeBgGen2.Value;
                            gcNum = bg.Count;
                            gen = 2;
                            gcTypeStr = "BackgroundFinal";
                            reasonStr = FormatGcReason(bg.Reason);
                        }
                        else if (activeBgGen2.HasValue)
                        {
                            var bg = activeBgGen2.Value;
                            gcNum = bg.Count;
                            gen = 2;
                            gcTypeStr = "BackgroundPhase";
                            reasonStr = FormatGcReason(bg.Reason);
                        }
                        else
                        {
                            gcNum = pauseGcEnd?.Count ?? 0;
                            gen = pauseGcEnd.HasValue ? (int)pauseGcEnd.Value.Depth : -1;
                            gcTypeStr = suspendReason == 6 ? "GCPrep" : "GC";
                            reasonStr = suspendReason == 6 ? "SuspendForGCPrep" : "SuspendForGC";
                        }

                        pauses.Add(new GcPauseItem
                        {
                            gcNumber = gcNum,
                            generation = gen,
                            type = gcTypeStr,
                            reason = reasonStr,
                            pauseMs = Math.Round(pauseMs, 3),
                            offsetSec = Math.Round(offsetSec, 3)
                        });

                        if (pauseGcEnd.HasValue && activeBgGen2.HasValue && pauseGcEnd.Value.Count == activeBgGen2.Value.Count)
                            activeBgGen2 = null;

                        inGcSuspend = false;
                        suspendStartTs = 0;
                        pauseGcStart = null;
                        pauseGcEnd = null;
                        break;
                    }
                }
            }

            summary.pauseCount = pauses.Count;
            if (pauses.Count > 0)
            {
                double totalMs = pauses.Sum(p => p.pauseMs);
                var sortedMs = pauses.Select(p => p.pauseMs).OrderBy(x => x).ToList();
                double maxMs = sortedMs[sortedMs.Count - 1];
                double p95Ms = sortedMs[Math.Min(sortedMs.Count - 1, (int)(sortedMs.Count * 0.95))];
                summary.totalPauseMs = Math.Round(totalMs, 2);
                summary.windowPauseTimePct = Math.Round(totalMs * 100.0 / Math.Max(1.0, elapsedSec * 1000.0), 2);
                summary.maxPauseMs = Math.Round(maxMs, 3);
                summary.p95PauseMs = Math.Round(p95Ms, 3);
                summary.topPauses = pauses
                    .OrderByDescending(p => p.pauseMs)
                    .Take(Math.Min(top, 10))
                    .ToList();
            }

            return summary;
        }

        private static string FormatGcType(uint gcType) => gcType switch
        {
            0 => "Blocking",
            1 => "Background",
            2 => "Foreground",
            _ => $"Type({gcType})"
        };

        private static string FormatGcReason(uint reason) => reason switch
        {
            0 => "AllocSmall",
            1 => "Induced",
            2 => "LowMemory",
            3 => "Empty",
            4 => "AllocLarge",
            5 => "OutOfSpaceSOH",
            6 => "OutOfSpaceLOH",
            7 => "InducedNotForced",
            8 => "Stress",
            9 => "InducedLowMemory",
            _ => $"Reason({reason})"
        };

        private static string FormatCompactCallStack(ResolvedFrame[] frames, int maxFrames)
        {
            // 按调用方向（Caller -> ... -> Callee/Leaf）截取最接近叶节点的 maxFrames 帧，便于一眼看懂调用链
            int take = Math.Min(frames.Length, maxFrames);
            var parts = new string[take];
            for (int i = 0; i < take; i++)
            {
                parts[i] = ShortenMethodName(frames[take - 1 - i].Method);
            }
            return string.Join(" -> ", parts);
        }

        private static string ShortenMethodName(string fullName)
        {
            if (string.IsNullOrEmpty(fullName) || fullName.StartsWith("[", StringComparison.Ordinal))
                return fullName;

            // 处理构造器 `Foo.Bar..ctor` / `Foo.Bar..cctor` 以及泛型参数 `List`1[System.String].Add`
            int methodDot;
            if (fullName.EndsWith("..ctor", StringComparison.Ordinal))
                methodDot = fullName.Length - 6;
            else if (fullName.EndsWith("..cctor", StringComparison.Ordinal))
                methodDot = fullName.Length - 7;
            else
                methodDot = fullName.LastIndexOf('.');

            if (methodDot <= 0)
                return fullName;

            string typePart = fullName.Substring(0, methodDot);
            string methodPart = fullName.Substring(methodDot + 1); // 保留 `.ctor` 或方法名

            // 剥掉泛型参数括号 `[...]`（避免内部 `System.__Canon` 的点号干扰类型短名提取）
            int genericStart = typePart.IndexOf('[');
            string cleanType = genericStart > 0 ? typePart.Substring(0, genericStart) : typePart;
            int typeDot = cleanType.LastIndexOf('.');
            string shortType = typeDot >= 0 ? cleanType.Substring(typeDot + 1) : cleanType;
            if (genericStart > 0)
                shortType += "<>";

            return $"{shortType}.{methodPart}";
        }

        private static bool IsBoilerplateEntryFrame(string method)
        {
            return method.StartsWith("System.Threading.Thread.StartCallback", StringComparison.Ordinal) ||
                   method.StartsWith("System.Threading.Thread+StartHelper.Callback", StringComparison.Ordinal) ||
                   method.StartsWith("System.Threading.ExecutionContext.Run", StringComparison.Ordinal) ||
                   method.StartsWith("StardewModdingAPI.Program.Main", StringComparison.Ordinal) ||
                   method.StartsWith("StardewModdingAPI.Program.Start", StringComparison.Ordinal) ||
                   method.StartsWith("StardewModdingAPI.Framework.SCore.RunInteractively", StringComparison.Ordinal) ||
                   method.StartsWith("Microsoft.Xna.Framework.SdlGamePlatform.RunLoop", StringComparison.Ordinal) ||
                   method.StartsWith("Microsoft.Xna.Framework.Game.Run", StringComparison.Ordinal) ||
                   method.StartsWith("Microsoft.Xna.Framework.Game.Tick", StringComparison.Ordinal) ||
                   method.StartsWith("Microsoft.Xna.Framework.Game.DoUpdate", StringComparison.Ordinal) ||
                   method.StartsWith("Microsoft.Xna.Framework.Game.DoDraw", StringComparison.Ordinal);
        }

        // ==================== Win32 原生模块地址表快照 ====================

        private const uint TH32CS_SNAPMODULE = 0x00000008;
        private const uint TH32CS_SNAPMODULE32 = 0x00000010;
        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MODULEENTRY32W
        {
            public uint dwSize;
            public uint th32ModuleID;
            public uint th32ProcessID;
            public uint GlblcntUsage;
            public uint ProccntUsage;
            public IntPtr modBaseAddr;
            public uint modBaseSize;
            public IntPtr hModule;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string szModule;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExePath;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Module32FirstW(IntPtr hSnapshot, ref MODULEENTRY32W lpme);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Module32NextW(IntPtr hSnapshot, ref MODULEENTRY32W lpme);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        private static List<NativeModuleRange> SnapshotNativeModules(int pid)
        {
            var list = new List<NativeModuleRange>(128);
            IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, (uint)pid);
            if (snap == IntPtr.Zero || snap == INVALID_HANDLE_VALUE)
                return list;

            try
            {
                var entry = new MODULEENTRY32W { dwSize = (uint)Marshal.SizeOf<MODULEENTRY32W>() };
                if (Module32FirstW(snap, ref entry))
                {
                    do
                    {
                        ulong start = unchecked((ulong)entry.modBaseAddr.ToInt64());
                        ulong end = start + entry.modBaseSize;
                        if (start != 0 && entry.modBaseSize > 0 && !string.IsNullOrEmpty(entry.szModule))
                            list.Add(new NativeModuleRange(start, end, entry.szModule));
                    } while (Module32NextW(snap, ref entry));
                }
            }
            catch
            {
                // 无权限或目标退出时静默回退
            }
            finally
            {
                CloseHandle(snap);
            }
            return list;
        }
    }
}
