using System.Windows.Forms;

namespace yuchenDt.Deploy;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();

        // 避免两份界面互相覆盖 config.json，导致重开时丢失需要管理的部署目录。
        using var singleWindow = new Mutex(false, @"Global\yuchenDt.Deploy.Window");
        bool held;
        try { held = singleWindow.WaitOne(0); }
        catch (AbandonedMutexException) { held = true; }
        if (!held)
        {
            MessageBox.Show("部署工具已打开。", "yuchenDt 一键部署工具", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        try
        {
            // 单文件发布时以 EXE 所在目录为准，不依赖调用方的当前工作目录。
            var packageRoot = AppContext.BaseDirectory;
            var template = new NginxTemplate(packageRoot);
            var preflight = new PreflightChecks(packageRoot);
            var staging = new StagingValidation(new NginxConfiguration(packageRoot));
            var deployment = new DeploymentCoordinator(preflight, staging, new DeploymentServices(packageRoot));
            Application.Run(new MainForm(new DeploymentSettingsStore(packageRoot), preflight, staging, deployment,
                new DeploymentLog(packageRoot), template));
        }
        finally
        {
            singleWindow.ReleaseMutex();
        }
    }
}
