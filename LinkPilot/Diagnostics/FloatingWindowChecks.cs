using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace LinkPilot;

/// <summary>
/// 显式检查悬浮窗的真实生命周期和数据绑定，不扫描软件、不提权或修改网络规则
/// </summary>
internal static class FloatingWindowChecks
{
    #region 悬浮窗检查
    /// <summary>
    /// 验证隐藏、恢复、累计共享与退出释放，并保存实际控件截图
    /// </summary>
    /// <param name="window">本次检查的主窗口</param>
    /// <param name="vm">主窗口正在使用的视图模型</param>
    /// <param name="directory">检查日志和截图目录</param>
    /// <returns>表示定向窗口检查的任务</returns>
    internal static async Task RunAsync(MainWindow window, MainViewModel vm, string directory)
    {
        Directory.CreateDirectory(directory);
        List<string> report = [];
        void Require(bool condition, string description)
        {
            if (!condition)
                throw new InvalidOperationException(description);
            report.Add("PASS " + description);
        }
        window.Close();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var floating = Application
            .Current.Windows.Cast<Window>()
            .SingleOrDefault(x => x.Title == "LinkPilot · 实时流量" && x.IsVisible);
        Require(
            floating != null && !window.IsVisible && window.IsLoaded,
            "关闭主窗口后显示悬浮窗并保留后台主窗口"
        );
        Require(
            ReferenceEquals(floating!.DataContext, vm.TrafficStatistics),
            "悬浮窗共享整机速率和今日整机进程累计"
        );
        Require(
            floating.Topmost && !floating.ShowInTaskbar && !floating.ShowActivated,
            "悬浮窗置顶、隐藏任务栏入口且显示时不抢焦点"
        );
        var area = SystemParameters.WorkArea;
        Require(
            Math.Abs(floating.Left + floating.ActualWidth - area.Right + 16) < 3
                && Math.Abs(floating.Top + floating.ActualHeight - area.Bottom + 16) < 3,
            "默认位于主屏工作区右下角且避开任务栏"
        );
        var previousUpdate = vm.TrafficStatistics.Traffic.Updated;
        await Task.Delay(2200);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Require(
            vm.TrafficStatistics.Traffic.Updated != "—"
                && vm.TrafficStatistics.Traffic.Updated != previousUpdate,
            "主窗口隐藏期间整机统计持续刷新"
        );
        foreach (
            var item in new[]
            {
                ("UploadValue", vm.TrafficStatistics.Traffic.Upload),
                ("DownloadValue", vm.TrafficStatistics.Traffic.Download),
                ("TotalValue", vm.TrafficStatistics.SoftwareTraffic.MachineTotal),
            }
        )
        {
            var text = (TextBlock)floating.FindName(item.Item1);
            Require(
                text.Text == item.Item2 && text.ActualWidth >= text.DesiredSize.Width - 1,
                item.Item1 + " 显示当前真实数据且没有截断"
            );
        }
        floating.Left -= 80;
        floating.Top -= 60;
        var moved = new Point(floating.Left, floating.Top);
        var content = floating;
        var dpi = VisualTreeHelper.GetDpi(floating);
        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(content.ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(content.ActualHeight * dpi.DpiScaleY),
            dpi.PixelsPerInchX,
            dpi.PixelsPerInchY,
            PixelFormats.Pbgra32
        );
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var stream = File.Create(Path.Combine(directory, "floating.png")))
            encoder.Save(stream);
        window.RestoreFromTray();
        Require(window.IsVisible && !floating.IsVisible, "恢复主窗口时隐藏悬浮窗");
        window.Close();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Require(
            floating.IsVisible
                && floating.Left == moved.X
                && floating.Top == moved.Y
                && Application.Current.Windows.Cast<Window>().Count(x => x.Title == floating.Title)
                    == 1,
            "重复关闭复用同一悬浮窗并保留本次位置"
        );
        window.RestoreFromTray();
        window.WindowState = WindowState.Minimized;
        Require(!window.IsVisible && floating.IsVisible, "最小化到托盘时也显示悬浮窗");
        Require(
            !vm.NetworkControl.SessionConnected && !vm.TrafficStatistics.SoftwareTraffic.IsRunning,
            "检查未启用网络控制或管理员软件采集"
        );
        var closed = false;
        floating.Closed += (_, _) => closed = true;
        window.ExitApplication();
        report.Add(
            $"EXIT Closed={closed}; IsVisible={floating.IsVisible}; IsLoaded={floating.IsLoaded}"
        );
        Require(
            closed
                && !floating.IsVisible
                && !Application.Current.Windows.Cast<Window>().Contains(floating),
            "真正退出时触发关闭事件并从应用窗口集合移除悬浮窗"
        );
        File.WriteAllLines(Path.Combine(directory, "results.txt"), report);
    }
    #endregion
}
