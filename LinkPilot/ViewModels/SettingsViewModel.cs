using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Win32;

namespace LinkPilot;

public sealed class SettingsViewModel : ObservableObject
{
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
    private readonly Action<string> reportStatus;
    #endregion

    #region Prop
    private bool startupSettingsAvailable;
    private bool startWithWindows;
    private bool autoMonitorSoftwareTraffic = true;

    public string PageInfo =>
        "控制范围与限制\n\n一款软件一行，允许、禁止和仅此软件统一控制已确认归属的组件。点击软件左侧箭头展开或折叠组件；扫描安装登记、应用包、服务、进程和保存路径，并定向扫描已配置软件的专属目录，不遍历整块磁盘。\n\n有软件规则的控制会话约每 15 秒扫描一次，新组件在发现并应用成功后继承规则，存在扫描间隔。未登记或归属不明确的程序单独显示，不按名称或进程父子关系强行合并。\n\n管理员控制会话会读取受保护组件；Clash 服务副本经二进制身份确认后与主软件关联。全禁存在放行软件或处于独占时，按服务身份及端口保留 DNS 查询、DHCP 地址获取和续租、系统 HTTP 联网检测，支持网卡断线后的网络恢复；纯全禁仅允许 DHCP 获取和续租 IP 地址，应用仍被阻止，Windows 可能显示“无 Internet 访问”。共享代理、VPN 和其他系统服务仍受限制。允许仅表示本工具未阻止，仍服从系统策略。\n\n实际连接状态尚未采集；进程运行、规则权限和连接状态互不等同。控制新连接，已有连接和第三方驱动行为需单独验收。";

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

    #endregion

    #region Ctor
    internal SettingsViewModel(
        SoftwareTrafficViewModel softwareTraffic,
        Action<string> reportStatus
    )
    {
        this.softwareTraffic = softwareTraffic;
        this.reportStatus = reportStatus;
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
}
