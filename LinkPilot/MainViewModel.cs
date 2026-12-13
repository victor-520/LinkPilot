using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LinkPilot.Core;
using Microsoft.Win32;

namespace LinkPilot;

public sealed class ActionCommand(Action<object?> action, Func<bool>? can = null) : ICommand
{
    #region Override ICommand
    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? p) => can?.Invoke() ?? true;

    public void Execute(object? p) => action(p);
    #endregion
}

public sealed class AppRow(SoftwareGroup app, string permission, bool pending = false) : Observable
{
    #region Prop
    private string trafficSpeed = "未开启监测";
    private bool expanded;
    private string uploadSpeed = "未开启监测";
    private string downloadSpeed = "未开启监测";
    public bool CanExpand => Components.Count > 1;

    public IReadOnlyList<DiscoveredApp> Components => app.Components;

    public string Connection => "未采集";

    public string DownloadSpeed => downloadSpeed;

    public SoftwareGroup Group => app;

    public ImageSource? Icon { get; } = LoadIcon(app.Path);

    /// <summary>
    /// 当前软件的组件展开状态，独立于选中状态；仅保留在本次窗口会话中
    /// </summary>
    public bool IsExpanded
    {
        get => expanded;
        set
        {
            var next = value && CanExpand;
            if (expanded == next)
                return;
            expanded = next;
            Notify();
        }
    }

    /// <summary>
    /// 当前已生效的限制，供列表筛选区分待应用的阻止意图
    /// </summary>
    public bool IsRestricted => !pending && permission != "本工具未限制";

    public bool IsRunning => app.Running;

    public string Name => app.Name;

    public string Path => app.Path;

    public string Permission =>
        pending && permission != "本工具未限制"
            ? (permission == "部分允许" ? "待应用 · 部分允许" : "待应用 · 阻止")
            : permission;
    public Brush PermissionBrush =>
        pending && permission != "本工具未限制" || permission == "部分允许" ? Brushes.Orange
        : Permission.Contains("阻止") ? Brushes.IndianRed
        : Brushes.LightSteelBlue;

    public string Running => app.Running ? "● 正在运行" : "○ 未发现运行";

    public string Summary => CanExpand ? $"包含 {Components.Count} 个关联程序" : "单一程序";

    public string ToggleText => permission == "本工具未限制" ? "禁止联网" : "允许联网";

    public string TrafficSpeed => trafficSpeed;

    public string UploadSpeed => uploadSpeed;
    #endregion


    #region 软件流量
    /// <summary>
    /// 同步软件独立监测结果；无有效速率时不显示成零流量
    /// </summary>
    public void UpdateTraffic(SoftwareTrafficReading? reading, bool running)
    {
        var unavailable = running ? "等待有效采样" : "未开启监测";
        uploadSpeed =
            reading?.HasRate == true
                ? TrafficViewModel.FormatBytes(reading.Upload) + "/s"
                : unavailable;
        downloadSpeed =
            reading?.HasRate == true
                ? TrafficViewModel.FormatBytes(reading.Download) + "/s"
                : unavailable;
        trafficSpeed =
            reading?.HasRate == true
                ? $"↑ {TrafficViewModel.FormatBytes(reading.Upload)}/s  ↓ {TrafficViewModel.FormatBytes(reading.Download)}/s"
            : running ? "等待有效采样"
            : "未开启监测";
        Notify(nameof(TrafficSpeed));
        Notify(nameof(UploadSpeed));
        Notify(nameof(DownloadSpeed));
    }
    #endregion


    #region 软件图标
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    private static ImageSource? LoadIcon(string path)
    {
        var info = new ShellFileInfo();
        if (
            SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf<ShellFileInfo>(), 0x100 | 0x1)
                == IntPtr.Zero
            || info.Icon == IntPtr.Zero
        )
            return null;
        try
        {
            var image = Imaging.CreateBitmapSourceFromHIcon(
                info.Icon,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions()
            );
            image.Freeze();
            return image;
        }
        finally
        {
            DestroyIcon(info.Icon);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(
        string path,
        uint attributes,
        ref ShellFileInfo info,
        uint size,
        uint flags
    );
    #endregion


    #region 嵌套类型
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        #region Field
        public IntPtr Icon;
        public int Index;
        public uint Attributes;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string Display;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string Type;
        #endregion
    }
    #endregion
}

