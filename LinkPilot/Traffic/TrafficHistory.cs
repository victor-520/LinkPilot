using System.IO;
using System.Text.Json;
using LinkPilot.Core;

namespace LinkPilot;

/// <summary>
/// 按事件时间保存软件流量，服务导入进度与累计值同文件提交
/// </summary>
internal sealed class TrafficHistory
{
    #region Field
    /// <summary>
    /// 保存每日流量 JSON 文件的目录
    /// </summary>
    private readonly string directory;

    /// <summary>
    /// 用组件路径记录上一份样本，以便计算本次会话增量
    /// </summary>
    private readonly Dictionary<string, ProcessTrafficCounter> previous = new(
        StringComparer.OrdinalIgnoreCase
    );

    /// <summary>
    /// 自上次保存后发生变更的日期
    /// </summary>
    private readonly HashSet<DateOnly> dirty = [];

    /// <summary>
    /// 无法读取的历史日期；这些原文件不会被覆盖
    /// </summary>
    private readonly HashSet<DateOnly> unreadable = [];

    /// <summary>
    /// 上次累计流量的本地日期，用于跨日重建差分基线
    /// </summary>
    private DateOnly? lastDay;

    /// <summary>
    /// 当前串行执行的异步历史写入任务，结果为错误提示或空值
    /// </summary>
    private Task<string?> writing = Task.FromResult<string?>(null);

    /// <summary>
    /// 当前写入任务对应的待保存日期，用于失败后重新标记
    /// </summary>
    private DateOnly[] pending = [];
    #endregion

    #region Prop
    /// <summary>
    /// 已加载或本次运行中创建的每日统计
    /// </summary>
    internal Dictionary<DateOnly, Day> Days { get; } = [];

    /// <summary>
    /// 最近的历史读取或写入问题提示
    /// </summary>
    internal string Warning { get; private set; } = "";
    #endregion

    #region Ctor
    /// <summary>
    /// 从应用数据目录加载最近 31 天的历史，并保留无法读取日期的原文件
    /// </summary>
    /// <param name="root">应用数据根目录</param>
    internal TrafficHistory(string root)
    {
        directory = Path.Combine(root, "Traffic");
        var today = DateOnly.FromDateTime(DateTime.Now);
        for (int i = 0; i < 31; i++)
        {
            var date = today.AddDays(-i);
            try
            {
                var file = FileName(date);
                if (!File.Exists(file))
                    continue;
                var day = JsonSerializer.Deserialize<Day>(File.ReadAllBytes(file));
                if (
                    day?.Entries == null
                    || day.Diagnostics == null
                    || day.Diagnostics.Any(h =>
                        h.Key is < 0 or > 23
                        || h.Value == null
                        || h.Value.Any(k =>
                            !Enum.IsDefined(k.Key)
                            || k.Value == null
                            || k.Value.Received < 0
                            || k.Value.Sent < 0
                        )
                    )
                    || day.Imported == null
                    || day.Imported.Values.Any(v => v == null || v.Received < 0 || v.Sent < 0)
                    || day.Entries.Any(x =>
                        x == null
                        || string.IsNullOrEmpty(x.Id)
                        || x.Name == null
                        || x.Component == null
                        || x.Hour is < 0 or > 23
                        || x.Down < 0
                        || x.Up < 0
                    )
                    || day.Entries.DistinctBy(x => (x.Id, x.Hour, x.Component)).Count()
                        != day.Entries.Count
                    || day.Entries.Sum(x => (decimal)x.Down + x.Up) > long.MaxValue / 32
                )
                    throw new InvalidDataException();
                if (day.Entries.Count > 0 && day.Diagnostics.Count == 0)
                    day.Legacy = true;
                Days[date] = day;
            }
            catch (Exception)
            {
                unreadable.Add(date);
                Warning = "异常日期只在内存统计，原文件已保留";
            }
        }
    }
    #endregion

    #region 采样与持久化
    /// <summary>
    /// 生成指定本地日期对应的历史文件路径
    /// </summary>
    /// <param name="date">历史记录日期</param>
    /// <returns>该日期的 JSON 文件完整路径</returns>
    private string FileName(DateOnly date) =>
        Path.Combine(
            directory,
            date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + ".json"
        );

    /// <summary>
    /// 清除会话内的组件差分基线，不更改已保存的历史累计
    /// </summary>
    internal void Reset() => previous.Clear();

    /// <summary>按小时和完整路径区分同名组件的导入进度。</summary>
    /// <param name="item">服务归档条目。</param>
    /// <returns>当日唯一的导入键。</returns>
    private static string ImportKey(TrafficHour item) =>
        item.Hour.ToString(System.Globalization.CultureInfo.InvariantCulture)
        + "|"
        + (
            item.Kind == TrafficKind.Process
                ? item.Counter.Path.ToUpperInvariant()
                : "@" + item.Kind
        );

