using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace LinkPilot;

/// <summary>
/// 仅在显式 UI 检查模式运行真实窗口的非提权检查，保存截图及环境；不操作网络规则或启动软件采集
/// </summary>
internal static class UiSmokeChecks
{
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
            !vm.SessionConnected && vm.SessionState.Contains("未启用"),
            "普通权限启动保持控制会话未启用"
        );
        Require(!vm.SoftwareTraffic.IsRunning, "UI 检查不启动管理员软件采集");
        foreach (var filter in new[] { "全部软件", "正在运行", "未限制", "已阻止" })
        {
            vm.SetFilter.Execute(filter);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var buttons = Descendants<Button>(window)
                .Where(x => x.Command == vm.SetFilter)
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
        vm.Filter = "全部软件";
        var count = vm.AppsView.Cast<AppRow>().Count();
        vm.Search = "__LinkPilot_no_match_870cb81c__";
        Require(vm.AppsView.IsEmpty, "网络软件搜索无匹配");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Capture("network-no-match");
        vm.Search = "";
        Require(vm.AppsView.Cast<AppRow>().Count() == count, "清空搜索恢复软件集合");
        if (vm.Apps.FirstOrDefault(x => x.CanExpand) is { } group)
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
            ReferenceEquals(exclusiveItem.Command, vm.Exclusive)
                && ReferenceEquals(exclusiveItem.CommandParameter, more.DataContext),
            "独占菜单绑定现有命令及正确软件，未执行命令"
        );
        Capture("network-menu", menu);
        menu.IsOpen = false;
        foreach (var size in new[] { (1440d, 900d), (1280d, 800d), (1050d, 650d) })
        {
            await SetSize(size.Item1, size.Item2);
            var grid = (DataGrid)window.FindName("SoftwareGrid");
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
            vm.Page = "流量统计";
            vm.TrafficPage = "软件流量";
            await SetSize(1536, 1024);
            Require(!vm.SoftwareTraffic.IsRunning, "切换流量页不启动监测");
            Require(
                ((FrameworkElement)window.FindName("SoftwareTrafficView")).IsVisible
                    && !((FrameworkElement)window.FindName("MachineTrafficView")).IsVisible,
                "软件页签实际可视树互斥"
            );
            Require(vm.SoftwareTraffic.MonitorLabel == "未开启", "未开启监测标签");
            Require(!vm.SoftwareTraffic.Stop.CanExecute(null), "未开启时停止命令禁用");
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
            vm.SoftwareTraffic.Rows.Add(testRow);
            vm.SoftwareTraffic.Rows.Add(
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
            vm.SoftwareTraffic.Search = "SAMPLE.EXE";
            Require(
                vm.SoftwareTraffic.RowsView.Cast<SoftwareTrafficRow>().Single() == testRow,
                "受控行：流量路径搜索忽略大小写并与有流量筛选求交集"
            );
            vm.SoftwareTraffic.Search = "__none__";
            Require(vm.SoftwareTraffic.RowsView.IsEmpty, "受控行：流量搜索无匹配");
            vm.SoftwareTraffic.Search = "";
            vm.SoftwareTraffic.ShowOnlyActive = false;
            Require(
                vm.SoftwareTraffic.RowsView.Cast<SoftwareTrafficRow>().Count() == 2,
                "受控行：关闭筛选显示全部行"
            );
            testRow.Stop();
            Require(
                testRow.Upload == "—" && testRow.Download == "—" && testRow.TotalBytes == 3072,
                "受控行：停止清除速率但保留累计"
            );
            vm.SoftwareTraffic.Rows.Clear();
            vm.SoftwareTraffic.ShowOnlyActive = true;
            vm.SetTrafficPage.Execute("整机流量");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Require(
                vm.MachineTrafficVisibility == Visibility.Visible
                    && vm.SoftwareTrafficVisibility == Visibility.Collapsed,
                "整机页签仅改变可见性"
            );
            Require(
                ((FrameworkElement)window.FindName("MachineTrafficView")).IsVisible
                    && !((FrameworkElement)window.FindName("SoftwareTrafficView")).IsVisible,
                "整机页签实际可视树互斥"
            );
            Capture("traffic-machine");
            vm.SetTrafficPage.Execute("软件流量");
            await SetSize(1050, 650);
            Require(
                ((DataGrid)window.FindName("TrafficGrid")).ActualHeight >= 154,
                "低高度流量表保留最小可用高度"
            );
            Capture("traffic-1050x650");
            Require(
                !vm.SoftwareTraffic.IsRunning && !vm.SessionConnected,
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
}
