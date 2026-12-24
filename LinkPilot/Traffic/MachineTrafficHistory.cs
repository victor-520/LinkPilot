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

    /// <summary>
    /// 各网卡与分类汇总独立维护采样基线和启动时的当日累计。
    /// </summary>
    private readonly Dictionary<
        string,
        (TrafficAccumulator Accumulator, TrafficReading Carry)
    > scopes = [];

    /// <summary>
    /// 仅在内存中保留各范围最新读数。
    /// </summary>
    private readonly Dictionary<string, TrafficReading> latest = [];

    /// <summary>
    /// 每个范围独立保留最近 60 个速率样本。
    /// </summary>
    private readonly Dictionary<string, Queue<(double Down, double Up)>> trends = [];

    /// <summary>当前日期内各统计范围的累计值。</summary>
    private Snapshot snapshot;

    /// <summary>上次成功落盘后的变更标记。</summary>
    private bool dirty;
    #endregion

    #region Prop
    /// <summary>上次使用的统计范围。</summary>
    internal NetworkChoice Selected => snapshot.Selected;

    /// <summary>
    /// 切换显示时优先读取最新样本，首次采样前仅恢复累计值。
    /// </summary>
    internal TrafficReading Current =>
        latest.GetValueOrDefault(Selected.Id)
        ?? snapshot.Totals.GetValueOrDefault(Selected.Id)
        ?? new(0, 0, 0, 0, false, 0);

    /// <summary>
    /// 当前显示范围的趋势点，切换时不追加样本。
    /// </summary>
    internal IEnumerable<(double Down, double Up)> Rates =>
        trends.TryGetValue(Selected.Id, out var points) ? points : [];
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
            snapshot = saved;
    }
    #endregion

    #region 整机流量归档
    /// <summary>
    /// 仅保存查看偏好，不干预正在进行的采样。
    /// </summary>
    /// <param name="choice">要查看的分类或单张网卡。</param>
    internal void Select(NetworkChoice choice)
    {
        dirty |= snapshot.Selected != choice;
        snapshot = snapshot with { Selected = choice };
    }

    /// <summary>
    /// 同步更新所有接口和两类汇总，保留旧存档中无法拆分到单卡的分类累计。
    /// </summary>
    /// <param name="counters">本轮成功读取的全部网卡。</param>
    /// <param name="time">本地采样时间。</param>
    /// <param name="elapsed">单调计时器读数。</param>
    internal void Update(
        IReadOnlyList<NetworkCounter> counters,
        DateTimeOffset time,
        TimeSpan elapsed
    )
    {
        var date = DateOnly.FromDateTime(time.DateTime);
        if (snapshot.Date != date)
        {
            snapshot = new(date, Selected, []);
            scopes.Clear();
            latest.Clear();
            trends.Clear();
            dirty = true;
        }

        var byId = counters.ToDictionary(x => x.Id);
        UpdateScope("physical", counters.Where(x => x.Physical == true).ToArray());
        UpdateScope("virtual", counters.Where(x => x.Physical == false).ToArray());
        foreach (var counter in counters)
            UpdateScope(counter.Id, [counter]);

        // 断开的网卡也要中断基线，重连后不补算离线期间的流量。
        foreach (var id in scopes.Keys)
            if (id != "physical" && id != "virtual" && !byId.ContainsKey(id))
                UpdateScope(id, []);

        void UpdateScope(string id, IReadOnlyList<NetworkCounter> members)
        {
            if (!scopes.TryGetValue(id, out var scope))
            {
                scope = (
                    new TrafficAccumulator(),
                    snapshot.Totals.GetValueOrDefault(id) ?? new(0, 0, 0, 0, false, 0)
                );
                scopes.Add(id, scope);
                trends.Add(id, new());
            }
            var live = scope.Accumulator.Update(members, time, elapsed);
            var total = live with
            {
                Received = scope.Carry.Received + live.Received,
                Sent = scope.Carry.Sent + live.Sent,
                Gaps = scope.Carry.Gaps + live.Gaps,
            };
            latest[id] = total;
            var points = trends[id];
            points.Enqueue(live.HasRate ? (live.Download, live.Upload) : (-1, -1));
            if (points.Count > 60)
                points.Dequeue();
            var stored = total with { Download = 0, Upload = 0, HasRate = false };
            dirty |= snapshot.Totals.GetValueOrDefault(id) != stored;
            snapshot.Totals[id] = stored;
        }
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
