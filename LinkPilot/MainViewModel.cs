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

/// <summary>
/// 将操作委托及可选的执行条件封装为 WPF 命令
/// </summary>
public sealed class ActionCommand(Action<object?> action, Func<bool>? can = null) : ICommand
{
    /// <summary>
    /// 命令可执行状态变化时转发 WPF 命令管理器通知
    /// </summary>
    #region Override ICommand
    /// <summary>
    /// WPF 命令可执行状态发生变化时触发
    /// </summary>
    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    /// <summary>
    /// 判断命令当前是否允许执行
    /// </summary>
    /// <param name="p">传递给命令的参数</param>
    /// <returns>未提供条件函数时返回 <see langword="true"/>，否则返回条件函数的结果</returns>
    public bool CanExecute(object? p) => can?.Invoke() ?? true;

    /// <summary>
    /// 使用命令参数调用已配置的操作
    /// </summary>
    /// <param name="p">传递给命令操作的参数</param>
    public void Execute(object? p) => action(p);
    #endregion
}

/// <summary>
/// 网络控制列表中的软件行，合并权限、运行状态、组件和流量显示
/// </summary>
public sealed class AppRow(SoftwareGroup app, string permission, bool pending = false) : Observable
{
    #region Prop
    /// <summary>
    /// 软件最近一次采样的双向速率显示文本
    /// </summary>
    private string trafficSpeed = "未开启监测";

    /// <summary>
    /// 组件列表是否在本次窗口会话中展开
    /// </summary>
    private bool expanded;

    /// <summary>
    /// 软件最近一次采样的上传速率显示文本
    /// </summary>
    private string uploadSpeed = "未开启监测";

    /// <summary>
    /// 软件最近一次采样的下载速率显示文本
    /// </summary>
    private string downloadSpeed = "未开启监测";

    /// <summary>
    /// 软件是否包含可展开的多个组件
    /// </summary>
    public bool CanExpand => Components.Count > 1;

    /// <summary>
    /// 当前软件分组确认归属的组件程序
    /// </summary>
    public IReadOnlyList<DiscoveredApp> Components => app.Components;

    /// <summary>
    /// 当前尚未采集软件连接状态，固定显示为未采集
    /// </summary>
    public string Connection => "未采集";

    /// <summary>
    /// 软件当前下载速率的显示文本
    /// </summary>
    public string DownloadSpeed => downloadSpeed;

    /// <summary>
    /// 此行对应的软件分组和组件信息
    /// </summary>
    public SoftwareGroup Group => app;

    /// <summary>
    /// 从软件主程序路径读取并冻结的界面图标
    /// </summary>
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

    /// <summary>
    /// 扫描时是否发现该软件任一组件正在运行
    /// </summary>
    public bool IsRunning => app.Running;

    /// <summary>
    /// 软件分组的显示名称
    /// </summary>
    public string Name => app.Name;

    /// <summary>
    /// 软件主程序的完整路径
    /// </summary>
    public string Path => app.Path;

    /// <summary>
    /// 当前或待应用的软件网络限制状态
    /// </summary>
    public string Permission =>
        pending && permission != "本工具未限制"
            ? (permission == "部分允许" ? "待应用 · 部分允许" : "待应用 · 阻止")
            : permission;

    /// <summary>
    /// 根据限制状态和待应用状态选择的界面强调色
    /// </summary>
    public Brush PermissionBrush =>
        pending && permission != "本工具未限制" || permission == "部分允许" ? Brushes.Orange
        : Permission.Contains("阻止") ? Brushes.IndianRed
        : Brushes.LightSteelBlue;

    /// <summary>
    /// 面向列表显示的运行状态文本
    /// </summary>
    public string Running => app.Running ? "● 正在运行" : "○ 未发现运行";

    /// <summary>
    /// 软件包含的关联程序数量摘要
    /// </summary>
    public string Summary => CanExpand ? $"包含 {Components.Count} 个关联程序" : "单一程序";

    /// <summary>
    /// 根据当前限制状态显示相反的操作目标
    /// </summary>
    public string ToggleText => permission == "本工具未限制" ? "禁止联网" : "允许联网";

    /// <summary>
    /// 软件最近一次采样的双向速率文本
    /// </summary>
    public string TrafficSpeed => trafficSpeed;

    /// <summary>
    /// 软件当前上传速率的显示文本
    /// </summary>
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
    /// <summary>
    /// 释放由 Shell 图标查询返回的原生图标句柄
    /// </summary>
    private static extern bool DestroyIcon(IntPtr icon);

