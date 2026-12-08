using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Text.Json;
using System.Windows.Forms;

namespace yuchenDt.Deploy;

internal sealed class MainForm : Form
{
    // 独立暂存入口仅用于本地测试；开启服务流程仍会暂存并校验。
#if DEBUG
    private const bool ShowStagingButton = true;
#else
    private const bool ShowStagingButton = false;
#endif

    private const string ServiceStartingText = "服务启动中...";

    private readonly DeploymentSettingsStore _settingsStore;
    private readonly PreflightChecks _preflight;
    private readonly StagingValidation _staging;
    private readonly DeploymentCoordinator _deployment;
    private readonly DeploymentLog _log;
    private readonly NginxTemplate _nginxTemplate;
    private readonly TextBox _backendJar = new() { Dock = DockStyle.Fill };
    private readonly TextBox _frontendZip = new() { Dock = DockStyle.Fill };
    private readonly TextBox _deploymentRoot = new() { Dock = DockStyle.Fill };
    private readonly TextBox _frontendPort = new() { Width = 75, MaxLength = 5, AccessibleName = "前端 Nginx 端口" };
    private readonly TextBox _backendPort = new() { Width = 75, MaxLength = 5, AccessibleName = "后端实际监听端口" };
    private readonly Button _useBackendRecommendation = new() { Text = "使用推荐值", AutoSize = true, Visible = false };
    private readonly Button _browseJar = new() { Text = "选择…", AutoSize = true };
    private readonly Button _browseZip = new() { Text = "选择…", AutoSize = true };
    private readonly Button _browseRoot = new() { Text = "选择…", AutoSize = true };
    private readonly ComboBox _apiMode = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, AccessibleName = "/api 前缀规则" };
    private readonly Button _runPreflight = new() { Text = "开始预检", AutoSize = true };
    private readonly Button _runStaging = new() { Text = "暂存并校验", AutoSize = true, Visible = ShowStagingButton };
    private readonly Button _runDeployment = new() { Text = "开启服务", AutoSize = true };
    private readonly Button _mysqlUpdate = new() { Text = "MySQL 增量更新…", AutoSize = true };
    private readonly Button _stopServices = new() { Text = "停止服务", AutoSize = true, Enabled = false };
    private readonly Button _openAccess = new() { Text = "打开访问地址", AutoSize = true, Enabled = false };
    private readonly Label _status = CreateLabel("状态：尚未检查");
    private readonly Label _backendStatus = CreateLabel("后端：待检查");
    private readonly System.Windows.Forms.Timer _backendListenerTimer = new() { Interval = 1000 };
    private readonly Label _settingsStatus = CreateLabel("");
    private readonly Label _logStatus = CreateLabel("");
    private readonly TextBox _details = new()
    {
        Dock = DockStyle.Fill,
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Vertical,
        BackColor = SystemColors.Window,
        AccessibleName = "预检结果"
    };

    private DeploymentSettings _savedSettings = new();
    private bool _settingsReadFailed;
    private bool _checking;
    private bool _keepDeploymentRoot;
    private bool _canStopServices;
    private StaleNginxPid? _recoverablePid;
    private string? _inspectedRoot;
    private string? _accessUrl;
    private NginxListenBinding? _configuredFrontend;
    private int? _recommendedBackendPort;
    private bool _syncingFrontendPort;
    private (ProcessIdentity Identity, int Port)? _backendListenerTarget;
    private bool _checkingBackendListener;

    public MainForm(DeploymentSettingsStore settingsStore, PreflightChecks preflight, StagingValidation staging,
        DeploymentCoordinator deployment, DeploymentLog log, NginxTemplate nginxTemplate)
    {
        _settingsStore = settingsStore;
        _preflight = preflight;
        _staging = staging;
        _deployment = deployment;
        _log = log;
        _nginxTemplate = nginxTemplate;

        Text = "yuchenDt 一键部署工具";
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(850, 552);
        MinimumSize = new Size(720, 440);

        SuspendLayout();
        CreateLayout();
        _apiMode.Items.Add(new ProxyOption(ApiProxyPathMode.PreservePrefix, "保留前缀：/api/users → /api/users"));
        _apiMode.Items.Add(new ProxyOption(ApiProxyPathMode.StripPrefix, "剥离前缀：/api/users → /users"));
        _apiMode.SelectedIndex = -1;
        LoadSettings();
        SyncFrontendPort(saveChanges: false);
        _browseJar.Click += (_, _) => SelectFile(_backendJar, "Java 应用包 (*.jar)|*.jar");
        _browseZip.Click += (_, _) => SelectFile(_frontendZip, "前端压缩包 (*.zip)|*.zip");
        _browseRoot.Click += async (_, _) =>
        {
            SelectDirectory();
            await RefreshSelectedDirectoryAsync();
        };
        _backendJar.TextChanged += (sender, e) =>
        {
            // 换包后不要沿用上一个 JAR 的已确认端口。
            _backendPort.Clear();
            OnInputChanged(sender, e);
        };
        _frontendPort.TextChanged += OnInputChanged;
        _frontendPort.Validated += (_, _) =>
        {
            if (!_checking && !_keepDeploymentRoot)
                SyncFrontendPort(saveChanges: true);
        };
        _backendPort.TextChanged += OnInputChanged;
        _useBackendRecommendation.Click += (sender, e) =>
        {
            if (_recommendedBackendPort is not { } port)
                return;
            _backendPort.Text = port.ToString(CultureInfo.InvariantCulture);
            OnPreflightClick(sender, e);
        };
        _frontendZip.TextChanged += OnInputChanged;
        _deploymentRoot.TextChanged += (sender, e) =>
        {
            // 路径修改后，之前的进程身份和访问地址不再对应当前目录。
            _inspectedRoot = null;
            _canStopServices = false;
            _recoverablePid = null;
            _accessUrl = null;
            SetBackendListenerStatus("后端：待检查");
            _stopServices.Enabled = _openAccess.Enabled = false;
            OnInputChanged(sender, e);
        };
        _deploymentRoot.Validated += async (_, _) => await RefreshSelectedDirectoryAsync();
        _apiMode.SelectedIndexChanged += OnInputChanged;
        _runPreflight.Click += OnPreflightClick;
        _runStaging.Click += OnStagingClick;
        _runDeployment.Click += OnDeployClick;
        _mysqlUpdate.Click += (_, _) =>
        {
            // 独立窗口执行 SQL，关闭前不允许从主窗口发起其他操作。
            using var update = new MySqlUpdateForm(_log);
            update.ShowDialog(this);
        };
        _stopServices.Click += OnStopClick;
        _openAccess.Click += OnOpenAccessClick;
        _backendListenerTimer.Tick += RefreshBackendListenerAsync;
        Shown += async (_, _) => await RefreshSelectedDirectoryAsync();
        AcceptButton = _runPreflight;
        ResumeLayout();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            if (_checking)
            {
                e.Cancel = true;
            }
            else if (!SyncFrontendPort(saveChanges: true) || !TrySaveSettings(CurrentSettings()))
            {
                var answer = MessageBox.Show(this, "本次输入尚未保存。确定关闭并放弃更改吗？", "配置未保存",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                e.Cancel = answer != DialogResult.Yes;
            }
        }

        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _backendListenerTarget = null;
            _backendListenerTimer.Dispose();
        }
        base.Dispose(disposing);
    }

    private void CreateLayout()
    {
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(16),
            ColumnCount = 3,
            RowCount = 12
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        for (var row = 0; row < layout.RowCount; row++)
            layout.RowStyles.Add(row == 9 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));

        var stagingHint = ShowStagingButton ? "「暂存并校验」不替换正式文件；" : "";
        AddFullRow(CreateLabel(stagingHint + "「开启服务」会切换文件并启动服务，业务由运维登录验收。"), 0);
        AddPathRow("后端 JAR", _backendJar, _browseJar, 1);
        AddPathRow("前端 ZIP", _frontendZip, _browseZip, 2);
        AddPathRow("部署目录", _deploymentRoot, _browseRoot, 3);
        var ports = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Left };
        ports.Controls.Add(CreateLabel("前端 Nginx"));
        ports.Controls.Add(_frontendPort);
        ports.Controls.Add(CreateLabel("后端实际端口"));
        ports.Controls.Add(_backendPort);
        ports.Controls.Add(CreateLabel("预检自动识别后端"));
        ports.Controls.Add(_useBackendRecommendation);
        layout.Controls.Add(CreateLabel("部署端口"), 0, 4);
        layout.Controls.Add(ports, 1, 4);
        layout.SetColumnSpan(ports, 2);
        layout.Controls.Add(CreateLabel("/api 前缀"), 0, 5);
        layout.Controls.Add(_apiMode, 1, 5);
        var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Left };
        actions.Controls.Add(_runPreflight);
        actions.Controls.Add(_runStaging);
        actions.Controls.Add(_mysqlUpdate);
        actions.Controls.Add(_runDeployment);
        actions.Controls.Add(_stopServices);
        actions.Controls.Add(_openAccess);
        AddFullRow(actions, 6);
        AddFullRow(_status, 7);
        AddFullRow(_backendStatus, 8);
        AddFullRow(_details, 9);
        AddFullRow(_settingsStatus, 10);
        AddFullRow(_logStatus, 11);
        Controls.Add(layout);

        void AddFullRow(Control control, int row)
        {
            layout.Controls.Add(control, 0, row);
            layout.SetColumnSpan(control, 3);
        }

        void AddPathRow(string title, TextBox input, Button browse, int row)
        {
            input.AccessibleName = title;
            browse.AccessibleName = $"选择{title}";
            layout.Controls.Add(CreateLabel(title), 0, row);
            layout.Controls.Add(input, 1, row);
            layout.Controls.Add(browse, 2, row);
        }
    }

    private void LoadSettings()
    {
        _logStatus.Text = $"工具日志：{_log.FilePath}";
        try
        {
            _savedSettings = _settingsStore.Load();
            _backendJar.Text = _savedSettings.BackendJar;
            _frontendZip.Text = _savedSettings.FrontendZip;
            _deploymentRoot.Text = _savedSettings.DeploymentRoot;
            _backendPort.Text = _savedSettings.BackendPort?.ToString(CultureInfo.InvariantCulture) ?? "";
            _settingsStatus.Text = "前端端口改完离开输入框即保存到 Nginx 部署配置。";
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _settingsReadFailed = true;
            _settingsStatus.Text = "无法读取 config.json。本次不会覆盖原文件；请检查文件格式与权限后重开。";
            _details.Text = $"配置读取失败：{ex.Message}";
            WriteLog("配置读取失败", ex);
        }
    }

    private bool SyncFrontendPort(bool saveChanges)
    {
        _syncingFrontendPort = true;
        var input = _frontendPort.Text.Trim();
        var editedFrom = saveChanges && !_keepDeploymentRoot && _configuredFrontend is { } previous &&
            input != previous.Port.ToString(CultureInfo.InvariantCulture) ? _configuredFrontend : null;
        try
        {
            NginxListenBinding current;
            if (editedFrom is { } expected)
            {
                if (!int.TryParse(input, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || !DeploymentPorts.IsValid(port))
                {
                    _status.Text = "状态：前端端口必须是 1–65535 的整数，未保存";
                    return false;
                }
                current = _nginxTemplate.SavePort(expected, port);
                _settingsStatus.Text = $"前端监听 {current} 已保存到 Nginx 部署配置，下次部署生效。";
            }
            else
            {
                current = _nginxTemplate.ReadBinding();
            }
            _configuredFrontend = current;
            _frontendPort.Text = current.Port.ToString(CultureInfo.InvariantCulture);
            return true;
        }
        catch (Exception ex) when (DeploymentCoordinator.IsOperationError(ex))
        {
            // 保存出错时保留待提交的输入，后续点击不能用旧的监听地址或端口继续部署。
            if (editedFrom is null)
            {
                _configuredFrontend = null;
                _frontendPort.Clear();
            }
            _status.Text = "状态：无法读取或保存 Nginx 部署配置";
            _details.Text = ex.Message;
            WriteLog("Nginx 部署配置读取或保存失败", ex);
            return false;
        }
        finally
        {
            _syncingFrontendPort = false;
        }
    }

    private bool TrySaveSettings(DeploymentSettings settings)
    {
        settings = settings with { LegacyFrontendPort = 0, FrontendBinding = null };
        if (settings == _savedSettings)
            return true;
        if (_settingsReadFailed)
            return false;
        if (settings.BackendPort is { } backend && !DeploymentPorts.IsValid(backend))
        {
            _settingsStatus.Text = "配置未保存：请填写 1–65535 的后端端口，或清空后再保存。";
            return false;
        }

        try
        {
            _settingsStore.Save(settings);
            _savedSettings = settings;
            _settingsStatus.Text = "路径和后端端口已保存到 config.json；前端监听地址和端口以 Nginx 部署配置为准。";
            WriteLog("部署配置已保存");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _settingsStatus.Text = "配置未保存。请确认交付包所在目录可写后重试。";
            WriteLog("配置保存失败", ex);
            return false;
        }
    }

    private async void OnPreflightClick(object? sender, EventArgs e)
    {
        if (!SyncFrontendPort(saveChanges: true))
            return;
        var settings = CurrentSettings();
        _recommendedBackendPort = null;
        _useBackendRecommendation.Visible = false;
        SetChecking(true);
        _status.Text = "状态：正在预检…";
        _details.Clear();
        WriteLog("开始基础预检");

        try
        {
            var preview = await Task.Run(() => _preflight.RunForUser(settings));
            if (preview.Settings.BackendPort != settings.BackendPort)
                _backendPort.Text = preview.Settings.BackendPort?.ToString(CultureInfo.InvariantCulture) ?? "";
            if (!_keepDeploymentRoot && preview.Recommendation is { } recommended && preview.Settings.BackendPort != recommended.Port)
            {
                _recommendedBackendPort = recommended.Port;
                _useBackendRecommendation.Visible = true;
            }
            TrySaveSettings(preview.Settings);
            var results = preview.Checks;
            _details.Lines = results.Select(result => $"[{OutcomeText(result.Outcome)}] {result.Item}：{result.Detail}").ToArray();
            _status.Text = results.Any(result => result.Outcome == CheckOutcome.Failed) ? "状态：基础预检未通过"
                : results.Any(result => result.Outcome == CheckOutcome.Warning) ? "状态：基础预检完成，有提示"
                : "状态：基础预检通过";
            await RefreshDeploymentViewAsync(settings.DeploymentRoot, keepStatus: true);
            WriteLog("基础预检结束：" + string.Join("；", results.Select(result => $"{result.Item}={OutcomeText(result.Outcome)}")));
        }
        finally
        {
            SetChecking(false);
        }
    }

    private async void OnStagingClick(object? sender, EventArgs e)
    {
        if (_apiMode.SelectedItem is not ProxyOption option)
        {
            MessageBox.Show(this, "请先按真实后端路径选择是否保留 /api 前缀。工具不会替你选择。", "未选择 /api 规则",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            _apiMode.Focus();
            return;
        }

        if (!SyncFrontendPort(saveChanges: true))
            return;
        var settings = CurrentSettings();
        if (string.IsNullOrWhiteSpace(settings.FrontendZip) || string.IsNullOrWhiteSpace(settings.DeploymentRoot))
        {
            MessageBox.Show(this, "请选择前端 ZIP 和已有的部署目录。", "缺少暂存校验参数",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (!CheckPortInput(settings))
            return;

        var confirmation = MessageBox.Show(this,
            $"本次只在部署目录的 .yuchenDt\\staging 下解压文件并运行随包的 nginx.exe -t。" + Environment.NewLine +
            $"部署目录：{settings.DeploymentRoot}" + Environment.NewLine +
            $"代理规则：{option.Text}；前端 {settings.FrontendBinding} → 后端 {settings.BackendPort}" + Environment.NewLine +
            "不会替换正式文件或启动服务。请确认交付包来源可信，且交付包与部署目录不允许其他低权限用户写入。是否继续？",
            "确认暂存校验", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (confirmation != DialogResult.Yes)
            return;
        if (!TrySaveSettings(settings))
        {
            _status.Text = "状态：配置未保存，暂存未开始";
            return;
        }

        SetChecking(true);
        _status.Text = "状态：正在检查暂存条件…";
        _details.Clear();
        WriteLog($"开始暂存校验，代理模式={option.Mode}");

        try
        {
            var progress = new Progress<string>(step =>
            {
                if (_checking)
                    _status.Text = $"状态：{step}…";
            });
            var result = await Task.Run(() => _staging.RunAsync(settings, option.Mode, progress));
            _details.Lines = new[]
            {
                $"[通过] ZIP 暂存解压及内容校验：{result.StagedDist}",
                $"[通过] Nginx 语法校验：{result.Nginx.ConfigPath}",
                result.Nginx.Diagnostics,
                "仅验证了暂存文件和配置语法；未替换正式文件，未启动服务，未验证实际 /api 转发。"
            };
            _status.Text = "状态：暂存校验通过（未部署）";
            WriteLog("暂存校验通过");
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException
            or NotSupportedException or Win32Exception or TimeoutException)
        {
            _status.Text = "状态：暂存校验失败";
            _details.Text = $"{ex.Message}{Environment.NewLine}{Environment.NewLine}未切换正式文件或启动服务；已产生的暂存文件不自动删除。";
            WriteLog("暂存校验失败", ex);
        }
        finally
        {
            SetChecking(false);
        }
    }

    private async void OnDeployClick(object? sender, EventArgs e)
    {
        if (!SyncFrontendPort(saveChanges: true))
            return;
        var settings = CurrentSettings();
        if (_apiMode.SelectedItem is not ProxyOption option || string.IsNullOrWhiteSpace(settings.DeploymentRoot))
        {
            MessageBox.Show(this, "请选择部署目录，并明确选择 /api 前缀规则。", "缺少部署参数",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (!CheckPortInput(settings))
            return;

        var confirmedPid = _recoverablePid;
        var recoveryHint = confirmedPid is null ? "" : "本次会复核并改名备份残留的 nginx.pid，不会向旧 PID 发送停止指令。\r\n";
        var confirmation = MessageBox.Show(this,
            $"目标：{settings.DeploymentRoot}\r\n代理：{option.Text}\r\n前端监听：{settings.FrontendBinding}\r\n后端转发：127.0.0.1:{settings.BackendPort}\r\n\r\n" +
            recoveryHint + "请确认后端配置实际使用上面的端口；工具不会修改 JAR 或启动参数。\r\n" +
            "本次会切换该目录内的受管文件，并启动后端 JAR 与随包 Nginx。请确认包、JDK 和目录可信，目录不允许其他低权限用户写入，且后端使用的是本次预期的配置与数据库。\r\n" +
            "本操作不会执行 SQL。如本次版本需要数据库更新，请先确认已通过独立入口或其他方式执行成功。\r\n业务由你自行在浏览器登录验收。是否继续？",
            "确认开启服务", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (confirmation != DialogResult.Yes)
            return;
        if (!TrySaveSettings(settings))
        {
            _status.Text = "状态：配置未保存，部署未开始";
            return;
        }

        var progress = new Progress<string>(step =>
        {
            if (_checking)
                _status.Text = $"状态：{step}…";
        });
        SetBackendListenerStatus(ServiceStartingText);
        await RunServiceOperationAsync(settings.DeploymentRoot, "部署", () =>
        {
            var (files, archivedPid) = _deployment.Deploy(settings, option.Mode, progress, confirmedPid);
            return $"文件切换记录：{files.JournalPath}" + (archivedPid is null ? "" : $"{Environment.NewLine}残留 PID 备份：{archivedPid}");
        });
    }

    private async void OnStopClick(object? sender, EventArgs e)
    {
        if (_checking || !_canStopServices)
            return;
        var root = CurrentSettings().DeploymentRoot;
        if (MessageBox.Show(this, $"停止此目录记录的服务？\r\n{root}", "确认停止服务",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;

        SetBackendListenerStatus("后端：正在停止…");
        await RunServiceOperationAsync(root, "停止服务", () =>
        {
            _deployment.Stop(root);
            return "已停止本工具记录的服务，未清理部署文件。";
        });
    }

    private void OnOpenAccessClick(object? sender, EventArgs e)
    {
        var accessUrl = _accessUrl;
        if (accessUrl is null)
            return;
        try
        {
            using var browser = Process.Start(new ProcessStartInfo(accessUrl) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            _details.AppendText($"{Environment.NewLine}无法打开浏览器，请手动访问 {accessUrl}：{ex.Message}");
            WriteLog("打开浏览器失败", ex);
        }
    }

    private async Task RunServiceOperationAsync(string root, string action, Func<string> work)
    {
        SetChecking(true);
        _status.Text = $"状态：正在{action}…";
        _details.Clear();
        WriteLog($"开始{action}");
        try
        {
            _details.Text = await Task.Run(work);
            _status.Text = $"状态：{action}完成";
            await RefreshDeploymentViewAsync(root);
            WriteLog($"{action}操作完成");
        }
        catch (Exception ex) when (DeploymentCoordinator.IsOperationError(ex))
        {
            _status.Text = $"状态：{action}失败，请核对现场";
            _details.Text = ex.Message;
            await RefreshDeploymentViewAsync(root, keepStatus: true);
            WriteLog($"{action}操作失败", ex);
        }
        finally
        {
            SetChecking(false);
        }
    }

    private void SetBackendListenerStatus(string text, (ProcessIdentity Identity, int Port)? target = null)
    {
        _backendListenerTarget = target;
        var starting = text == ServiceStartingText;
        if (_backendStatus.Text != text)
        {
            _backendStatus.Text = text;
            _backendStatus.ForeColor = starting && !SystemInformation.HighContrast ? Color.RoyalBlue : Color.Empty;
        }
        _backendListenerTimer.Enabled = starting || target is not null;
    }

    private async void RefreshBackendListenerAsync(object? sender, EventArgs e)
    {
        // 复用一秒一次的定时器，只切换文字颜色，保持文案始终可读。
        if (_backendStatus.Text == ServiceStartingText)
            _backendStatus.ForeColor = !SystemInformation.HighContrast && _backendStatus.ForeColor != Color.RoyalBlue
                ? Color.RoyalBlue : Color.Empty;

        if (_checkingBackendListener || _backendListenerTarget is not { } target)
            return;
        _checkingBackendListener = true;
        try
        {
            // 仅用于界面展示；不阻塞 Nginx 启动，也不改变部署或回退判定。
            var state = await Task.Run(() => DeploymentServices.InspectBackendListener(target.Identity, target.Port));
            if (_backendListenerTarget != target)
                return;
            if (state == ProcessListenerState.Exited)
                SetBackendListenerStatus("后端：已退出");
            else
                SetBackendListenerStatus(state == ProcessListenerState.Listening ? "服务启动完成" : ServiceStartingText, target);
        }
        catch (Exception ex) when (DeploymentCoordinator.IsOperationError(ex))
        {
            const string text = "后端：无法确认状态";
            if (_backendListenerTarget == target && _backendStatus.Text != text)
            {
                SetBackendListenerStatus(text, target);
                WriteLog("后端监听状态无法核对", ex);
            }
        }
        finally
        {
            _checkingBackendListener = false;
        }
    }

    private async Task RefreshSelectedDirectoryAsync()
    {
        var root = _deploymentRoot.Text.Trim();
        if (_checking || string.Equals(root, _inspectedRoot, StringComparison.OrdinalIgnoreCase))
            return;
        SetChecking(true);
        try { await RefreshDeploymentViewAsync(root); }
        finally { SetChecking(false); }
    }

    private async Task RefreshDeploymentViewAsync(string root, bool keepStatus = false)
    {
        _inspectedRoot = root;
        try
        {
            var state = await Task.Run(() => _deployment.Inspect(root));
            _keepDeploymentRoot = state.MustKeepRoot;
            _canStopServices = state.CanStop;
            _recoverablePid = state.RecoverablePid;
            _accessUrl = state.CanOpen ? state.Ports?.AccessUrl : null;
            if (state.BackendRunning && state.BackendIdentity is { } identity && state.Ports is { } runningPorts)
            {
                // 监测运行记录里的端口，不使用可能已修改的下次部署参数。
                var target = (identity, runningPorts.Backend);
                if (_backendListenerTarget != target)
                    SetBackendListenerStatus(ServiceStartingText, target);
            }
            else
            {
                SetBackendListenerStatus(state.BackendIdentity is null ? "后端：未运行" : "后端：已退出");
            }
            if (state.MustKeepRoot && state.Ports is { } ports)
            {
                // 已运行实例的访问地址以运行记录为准；前端输入框仍对应下次部署模板。
                _backendPort.Text = ports.Backend.ToString(CultureInfo.InvariantCulture);
            }
            var details = new List<string>();
            if (state.ReviewReason is { } reviewReason)
                details.Add($"无法启用「开启服务」：{reviewReason}");
            if (state.StopBlockedReason is { } stopBlockedReason && stopBlockedReason != state.ReviewReason)
                details.Add($"无法启用「停止服务」：{stopBlockedReason}");
            if (state.RecoverablePid is not null)
                details.Add("上次运行的 Nginx PID 文件仍在，已核对服务退出。点「开启服务」并确认后才会复核及备份。");
            if (state.BackendLog is not null)
                details.Add($"后端日志：{state.BackendLog}");
            if (state.NginxLog is not null)
                details.Add($"Nginx 启动日志：{state.NginxLog}");
            if (_accessUrl is { } accessUrl)
            {
                details.Add($"请自行在浏览器登录验收：{accessUrl}");
                if (state.Ports?.LoopbackAccessUrl is { } loopbackUrl)
                    details.Add($"部署机本机也可访问：{loopbackUrl}");
            }
            if (details.Count > 0)
                _details.AppendText((_details.TextLength == 0 ? "" : Environment.NewLine) + string.Join(Environment.NewLine, details));
            var runStatus = state.CanOpen ? "服务进程已启动，待人工验收"
                : state.ReviewReason is not null ? "运行记录需核对，见详情"
                : state.MustKeepRoot ? "部分服务运行，请核对"
                : state.RecoverablePid is not null ? "服务已停止，可开启（发现残留 PID）" : null;
            if (runStatus is not null)
                _status.Text = keepStatus ? $"{_status.Text}；{runStatus}" : $"状态：{runStatus}";
        }
        catch (Exception ex) when (DeploymentCoordinator.IsOperationError(ex))
        {
            _keepDeploymentRoot = ex is not ArgumentException;
            _canStopServices = false;
            _recoverablePid = null;
            _accessUrl = null;
            SetBackendListenerStatus("后端：无法确认状态");
            _status.Text = keepStatus ? $"{_status.Text}；无法核对运行记录" : "状态：无法核对运行记录";
            _details.AppendText($"{Environment.NewLine}{ex.Message}");
            WriteLog("核对运行记录失败", ex);
        }
    }

    private void SetChecking(bool checking)
    {
        _checking = checking;
        foreach (var control in new Control[] { _backendJar, _frontendZip, _deploymentRoot, _browseJar, _browseZip, _browseRoot,
            _frontendPort, _backendPort, _apiMode, _runDeployment })
            control.Enabled = !checking && !_keepDeploymentRoot;
        _runPreflight.Enabled = _runStaging.Enabled = _mysqlUpdate.Enabled = !checking;
        _stopServices.Enabled = !checking && _canStopServices;
        _openAccess.Enabled = !checking && _accessUrl is not null;
        _useBackendRecommendation.Enabled = !checking && !_keepDeploymentRoot;
    }

    private void OnInputChanged(object? sender, EventArgs e)
    {
        if (_checking || _syncingFrontendPort)
            return;
        _status.Text = "状态：尚未检查";
        _details.Clear();
        _recommendedBackendPort = null;
        _useBackendRecommendation.Visible = false;
        if (!_settingsReadFailed)
            _settingsStatus.Text = "前端端口改完离开输入框即保存到 Nginx 部署配置。";
    }

    private bool CheckPortInput(DeploymentSettings settings)
    {
        if (settings.PortError is not { } error)
            return true;
        MessageBox.Show(this, error, "部署端口无效", MessageBoxButtons.OK, MessageBoxIcon.Information);
        _backendPort.Focus();
        return false;
    }

    private void SelectFile(TextBox input, string filter)
    {
        using var dialog = new OpenFileDialog
        {
            Filter = filter,
            CheckFileExists = true,
            AddExtension = false,
            RestoreDirectory = true
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            input.Text = dialog.FileName;
    }

    private void SelectDirectory()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "选择部署根目录",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            _deploymentRoot.Text = dialog.SelectedPath;
    }

    private DeploymentSettings CurrentSettings() => new()
    {
        BackendJar = _backendJar.Text.Trim(),
        FrontendZip = _frontendZip.Text.Trim(),
        DeploymentRoot = _deploymentRoot.Text.Trim(),
        FrontendBinding = _configuredFrontend,
        BackendPort = ReadBackendPort()
    };

    private int? ReadBackendPort()
    {
        var text = _backendPort.Text.Trim();
        if (text.Length == 0)
            return null;
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var port) ? port : 0;
    }

    private void WriteLog(string message, Exception? exception = null) =>
        _logStatus.Text = _log.TryWrite(message, exception) ?? $"工具日志：{_log.FilePath}";

    private static Label CreateLabel(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        Margin = new Padding(3, 6, 3, 6)
    };

    private sealed record ProxyOption(ApiProxyPathMode Mode, string Text)
    {
        public override string ToString() => Text;
    }

    private static string OutcomeText(CheckOutcome outcome) => outcome switch
    {
        CheckOutcome.Passed => "通过",
        CheckOutcome.Warning => "提示",
        CheckOutcome.Failed => "失败",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null)
    };
}
