using System.Diagnostics;
using System.Net.NetworkInformation;

namespace LinkPilot.Core;

/// <summary>在进程采样边界计算独立的网卡对照，不把网卡与进程字节差当成未归属。</summary>
internal sealed class TrafficDiagnostics
{
    #region Field
    /// <summary>上一次采集时的系统网卡累计计数。</summary>
    private NetworkSample? previous;

    /// <summary>上次 ETW 会话累计丢事件数。</summary>
    private long lost;
    #endregion

    #region 同期网卡对照
    /// <summary>初始化会话网卡基线。</summary>
    /// <param name="clock">当前采集会话时钟。</param>
    internal void Baseline(Stopwatch clock) => previous = Read(clock);

    /// <summary>读取失败只标记网卡缺口，不阻止已有进程流量落盘。</summary>
    /// <param name="clock">当前采集会话时钟。</param>
    /// <returns>当次网卡读数及读取失败标记。</returns>
    private static NetworkSample Read(Stopwatch clock)
    {
        try
        {
            return NetworkTrafficSampler.Capture(clock);
        }
        catch (Exception e)
            when (e
                    is NetworkInformationException
                        or InvalidOperationException
                        or System.ComponentModel.Win32Exception
                        or UnauthorizedAccessException
                        or IOException
            )
        {
            return new([], 1, DateTimeOffset.Now, clock.Elapsed);
        }
    }

    /// <summary>按本次采样的本地小时记录网卡及完整性指标。</summary>
    /// <param name="clock">当前采集会话时钟。</param>
    /// <param name="eventsLost">ETW 累计丢失数。</param>
    /// <returns>与进程增量同批提交的诊断条目。</returns>
    internal TrafficHour[] Capture(Stopwatch clock, long eventsLost) =>
        Update(Read(clock), eventsLost);

    /// <summary>仅对相同接口连续有效的单调读数做差，切换、重置和跨日缺口单列。</summary>
    /// <param name="sample">当前网卡读数。</param>
    /// <param name="eventsLost">会话累计丢事件数。</param>
    /// <returns>物理和虚拟网卡字节、事件丢失与采样覆盖信息。</returns>
    internal TrafficHour[] Update(NetworkSample sample, long eventsLost)
    {
        var last = previous;
        previous = sample;
        var deltaLost = Math.Max(0, eventsLost - lost);
        lost = eventsLost;
        var date = DateOnly.FromDateTime(sample.LocalTime.DateTime);
        var old = last?.Counters.ToDictionary(x => x.Id) ?? [];
        var elapsed = sample.Elapsed - (last?.Elapsed ?? sample.Elapsed);
        var continuous =
            last != null
            && last.LocalTime.Date == sample.LocalTime.Date
            && elapsed.TotalSeconds is >= 0 and <= 90;
        var gap =
            !continuous
            || !sample.Counters.Any(x => x.Physical == true)
            || sample.Failed > 0
            || old.Count != sample.Counters.Count;
        long rx = 0,
            tx = 0,
            vrx = 0,
            vtx = 0;
        foreach (var item in sample.Counters)
        {
            if (
                !continuous
                || item.Physical == null
                || !old.TryGetValue(item.Id, out var prior)
                || item.Physical != prior.Physical
                || item.Received < prior.Received
                || item.Sent < prior.Sent
            )
            {
                gap = true;
                continue;
            }
            if (item.Physical == true)
            {
                rx += item.Received - prior.Received;
                tx += item.Sent - prior.Sent;
            }
            else
            {
                vrx += item.Received - prior.Received;
                vtx += item.Sent - prior.Sent;
            }
        }
        TrafficHour Hour(TrafficKind kind, long down, long up) =>
            new(date, sample.LocalTime.Hour, new("", down, up)) { Kind = kind };
        return
        [
            Hour(TrafficKind.Physical, rx, tx),
            Hour(TrafficKind.Virtual, vrx, vtx),
            Hour(TrafficKind.Loss, deltaLost, gap ? 1 : 0),
            Hour(TrafficKind.Samples, 1, continuous ? (long)elapsed.TotalMilliseconds : 0),
        ];
    }
    #endregion
}
