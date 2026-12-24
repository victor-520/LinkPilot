using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace LinkPilot;

/// <summary>
/// 后台流量小窗；复用整机速率与今日整机进程累计，显示时不激活，位置仅在本次运行保留
/// </summary>
public partial class FloatingTrafficWindow : Window
{
    #region Field
    /// <summary>
    /// 用户请求退出应用时调用的操作
    /// </summary>
    private readonly Action exit;

    /// <summary>
    /// 用户请求恢复主窗口时调用的操作
    /// </summary>
    private readonly Action restore;

    /// <summary>
    /// 是否因应用明确退出而关闭浮动窗口
    /// </summary>
    private bool closingForExit;
    #endregion

    #region Ctor
    /// <summary>
    /// 显示整机实时速率和今日整机进程累计
    /// </summary>
    /// <param name="statistics">主窗口共享的流量统计视图模型</param>
    /// <param name="restore">恢复主窗口的操作</param>
    /// <param name="exit">退出应用的操作</param>
    public FloatingTrafficWindow(TrafficStatisticsViewModel statistics, Action restore, Action exit)
    {
        this.restore = restore;
        this.exit = exit;
        InitializeComponent();
        DataContext = statistics;
        var area = SystemParameters.WorkArea;
        Left = Math.Max(area.Left, area.Right - Width - 16);
        Top = Math.Max(area.Top, area.Bottom - Height - 16);
        Loaded += (_, _) => ConstrainToWorkArea();
        SystemEvents.DisplaySettingsChanged += DisplaySettingsChanged;
    }
    #endregion

    #region Override Window
    /// <inheritdoc />
    protected override void OnClosed(EventArgs e)
    {
        SystemEvents.DisplaySettingsChanged -= DisplaySettingsChanged;
        base.OnClosed(e);
    }

    /// <summary>
    /// 普通关闭返回主界面，真正退出则由主窗口统一释放
    /// </summary>
    /// <param name="e">窗口关闭参数</param>
    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!closingForExit && !Dispatcher.HasShutdownStarted)
        {
            e.Cancel = true;
            restore();
        }
    }
    #endregion

    #region 小窗生命周期与交互
    /// <summary>
    /// 应用真正退出时允许关闭，避免普通 Alt+F4 使主界面入口消失
    /// </summary>
    internal void CloseForExit()
    {
        closingForExit = true;
        Close();
    }

    /// <summary>
    /// 查询窗口在屏幕坐标中的矩形边界
    /// </summary>
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    /// <param name="handle">目标窗口句柄</param>
    /// <param name="bounds">接收窗口边界的结构</param>
    /// <returns>查询成功时返回 <see langword="true"/></returns>
    private static extern bool GetWindowRect(IntPtr handle, out NativeRect bounds);

    /// <summary>
    /// 仅修正位置，不改变窗口尺寸、层级或激活状态
    /// </summary>
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    /// <summary>
    /// 设置窗口位置并保留原有大小、层级和激活状态
    /// </summary>
    /// <param name="handle">目标窗口句柄</param>
    /// <param name="after">Z 顺序参考窗口</param>
    /// <param name="x">窗口左边界屏幕坐标</param>
    /// <param name="y">窗口上边界屏幕坐标</param>
    /// <param name="width">窗口宽度</param>
    /// <param name="height">窗口高度</param>
    /// <param name="flags">位置调整标志</param>
    /// <returns>调整成功时返回 <see langword="true"/></returns>
    private static extern bool SetWindowPos(
        IntPtr handle,
        IntPtr after,
        int x,
        int y,
        int width,
        int height,
        uint flags
    );

    /// <summary>
    /// 以物理像素限制到当前显示器工作区，兼容负坐标屏幕和不同缩放比例
    /// </summary>
    private void ConstrainToWorkArea()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || !GetWindowRect(handle, out var bounds))
            return;
        var area = Forms.Screen.FromHandle(handle).WorkingArea;
        var x = Math.Max(
            area.Left,
            Math.Min(bounds.Left, area.Right - (bounds.Right - bounds.Left))
        );
        var y = Math.Max(
            area.Top,
            Math.Min(bounds.Top, area.Bottom - (bounds.Bottom - bounds.Top))
        );
        if (x != bounds.Left || y != bounds.Top)
            SetWindowPos(handle, IntPtr.Zero, x, y, 0, 0, 0x0015);
    }

    /// <summary>
    /// 屏幕拓扑或分辨率改变后将小窗移回仍可见的工作区
    /// </summary>
    private void DisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.HasShutdownStarted)
            Dispatcher.BeginInvoke(
                new Action(() =>
                {
                    if (!closingForExit)
                        ConstrainToWorkArea();
                })
            );
    }

    /// <summary>
    /// 左键拖动整个小窗，双击则共用托盘的主界面恢复入口
    /// </summary>
    private void DragOrRestore(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (e.ClickCount == 2)
        {
            restore();
            return;
        }
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
            ConstrainToWorkArea();
        }
    }

    /// <summary>
    /// 右键菜单复用退出入口，统一释放托盘和采样资源
    /// </summary>
    /// <summary>
    /// 处理浮窗退出按钮操作
    /// </summary>
    private void ExitApplication(object sender, RoutedEventArgs e) => exit();

    /// <summary>
    /// 右键菜单恢复主窗口
    /// </summary>
    private void RestoreMainWindow(object sender, RoutedEventArgs e) => restore();
    #endregion

    #region 嵌套类型
    /// <summary>
    /// Win32 RECT 布局，字段顺序须与原生结构保持一致
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        /// <summary>
        /// 左边界坐标
        /// </summary>
        public int Left;

        /// <summary>
        /// 上边界坐标
        /// </summary>
        public int Top;

        /// <summary>
        /// 右边界坐标
        /// </summary>
        public int Right;

        /// <summary>
        /// 下边界坐标
        /// </summary>
        public int Bottom;
    }
    #endregion
}