public abstract class Observable : INotifyPropertyChanged
{
    #region Override INotifyPropertyChanged
    public event PropertyChangedEventHandler? PropertyChanged;
    #endregion

    #region 属性通知
    protected void Notify([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new(name));
    #endregion
}

public sealed class MainViewModel : Observable, IDisposable
{
    #region Field
    private const string PreferencesKey = @"HKEY_CURRENT_USER\Software\LinkPilot";
    private const string AutoMonitorValue = "AutoMonitorSoftwareTraffic";
    private readonly DispatcherTimer timer;

    private bool busy;

    private bool disposed;

    private DateTimeOffset lastScan;
    private Task? periodicCheck;
    private readonly ConfigStore store = new();
    private Policy? active;
    private bool applying;
    private readonly ControlChannel control = new();
    private Configuration configuration = new();
    private string? controlError;
    private List<SoftwareGroup> discovered = [];
    private bool scanFailed;
    private bool scanning;
    private string search = "",
        filter = "全部软件",
        status = "正在扫描…",
        page = "网络概览";

    private bool startupSettingsAvailable;
    private bool startWithWindows;
    private string trafficPage = "累计消耗";
    private bool configurationHealthy = true;
    private bool autoMonitorSoftwareTraffic = true;
    #endregion

    #region Prop
    public TrafficViewModel Traffic { get; } = new();
    public ICommand Add { get; }
    public ICommand AllowAll { get; }
    public ICommand ApplySaved { get; }
    public ICollectionView AppsView { get; }
    public ICommand BlockAll { get; }
    public string ConfigurationPath => store.FilePath;
    public string ControlHeading =>
        !configurationHealthy ? "配置读取失败，已禁用写操作"
        : applying ? "正在应用配置…"
        : controlError != null ? "网络操作未完成"
        : AppliedPolicy != null ? "当前模式 · " + Mode
        : RequiresControl ? "已保存配置尚未应用"
        : HasSavedPolicy ? "已读取上次配置 · 本工具未限制联网"
        : "控制会话未启用";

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

    public Visibility ControlVisibility =>
        Page == "网络控制" ? Visibility.Visible : Visibility.Collapsed;

    public string Count => $"{Apps.Count} 款软件";
    public ICommand Exclusive { get; }
    public ICommand ExitExclusive { get; }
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

    public bool HasControlError => controlError != null;
    public bool HasSavedPolicy =>
        configuration.SavedAt != default
        || RequiresControl
        || configuration.Desired.Allowed.Count != 0
        || configuration.Desired.SoftwareRules.Count != 0
        || configuration.Previous != null;

    public Visibility InfoVisibility =>
        Page is "网络概览" or "网络控制" or "流量统计" or "设置"
            ? Visibility.Collapsed
            : Visibility.Visible;

    public bool IsExclusive => EditablePolicy.Mode == "exclusive";
    public Visibility MachineTrafficVisibility =>
        TrafficPage == "整机流量" ? Visibility.Visible : Visibility.Collapsed;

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

    public ICommand Navigate { get; }
    public string NetworkEmptyDetail =>
        scanFailed ? Status
        : scanning ? "正在读取已登记软件和进程，请稍候。"
        : Search.Length != 0 || Filter != "全部软件" ? "尝试清空搜索，或切换至全部软件。"
        : "可以刷新列表，或手动添加 EXE。";

    public string NetworkEmptyHeading =>
        scanning ? "正在扫描软件…"
        : scanFailed ? "软件扫描失败"
        : Search.Length != 0 || Filter != "全部软件" ? "没有匹配的软件"
        : "尚未发现软件";

