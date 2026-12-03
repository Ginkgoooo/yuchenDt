using System.Text.Json;
using System.Text.Json.Serialization;

namespace yuchenDt.Deploy;

internal sealed record DeploymentSettings
{
    public string BackendJar { get; init; } = "";
    public string FrontendZip { get; init; } = "";
    public string DeploymentRoot { get; init; } = "";
    // 端口只以 Nginx 模板为准；兼容读取旧 config.json 中同名字段，但不再写入 JSON。
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int FrontendPort { get; init; }
    public int? BackendPort { get; init; }

    [JsonIgnore]
    public string? PortError => !DeploymentPorts.IsValid(FrontendPort) ? "请先读取并保存有效的 Nginx 前端端口。"
        : BackendPort is not { } backend || !DeploymentPorts.IsValid(backend) ? "请参照 JAR 候选和目标环境，填写实际后端端口（1–65535）。"
        : FrontendPort == backend ? "前端和后端不能使用同一个端口。" : null;

    public DeploymentPorts RequirePorts() => PortError is { } error
        ? throw new ArgumentException(error)
        : new DeploymentPorts(FrontendPort, BackendPort.GetValueOrDefault());
}

internal readonly record struct DeploymentPorts(int Frontend, int Backend)
{
    public static bool IsValid(int port) => port is >= 1 and <= 65535;
    public string AccessUrl => FormattableString.Invariant($"http://127.0.0.1:{Frontend}");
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
            return settings with { FrontendPort = 0 };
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
                JsonSerializer.Serialize(stream, settings with { FrontendPort = 0 }, JsonOptions);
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
