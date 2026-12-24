namespace LinkPilot.Core;

/// <summary>
/// 本次监测当前本地日期内已确认归属到 EXE 路径的事件字节，多实例合计
/// </summary>
/// <param name="Path">规范化后的程序完整路径</param>
/// <param name="Received">本次监测累计接收字节数</param>
/// <param name="Sent">本次监测累计发送字节数</param>
public sealed record ProcessTrafficCounter(string Path, long Received, long Sent);

/// <summary>
/// 管理员采集进程的只读快照；未归属字节和 ETW 丢失数独立披露
/// </summary>
/// <param name="Ok">本次快照是否有效</param>
/// <param name="Message">采集状态或错误说明</param>
/// <param name="LocalTime">快照生成时的本地日期时间</param>
/// <param name="ElapsedSeconds">本次监测启动以来的单调时钟秒数</param>
/// <param name="Counters">按程序路径累计的收发字节</param>
/// <param name="UnattributedBytes">无法归属到程序路径的字节数</param>
/// <param name="EventsLost">ETW 报告丢失的事件数</param>
/// <param name="SessionName">本次 ETW 会话名称</param>
public sealed record ProcessTrafficSnapshot(
    bool Ok,
    string Message,
    DateTimeOffset LocalTime,
    double ElapsedSeconds,
    IReadOnlyList<ProcessTrafficCounter> Counters,
    long UnattributedBytes,
    long EventsLost,
    string SessionName = ""
)
{
    #region Prop
    /// <summary>按事件本地小时归集的计数，旧版快照不含此字段。</summary>
    public TrafficHour[]? Hours { get; init; }

    /// <summary>服务快照包含已持久化的累计值，普通采集进程仅发送新增量。</summary>
    public bool Archived { get; init; }
    #endregion
}

/// <summary>一个本地小时内同一程序路径的流量。</summary>
/// <param name="Date">本地日期。</param>
/// <param name="Hour">本地小时。</param>
/// <param name="Counter">程序路径及收发字节。</param>
public sealed record TrafficHour(DateOnly Date, int Hour, ProcessTrafficCounter Counter)
{
    #region Prop
    /// <summary>旧版条目默认为进程收发，诊断数据不参与软件路径归组。</summary>
    public TrafficKind Kind { get; init; }
    #endregion
}

/// <summary>小时归档类别，分别记录应用、未知进程和独立的网卡对照。</summary>
public enum TrafficKind
{
    /// <summary>已确认的可执行程序。</summary>
    Process,

    /// <summary>无法确认可执行文件的收发事件。</summary>
    Unattributed,

    /// <summary>物理网卡的收发字节增量。</summary>
    Physical,

    /// <summary>虚拟网卡的收发字节增量。</summary>
    Virtual,

    /// <summary>接收字段为新增丢事件数，发送字段为采样缺口次数。</summary>
    Loss,

    /// <summary>接收字段为采样次数，发送字段为有效采样毫秒数。</summary>
    Samples,

    /// <summary>已识别代理内核在本机回环上的一端。</summary>
    ProxyLoopback,

    /// <summary>按快照边界统计的原始应用与未归属增量，仅用于和网卡对照。</summary>
    ProcessSample,
}

/// <summary>仅单列专用代理内核，保留应用和代理管理界面的独立流量。</summary>
public static class ProxyTraffic
{
    #region Field
    /// <summary>按完整文件名匹配，不使用产品名称或路径子串。</summary>
    private static readonly HashSet<string> engines = new(StringComparer.OrdinalIgnoreCase)
    {
        "verge-mihomo.exe",
        "verge-mihomo-alpha.exe",
        "mihomo.exe",
        "clash.exe",
        "clash-meta.exe",
        "clash-windows-amd64.exe",
        "sing-box.exe",
        "xray.exe",
        "v2ray.exe",
        "tailscaled.exe",
    };
    #endregion

    #region 代理识别
    /// <summary>判断组件是否属于单独展示的代理内核。</summary>
    /// <param name="path">进程路径或历史组件文件名。</param>
    /// <returns>是否从原始应用排行中排除。</returns>
    public static bool IsEngine(string path) => engines.Contains(Path.GetFileName(path));
    #endregion
}

/// <summary>
/// 一款软件及其组件在本次监测中的当日累计和每秒速率
/// </summary>
/// <param name="Id">软件分组标识</param>
/// <param name="Name">软件显示名称</param>
/// <param name="Path">软件主程序路径</param>
/// <param name="Received">接收累计字节数</param>
/// <param name="Sent">发送累计字节数</param>
/// <param name="Download">下载速率，单位为字节每秒</param>
/// <param name="Upload">上传速率，单位为字节每秒</param>
/// <param name="HasRate">当前速率是否有效</param>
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
    /// <summary>
    /// 本软件分组中本次快照包含的进程路径计数
    /// </summary>
    public IReadOnlyList<ProcessTrafficCounter> Components { get; init; } = [];
    #endregion
}

/// <summary>
/// 按现有软件目录身份归组，先逐路径差分再汇总，避免组件重组造成流量尖峰
/// </summary>
public sealed class SoftwareTrafficAggregator
{
    #region Field
    /// <summary>
    /// 当前软件累计所属的本地日期
    /// </summary>
    private DateOnly? date;

    /// <summary>
    /// 上一份完整进程快照的单调时钟秒数
    /// </summary>
    private double elapsed;

    /// <summary>
    /// 上一份快照中的 ETW 丢失事件数
    /// </summary>
    private long lost;

    /// <summary>
    /// 按规范化进程路径保存的上一份累计基线
    /// </summary>
    private Dictionary<string, ProcessTrafficCounter> previous = new(
        StringComparer.OrdinalIgnoreCase
    );

    #endregion
    #region 流量归组与差分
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
        var hasRate =
            date == today
            && seconds > 0
            && seconds <= (sample.Hours == null ? 10 : 90)
            && sample.EventsLost == lost;
        var counters = sample
            .Counters.Where(x => !ProxyTraffic.IsEngine(x.Path))
            .ToDictionary(x => Policy.Normalize(x.Path), StringComparer.OrdinalIgnoreCase);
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