    public bool NetworkHasVisibleRows => !AppsView.IsEmpty;
    public string OperationLogPath => System.IO.Path.Combine(store.DirectoryPath, "operations.log");
    public string Page
    {
        get => page;
        set
        {
            page = value;
            Notify();
            Notify(nameof(InfoVisibility));
            Notify(nameof(ControlVisibility));
            Notify(nameof(TrafficVisibility));
            Notify(nameof(SettingsVisibility));
            Notify(nameof(PageInfo));
            Notify(nameof(PageSubtitle));
        }
    }

    public AnalyticsModel Analytics { get; }
    public string PageInfo =>
        Page switch
        {
            "规则管理" =>
                $"当前生效模式：{Mode}\n已保存模式：{configuration.Desired.Mode}\n已保存软件规则：{configuration.Desired.SoftwareRules.Count}\n旧版按路径阻止：{configuration.Desired.Blocked.Count}\n旧版按路径放行：{configuration.Desired.Allowed.Count}\n\n快照：{(configuration.Previous == null ? "无" : "可恢复")}\n配置：{store.FilePath}\n日志：{store.DirectoryPath}\\operations.log\n\n软件规则在后续扫描中自动更新已确认归属的组件；更新成功前仍使用上一次已生效成员。旧规则部分允许时，点击允许或禁止可统一整组。\n退出程序会释放动态规则。下次启动完成管理员授权后，LinkPilot 会自动恢复已保存的配置。恢复失败时可点击“应用已保存配置”重试。",
            _ =>
                "控制范围与限制\n\n一款软件一行，允许、禁止和仅此软件统一控制已确认归属的组件。点击软件左侧箭头展开或折叠组件；扫描安装登记、应用包、服务、进程和保存路径，并定向扫描已配置软件的专属目录，不遍历整块磁盘。\n\n有软件规则的控制会话约每 15 秒扫描一次，新组件在发现并应用成功后继承规则，存在扫描间隔。未登记或归属不明确的程序单独显示，不按名称或进程父子关系强行合并。\n\n管理员控制会话会读取受保护组件；Clash 服务副本经二进制身份确认后与主软件关联。全禁存在放行软件或处于独占时，按服务身份及端口保留 DNS 查询、DHCP 地址获取和续租、系统 HTTP 联网检测，支持网卡断线后的网络恢复；纯全禁仅允许 DHCP 获取和续租 IP 地址，应用仍被阻止，Windows 可能显示“无 Internet 访问”。共享代理、VPN 和其他系统服务仍受限制。允许仅表示本工具未阻止，仍服从系统策略。\n\n实际连接状态尚未采集；进程运行、规则权限和连接状态互不等同。控制新连接，已有连接和第三方驱动行为需单独验收。",
        };

    public string PageSubtitle =>
        Page switch
        {
            "网络概览" => "实时网速来自所选网卡，软件排行仅统计已监测并确认归属的流量",
            "网络控制" => "按软件统一管理联网权限",
            "流量统计" => "分清采集范围，查看可归属的软件流量",
            "规则管理" => "核对生效模式、保存配置与恢复入口",
            _ => "管理启动偏好，了解控制范围与限制",
        };

    public ICommand Refresh { get; }
    public ICommand Restore { get; }
    public string RunningCount => $"{discovered.Count(x => x.Running)} 款运行中";
    public int RunningSoftwareCount => discovered.Count(x => x.Running);
    public string SavedMode =>
        configuration.Desired.Mode switch
        {
            "exclusive" => "严格独占",
            "all" => "全部阻止及例外",
            _ => "自定义规则",
        };

    public int SavedRuleCount => configuration.Desired.SoftwareRules.Count;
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

    public AppRow? Selected { get; set; }
    public bool SessionConnected => control.Connected;
    public string SessionState =>
        !control.Connected ? "控制会话未启用"
        : AppliedPolicy == null ? "会话已连接，配置待应用"
        : "控制会话已连接";

