using System.Text.Json;

namespace yuchenDt.Deploy;

internal sealed record DeploymentRunState(string Root, Guid AttemptId, ServiceKind? Starting, StartedService? Backend, StartedService? Nginx,
    int FrontendPort = DeploymentLayout.DefaultFrontendPort, int BackendPort = DeploymentLayout.LegacyBackendPort,
    string FrontendAddress = NginxListenBinding.LoopbackAddress, bool FrontendAlsoLoopback = false);

internal sealed class DeploymentRunStateStore(string root)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    private readonly string _path = Path.Combine(DeploymentLayout.ManagedRoot(root), "run", "services.json");

    public DeploymentRunState? Load()
    {
        if (!Exists(_path))
            return null;
        LocalPath.RequireOrdinaryFile(_path);
        using var stream = File.OpenRead(_path);
        var state = JsonSerializer.Deserialize<DeploymentRunState>(stream, JsonOptions)
            ?? throw new IOException($"运行记录为空：{_path}");
        if (!string.Equals(state.Root, root, StringComparison.OrdinalIgnoreCase) || state.AttemptId == Guid.Empty ||
            (state.Starting is { } starting && !Enum.IsDefined(starting)) ||
            !HasExpectedKind(state.Backend, ServiceKind.Backend) || !HasExpectedKind(state.Nginx, ServiceKind.Nginx))
            throw new IOException($"运行记录与部署目录或服务类型不符：{_path}");
        if (!DeploymentPorts.IsValid(state.FrontendPort) || !DeploymentPorts.IsValid(state.BackendPort) || state.FrontendPort == state.BackendPort)
            throw new IOException($"运行记录中的前后端端口无效：{_path}");
        // 停止服务时网卡地址可能已变化；这里只核对记录格式，不要求地址仍在本机。
        if (!NginxListenBinding.IsSupportedAddress(state.FrontendAddress) ||
            (state.FrontendAlsoLoopback && NginxListenBinding.IsLoopbackAddress(state.FrontendAddress)))
            throw new IOException($"运行记录中的 Nginx 前端监听地址无效：{_path}");
        return state;
    }

    public void Save(DeploymentRunState state)
    {
        var managed = DeploymentLayout.ManagedRoot(root);
        LocalPath.RequireOrdinaryDirectoryChain(managed);
        LocalPath.CreateOrdinaryDirectory(Path.GetDirectoryName(_path)!);
        if (Exists(_path))
            LocalPath.RequireOrdinaryFile(_path);
        var draft = $"{_path}.{Guid.NewGuid():N}.tmp";
        using (var stream = new FileStream(draft, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, state, JsonOptions);
            stream.Flush(flushToDisk: true);
        }
        // 不直接截断原记录；失败时保留草稿供核对，不能假定进程没启动。
        File.Move(draft, _path, overwrite: true);
    }

    internal static bool Exists(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static bool HasExpectedKind(StartedService? service, ServiceKind expected) => service is null ||
        (service.Kind == expected && service.Identity is not null && service.Identity.Pid != 0 && service.Identity.CreationFileTime > 0 &&
            Path.IsPathFullyQualified(service.Identity.ExecutablePath));
}
