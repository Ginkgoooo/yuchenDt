using System.ComponentModel;
using System.Drawing;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Windows.Forms;
using MySql.Data.MySqlClient;

namespace yuchenDt.Deploy;

internal sealed class MySqlUpdateForm : Form
{
    private readonly DeploymentLog _log;
    private readonly TextBox _script = CreateInput();
    private readonly TextBox _host = CreateInput("127.0.0.1");
    private readonly TextBox _port = CreateInput("3306");
    private readonly TextBox _database = CreateInput();
    private readonly TextBox _user = CreateInput();
    private readonly TextBox _password = new() { UseSystemPasswordChar = true, Dock = DockStyle.Fill };
    private readonly TextBox _caCertificate = CreateInput();
    private readonly Button _testConnection = new() { Text = "测试连接", AutoSize = true };
    private readonly Button _execute = new() { Text = "执行增量 SQL…", AutoSize = true };
    private readonly Button _close = new() { Text = "关闭", AutoSize = true };
    private readonly Label _status = CreateLabel("状态：未执行");
    private readonly TextBox _details = new()
    {
        Dock = DockStyle.Fill,
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Vertical,
        BackColor = SystemColors.Window,
        AccessibleName = "执行结果"
    };
    private readonly TableLayoutPanel _inputs = new() { AutoSize = true, Dock = DockStyle.Top, ColumnCount = 3 };
    private bool _busy;
    private bool _showingConnectionTest;

