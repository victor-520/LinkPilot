using System.Windows;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace LinkPilot;

public partial class SettingsViewModel : ObservableObject
{
    #region 自定义事件
    private readonly Action<string> reportStatus;
    #endregion


    #region Field
    /// <summary>
    /// 保存用户偏好设置的注册表路径
    /// </summary>
    private const string PreferencesKey = @"HKEY_CURRENT_USER\Software\LinkPilot";

    /// <summary>
    /// 自动启动软件流量监测偏好的注册表值名称
    /// </summary>
    private const string AutoMonitorValue = "AutoMonitorSoftwareTraffic";

    private readonly SoftwareTrafficViewModel softwareTraffic;
    #endregion


    #region Prop
    private bool startupSettingsAvailable;
    private bool startWithWindows;
    private bool autoMonitorSoftwareTraffic = true;

    /// <summary>
    /// 当前程序是否能够读取和修改登录启动项
    /// </summary>
    public bool StartupSettingsAvailable => startupSettingsAvailable;

    /// <summary>
    /// 修改后立即保存当前用户的登录启动项；失败时回读实际状态并显示错误
    /// </summary>
    public bool StartWithWindows
    {
        get => startWithWindows;
        set
        {
            if (startWithWindows == value || !startupSettingsAvailable)
                return;
            try
            {
                StartupSettings.SetEnabled(value);
                startWithWindows = value;
                reportStatus(
                    value ? "已开启开机自启动，下次登录 Windows 时生效。" : "已关闭开机自启动。"
                );
            }
            catch (Exception error)
            {
                try
                {
                    startWithWindows = StartupSettings.IsEnabled();
                }
                catch
                {
                    startupSettingsAvailable = false;
                    OnPropertyChanged(nameof(StartupSettingsAvailable));
                }
                var message = "开机自启动设置失败：" + error.Message;
                reportStatus(message);
                MessageBox.Show(message, "LinkPilot", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            OnPropertyChanged(nameof(StartWithWindows));
        }
    }

    /// <summary>
    /// 获取或设置是否在程序启动时自动开启软件流量监测
    /// </summary>
    public bool AutoMonitorSoftwareTraffic
    {
        get => autoMonitorSoftwareTraffic;
        set
        {
            if (autoMonitorSoftwareTraffic == value)
                return;
            try
            {
                Registry.SetValue(
                    PreferencesKey,
                    AutoMonitorValue,
                    value ? 1 : 0,
                    RegistryValueKind.DWord
                );
                autoMonitorSoftwareTraffic = value;
                reportStatus(
                    value ? "已开启启动时自动监测软件流量。" : "已关闭启动时自动监测软件流量。"
                );
            }
            catch (Exception error)
            {
                var message = "自动监测设置保存失败：" + error.Message;
                reportStatus(message);
                MessageBox.Show(message, "LinkPilot", MessageBoxButton.OK, MessageBoxImage.Error);
                OnPropertyChanged(nameof(AutoMonitorSoftwareTraffic));
                return;
            }
            OnPropertyChanged(nameof(AutoMonitorSoftwareTraffic));
            if (value && softwareTraffic.Start.CanExecute(null))
                softwareTraffic.Start.Execute(null);
        }
    }

    [ObservableProperty]
    private string _operationLogPath;

    [ObservableProperty]
    private string _configurationFilePath;
    #endregion


    #region Ctor
    internal SettingsViewModel(
        SoftwareTrafficViewModel softwareTraffic,
        string configurationDirectory,
        string operationLogPath,
        Action<string> reportStatus
    )
    {
        this.softwareTraffic = softwareTraffic;
        this._operationLogPath = operationLogPath;
        this.reportStatus = reportStatus;

        _configurationFilePath = System.IO.Path.Combine(
            configurationDirectory,
            "configuration.json"
        );
        try
        {
            startWithWindows = StartupSettings.IsEnabled();
            startupSettingsAvailable = true;
        }
        catch (Exception error)
        {
            MessageBox.Show(
                "无法读取开机自启动设置：" + error.Message,
                "LinkPilot",
                MessageBoxButton.OK,
                MessageBoxImage.Error
            );
        }
        try
        {
            autoMonitorSoftwareTraffic =
                Registry.GetValue(PreferencesKey, AutoMonitorValue, null) is null or 1;
        }
        catch (Exception error)
        {
            MessageBox.Show(
                "无法读取自动监测设置：" + error.Message,
                "LinkPilot",
                MessageBoxButton.OK,
                MessageBoxImage.Error
            );
        }
    }
    #endregion


    #region 存储位置
    [RelayCommand]
    private void OnOpenFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        var directory = System.IO.Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(directory))
        {
            reportStatus("无法确定存储目录：" + path);
            return;
        }

        try
        {
            System.IO.Directory.CreateDirectory(directory);
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(directory) { UseShellExecute = true }
            );
        }
        catch (Exception error)
        {
            var message = "无法打开存储目录：" + error.Message;
            reportStatus(message);
            MessageBox.Show(message, "LinkPilot", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
    #endregion
}
