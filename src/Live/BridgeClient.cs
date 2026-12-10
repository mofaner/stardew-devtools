using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace SdvKb.Live
{
    /// <summary>
    /// 与游戏内 `SdvDevBridge` 通信的多实例 Named Pipe 客户端。
    /// - 默认主实例（`host` 或 `null`）沿用 `sdv-dev-bridge-{userToken}`，单机/分屏零变化；
    /// - 双进程 LAN 联机客机使用 `sdv-dev-bridge-{userToken}-{instance}` 独立管道，彻底隔离主客机指令路由；
    /// - 统一施加可配置的异步读超时保护，防止游戏主线程模态阻塞挂死 CLI 与守护进程。
    /// </summary>
    public static class BridgeClient
    {
        public const int DefaultReadTimeoutMs = 30_000;
        private static readonly Regex ValidInstanceNameRegex = new Regex("^[a-z0-9][a-z0-9_-]{0,31}$", RegexOptions.Compiled);

        public static string NormalizeInstanceName(string? instance)
        {
            if (string.IsNullOrWhiteSpace(instance))
                return "host";

            string norm = instance!.Trim().ToLowerInvariant();
            if (norm == "all")
            {
                throw new ArgumentException("`--instance all` is not allowed for this command; specify a single instance name such as `host` or `client`.");
            }
            if (!ValidInstanceNameRegex.IsMatch(norm))
            {
                throw new ArgumentException($"Invalid `--instance {instance}` (expected lowercase letters/digits/`-`/`_`, e.g. `host`, `client`, `client2`).");
            }
            return norm;
        }

        public static string GetPipeName(string? instance = null)
        {
            string norm = NormalizeInstanceName(instance);
            string basePipe = $"sdv-dev-bridge-{SdvKb.Daemon.WorkerDaemonServer.ComputeUserToken()}";
            return norm == "host" ? basePipe : $"{basePipe}-{norm}";
        }

        public static (bool Connected, string ResponseJson, string? Error) TrySendJson(
            string requestJson,
            int connectTimeoutMs = 1500,
            int readTimeoutMs = DefaultReadTimeoutMs,
            string? instance = null)
        {
            try
            {
                string pipeName = GetPipeName(instance);
                using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                pipe.Connect(connectTimeoutMs);

                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), bufferSize: 8192, leaveOpen: true) { AutoFlush = true };
                using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: true);

                using var cts = new CancellationTokenSource(Math.Max(1000, readTimeoutMs));
                writer.WriteLineAsync(requestJson.AsMemory(), cts.Token).GetAwaiter().GetResult();
                string? resp = reader.ReadLineAsync(cts.Token).AsTask().GetAwaiter().GetResult();
                if (string.IsNullOrWhiteSpace(resp))
                    return (false, string.Empty, "Empty response from SdvDevBridge.");

                return (true, resp!, null);
            }
            catch (OperationCanceledException)
            {
                return (false, string.Empty, $"Timed out after {Math.Max(1, readTimeoutMs / 1000)}s waiting for SdvDevBridge response (game main thread may be frozen or modal-blocked).");
            }
            catch (TimeoutException)
            {
                return (false, string.Empty, $"Timed out connecting to SdvDevBridge named pipe ({NormalizeInstanceName(instance)}).");
            }
            catch (Exception ex)
            {
                return (false, string.Empty, ex.Message);
            }
        }

        public static string SendRequired(
            object payload,
            int connectTimeoutMs = 3000,
            int readTimeoutMs = DefaultReadTimeoutMs,
            string? instance = null)
        {
            string norm = NormalizeInstanceName(instance);
            string json = JsonSerializer.Serialize(payload);
            var (connected, resp, err) = TrySendJson(json, connectTimeoutMs, readTimeoutMs, norm);
            if (!connected)
            {
                string hint = norm == "host"
                    ? "Run `sdv-dev live` or `sdv-dev start` first."
                    : $"Run `sdv-dev mp` to inspect active instances or `sdv-dev mp add-client --instance {norm}` first.";
                throw new InvalidOperationException($"Game bridge for instance `{norm}` is not connected ({err}). {hint}");
            }
            return PrettyFormatJson(resp);
        }

        public static string SendJsonAllowingLogicalFailure(
            object payload,
            out bool logicalOk,
            int connectTimeoutMs = 3000,
            int readTimeoutMs = DefaultReadTimeoutMs,
            string? instance = null)
        {
            string formatted = SendRequired(payload, connectTimeoutMs, readTimeoutMs, instance);
            logicalOk = true;
            try
            {
                using var doc = JsonDocument.Parse(formatted);
                if (doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.False)
                    logicalOk = false;
            }
            catch { }
            return formatted;
        }

        public static string SendrawOrCheckedWarp(
            object payload,
            out bool warpOk,
            int connectTimeoutMs = 3000,
            int readTimeoutMs = 60_000,
            string? instance = null)
        {
            return SendJsonAllowingLogicalFailure(payload, out warpOk, connectTimeoutMs, readTimeoutMs, instance);
        }

        public static string PrettyFormatJson(string rawJson)
        {
            try
            {
                using var doc = JsonDocument.Parse(rawJson);
                return JsonSerializer.Serialize(doc.RootElement, JsonDefaults.Pretty);
            }
            catch
            {
                return rawJson;
            }
        }
    }
}