    /// <summary>从后台累计中扣除已导入部分，旧采集通道直接提供增量。</summary>
    /// <param name="snapshot">包含事件小时的采集快照。</param>
    /// <param name="known">当前用户已确认的软件安装目录。</param>
    internal void Import(ProcessTrafficSnapshot snapshot, IReadOnlyList<SoftwareGroup> known)
    {
        var hours = (snapshot.Hours ?? [])
            .Where(item =>
                !snapshot.Archived
                || !Days.TryGetValue(item.Date, out var prior)
                || !prior.Imported.TryGetValue(ImportKey(item), out var cursor)
                || item.Counter.Received > cursor.Received
                || item.Counter.Sent > cursor.Sent
            )
            .ToArray();
        var paths = hours
            .Where(x => x.Kind == TrafficKind.Process)
            .Select(x => x.Counter.Path)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        var apps = paths.Select(path => new DiscoveredApp(
            path,
            Path.GetFileNameWithoutExtension(path),
            false,
            "流量归档"
        ));
        var owners = SoftwareCatalog
            .Group(apps, known.Select(x => x.Installation))
            .SelectMany(g => g.Components.Select(c => (c.Path, Group: g)))
            .ToDictionary(x => x.Path, x => x.Group, StringComparer.OrdinalIgnoreCase);
        var today = DateOnly.FromDateTime(snapshot.LocalTime.DateTime);
        if (
            snapshot.EventsLost > 0
            && !(snapshot.Hours?.Any(x => x.Kind == TrafficKind.Samples) ?? false)
        )
        {
            if (!Days.TryGetValue(today, out var current))
                Days[today] = current = new();
            if (!current.Incomplete)
            {
                current.Incomplete = true;
                dirty.Add(today);
            }
        }
        foreach (var batch in hours.GroupBy(x => x.Date))
        {
            if (!Days.TryGetValue(batch.Key, out var day))
                Days[batch.Key] = day = new();
            var index = day.Entries.ToDictionary(e => (e.Id, e.Hour, e.Component));
            foreach (var item in batch)
            {
                var part = item.Counter;
                var key = ImportKey(item);
                ProcessTrafficCounter? old = null;
                if (snapshot.Archived)
                    day.Imported.TryGetValue(key, out old);
                var down = Math.Max(0, part.Received - (old?.Received ?? 0));
                var up = Math.Max(0, part.Sent - (old?.Sent ?? 0));
                if (down == 0 && up == 0)
                    continue;
                if (item.Kind != TrafficKind.Process)
                {
                    if (!day.Diagnostics.TryGetValue(item.Hour, out var bucket))
                        day.Diagnostics[item.Hour] = bucket = [];
                    bucket.TryGetValue(item.Kind, out var existing);
                    bucket[item.Kind] = new(
                        "",
                        (existing?.Received ?? 0) + down,
                        (existing?.Sent ?? 0) + up
                    );
                    if (item.Kind == TrafficKind.Loss && down > 0)
                        day.Incomplete = true;
                    if (snapshot.Archived)
                        day.Imported[key] = part;
                    dirty.Add(batch.Key);
                    continue;
                }
                var group = owners[part.Path];
                var component = Path.GetFileName(part.Path);
                var id = (group.Id, item.Hour, component);
                if (!index.TryGetValue(id, out var entry))
                {
                    index[id] = entry = new(group.Id, group.Name, component, item.Hour);
                    day.Entries.Add(entry);
                }
                entry.Down += down;
                entry.Up += up;
                if (snapshot.Archived)
                    day.Imported[key] = part;
                dirty.Add(batch.Key);
            }
        }
    }

    /// <summary>当天累计由归档统一提供，实时速率仍取自相邻快照。</summary>
    /// <param name="date">显示日期。</param>
    /// <param name="live">当前监测中的软件。</param>
    /// <returns>包含已退出软件的当天读数。</returns>
    internal IReadOnlyList<SoftwareTrafficReading> Totals(
        DateOnly date,
        IReadOnlyList<SoftwareTrafficReading> live
    )
    {
        var rows = live.ToDictionary(
            x => x.Id,
            x => x with { Received = 0, Sent = 0 },
            StringComparer.OrdinalIgnoreCase
        );
        if (Days.TryGetValue(date, out var day))
            foreach (
                var group in day.Applications.GroupBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
            )
            {
                if (!rows.TryGetValue(group.Key, out var row))
                    row = new(
                        group.Key,
                        group.First().Name,
                        group.Key.StartsWith("exe:", StringComparison.OrdinalIgnoreCase)
                            ? group.Key[4..]
                            : "",
                        0,
                        0,
                        0,
                        0,
                        false
                    );
                rows[group.Key] = row with
                {
                    Received = group.Sum(x => x.Down),
                    Sent = group.Sum(x => x.Up),
                };
            }
        return rows.Values.ToArray();
    }

    /// <summary>等待写入确认，失败时保留待写状态，禁止将失败当作已归档。</summary>
    internal void Commit()
    {
        Save(true);
        if (dirty.Count != 0)
            throw new IOException(
                Warning.Length == 0 ? "当日历史文件无法读取，已保留原文件。" : Warning
            );
    }

