using System.Windows;
using System.Windows.Controls;

namespace LinkPilot;

public partial class SettingsView : UserControl
{
    #region Ctor
    public SettingsView() => InitializeComponent();
    #endregion

    #region 软件更新
    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow window)
            await window.CheckForUpdatesAsync(interactive: true);
    }
    #endregion
}
