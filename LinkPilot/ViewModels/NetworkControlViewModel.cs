using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using LinkPilot.Core;
using Microsoft.Win32;

namespace LinkPilot;

/// <summary>
/// 管理软件发现、联网规则和管理员控制会话
/// </summary>
public sealed class NetworkControlViewModel : Observable, IDisposable
{
    #region Field
    /// <summary>
    /// 首次启动时提供的内置配方
    /// </summary>
    private const string DefaultRecipe = "默认";

    internal event Action? AppsRebuilt;

    /// <summary>
    /// 定时刷新软件列表和应用控制策略
    /// </summary>
    private readonly DispatcherTimer timer;

    /// <summary>
    /// 是否正在执行相互排斥的网络控制操作
    /// </summary>
    private bool busy;

    /// <summary>
    /// 视图模型是否已释放
    /// </summary>
    private bool disposed;

    /// <summary>
    /// 最近一次完整软件扫描完成时间
    /// </summary>
    private DateTimeOffset lastScan;

    /// <summary>
    /// 当前后台定期检查任务
    /// </summary>
    private Task? periodicCheck;

    /// <summary>
    /// 管理配置文件和操作日志
    /// </summary>
    private readonly ConfigStore store = new();

    /// <summary>
    /// 当前控制会话中已经应用的策略
    /// </summary>
    private Policy? active;

    /// <summary>
    /// 是否正在提交网络策略
    /// </summary>
    private bool applying;

    /// <summary>
    /// 与管理员辅助进程通信的控制通道
    /// </summary>
    private readonly ControlChannel control = new();

    /// <summary>
    /// 当前加载的持久化配置和快照
    /// </summary>
    private Configuration configuration = new();

    /// <summary>
    /// 最近一次控制或策略操作的错误详情
    /// </summary>
    private string? controlError;

    /// <summary>
    /// 最近一次软件扫描发现的分组
    /// </summary>
    private List<SoftwareGroup> discovered = [];

    /// <summary>
    /// 最近一次软件扫描是否失败
    /// </summary>
    private bool scanFailed;

    /// <summary>
    /// 当前是否正在扫描软件和进程
    /// </summary>
    private bool scanning;

    /// <summary>
    /// 当前搜索词、列表筛选和状态
    /// </summary>
    private string search = "",
        filter = "全部软件",
        status = "正在扫描…";

    /// <summary>
    /// 配置是否成功读取且允许修改
    /// </summary>
    private bool configurationHealthy = true;
    #endregion

    #region Prop
    /// <summary>
    /// 可选择的已保存配方名称
    /// </summary>
    public ObservableCollection<string> RecipeNames { get; } = [];

    /// <summary>
    /// 当前成功载入的配方，选择其他名称时立即应用对应快照
    /// </summary>
    public string SelectedRecipe
    {
        get => configuration.ActiveRecipe ?? DefaultRecipe;
        set
        {
            if (
                value != null
                && value != SelectedRecipe
                && configuration.Recipes.ContainsKey(value)
            )
                _ = SwitchRecipeAsync(value);
        }
    }

    /// <summary>
    /// 控制操作期间禁止并发切换配方
    /// </summary>
    public bool CanSelectRecipe => !busy && !disposed && configurationHealthy;

    /// <summary>
    /// 创建全部允许的配方并切换到该配方
    /// </summary>
    public ICommand CreateRecipe { get; }

    /// <summary>
    /// 删除当前配方并切回默认配方
    /// </summary>
    public ICommand DeleteRecipe { get; }

    /// <summary>
    /// 将当前编辑的联网规则保存到所选配方
    /// </summary>
    public ICommand ApplyRecipe { get; }

    internal string RuleDetails =>
        $"当前生效模式：{Mode}\n已保存模式：{configuration.Desired.Mode}\n已保存软件规则：{configuration.Desired.SoftwareRules.Count}\n旧版按路径阻止：{configuration.Desired.Blocked.Count}\n旧版按路径放行：{configuration.Desired.Allowed.Count}\n\n快照：{(configuration.Previous == null ? "无" : "可恢复")}\n配置：{store.FilePath}\n日志：{OperationLogPath}\n\n软件规则在后续扫描中自动更新已确认归属的组件；更新成功前仍使用上一次已生效成员。旧规则部分允许时，点击允许或禁止可统一整组。\n退出程序会释放动态规则。下次启动完成管理员授权后，LinkPilot 会自动恢复已保存的配置。恢复失败时可点击“应用已保存配置”重试。";

    public TrafficViewModel Traffic { get; }

    internal string ConfigurationDirectory => store.DirectoryPath;

    /// <summary>
    /// 添加手动程序路径的命令
    /// </summary>
    public ICommand Add { get; }

    /// <summary>
    /// 允许所有已发现软件联网的命令
    /// </summary>
    public ICommand AllowAll { get; }

    /// <summary>
    /// 重新应用已保存策略的命令
    /// </summary>
    public ICommand ApplySaved { get; }