    /// <summary>
    /// 根据完整采样快照累计到本地日期和小时，并标记历史待保存
    /// </summary>
    /// <param name="snapshot">当前进程流量快照</param>
    /// <param name="apps">当前软件分组及各组件累计计数</param>
    internal void Add(ProcessTrafficSnapshot snapshot, IReadOnlyList<SoftwareTrafficReading> apps)
    {
        var date = DateOnly.FromDateTime(snapshot.LocalTime.DateTime);
        if (lastDay != date)
        {
            Reset();
            lastDay = date;
        }
        if (!Days.TryGetValue(date, out var day))
            Days[date] = day = new();
        day.Incomplete |= snapshot.EventsLost > 0;
        var hour = snapshot.LocalTime.Hour;
        var index = day.Entries.Where(x => x.Hour == hour).ToDictionary(x => (x.Id, x.Component));
        foreach (var app in apps)
        foreach (var part in app.Components)
        {
            previous.TryGetValue(part.Path, out var old);
            previous[part.Path] = part;
            long down = Math.Max(0, part.Received - (old?.Received ?? 0)),
                up = Math.Max(0, part.Sent - (old?.Sent ?? 0));
            if (down + up == 0)
                continue;
            var key = (app.Id, Path.GetFileName(part.Path));
            if (!index.TryGetValue(key, out var entry))
            {
                index[key] = entry = new(app.Id, app.Name, key.Item2, hour);
                day.Entries.Add(entry);
            }
            entry.Down += down;
            entry.Up += up;
        }
        if (!unreadable.Contains(date))
            dirty.Add(date);
    }

    /// <summary>
    /// 后台串行替换每日文件，失败后保留待写日期；关闭时等待最后一次写入
    /// </summary>
    /// <param name="closing">是否在返回前等待本次写入完成</param>
    internal void Save(bool closing = false)
    {
        if (!closing && !writing.IsCompleted)
            return;
        Finish();
        if (dirty.Count == 0)
            return;
        pending = dirty.Where(d => !unreadable.Contains(d)).ToArray();
        dirty.ExceptWith(pending);
        if (pending.Length == 0)
            return;
        var files = pending
            .Select(d => (File: FileName(d), Data: JsonSerializer.SerializeToUtf8Bytes(Days[d])))
            .ToArray();
        writing = Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(directory);
                foreach (var (file, data) in files)
                {
                    using (var stream = File.Create(file + ".new"))
                    {
                        stream.Write(data);
                        stream.Flush(true);
                    }
                    File.Move(file + ".new", file, true);
                }
                return (string?)null;
            }
            catch (Exception e)
            {
                return "历史保存失败 · " + e.Message;
            }
        });
        if (closing)
            Finish();
    }

    /// <summary>
    /// 等待当前写入完成，并在失败时恢复待保存日期标记
    /// </summary>
    private void Finish()
    {
        var error = writing.GetAwaiter().GetResult();
        if (error != null)
            dirty.UnionWith(pending);
        Warning = error ?? (unreadable.Count > 0 ? "异常日期只在内存统计，原文件已保留" : "");
    }
    #endregion

    #region 嵌套类型
    /// <summary>
    /// 本地日期对应的小时流量条目和完整性标记
    /// </summary>
    internal sealed class Day
    {
        #region Prop
        /// <summary>
        /// 当日统计是否因事件丢失而不完整
        /// </summary>
        public bool Incomplete { get; set; }

        /// <summary>
        /// 当日按软件、组件名称和小时累计的流量条目
        /// </summary>
        public List<Entry> Entries { get; set; } = [];

        /// <summary>历史条目缺少未归属和网卡对照时明确标记，不以零冒充完整数据。</summary>
        public bool Legacy { get; set; }

        /// <summary>按本地小时记录未归属、网卡参考和采集完整性。</summary>
        public Dictionary<
            int,
            Dictionary<TrafficKind, ProcessTrafficCounter>
        > Diagnostics { get; set; } = [];

        /// <summary>只对展示和汇总排除已知代理内核，保留原始条目。</summary>
        internal IEnumerable<Entry> Applications =>
            Entries.Where(e => !ProxyTraffic.IsEngine(e.Component));

        /// <summary>服务按小时和路径累计的上次导入位置，旧文件默认为空。</summary>
        public Dictionary<string, ProcessTrafficCounter> Imported { get; set; } = [];
        #endregion
    }

    /// <summary>
    /// 单个软件组件在某一本地小时内的收发流量汇总
    /// </summary>
    /// <param name="Id">软件分组标识</param>
    /// <param name="Name">软件显示名称</param>
    /// <param name="Component">组件文件名</param>
    /// <param name="Hour">本地小时，范围为 0 到 23</param>
    internal sealed record Entry(string Id, string Name, string Component, int Hour)
    {
        #region Prop
        /// <summary>
        /// 接收字节累计值
        /// </summary>
        public long Down { get; set; }

        /// <summary>
        /// 发送字节累计值
        /// </summary>
        public long Up { get; set; }
        #endregion
    }
    #endregion
}
