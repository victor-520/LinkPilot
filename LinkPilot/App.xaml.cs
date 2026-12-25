using System.Windows;
using LinkPilot.Core;

namespace LinkPilot;

/// <summary>
/// 管理应用启动、单实例激活和退出时的资源清理
/// </summary>
public partial class App : Application
{
    #region Field
    /// <summary>
    /// 当前用户会话中的单实例协调器
    /// </summary>
    private SingleInstance? instance;
    #endregion


    #region Override Application
    /// <inheritdoc />
    protected override void OnExit(ExitEventArgs e)
    {
        instance?.Dispose();
        base.OnExit(e);
    }

    /// <summary>
    /// 初始化单实例保护、主窗口和启动恢复流程
    /// </summary>
    /// <param name="e">启动事件参数和命令行参数</param>
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (
            e.Args.Length == 3
            && e.Args[0] == "--traffic-broker"
            && int.TryParse(e.Args[2], out var trafficParent)
        )
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            await ProcessTrafficChannel.RunBrokerAsync(e.Args[1], trafficParent);
            Shutdown();
            return;
        }
        if (e.Args.Length == 3 && e.Args[0] == "--broker" && int.TryParse(e.Args[2], out var pid))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            await ControlChannel.RunBrokerAsync(e.Args[1], pid);
            Shutdown();
            return;
        }
        try
        {
            instance = new SingleInstance();
            if (!instance.TryAcquire())
            {
                Shutdown();
                return;
            }
        }
        catch (Exception error)
        {
            MessageBox.Show(
                "无法检查软件是否已运行，为避免重复启动已退出：" + error.Message,
                "LinkPilot",
                MessageBoxButton.OK,
                MessageBoxImage.Error
            );
            Shutdown();
            return;
        }
        // 真实回环测试单独落盘，不将人为生成的流量混入用户历史。
        var vm = e.Args is ["--smoke-traffic", var capture]
            ? new MainViewModel(capture + ".history-" + Guid.NewGuid().ToString("N"))
            : new MainViewModel();
        var window = new MainWindow { DataContext = vm };
        MainWindow = window;
        if (!e.Args.Any(arg => arg.StartsWith("--", StringComparison.Ordinal)))
        {
            var stop = new CancellationTokenSource();
            window.Closed += (_, _) => stop.Cancel();
            _ = NetworkRecoveryLog.ObserveAsync(() => vm.NetworkControl.Mode, stop.Token);
        }
        window.Closed += (_, _) => vm.Dispose();
        window.Show();
        instance.Listen(() =>
        {
            if (Dispatcher.HasShutdownStarted)
                return;
            Dispatcher.BeginInvoke(
                new Action(() =>
                {
                    if (Dispatcher.HasShutdownStarted || !window.IsLoaded)
                        return;
                    window.RestoreFromTray();
                })
            );
        });
        if (e.Args.Length == 2 && e.Args[0] == "--floating-check")
        {
            try
            {
                await FloatingWindowChecks.RunAsync(window, vm, e.Args[1]);
            }
            catch (Exception error)
            {
                System.IO.Directory.CreateDirectory(e.Args[1]);
                await System.IO.File.WriteAllTextAsync(
                    System.IO.Path.Combine(e.Args[1], "failure.txt"),
                    error.ToString()
                );
                Environment.ExitCode = 1;
            }
            finally
            {
                window.ExitApplication();
            }
            return;
        }
        if (e.Args.Length == 0)
        {
            _ = window.CheckForUpdatesAsync();
            await vm.InitializeAsync();
            return;
        }
        await vm.NetworkControl.RefreshAsync();
        if (e.Args.Length == 2 && e.Args[0] is "--ui-check" or "--ui-check-a")
        {
            try
            {
                await UiSmokeChecks.RunAsync(window, vm, e.Args[1], e.Args[0] == "--ui-check-a");
            }
            catch (Exception error)
            {
                System.IO.Directory.CreateDirectory(e.Args[1]);
                await System.IO.File.WriteAllTextAsync(
                    System.IO.Path.Combine(e.Args[1], "failure.txt"),
                    error.ToString()
                );
                Environment.ExitCode = 1;
            }
            finally
            {
                window.ExitApplication();
            }
            return;
        }
        if (e.Args.Length == 2 && e.Args[0] is "--smoke" or "--smoke-traffic")
        {
            try
            {
                List<string> report = [];
                foreach (
                    var page in new[] { "网络概览", "网络控制", "流量统计", "规则管理", "设置" }
                )
                {
                    vm.Navigate.Execute(page);
                    await System.Windows.Threading.Dispatcher.Yield(
                        System.Windows.Threading.DispatcherPriority.ApplicationIdle
                    );
                    var selected = Descendants<System.Windows.Controls.Button>(window)
                        .Where(x => x.Command == vm.Navigate)
                        .Where(x =>
                            x.Background is System.Windows.Media.SolidColorBrush brush
                            && brush.Color == System.Windows.Media.Color.FromRgb(0x11, 0x54, 0xA0)
                        )
                        .ToArray();
                    if (selected.Length != 1 || selected[0].CommandParameter?.ToString() != page)
                        throw new InvalidOperationException("导航选中样式未跟随页面：" + page);
                    report.Add("PASS 导航选中样式：" + page);
                }
                vm.Page = "流量统计";
                if (e.Args[0] == "--smoke-traffic")
                {
                    await vm.TrafficStatistics.SoftwareTraffic.StartAsync(smoke: true);
                    if (!vm.TrafficStatistics.SoftwareTraffic.IsRunning)
                        throw new InvalidOperationException(
                            vm.TrafficStatistics.SoftwareTraffic.State
                        );
                    await GenerateSmokeTrafficAsync();
                    SoftwareTrafficRow? own = null;
                    for (var i = 0; i < 16; i++)
                    {
                        await Task.Delay(500);
                        own = vm.TrafficStatistics.SoftwareTraffic.Rows.FirstOrDefault(x =>
                            string.Equals(
                                x.Path,
                                Environment.ProcessPath,
                                StringComparison.OrdinalIgnoreCase
                            )
                            && x.TotalBytes > 0
                        );
                        if (own != null && own.TotalRate > 0)
                            break;
                    }
                    if (own == null || own.TotalRate <= 0)
                        throw new InvalidOperationException(
                            "真实窗口未显示本程序的非零收发速率和累计。"
                        );
                    await System.Windows.Threading.Dispatcher.Yield(
                        System.Windows.Threading.DispatcherPriority.ApplicationIdle
                    );
                    var visible = vm
                        .TrafficStatistics.SoftwareTraffic.RowsView.Cast<SoftwareTrafficRow>()
                        .ToArray();
                    if (
                        visible.Length == 0
                        || visible.Any(x => !x.HasTraffic)
                        || !visible.Contains(own)
                    )
                        throw new InvalidOperationException("有流量软件没有进入默认可见列表。");
                    if (
                        visible
                            .Zip(visible.Skip(1))
                            .Any(pair => pair.First.TotalRate < pair.Second.TotalRate)
                    )
                        throw new InvalidOperationException("软件流量默认排序未随实时数据更新。");
                    report.Add(
                        $"PASS 真实窗口数据链路：{visible.Length} 款有流量；本程序上传 {own.Upload}、下载 {own.Download}、累计收发 {own.TotalBytes} B"
                    );
                    if (
                        !vm.Overview.Analytics.Rows.Any(x =>
                            x.Id == own.Id
                            && x.Bytes == own.TotalBytes
                            && x.Parts.Sum(part => part.Bytes) == own.TotalBytes
                        )
                    )
                        throw new InvalidOperationException("累计消耗与真实采集组件字节不一致。");
                    report.Add("PASS 真实采集与累计排行、组件合计一致");
                    report.Add(vm.TrafficStatistics.SoftwareTraffic.Coverage);
                    vm.TrafficStatistics.SoftwareTraffic.ShowOnlyActive = false;
                    if (
                        vm.TrafficStatistics.SoftwareTraffic.RowsView.Cast<SoftwareTrafficRow>()
                            .Count() != vm.TrafficStatistics.SoftwareTraffic.Rows.Count
                    )
                        throw new InvalidOperationException("关闭筛选后未显示全部软件。");
                    vm.TrafficStatistics.SoftwareTraffic.ShowOnlyActive = true;
                    report.Add("PASS 有流量筛选与全部软件切换");
                }
                else
                    await Task.Delay(2200);
                await System.Windows.Threading.Dispatcher.Yield(
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle
                );
                SaveSmokeScreenshot(window, e.Args[1]);
                if (e.Args[0] == "--smoke-traffic")
                {
                    var total = vm.Overview.Analytics.Rows.Sum(x => x.Bytes);
                    await vm.TrafficStatistics.SoftwareTraffic.StopAsync();
                    if (
                        total > vm.Overview.Analytics.Rows.Sum(x => x.Bytes)
                        || vm.Overview.Analytics.Rows.Any(x => x.Speed != "—" || x.Spark != null)
                    )
                        throw new InvalidOperationException(
                            "停止后累计排行发生变化或仍保留旧速率。"
                        );
                    if (
                        vm.TrafficStatistics.SoftwareTraffic.IsRunning
                        || vm.TrafficStatistics.SoftwareTraffic.Rows.Any(x =>
                            x.Upload != "—" || x.Download != "—"
                        )
                    )
                        throw new InvalidOperationException("停止监测后仍显示旧实时速率。");
                    report.Add("PASS 停止监测后保留累计并清除旧速率");
                }
                var restoredState = window.WindowState;
                window.WindowState = WindowState.Minimized;
                if (window.IsVisible || !window.IsLoaded)
                    throw new InvalidOperationException("最小化未隐藏到托盘。");
                window.RestoreFromTray();
                if (!window.IsVisible || window.WindowState != restoredState)
                    throw new InvalidOperationException("最小化后未恢复原窗口状态。");
                window.Close();
                if (window.IsVisible || !window.IsLoaded)
                    throw new InvalidOperationException("关闭窗口未隐藏到托盘。");
                window.RestoreFromTray();
                if (!window.IsVisible || window.WindowState != restoredState)
                    throw new InvalidOperationException("关闭隐藏后未恢复原窗口状态。");
                report.Add("PASS 最小化和关闭隐藏到托盘，并恢复原窗口状态");
                await System.IO.File.WriteAllLinesAsync(e.Args[1] + ".txt", report);
            }
            catch (Exception error)
            {
                await System.IO.File.WriteAllTextAsync(e.Args[1] + ".txt", "FAIL " + error);
                Environment.ExitCode = 1;
            }
            finally
            {
                window.ExitApplication();
            }
        }
    }
    #endregion


    #region UI 烟雾辅助
    /// <summary>
    /// 在已有离屏冒烟模式中校验实际 WPF 导航控件，避免仅检查视图模型状态
    /// </summary>
    /// <typeparam name="T">要查找的可视树元素类型</typeparam>
    /// <param name="parent">开始遍历的界面元素</param>
    /// <returns>可视树中匹配类型的后代元素</returns>
    private static IEnumerable<T> Descendants<T>(DependencyObject parent)
        where T : DependencyObject
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
                yield return match;
            foreach (var descendant in Descendants<T>(child))
                yield return descendant;
        }
    }

    /// <summary>
    /// 仅在显式流量冒烟模式下生成本机回环收发，验证实际窗口中的非零流量
    /// </summary>
    /// <returns>表示本机回环收发完成的任务</returns>
    private static async Task GenerateSmokeTrafficAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        using var client = new System.Net.Sockets.TcpClient();
        var accept = listener.AcceptTcpClientAsync(timeout.Token);
        await client.ConnectAsync(
            System.Net.IPAddress.Loopback,
            ((System.Net.IPEndPoint)listener.LocalEndpoint).Port,
            timeout.Token
        );
        using var server = await accept;
        var payload = new byte[128 * 1024];
        var send = client.GetStream().WriteAsync(payload, timeout.Token);
        await server.GetStream().ReadExactlyAsync(payload, timeout.Token);
        await send;
        send = server.GetStream().WriteAsync(payload, timeout.Token);
        await client.GetStream().ReadExactlyAsync(payload, timeout.Token);
        await send;
    }

    /// <summary>
    /// 使用真实窗口内容渲染截图，不依赖远程桌面捕获能力
    /// </summary>
    /// <param name="window">待渲染截图的主窗口</param>
    /// <param name="path">PNG 截图输出路径</param>
    private static void SaveSmokeScreenshot(MainWindow window, string path)
    {
        window.UpdateLayout();
        var content = (FrameworkElement)window.Content;
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
            (int)content.ActualWidth,
            (int)content.ActualHeight,
            96,
            96,
            System.Windows.Media.PixelFormats.Pbgra32
        );
        bitmap.Render(content);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var file = System.IO.File.Create(path);
        encoder.Save(file);
    }
    #endregion
}
