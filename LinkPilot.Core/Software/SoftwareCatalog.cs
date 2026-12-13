namespace LinkPilot.Core;

/// <summary>
/// 安装登记或应用包确认的专属目录；身份独立于版本目录，供升级后沿用软件规则
/// </summary>
/// <param name="Id">软件安装登记的稳定标识</param>
/// <param name="Name">软件显示名称</param>
/// <param name="MainPath">主程序完整路径</param>
/// <param name="Roots">可安全用于该软件组件扫描的专属目录</param>
public sealed record SoftwareInstallation(
    string Id,
    string Name,
    string MainPath,
    IReadOnlyList<string> Roots
);

/// <summary>
/// 列表中的主软件及其当前已发现组件，不包含借用的共享系统宿主
/// </summary>
/// <param name="Installation">软件稳定身份和安装目录登记</param>
/// <param name="Components">当前确认归属到该软件的程序</param>
public sealed record SoftwareGroup(
    SoftwareInstallation Installation,
    IReadOnlyList<DiscoveredApp> Components
)
{
    #region Prop
    /// <summary>
    /// 软件安装登记使用的稳定标识
    /// </summary>
    public string Id => Installation.Id;

    /// <summary>
    /// 软件显示名称
    /// </summary>
    public string Name => Installation.Name;

    /// <summary>
    /// 软件主程序路径
    /// </summary>
    public string Path => Installation.MainPath;

    /// <summary>
    /// 任一已确认组件当前是否正在运行
    /// </summary>
    public bool Running => Components.Any(x => x.Running);
    #endregion
}

/// <summary>
/// 可持久化的软件意图与上次已发现成员；Paths 只是精确路径快照，Roots 不直接成为 WFP 通配规则
/// </summary>
public sealed class SoftwareRule
{
    #region Prop
    /// <summary>
    /// 是否阻止该软件当前及后续发现的组件联网
    /// </summary>
    public bool Blocked { get; set; }

    /// <summary>
    /// 软件安装登记的稳定标识
    /// </summary>
    public string Id { get; set; } = "";

    /// <summary>
    /// 软件显示名称快照
    /// </summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// 软件主程序路径快照
    /// </summary>
    public string MainPath { get; set; } = "";

    /// <summary>
    /// 用于后续重新发现组件的专属目录登记
    /// </summary>
    public List<string> Roots { get; set; } = [];

    /// <summary>
    /// 上次确认归属到该软件的精确组件路径
    /// </summary>
    public List<string> Paths { get; set; } = [];
    #endregion

    #region 软件规则映射
    /// <summary>
    /// 从当前软件分组生成可保存的软件规则快照
    /// </summary>
    /// <param name="group">软件及其当前已确认组件</param>
    /// <param name="blocked">是否阻止该软件联网</param>
    /// <returns>包含目录登记和精确组件路径的规则</returns>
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

    /// <summary>
    /// 将持久化规则中的软件身份和目录还原为扫描登记
    /// </summary>
    /// <returns>可供目录扫描使用的软件安装登记</returns>
    public SoftwareInstallation Installation() => new(Id, Name, MainPath, Roots);
    #endregion
}

/// <summary>
/// 只使用明确目录归属，最长目录优先；同等归属冲突退回独立程序，不按名称或父进程猜测
/// </summary>
public static class SoftwareCatalog
{
    #region 软件目录归组与安装识别
    /// <summary>
    /// 判断程序路径是否位于指定目录之下，不把目录本身当作程序
    /// </summary>
    /// <param name="root">已登记的目录</param>
    /// <param name="path">待归属的程序路径</param>
    /// <returns>程序位于目录后代路径时返回 <see langword="true"/></returns>
    public static bool ContainsPath(string root, string path) =>
        Policy
            .Normalize(path)
            .StartsWith(
                Policy.Normalize(root).TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase
            );

    /// <summary>
    /// 按最长专属目录将程序归入软件；同长度存在身份冲突时保留为独立程序
    /// </summary>
    /// <param name="apps">本次扫描发现的程序</param>
    /// <param name="installations">用于判定归属的软件安装登记</param>
    /// <returns>每个软件各自拥有的组件分组</returns>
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

    /// <summary>
    /// 检查目录登记是否可安全用于定向扫描和路径归属
    /// </summary>
    /// <param name="root">待检查的目录路径</param>
    /// <returns>非系统共享目录且满足扫描约束时返回 <see langword="true"/></returns>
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
