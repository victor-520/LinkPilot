using LinkPilot.Core;
using static LinkPilot.TrafficViewModel;

namespace LinkPilot;

/// <summary>按同一组日期汇总原始应用、代理内核和未归属事件，网卡对照不参与相加。</summary>
internal sealed class TrafficBalance
{
    #region Field
    /// <summary>所选日期的小时诊断记录。</summary>
    private readonly Dictionary<TrafficKind, ProcessTrafficCounter>[] hours;
    #endregion

    #region Prop
    /// <summary>原始应用的已归属收发。</summary>
    internal long Assigned { get; }

    /// <summary>识别出的代理内核流量，包含内核自身联网。</summary>
    internal long Proxy { get; }

    /// <summary>未知进程收发合计。</summary>
    internal long Unknown => Bytes(TrafficKind.Unattributed);

    /// <summary>与应用排行同源的整机进程流量。</summary>
    internal long Total => Assigned + Unknown;

    /// <summary>累计丢失的事件数。</summary>
    internal long Lost => Sum(TrafficKind.Loss, true);

    /// <summary>是否存在新版本采样记录。</summary>
    internal bool Measured => Sum(TrafficKind.Samples, true) > 0;

    /// <summary>所选周期是否包含缺少诊断数据的旧档。</summary>
    internal bool Legacy { get; }

    /// <summary>同一采集区间内的网卡读数和覆盖情况。</summary>
    internal string Reference =>
        !Measured
            ? "暂无同期网卡对照"
            : $"同期进程 {FormatBytes(Bytes(TrafficKind.ProcessSample))} · 物理网卡 {FormatBytes(Bytes(TrafficKind.Physical))} · 虚拟网卡 {FormatBytes(Bytes(TrafficKind.Virtual))} · 采样 {Sum(TrafficKind.Samples, true)} 次 · 网卡缺口 {Sum(TrafficKind.Loss, false)} 次 · 丢事件 {Lost} 个";

    /// <summary>应用与整机之间的可解释差额。</summary>
    internal string Breakdown =>
        $"已归属 {FormatBytes(Assigned)} · 未归属 {(Measured ? FormatBytes(Unknown) : "—")} · 代理内核另计 {FormatBytes(Proxy)}"
        + (Legacy ? " · 旧档缺少未归属记录" : "");
    #endregion

    #region Ctor
    /// <summary>所有汇总使用同一批日期，不受排行搜索和网卡选择影响。</summary>
    /// <param name="days">选中周期的日归档。</param>
    internal TrafficBalance(params TrafficHistory.Day[] days)
    {
        hours = days.SelectMany(x => x.Diagnostics.Values).ToArray();
        Legacy = days.Any(x => x.Legacy);
        Assigned = days.SelectMany(x => x.Applications).Sum(x => x.Down + x.Up);
        Proxy = days.SelectMany(x => x.Entries)
            .Where(e => ProxyTraffic.IsEngine(e.Component))
            .Sum(x => x.Down + x.Up);
    }
    #endregion

    #region 诊断汇总
    /// <summary>只对同批采样的进程与网卡做方向对照，历史缺失的时段不推算。</summary>
    /// <param name="day">当天归档。</param>
    /// <returns>按采样小时倒序排列的对照与事件归属明细。</returns>
    internal static string[] CompareHours(TrafficHistory.Day day)
    {
        var lines = new List<string>();
        foreach (var (hour, bucket) in day.Diagnostics.OrderByDescending(x => x.Key))
        {
            if (!bucket.TryGetValue(TrafficKind.Samples, out var samples))
                continue;
            ProcessTrafficCounter Read(TrafficKind kind) =>
                bucket.GetValueOrDefault(kind) ?? new("", 0, 0);
            string Pair(TrafficKind kind)
            {
                var part = Read(kind);
                return $"↓ {FormatBytes(part.Received)}  ↑ {FormatBytes(part.Sent)}";
            }
            var loss = Read(TrafficKind.Loss);
            var proxy = day
                .Entries.Where(x => x.Hour == hour && ProxyTraffic.IsEngine(x.Component))
                .Sum(x => x.Down + x.Up);
            lines.Add(
                $"{hour:00}:00  ·  {samples.Received} 次采样  ·  网卡缺口 {loss.Sent} 次  ·  丢事件 {loss.Received} 个\n"
                    + $"同期进程 {Pair(TrafficKind.ProcessSample)}　物理网卡 {Pair(TrafficKind.Physical)}　虚拟网卡 {Pair(TrafficKind.Virtual)}\n"
                    + $"按事件时间记录的未归属 {Pair(TrafficKind.Unattributed)}　代理内核另计 {FormatBytes(proxy)}"
            );
        }
        return lines.ToArray();
    }

    /// <summary>按类别汇总收发字节。</summary>
    /// <param name="kind">诊断类别。</param>
    /// <returns>收发合计。</returns>
    private long Bytes(TrafficKind kind) => Sum(kind, true) + Sum(kind, false);

    /// <summary>读取对应方向的字节或完整性计数。</summary>
    /// <param name="kind">诊断类别。</param>
    /// <param name="received">读取接收字段，否则读取发送字段。</param>
    /// <returns>指定字段累计值。</returns>
    private long Sum(TrafficKind kind, bool received) =>
        hours.Sum(h =>
            h.TryGetValue(kind, out var value)
                ? received
                    ? value.Received
                    : value.Sent
                : 0L
        );
    #endregion
}
