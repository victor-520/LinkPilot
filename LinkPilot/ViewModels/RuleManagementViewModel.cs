using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace LinkPilot;

public sealed class RuleManagementViewModel : ObservableObject
{
    #region Field
    private readonly NetworkControlViewModel networkControl;
    #endregion

    #region Prop
    public string PageInfo => networkControl.RuleDetails;
    #endregion

    #region Ctor
    internal RuleManagementViewModel(NetworkControlViewModel networkControl)
    {
        this.networkControl = networkControl;
        PropertyChangedEventManager.AddHandler(
            networkControl,
            OnRuleDetailsChanged,
            nameof(NetworkControlViewModel.RuleDetails)
        );
    }
    #endregion

    #region 规则状态
    private void OnRuleDetailsChanged(object? sender, PropertyChangedEventArgs e) =>
        OnPropertyChanged(nameof(PageInfo));
    #endregion
}
