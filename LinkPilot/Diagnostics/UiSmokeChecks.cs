using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LinkPilot.Core;

namespace LinkPilot;

/// <summary>
/// 仅在显式 UI 检查模式运行真实窗口的非提权检查，保存截图及环境；不操作网络规则或启动软件采集
/// </summary>
internal static class UiSmokeChecks
{
    #region UI 烟雾检查
    /// <summary>
    /// 在显式 UI 检查模式下验证窗口布局、导航和流量显示并保存报告
    /// </summary>
    /// <param name="window">待检查的已显示主窗口</param>
    /// <param name="vm">窗口使用的主视图模型</param>
    /// <param name="directory">保存检查报告和截图的目录</param>
    /// <param name="firstBatch">是否执行首次布局检查批次</param>
    /// <returns>表示界面检查完成的任务</returns>
    internal static async Task RunAsync(
        MainWindow window,
        MainViewModel vm,
        string directory,
        bool firstBatch
    )
    {
        Directory.CreateDirectory(directory);
        List<string> report = [];
        var dpi = VisualTreeHelper.GetDpi(window);
        report.Add(
            $"OS={Environment.OSVersion}; DPI={dpi.PixelsPerInchX}/{dpi.PixelsPerInchY}; WorkArea={SystemParameters.WorkArea}"
        );
        report.Add(
            "Screenshots: actual WPF client content rendered at current DPI; excludes native caption and separate popup windows. Reference PNG DPI is unknown."
        );
        void Require(bool condition, string name)
        {
            if (!condition)
                throw new InvalidOperationException(name);
            report.Add("PASS " + name);
        }
        async Task SetSize(double width, double height)
        {
            window.Width = Math.Min(width, SystemParameters.WorkArea.Width);
            window.Height = Math.Min(height, SystemParameters.WorkArea.Height);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
        }
        void Capture(string name, FrameworkElement? target = null)
        {
            var content = target ?? (FrameworkElement)window.Content;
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
            using var stream = File.Create(Path.Combine(directory, name + ".png"));
            encoder.Save(stream);
            report.Add(
                $"CAPTURE {name}: Window={window.ActualWidth:0.##}x{window.ActualHeight:0.##} DIP; Client={content.ActualWidth:0.##}x{content.ActualHeight:0.##} DIP; PNG={bitmap.PixelWidth}x{bitmap.PixelHeight}px"
            );
        }
        vm.Page = "网络控制";
        await SetSize(1536, 1024);
        Require(
            !vm.NetworkControl.SessionConnected
                && vm.NetworkControl.SessionState.Contains("未启用"),
            "普通权限启动保持控制会话未启用"
        );
        Require(!vm.TrafficStatistics.SoftwareTraffic.IsRunning, "UI 检查不启动管理员软件采集");
        foreach (var filter in new[] { "全部软件", "正在运行", "未限制", "已阻止" })
        {
            vm.NetworkControl.SetFilter.Execute(filter);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var buttons = Descendants<Button>(window)
                .Where(x => x.Command == vm.NetworkControl.SetFilter)
                .ToArray();
            var selected = buttons
                .Where(x =>
                    x.Foreground is SolidColorBrush b && b.Color == Color.FromRgb(0x3D, 0xB5, 0xFF)
                )
                .ToArray();
            Require(
                selected.Length == 1 && selected[0].CommandParameter?.ToString() == filter,
                "筛选选中样式：" + filter
            );
        }
        vm.NetworkControl.Filter = "全部软件";
        var count = vm.NetworkControl.AppsView.Cast<AppRow>().Count();
        vm.NetworkControl.Search = "__LinkPilot_no_match_870cb81c__";
        Require(vm.NetworkControl.AppsView.IsEmpty, "网络软件搜索无匹配");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Capture("network-no-match");
        vm.NetworkControl.Search = "";
        Require(vm.NetworkControl.AppsView.Cast<AppRow>().Count() == count, "清空搜索恢复软件集合");
        if (vm.NetworkControl.Apps.FirstOrDefault(x => x.CanExpand) is { } group)
        {
            group.IsExpanded = true;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Require(group.IsExpanded && group.Components.Count > 1, "软件组件可展开且保留归组");
            group.IsExpanded = false;
        }
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Capture("network-wide");
        var more = Descendants<Button>(window)
            .First(x => x.ContextMenu != null && x.DataContext is AppRow);
        more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var menu = more.ContextMenu!;
        Require(
            menu.IsOpen && ReferenceEquals(menu.DataContext, more.DataContext),
            "行菜单关联触发软件"
        );
        var exclusiveItem = (MenuItem)menu.Items[0];
        Require(
            ReferenceEquals(exclusiveItem.Command, vm.NetworkControl.Exclusive)
                && ReferenceEquals(exclusiveItem.CommandParameter, more.DataContext),
            "独占菜单绑定现有命令及正确软件，未执行命令"
        );
        Capture("network-menu", menu);
        menu.IsOpen = false;
        foreach (var size in new[] { (1440d, 900d), (1280d, 800d), (1050d, 650d) })
        {
            await SetSize(size.Item1, size.Item2);
            var grid = window.NetworkControlPage.SoftwareGrid;
            Require(grid.ActualHeight >= 154, $"至少容纳表头和两条主行 {size}");
            Require(grid.Columns[0].ActualWidth >= 250, $"软件名最小列宽 {size}");
            if (window.ActualWidth < 1380)
                Require(
                    grid.Columns[3].Visibility == Visibility.Collapsed
                        && grid.Columns[4].Visibility == Visibility.Collapsed,
                    $"窄窗口收起实时列 {size}"
                );
            Capture($"network-{size.Item1:0}x{size.Item2:0}");
        }
        if (!firstBatch)
        {
            // 使用独立的历史目录和视图模型，避免模拟流量进入用户账本。
            var root = Path.Combine(directory, "fixture-" + Guid.NewGuid().ToString("N"));
            var now = DateTimeOffset.Now;
            using (var fixture = new MainViewModel(root))
            {
                try
                {
                    window.DataContext = fixture;
                    var model = fixture.Overview.Analytics;
                    Require(
                        new UsageRow("tiny") { Share = .00002 }.ShareLabel == "<0.1%",
                        "非零微量占比不误报为零"
                    );
                    var manualPath = Environment.ProcessPath!;
                    await fixture.NetworkControl.AddManualAsync(manualPath);
                    await fixture.NetworkControl.AddManualAsync(manualPath.ToUpperInvariant());
                    Require(
                        new ConfigStore { DirectoryPath = root }
                            .Load()
                            .Manual.Count == 1
                            && fixture.NetworkControl.Apps.Any(a =>
                                a.Components.Any(c => Policy.SamePath(c.Path, manualPath))
                            ),
                        "手动添加程序、重复路径去重和扫描回显"
                    );
                    var keyPath = @"Software\LinkPilot-Check-" + Guid.NewGuid().ToString("N");
                    using (
                        var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                            keyPath,
                            true,
                            Microsoft.Win32.RegistryOptions.Volatile
                        )
                    )
                    {
                        try
                        {
                            StartupSettings.Write(key, true);
                            Require(
                                StartupSettings.Matches(key)
                                    && key.GetValue("LinkPilot") as string
                                        == "\"" + manualPath + "\"",
                                "隔离启动项保存及带空格路径回读"
                            );
                            StartupSettings.Write(key, false);
                            Require(
                                !StartupSettings.Matches(key) && key.GetValue("LinkPilot") == null,
                                "隔离启动项关闭"
                            );
                        }
                        finally
                        {
                            Microsoft.Win32.Registry.CurrentUser.DeleteSubKey(keyPath, false);
                        }
                    }

                    for (int i = 1; i <= 24; i++)
                    {
                        long unit = i * 1024L * 1024;
                        ProcessTrafficCounter[] counters =
                        [
                            new(@"C:\Demo\Browser.exe", unit * 6, unit),
                            new(@"C:\Demo\Update.exe", unit, 0),
                            new(@"C:\Demo\Sync.exe", unit, unit),
                        ];
                        model.Sample(
                            new(true, "", now, i, counters, 0, 0),
                            [
                                new(
                                    "browser",
                                    "示例浏览器",
                                    counters[0].Path,
                                    unit * 7,
                                    unit,
                                    (i % 7 + 1) * 1048576,
                                    1048576,
                                    true
                                )
                                {
                                    Components = [counters[0], counters[1]],
                                },
                                new(
                                    "sync",
                                    "文件同步",
                                    counters[2].Path,
                                    unit,
                                    unit,
                                    1048576,
                                    (i % 3 + 1) * 524288,
                                    true
                                )
                                {
                                    Components = [counters[2]],
                                },
                            ]
                        );
                    }
                    await SetSize(1280, 800);
                    Require(
                        model.Rows.Count == 2
                            && model.Rows[0].Share == .8
                            && model.Rows[0].Parts.Length == 2,
                        "软件排名、占比及组件归组"
                    );
                    await Task.Delay(2200);
                    Require(model.Curve != null, "网卡采样趋势已绘制");
                    Capture("overview");
                    if (fixture.TrafficStatistics.Traffic.Interfaces.Count > 1)
                    {
                        fixture.TrafficStatistics.Traffic.Selected = fixture
                            .TrafficStatistics
                            .Traffic
                            .Interfaces[1];
                        Require(
                            fixture.TrafficStatistics.Traffic.Download == "—"
                                && fixture.TrafficStatistics.Traffic.Total == "0 B"
                                && model.Rows.Count == 2,
                            "切换网卡只重置整机基线"
                        );
                        fixture.TrafficStatistics.Traffic.Selected = fixture
                            .TrafficStatistics
                            .Traffic
                            .Interfaces[0];
                    }
                    fixture.Page = "流量统计";
                    await SetSize(1050, 650);
                    var expand = Descendants<System.Windows.Controls.Primitives.ToggleButton>(
                            window
                        )
                        .First(x => x.Name == "Expand" && x.IsVisible);
                    expand.IsChecked = true;
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    Require(
                        Descendants<TextBlock>(window)
                            .Any(x => x.IsVisible && x.Text == "Update.exe"),
                        "累计表展开组件"
                    );
                    Require(
                        Descendants<TextBlock>(window)
                            .Any(x =>
                                x.IsVisible
                                && x.Text == model.Rows[0].Total
                                && x.Foreground is SolidColorBrush brush
                                && brush.Color.R > 200
                            ),
                        "深色背景累计数值清晰可见"
                    );
                    Capture("usage");
                    var inspect = Descendants<Button>(window)
                        .Single(x =>
                            x.IsVisible
                            && x.Command == model.Inspect
                            && x.CommandParameter == model.Rows[0]
                        );
                    inspect.Command.Execute(inspect.CommandParameter);
                    await SetSize(1280, 800);
                    Require(
                        model.Detail == model.Rows[0] && model.DetailCurve != null,
                        "选中软件详情"
                    );
                    Capture("detail");
                    model.Period = 1;
                    Require(model.Rows.Count == 0 && !model.ShowLive, "昨日不混入今天的实时数据");
                    model.Period = 2;
                    model.Search = "Update.exe";
                    Require(
                        model.Rows.Count == 1 && model.Rows[0].Bytes == 192L * 1024 * 1024,
                        "近七天按组件搜索且累计不重复"
                    );
                }
                finally
                {
                    window.DataContext = vm;
                }
            }
            using (var restored = new MainViewModel(root))
            {
                restored.Overview.Analytics.Period = 3;
                Require(
                    restored.Overview.Analytics.Rows.Sum(x => x.Bytes) == 240L * 1024 * 1024
                        && restored.Overview.Analytics.Rows.All(x => x.Speed == "—"),
                    "重新读取本月历史，保留累计并清除过期速度"
                );
            }
            vm.Page = "流量统计";
            vm.TrafficStatistics.TrafficPage = "软件流量";
            await SetSize(1536, 1024);
            Require(!vm.TrafficStatistics.SoftwareTraffic.IsRunning, "切换流量页不启动监测");
            Require(
                window.TrafficStatisticsPage.SoftwareTrafficView.IsVisible
                    && !window.TrafficStatisticsPage.MachineTrafficView.IsVisible,
                "软件页签实际可视树互斥"
            );
            Require(
                vm.TrafficStatistics.SoftwareTraffic.MonitorLabel == "未开启",
                "未开启监测标签"
            );
            Require(
                !vm.TrafficStatistics.SoftwareTraffic.Stop.CanExecute(null),
                "未开启时停止命令禁用"
            );
            Capture("traffic-software");
            // 受控行仅用于本地过滤/停止快照检查，截图前已清除；不冒充真实采集数据。
            var testRow = new SoftwareTrafficRow(
                new LinkPilot.Core.SoftwareTrafficReading(
                    "ui-check",
                    "UI验证样例",
                    @"C:\UI-Check\sample.exe",
                    2048,
                    1024,
                    20,
                    10,
                    true
                )
            );
            vm.TrafficStatistics.SoftwareTraffic.Rows.Add(testRow);
            vm.TrafficStatistics.SoftwareTraffic.Rows.Add(
                new SoftwareTrafficRow(
                    new LinkPilot.Core.SoftwareTrafficReading(
                        "ui-empty",
                        "无流量样例",
                        @"C:\UI-Check\empty.exe",
                        0,
                        0,
                        0,
                        0,
                        false
                    )
                )
            );
            vm.TrafficStatistics.SoftwareTraffic.Search = "SAMPLE.EXE";
            Require(
                vm.TrafficStatistics.SoftwareTraffic.RowsView.Cast<SoftwareTrafficRow>().Single()
                    == testRow,
                "受控行：流量路径搜索忽略大小写并与有流量筛选求交集"
            );
            vm.TrafficStatistics.SoftwareTraffic.Search = "__none__";
            Require(
                vm.TrafficStatistics.SoftwareTraffic.RowsView.IsEmpty,
                "受控行：流量搜索无匹配"
            );
            vm.TrafficStatistics.SoftwareTraffic.Search = "";
            vm.TrafficStatistics.SoftwareTraffic.ShowOnlyActive = false;
            Require(
                vm.TrafficStatistics.SoftwareTraffic.RowsView.Cast<SoftwareTrafficRow>().Count()
                    == 2,
                "受控行：关闭筛选显示全部行"
            );
            testRow.Stop();
            Require(
                testRow.Upload == "—" && testRow.Download == "—" && testRow.TotalBytes == 3072,
                "受控行：停止清除速率但保留累计"
            );
            vm.TrafficStatistics.SoftwareTraffic.Rows.Clear();
            vm.TrafficStatistics.SoftwareTraffic.ShowOnlyActive = true;
            vm.TrafficStatistics.SetTrafficPage.Execute("整机流量");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Require(
                vm.TrafficStatistics.MachineTrafficVisibility == Visibility.Visible
                    && vm.TrafficStatistics.SoftwareTrafficVisibility == Visibility.Collapsed,
                "整机页签仅改变可见性"
            );
            Require(
                window.TrafficStatisticsPage.MachineTrafficView.IsVisible
                    && !window.TrafficStatisticsPage.SoftwareTrafficView.IsVisible,
                "整机页签实际可视树互斥"
            );
            Capture("traffic-machine");
            vm.TrafficStatistics.SetTrafficPage.Execute("软件流量");
            await SetSize(1050, 650);
            Require(
                window.TrafficStatisticsPage.TrafficGrid.ActualHeight >= 154,
                "低高度流量表保留最小可用高度"
            );
            Capture("traffic-1050x650");
            Require(
                !vm.TrafficStatistics.SoftwareTraffic.IsRunning
                    && !vm.NetworkControl.SessionConnected,
                "全部视图检查后无采集或控制会话"
            );
        }
        foreach (var page in new[] { "规则管理", "设置", "网络控制", "流量统计" })
        {
            vm.Page = page;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Require(
                Descendants<Button>(window)
                    .Count(x =>
                        x.Command == vm.Navigate
                        && x.Background is SolidColorBrush b
                        && b.Color == Color.FromRgb(0x11, 0x54, 0xA0)
                    ) == 1,
                "保留导航选中态：" + page
            );
        }
        await File.WriteAllLinesAsync(Path.Combine(directory, "results.txt"), report);
    }

    /// <summary>
    /// 深度枚举可视树中指定类型的后代元素
    /// </summary>
    /// <typeparam name="T">要查找的依赖对象类型</typeparam>
    /// <param name="parent">开始遍历的父级依赖对象</param>
    /// <returns>可视树中匹配类型的后代元素</returns>
    private static IEnumerable<T> Descendants<T>(DependencyObject parent)
        where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
                yield return match;
            foreach (var item in Descendants<T>(child))
                yield return item;
        }
    }
    #endregion
}
