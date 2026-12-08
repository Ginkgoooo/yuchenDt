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
    // 识别指令和块边界时跳过注释、引号内的分隔符及 ${变量}，完整语法仍由 nginx -t 校验。
    private static readonly Regex Tokens = new(
        """#[^\r\n]*|[{};]|"(?:\\[\s\S]|[^"\\])*"|'(?:\\[\s\S]|[^'\\])*'|(?:\\[\s\S]|\$\{[A-Za-z0-9_]+\}|[^\s{};'"\\])+""",
        RegexOptions.CultureInvariant);
    private static readonly Regex Ipv4Endpoint = new(@"\A(?<address>[0-9.]+):(?<port>[0-9]{1,5})\z", RegexOptions.CultureInvariant);

    public string FilePath { get; } = Path.Combine(packageRoot, "nginx-1.24.0", "conf", "deploy-nginx.conf");

    public NginxListenBinding ReadBinding() => Read().Binding;

    public string ReadForDeployment(NginxListenBinding expected)
    {
        var template = Read();
        RequireSameBinding(template.Binding, expected);
        return template.Text;
    }

    public NginxListenBinding SavePort(NginxListenBinding expected, int newPort)
    {
        if (!DeploymentPorts.IsValid(newPort))
            throw new ArgumentException("前端端口必须是 1–65535 的整数。");
        var template = Read();
        RequireSameBinding(template.Binding, expected);
        if (newPort == expected.Port)
            return template.Binding;

        var value = newPort.ToString(CultureInfo.InvariantCulture);
        var updated = template.Text;
        // 从后往前替换，避免新旧端口位数不同导致前面的替换位置失效。
        for (var index = template.Listeners.Count - 1; index >= 0; index--)
        {
            var listener = template.Listeners[index];
            updated = updated.Remove(listener.PortIndex, listener.PortLength).Insert(listener.PortIndex, value);
        }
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
        return template.Binding with { Port = newPort };
    }

    private (string Text, NginxListenBinding Binding, List<Listener> Listeners) Read()
    {
        LocalPath.RequireOrdinaryFile(FilePath);
        var text = File.ReadAllText(FilePath, Utf8);
        var listeners = ReadListeners(text);
        if (listeners.Count is < 1 or > 2 || !text.Contains(DistMarker, StringComparison.Ordinal) || !text.Contains(UpstreamMarker, StringComparison.Ordinal))
            throw new IOException($"部署专用 Nginx 配置必须包含一条或两条监听指令和部署占位符：{FilePath}");

        var first = listeners[0];
        if (listeners.Count == 1)
            return (text, new NginxListenBinding(first.Address, first.Port), listeners);

        var second = listeners[1];
        if (first.ServerIndex != second.ServerIndex || first.Port != second.Port)
            throw new IOException($"双监听须在同一个 server 块内使用相同端口：{FilePath}");
        var (loopback, lan) = first.Address == NginxListenBinding.LoopbackAddress ? (first, second) : (second, first);
        if (loopback.Address != NginxListenBinding.LoopbackAddress || NginxListenBinding.IsLoopbackAddress(lan.Address))
            throw new IOException($"双监听须配置 127.0.0.1 和一个非回环的本机 IPv4 地址：{FilePath}");
        return (text, new NginxListenBinding(lan.Address, lan.Port, AlsoLoopback: true), listeners);
    }

    private List<Listener> ReadListeners(string text)
    {
        var listeners = new List<Listener>();
        var blocks = new Stack<int>();
        var statement = new List<Match>();
        foreach (Match token in Tokens.Matches(text))
        {
            if (token.ValueSpan[0] == '#')
                continue;
            switch (token.Value)
            {
                case "{":
                    blocks.Push(statement.Count == 1 && statement[0].Value is ("server" or "\"server\"" or "'server'") ? token.Index : -1);
                    break;
                case "}":
                    blocks.TryPop(out _);
                    break;
                case ";":
                    if (statement.Count > 0 && statement[0].Value is ("listen" or "\"listen\"" or "'listen'"))
                    {
                        if (!blocks.TryPeek(out var serverIndex) || serverIndex < 0)
                            throw new IOException($"监听指令须写在 server 块内：{FilePath}");
                        if (statement.Count != 2)
                            throw new IOException($"监听指令只接受 IPv4:端口，不接受额外参数：{FilePath}");
                        listeners.Add(ParseListener(statement[1], serverIndex));
                    }
                    break;
                default:
                    statement.Add(token);
                    continue;
            }
            statement.Clear();
        }
        return listeners;
    }

    private Listener ParseListener(Match endpoint, int serverIndex)
    {
        var match = Ipv4Endpoint.Match(endpoint.Value);
        var address = match.Groups["address"].Value;
        var portGroup = match.Groups["port"];
        if (!match.Success || !NginxListenBinding.IsSupportedAddress(address) ||
            !int.TryParse(portGroup.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || !DeploymentPorts.IsValid(port))
            throw new IOException($"部署专用 Nginx 配置须使用具体的 IPv4 地址和 1–65535 端口（例如 listen 192.168.1.4:8858;）：{FilePath}");
        return new Listener(serverIndex, address, port, endpoint.Index + portGroup.Index, portGroup.Length);
    }

    private void RequireSameBinding(NginxListenBinding actual, NginxListenBinding expected)
    {
        if (actual != expected)
            throw new IOException($"Nginx 监听已变为 {actual}，请重新读取并确认：{FilePath}");
    }

    private readonly record struct Listener(int ServerIndex, string Address, int Port, int PortIndex, int PortLength);
}
