using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Forms = System.Windows.Forms;

namespace LinkPilot;

/// <summary>
/// 主窗口、托盘及悬浮窗生命周期；普通关闭保留后台运行，真正退出时释放资源
/// </summary>
public partial class MainWindow : Window
{
    #region Field
    /// <summary>
    /// 复用 GitHub Release 查询连接，并限制单次等待时间
    /// </summary>
    private static readonly HttpClient updateClient = new() { Timeout = TimeSpan.FromSeconds(8) };

    /// <summary>
    /// 提供通知区域图标和菜单入口
    /// </summary>
    private readonly Forms.NotifyIcon tray;

    /// <summary>
    /// 通知区域图标使用的资源
    /// </summary>
    private readonly System.Drawing.Icon trayIcon;

    /// <summary>
    /// 通知区域图标的快捷操作菜单
    /// </summary>
    private readonly Forms.ContextMenuStrip trayMenu;

    /// <summary>
    /// 是否正在执行明确的应用退出流程
    /// </summary>
    private bool exitRequested;

    /// <summary>正在等待最终归档时阻止重复退出。</summary>
    private bool archiving;

    /// <summary>
    /// 当前主窗口对应的浮动流量窗口
    /// </summary>
    private FloatingTrafficWindow? floatingWindow;

    /// <summary>
    /// 隐藏到通知区域前需要恢复的窗口状态
    /// </summary>
    private WindowState restoredState = WindowState.Normal;
    #endregion

    #region Prop
    /// <summary>
    /// 表示主窗口是否使用紧凑布局的依赖属性
    /// </summary>
    public static readonly DependencyProperty IsCompactProperty = DependencyProperty.Register(
        nameof(IsCompact),
        typeof(bool),
        typeof(MainWindow),
        new PropertyMetadata(false)
    );

    /// <summary>
    /// 表示主窗口是否使用短布局的依赖属性
    /// </summary>
    public static readonly DependencyProperty IsShortProperty = DependencyProperty.Register(
        nameof(IsShort),
        typeof(bool),
        typeof(MainWindow),
        new PropertyMetadata(false)
    );

    /// <summary>
    /// 仅影响列宽和局部排版，不参与采集或网络规则状态
    /// </summary>
    public bool IsCompact
    {
        get => (bool)GetValue(IsCompactProperty);
        private set => SetValue(IsCompactProperty, value);
    }

    /// <summary>
    /// 获取窗口是否处于短布局
    /// </summary>
    public bool IsShort
    {
        get => (bool)GetValue(IsShortProperty);
        private set => SetValue(IsShortProperty, value);
    }
    #endregion

