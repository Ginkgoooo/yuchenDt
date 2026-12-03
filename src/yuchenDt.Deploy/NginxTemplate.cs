using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace yuchenDt.Deploy;

// 交付包内的部署专用模板；从不更新正式运行目录或其他实例的配置。
internal sealed class NginxTemplate(string packageRoot)
{
    internal const string DistMarker = "@@DEPLOY_DIST@@";
    internal const string UpstreamMarker = "@@DEPLOY_UPSTREAM@@";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Regex Listen = new(@"(?:\A|(?<=[;{}\r\n]))[ \t]*listen\s+([^;\r\n]+);", RegexOptions.CultureInvariant);
    private static readonly Regex Loopback = new(@"\A127\.0\.0\.1:(?<port>[0-9]{1,5})[ \t]*\z", RegexOptions.CultureInvariant);

    public string FilePath { get; } = Path.Combine(packageRoot, "nginx-1.24.0", "conf", "deploy-nginx.conf");

    public int ReadPort() => Read().Port;

    public string ReadForDeployment(int expectedPort)
    {
        var template = Read();
        RequireSamePort(template.Port, expectedPort);
        return template.Text;
    }

    public void SavePort(int expectedPort, int newPort)
    {
        if (!DeploymentPorts.IsValid(newPort))
            throw new ArgumentException("前端端口必须是 1–65535 的整数。");
        var template = Read();
        RequireSamePort(template.Port, expectedPort);
        if (newPort == expectedPort)
            return;

        var value = newPort.ToString(CultureInfo.InvariantCulture);
        var updated = template.Text.Remove(template.PortIndex, template.PortLength).Insert(template.PortIndex, value);
        var draft = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        using (var stream = new FileStream(draft, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(Utf8.GetBytes(updated));
            stream.Flush(flushToDisk: true);
        }

        // 文件被外部编辑时不覆盖新内容；失败时保留暂存文件供核对。
        if (!string.Equals(Read().Text, template.Text, StringComparison.Ordinal))
            throw new IOException($"Nginx 配置在保存期间已被修改，请重新读取：{FilePath}");
        File.Move(draft, FilePath, overwrite: true);
    }

    private (string Text, int Port, int PortIndex, int PortLength) Read()
    {
        LocalPath.RequireOrdinaryFile(FilePath);
        var text = File.ReadAllText(FilePath, Utf8);
        var listeners = Listen.Matches(text);
        if (listeners.Count != 1 || !text.Contains(DistMarker, StringComparison.Ordinal) || !text.Contains(UpstreamMarker, StringComparison.Ordinal))
            throw new IOException($"部署专用 Nginx 配置必须包含一个监听指令和部署占位符：{FilePath}");
        var address = listeners[0].Groups[1];
        var match = Loopback.Match(address.Value);
        var portGroup = match.Groups["port"];
        if (!match.Success || !int.TryParse(portGroup.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || !DeploymentPorts.IsValid(port))
            throw new IOException($"部署专用 Nginx 配置须监听 127.0.0.1 上的有效端口：{FilePath}");
        return (text, port, address.Index + portGroup.Index, portGroup.Length);
    }

    private void RequireSamePort(int actualPort, int expectedPort)
    {
        if (actualPort != expectedPort)
            throw new IOException($"Nginx 配置端口已变为 {actualPort}，请重新读取并确认：{FilePath}");
    }
}
