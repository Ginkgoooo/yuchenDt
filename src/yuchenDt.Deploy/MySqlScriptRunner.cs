using System.Globalization;
using System.Net;
using System.Text;
using MySql.Data.MySqlClient;

namespace yuchenDt.Deploy;

internal sealed record MySqlConnectionRequest(string Host, int Port, string Database, string User, string? CaCertificate)
{
    public static MySqlConnectionRequest Create(string host, string portText, string database, string user, string caCertificate)
    {
        host = RequireText(host, "主机");
        var isIp = IPAddress.TryParse(host, out var address);
        if (isIp)
            host = address!.ToString();
        else if (Uri.CheckHostName(host) != UriHostNameType.Dns)
            throw new ArgumentException("主机必须是 DNS 名称或 IP 地址。");
        if (!int.TryParse(portText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
            throw new ArgumentException("MySQL 端口必须是 1–65535 的整数。");
        database = RequireText(database, "目标库");
        user = RequireText(user, "账号");

        string? ca = null;
        if (!string.IsNullOrWhiteSpace(caCertificate))
        {
            ca = LocalPath.Normalize(RequireText(caCertificate, "CA 证书"));
            LocalPath.RequireOrdinaryFile(ca);
        }
        else if (!isIp || !IPAddress.IsLoopback(address!))
            throw new ArgumentException("非回环 IP 的连接必须提供可信的 CA 证书，用于验证 MySQL 服务端身份。");
        return new MySqlConnectionRequest(host, port, database, user, ca);
    }

    private static string RequireText(string value, string name)
    {
        value = value.Trim();
        if (value.Length == 0 || value.Any(char.IsControl))
            throw new ArgumentException($"请填写有效的{name}。");
        return value;
    }
}

internal sealed class MySqlScriptFile(string path, long length, string text)
{
    public string Path { get; } = path;
    public long Length { get; } = length;
    public string Text { get; } = text;
}

internal static class MySqlScriptRunner
{
    internal const string ConnectionTestQuery = "SELECT 1";
    private static readonly UTF8Encoding ScriptEncoding = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static async Task<MySqlScriptFile> ReadScriptAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl))
            throw new ArgumentException("请选择增量 SQL 文件。");
        path = LocalPath.Normalize(path.Trim());
        if (!string.Equals(Path.GetExtension(path), ".sql", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择 .sql 文件。");
        LocalPath.RequireOrdinaryFile(path);

        // 确认后执行本次已读取的内容，不重新打开可能已被替换的同名文件。
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 4096, options: FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var reader = new StreamReader(file, ScriptEncoding, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        string text;
        try
        {
            text = await reader.ReadToEndAsync().ConfigureAwait(false);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("增量 SQL 不是有效的 UTF-8 文本。", ex);
        }
        if (text.StartsWith('\uFEFF') || text.Contains('\0'))
            throw new InvalidDataException("增量 SQL 必须是 UTF-8 无 BOM 文本，不能包含空字符。");
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidDataException("增量 SQL 文件没有内容。");
        return new MySqlScriptFile(path, file.Length, text);
    }

    internal static void RequirePassword(string password)
    {
        if (password.Length == 0 || password.Contains('\0'))
            throw new ArgumentException("请填写有效的 MySQL 密码。");
    }

    internal static MySqlConnectionStringBuilder CreateConnectionSettings(MySqlConnectionRequest request, string password)
    {
        RequirePassword(password);
        // 测试与执行复用这套连接参数；禁用池化和驱动日志，不保存或输出连接串。
        var settings = new MySqlConnectionStringBuilder
        {
            Server = request.Host,
            Port = (uint)request.Port,
            Database = request.Database,
            UserID = request.User,
            Password = password,
            ConnectionProtocol = MySqlConnectionProtocol.Tcp,
            CharacterSet = "utf8mb4",
            SslMode = request.CaCertificate is null ? MySqlSslMode.Required : MySqlSslMode.VerifyFull,
            ConnectionTimeout = 10,
            // 增量 SQL 可能包含耗时的 DDL；测试查询另有独立超时。
            DefaultCommandTimeout = 0,
            AllowLoadLocalInfile = false,
            AllowPublicKeyRetrieval = false,
            AutoEnlist = false,
            Logging = false,
            PersistSecurityInfo = false,
            Pooling = false
        };
        if (request.CaCertificate is { } ca)
        {
            LocalPath.RequireOrdinaryFile(ca);
            settings.SslCa = ca;
        }
        return settings;
    }

    public static MySqlConnection OpenConnection(MySqlConnectionRequest request, string password)
    {
        var connection = new MySqlConnection(CreateConnectionSettings(request, password).ConnectionString);
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public static void TestConnection(MySqlConnectionRequest request, string password)
    {
        using var connection = OpenConnection(request, password);
        using var command = new MySqlCommand(ConnectionTestQuery, connection) { CommandTimeout = 10 };
        if (Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 1)
            throw new IOException("MySQL 测试查询没有返回预期结果。");
    }

    internal static MySqlScript CreateScript(MySqlScriptFile file) => new(file.Text);

    public static int Execute(MySqlConnection connection, MySqlScriptFile file)
    {
        // Connector/NET 处理 DELIMITER 和引号；不注册忽略错误的回调，首条错误即停止。
        var script = CreateScript(file);
        script.Connection = connection;
        return script.Execute();
    }
}