    /// <summary>
    /// 按筛选条件呈现的软件列表视图
    /// </summary>
    public ICollectionView AppsView { get; }

    /// <summary>
    /// 阻止所有已发现软件联网的命令
    /// </summary>
    public ICommand BlockAll { get; }

    /// <summary>
    /// 当前配置文件的完整路径
    /// </summary>
    public string ConfigurationPath => store.FilePath;

    /// <summary>
    /// 网络控制区域的状态标题
    /// </summary>
    public string ControlHeading =>
        !configurationHealthy ? "配置读取失败，已禁用写操作"
        : applying ? "正在应用配置…"
        : controlError != null ? "网络操作未完成"
        : AppliedPolicy != null ? "当前模式 · " + Mode
        : RequiresControl ? "已保存配置尚未应用"
        : HasSavedPolicy ? "已读取上次配置 · 本工具未限制联网"
        : "控制会话未启用";

    /// <summary>
    /// 网络控制区域的当前说明或操作等待提示
    /// </summary>
    public string ControlHint =>
        applying
            ? "等待管理员授权及规则核对完成"
            : controlError
                ?? (
                    AppliedPolicy != null ? "规则已由本工具核对，退出程序时释放限制"
                    : RequiresControl ? "授权后会一并应用已保存的联网规则"
                    : HasSavedPolicy ? "当前配置允许所有软件联网，无需管理员授权"
                    : "调整联网权限后会自动保存，重新打开 LinkPilot 时恢复"
                );

    /// <summary>
    /// 当前软件列表中的软件数量文本
    /// </summary>
    public string Count => $"{Apps.Count} 款软件";

    /// <summary>
    /// 将当前策略切换为严格独占模式的命令
    /// </summary>
    public ICommand Exclusive { get; }

    /// <summary>
    /// 退出严格独占模式并恢复基线的命令
    /// </summary>
    public ICommand ExitExclusive { get; }

    /// <summary>
    /// 获取或设置软件列表筛选类别
    /// </summary>
    public string Filter
    {
        get => filter;
        set
        {
            filter = value;
            Notify();
            AppsView.Refresh();
        }
    }

    /// <summary>
    /// 最近一次网络控制操作是否产生错误
    /// </summary>
    public bool HasControlError => controlError != null;

    /// <summary>
    /// 当前是否存在已保存的非默认策略或可恢复快照
    /// </summary>
    public bool HasSavedPolicy =>
        configuration.SavedAt != default
        || RequiresControl
        || configuration.Desired.Allowed.Count != 0
        || configuration.Desired.SoftwareRules.Count != 0
        || configuration.Previous != null;

    /// <summary>
    /// 当前可编辑策略是否处于严格独占模式
    /// </summary>
    public bool IsExclusive => EditablePolicy.Mode == "exclusive";

    /// <summary>
    /// 当前已应用或已保存策略的面向界面模式名称
    /// </summary>
    public string Mode =>
        AppliedPolicy is not { } policy
            ? HasSavedPolicy && !RequiresControl
                ? "本工具未限制联网"
                : "未启用"
            : policy.Mode switch
            {
                "exclusive" => "严格独占",
                "all" => policy.Allowed.Count == 0
                && !policy.SoftwareRules.Any(x => !x.Blocked && x.Paths.Count != 0)
                    ? "全部阻止"
                    : $"全部阻止 · {Apps.Count(x => !x.IsRestricted)} 款软件未限制",
                _ => "自定义规则",
            };

    /// <summary>
    /// 软件列表为空时显示的说明或操作建议
    /// </summary>
    public string NetworkEmptyDetail =>
        scanFailed ? Status
        : scanning ? "正在读取已登记软件和进程，请稍候。"
        : Search.Length != 0 || Filter != "全部软件" ? "尝试清空搜索，或切换至全部软件。"
        : "可以刷新列表，或手动添加 EXE。";

    /// <summary>
    /// 软件列表为空时显示的状态标题
    /// </summary>
    public string NetworkEmptyHeading =>
        scanning ? "正在扫描软件…"
        : scanFailed ? "软件扫描失败"
        : Search.Length != 0 || Filter != "全部软件" ? "没有匹配的软件"
        : "尚未发现软件";

    /// <summary>
    /// 当前筛选条件下是否存在可见软件行
    /// </summary>
    public bool NetworkHasVisibleRows => !AppsView.IsEmpty;

    /// <summary>
    /// 操作日志文件的完整路径
    /// </summary>
    public string OperationLogPath => store.OperationLogPath;

    /// <summary>
    /// 刷新软件扫描结果的命令
    /// </summary>
    public ICommand Refresh { get; }

    /// <summary>
    /// 恢复上次保存快照的命令
    /// </summary>
    public ICommand Restore { get; }

    /// <summary>
    /// 最近一次扫描发现的运行中软件数量文本
    /// </summary>
    public string RunningCount => $"{discovered.Count(x => x.Running)} 款运行中";

