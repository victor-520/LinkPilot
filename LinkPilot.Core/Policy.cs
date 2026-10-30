using System.Text.Json;

namespace LinkPilot.Core;

public sealed class Configuration
{
    public Policy Desired { get; set; } = new();
    public Policy? ExclusiveBaseline { get; set; }
    public List<string> Manual { get; set; } = [];
    public Policy? Previous { get; set; }
    public DateTimeOffset SavedAt { get; set; }
}

public sealed class Policy
{
    public string Mode { get; set; } = "custom";

    public List<string> Blocked { get; set; } = [];

    /// <summary>
    /// 全禁模式下按 EXE 路径保存的放行例外；其他模式不使用此列表
    /// </summary>
    public List<string> Allowed { get; set; } = [];

    /// <summary>
    /// 软件级意图；旧配置缺省为空，保留原有按路径规则直到用户统一整组
    /// </summary>
    public List<SoftwareRule> SoftwareRules { get; set; } = [];
    public List<string> ExclusivePaths { get; set; } = [];
    public string? Target { get; set; }

    public static string Normalize(string path) =>
        Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim().Trim('"')));

    public static bool SamePath(string a, string b) =>
        StringComparer.OrdinalIgnoreCase.Equals(Normalize(a), Normalize(b));

    public Policy Copy() => JsonSerializer.Deserialize<Policy>(JsonSerializer.Serialize(this))!;

    /// <summary>
    /// 按当前模式判断本工具的阻止意图，供规则列表和行内操作保持一致
    /// </summary>
    /// <param name="path">应用完整路径</param>
    /// <returns>当前策略是否阻止该路径</returns>
    public bool IsBlocked(string path) =>
        Mode switch
        {
            "all" => !EffectivePaths().Contains(Normalize(path)),
            "exclusive" when SoftwareRules.Count != 0 || ExclusivePaths.Count != 0 =>
                !ExclusivePaths.Any(x => SamePath(x, path)),
            "exclusive" => !SamePath(
                path,
                Target ?? throw new InvalidOperationException("独占模式缺少目标路径。")
            ),
            "custom" => EffectivePaths().Contains(Normalize(path)),
            _ => throw new InvalidOperationException("未知策略模式。"),
        };

    public Policy OnlySoftware(SoftwareGroup group) =>
        new()
        {
            Mode = "exclusive",
            Target = group.Path,
            ExclusivePaths = group.Components.Select(x => x.Path).ToList(),
            SoftwareRules = [SoftwareRule.From(group, false)],
        };

    public string Permission(SoftwareGroup group)
    {
        var blocked = group.Components.Count(x => IsBlocked(x.Path));
        return blocked == 0 ? "本工具未限制"
            : blocked == group.Components.Count ? "本工具阻止"
            : "部分允许";
    }

    public List<RulePlan> Plan()
    {
        if (
            Mode == "all"
            || Mode == "exclusive" && (SoftwareRules.Count != 0 || ExclusivePaths.Count != 0)
        )
        {
            var plans = (Mode == "all" ? EffectivePaths().ToList() : ExclusivePaths)
                .Select(Normalize)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(path => new RulePlan(path, false, true))
                .ToList();
            if (plans.Count != 0)
            {
                plans.Add(DnsPlan());
                plans.AddRange(NetworkSupportPlans());
            }
            plans.Add(new(null, false));
            return plans;
        }
        if (Mode == "exclusive")
        {
            if (string.IsNullOrWhiteSpace(Target))
                throw new InvalidOperationException("独占模式缺少目标路径。");
            return [DnsPlan(), .. NetworkSupportPlans(), new(Normalize(Target), true)];
        }
        if (Mode != "custom")
            throw new InvalidOperationException("未知策略模式。");
        return EffectivePaths()
            .Select(Normalize)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(p => new RulePlan(p, false))
            .ToList();
    }

    /// <summary>
    /// 按新扫描快照更新已保存的软件成员；暂时缺失的软件保留意图但不继续放行失效成员
    /// </summary>
    public Policy Reconcile(IEnumerable<SoftwareGroup> groups)
    {
        var next = Copy();
        var current = groups.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
        next.SoftwareRules = next
            .SoftwareRules.Select(rule =>
                current.TryGetValue(rule.Id, out var group)
                    ? SoftwareRule.From(group, rule.Blocked)
                    : new SoftwareRule
                    {
                        Id = rule.Id,
                        Name = rule.Name,
                        MainPath = rule.MainPath,
                        Roots = rule.Roots,
                        Blocked = rule.Blocked,
                    }
            )
            .ToList();
        if (next.Mode == "exclusive" && next.SoftwareRules.Count != 0)
            next.ExclusivePaths = next
                .SoftwareRules.SelectMany(x => x.Paths)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        return next;
    }

    /// <summary>
    /// 返回整组统一后的新策略，清除本组旧路径例外；不修改旧快照
    /// </summary>
    public Policy SetSoftware(SoftwareGroup group, bool blocked)
    {
        if (Mode is not ("custom" or "all"))
            throw new InvalidOperationException("请先退出独占模式。");
        var next = Copy();
        var paths = group
            .Components.Select(x => x.Path)
            .Concat(
                next.SoftwareRules.Where(x =>
                        x.Id.Equals(group.Id, StringComparison.OrdinalIgnoreCase)
                    )
                    .SelectMany(x => x.Paths)
            )
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        next.Allowed.RemoveAll(x => paths.Contains(Normalize(x)));
        next.Blocked.RemoveAll(x => paths.Contains(Normalize(x)));
        next.SoftwareRules.RemoveAll(x =>
            x.Id.Equals(group.Id, StringComparison.OrdinalIgnoreCase)
        );
        next.SoftwareRules.Add(SoftwareRule.From(group, blocked));
        return next;
    }

    /// <summary>
    /// 切换当前应用的规则并返回新快照；全禁模式保留默认阻止和其他应用例外
    /// </summary>
    /// <param name="path">待切换的 EXE 路径</param>
    /// <returns>未修改原策略的新策略</returns>
    public Policy ToggleApplication(string path)
    {
        if (Mode is not ("custom" or "all"))
            throw new InvalidOperationException("独占模式请使用退出独占或仅此应用操作。");
        var next = Copy();
        var paths = Mode == "all" ? next.Allowed : next.Blocked;
        var normalized = Normalize(path);
        if (paths.Any(x => SamePath(x, normalized)))
            paths.RemoveAll(x => SamePath(x, normalized));
        else
            paths.Add(normalized);
        return next;
    }

    /// <summary>
    /// 系统 DNS 是共享依赖，作为端口与服务身份受限的例外，不并入任何软件成员
    /// </summary>
    private static RulePlan DnsPlan() =>
        new(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "svchost.exe"
            ),
            false,
            true,
            true
        );

    private HashSet<string> EffectivePaths()
    {
        var paths = (Mode == "all" ? Allowed : Blocked)
            .Select(Normalize)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in SoftwareRules)
        foreach (var path in rule.Paths.Select(Normalize))
            if (rule.Blocked == (Mode != "all"))
                paths.Add(path);
            else
                paths.Remove(path);
        return paths;
    }

    /// <summary>
    /// 保留断线恢复所需的地址租约和系统联网检测；纯全禁不添加这些例外
    /// </summary>
    private static IEnumerable<RulePlan> NetworkSupportPlans() =>
        Enum.GetValues<NetworkSupport>()
            .Where(x => x != NetworkSupport.None)
            .Select(x => new RulePlan(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "svchost.exe"),
                false,
                true,
                Support: x
            ));
}

