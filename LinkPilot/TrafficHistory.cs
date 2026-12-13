using System.IO;
using System.Text.Json;
using LinkPilot.Core;

namespace LinkPilot;

/// <summary>按本地日期和采样小时保存增量，组件路径仅用作会话内差分。</summary>
internal sealed class TrafficHistory
{
    #region Field
    private readonly string directory;
    private readonly Dictionary<string, ProcessTrafficCounter> previous = new(
        StringComparer.OrdinalIgnoreCase
    );
    private readonly HashSet<DateOnly> dirty = [];
    private readonly HashSet<DateOnly> unreadable = [];
    private DateOnly? lastDay;
    private Task<string?> writing = Task.FromResult<string?>(null);
    private DateOnly[] pending = [];
    #endregion

    #region Prop
    internal Dictionary<DateOnly, Day> Days { get; } = [];
    internal string Warning { get; private set; } = "";
    #endregion

    #region Ctor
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
    private string FileName(DateOnly date) =>
        Path.Combine(
            directory,
            date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + ".json"
        );

    internal void Reset() => previous.Clear();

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

    /// <summary>后台串行替换每日文件，失败后保留待写日期，关闭时等待最后一次写入。</summary>
    internal void Save(bool closing = false)
    {
        if (!closing && !writing.IsCompleted)
            return;
        Finish();
        if (dirty.Count == 0)
            return;
        pending = dirty.ToArray();
        dirty.Clear();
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
                    File.WriteAllBytes(file + ".new", data);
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

    private void Finish()
    {
        var error = writing.GetAwaiter().GetResult();
        if (error != null)
            dirty.UnionWith(pending);
        Warning = error ?? (unreadable.Count > 0 ? "异常日期只在内存统计，原文件已保留" : "");
    }
    #endregion

    #region 嵌套类型
    internal sealed class Day
    {
        #region Prop
        public bool Incomplete { get; set; }
        public List<Entry> Entries { get; set; } = [];
        #endregion
    }

    internal sealed record Entry(string Id, string Name, string Component, int Hour)
    {
        #region Prop
        public long Down { get; set; }
        public long Up { get; set; }
        #endregion
    }
    #endregion
}
