namespace LinkPilot.Core;

/// <summary>
/// 本次监测当前本地日期内已确认归属到 EXE 路径的事件字节，多实例合计
/// </summary>
public sealed record ProcessTrafficCounter(string Path, long Received, long Sent);

/// <summary>
/// 管理员采集进程的只读快照；未归属字节和 ETW 丢失数独立披露
/// </summary>
public sealed record ProcessTrafficSnapshot(
    bool Ok,
    string Message,
    DateTimeOffset LocalTime,
    double ElapsedSeconds,
    IReadOnlyList<ProcessTrafficCounter> Counters,
    long UnattributedBytes,
    long EventsLost,
    string SessionName = ""
);

/// <summary>
/// 一款软件及其组件在本次监测中的当日累计和每秒速率
/// </summary>
public sealed record SoftwareTrafficReading(
    string Id,
    string Name,
    string Path,
    long Received,
    long Sent,
    double Download,
    double Upload,
    bool HasRate
)
{
    #region Prop
    public IReadOnlyList<ProcessTrafficCounter> Components { get; init; } = [];
    #endregion
}

/// <summary>
/// 按现有软件目录身份归组，先逐路径差分再汇总，避免组件重组造成流量尖峰
/// </summary>
public sealed class SoftwareTrafficAggregator
{
    #region Field
    private DateOnly? date;
    private double elapsed;
    private long lost;
    private Dictionary<string, ProcessTrafficCounter> previous = new(
        StringComparer.OrdinalIgnoreCase
    );

    #endregion
    #region MethodExternalUsing
    /// <summary>
    /// 串行处理完整快照；未知新路径作为独立软件展示，冲突归属不重复分摊
    /// </summary>
    /// <param name="sample">当前事件快照，累计仅包含本次监测的已收到事件</param>
    /// <param name="known">当前已发现的软件组件及安装目录</param>
    /// <returns>可直接展示的软件累计和速率</returns>
    public IReadOnlyList<SoftwareTrafficReading> Update(
        ProcessTrafficSnapshot sample,
        IReadOnlyList<SoftwareGroup> known
    )
    {
        if (!sample.Ok)
            throw new IOException(sample.Message);
        var today = DateOnly.FromDateTime(sample.LocalTime.DateTime);
        var seconds = sample.ElapsedSeconds - elapsed;
        var hasRate = date == today && seconds > 0 && seconds <= 10 && sample.EventsLost == lost;
        var counters = sample.Counters.ToDictionary(
            x => Policy.Normalize(x.Path),
            StringComparer.OrdinalIgnoreCase
        );
        var apps = known
            .SelectMany(x => x.Components)
            .Concat(
                counters.Values.Select(x => new DiscoveredApp(
                    x.Path,
                    System.IO.Path.GetFileNameWithoutExtension(x.Path),
                    false,
                    "流量事件"
                ))
            )
            .DistinctBy(x => Policy.Normalize(x.Path), StringComparer.OrdinalIgnoreCase);
        var grouped = SoftwareCatalog.Group(apps, known.Select(x => x.Installation));
        List<SoftwareTrafficReading> readings = [];
        foreach (var group in grouped)
        {
            List<ProcessTrafficCounter> parts = [];
            long received = 0,
                sent = 0,
                down = 0,
                up = 0;
            foreach (
                var component in group.Components.DistinctBy(
                    x => Policy.Normalize(x.Path),
                    StringComparer.OrdinalIgnoreCase
                )
            )
            {
                var path = Policy.Normalize(component.Path);
                if (!counters.TryGetValue(path, out var current))
                    continue;
                parts.Add(current);
                received += current.Received;
                sent += current.Sent;
                previous.TryGetValue(path, out var old);
                down += Math.Max(0, current.Received - (old?.Received ?? 0));
                up += Math.Max(0, current.Sent - (old?.Sent ?? 0));
            }
            readings.Add(
                new(
                    group.Id,
                    group.Name,
                    group.Path,
                    received,
                    sent,
                    hasRate ? down / seconds : 0,
                    hasRate ? up / seconds : 0,
                    hasRate
                )
                {
                    Components = parts,
                }
            );
        }
        previous = counters;
        date = today;
        elapsed = sample.ElapsedSeconds;
        lost = sample.EventsLost;
        return readings;
    }
    #endregion
}
