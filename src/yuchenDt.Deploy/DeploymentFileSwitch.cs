using System.Text;

namespace yuchenDt.Deploy;

internal sealed record FileSwitchResult(string JournalPath, string? PreviousFilesPath);

internal sealed class DeploymentRecoveryRequiredException(string message, Exception? inner = null) : IOException(message, inner) { }

internal static class DeploymentFileSwitch
{
    private const string ServicesStartedEntry = "受管进程已启动，业务待人工验收";

    public static void RequireCompletedSwitch(string root, Guid attemptId)
    {
        var owner = Path.Combine(DeploymentLayout.ManagedRoot(root), "managed-root");
        LocalPath.RequireOrdinaryFile(owner);
        RequireOwnerMatches(owner, root);
        var journal = Path.Combine(DeploymentLayout.StagingRoot(root), attemptId.ToString("N"), "switch.journal");
        LocalPath.RequireOrdinaryFile(journal);
        // 已回退的尝试也会归档；只有成功启动的批次才有这个末尾标记。
        if (File.ReadLines(journal).LastOrDefault()?.EndsWith(" " + ServicesStartedEntry, StringComparison.Ordinal) != true)
            throw new IOException("上次部署的归档记录未确认受管进程成功启动。");
    }

    // 调用方须先校验暂存批次、确认交付目录只对可信运维可写，并确认该目录的服务已停止。
    // 启动回调正常返回才提交；若调用方不能确认进程状态，保留待处理记录和所有制品。
    public static FileSwitchResult Apply(string deploymentRoot, Guid attemptId, Action? afterSwitch = null)
    {
        var root = Path.TrimEndingDirectorySeparator(LocalPath.Normalize(deploymentRoot));
        var managed = DeploymentLayout.ManagedRoot(root);
        var attempt = Path.Combine(DeploymentLayout.StagingRoot(root), attemptId.ToString("N"));
        LocalPath.RequireOrdinaryDirectoryChain(attempt);

        var lockPath = Path.Combine(managed, "switch.lock");
        IsOrdinaryIfPresent(lockPath, directory: false);
        using var gate = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var pending = Path.Combine(managed, "switch.pending");
        if (AttributesIfPresent(pending) is not null)
            throw new IOException($"存在未完成的文件切换记录，请先核对现场：{pending}");

        var archived = Path.Combine(attempt, "switch.journal");
        var previous = Path.Combine(attempt, "previous");
        var ownerDraft = Path.Combine(attempt, "managed-root.new");
        if (new[] { archived, previous, ownerDraft }.Any(path => AttributesIfPresent(path) is not null))
            throw new IOException("该批次已有切换现场，拒绝复用。请生成新的暂存批次。");

        var owner = Path.Combine(managed, "managed-root");
        var replacing = IsOrdinaryIfPresent(owner, directory: false);
        if (replacing)
            RequireOwnerMatches(owner, root);

        var configPath = Path.GetFullPath(DeploymentLayout.NginxConfigRelativePath, managed);
        var stagedConfigPath = Path.GetFullPath(DeploymentLayout.NginxConfigRelativePath, Path.Combine(attempt, "nginx-check"));
        var artifacts = new[]
        {
            new Artifact("backend.jar", Path.Combine(attempt, "backend", "yuchenDt.jar"),
                Path.Combine(root, "backend", "yuchenDt.jar"), false),
            new Artifact("dist", Path.Combine(attempt, "dist"), Path.Combine(root, "dist"), true),
            new Artifact("nginx.conf", stagedConfigPath, configPath, false),
            new Artifact("mime.types", Path.Combine(Path.GetDirectoryName(stagedConfigPath)!, "mime.types"),
                Path.Combine(Path.GetDirectoryName(configPath)!, "mime.types"), false)
        };
        foreach (var item in artifacts)
        {
            LocalPath.RequireOrdinaryDirectoryChain(Path.GetDirectoryName(item.Staged)!);
            if (!IsOrdinaryIfPresent(item.Staged, item.Directory))
                throw new IOException($"本次批次缺少候选文件或目录：{item.Staged}");

            var parentExists = CheckTargetParents(root, item.Active, create: false);
            var targetExists = parentExists && IsOrdinaryIfPresent(item.Active, item.Directory);
            if (!replacing && targetExists)
                throw new IOException($"目标已有未登记的文件或目录，不会覆盖：{item.Active}");
            if (replacing && !targetExists)
                throw new IOException($"受管目标缺失，拒绝继续切换：{item.Active}");
        }
        var index = Path.Combine(attempt, "dist", "index.html");
        if (!IsOrdinaryIfPresent(index, directory: false))
            throw new IOException($"候选前端目录缺少 index.html：{index}");

        var moves = new List<MoveStep>();
        foreach (var item in artifacts)
        {
            if (replacing)
                moves.Add(new MoveStep($"备份 {item.Name}", item.Active, Path.Combine(previous, item.Name), item.Directory));
            moves.Add(new MoveStep($"切换 {item.Name}", item.Staged, item.Active, item.Directory));
        }
        if (!replacing)
            moves.Add(new MoveStep("登记受管目录", ownerDraft, owner, false));

        var completed = new Stack<MoveStep>(moves.Count);
        Exception? switchFailure = null;
        using (var journal = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        {
            Append(journal, $"开始; 批次={attemptId:N}; 上一版={replacing}");
            try
            {
                foreach (var item in artifacts)
                    CheckTargetParents(root, item.Active, create: true);
                if (replacing)
                    LocalPath.CreateOrdinaryDirectory(previous);
                else
                    WriteOwnerDraft(ownerDraft, OwnerContent(root));

                foreach (var move in moves)
                {
                    // 先落盘意图，再移动；进程意外中断时不能凭完成记录推定是否已经移动。
                    Append(journal, $"准备 {move.Name}: {move.Source} -> {move.Target}");
                    Move(move.Source, move.Target, move.Directory);
                    completed.Push(move);
                    Append(journal, $"完成 {move.Name}");
                }
                Append(journal, "文件切换完成");
                afterSwitch?.Invoke();
            }
            catch (Exception ex) when (IsFileError(ex) && ex is not DeploymentRecoveryRequiredException)
            {
                switchFailure = ex;
                try
                {
                    Append(journal, $"切换失败: {ex.GetType().Name}; 开始逆序回退");
                    while (completed.TryPop(out var move))
                    {
                        Append(journal, $"准备回退 {move.Name}: {move.Target} -> {move.Source}");
                        Move(move.Target, move.Source, move.Directory);
                        Append(journal, $"回退完成 {move.Name}");
                    }
                    Append(journal, "已恢复切换前的受管目标");
                }
                catch (Exception rollbackError) when (IsFileError(rollbackError))
                {
                    throw new IOException($"文件切换失败且回退未完成。保留现场，禁止继续切换。记录：{pending}",
                        new AggregateException(ex, rollbackError));
                }
            }

            // 回调成功后可能已有进程使用新文件。此处写盘失败不得再回退文件。
            if (switchFailure is null && afterSwitch is not null)
                Append(journal, ServicesStartedEntry);
        }

        try
        {
            File.Move(pending, archived);
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            var previousError = switchFailure is null ? ex : new AggregateException(switchFailure, ex);
            throw new IOException($"无法归档文件切换记录，禁止继续切换。请核对：{pending}", previousError);
        }

        if (switchFailure is not null)
            throw new IOException($"文件切换失败，已恢复切换前的受管目标。记录：{archived}。原因：{switchFailure.Message}", switchFailure);

        return new FileSwitchResult(archived, replacing ? previous : null);
    }

    private static bool CheckTargetParents(string root, string target, bool create)
    {
        var relative = Path.GetRelativePath(root, Path.GetDirectoryName(target)!);
        if (relative == ".")
            return true;

        var parent = root;
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar))
        {
            parent = Path.Combine(parent, segment);
            if (IsOrdinaryIfPresent(parent, directory: true))
                continue;
            if (!create)
                return false;
            LocalPath.CreateOrdinaryDirectory(parent);
        }
        return true;
    }

    private static bool IsOrdinaryIfPresent(string path, bool directory)
    {
        var attributes = AttributesIfPresent(path);
        if (attributes is null)
            return false;
        var value = attributes.Value;
        if ((value & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
            ((value & FileAttributes.Directory) != 0) != directory)
            throw new IOException($"文件切换不接受重解析点或类型不符的目标：{path}");
        return true;
    }

    private static FileAttributes? AttributesIfPresent(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static string OwnerContent(string root) => $"yuchenDt-file-switch-v1\n{root}";

    private static void RequireOwnerMatches(string owner, string root)
    {
        if (!string.Equals(File.ReadAllText(owner), OwnerContent(root), StringComparison.OrdinalIgnoreCase))
            throw new IOException("受管目录标记不匹配，请核对目录来源。");
    }

    private static void WriteOwnerDraft(string path, string value)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(Encoding.UTF8.GetBytes(value));
        stream.Flush(flushToDisk: true);
    }

    private static void Append(FileStream stream, string message)
    {
        stream.Write(Encoding.UTF8.GetBytes($"{DateTimeOffset.UtcNow:O} {message}\n"));
        stream.Flush(flushToDisk: true);
    }

    private static void Move(string source, string target, bool directory)
    {
        // 移动前复核目录链；回退途中若遇到意外文件或重解析点，保留现场，不强制覆盖。
        LocalPath.RequireOrdinaryDirectoryChain(Path.GetDirectoryName(source)!);
        LocalPath.RequireOrdinaryDirectoryChain(Path.GetDirectoryName(target)!);
        if (!IsOrdinaryIfPresent(source, directory) || AttributesIfPresent(target) is not null)
            throw new IOException($"移动源缺失或目标已存在：{source} -> {target}");
        if (directory)
            Directory.Move(source, target);
        else
            File.Move(source, target);
    }

    private static bool IsFileError(Exception ex) => ex is IOException or UnauthorizedAccessException;

    private sealed record Artifact(string Name, string Staged, string Active, bool Directory);
    private sealed record MoveStep(string Name, string Source, string Target, bool Directory);
}