    /// <summary>
    /// 最近一次扫描发现的运行中软件数量
    /// </summary>
    public int RunningSoftwareCount => discovered.Count(x => x.Running);

    /// <summary>
    /// 已保存策略的面向界面模式名称
    /// </summary>
    public string SavedMode =>
        configuration.Desired.Mode switch
        {
            "exclusive" => "严格独占",
            "all" => "全部阻止及例外",
            _ => "自定义规则",
        };

    /// <summary>
    /// 已保存的软件级规则数量
    /// </summary>
    public int SavedRuleCount => configuration.Desired.SoftwareRules.Count;

    /// <summary>
    /// 获取或设置软件名称或路径搜索词
    /// </summary>
    public string Search
    {
        get => search;
        set
        {
            search = value;
            Notify();
            AppsView.Refresh();
        }
    }

    /// <summary>
    /// 当前选中的软件行
    /// </summary>
    public AppRow? Selected { get; set; }

    /// <summary>
    /// 当前管理员控制通道是否已连接
    /// </summary>
    public bool SessionConnected => control.Connected;

    /// <summary>
    /// 当前管理员控制会话的状态文本
    /// </summary>
    public string SessionState =>
        !control.Connected ? "控制会话未启用"
        : AppliedPolicy == null ? "会话已连接，配置待应用"
        : "控制会话已连接";

    /// <summary>
    /// 设置软件列表筛选类别的命令
    /// </summary>
    public ICommand SetFilter { get; }

    /// <summary>
    /// 查看所选软件组件路径的命令
    /// </summary>
    public ICommand ShowPaths { get; }

    /// <summary>
    /// 是否存在可恢复配置快照的状态文本
    /// </summary>
    public string SnapshotState =>
        configuration.Previous == null ? "暂无可恢复快照" : "可恢复上次配置";

    /// <summary>
    /// 当前软件列表中的软件数量
    /// </summary>
    public int SoftwareCount => Apps.Count;

    /// <summary>
    /// 软件级流量监测视图模型
    /// </summary>
    public SoftwareTrafficViewModel SoftwareTraffic { get; }

    /// <summary>
    /// 主窗口状态栏显示的最近操作结果
    /// </summary>
    public string Status
    {
        get => status;
        internal set
        {
            status = value;
            Notify();
        }
    }

    /// <summary>
    /// 切换所选软件联网限制状态的命令
    /// </summary>
    public ICommand Toggle { get; }

    /// <summary>
    /// 当前软件扫描结果和控制权限列表
    /// </summary>
    public ObservableCollection<AppRow> Apps { get; } = [];

    /// <summary>
    /// 仅在管理员控制通道连接时返回已确认应用的策略
    /// </summary>
    private Policy? AppliedPolicy => control.Connected ? active : null;

    /// <summary>
    /// 恢复尚未成功时，单项编辑和快照以磁盘上的方案为起点
    /// </summary>
    private Policy EditablePolicy => AppliedPolicy ?? configuration.Desired;

    /// <summary>
    /// 当前保存策略是否需要管理员控制会话
    /// </summary>
    private bool RequiresControl => configuration.Desired.RequiresControl();
    #endregion


