namespace yuchenDt.Deploy;

internal sealed class DeploymentLog(string packageRoot)
{
    public string FilePath { get; } = Path.Combine(packageRoot, "deploy-tool-logs", "tool.log");

    public string? TryWrite(string message, Exception? exception = null)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            // 日志仅记录工具内部事件和错误类型，不记录输入路径、参数或凭据。
            var error = exception is null ? "" : $" | {exception.GetType().Name} 0x{exception.HResult:X8}";
            File.AppendAllText(FilePath, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} | {message}{error}{Environment.NewLine}");
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"工具日志未写入：{ex.Message}";
        }
    }
}
