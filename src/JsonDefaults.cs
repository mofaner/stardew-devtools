using System.Text.Encodings.Web;
using System.Text.Json;

namespace SdvKb
{
    /// <summary>
    /// 全仓共享的 `JsonSerializerOptions` 只读静态实例。
    /// `System.Text.Json` 每次 `new JsonSerializerOptions` 都会重建独立的类型元数据缓存，
    /// 复用共享实例既避免高频序列化反复反射建表，也消除各处手写 `UnsafeRelaxedJsonEscaping` 模板代码。
    /// </summary>
    public static class JsonDefaults
    {
        public static readonly JsonSerializerOptions Pretty = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        public static readonly JsonSerializerOptions PrettyIgnoreNull = new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };

        public static readonly JsonSerializerOptions PrettyCamel = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        public static readonly JsonSerializerOptions Compact = new JsonSerializerOptions
        {
            WriteIndented = false,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        public static readonly JsonSerializerOptions RelaxedDeserialize = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };
    }
}