/// <summary>
/// 固定的系统网络依赖白名单；不接受任意服务或任意端口放行
/// </summary>
public enum NetworkSupport
{
    /// <summary>
    /// 普通应用规则，不添加系统网络服务例外
    /// </summary>
    None,
    /// <summary>
    /// DHCP 客户端通过 UDP 68/67 获取和续租 IPv4 地址
    /// </summary>
    DhcpV4,
    /// <summary>
    /// DHCP 客户端通过 UDP 546/547 获取和续租 IPv6 地址
    /// </summary>
    DhcpV6,
    /// <summary>
    /// NlaSvc 通过 HTTP 执行联网检测
    /// </summary>
    ConnectivityNla,
    /// <summary>
    /// netprofm 通过 HTTP 执行新版 Windows 的联网检测
    /// </summary>
    ConnectivityProfile,
}

/// <summary>
/// 精确路径规则；DnsOnly 限定 DNS 查询，Support 限定系统重连依赖，不放开整个宿主
/// </summary>
public sealed record RulePlan(
    string? Path,
    bool NotEqual,
    bool Permit = false,
    bool DnsOnly = false,
    NetworkSupport Support = NetworkSupport.None
);

public sealed record Reply(bool Ok, string Message, int Filters = 0, ScanResult? Scan = null);

/// <summary>
/// 经认证管道请求管理员只读扫描；目录归属由控制端重新核对本机登记
/// </summary>
public sealed record ScanRequest(List<string> Saved, List<SoftwareInstallation> Expanded);

public sealed class ConfigStore
{
    public string DirectoryPath { get; } =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LinkPilot"
        );
    public string FilePath => Path.Combine(DirectoryPath, "configuration.json");

    public Configuration Load() =>
        File.Exists(FilePath)
            ? JsonSerializer.Deserialize<Configuration>(File.ReadAllText(FilePath))
                ?? throw new InvalidDataException("配置为空。")
            : new();

    public void Log(string message)
    {
        Directory.CreateDirectory(DirectoryPath);
        File.AppendAllText(
            Path.Combine(DirectoryPath, "operations.log"),
            $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}"
        );
    }

    public void Save(Configuration config)
    {
        Directory.CreateDirectory(DirectoryPath);
        config.SavedAt = DateTimeOffset.Now;
        var temp = FilePath + ".tmp";
        File.WriteAllText(
            temp,
            JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true })
        );
        File.Move(temp, FilePath, true);
    }
}
