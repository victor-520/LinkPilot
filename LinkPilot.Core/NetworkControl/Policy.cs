using System.Text.Json;

namespace LinkPilot.Core;

/// <summary>
/// 持久化的当前联网策略、独占基线和可恢复快照
/// </summary>
public sealed record Configuration
{
    #region Prop
    /// <summary>
    /// 下次启动时恢复的期望策略
    /// </summary>
    public Policy Desired { get; set; } = new();

    /// <summary>
    /// 进入严格独占模式前保存的策略基线
    /// </summary>
    public Policy? ExclusiveBaseline { get; set; }

    /// <summary>
    /// 用户手动添加并保留的程序路径
    /// </summary>
    public List<string> Manual { get; set; } = [];

    /// <summary>
    /// 最近一次全局策略操作前的可恢复快照
    /// </summary>
    public Policy? Previous { get; set; }

    /// <summary>
    /// 上次成功切换的配方名称，旧版本未记录此项
    /// </summary>
    public string? ActiveRecipe { get; set; }

    /// <summary>
    /// 按名称保存的独立联网规则快照
    /// </summary>
    public Dictionary<string, Policy> Recipes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 最近一次写入配置的时间
    /// </summary>
    public DateTimeOffset SavedAt { get; set; }
    #endregion


    #region 规则快照
    /// <summary>
    /// 为本次编辑生成待保存的配置，连续切换独占目标时沿用原基线
    /// </summary>
    /// <param name="next">用户提交的新规则</param>
    /// <param name="baseline">编辑所依据的已生效或待恢复规则</param>
    /// <param name="global">全局操作是否需要记录操作前快照</param>
    /// <returns>带独立规则快照的候选配置</returns>
    public Configuration WithPolicy(Policy next, Policy baseline, bool global) =>
        this with
        {
            Desired = next.Copy(),
            Previous = global ? baseline.Copy() : Previous,
            ExclusiveBaseline =
                next.Mode == "exclusive" && baseline.Mode != "exclusive"
                    ? baseline.Copy()
                    : ExclusiveBaseline,
        };
    #endregion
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
/// 以精确程序路径和软件成员快照描述的联网限制策略
/// </summary>
public sealed class Policy
{
    #region Prop
    /// <summary>
    /// 策略模式：custom 为按路径自定义，all 为默认阻止，exclusive 为仅目标程序例外
    /// </summary>
    public string Mode { get; set; } = "custom";

    /// <summary>
    /// 自定义模式中需要阻止的程序路径
    /// </summary>
    public List<string> Blocked { get; set; } = [];

    /// <summary>
    /// 全禁模式下按 EXE 路径保存的放行例外；其他模式不使用此列表
    /// </summary>
    public List<string> Allowed { get; set; } = [];

    /// <summary>
    /// 软件级意图；旧配置缺省为空，保留原有按路径规则直到用户统一整组
    /// </summary>
    public List<SoftwareRule> SoftwareRules { get; set; } = [];

    /// <summary>
    /// 严格独占模式中允许联网的组件路径快照
    /// </summary>
    public List<string> ExclusivePaths { get; set; } = [];

    /// <summary>
    /// 旧版严格独占策略的目标程序路径
    /// </summary>
    public string? Target { get; set; }
    #endregion


