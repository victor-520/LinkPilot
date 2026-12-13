using System.Windows;
using System.Windows.Controls;

namespace LinkPilot;

public partial class NetworkControlView : UserControl
{
    #region Ctor
    public NetworkControlView() => InitializeComponent();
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
    internal void UpdateLayoutForWindow(bool compact, bool shortWindow)
    {
        var visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        UploadColumn.Visibility = visibility;
        DownloadColumn.Visibility = visibility;
        MainWindow.SetColumnWidth(RunningColumn, compact ? 112 : 128);
        MainWindow.SetColumnWidth(PermissionColumn, compact ? 136 : 160);
        MainWindow.SetColumnWidth(ActionsColumn, compact ? 220 : 240);
        SoftwareColumn.MinWidth = compact ? 250 : 260;
        NetworkSearch.Width = compact ? 240 : 320;
        NetworkPolicyHint.Visibility = visibility;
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
    }
    #endregion
}
