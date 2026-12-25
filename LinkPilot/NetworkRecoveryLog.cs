using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace LinkPilot;

/// <summary>
/// 仅记录苹果 USB 共享网卡的接入、断开和 IPv4 配置变化
/// </summary>
internal static class NetworkRecoveryLog
{
    #region 网络恢复诊断
    /// <summary>
    /// 在后台采样，仅在苹果网卡状态变化时附上当前联网模式
    /// </summary>
    /// <param name="readMode">在界面线程读取当前联网控制模式</param>
    /// <param name="token">主窗口关闭信号</param>
    internal static async Task ObserveAsync(Func<string> readMode, CancellationToken token)
    {
        var previous = "absent";
        try
        {
            while (!token.IsCancellationRequested)
            {
                var snapshot = await Task.Run(Snapshot, token);
                if (snapshot != null && snapshot != previous)
                {
                    var message = $"mode={readMode()} apple={snapshot}";
                    if (await Task.Run(() => Write(message), token))
                        previous = snapshot;
                }
                await Task.Delay(1000, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine(error);
        }
    }

    /// <summary>
    /// 仅读取苹果共享网卡的连接状态、IPv4 地址和网关
    /// </summary>
    /// <returns>网卡摘要，未接入时返回 absent，采样失败时返回空值以免误报断开</returns>
    private static string? Snapshot()
    {
        try
        {
            var rows = new List<string>();
            foreach (
                var nic in NetworkInterface
                    .GetAllNetworkInterfaces()
                    .Where(n =>
                        n.Description.StartsWith(
                            "Apple Mobile Device Ethernet",
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                    .OrderBy(n => n.Id)
            )
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                {
                    rows.Add(nic.OperationalStatus.ToString());
                    continue;
                }
                var ip = nic.GetIPProperties();
                var addresses = ip
                    .UnicastAddresses.Where(a =>
                        a.Address.AddressFamily == AddressFamily.InterNetwork
                    )
                    .Select(a => a.Address);
                var gateways = ip
                    .GatewayAddresses.Where(g =>
                        g.Address.AddressFamily == AddressFamily.InterNetwork
                    )
                    .Select(g => g.Address);
                rows.Add(
                    $"Up ip={string.Join(",", addresses)} gateway={string.Join(",", gateways)}"
                );
            }
            return rows.Count == 0 ? "absent" : string.Join(" | ", rows);
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine(error);
            return null;
        }
    }

    /// <summary>
    /// 保留当前及上一份日志，写入失败时由下一轮采样重试
    /// </summary>
    /// <param name="message">诊断记录</param>
    /// <returns>本条记录是否写入成功</returns>
    private static bool Write(string message)
    {
        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LinkPilot",
                "Logs"
            );
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "network-recovery.log");
            if (File.Exists(path) && new FileInfo(path).Length >= 4 * 1024 * 1024)
                File.Move(path, path + ".1", true);
            File.AppendAllText(path, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
            return true;
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine(error);
            return false;
        }
    }
    #endregion
}