    #region 路径比较
    /// <summary>
    /// 展开环境变量并将路径转换为完整路径形式
    /// </summary>
    /// <param name="path">待规范化的程序路径</param>
    /// <returns>规范化后的完整路径</returns>
    public static string Normalize(string path) =>
        Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim().Trim('"')));

    /// <summary>
    /// 按 Windows 路径大小写规则比较两个规范化路径
    /// </summary>
    /// <param name="a">第一个程序路径</param>
    /// <param name="b">第二个程序路径</param>
    /// <returns>规范化路径相同时返回 <see langword="true"/></returns>
    public static bool SamePath(string a, string b) =>
        StringComparer.OrdinalIgnoreCase.Equals(Normalize(a), Normalize(b));
    #endregion


    #region 规则编辑
    /// <summary>
    /// 通过 JSON 深拷贝策略，隔离后续编辑与原对象
    /// </summary>
    /// <returns>内容相同且对象相互独立的策略</returns>
    public Policy Copy() => JsonSerializer.Deserialize<Policy>(JsonSerializer.Serialize(this))!;

    /// <summary>
    /// 创建仅允许指定软件组件联网的严格独占策略
    /// </summary>
    /// <param name="group">作为独占目标的软件分组</param>
    /// <returns>新的严格独占策略</returns>
    public Policy OnlySoftware(SoftwareGroup group) =>
        new()
        {
            Mode = "exclusive",
            Target = group.Path,
            ExclusivePaths = group.Components.Select(x => x.Path).ToList(),
            SoftwareRules = [SoftwareRule.From(group, false)],
        };

    /// <summary>
    /// 按新扫描快照更新已保存的软件成员；暂时缺失的软件保留意图但不继续放行失效成员
    /// </summary>
    /// <param name="groups">当前扫描发现的软件分组</param>
    /// <returns>按新成员快照更新后的策略副本</returns>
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
    /// <param name="group">需要统一设置的软件分组</param>
    /// <param name="blocked">是否阻止该软件组联网</param>
    /// <returns>更新后的策略副本</returns>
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
    #endregion


    #region 联网权限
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

    /// <summary>
    /// 汇总软件各组件在当前策略下的联网限制状态
    /// </summary>
    /// <param name="group">待检查的软件分组</param>
    /// <returns>本工具未限制、本工具阻止或部分允许</returns>
    public string Permission(SoftwareGroup group)
    {
        var blocked = group.Components.Count(x => IsBlocked(x.Path));
        return blocked == 0 ? "本工具未限制"
            : blocked == group.Components.Count ? "本工具阻止"
            : "部分允许";
    }

    /// <summary>
    /// 判断启动时是否需要控制进程，暂时缺少组件的阻止意图也需要重新扫描
    /// </summary>
    /// <returns>是否存在需要恢复的联网限制</returns>
    public bool RequiresControl() =>
        Mode is "all" or "exclusive"
        || Blocked.Count != 0
        || SoftwareRules.Any(rule => rule.Blocked);

    /// <summary>
    /// 合并旧式路径规则和软件成员快照，得到当前模式下的有效路径集合
    /// </summary>
    /// <returns>已规范化且忽略大小写的有效路径</returns>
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
    #endregion


    #region 过滤计划
    /// <summary>
    /// 将策略转换为供 WFP 安装的精确应用过滤计划
    /// </summary>
    /// <returns>应用阻止、放行和必要系统网络例外的过滤计划</returns>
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
            else if (Mode == "all")
            {
                plans.AddRange(
                    NetworkSupportPlans()
                        .Where(x => x.Support is NetworkSupport.DhcpV4 or NetworkSupport.DhcpV6)
                );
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

    /// <summary>
    /// 生成地址租约和系统联网检测规则，纯全禁仅选用 DHCP 规则
    /// </summary>
    /// <returns>按服务身份和端口限制的系统网络例外</returns>
    private static IEnumerable<RulePlan> NetworkSupportPlans() =>
        Enum.GetValues<NetworkSupport>()
            .Where(x => x != NetworkSupport.None)
            .Select(x => new RulePlan(
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System),
                    "svchost.exe"
                ),
                false,
                true,
                Support: x
            ));
    #endregion
}

/// <summary>
/// 精确路径规则；DnsOnly 限定 DNS 查询，Support 限定系统重连依赖，不放开整个宿主
/// </summary>
/// <param name="Path">精确匹配的程序路径；空值表示不限定应用</param>
/// <param name="NotEqual">是否使用反向路径匹配</param>
/// <param name="Permit">匹配后是否允许连接</param>
/// <param name="DnsOnly">是否为受限 DNS 服务例外</param>
/// <param name="Support">所需的固定系统网络依赖类别</param>
public sealed record RulePlan(
    string? Path,
    bool NotEqual,
    bool Permit = false,
    bool DnsOnly = false,
    NetworkSupport Support = NetworkSupport.None
);

/// <summary>
/// 管理员辅助进程返回的操作状态、过滤器数量和可选扫描结果
/// </summary>
/// <param name="Ok">操作是否成功</param>
/// <param name="Message">操作结果或错误说明</param>
/// <param name="Filters">当前安装的过滤器数量</param>
/// <param name="Scan">请求扫描时返回的扫描结果</param>
public sealed record Reply(bool Ok, string Message, int Filters = 0, ScanResult? Scan = null);

/// <summary>
/// 经认证管道请求管理员只读扫描；目录归属由控制端重新核对本机登记
/// </summary>
/// <param name="Saved">已保存的精确程序路径</param>
/// <param name="Expanded">需要展开扫描的软件安装登记</param>
public sealed record ScanRequest(List<string> Saved, List<SoftwareInstallation> Expanded);