    /// <summary>
    /// 从 Windows Shell 读取程序图标并转换为冻结的 WPF 图像
    /// </summary>
    /// <param name="path">程序文件路径</param>
    /// <returns>成功读取的图标；无法读取时为空</returns>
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
    /// <summary>
    /// 查询指定文件的 Shell 图标和文件信息
    /// </summary>
    /// <param name="path">待查询的文件路径</param>
    /// <param name="attributes">文件属性参数</param>
    /// <param name="info">接收 Shell 返回的图标和文件信息</param>
    /// <param name="size">信息结构的字节数</param>
    /// <param name="flags">请求的 Shell 信息类别</param>
    /// <returns>非零句柄表示查询成功</returns>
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
    /// <summary>
    /// 与 Windows Shell 文件信息结构对应的互操作数据
    /// </summary>
    private struct ShellFileInfo
    {
        #region Field
        /// <summary>
        /// Shell 返回的原生图标句柄，调用方负责释放
        /// </summary>
        public IntPtr Icon;

        /// <summary>
        /// Shell 返回的图标列表索引
        /// </summary>
        public int Index;

        /// <summary>
        /// Shell 返回的文件属性标志
        /// </summary>
        public uint Attributes;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        /// <summary>
        /// Shell 返回的文件显示名称
        /// </summary>
        public string Display;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        /// <summary>
        /// Shell 返回的文件类型名称
        /// </summary>
        public string Type;
        #endregion
    }
    #endregion
}

/// <summary>
/// 为界面绑定对象提供属性变更通知基类
/// </summary>
public abstract class Observable : INotifyPropertyChanged
{
    #region Override INotifyPropertyChanged
    /// <summary>
    /// 属性值变化后触发
    /// </summary>
    public event PropertyChangedEventHandler? PropertyChanged;
    #endregion

    #region 属性通知
    /// <summary>
    /// 发布指定属性或全部属性已变更的通知
    /// </summary>
    /// <param name="name">属性名称；省略时由编译器提供调用处成员名称，空字符串表示全部属性</param>
    protected void Notify([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new(name));
    #endregion
}

/// <summary>
/// 汇总软件扫描、网络限制、流量采集和主界面设置状态
/// </summary>
public sealed class MainViewModel : Observable, IDisposable
{
    #region Field
    /// <summary>
    /// 保存用户偏好设置的注册表路径
    /// </summary>
    private const string PreferencesKey = @"HKEY_CURRENT_USER\Software\LinkPilot";

    /// <summary>
    /// 自动启动软件流量监测偏好的注册表值名称
    /// </summary>
    private const string AutoMonitorValue = "AutoMonitorSoftwareTraffic";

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
    /// 当前搜索词、列表筛选、状态和导航页名称
    /// </summary>
    private string search = "",
        filter = "全部软件",
        status = "正在扫描…",
        page = "网络概览";

    /// <summary>
    /// 当前用户的启动项设置是否可读取和修改
    /// </summary>
    private bool startupSettingsAvailable;

    /// <summary>
    /// 当前用户是否已启用登录启动
    /// </summary>
    private bool startWithWindows;

    /// <summary>
    /// 当前流量统计子页面
    /// </summary>
    private string trafficPage = "累计消耗";

    /// <summary>
    /// 配置是否成功读取且允许修改
    /// </summary>
    private bool configurationHealthy = true;

    /// <summary>
    /// 是否启用下次程序启动时自动开始软件流量采集
    /// </summary>
    private bool autoMonitorSoftwareTraffic = true;
    #endregion

    #region Prop
    /// <summary>
    /// 独立于网络控制的整机流量视图模型
    /// </summary>
    public TrafficViewModel Traffic { get; } = new();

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
    /// 当前导航页对应的网络控制区域可见性
    /// </summary>
    public Visibility ControlVisibility =>
        Page == "网络控制" ? Visibility.Visible : Visibility.Collapsed;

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
    /// 当前导航页是否显示说明区域
    /// </summary>
    public Visibility InfoVisibility =>
        Page is "网络概览" or "网络控制" or "流量统计" or "设置"
            ? Visibility.Collapsed
            : Visibility.Visible;

    /// <summary>
    /// 当前可编辑策略是否处于严格独占模式
    /// </summary>
    public bool IsExclusive => EditablePolicy.Mode == "exclusive";

    /// <summary>
    /// 当前流量统计页是否显示整机流量
    /// </summary>
    public Visibility MachineTrafficVisibility =>
        TrafficPage == "整机流量" ? Visibility.Visible : Visibility.Collapsed;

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
    /// 切换主导航页面的命令
    /// </summary>
    public ICommand Navigate { get; }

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
    /// 获取或设置当前主导航页面
    /// </summary>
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

    /// <summary>
    /// 统计历史、排行和趋势图的视图模型
    /// </summary>
    public AnalyticsModel Analytics { get; }

