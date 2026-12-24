using System.Net.NetworkInformation;
using Microsoft.Win32;

namespace LinkPilot.Core;

/// <summary>
/// 网卡快照与读取失败数；缺失计数表示不可用，不能冒充零流量
/// </summary>
/// <param name="Counters">成功读取的网卡计数</param>
/// <param name="Failed">读取失败的网卡数</param>
/// <param name="LocalTime">采样完成时的本地日期时间</param>
/// <param name="Elapsed">采样完成时的单调时钟刻度</param>
public sealed record NetworkSample(
    IReadOnlyList<NetworkCounter> Counters,
    int Failed,
    DateTimeOffset LocalTime,
    TimeSpan Elapsed
);

/// <summary>
/// 无需管理员权限读取已连接的非回环网卡；包含虚拟网卡，汇总可能重复计数
/// </summary>
public static class NetworkTrafficSampler
{
    #region Field
    /// <summary>按接口 GUID 缓存 Windows 网络组件属性，避免每秒遍历注册表。</summary>
    private static readonly Dictionary<string, bool> hardware = new(
        StringComparer.OrdinalIgnoreCase
    );

    /// <summary>定期刷新以发现新增网卡。</summary>
    private static long refreshAt;
    #endregion

    #region 网卡分类
    /// <summary>依据网络驱动的 NCF_PHYSICAL 标记分类，不根据网卡名称猜测。</summary>
    /// <param name="id">接口 GUID。</param>
    /// <returns>物理、虚拟或未知。</returns>
    private static bool? Physical(string id)
    {
        lock (hardware)
        {
            if (Environment.TickCount64 >= refreshAt)
            {
                refreshAt = Environment.TickCount64 + 60000;
                try
                {
                    using var root = Registry.LocalMachine.OpenSubKey(
                        @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}"
                    );
                    if (root == null)
                        return null;
                    foreach (
                        var key in root.GetSubKeyNames()
                            .Where(k => k.Length == 4 && k.All(char.IsDigit))
                    )
                    {
                        using var info = root.OpenSubKey(key);
                        if (
                            info?.GetValue("NetCfgInstanceId") is string guid
                            && info.GetValue("Characteristics") is int flags
                        )
                            hardware[guid.Trim('{', '}')] = (flags & 4) != 0;
                    }
                }
                catch (Exception e)
                    when (e
                            is IOException
                                or UnauthorizedAccessException
                                or System.Security.SecurityException
                    ) { }
            }
            return hardware.TryGetValue(id.Trim('{', '}'), out var value) ? value : null;
        }
    }
    #endregion

    #region 网卡采样
    /// <summary>
    /// 在后台线程读取网卡累计字节；单个网卡读取失败不会阻断其他网卡
    /// </summary>
    /// <param name="clock">采集生命周期内持续运行的单调时钟</param>
    /// <returns>成功网卡、失败数及读取完成时刻</returns>
    public static NetworkSample Capture(System.Diagnostics.Stopwatch clock)
    {
        List<NetworkCounter> counters = [];
        var failed = 0;
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                if (
                    adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback
                    || adapter.OperationalStatus != OperationalStatus.Up
                )
                    continue;
                var stats = adapter.GetIPStatistics();
                counters.Add(
                    new(adapter.Id, adapter.Name, stats.BytesReceived, stats.BytesSent)
                    {
                        Physical = Physical(adapter.Id),
                    }
                );
            }
            catch (Exception e)
                when (e
                        is NetworkInformationException
                            or InvalidOperationException
                            or System.ComponentModel.Win32Exception
                )
            {
                failed++;
            }
        }
        return new(counters, failed, DateTimeOffset.Now, clock.Elapsed);
    }
    #endregion
}