    #region Ctor
    /// <summary>
    /// 使用指定数据目录初始化视图模型，供隔离的 UI 验收场景使用
    /// </summary>
    /// <param name="isolatedRoot">隔离配置和日志的根目录，空值表示使用正式运行路径</param>
    internal NetworkControlViewModel(string? isolatedRoot, TrafficViewModel traffic)
    {
        Traffic = traffic;
        if (isolatedRoot != null)
            store = new ConfigStore
            {
                DirectoryPath = isolatedRoot,
                OperationLogPath = System.IO.Path.Combine(isolatedRoot, "operations.log"),
            };
        SoftwareTraffic = new(() => discovered);
        SoftwareTraffic.Updated += UpdateAppTraffic;
        AppsView = CollectionViewSource.GetDefaultView(Apps);
        AppsView.Filter = o =>
            o is AppRow row
            && (
                row.Name.Contains(Search, StringComparison.CurrentCultureIgnoreCase)
                || row.Components.Any(x =>
                    x.Path.Contains(Search, StringComparison.OrdinalIgnoreCase)
                    || x.Name.Contains(Search, StringComparison.CurrentCultureIgnoreCase)
                )
            )
            && (
                Filter == "全部软件"
                || Filter == "正在运行" && row.Running.Contains("正在")
                || Filter == "已阻止" && row.IsRestricted
                || Filter == "未限制" && !row.IsRestricted
            );
        AppsView.CollectionChanged += (_, _) => NotifyNetworkEmptyState();
        try
        {
            configuration = store.Load();
            InitializeRecipes();
        }
        catch (Exception e)
        {
            configurationHealthy = false;
            controlError = "配置读取失败，已禁用写操作并保留原文件。" + e.Message;
            Status = controlError;
            MessageBox.Show(Status);
        }
        Refresh = new ActionCommand(async _ => await RefreshAsync(), () => !busy);
        Add = new ActionCommand(
            async _ =>
            {
                try
                {
                    var dialog = new OpenFileDialog
                    {
                        Filter = "可执行程序|*.exe",
                        CheckFileExists = true,
                    };
                    if (dialog.ShowDialog() == true)
                    {
                        await AddManualAsync(dialog.FileName);
                    }
                }
                catch (Exception e)
                {
                    Status = "添加失败：" + e.Message;
                    MessageBox.Show(Status);
                }
            },
            () => !busy && configurationHealthy
        );
        CreateRecipe = new ActionCommand(
            async _ => await CreateRecipeAsync(),
            () => CanSelectRecipe
        );
        DeleteRecipe = new ActionCommand(
            async _ => await DeleteRecipeAsync(),
            () => CanSelectRecipe && SelectedRecipe != DefaultRecipe
        );
        ApplyRecipe = new ActionCommand(_ => SaveRecipe(), () => CanSelectRecipe);
        AllowAll = new ActionCommand(
            async _ => await ApplyAsync(new(), true),
            () => !busy && configurationHealthy
        );
        BlockAll = new ActionCommand(
            async _ => await ApplyAsync(new() { Mode = "all" }, true),
            () => !busy && configurationHealthy
        );
        Restore = new ActionCommand(
            async _ =>
            {
                if (configuration.Previous is { } previous)
                    await ApplyAsync(previous.Copy(), true);
            },
            () => !busy && configuration.Previous != null
        );
        ExitExclusive = new ActionCommand(
            async _ => await ApplyAsync(configuration.ExclusiveBaseline?.Copy() ?? new(), true),
            () => !busy && IsExclusive
        );
        ApplySaved = new ActionCommand(
            async _ => await ApplyAsync(next: null, global: false),
            () =>
                !busy
                && configurationHealthy
                && (RequiresControl || AppliedPolicy != null)
                && (AppliedPolicy == null || HasControlError)
        );
        Toggle = new ActionCommand(
            async p =>
            {
                if (p is AppRow row)
                {
                    var baseline = EditablePolicy;
                    var next = baseline.SetSoftware(
                        row.Group,
                        baseline.Permission(row.Group) == "本工具未限制"
                    );
                    await ApplyAsync(next, false);
                }
            },
            () => !busy && configurationHealthy && !IsExclusive
        );
        Exclusive = new ActionCommand(
            async p =>
            {
                if (p is AppRow row)
                    await ApplyAsync(EditablePolicy.OnlySoftware(row.Group), true);
            },
            () => !busy && configurationHealthy
        );
        SetFilter = new ActionCommand(p => Filter = p?.ToString() ?? "全部软件");
        ShowPaths = new ActionCommand(p =>
        {
            if (p is AppRow row)
                MessageBox.Show(
                    string.Join("\n\n", row.Components.Select(x => x.Name + "\n" + x.Path)),
                    row.Name + " · 组件路径",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information
                );
        });
        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += (_, _) =>
        {
            if (!busy)
                periodicCheck = CheckAsync();
        };
    }
    #endregion


    #region Override IDisposable
    /// <summary>
    /// 停止定时任务并释放软件流量和管理员控制资源
    /// </summary>
    public void Dispose()
    {
        disposed = true;
        timer.Stop();
        SoftwareTraffic.Updated -= UpdateAppTraffic;
        SoftwareTraffic.Dispose();
        control.Dispose();
    }
    #endregion


    #region 启动与软件发现
    internal void StartPeriodicChecks() => timer.Start();

    /// <summary>
    /// 普通启动优先恢复规则，复用恢复期间的组件扫描结果
    /// </summary>
    /// <returns>表示启动恢复和首次软件发现完成的任务</returns>
    public async Task InitializeAsync()
    {
        if (configurationHealthy && RequiresControl)
            await ApplyAsync(next: null, global: false, automaticRestore: true);
        if (!disposed && lastScan == default)
            await RefreshAsync();
    }

    /// <summary>
    /// 按规范化路径去重并刷新手动添加程序的发现结果
    /// </summary>
    /// <param name="path">待添加的 EXE 路径</param>
    internal async Task AddManualAsync(string path)
    {
        await (periodicCheck ?? Task.CompletedTask);
        if (disposed || busy || !configurationHealthy)
            return;
        var normalized = Policy.Normalize(path);
        if (!configuration.Manual.Any(x => Policy.SamePath(x, normalized)))
        {
            var updated = configuration with { Manual = [.. configuration.Manual, normalized] };
            store.Save(updated);
            configuration = updated;
        }
        await RefreshAsync();
    }

