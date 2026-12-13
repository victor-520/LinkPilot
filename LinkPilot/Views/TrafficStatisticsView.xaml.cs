using System.Windows;
using System.Windows.Controls;

namespace LinkPilot;

public partial class TrafficStatisticsView : UserControl
{
    #region Field
    /// <summary>
    /// 进入短布局前的说明区域显示状态
    /// </summary>
    private bool? explanationBeforeShortLayout;
    #endregion

    #region Ctor
    public TrafficStatisticsView() => InitializeComponent();
    #endregion

    #region 响应式布局
    internal void UpdateLayoutForWindow(bool compact, bool shortWindow, bool wasShort)
    {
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
        MainWindow.SetColumnWidth(TrafficUploadColumn, compact ? 128 : 184);
        MainWindow.SetColumnWidth(TrafficDownloadColumn, compact ? 128 : 184);
        MainWindow.SetColumnWidth(TrafficSentColumn, compact ? 144 : 200);
        MainWindow.SetColumnWidth(TrafficReceivedColumn, compact ? 144 : 200);
        TrafficNameColumn.MinWidth = compact ? 250 : 280;
    }
    #endregion
}
