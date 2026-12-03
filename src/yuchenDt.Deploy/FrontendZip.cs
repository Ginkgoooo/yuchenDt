using System.IO.Compression;

namespace yuchenDt.Deploy;

internal static class FrontendZip
{
    private static readonly char[] InvalidNameCharacters = Path.GetInvalidFileNameChars();
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$"
    };
    private static readonly uint[] CrcTable = CreateCrcTable();

    public static (int EntryCount, long UnpackedBytes) Inspect(string zipPath)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var plan = ReadPlan(archive);
        return (plan.Entries.Count, plan.UnpackedBytes);
    }

    // 调用方须确保部署目录及暂存区可信、不可由其他低权限用户写入。
    // 只有所有条目校验成功后才返回候选 dist；失败现场留在本次独立目录，不接触正式文件。
    public static string ExtractToStaging(string zipPath, string deploymentRoot)
    {
        using var archive = ZipFile.OpenRead(LocalPath.Normalize(zipPath));
        var plan = ReadPlan(archive);
        var root = LocalPath.Normalize(deploymentRoot);
        LocalPath.RequireOrdinaryDirectoryChain(root);

        if (new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace < plan.UnpackedBytes)
            throw new IOException("暂存盘的可用空间不足，无法解压前端 ZIP。");

        var stagingRoot = DeploymentLayout.StagingRoot(root);
        // 逐级创建并检查，避免先沿已有的重解析点创建下级目录。
        LocalPath.CreateOrdinaryDirectory(Path.GetDirectoryName(stagingRoot)!);
        LocalPath.CreateOrdinaryDirectory(stagingRoot);
        var attempt = Path.Combine(stagingRoot, Guid.NewGuid().ToString("N"));
        if (File.Exists(attempt) || Directory.Exists(attempt))
            throw new IOException("本次暂存目录已存在，拒绝复用。");

        var dist = Path.Combine(LocalPath.CreateOrdinaryDirectory(attempt), "dist");
        LocalPath.CreateOrdinaryDirectory(dist);
        var prefix = dist + Path.DirectorySeparatorChar;
        var buffer = new byte[64 * 1024];

        foreach (var entry in plan.Entries)
        {
            var target = Path.GetFullPath(entry.RelativePath, dist);
            if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("ZIP 条目目标不在本次暂存目录内。");

            var segments = entry.RelativePath.Split(Path.DirectorySeparatorChar);
            var current = dist;
            var directoryCount = entry.IsDirectory ? segments.Length : segments.Length - 1;
            for (var i = 0; i < directoryCount; i++)
                current = LocalPath.CreateOrdinaryDirectory(Path.Combine(current, segments[i]));

            if (!entry.IsDirectory)
            {
                try
                {
                    ExtractFile(entry.Source, target, buffer);
                }
                catch (InvalidDataException ex)
                {
                    throw new InvalidDataException($"ZIP 条目 {entry.RelativePath} 无法校验：{ex.Message} 暂存现场：{attempt}", ex);
                }
            }
        }

        return dist;
    }

    private static ArchivePlan ReadPlan(ZipArchive archive)
    {
        var entries = new List<PlannedEntry>();
        var explicitPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasRootIndex = false;
        var hasNestedIndex = false;
        long bytes = 0;

        foreach (var entry in archive.Entries)
        {
            var attributes = entry.ExternalAttributes;
            var unixType = (attributes >> 16) & 0xF000;
            if ((attributes & (int)(FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                unixType is not (0 or 0x4000 or 0x8000))
                throw new InvalidDataException("ZIP 含链接或其他非普通文件条目。");

            var name = entry.FullName.Replace('\\', '/');
            var trailingSlash = name.EndsWith('/');
            var isDirectory = trailingSlash || unixType == 0x4000 || (attributes & (int)FileAttributes.Directory) != 0;
            if (isDirectory && (unixType == 0x8000 || entry.Length != 0))
                throw new InvalidDataException("ZIP 中存在目录类型或长度不一致的条目。");

            var parts = (trailingSlash ? name[..^1] : name).Split('/');
            if (parts.Any(IsInvalidSegment))
                throw new InvalidDataException("ZIP 含绝对路径、越界路径或不合法的 Windows 文件名。");

            var path = string.Join(Path.DirectorySeparatorChar, parts);
            if (!explicitPaths.Add(path))
                throw new InvalidDataException($"ZIP 中存在重复条目：{path}");

            var directoryCount = isDirectory ? parts.Length : parts.Length - 1;
            var parent = "";
            for (var i = 0; i < directoryCount; i++)
            {
                parent = i == 0 ? parts[i] : Path.Combine(parent, parts[i]);
                if (files.Contains(parent) ||
                    (directories.TryGetValue(parent, out var spelling) && !string.Equals(parent, spelling, StringComparison.Ordinal)))
                    throw new InvalidDataException($"ZIP 中存在文件与目录冲突或目录大小写冲突：{parent}");

                directories.TryAdd(parent, parent);
            }

            if (!isDirectory)
            {
                if (directories.ContainsKey(path))
                    throw new InvalidDataException($"ZIP 中存在文件与目录冲突：{path}");
                files.Add(path);

                if (entry.Length < 0 || entry.Length > long.MaxValue - bytes)
                    throw new InvalidDataException("ZIP 的解压后长度无效或超出范围。");
                bytes += entry.Length;

                if (string.Equals(parts[^1], "index.html", StringComparison.Ordinal))
                {
                    if (parts.Length == 1)
                    {
                        if (entry.Length == 0)
                            throw new InvalidDataException("ZIP 根目录中的 index.html 为空。");
                        hasRootIndex = true;
                    }
                    else
                    {
                        hasNestedIndex = true;
                    }
                }
            }

            entries.Add(new PlannedEntry(entry, path, isDirectory));
        }

        if (!hasRootIndex)
            throw new InvalidDataException(hasNestedIndex
                ? "index.html 位于子目录，可能多套了一层 dist。请直接打包前端产物目录内的文件。"
                : "ZIP 根目录缺少 index.html。");

        return new ArchivePlan(entries, bytes);
    }

    private static bool IsInvalidSegment(string segment)
    {
        if (segment.Length == 0 || segment.EndsWith('.') || segment.EndsWith(' ') || segment.IndexOfAny(InvalidNameCharacters) >= 0)
            return true;

        // Windows 保留设备名即使带扩展名也不能作为解包目标。
        var dot = segment.IndexOf('.');
        var stem = (dot >= 0 ? segment[..dot] : segment).TrimEnd(' ');
        return ReservedNames.Contains(stem) || (stem.Length == 4 &&
            (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
            "123456789¹²³".Contains(stem[3]));
    }

    private static void ExtractFile(ZipArchiveEntry entry, string path, byte[] buffer)
    {
        using var input = entry.Open();
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        long remaining = entry.Length;
        uint crc = uint.MaxValue;
        int count;
        while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (count > remaining)
                throw new InvalidDataException("ZIP 文件解压后的长度超过条目声明值。");

            remaining -= count;
            for (var i = 0; i < count; i++)
                crc = (crc >> 8) ^ CrcTable[(int)((crc ^ buffer[i]) & 0xff)];
            output.Write(buffer, 0, count);
        }

        if (remaining != 0 || ~crc != entry.Crc32)
            throw new InvalidDataException("ZIP 文件的解压长度或 CRC 校验值不匹配。");
    }

    private static uint[] CreateCrcTable()
    {
        // ZIP 使用 IEEE CRC-32；边解压边校验，避免整份文件留在内存中。
        var table = new uint[256];
        for (var i = 0; i < table.Length; i++)
        {
            var value = (uint)i;
            for (var bit = 0; bit < 8; bit++)
                value = (value >> 1) ^ ((value & 1) != 0 ? 0xEDB88320u : 0u);
            table[i] = value;
        }
        return table;
    }

    private sealed record PlannedEntry(ZipArchiveEntry Source, string RelativePath, bool IsDirectory);
    private sealed record ArchivePlan(List<PlannedEntry> Entries, long UnpackedBytes);
}
