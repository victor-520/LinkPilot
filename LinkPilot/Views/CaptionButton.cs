using System.Windows;
using System.Windows.Controls;

namespace LinkPilot;

public static class CaptionButton
{
    #region Field
    public static readonly DependencyProperty ActionProperty = DependencyProperty.RegisterAttached(
        "Action",
        typeof(CaptionAction),
        typeof(CaptionButton),
        new PropertyMetadata(CaptionAction.None, OnActionChanged)
    );
    #endregion


    #region 标题栏按钮
    public static CaptionAction GetAction(Button button) =>
        (CaptionAction)button.GetValue(ActionProperty);

    public static void SetAction(Button button, CaptionAction value) =>
        button.SetValue(ActionProperty, value);

    private static void OnActionChanged(
        DependencyObject sender,
        DependencyPropertyChangedEventArgs e
    )
    {
        if (sender is not Button button)
            return;

        button.Click -= OnClick;
        if ((CaptionAction)e.NewValue != CaptionAction.None)
            button.Click += OnClick;
    }

    private static void OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || Window.GetWindow(button) is not Window window)
            return;

        switch (GetAction(button))
        {
            case CaptionAction.Minimize:
                SystemCommands.MinimizeWindow(window);
                break;
            case CaptionAction.ToggleMaximize:
                if (window.WindowState == WindowState.Maximized)
                    SystemCommands.RestoreWindow(window);
                else
                    SystemCommands.MaximizeWindow(window);
                break;
            case CaptionAction.Close:
                SystemCommands.CloseWindow(window);
                break;
        }
    }
    #endregion
}

public enum CaptionAction
{
    None,
    Minimize,
    ToggleMaximize,
    Close,
}
