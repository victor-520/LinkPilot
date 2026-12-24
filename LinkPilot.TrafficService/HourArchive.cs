using System.Text.Json;
using LinkPilot.Core;

namespace LinkPilot.TrafficService;

/// <summary>后台独占的路径计数，桌面端通过管道读取，不直接修改服务文件。</summary>
internal sealed class HourArchive
{
    #region Field
    /// <summary>仅服务和管理员可写的目录。</summary>
    private readonly string root;

    /// <summary>本地日期内按小时及路径聚合的累计值。</summary>
    private readonly Dictionary<
        DateOnly,
        Dictionary<(int Hour, string Path, TrafficKind Kind), ProcessTrafficCounter>
    > days = [];

    /// <summary>尚未成功替换文件的日期。</summary>
    private readonly HashSet<DateOnly> dirty = [];
    #endregion

    #region Ctor
    /// <summary>恢复与桌面统计周期一致的最近 31 天。</summary>
    /// <param name="directory">受保护的归档目录。</param>
    internal HourArchive(string directory)
    {
        root = directory;
        Directory.CreateDirectory(root);
        var today = DateOnly.FromDateTime(DateTime.Now);
        for (int i = 0; i < 31; i++)
            Load(today.AddDays(-i));
    }
    #endregion

    #region 小时归档
    /// <summary>按需加载旧日期，避免覆盖已有累计。</summary>
    /// <param name="date">本地日期。</param>
    private void Load(DateOnly date)
    {
        var path = FileName(date);
        if (days.ContainsKey(date) || !File.Exists(path))
            return;
        var items =
            JsonSerializer.Deserialize<TrafficHour[]>(File.ReadAllBytes(path))
            ?? throw new InvalidDataException(path);
        days[date] = items.ToDictionary(
            x => (x.Hour, x.Counter.Path.ToUpperInvariant(), x.Kind),
            x => x.Counter
        );
    }

    /// <summary>获取每日文件路径。</summary>
    /// <param name="date">本地日期。</param>
    /// <returns>当天 JSON 的绝对路径。</returns>
    private string FileName(DateOnly date) =>
        Path.Combine(
            root,
            date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + ".json"
        );

    /// <summary>将采集进程移交的增量仅累计一次。</summary>
    /// <param name="snapshot">本次尚未归档的事件。</param>
    internal void Add(ProcessTrafficSnapshot snapshot)
    {
        foreach (var item in snapshot.Hours ?? [])
        {
            if (!days.TryGetValue(item.Date, out var day))
            {
                Load(item.Date);
                if (!days.TryGetValue(item.Date, out day))
                    days[item.Date] = day = [];
            }
            var part = item.Counter;
            var key = (item.Hour, part.Path.ToUpperInvariant(), item.Kind);
            day.TryGetValue(key, out var old);
            day[key] = new(
                part.Path,
                (old?.Received ?? 0) + part.Received,
                (old?.Sent ?? 0) + part.Sent
            );
            dirty.Add(item.Date);
        }
    }

    /// <summary>展开一天的小时计数。</summary>
    /// <param name="date">本地日期。</param>
    /// <returns>可序列化的小时记录。</returns>
    private IEnumerable<TrafficHour> Entries(DateOnly date) =>
        days[date].Select(x => new TrafficHour(date, x.Key.Hour, x.Value) { Kind = x.Key.Kind });

    /// <summary>落盘成功后再移除待写标记。</summary>
    internal void Save()
    {
        foreach (var date in dirty.ToArray())
        {
            var file = FileName(date);
            using (var stream = File.Create(file + ".new"))
            {
                JsonSerializer.Serialize(stream, Entries(date));
                stream.Flush(true);
            }
            File.Move(file + ".new", file, true);
            dirty.Remove(date);
        }
        var cutoff = DateOnly.FromDateTime(DateTime.Now).AddDays(-30);
        foreach (var date in days.Keys.Where(x => x < cutoff).ToArray())
            days.Remove(date);
    }

    /// <summary>重连时补齐最近一个月，常规刷新覆盖跨日尾部。</summary>
    /// <param name="all">是否回传完整历史窗口。</param>
    /// <returns>各路径的小时累计。</returns>
    internal TrafficHour[] Read(bool all)
    {
        var start = DateOnly.FromDateTime(DateTime.Now).AddDays(all ? -30 : -1);
        return days.Keys.Where(d => d >= start).SelectMany(Entries).ToArray();
    }
    #endregion
}
