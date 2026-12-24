using System.IO;
using System.Text.Json;
using LinkPilot.Core;

namespace LinkPilot;

/// <summary>保存整机各统计范围的当日累计，不将旧累计当成网卡采样基线。</summary>
internal sealed class MachineTrafficHistory
{
    #region Field
    /// <summary>独立于软件归属历史的整机快照。</summary>
    private readonly string file;

    /// <summary>本次选中范围之前已累计的流量。</summary>
    private TrafficReading carry = new(0, 0, 0, 0, false, 0);

    /// <summary>只对当前运行期间连续的网卡读数做差。</summary>
    private TrafficAccumulator accumulator = new();

    /// <summary>当前日期内各统计范围的累计值。</summary>
    private Snapshot snapshot;

    /// <summary>上次成功落盘后的变更标记。</summary>
    private bool dirty;
    #endregion

    #region Prop
    /// <summary>上次使用的统计范围。</summary>
    internal NetworkChoice Selected => snapshot.Selected;

    /// <summary>切换范围或重新打开时不恢复旧速率。</summary>
    internal TrafficReading Restored => carry;
    #endregion

    #region Ctor
    /// <summary>仅恢复本地当天的数据，旧日期从零建立基线。</summary>
    /// <param name="root">应用数据目录或隔离检查目录。</param>
    /// <param name="recovery">原存档不可读时使用独立恢复文件。</param>
    internal MachineTrafficHistory(string root, bool recovery = false)
    {
        file = Path.Combine(root, "Traffic", recovery ? "Machine.recovery.json" : "Machine.json");
        var today = DateOnly.FromDateTime(DateTime.Now);
        snapshot = new(today, new("", "全部已连接网卡"), []);
        if (!File.Exists(file))
            return;
        var saved = JsonSerializer.Deserialize<Snapshot>(File.ReadAllBytes(file));
        if (
            saved?.Selected?.Id == null
            || saved.Selected.Name == null
            || saved.Totals == null
            || saved.Totals.Values.Any(v => v == null || v.Received < 0 || v.Sent < 0 || v.Gaps < 0)
        )
            throw new InvalidDataException("整机流量存档无效。");
        if (saved.Date == today)
        {
            snapshot = saved;
            Select(saved.Selected, today);
        }
    }
    #endregion

    #region 整机流量归档
    /// <summary>切换时保留各范围独立累计，跨日丢弃昨天的基数。</summary>
    /// <param name="choice">全部网卡或一张网卡。</param>
    /// <param name="date">当前本地日期。</param>
    internal void Select(NetworkChoice choice, DateOnly date)
    {
        dirty |= date != snapshot.Date || snapshot.Selected != choice;
        snapshot =
            date == snapshot.Date ? snapshot with { Selected = choice } : new(date, choice, []);
        accumulator = new();
        carry = snapshot.Totals.GetValueOrDefault(choice.Id) ?? new(0, 0, 0, 0, false, 0);
    }

    /// <summary>将本次会话增量叠加到固定基数，避免逐次重复累加。</summary>
    /// <param name="counters">当前范围内的网卡读数。</param>
    /// <param name="time">本地采样时间。</param>
    /// <param name="elapsed">单调计时器读数。</param>
    /// <returns>当日累计与本次实时速率。</returns>
    internal TrafficReading Update(
        IReadOnlyList<NetworkCounter> counters,
        DateTimeOffset time,
        TimeSpan elapsed
    )
    {
        var date = DateOnly.FromDateTime(time.DateTime);
        if (snapshot.Date != date)
            Select(Selected, date);
        var live = accumulator.Update(counters, time, elapsed);
        var total = live with
        {
            Received = carry.Received + live.Received,
            Sent = carry.Sent + live.Sent,
            Gaps = carry.Gaps + live.Gaps,
        };
        var stored = total with { Download = 0, Upload = 0, HasRate = false };
        dirty |= snapshot.Totals.GetValueOrDefault(Selected.Id) != stored;
        snapshot.Totals[Selected.Id] = stored;
        return total;
    }

    /// <summary>写入并刷新临时文件后替换快照，失败保留待写状态。</summary>
    internal void Save()
    {
        if (!dirty)
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using (var stream = File.Create(file + ".new"))
        {
            JsonSerializer.Serialize(stream, snapshot);
            stream.Flush(true);
        }
        File.Move(file + ".new", file, true);
        dirty = false;
    }
    #endregion

    #region 嵌套类型
    /// <summary>整机当天各统计范围的恢复点。</summary>
    /// <param name="Date">累计所属日期。</param>
    /// <param name="Selected">上次选中的范围。</param>
    /// <param name="Totals">按网卡标识索引的累计值。</param>
    private sealed record Snapshot(
        DateOnly Date,
        NetworkChoice Selected,
        Dictionary<string, TrafficReading> Totals
    );
    #endregion
}