    /// <summary>
    /// 扫描软件及运行进程，并按当前策略更新显示和控制规则
    /// </summary>
    /// <returns>表示扫描和必要策略同步完成的任务</returns>
    public async Task RefreshAsync()
    {
        if (busy || disposed)
            return;
        busy = true;
        Notify(nameof(CanSelectRecipe));
        scanning = true;
        scanFailed = false;
        NotifyNetworkEmptyState();
        CommandManager.InvalidateRequerySuggested();
        try
        {
            var result = await ScanAsync();
            Rebuild();
            if (result.Incomplete.Count != 0)
                Status = "部分软件组件无法完整读取，保留原规则，请检查目录权限。";
            else if (AppliedPolicy is { SoftwareRules.Count: > 0 })
                await SynchronizeAsync();
            else
                Status =
                    $"已发现 {Apps.Count} 款软件、{result.Apps.Count} 个程序；{result.Skipped} 个来源不可读取或无效。";
        }
        catch (Exception e)
        {
            scanFailed = true;
            Status = "扫描失败：" + e.Message;
        }
        finally
        {
            scanning = false;
            NotifyNetworkEmptyState();
            busy = false;
            Notify(nameof(CanSelectRecipe));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>
    /// 后台发现软件与组件；附加安装信息用于首次整组操作，读取期间不改变实际网络规则
    /// </summary>
    /// <param name="additional">需要扫描专属组件目录的附加软件登记</param>
    /// <param name="startControl">是否允许为管理员扫描建立控制会话</param>
    /// <returns>软件及其组件的发现结果</returns>
    private async Task<ScanResult> ScanAsync(
        IEnumerable<SoftwareInstallation>? additional = null,
        bool startControl = false
    )
    {
        Policy[] policies = AppliedPolicy is { } current
            ? [configuration.Desired, current]
            : [configuration.Desired];
        var definitions = policies
            .SelectMany(x => x.SoftwareRules)
            .Select(x => x.Installation())
            .Concat(additional ?? [])
            .GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Last())
            .ToList();
        var saved = configuration
            .Manual.Concat(
                policies.SelectMany(x =>
                    x.Blocked.Concat(x.Allowed)
                        .Concat(x.ExclusivePaths)
                        .Concat(x.SoftwareRules.SelectMany(r => r.Paths))
                        .Concat(x.Target == null ? [] : new[] { x.Target })
                )
            )
            .ToList();
        var privileged = startControl || control.Connected;
        var scanning = privileged
            ? control.ScanAsync(saved, definitions, start: startControl)
            : Task.Run(() => Scanner.Scan(saved, definitions));
        // 控制进程在 25 秒无请求后释放动态会话；目录扫描期间继续只读心跳，避免扫描拖慢时意外释放规则。
        while (!privileged && !scanning.IsCompleted)
        {
            if (await Task.WhenAny(scanning, Task.Delay(TimeSpan.FromSeconds(5))) == scanning)
                break;
            if (control.Connected)
            {
                var heartbeat = await control.SendAsync(null, false);
                if (!heartbeat.Ok)
                    throw new IOException(heartbeat.Message);
            }
        }
        var result = await scanning;
        discovered = result.Software;
        lastScan = DateTimeOffset.UtcNow;
        return result;
    }
    #endregion


    #region 配方管理
    /// <summary>
    /// 无配方的旧配置将完整联网策略复制到默认配方，已有配方按上次选择恢复
    /// </summary>
    private void InitializeRecipes()
    {
        var recipes = configuration.Recipes;
        if (recipes.Count == 0)
        {
            recipes.Add(DefaultRecipe, configuration.Desired.Copy());
            configuration.ActiveRecipe = DefaultRecipe;
        }
        else
            recipes.TryAdd(DefaultRecipe, new Policy());
        var name = configuration.ActiveRecipe;
        if (name == null || !recipes.ContainsKey(name))
        {
            name = DefaultRecipe;
            if (!SamePolicy(configuration.Desired, new Policy()))
            {
                name = recipes
                    .FirstOrDefault(pair => SamePolicy(pair.Value, configuration.Desired))
                    .Key;
                if (name == null)
                {
                    name = "原有规则";
                    for (var index = 2; recipes.ContainsKey(name); index++)
                        name = $"原有规则 {index}";
                    recipes.Add(name, configuration.Desired.Copy());
                }
            }
        }
        configuration.ActiveRecipe = name;
        configuration.Desired = recipes[name].Copy();
        RecipeNames.Add(DefaultRecipe);
        foreach (var key in recipes.Keys)
            if (key != DefaultRecipe)
                RecipeNames.Add(key);
    }

    /// <summary>
    /// 输入名称后以空策略创建新配方
    /// </summary>
    private async Task CreateRecipeAsync()
    {
        var name = Microsoft
            .VisualBasic.Interaction.InputBox("请输入配方名称，新配方初始为全部允许。", "新增配方")
            .Trim();
        if (name.Length == 0)
            return;
        if (configuration.Recipes.ContainsKey(name))
        {
            MessageBox.Show("该配方名称已存在，请使用其他名称。");
            return;
        }
        await SwitchRecipeAsync(
            name,
            new(configuration.Recipes, StringComparer.OrdinalIgnoreCase) { [name] = new Policy() }
        );
    }

    /// <summary>
    /// 删除当前配方时一并切回默认配方
    /// </summary>
    private async Task DeleteRecipeAsync()
    {
        var name = SelectedRecipe;
        if (
            name == DefaultRecipe
            || MessageBox.Show(
                $"删除配方“{name}”并切回默认配方？",
                "删除配方",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question
            ) != MessageBoxResult.Yes
        )
            return;
        var recipes = new Dictionary<string, Policy>(
            configuration.Recipes,
            StringComparer.OrdinalIgnoreCase
        );
        recipes.Remove(name);
        await SwitchRecipeAsync(DefaultRecipe, recipes);
    }

    /// <summary>
    /// 切换成功后同步列表，失败时将下拉选择恢复到实际使用的配方
    /// </summary>
    /// <param name="name">目标配方名称</param>
    /// <param name="recipes">新增或删除后的候选配方列表</param>
    private async Task SwitchRecipeAsync(string name, Dictionary<string, Policy>? recipes = null)
    {
        var previous = SelectedRecipe;
        await (periodicCheck ?? Task.CompletedTask);
        if (CanSelectRecipe && previous == SelectedRecipe)
        {
            var target = (recipes ?? configuration.Recipes)[name].Copy();
            await ApplyAsync(target, true, recipeName: name, recipes: recipes);
            if (recipes != null && configuration.Recipes == recipes)
            {
                if (!RecipeNames.Contains(name))
                    RecipeNames.Add(name);
                if (!recipes.ContainsKey(previous))
                    RecipeNames.Remove(previous);
            }
        }
        await Dispatcher.Yield(DispatcherPriority.DataBind);
        if (!disposed)
        {
            Notify(nameof(SelectedRecipe));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>
    /// 仅在用户点击应用配方时提交当前规则的独立副本
    /// </summary>
    private void SaveRecipe()
    {
        if (!CanSelectRecipe)
            return;
        try
        {
            var recipes = new Dictionary<string, Policy>(
                configuration.Recipes,
                StringComparer.OrdinalIgnoreCase
            )
            {
                [SelectedRecipe] = EditablePolicy.Copy(),
            };
            var updated = configuration with { Recipes = recipes };
            store.Save(updated);
            configuration = updated;
            Status = $"已保存配方“{SelectedRecipe}”。";
        }
        catch (Exception error)
        {
            Status = "保存配方失败。" + error.Message;
            MessageBox.Show(Status);
        }
    }
    #endregion


    #region 联网规则与恢复
    /// <summary>
    /// 比较完整规则内容，跳过未变化的配置写入与过滤器替换
    /// </summary>
    /// <param name="first">已有规则</param>
    /// <param name="second">待比较的规则</param>
    /// <returns>两份规则及组件清单是否一致</returns>
    private static bool SamePolicy(Policy first, Policy second) =>
        System.Text.Json.JsonSerializer.Serialize(first)
        == System.Text.Json.JsonSerializer.Serialize(second);

    /// <summary>
    /// 应用候选策略并在成功后持久化配置；失败时保留当前已生效状态
    /// </summary>
    /// <param name="next">候选策略；空值表示应用已保存策略</param>
    /// <param name="global">是否为需要创建恢复快照的全局操作</param>
    /// <param name="automaticRestore">是否为启动时自动恢复</param>
    /// <param name="recipeName">切换时用于确认和结果提示的配方名称</param>
    /// <param name="recipes">随配方切换一同提交的候选列表</param>
    /// <returns>表示策略应用和持久化完成的任务</returns>
    private async Task ApplyAsync(
        Policy? next,
        bool global,
        bool automaticRestore = false,
        string? recipeName = null,
        Dictionary<string, Policy>? recipes = null
    )
    {
        if (busy || disposed)
            return;
        if (!configurationHealthy)
        {
            MessageBox.Show("配置文件读取失败，请备份并修复配置后重启。当前禁止写操作。");
            return;
        }
        if (global && recipeName == null)
        {
            if (
                MessageBox.Show(
                    "此操作可能立即断开其他应用、DNS、VPN 和远程会话。将先保存快照。\n严格独占下目标程序也可能因系统服务受限而无法联网。\n退出 LinkPilot 会释放本工具限制。是否执行？",
                    "确认全局网络操作",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning
                ) != MessageBoxResult.Yes
            )
                return;
            await (periodicCheck ?? Task.CompletedTask);
            if (disposed || busy)
                return;
        }
        var restoringSaved = next == null;
        if (!control.Connected)
            active = null;
        var baseline = EditablePolicy;
        busy = true;
        Notify(nameof(CanSelectRecipe));
        CommandManager.InvalidateRequerySuggested();
        try
        {
            next ??= configuration.Desired.Copy();
            if (
                next.Mode == "exclusive"
                && new[]
                {
                    "svchost",
                    "system",
                    "services",
                    "lsass",
                    "wininit",
                    "winlogon",
                }.Contains(Path.GetFileNameWithoutExtension(next.Target)?.ToLowerInvariant())
            )
                throw new InvalidOperationException("共享系统宿主不能作为单个服务独占放行。");
            applying = true;
            controlError = null;
            NotifyControlPresentation();
            if (automaticRestore)
            {
                await Dispatcher.Yield(DispatcherPriority.Background);
                if (disposed)
                    return;
            }
            if (next.SoftwareRules.Count != 0)
            {
                var result = await ScanAsync(
                    next.SoftwareRules.Select(x => x.Installation()),
                    startControl: true
                );
                if (result.Incomplete.Count != 0)
                    throw new IOException(
                        "软件组件发现不完整，未修改网络规则。请检查软件目录权限后重试。"
                    );
                next = next.Reconcile(discovered);
                if (next.Mode == "exclusive" && next.ExclusivePaths.Count == 0)
                    throw new IOException("目标软件已不可发现，未启用独占。");
            }
            if (disposed)
                return;
            var saved = restoringSaved ? null : configuration.WithPolicy(next, baseline, global);
            if (recipeName != null && saved != null)
            {
                saved.ActiveRecipe = recipeName;
                saved.Recipes = recipes ?? configuration.Recipes;
                if (!control.Connected && !next.RequiresControl())
                {
                    store.Save(saved);
                    configuration = saved;
                    Status = $"已应用配方“{recipeName}”，全部允许。";
                    return;
                }
            }
            var message = await ApplyVerifiedAsync(
                next,
                saved,
                start: next.SoftwareRules.Count == 0
            );
            Status =
                (
                    recipeName != null ? $"已应用配方“{recipeName}”。"
                    : restoringSaved ? "已恢复保存的联网规则。"
                    : "已应用并保存联网规则。"
                ) + message;
        }
        catch (Exception e)
        {
            if (disposed)
                return;
            controlError = e is Win32Exception { NativeErrorCode: 1223 }
                ? restoringSaved
                    ? "管理员授权已取消，可点击“应用已保存配置”重试。"
                    : "管理员授权已取消。"
                : (restoringSaved ? "无法恢复已保存配置。" : "操作失败。") + e.Message;
            Status = controlError + TryLog(controlError);
            if (!control.Connected)
                active = null;
            if (!automaticRestore)
                MessageBox.Show(Status, "LinkPilot", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            applying = false;
            if (!disposed)
                Rebuild();
            busy = false;
            Notify(nameof(CanSelectRecipe));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>
    /// 核对控制进程的响应后更新状态，保存失败时处理本次已生效的变更
    /// </summary>
    /// <param name="next">已核对软件归属的待应用规则</param>
    /// <param name="saved">随编辑提交的配置，恢复现有方案时为空</param>
    /// <param name="start">是否允许创建新的控制会话</param>
    /// <returns>系统回读结果及可能的组件清单或日志写入提示</returns>
    private async Task<string> ApplyVerifiedAsync(Policy next, Configuration? saved, bool start)
    {
        var previous = AppliedPolicy;
        Reply? verified = null;
        var requestWarning = TryLog("请求 " + System.Text.Json.JsonSerializer.Serialize(next));
        async Task Apply()
        {
            var reply = await control.SendAsync(next, start);
            if (!reply.Ok)
                throw new InvalidOperationException(reply.Message);
            if (!control.Connected || disposed)
                throw new IOException("控制会话已断开。");
            verified = reply;
        }
        string? saveWarning = null;
        if (saved != null)
        {
            await store.SaveAsync(saved, Apply, () => RecoverAfterSaveFailureAsync(previous));
            configuration = saved;
        }
        else
        {
            await Apply();
            if (!SamePolicy(configuration.Desired, next))
            {
                var refreshed = configuration with { Desired = next.Copy() };
                try
                {
                    store.Save(refreshed);
                    configuration = refreshed;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    saveWarning = " 最新组件清单保存失败。" + error.Message;
                }
            }
        }
        active = next;
        var message = verified!.Message;
        var logWarning = TryLog("成功 " + message) ?? requestWarning;
        return message + saveWarning + logWarning;
    }

    /// <summary>
    /// 定期核对控制会话和过滤器状态，并触发必要的软件刷新
    /// </summary>
    /// <returns>表示本次后台核对完成的任务</returns>
    private async Task CheckAsync()
    {
        busy = true;
        try
        {
            var reply = await control.SendAsync(null, false);
            if (!reply.Ok)
            {
                control.Dispose();
                Status = "规则核对失败，已断开控制会话：" + reply.Message;
            }
            if (!control.Connected && active != null)
            {
                active = null;
                Rebuild();
            }
            if (
                AppliedPolicy is { SoftwareRules.Count: > 0 }
                && DateTimeOffset.UtcNow - lastScan >= TimeSpan.FromSeconds(15)
            )
            {
                var result = await ScanAsync();
                if (result.Incomplete.Count == 0)
                    await SynchronizeAsync();
                else
                    Status = "软件组件发现不完整，保留上次已生效规则。";
                Rebuild();
            }
            Notify(nameof(SessionState));
            Notify(nameof(Mode));
            NotifyControlPresentation();
        }
        catch (Exception e)
        {
            if (!control.Connected)
                active = null;
            Status = "会话核对失败：" + e.Message;
            Rebuild();
        }
        finally
        {
            busy = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>
    /// 文件提交失败时回退到之前已核对的规则，无法回退时释放动态会话
    /// </summary>
    /// <param name="previous">本次应用前的生效规则，首次启用时为空</param>
    /// <returns>可向用户展示的实际回退结果</returns>
    private async Task<string> RecoverAfterSaveFailureAsync(Policy? previous)
    {
        string? failure = null;
        if (previous != null && control.Connected)
        {
            try
            {
                var restored = await control.SendAsync(previous, false);
                if (restored.Ok && control.Connected)
                    return "已恢复操作前的规则。";
                failure = restored.Message;
            }
            catch (Exception error)
            {
                failure = error.Message;
            }
        }
        active = null;
        control.Dispose();
        return failure == null ? "控制会话已关闭。" : $"回退规则失败，控制会话已关闭。{failure}";
    }

    /// <summary>
    /// 根据最新软件组件扫描结果同步当前已应用的软件级策略
    /// </summary>
    /// <returns>表示策略同步完成的任务</returns>
    private async Task SynchronizeAsync()
    {
        if (AppliedPolicy is not { } current)
            return;
        var next = current.Reconcile(discovered);
        if (SamePolicy(next, current))
            return;
        try
        {
            var saved = configuration with { Desired = next.Copy() };
            var message = await ApplyVerifiedAsync(next, saved, start: false);
            controlError = null;
            Status = "软件组件已更新。" + message;
        }
        catch (Exception error)
        {
            controlError = "软件规则更新失败。" + error.Message;
            Status = controlError + TryLog(controlError);
        }
        Rebuild();
    }
    #endregion


    #region 操作日志
    /// <summary>
    /// 单独报告操作日志写入错误，保留真实的规则应用结果
    /// </summary>
    /// <param name="message">要追加的操作记录</param>
    /// <returns>写入失败提示，成功时为空</returns>
    private string? TryLog(string message)
    {
        try
        {
            store.Log(message);
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return " 操作日志写入失败。" + error.Message;
        }
    }
    #endregion


    #region 网络控制列表
    /// <summary>
    /// 会话连接与保存意图分别展示；连接变化后同步提示及条件操作入口
    /// </summary>
    private void NotifyControlPresentation()
    {
        Notify(nameof(SessionConnected));
        Notify(nameof(IsExclusive));
        Notify(nameof(ControlHeading));
        Notify(nameof(ControlHint));
        Notify(nameof(HasControlError));
        Notify(nameof(SavedMode));
        Notify(nameof(SavedRuleCount));
        Notify(nameof(SnapshotState));
        Notify(nameof(RuleDetails));
    }

    /// <summary>
    /// 将扫描与本地筛选的空结果分别解释，不以空表格冒充扫描失败
    /// </summary>
    private void NotifyNetworkEmptyState()
    {
        Notify(nameof(NetworkHasVisibleRows));
        Notify(nameof(NetworkEmptyHeading));
        Notify(nameof(NetworkEmptyDetail));
    }

    /// <summary>
    /// 根据最近扫描结果和已保存策略重建界面软件行
    /// </summary>
    private void Rebuild()
    {
        var selectedId = Selected?.Group.Id;
        var expandedIds = Apps.Where(x => x.IsExpanded)
            .Select(x => x.Group.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Apps.Clear();
        var policy = EditablePolicy;
        var pending = AppliedPolicy == null && RequiresControl;
        foreach (var app in discovered)
        {
            Apps.Add(
                new(app, policy.Permission(app), pending)
                {
                    IsExpanded = expandedIds.Contains(app.Id),
                }
            );
        }
        AppsRebuilt?.Invoke();
        Selected = Apps.FirstOrDefault(x => x.Group.Id == selectedId);
        UpdateAppTraffic();
        Notify(nameof(Selected));
        Notify(nameof(Count));
        Notify(nameof(RunningCount));
        Notify(nameof(Mode));
        Notify(nameof(SessionState));
        Notify(nameof(SoftwareCount));
        Notify(nameof(RunningSoftwareCount));
        NotifyControlPresentation();
    }

    /// <summary>
    /// 将独立采集的软件速率同步到网络控制列表，保持网络规则与监测生命周期分离
    /// </summary>
    private void UpdateAppTraffic()
    {
        var readings = SoftwareTraffic.Readings.ToDictionary(
            x => x.Id,
            StringComparer.OrdinalIgnoreCase
        );
        foreach (var row in Apps)
        {
            readings.TryGetValue(row.Group.Id, out var reading);
            row.UpdateTraffic(reading, SoftwareTraffic.IsRunning);
        }
    }
    #endregion
}
