namespace LinkPilot.Core;

/// <summary>
/// 一次网卡快照，收发计数为系统提供的累计字节，不直接作为今日流量
/// </summary>
/// <param name="Id">网卡稳定标识</param>
/// <param name="Name">网卡显示名称</param>
/// <param name="Received">系统累计接收字节数</param>
/// <param name="Sent">系统累计发送字节数</param>
public sealed record NetworkCounter(string Id, string Name, long Received, long Sent)
{
    #region Prop
    /// <summary>Windows 网络组件标记，未知类型仅供单网卡查看。</summary>
    public bool? Physical { get; init; }
    #endregion
}

/// <summary>
/// 当前本地日期内已采集的字节、每秒速率，以及无法计量的采样间隔数
/// </summary>
/// <param name="Received">当前本地日期内接收的字节数</param>
/// <param name="Sent">当前本地日期内发送的字节数</param>
/// <param name="Download">最近有效间隔的下载速率，单位为字节每秒</param>
/// <param name="Upload">最近有效间隔的上传速率，单位为字节每秒</param>
/// <param name="HasRate">当前是否有可比较的网卡计数</param>
/// <param name="Gaps">当前日期内不可计量的采样缺口数</param>
public sealed record TrafficReading(
    long Received,
    long Sent,
    double Download,
    double Upload,
    bool HasRate,
    int Gaps
);

/// <summary>
/// 在同一采集线程串行使用，以网卡标识差分；首次出现、回退和缺口均不补算未知字节
/// </summary>
public sealed class TrafficAccumulator
{
    #region Field
    /// <summary>
    /// 当前累计数据所属的本地日期
    /// </summary>
    private DateOnly? date;

    /// <summary>
    /// 自当前日期开始计数的不可计量采样缺口数
    /// </summary>
    private int gaps;

    /// <summary>
    /// 上次成功采样时的单调时钟刻度
    /// </summary>
    private TimeSpan lastElapsed;

    /// <summary>
    /// 按网卡标识保存的上一份计数基线
    /// </summary>
    private Dictionary<string, NetworkCounter> previous = [];

    /// <summary>
    /// 当前日期内已确认的接收字节累计值
    /// </summary>
    private long received;

    /// <summary>
    /// 当前日期内已确认的发送字节累计值
    /// </summary>
    private long sent;
    #endregion

    #region 速率累计
    /// <summary>
    /// 更新采集结果；跨日或超过 10 秒的缺口只建基线，速率使用单调时钟间隔
    /// </summary>
    /// <param name="counters">本次成功读取的网卡；读取失败的网卡须省略以断开旧基线</param>
    /// <param name="localTime">采样时的本地日期时间</param>
    /// <param name="elapsed">同一单调时钟自启动以来的时间</param>
    /// <returns>当前日期已采集累计及本次有效速率；无可比网卡时速率不可用</returns>
    public TrafficReading Update(
        IReadOnlyList<NetworkCounter> counters,
        DateTimeOffset localTime,
        TimeSpan elapsed
    )
    {
        var today = DateOnly.FromDateTime(localTime.DateTime);
        var seconds = (elapsed - lastElapsed).TotalSeconds;
        var changedDay = date != today;
        if (changedDay)
        {
            received = 0;
            sent = 0;
            gaps = 0;
        }
        long down = 0,
            up = 0;
        bool hasRate = false;
        if (!changedDay && seconds > 0 && seconds <= 10)
        {
            if (previous.Keys.Any(id => !counters.Any(x => x.Id == id)))
                gaps++;
            foreach (var counter in counters)
            {
                if (!previous.TryGetValue(counter.Id, out var old))
                    continue;
                if (counter.Received >= old.Received)
                    down += counter.Received - old.Received;
                if (counter.Sent >= old.Sent)
                    up += counter.Sent - old.Sent;
                hasRate = true;
            }
            received += down;
            sent += up;
        }
        else if (!changedDay)
        {
            gaps++;
        }
        previous = counters.ToDictionary(x => x.Id, StringComparer.Ordinal);
        lastElapsed = elapsed;
        date = today;
        return new(
            received,
            sent,
            hasRate ? down / seconds : 0,
            hasRate ? up / seconds : 0,
            hasRate,
            gaps
        );
    }
    #endregion
}
