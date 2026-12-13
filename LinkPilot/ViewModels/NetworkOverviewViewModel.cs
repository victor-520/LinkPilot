using System.Windows.Input;

namespace LinkPilot;

public sealed class NetworkOverviewViewModel(
    TrafficViewModel traffic,
    SoftwareTrafficViewModel softwareTraffic,
    AnalyticsModel analytics,
    ICommand navigate
)
{
    #region Prop
    public TrafficViewModel Traffic { get; } = traffic;
    public SoftwareTrafficViewModel SoftwareTraffic { get; } = softwareTraffic;
    public AnalyticsModel Analytics { get; } = analytics;
    public ICommand Navigate { get; } = navigate;
    #endregion
}
