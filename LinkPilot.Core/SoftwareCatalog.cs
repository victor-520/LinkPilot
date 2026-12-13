namespace LinkPilot.Core;

/// <summary>
/// 安装登记或应用包确认的专属目录；身份独立于版本目录，供升级后沿用软件规则
/// </summary>
public sealed record SoftwareInstallation(
    string Id,
    string Name,
    string MainPath,
    IReadOnlyList<string> Roots
);

/// <summary>
/// 列表中的主软件及其当前已发现组件，不包含借用的共享系统宿主
/// </summary>
public sealed record SoftwareGroup(
    SoftwareInstallation Installation,
    IReadOnlyList<DiscoveredApp> Components
)
{
    #region Prop
    public string Id => Installation.Id;
    public string Name => Installation.Name;
    public string Path => Installation.MainPath;
    public bool Running => Components.Any(x => x.Running);
    #endregion
}

/// <summary>
/// 可持久化的软件意图与上次已发现成员；Paths 只是精确路径快照，Roots 不直接成为 WFP 通配规则
/// </summary>
public sealed class SoftwareRule
{
    #region Prop
    public bool Blocked { get; set; }
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string MainPath { get; set; } = "";
    public List<string> Roots { get; set; } = [];
    public List<string> Paths { get; set; } = [];
    #endregion

    #region 软件规则映射
    public static SoftwareRule From(SoftwareGroup group, bool blocked) =>
        new()
        {
            Id = group.Id,
            Name = group.Name,
            MainPath = group.Path,
            Roots = group.Installation.Roots.Order(StringComparer.OrdinalIgnoreCase).ToList(),
            Paths = group
                .Components.Select(x => x.Path)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            Blocked = blocked,
        };

    public SoftwareInstallation Installation() => new(Id, Name, MainPath, Roots);
    #endregion
}

/// <summary>
/// 只使用明确目录归属，最长目录优先；同等归属冲突退回独立程序，不按名称或父进程猜测
/// </summary>
public static class SoftwareCatalog
{
    #region 软件目录归组与安装识别
    public static bool ContainsPath(string root, string path) =>
        Policy
            .Normalize(path)
            .StartsWith(
                Policy.Normalize(root).TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase
            );