    /// <summary>
    /// 当前页面显示的配置与恢复状态说明
    /// </summary>
    public string PageInfo =>
        Page switch
        {
            "规则管理" =>
                $"当前生效模式：{Mode}\n已保存模式：{configuration.Desired.Mode}\n已保存软件规则：{configuration.Desired.SoftwareRules.Count}\n旧版按路径阻止：{configuration.Desired.Blocked.Count}\n旧版按路径放行：{configuration.Desired.Allowed.Count}\n\n快照：{(configuration.Previous == null ? "无" : "可恢复")}\n配置：{store.FilePath}\n日志：{OperationLogPath}\n\n软件规则在后续扫描中自动更新已确认归属的组件；更新成功前仍使用上一次已生效成员。旧规则部分允许时，点击允许或禁止可统一整组。\n退出程序会释放动态规则。下次启动完成管理员授权后，LinkPilot 会自动恢复已保存的配置。恢复失败时可点击“应用已保存配置”重试。",
            _ =>
                "控制范围与限制\n\n一款软件一行，允许、禁止和仅此软件统一控制已确认归属的组件。点击软件左侧箭头展开或折叠组件；扫描安装登记、应用包、服务、进程和保存路径，并定向扫描已配置软件的专属目录，不遍历整块磁盘。\n\n有软件规则的控制会话约每 15 秒扫描一次，新组件在发现并应用成功后继承规则，存在扫描间隔。未登记或归属不明确的程序单独显示，不按名称或进程父子关系强行合并。\n\n管理员控制会话会读取受保护组件；Clash 服务副本经二进制身份确认后与主软件关联。全禁存在放行软件或处于独占时，按服务身份及端口保留 DNS 查询、DHCP 地址获取和续租、系统 HTTP 联网检测，支持网卡断线后的网络恢复；纯全禁仅允许 DHCP 获取和续租 IP 地址，应用仍被阻止，Windows 可能显示“无 Internet 访问”。共享代理、VPN 和其他系统服务仍受限制。允许仅表示本工具未阻止，仍服从系统策略。\n\n实际连接状态尚未采集；进程运行、规则权限和连接状态互不等同。控制新连接，已有连接和第三方驱动行为需单独验收。",
        };

    /// <summary>
    /// 当前主导航页的副标题
    /// </summary>
    public string PageSubtitle =>
        Page switch
        {
            "网络概览" => "实时网速来自所选网卡，软件排行仅统计已监测并确认归属的流量",
            "网络控制" => "按软件统一管理联网权限",
            "流量统计" => "分清采集范围，查看可归属的软件流量",
            "规则管理" => "核对生效模式、保存配置与恢复入口",
            _ => "管理启动偏好，了解控制范围与限制",
        };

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
    /// 当前页面是否显示设置区域
    /// </summary>
    public Visibility SettingsVisibility =>
        Page == "设置" ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 切换流量统计子页面的命令
    /// </summary>
    public ICommand SetTrafficPage { get; }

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
    /// 当前流量统计页是否显示软件流量
    /// </summary>
    public Visibility SoftwareTrafficVisibility =>
        TrafficPage == "软件流量" ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 当前程序是否能够读取和修改登录启动项
    /// </summary>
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

    /// <summary>
    /// 获取或设置是否在程序启动时自动开启软件流量监测
    /// </summary>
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

    /// <summary>
    /// 主窗口状态栏显示的最近操作结果
    /// </summary>
    public string Status
    {
        get => status;
        private set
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

    /// <summary>
    /// 当前导航页是否显示流量统计区域
    /// </summary>
    public Visibility TrafficVisibility =>
        Page == "流量统计" ? Visibility.Visible : Visibility.Collapsed;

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
    /// 加载用户配置、初始化扫描和流量视图模型
    /// </summary>
    public MainViewModel()
        : this(null) { }

    /// <summary>
    /// 使用指定数据目录初始化视图模型，供隔离的 UI 验收场景使用
    /// </summary>
    /// <param name="isolatedRoot">隔离配置和日志的根目录，空值表示使用正式运行路径</param>
    internal MainViewModel(string? isolatedRoot)
    {
        if (isolatedRoot != null)
            store = new ConfigStore
            {
                DirectoryPath = isolatedRoot,
                OperationLogPath = System.IO.Path.Combine(isolatedRoot, "operations.log"),
            };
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
    /// <summary>
    /// 停止定时任务并释放分析、流量和管理员控制资源
    /// </summary>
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

    /// <summary>
    /// 应用候选策略并在成功后持久化配置；失败时保留当前已生效状态
    /// </summary>
    /// <param name="next">候选策略；空值表示应用已保存策略</param>
    /// <param name="global">是否为需要创建恢复快照的全局操作</param>
    /// <param name="automaticRestore">是否为启动时自动恢复</param>
    /// <returns>表示策略应用和持久化完成的任务</returns>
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
