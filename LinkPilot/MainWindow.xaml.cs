using System.ComponentModel;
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
    private readonly Forms.NotifyIcon tray;

    private readonly System.Drawing.Icon trayIcon;

    private readonly Forms.ContextMenuStrip trayMenu;

    private bool exitRequested;

    private bool? explanationBeforeShortLayout;
    private FloatingTrafficWindow? floatingWindow;
    private WindowState restoredState = WindowState.Normal;
    #endregion

    #region Prop
    public static readonly DependencyProperty IsCompactProperty = DependencyProperty.Register(
        nameof(IsCompact),
        typeof(bool),
        typeof(MainWindow),
        new PropertyMetadata(false)
    );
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

    public bool IsShort
    {
        get => (bool)GetValue(IsShortProperty);
        private set => SetValue(IsShortProperty, value);
    }
    #endregion

    #region Ctor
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
    internal void ExitApplication()
    {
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

    #region 行操作菜单
    /// <summary>
    /// 为鼠标与键盘共用行菜单入口，保留当前软件和主视图命令上下文
    /// </summary>
    private void OpenRowMenu(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.IsOpen = true;
        }
    }
    #endregion

    #region 响应式布局
    private static void SetColumnWidth(DataGridColumn column, double width)
    {
        column.MinWidth = Math.Min(column.MinWidth, width);
        column.MaxWidth = Math.Max(column.MaxWidth, width);
        column.Width = width;
        column.MinWidth = width;
        column.MaxWidth = width;
    }

    /// <summary>
    /// 关闭与最小化共用同一小窗，绑定现有整机统计且保留拖动位置
    /// </summary>
    private void ShowFloatingWindow()
    {
        if (exitRequested || Dispatcher.HasShutdownStarted || DataContext is not MainViewModel vm)
            return;
        floatingWindow ??= new FloatingTrafficWindow(vm.Traffic, RestoreFromTray, ExitApplication);
        floatingWindow.Show();
    }

    /// <summary>
    /// 在实际窗口宽高变化后只调整展示列和说明区域，低高度优先保留表格与操作
    /// </summary>
    private void UpdateResponsiveLayout()
    {
        if (UploadColumn == null || DownloadColumn == null)
            return;
        var compact = ActualWidth < 1380;
        var shortWindow = ActualHeight < 800;
        var wasShort = IsShort;
        IsCompact = compact;
        IsShort = shortWindow;
        var visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        UploadColumn.Visibility = visibility;
        DownloadColumn.Visibility = visibility;
        SetColumnWidth(RunningColumn, compact ? 112 : 128);
        SetColumnWidth(PermissionColumn, compact ? 136 : 160);
        SetColumnWidth(ActionsColumn, compact ? 220 : 240);
        SoftwareColumn.MinWidth = compact ? 250 : 260;
        NetworkSearch.Width = compact ? 240 : 320;
        MainContent.Margin = shortWindow
            ? new Thickness(24, 16, 24, 16)
            : new Thickness(24, 24, 24, 16);
        NetworkPolicyHint.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        SummaryCells.Columns =
            shortWindow ? 2
            : compact ? 2
            : 5;
        SummaryUpload.Visibility = shortWindow ? Visibility.Collapsed : Visibility.Visible;
        SummaryDownload.Visibility = shortWindow ? Visibility.Collapsed : Visibility.Visible;
        SummaryTraffic.Visibility = shortWindow ? Visibility.Collapsed : Visibility.Visible;
        SummaryScope.Visibility = shortWindow ? Visibility.Collapsed : Visibility.Visible;
        SummaryDetails.Visibility = shortWindow ? Visibility.Visible : Visibility.Collapsed;
        NetworkSummary.MinHeight = shortWindow ? 40 : 56;
        NetworkSummary.Padding = shortWindow
            ? new Thickness(12, 4, 12, 4)
            : new Thickness(16, 10, 16, 10);
        MonitorCard.MinHeight = shortWindow ? 0 : 176;
        MonitorCard.Padding = shortWindow ? new Thickness(16, 12, 16, 12) : new Thickness(24);
        MonitorScope.Visibility = shortWindow ? Visibility.Collapsed : Visibility.Visible;
        MonitorPurpose.Visibility = shortWindow ? Visibility.Collapsed : Visibility.Visible;
        TrafficWarning.Visibility = shortWindow ? Visibility.Collapsed : Visibility.Visible;
        StartMonitorButton.Height = shortWindow ? 40 : 48;
        StopMonitorButton.Height = shortWindow ? 40 : 48;
        if (shortWindow && !wasShort)
        {
            explanationBeforeShortLayout = TrafficExplanation.IsExpanded;
            TrafficExplanation.IsExpanded = false;
        }
        else if (!shortWindow && wasShort && explanationBeforeShortLayout is { } expanded)
        {
            TrafficExplanation.IsExpanded = expanded;
            explanationBeforeShortLayout = null;
        }
        SetColumnWidth(TrafficUploadColumn, compact ? 128 : 184);
        SetColumnWidth(TrafficDownloadColumn, compact ? 128 : 184);
        SetColumnWidth(TrafficSentColumn, compact ? 144 : 200);
        SetColumnWidth(TrafficReceivedColumn, compact ? 144 : 200);
        TrafficNameColumn.MinWidth = compact ? 250 : 280;
    }

    /// <summary>
    /// 窄窗口优先保留软件身份和操作；实时列可在流量统计页查看
    /// </summary>
    private void WindowSizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateResponsiveLayout();
    #endregion
}