/// <summary>
/// 读取和安全保存 LinkPilot 配置，并追加本地操作日志
/// </summary>
public sealed class ConfigStore
{
    #region Prop
    /// <summary>
    /// 保存用户配置的应用数据目录
    /// </summary>
    public string DirectoryPath { get; init; } =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LinkPilot"
        );

    /// <summary>
    /// 持久化配置 JSON 文件的完整路径
    /// </summary>
    public string FilePath => Path.Combine(DirectoryPath, "configuration.json");

    /// <summary>
    /// 免安装版的操作日志路径，隔离验证可指定独立位置
    /// </summary>
    public string OperationLogPath { get; init; } =
        Path.Combine(AppContext.BaseDirectory, "operations.log");
    #endregion


    #region 配置读写
    /// <summary>
    /// 读取并验证配置；文件不存在时返回默认配置
    /// </summary>
    /// <returns>已验证的配置对象</returns>
    public Configuration Load()
    {
        string text;
        try
        {
            text = File.ReadAllText(FilePath);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new();
        }
        var config = JsonSerializer.Deserialize<Configuration>(text);
        if (config is not { Desired: not null, Manual: not null })
            throw new InvalidDataException("配置缺少联网规则或手动添加的程序列表。");
        foreach (var path in config.Manual)
            _ = Policy.Normalize(path);
        ValidatePolicy(config.Desired);
        if (config.Recipes == null)
            throw new InvalidDataException("配方列表无效。");
        var recipes = new Dictionary<string, Policy>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, policy) in config.Recipes)
        {
            if (string.IsNullOrWhiteSpace(name) || !recipes.TryAdd(name.Trim(), policy))
                throw new InvalidDataException("配方名称为空或重复。");
            ValidatePolicy(policy);
        }
        config.Recipes = recipes;
        if (config.Previous != null)
            ValidatePolicy(config.Previous);
        if (config.ExclusiveBaseline != null)
            ValidatePolicy(config.ExclusiveBaseline);
        return config;
    }

    /// <summary>
    /// 同步保存配置并等待文件替换完成
    /// </summary>
    /// <param name="config">待持久化的配置</param>
    public void Save(Configuration config) => SaveAsync(config).GetAwaiter().GetResult();

    /// <summary>
    /// 先将配置与快照写入同目录临时文件，待外部操作成功后原子替换正式配置
    /// </summary>
    /// <param name="config">待提交配置，提交成功后更新其保存时间</param>
    /// <param name="beforeCommit">替换前需要完成的操作，可用于等待系统回读规则</param>
    /// <param name="rollback">外部操作成功而文件替换失败时执行的回退，返回处理结果</param>
    /// <returns>表示配置提交或失败处理完成的任务</returns>
    public async Task SaveAsync(
        Configuration config,
        Func<Task>? beforeCommit = null,
        Func<Task<string>>? rollback = null
    )
    {
        Directory.CreateDirectory(DirectoryPath);
        var temp = Path.Combine(DirectoryPath, $"configuration.{Guid.NewGuid():N}.tmp");
        var savedAt = DateTimeOffset.Now;
        var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
                JsonSerializer.Serialize(
                    stream,
                    config with
                    {
                        SavedAt = savedAt,
                    },
                    new JsonSerializerOptions { WriteIndented = true }
                );
            if (beforeCommit != null)
                await beforeCommit();
            try
            {
                File.Move(temp, FilePath, true);
            }
            catch (Exception error) when (rollback != null && beforeCommit != null)
            {
                throw new IOException($"配置保存失败。{await rollback()} {error.Message}", error);
            }
            config.SavedAt = savedAt;
        }
        catch (Exception error)
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception cleanupError)
                when (cleanupError is IOException or UnauthorizedAccessException)
            {
                throw new IOException(
                    $"配置未提交，临时文件未清除。{temp}。{error.Message}",
                    new AggregateException(error, cleanupError)
                );
            }
            throw;
        }
    }

    /// <summary>
    /// 加载时检查当前规则及其快照，允许暂时卸载的软件保留路径
    /// </summary>
    /// <param name="policy">已反序列化的当前规则或恢复快照</param>
    private static void ValidatePolicy(Policy policy)
    {
        if (
            policy
                is not {
                    Mode: "custom" or "all" or "exclusive",
                    Blocked: not null,
                    Allowed: not null,
                    SoftwareRules: not null,
                    ExclusivePaths: not null
                }
            || policy.SoftwareRules.Any(rule =>
                rule is not { Roots: not null, Paths: not null }
                || string.IsNullOrWhiteSpace(rule.Id)
                || string.IsNullOrWhiteSpace(rule.MainPath)
            )
        )
            throw new InvalidDataException("配置中的模式或软件规则无效。");
        foreach (
            var path in policy
                .Blocked.Concat(policy.Allowed)
                .Concat(policy.ExclusivePaths)
                .Concat(
                    policy.SoftwareRules.SelectMany(rule =>
                        rule.Paths.Concat(rule.Roots).Append(rule.MainPath)
                    )
                )
        )
            _ = Policy.Normalize(path);
        if (policy.Target != null)
            _ = Policy.Normalize(policy.Target);
        if (
            policy.Mode == "exclusive"
            && policy.SoftwareRules.Count == 0
            && policy.ExclusivePaths.Count == 0
            && policy.Target == null
        )
            throw new InvalidDataException("独占配置缺少目标程序。");
    }
    #endregion


    #region 操作日志
    /// <summary>
    /// 将操作信息追加到本地日志文件
    /// </summary>
    /// <param name="message">待记录的操作信息</param>
    public void Log(string message)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(OperationLogPath)!);
        File.AppendAllText(
            OperationLogPath,
            $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}"
        );
    }
    #endregion
}
