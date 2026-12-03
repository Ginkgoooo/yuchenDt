namespace yuchenDt.Deploy;

internal sealed record StagingValidationResult(string StagedDist, CheckedNginxConfiguration Nginx);

internal sealed class StagingValidation(NginxConfiguration nginx)
{
    public async Task<StagingValidationResult> RunAsync(DeploymentSettings settings, ApiProxyPathMode apiPathMode, IProgress<string> progress)
    {
        var ports = settings.RequirePorts();
        var root = LocalPath.Normalize(settings.DeploymentRoot);
        LocalPath.RequireOrdinaryDirectoryChain(root);
        var zip = LocalPath.Normalize(settings.FrontendZip);
        if (!string.Equals(Path.GetExtension(zip), ".zip", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择 .zip 格式的前端压缩包。");

        // 先确认可生成配置且随包 Nginx 文件齐备，避免明知无法继续还解压大包。
        nginx.CheckPrerequisites(root, apiPathMode, ports);
        progress.Report("解压到本次独立暂存目录，并校验文件长度与 CRC-32");
        var stagedDist = FrontendZip.ExtractToStaging(zip, root);

        progress.Report("使用随包 Nginx 执行语法校验，不启动服务");
        var checkedConfig = await nginx.PrepareAndCheckAsync(root, stagedDist, apiPathMode, ports).ConfigureAwait(false);
        return new StagingValidationResult(stagedDist, checkedConfig);
    }
}
