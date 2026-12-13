using System.IO;
using Microsoft.Win32;

namespace LinkPilot;

/// <summary>
/// 以当前用户的 Windows 登录启动项保存开机自启动设置；缺少启动项时默认关闭
/// </summary>
internal static class StartupSettings
{
    #region Field
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "LinkPilot";

    #endregion
    #region 启动项读写
    /// <summary>
    /// 读取启动项并核对其是否指向当前程序，避免将旧目录启动项显示为已启用
    /// </summary>
    /// <returns>启动项是否指向当前程序</returns>
    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return Matches(key);
    }

    internal static bool Matches(RegistryKey? key)
    {
        return string.Equals(
            key?.GetValue(ValueName) as string,
            Command(),
            StringComparison.OrdinalIgnoreCase
        );
    }

    /// <summary>
    /// 仅修改当前用户的 LinkPilot 启动项，并回读核对保存结果
    /// </summary>
    /// <param name="enabled">是否在用户登录 Windows 时启动</param>
    public static void SetEnabled(bool enabled)
    {
        using var key = enabled
            ? Registry.CurrentUser.CreateSubKey(RunKey, true)
            : Registry.CurrentUser.OpenSubKey(RunKey, true);
        Write(key, enabled);
    }

    internal static void Write(RegistryKey? key, bool enabled)
    {
        if (enabled)
        {
            var command = Command();
            if (key == null)
                throw new IOException("无法打开启动项。");
            key.SetValue(ValueName, command, RegistryValueKind.String);
            if (
                !string.Equals(key.GetValue(ValueName) as string, command, StringComparison.Ordinal)
            )
                throw new IOException("启动项写入后核对失败。");
        }
        else
        {
            key?.DeleteValue(ValueName, false);
            if (key?.GetValue(ValueName) != null)
                throw new IOException("启动项删除后核对失败。");
        }
    }

    /// <summary>
    /// 使用带引号的 apphost 绝对路径，支持目录名中包含空格
    /// </summary>
    /// <returns>Windows 登录时执行的命令</returns>
    private static string Command()
    {
        var path = Environment.ProcessPath;
        if (
            string.IsNullOrEmpty(path)
            || !string.Equals(
                Path.GetFileName(path),
                "LinkPilot.exe",
                StringComparison.OrdinalIgnoreCase
            )
        )
            throw new InvalidOperationException("请通过 LinkPilot.exe 启动软件后设置开机自启动。");
        return $"\"{path}\"";
    }
    #endregion
}