    public MySqlUpdateForm(DeploymentLog log)
    {
        _log = log;
        Text = "MySQL 增量更新";
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(760, 520);
        MinimumSize = new Size(680, 470);
        ShowInTaskbar = false;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1, RowCount = 5 };
        for (var row = 0; row < layout.RowCount; row++)
            layout.RowStyles.Add(row == 4 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(CreateLabel("只执行明确选定的 SQL 文件；不启动或停止应用。请使用仅有目标库必要权限的账号。"), 0, 0);
        _inputs.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _inputs.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _inputs.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        AddInput("主机", _host);
        AddInput("端口", _port);
        AddInput("目标库", _database);
        AddInput("账号", _user);
        AddInput("密码", _password);
        AddInput("CA 证书（非回环必填）", _caCertificate, "证书文件 (*.pem;*.crt)|*.pem;*.crt|所有文件 (*.*)|*.*");
        AddInput("增量 SQL 文件", _script, "SQL 文件 (*.sql)|*.sql");
        layout.Controls.Add(_inputs, 0, 1);
        var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Left };
        actions.Controls.AddRange([_testConnection, _execute, _close]);
        layout.Controls.Add(actions, 0, 2);
        layout.Controls.Add(_status, 0, 3);
        layout.Controls.Add(_details, 0, 4);
        Controls.Add(layout);
        _details.Text = "填写 MySQL 账号和密码即可测试连接，不需要先选择脚本。密码不写入配置或日志。\r\n" +
            "脚本须为 UTF-8 无 BOM，且不能依赖 SOURCE 等客户端命令。";
        _testConnection.Click += OnTestConnectionClick;
        _execute.Click += OnExecuteClick;
        _close.Click += (_, _) => Close();
        foreach (var input in new[] { _host, _port, _database, _user, _password, _caCertificate })
            input.TextChanged += (_, _) =>
            {
                if (!_showingConnectionTest)
                    return;
                _showingConnectionTest = false;
                _status.Text = "状态：连接参数已修改，请重新测试";
                _details.Clear();
            };
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_busy && e.CloseReason == CloseReason.UserClosing)
            e.Cancel = true;
        base.OnFormClosing(e);
    }

    private async void OnTestConnectionClick(object? sender, EventArgs e)
    {
        SetBusy(true);
        _showingConnectionTest = true;
        _status.Text = "状态：正在测试连接…";
        _details.Clear();
        var password = _password.Text;
        try
        {
            var request = ReadConnection();
            await Task.Run(() => MySqlScriptRunner.TestConnection(request, password));
            _status.Text = "状态：连接成功";
            _details.Text = $"已连接 {request.Host}（端口 {request.Port}）/ {request.Database}。\r\n" +
                "测试只执行了 SELECT 1；未执行 SQL 文件，也未验证增量脚本所需的权限。";
            _log.TryWrite("MySQL 连接测试成功");
        }
        catch (Exception ex) when (IsClientError(ex))
        {
            _status.Text = "状态：连接测试失败";
            _details.Text = DescribeError(ex, password);
            _log.TryWrite("MySQL 连接测试失败", ex);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnExecuteClick(object? sender, EventArgs e)
    {
        SetBusy(true);
        _showingConnectionTest = false;
        _status.Text = "状态：检查输入…";
        _details.Clear();
        var mayHaveExecuted = false;
        var password = _password.Text;
        try
        {
            var request = ReadConnection();
            MySqlScriptRunner.RequirePassword(password);
            var script = await MySqlScriptRunner.ReadScriptAsync(_script.Text);
            var tls = request.CaCertificate is { } ca ? $"验证服务端身份（CA：{ca}）" : "本机回环 TCP，要求 TLS";
            var confirmation = MessageBox.Show(this,
                "危险操作检测！\r\n操作类型：执行 MySQL 增量 SQL\r\n" +
                $"影响范围：{request.Host}（端口 {request.Port}） / {request.Database}\r\n" +
                $"账号：{request.User}\r\n脚本：{script.Path}（{script.Length:N0} 字节）\r\n连接安全：{tls}\r\n\r\n" +
                "风险评估：SQL 可能修改数据或表结构；失败也可能已部分生效。填写的库是默认库，不限制脚本访问账号有权限的其他库。\r\n" +
                "请确认脚本可信、应用已按发布要求停机或允许在线变更，并已准备好备份和恢复方案。确认执行？",
                "确认执行数据库更新", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (confirmation != DialogResult.Yes)
            {
                _status.Text = "状态：已取消，未执行 SQL";
                return;
            }

            _status.Text = "状态：正在连接并执行，请勿关闭工具…";
            _log.TryWrite("开始 MySQL 增量更新");
            var count = await Task.Run(() =>
            {
                using var connection = MySqlScriptRunner.OpenConnection(request, password);
                // 连接失败和发送 SQL 后失败要分开提示；后者可能已经部分生效。
                mayHaveExecuted = true;
                return MySqlScriptRunner.Execute(connection, script);
            });
            _status.Text = "状态：SQL 执行完成";
            _details.Text = $"已执行 {count} 条语句。未切换部署文件或启动服务。";
            _log.TryWrite("MySQL 增量更新完成");
        }
        catch (Exception ex) when (IsClientError(ex))
        {
            _status.Text = mayHaveExecuted ? "状态：执行结果未确认，请核对数据库现场" : "状态：未执行 SQL";
            var detail = DescribeError(ex, password);
            _details.Text = mayHaveExecuted ? $"{detail}\r\n不要直接重跑；请先确认数据库实际状态。" : detail;
            _log.TryWrite(mayHaveExecuted ? "MySQL 增量更新结果未确认" : "MySQL 增量更新未开始", ex);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void AddInput(string label, TextBox input, string? filter = null)
    {
        var row = _inputs.RowCount++;
        _inputs.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        input.AccessibleName = label;
        _inputs.Controls.Add(CreateLabel(label), 0, row);
        _inputs.Controls.Add(input, 1, row);
        if (filter is null)
            return;
        var browse = new Button { Text = "选择…", AccessibleName = $"选择{label}", AutoSize = true };
        _inputs.Controls.Add(browse, 2, row);
        browse.Click += (_, _) =>
        {
            using var dialog = new OpenFileDialog { Filter = filter, CheckFileExists = true, AddExtension = false, RestoreDirectory = true };
            if (dialog.ShowDialog(this) == DialogResult.OK)
                input.Text = dialog.FileName;
        };
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        _inputs.Enabled = _testConnection.Enabled = _execute.Enabled = _close.Enabled = !busy;
    }

    private MySqlConnectionRequest ReadConnection() => MySqlConnectionRequest.Create(_host.Text, _port.Text,
        _database.Text, _user.Text, _caCertificate.Text);

    private static bool IsClientError(Exception ex) => ex is MySqlException or ArgumentException or IOException or InvalidDataException or
        UnauthorizedAccessException or NotSupportedException or Win32Exception or InvalidOperationException or TimeoutException or
        AuthenticationException or CryptographicException;

    private static string DescribeError(Exception ex, string password)
    {
        var detail = ex.Message;
        // 只显示错误摘要；即使驱动或服务器的消息含有输入的密码，也不在窗口回显。
        if (password.Length > 0)
            detail = detail.Replace(password, "[已遮蔽]", StringComparison.Ordinal);
        if (detail.Length > 4000)
            detail = detail[..4000] + "…";
        return ex is MySqlException mysql && mysql.Number != 0 ? $"MySQL 错误 {mysql.Number}：{detail}" : detail;
    }

    private static TextBox CreateInput(string value = "") => new() { Text = value, Dock = DockStyle.Fill };

    private static Label CreateLabel(string text) => new()
    {
        Text = text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 6, 3, 6)
    };
}
