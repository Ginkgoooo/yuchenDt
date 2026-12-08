using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace yuchenDt.Deploy;

internal sealed record DeploymentSettings
{
    public string BackendJar { get; init; } = "";
    public string FrontendZip { get; init; } = "";
    public string DeploymentRoot { get; init; } = "";
    // 兼容读取旧 config.json 的 frontendPort；新部署只使用 Nginx 模板中的监听地址和端口。
    [JsonPropertyName("frontendPort")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int LegacyFrontendPort { get; init; }

    [JsonIgnore]
    public NginxListenBinding? FrontendBinding { get; init; }

    public int? BackendPort { get; init; }

    [JsonIgnore]
    public string? PortError => FrontendBinding is not { } frontend || !DeploymentPorts.IsValid(frontend.Port)
        ? "请先读取有效的 Nginx 前端监听地址和端口。"
        : BackendPort is not { } backend || !DeploymentPorts.IsValid(backend) ? "请参照 JAR 候选和目标环境，填写实际后端端口（1–65535）。"
        : frontend.Port == backend ? "前端和后端不能使用同一个端口。" : null;

    public DeploymentPorts RequirePorts() => PortError is { } error
        ? throw new ArgumentException(error)
        : new DeploymentPorts(FrontendBinding.GetValueOrDefault(), BackendPort.GetValueOrDefault());
}

// 双监听时 Address 固定为内网地址；回环监听与它共用同一端口。
internal readonly record struct NginxListenBinding(string Address, int Port, bool AlsoLoopback = false)
{
    public const string LoopbackAddress = "127.0.0.1";

    // 仅接受标准点分十进制的具体单播 IPv4，避免通配、缩写或非十进制解释。
    public static bool IsSupportedAddress(string? value) => IPAddress.TryParse(value, out var parsed) &&
        parsed.AddressFamily == AddressFamily.InterNetwork && parsed.ToString() == value &&
        parsed.GetAddressBytes()[0] is > 0 and < 224;

    public static bool IsLoopbackAddress(string address) => address.StartsWith("127.", StringComparison.Ordinal);

    public string PrimaryEndpoint => FormattableString.Invariant($"{Address}:{Port}");
    public override string ToString() => AlsoLoopback
        ? FormattableString.Invariant($"{LoopbackAddress}:{Port}、{PrimaryEndpoint}") : PrimaryEndpoint;
}

internal readonly record struct DeploymentPorts(NginxListenBinding Frontend, int Backend)
{
    public static bool IsValid(int port) => port is >= 1 and <= 65535;
    public string AccessUrl => $"http://{Frontend.PrimaryEndpoint}";
    public string? LoopbackAccessUrl => Frontend.AlsoLoopback
        ? FormattableString.Invariant($"http://{NginxListenBinding.LoopbackAddress}:{Frontend.Port}") : null;
}

internal sealed class DeploymentSettingsStore(string packageRoot)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        WriteIndented = true
    };

    public string FilePath { get; } = Path.Combine(packageRoot, "config.json");

    public DeploymentSettings Load()
    {
        try
        {
            using var stream = File.OpenRead(FilePath);
            var settings = JsonSerializer.Deserialize<DeploymentSettings>(stream, JsonOptions)
                ?? throw new JsonException("配置必须是 JSON 对象。");
            if (settings.BackendPort is { } backend && !DeploymentPorts.IsValid(backend))
                throw new JsonException("配置中的端口不在 1–65535 范围内。");
            return settings with { LegacyFrontendPort = 0 };
        }
        catch (FileNotFoundException)
        {
            // 首次运行没有配置。损坏或无权读取时则交给界面提示，不覆盖原文件。
            return new DeploymentSettings();
        }
    }

    public void Save(DeploymentSettings settings)
    {
        var temporaryPath = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        var temporaryCreated = false;
        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                temporaryCreated = true;
                JsonSerializer.Serialize(stream, settings with { LegacyFrontendPort = 0 }, JsonOptions);
                stream.Flush(flushToDisk: true);
            }

            // 在同一目录完整写入后替换，避免写入中断时截断旧配置。
            File.Move(temporaryPath, FilePath, overwrite: true);
        }
        catch (Exception writeError) when (writeError is IOException or UnauthorizedAccessException)
        {
            if (temporaryCreated)
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
                {
                    throw new IOException($"配置未保存，也无法移除暂存文件：{temporaryPath}",
                        new AggregateException(writeError, cleanupError));
                }
            }

            throw;
        }
    }
}