    public ICommand SetFilter { get; }
    public Visibility SettingsVisibility =>
        Page == "设置" ? Visibility.Visible : Visibility.Collapsed;

    public ICommand SetTrafficPage { get; }
    public ICommand ShowPaths { get; }
    public string SnapshotState =>
        configuration.Previous == null ? "暂无可恢复快照" : "可恢复上次配置";

    public int SoftwareCount => Apps.Count;
    public SoftwareTrafficViewModel SoftwareTraffic { get; }
    public Visibility SoftwareTrafficVisibility =>
        TrafficPage == "软件流量" ? Visibility.Visible : Visibility.Collapsed;

    public bool StartupSettingsAvailable => startupSettingsAvailable;

    /// <summary>
    /// 修改后立即保存当前用户的登录启动项；失败时回读实际状态并显示错误
    /// </summary>
    public bool StartWithWindows
    {
        get => startWithWindows;
        set
        {
            if (startWithWindows == value || !startupSettingsAvailable)
                return;
            try
            {
                StartupSettings.SetEnabled(value);
                startWithWindows = value;
                Status = value
                    ? "已开启开机自启动，下次登录 Windows 时生效。"
                    : "已关闭开机自启动。";
            }
            catch (Exception error)
            {
                try
                {
                    startWithWindows = StartupSettings.IsEnabled();
                }
                catch
                {
                    startupSettingsAvailable = false;
                    Notify(nameof(StartupSettingsAvailable));
                }
                Status = "开机自启动设置失败：" + error.Message;
                MessageBox.Show(Status, "LinkPilot", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            Notify();
        }
    }

    public bool AutoMonitorSoftwareTraffic
    {
        get => autoMonitorSoftwareTraffic;
        set
        {
            if (autoMonitorSoftwareTraffic == value)
                return;
            try
            {
                Registry.SetValue(
                    PreferencesKey,
                    AutoMonitorValue,
                    value ? 1 : 0,
                    RegistryValueKind.DWord
                );
                autoMonitorSoftwareTraffic = value;
                Status = value
                    ? "已开启启动时自动监测软件流量。"
                    : "已关闭启动时自动监测软件流量。";
            }
            catch (Exception error)
            {
                Status = "自动监测设置保存失败：" + error.Message;
                MessageBox.Show(Status, "LinkPilot", MessageBoxButton.OK, MessageBoxImage.Error);
                Notify();
                return;
            }
            Notify();
            if (value && SoftwareTraffic.Start.CanExecute(null))
                SoftwareTraffic.Start.Execute(null);
        }
    }

    public string Status
    {
        get => status;
        private set
        {
            status = value;
            Notify();
        }
    }

    public ICommand Toggle { get; }
    public ObservableCollection<AppRow> Apps { get; } = [];

    /// <summary>
    /// 仅切换流量展示范围，保留各自采集状态，不自动提权或启动监测
    /// </summary>
    public string TrafficPage
    {
        get => trafficPage;
        set
        {
            if (trafficPage == value)
                return;
            trafficPage = value;
            Notify();
            Notify(nameof(SoftwareTrafficVisibility));
            Notify(nameof(MachineTrafficVisibility));
        }
    }

    public Visibility TrafficVisibility =>
        Page == "流量统计" ? Visibility.Visible : Visibility.Collapsed;

    private Policy? AppliedPolicy => control.Connected ? active : null;

    /// <summary>
    /// 恢复尚未成功时，单项编辑和快照以磁盘上的方案为起点
    /// </summary>
    private Policy EditablePolicy => AppliedPolicy ?? configuration.Desired;

    private bool RequiresControl => configuration.Desired.RequiresControl();
    #endregion


    #region Ctor
    public MainViewModel()
        : this(null) { }

    internal MainViewModel(string? isolatedRoot)
    {
        if (isolatedRoot != null)
            store = new ConfigStore { DirectoryPath = isolatedRoot };
        SoftwareTraffic = new(() => discovered);
        Analytics = new(store.DirectoryPath, SoftwareTraffic, Traffic, () => Apps);
        SoftwareTraffic.Updated += UpdateAppTraffic;
        try
        {
            startWithWindows = StartupSettings.IsEnabled();
            startupSettingsAvailable = true;
        }
        catch (Exception error)
        {
            MessageBox.Show(
                "无法读取开机自启动设置：" + error.Message,
                "LinkPilot",
                MessageBoxButton.OK,
                MessageBoxImage.Error
            );
        }
        try
        {
            autoMonitorSoftwareTraffic =
                Registry.GetValue(PreferencesKey, AutoMonitorValue, null) is null or 1;
        }
        catch (Exception error)
        {
            MessageBox.Show(
                "无法读取自动监测设置：" + error.Message,
                "LinkPilot",
                MessageBoxButton.OK,
                MessageBoxImage.Error
            );
        }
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
        Navigate = new ActionCommand(p => Page = p?.ToString() ?? "网络控制");
        SetFilter = new ActionCommand(p => Filter = p?.ToString() ?? "全部软件");
        SetTrafficPage = new ActionCommand(p => TrafficPage = p?.ToString() ?? "软件流量");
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
        timer.Start();
    }
    #endregion


    #region Override IDisposable
    public void Dispose()
    {
        disposed = true;
        timer.Stop();
        Analytics.Dispose();
        Traffic.Dispose();
        SoftwareTraffic.Updated -= UpdateAppTraffic;
        SoftwareTraffic.Dispose();
        control.Dispose();
    }
    #endregion


    #region 启动与软件发现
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
        if (AutoMonitorSoftwareTraffic && SoftwareTraffic.Start.CanExecute(null))
            await SoftwareTraffic.StartAsync();
    }

    /// <summary>按规范化路径去重，重复添加同一程序只刷新发现结果。</summary>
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

    public async Task RefreshAsync()
    {
        if (busy || disposed)
            return;
        busy = true;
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
            CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>
    /// 后台发现软件与组件；附加安装信息用于首次整组操作，读取期间不改变实际网络规则
    /// </summary>
    private async Task<ScanResult> ScanAsync(IEnumerable<SoftwareInstallation>? additional = null)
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
        var privileged = control.Connected;
        var scanning = privileged
            ? control.ScanAsync(saved, definitions)
            : Task.Run(() => Scanner.Scan(saved, definitions));
        // 控制进程在 25 秒无请求后释放动态会话；目录扫描期间继续只读心跳，避免扫描拖慢时意外释放规则。
        while (!scanning.IsCompleted)
        {
            if (await Task.WhenAny(scanning, Task.Delay(TimeSpan.FromSeconds(5))) == scanning)
                break;
            if (!privileged && control.Connected)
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

    private async Task ApplyAsync(Policy? next, bool global, bool automaticRestore = false)
    {
        if (busy || disposed)
            return;
        if (!configurationHealthy)
        {
            MessageBox.Show("配置文件读取失败，请备份并修复配置后重启。当前禁止写操作。");
            return;
        }
        if (global)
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
                var session = await control.SendAsync(null, true);
                if (!session.Ok)
                    throw new IOException(session.Message);
                var result = await ScanAsync(next.SoftwareRules.Select(x => x.Installation()));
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
            var message = await ApplyVerifiedAsync(
                next,
                saved,
                start: next.SoftwareRules.Count == 0
            );
            Status =
                (restoringSaved ? "已恢复保存的联网规则。" : "已应用并保存联网规则。") + message;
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
        Analytics.ReloadIcons();
        Selected = Apps.FirstOrDefault(x => x.Group.Id == selectedId);
        UpdateAppTraffic();
        Notify(nameof(Selected));
        Notify(nameof(Count));
        Notify(nameof(RunningCount));
        Notify(nameof(Mode));
        Notify(nameof(SessionState));
        Notify(nameof(PageInfo));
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