    public static List<SoftwareGroup> Group(
        IEnumerable<DiscoveredApp> apps,
        IEnumerable<SoftwareInstallation> installations
    )
    {
        var definitions = installations.ToList();
        var buckets = new Dictionary<
            string,
            (SoftwareInstallation Installation, List<DiscoveredApp> Apps)
        >(StringComparer.OrdinalIgnoreCase);
        foreach (var app in apps)
        {
            var matches = definitions
                .SelectMany(x =>
                    x.Roots.Where(SafeRoot)
                        .Where(root => ContainsPath(root, app.Path))
                        .Select(root => (Installation: x, Length: Policy.Normalize(root).Length))
                )
                .ToList();
            var longest = matches.Count == 0 ? 0 : matches.Max(x => x.Length);
            var owners = matches
                .Where(x => x.Length == longest)
                .Select(x => x.Installation)
                .DistinctBy(x => x.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var installation =
                owners.Count == 1
                    ? owners[0]
                    : new SoftwareInstallation(
                        "exe:" + Policy.Normalize(app.Path).ToUpperInvariant(),
                        app.Name,
                        app.Path,
                        []
                    );
            if (!buckets.TryGetValue(installation.Id, out var bucket))
            {
                bucket = (installation, []);
                buckets.Add(installation.Id, bucket);
            }
            bucket.Apps.Add(app);
        }
        return buckets
            .Values.Select(x => new SoftwareGroup(x.Installation, x.Apps))
            .OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// 从 WindowsApps 包路径提取稳定包身份；Codex 的专用运行目录属于同一软件，通用 node/系统目录不加入
    /// </summary>
    public static List<SoftwareInstallation> PackageInstallations(
        IEnumerable<DiscoveredApp> apps,
        string localData,
        string userProfile
    )
    {
        var packages = new Dictionary<string, SoftwareInstallation>(
            StringComparer.OrdinalIgnoreCase
        );
        foreach (var app in apps)
        {
            var path = Policy.Normalize(app.Path);
            if (
                !ContainsPath(
                    System.IO.Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                        "WindowsApps"
                    ),
                    path
                )
            )
                continue;
            const string marker = "\\WindowsApps\\";
            var index = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
                continue;
            var end = path.IndexOf('\\', index + marker.Length);
            if (end < 0)
                continue;
            var root = path[..end];
            var folder = System.IO.Path.GetFileName(root);
            var parts = folder.Split('_');
            if (
                parts.Length < 5
                || string.IsNullOrEmpty(parts[0])
                || string.IsNullOrEmpty(parts[^1])
            )
                continue;
            var id = "package:" + parts[0] + "_" + parts[^1];
            var codex = parts[0].Equals("OpenAI.Codex", StringComparison.OrdinalIgnoreCase);
            var roots = new List<string> { root };
            if (codex)
            {
                roots.Add(System.IO.Path.Combine(localData, "OpenAI", "Codex"));
                roots.Add(System.IO.Path.Combine(userProfile, ".cache", "codex-runtimes"));
            }
            var main = codex ? System.IO.Path.Combine(root, "app", "ChatGPT.exe") : path;
            if (packages.TryGetValue(id, out var previous))
                roots.AddRange(previous.Roots);
            packages[id] = new(
                id,
                codex ? "Codex" : app.Name,
                main,
                roots.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            );
        }
        return packages.Values.ToList();
    }

    public static bool SafeRoot(string root)
    {
        root = Policy.Normalize(root).TrimEnd('\\', '/');
        if (root.Length <= 3)
            return false;
        var segments = root.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (
            segments.Length >= 2
            && segments[1].Equals("Users", StringComparison.OrdinalIgnoreCase)
            && segments.Length <= 3
        )
            return false;
        var leaf = System.IO.Path.GetFileName(root);
        if (
            new[]
            {
                "Windows",
                "System32",
                "SysWOW64",
                "Program Files",
                "Program Files (x86)",
                "WindowsApps",
                "Users",
                "AppData",
                "Local",
                "Roaming",
                "Programs",
                "Apps",
                "Tools",
                "Microsoft",
                "OpenAI",
                "Common Files",
                ".cache",
                "Desktop",
                "Documents",
                "Downloads",
                "Temp",
                "ProgramData",
            }.Contains(leaf, StringComparer.OrdinalIgnoreCase)
        )
            return false;
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return !Policy.SamePath(root, windows) && !ContainsPath(windows, root);
    }

    /// <summary>
    /// 仅在服务副本身份核对成功时关联 Clash 的固定专属服务布局，拒绝同名及任意目录推断
    /// </summary>
    /// <param name="installation">本机登记的软件</param>
    /// <param name="servicePath">clash_verge_service 登记的服务路径</param>
    /// <param name="identicalBinary">安装资源与服务副本的 SHA-256 是否相同</param>
    /// <returns>包含外部服务目录的软件；证据不满足时返回原定义</returns>
    public static SoftwareInstallation WithClashService(
        SoftwareInstallation installation,
        string servicePath,
        bool identicalBinary
    )
    {
        var serviceRoot = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "clash-verge-service"
        );
        if (
            !identicalBinary
            || !System
                .IO.Path.GetFileName(installation.MainPath)
                .Equals("clash-verge.exe", StringComparison.OrdinalIgnoreCase)
            || !Policy.SamePath(
                servicePath,
                System.IO.Path.Combine(serviceRoot, "bin", "clash-verge-service.exe")
            )
        )
            return installation;
        return installation with
        {
            Roots = installation
                .Roots.Append(serviceRoot)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
        };
    }
    #endregion
}
