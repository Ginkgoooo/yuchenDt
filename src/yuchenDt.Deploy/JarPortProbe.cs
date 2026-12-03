using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace yuchenDt.Deploy;

internal sealed record BackendPortRecommendation(int Port, string Source);
internal sealed record JarPortAdvice(IReadOnlyList<string> Candidates, BackendPortRecommendation? Recommendation, string? UncertainReason);

internal static class JarPortProbe
{
    private const int MaxConfigSize = 256 * 1024;
    private static readonly Regex ConfigName = new(@"\Aapplication(?:-[a-zA-Z0-9_.-]+)?\.(?:properties|ya?ml)\z", RegexOptions.CultureInvariant);
    private static readonly Regex ArchiveDirectory = new(@"\A(?:BOOT-INF/classes/)?(?:config/)?\z", RegexOptions.CultureInvariant);
    private static readonly Regex Assignment = new(@"\A(?<key>[a-zA-Z0-9_.-]+)\s*(?<separator>[:=])\s*(?<value>.*)\z", RegexOptions.CultureInvariant);
    private static readonly Regex ProfileName = new(@"\A[a-zA-Z0-9_-]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex PortValue = new(@"\A(?:[0-9]{1,5}|\$\{[a-zA-Z0-9_.-]+(?::[0-9]{1,5})?\})\z", RegexOptions.CultureInvariant);

    public static IReadOnlyList<string> Read(string jar) => Candidates(ReadFiles(jar));

    public static JarPortAdvice Inspect(string jar)
    {
        var configs = ReadFiles(jar);
        var candidates = Candidates(configs);
        JarPortAdvice Unknown(string reason) => new(candidates, null, reason);

        var baseFiles = configs.Where(file => file.Stem == "application").ToArray();
        var declaredProfiles = baseFiles.SelectMany(file => file.ActiveProfiles).Distinct(StringComparer.Ordinal).ToArray();
        var active = Environment.GetEnvironmentVariable("SPRING_PROFILES_ACTIVE");
        var declaredProfile = declaredProfiles.Length == 1 && !baseFiles.Any(file => file.Incomplete)
            ? Resolve(declaredProfiles[0], "SPRING_PROFILES_ACTIVE") : null;
        var selected = (active ?? declaredProfile)?.Trim();
        var profile = selected is not null && ProfileName.IsMatch(selected) ? selected : "dev";
        var profileSource = string.Equals(selected, profile, StringComparison.Ordinal) ? profile : "环境未确定，按 dev";

        // 预填依据选中环境文件声明的 server.port，不探测运行配置，也不追踪配置导入。
        var activeFiles = configs.Where(file => file.Stem == $"application-{profile}").ToArray();
        var declarations = activeFiles.SelectMany(file => file.Ports).Distinct(StringComparer.Ordinal).ToArray();
        if (activeFiles.Any(file => file.Incomplete) || declarations.Length > 1)
            return Unknown($"{profileSource}：端口声明不完整或不一致，未自动填写。");
        var value = declarations.Length == 1 ? Resolve(declarations[0], "SERVER_PORT") : null;
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || !DeploymentPorts.IsValid(port))
            return Unknown($"{profileSource}：未在对应配置中找到可用的 server.port，未自动填写。");
        var source = activeFiles.First(file => file.Ports.Contains(declarations[0])).Path;
        return new JarPortAdvice(candidates, new BackendPortRecommendation(port, $"{profileSource} → {source}"), null);
    }

    private static List<ConfigFile> ReadFiles(string jar)
    {
        LocalPath.RequireOrdinaryFile(jar);
        using var archive = ZipFile.OpenRead(jar);
        var configs = new List<ConfigFile>();
        foreach (var entry in archive.Entries)
        {
            if (!ConfigName.IsMatch(entry.Name) || !ArchiveDirectory.IsMatch(entry.FullName[..^entry.Name.Length]))
                continue;
            if (entry.Length > MaxConfigSize)
            {
                configs.Add(new ConfigFile(entry.FullName) { Incomplete = true });
                continue;
            }
            using var reader = new StreamReader(entry.Open());
            // 限制实际解压读取量，不信任归档声明的长度。
            var buffer = new char[MaxConfigSize + 1];
            var length = reader.ReadBlock(buffer, 0, buffer.Length);
            configs.Add(length <= MaxConfigSize ? Parse(entry.FullName, new string(buffer, 0, length))
                : new ConfigFile(entry.FullName) { Incomplete = true });
        }
        return configs;
    }

    private static string[] Candidates(IEnumerable<ConfigFile> files) => files.SelectMany(file => file.Ports
        .Where(value => PortValue.IsMatch(value)).Distinct().Select(value => $"{file.Path}：{value}")).ToArray();

    private static ConfigFile Parse(string path, string text)
    {
        var file = new ConfigFile(path);
        var yaml = !path.EndsWith(".properties", StringComparison.Ordinal);
        var scopes = new List<(int Indent, string Key)>();
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            var value = line.Trim();
            if (value.Length == 0 || (value.StartsWith('#') && value is not "#---") || value.StartsWith('!'))
                continue;
            if (value is "---" or "#---" or "...")
            {
                scopes.Clear();
                continue;
            }
            var indent = line.Length - line.TrimStart(' ').Length;
            if (yaml)
            {
                while (scopes.Count != 0 && scopes[^1].Indent >= indent)
                    scopes.RemoveAt(scopes.Count - 1);
                var comment = value.IndexOf(" #", StringComparison.Ordinal);
                if (comment >= 0)
                    value = value[..comment].TrimEnd();
            }
            var match = Assignment.Match(value);
            if (!match.Success || (yaml && match.Groups["separator"].Value != ":"))
                continue;
            var key = match.Groups["key"].Value;
            var literal = match.Groups["value"].Value;
            var fullKey = scopes.Count == 0 ? key : string.Join('.', scopes.Select(scope => scope.Key).Append(key));
            if (yaml && literal.Length == 0)
                scopes.Add((indent, key));
            if (yaml && literal.Length >= 2 && (literal[0] is '\'' or '"') && literal[^1] == literal[0])
                literal = literal[1..^1];
            if (fullKey == "server.port")
                file.Ports.Add(literal);
            else if (fullKey == "spring.profiles.active")
                file.ActiveProfiles.Add(literal);
        }
        return file;
    }

    private static string? Resolve(string? value, string variable)
    {
        if (value is null || !value.StartsWith("${", StringComparison.Ordinal))
            return value;
        var prefix = "${" + variable;
        if (value == prefix + "}")
            return Environment.GetEnvironmentVariable(variable);
        return value.StartsWith(prefix + ":", StringComparison.Ordinal) && value.EndsWith('}')
            ? Environment.GetEnvironmentVariable(variable) ?? value[(prefix.Length + 1)..^1]
            : null;
    }

    private sealed class ConfigFile(string path)
    {
        public string Path { get; } = path;
        public string Stem { get; } = System.IO.Path.GetFileNameWithoutExtension(path);
        public List<string> Ports { get; } = [];
        public List<string> ActiveProfiles { get; } = [];
        public bool Incomplete { get; set; }
    }
}
