using System.Windows;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace LinkPilot;

public sealed class TrafficStatisticsViewModel : ObservableObject
{
    #region Prop
    private string trafficPage = "累计消耗";

    public string TrafficPage
    {
        get => trafficPage;
        set
        {
            if (!SetProperty(ref trafficPage, value))
                return;

            OnPropertyChanged(nameof(SoftwareTrafficVisibility));
            OnPropertyChanged(nameof(MachineTrafficVisibility));
        }
    }

    public Visibility SoftwareTrafficVisibility =>
        TrafficPage == "软件流量" ? Visibility.Visible : Visibility.Collapsed;

    public Visibility MachineTrafficVisibility =>
        TrafficPage == "整机流量" ? Visibility.Visible : Visibility.Collapsed;

    public TrafficViewModel Traffic { get; }
    public SoftwareTrafficViewModel SoftwareTraffic { get; }
    public AnalyticsModel Analytics { get; }
    public ICommand SetTrafficPage { get; }
    #endregion

    #region Ctor
    internal TrafficStatisticsViewModel(
        TrafficViewModel traffic,
        SoftwareTrafficViewModel softwareTraffic,
        AnalyticsModel analytics
    )
    {
        Traffic = traffic;
        SoftwareTraffic = softwareTraffic;
        Analytics = analytics;
        SetTrafficPage = new RelayCommand<string>(target => TrafficPage = target ?? "软件流量");
    }
    #endregion
}
