using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32;

namespace LinkPilot.Core;

/// <summary>仅连接本机已为当前用户安装的流量服务。</summary>
public static class TrafficServiceClient
{
    #region Field
    /// <summary>Windows 服务名和本机管道名。</summary>
    public const string Name = "LinkPilotTraffic";
    #endregion

    #region Prop
    /// <summary>管理员安装时登记的唯一交互用户。</summary>
    public static string? Owner =>
        Registry.GetValue(
            @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\LinkPilotTraffic",
            "OwnerSid",
            null
        ) as string;

    /// <summary>其他用户仍可使用独立的手动采集模式。</summary>
    public static bool Installed
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return Owner is string sid && sid == identity.User?.Value;
        }
    }
    #endregion

    #region 服务通信
    /// <summary>每次建立短连接，确认服务身份后等待采集及持久化结果。</summary>
    /// <param name="command">启动、读取、强制归档或暂停。</param>
    /// <returns>已归档的小时累计和当前采集状态。</returns>
    public static async Task<ProcessTrafficSnapshot> RequestAsync(string command)
    {
        using var pipe = new NamedPipeClientStream(
            ".",
            Name,
            PipeDirection.InOut,
            PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification,
            HandleInheritability.None
        );
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await pipe.ConnectAsync(5000, timeout.Token).ConfigureAwait(false);
        if (
            pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier))
                is not SecurityIdentifier owner
            || !owner.IsWellKnown(WellKnownSidType.LocalSystemSid)
        )
            throw new UnauthorizedAccessException("流量服务身份不匹配。");
        using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(pipe, leaveOpen: true);
        await writer.WriteLineAsync(command.AsMemory(), timeout.Token).ConfigureAwait(false);
        var response = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
        var result = JsonSerializer.Deserialize<ProcessTrafficSnapshot>(
            response ?? throw new IOException("流量服务断开。")
        );
        if (result?.Ok != true)
            throw new IOException(result?.Message ?? "无效服务响应。");
        return result;
    }
    #endregion
}
