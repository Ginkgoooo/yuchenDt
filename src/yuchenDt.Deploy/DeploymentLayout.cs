namespace yuchenDt.Deploy;

internal static class DeploymentLayout
{
    public const int DefaultFrontendPort = 8858;
    public const int LegacyBackendPort = 8183; // 只用于读取旧版运行记录，不作为新部署的默认值。
    public const string NginxConfigRelativePath = "nginx/conf/nginx.conf";
    private const string NginxDirectoryName = "nginx-1.24.0";

    public static string ManagedRoot(string deploymentRoot) => Path.Combine(deploymentRoot, ".yuchenDt");

    public static string NginxPidFile(string deploymentRoot) => Path.Combine(ManagedRoot(deploymentRoot), "run", "nginx.pid");

    public static string StagingRoot(string deploymentRoot) => Path.Combine(ManagedRoot(deploymentRoot), "staging");

    public static string NginxExecutable(string packageRoot) => Path.Combine(packageRoot, NginxDirectoryName, "nginx.exe");

    public static string NginxMimeTypes(string packageRoot) => Path.Combine(packageRoot, NginxDirectoryName, "conf", "mime.types");

    public static string[] NginxArguments(string prefix, string configPath) =>
        ["-p", prefix.Replace('\\', '/').TrimEnd('/') + "/", "-c", configPath.Replace('\\', '/'), "-e", "stderr"];
}
