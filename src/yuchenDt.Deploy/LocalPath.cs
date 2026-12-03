namespace yuchenDt.Deploy;

internal static class LocalPath
{
    public static string Normalize(string input)
    {
        if (!Path.IsPathFullyQualified(input) || input.Length < 3 || !char.IsAsciiLetter(input[0]) || input[1] != ':')
            throw new ArgumentException("请输入包含盘符的本机绝对路径。");

        var path = Path.GetFullPath(input);
        var driveType = new DriveInfo(Path.GetPathRoot(path)!).DriveType;
        if (driveType == DriveType.Network)
            throw new ArgumentException("不接受网络映射盘，请使用本机磁盘。");
        if (driveType == DriveType.NoRootDirectory)
            throw new ArgumentException("所选盘符不存在或未就绪。");

        return path;
    }

    public static void RequireOrdinaryDirectoryChain(string path)
    {
        var chain = new Stack<DirectoryInfo>();
        for (DirectoryInfo? directory = new(path); directory is not null; directory = directory.Parent)
            chain.Push(directory);

        // 从盘符开始检查，遇到重解析点即停止，不继续访问后代路径。
        while (chain.TryPop(out var segment))
        {
            var attributes = File.GetAttributes(segment.FullName);
            if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"路径不是普通目录：{segment.FullName}");
        }
    }

    public static void RequireOrdinaryFile(string path)
    {
        RequireOrdinaryDirectoryChain(Path.GetDirectoryName(path)!);
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new IOException($"路径不是普通文件：{path}");
    }

    public static string CreateOrdinaryDirectory(string path)
    {
        var directory = Directory.CreateDirectory(path);
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"不能沿重解析点写入：{path}");
        return directory.FullName;
    }
}