    #region Ctor
    /// <summary>
    /// 初始化主窗口、托盘菜单和自适应布局事件
    /// </summary>
    public MainWindow()
    {
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Loaded += (_, _) => UpdateResponsiveLayout();
        using var iconStream = Application
            .GetResourceStream(new Uri("pack://application:,,,/Assets/AppIcon.ico"))
            .Stream;
        trayIcon = new System.Drawing.Icon(iconStream);
        trayMenu = new Forms.ContextMenuStrip();
        trayMenu.Items.Add("显示主窗口", null, (_, _) => RestoreFromTray());
        trayMenu.Items.Add(new Forms.ToolStripSeparator());
        trayMenu.Items.Add("退出", null, (_, _) => ExitApplication());
        tray = new Forms.NotifyIcon
        {
            Icon = trayIcon,
            Text = "LinkPilot · 联网控制中心",
            ContextMenuStrip = trayMenu,
            Visible = true,
        };
        tray.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
                RestoreFromTray();
        };
    }
    #endregion

    #region Override Window
    /// <inheritdoc />
    protected override void OnClosed(EventArgs e)
    {
        floatingWindow?.CloseForExit();
        floatingWindow = null;
        tray.Visible = false;
        tray.Dispose();
        trayMenu.Dispose();
        trayIcon.Dispose();
        base.OnClosed(e);
    }

    /// <summary>
    /// 根据退出请求决定退出程序或将主窗口隐藏到通知区域
    /// </summary>
    /// <param name="e">可取消的关闭事件参数</param>
    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!exitRequested && !Dispatcher.HasShutdownStarted)
        {
            e.Cancel = true;
            Hide();
            ShowFloatingWindow();
        }
    }

    /// <summary>
    /// 窗口状态变化后同步托盘显示和恢复状态
    /// </summary>
    /// <param name="e">状态变化事件参数</param>
    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized)
        {
            Hide();
            ShowFloatingWindow();
        }
        else
            restoredState = WindowState;
    }
    #endregion

    #region 窗口与托盘生命周期
    /// <summary>
    /// 仅供托盘退出入口和显式冒烟模式结束应用，触发既有资源释放流程
    /// </summary>
    internal async void ExitApplication()
    {
        if (exitRequested || archiving)
            return;
        archiving = true;
        try
        {
            if (DataContext is MainViewModel vm)
            {
                await vm.TrafficStatistics.SoftwareTraffic.FinishAsync();
                vm.TrafficStatistics.Traffic.CommitForExit();
            }
        }
        catch (Exception error)
        {
            archiving = false;
            RestoreFromTray();
            MessageBox.Show(
                this,
                "流量尚未完成归档，已取消退出。请检查磁盘和服务后重试。\n" + error.Message,
                "LinkPilot",
                MessageBoxButton.OK,
                MessageBoxImage.Warning
            );
            return;
        }
        exitRequested = true;
        floatingWindow?.CloseForExit();
        floatingWindow = null;
        Application.Current.Shutdown();
    }

    /// <summary>
    /// 托盘操作和重复启动共用恢复入口，保留隐藏前的正常或最大化状态
    /// </summary>
    internal void RestoreFromTray()
    {
        var state = restoredState;
        floatingWindow?.Hide();
        Show();
        WindowState = state;
        Activate();
    }

    #endregion

    #region 软件更新
    /// <summary>
    /// 查询最新正式发行版，启动检查只提示可下载的新版
    /// </summary>
    /// <param name="interactive">是否为用户主动检查，需要反馈检查结果</param>
    internal async Task CheckForUpdatesAsync(bool interactive = false)
    {
        if (!SettingsPage.CheckUpdateButton.IsEnabled)
            return;

        SettingsPage.CheckUpdateButton.IsEnabled = false;
        try
        {
            var current = typeof(MainWindow).Assembly.GetName().Version!;
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                "https://api.github.com/repos/victor-520/LinkPilot/releases/latest"
            );
            request.Headers.UserAgent.ParseAdd($"LinkPilot/{current.ToString(3)}");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");

            using var response = await updateClient.SendAsync(request);
            if (!IsVisible || exitRequested || Dispatcher.HasShutdownStarted)
                return;

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                if (interactive)
                    MessageBox.Show(this, "GitHub 暂无正式发行版。", "检查更新");
                return;
            }

            response.EnsureSuccessStatusCode();
            using var release = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var tag = release.RootElement.GetProperty("tag_name").GetString();
            if (
                tag is null
                || !tag.StartsWith('v')
                || !Version.TryParse(tag.AsSpan(1), out var latest)
                || latest.Build < 0
                || latest.Revision >= 0
                || tag != $"v{latest}"
            )
                throw new FormatException("GitHub Release 标签格式无效。");

            if (!IsVisible || exitRequested || Dispatcher.HasShutdownStarted)
                return;

            if (latest.CompareTo(new Version(current.Major, current.Minor, current.Build)) <= 0)
            {
                if (interactive)
                    MessageBox.Show(
                        this,
                        $"当前版本 {current.ToString(3)} 已是最新版本。",
                        "检查更新"
                    );
                return;
            }

            var assetName = $"LinkPilot-{tag}-win-x64.zip";
            var hasPackage = release
                .RootElement.GetProperty("assets")
                .EnumerateArray()
                .Any(asset =>
                    asset.GetProperty("name").GetString() == assetName
                    && asset.GetProperty("state").GetString() == "uploaded"
                );
            if (!hasPackage)
            {
                if (interactive)
                    MessageBox.Show(
                        this,
                        $"发现新版 {latest}，Windows x64 下载包暂不可用。",
                        "检查更新"
                    );
                return;
            }

            if (
                MessageBox.Show(
                    this,
                    $"当前版本 {current.ToString(3)}，发现新版本 {latest}。\n\n是否打开 GitHub 下载页面？",
                    "LinkPilot 更新",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information,
                    MessageBoxResult.No
                ) == MessageBoxResult.Yes
            )
                Process.Start(
                    new ProcessStartInfo(
                        $"https://github.com/victor-520/LinkPilot/releases/tag/{tag}"
                    )
                    {
                        UseShellExecute = true,
                    }
                );
        }
        catch (Win32Exception)
        {
            MessageBox.Show(
                this,
                "无法打开浏览器，请访问 LinkPilot 的 GitHub Releases 页面。",
                "检查更新"
            );
        }
        catch (Exception error)
            when (error
                    is HttpRequestException
                        or OperationCanceledException
                        or JsonException
                        or FormatException
                        or InvalidOperationException
                        or KeyNotFoundException
            )
        {
            if (interactive && IsVisible && !exitRequested && !Dispatcher.HasShutdownStarted)
                MessageBox.Show(this, "暂时无法检查更新，请稍后重试。", "检查更新");
        }
        finally
        {
            SettingsPage.CheckUpdateButton.IsEnabled = true;
        }
    }
    #endregion

    #region 响应式布局
    /// <summary>
    /// 将数据网格列宽设置为固定值
    /// </summary>
    /// <param name="column">待调整的数据网格列</param>
    /// <param name="width">列宽，单位为设备无关像素</param>
    internal static void SetColumnWidth(DataGridColumn column, double width)
    {
        column.MinWidth = Math.Min(column.MinWidth, width);
        column.MaxWidth = Math.Max(column.MaxWidth, width);
        column.Width = width;
        column.MinWidth = width;
        column.MaxWidth = width;
    }

    #endregion

    #region 悬浮窗
    /// <summary>
    /// 关闭与最小化共用同一小窗，共享整机速率和今日整机进程累计并保留拖动位置
    /// </summary>
    private void ShowFloatingWindow()
    {
        if (exitRequested || Dispatcher.HasShutdownStarted || DataContext is not MainViewModel vm)
            return;
        floatingWindow ??= new FloatingTrafficWindow(
            vm.TrafficStatistics,
            RestoreFromTray,
            ExitApplication
        );
        floatingWindow.Show();
    }

    #endregion

    #region 页面布局
    /// <summary>
    /// 在实际窗口宽高变化后只调整展示列和说明区域，低高度优先保留表格与操作
    /// </summary>
    private void UpdateResponsiveLayout()
    {
        if (NetworkControlPage == null || TrafficStatisticsPage == null)
            return;

        var compact = ActualWidth < 1380;
        var shortWindow = ActualHeight < 800;
        var wasShort = IsShort;
        IsCompact = compact;
        IsShort = shortWindow;
        MainContent.Margin = shortWindow
            ? new Thickness(24, 16, 24, 16)
            : new Thickness(24, 24, 24, 16);
        NetworkControlPage.UpdateLayoutForWindow(compact, shortWindow);
        TrafficStatisticsPage.UpdateLayoutForWindow(compact, shortWindow, wasShort);
    }

    /// <summary>
    /// 窄窗口优先保留软件身份和操作；实时列可在流量统计页查看
    /// </summary>
    private void WindowSizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateResponsiveLayout();
    #endregion
}
