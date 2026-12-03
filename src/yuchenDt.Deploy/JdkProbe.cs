using System.Reflection.PortableExecutable;
using System.Security;
using Microsoft.Win32;

namespace yuchenDt.Deploy;

internal static class JdkProbe
{
    public static CheckResult Check() => Find().Result;

    public static (CheckResult Result, string? JavaExecutable) Find()
    {
        const string item = "本机 JDK 17";
        var homes = new List<string>();
        var inspected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var readIssues = 0;

        AddHome(Environment.GetEnvironmentVariable("JAVA_HOME"));
        CollectRegisteredHomes();
        CollectProgramFilesHomes();
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var bin = Path.TrimEndingDirectorySeparator(entry.Trim().Trim('"'));
            if (!string.Equals(Path.GetFileName(bin), "bin", StringComparison.OrdinalIgnoreCase))
                continue;

            AddHome(Path.GetDirectoryName(bin));
        }

        foreach (var home in homes)
        {
            try
            {
                var localHome = LocalPath.Normalize(home);
                if (!inspected.Add(localHome))
                    continue;

                var release = new FileInfo(Path.Combine(localHome, "release"));
                if (release.Length is <= 0 or > 65536)
                    continue;

                // 读取 JDK 自带的元数据和 PE 文件头，不执行 PATH 中的任何程序。
                const string versionKey = "JAVA_VERSION=";
                var versionLine = File.ReadLines(release.FullName)
                    .FirstOrDefault(line => line.StartsWith(versionKey, StringComparison.Ordinal));
                var version = versionLine is null ? null : versionLine[versionKey.Length..].Trim('"');
                if (version is null || !IsVersion17(version))
                    continue;
                var java = Path.Combine(localHome, "bin", "java.exe");
                if (!IsX64Executable(java) || !IsX64Executable(Path.Combine(localHome, "bin", "javac.exe")))
                    continue;

                return (new CheckResult(item, CheckOutcome.Passed,
                    $"找到 x64 JDK {version} 候选：{localHome}。未执行 java -version，尚未确认可运行。"), java);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // PATH 中常有与 Java 无关的 bin 目录；缺少 JDK 文件表示不是候选项。
                continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or BadImageFormatException)
            {
                readIssues++;
            }
        }

        var issues = readIssues == 0 ? "" : $" 有 {readIssues} 项无法读取或不适用。";
        return (new CheckResult(item, CheckOutcome.Failed,
            "在 JAVA_HOME、JavaSoft 注册信息、常见安装目录和 PATH 中未找到符合条件的 x64 JDK 17。" + issues +
            " 请手动准备 JDK 后重新预检；如已安装，请核对 JAVA_HOME 是否指向 JDK 根目录。"), null);

        void AddHome(string? path)
        {
            if (!string.IsNullOrWhiteSpace(path))
                homes.Add(path.Trim().Trim('"'));
        }

        void CollectRegisteredHomes()
        {
            try
            {
                using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var jdks = machine.OpenSubKey(@"SOFTWARE\JavaSoft\JDK");
                if (jdks is null)
                    return;

                foreach (var name in jdks.GetSubKeyNames().Where(IsVersion17))
                {
                    using var version = jdks.OpenSubKey(name);
                    AddHome(version?.GetValue("JavaHome") as string);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                readIssues++;
            }
        }

        void CollectProgramFilesHomes()
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (string.IsNullOrWhiteSpace(programFiles))
                return;

            foreach (var vendor in new[] { "Java", "Eclipse Adoptium", "Microsoft" })
            {
                var vendorPath = Path.Combine(programFiles, vendor);
                if (!Directory.Exists(vendorPath))
                    continue;

                try
                {
                    homes.AddRange(Directory.EnumerateDirectories(vendorPath, "jdk*"));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    readIssues++;
                }
            }
        }
    }

    private static bool IsVersion17(string version) =>
        !version.Contains("-ea", StringComparison.OrdinalIgnoreCase) &&
        (version == "17" || version.StartsWith("17.", StringComparison.Ordinal) || version.StartsWith("17+", StringComparison.Ordinal));

    private static bool IsX64Executable(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new PEReader(stream);
        var headers = reader.PEHeaders;
        return headers.PEHeader is not null && headers.CoffHeader.Machine == Machine.Amd64;
    }
}
