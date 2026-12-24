using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LinkPilot.Core;

namespace LinkPilot;

/// <summary>
/// 将操作委托及可选的执行条件封装为 WPF 命令
/// </summary>
public sealed class ActionCommand(Action<object?> action, Func<bool>? can = null) : ICommand
{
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
public abstract class Observable : ObservableObject
{
    #region 属性通知
    /// <summary>
    /// 发布指定属性或全部属性已变更的通知
    /// </summary>
    /// <param name="name">属性名称；省略时由编译器提供调用处成员名称，空字符串表示全部属性</param>
    protected void Notify([CallerMemberName] string? name = null) => OnPropertyChanged(name);
    #endregion
}

public sealed class MainViewModel : ObservableObject, IDisposable
{
    #region Field
    private bool disposed;
    #endregion

    #region Prop
    private string page = "网络概览";

    public string Page
    {
        get => page;
        set
        {
            if (SetProperty(ref page, value))
                OnPropertyChanged(nameof(PageSubtitle));
        }
    }

    public ICommand Navigate { get; }
    public NetworkOverviewViewModel Overview { get; }
    public NetworkControlViewModel NetworkControl { get; }
    public TrafficStatisticsViewModel TrafficStatistics { get; }
    public RuleManagementViewModel RuleManagement { get; }
    public SettingsViewModel Settings { get; }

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

    #endregion

    #region Ctor
    public MainViewModel()
        : this(null) { }

    internal MainViewModel(string? isolatedRoot)
    {
        Navigate = new RelayCommand<string>(target => Page = target ?? "网络控制");
        var traffic = new TrafficViewModel(isolatedRoot);
        NetworkControl = new(isolatedRoot, traffic);
        var softwareTraffic = NetworkControl.SoftwareTraffic;
        var analytics = new AnalyticsModel(
            NetworkControl.ConfigurationDirectory,
            softwareTraffic,
            traffic,
            () => NetworkControl.Apps
        );
        NetworkControl.AppsRebuilt += analytics.ReloadIcons;
        Overview = new(traffic, softwareTraffic, analytics, Navigate);
        TrafficStatistics = new(traffic, softwareTraffic, analytics);
        RuleManagement = new(NetworkControl);
        Settings = new(softwareTraffic, status => NetworkControl.Status = status);
        NetworkControl.StartPeriodicChecks();
    }
    #endregion

    #region Override IDisposable
    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        NetworkControl.AppsRebuilt -= Overview.Analytics.ReloadIcons;
        Overview.Analytics.Dispose();
        Overview.Traffic.Dispose();
        NetworkControl.Dispose();
    }
    #endregion

    #region 应用启动
    public async Task InitializeAsync()
    {
        var monitor = TrafficStatistics.SoftwareTraffic;
        monitor.BackgroundEnabled = TrafficServiceClient.Installed;
        await NetworkControl.InitializeAsync();
        if (!disposed && monitor.Start.CanExecute(null))
        {
            if (monitor.BackgroundEnabled)
                await monitor.StartAsync(attach: true);
            else if (Settings.AutoMonitorSoftwareTraffic)
                await monitor.StartAsync();
        }
    }
    #endregion
}
