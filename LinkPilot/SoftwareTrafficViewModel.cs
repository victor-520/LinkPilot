using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using LinkPilot.Core;

namespace LinkPilot;

/// <summary>
/// 软件流量表格的一行，保留数值排序能力并明确首样本或监测停止时速率不可用
/// </summary>
public sealed class SoftwareTrafficRow(SoftwareTrafficReading reading) : Observable
{
    #region Prop
    private SoftwareTrafficReading current = reading;
    public string Download =>
        current.HasRate ? TrafficViewModel.FormatBytes(current.Download) + "/s" : "—";
    public double DownloadRate => current.Download;
    public bool HasTraffic => TotalBytes > 0;
    public string Id => current.Id;
    public string Name => current.Name;
    public string Path => current.Path;
    public string Received => TrafficViewModel.FormatBytes(current.Received);
    public long ReceivedBytes => current.Received;
    public string Sent => TrafficViewModel.FormatBytes(current.Sent);
    public long SentBytes => current.Sent;
    public long TotalBytes => current.Received + current.Sent;
    public double TotalRate => current.Download + current.Upload;
    public string Upload =>
        current.HasRate ? TrafficViewModel.FormatBytes(current.Upload) + "/s" : "—";
    public double UploadRate => current.Upload;
    #endregion

    #region 软件流量行更新
    /// <summary>
    /// 监测停止后保留累计，但不将最后一次速度冒充实时数据
    /// </summary>
    public void Stop() => Update(current with { HasRate = false, Download = 0, Upload = 0 });

    /// <summary>
    /// 更新当前行而不重建表格，保留排序和选择
    /// </summary>
    public void Update(SoftwareTrafficReading value)
    {
        current = value;
        foreach (
            var name in new[]
            {
                nameof(Name),
                nameof(Path),
                nameof(DownloadRate),
                nameof(TotalRate),
                nameof(TotalBytes),
                nameof(HasTraffic),
                nameof(UploadRate),
                nameof(ReceivedBytes),
                nameof(SentBytes),
                nameof(Download),
                nameof(Upload),
                nameof(Received),
                nameof(Sent),
            }
        )
            Notify(name);
    }
    #endregion
}

/// <summary>
/// 独立于联网控制的按软件监测，用户显式启动一次 UAC，后台每秒读取真实快照
/// </summary>
public sealed class SoftwareTrafficViewModel : Observable, IDisposable
{
    #region Field
    private readonly Func<IReadOnlyList<SoftwareGroup>> groups;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private SoftwareTrafficAggregator aggregator = new();
    private bool busy;
    private ProcessTrafficChannel? channel;
    private string state = "未开启软件流量监测";
    private bool disposed;
    private string coverage = "点击开始监测并完成管理员授权；累计从本次监测开始计算。";
    private bool failed;
    private bool failedAfterSample;
    private bool hasLostEvents;
    private bool hasSample;
    private bool hasStarted;
    private bool showOnlyActive = true;
    private string search = "";
    private string unattributed = "—";
    private string eventsLost = "—";
    public event Action? Updated;
    internal event Action<ProcessTrafficSnapshot, IReadOnlyList<SoftwareTrafficReading>>? Sampled;

    #endregion
    #region Prop
    public string Coverage => coverage;
    public string EmptyDetail =>
        IsStarting ? "请完成管理员授权，采集开始后此处将自动更新。"
        : failed ? "可在上方查看错误详情，确认后重新开始监测。"
        : IsRunning || Rows.Count != 0 ? "尝试清空搜索，或关闭仅显示已采集到流量的软件。"
        : "完成管理员授权后开始采集；此处不会将未知流量显示为 0。";

    public string EmptyHeading =>
        IsStarting ? "正在启动软件流量监测"
        : failed
            ? failedAfterSample ? "软件流量监测失败"
                : "软件流量监测未能启动"
        : IsRunning ? "暂无符合条件的软件"
        : hasStarted && Rows.Count != 0 ? "没有匹配的软件"
        : hasStarted ? "监测已停止，暂无采集数据"
        : "尚未开启软件流量监测";

    public string EventsLost => eventsLost;
    public bool HasFailed => failed;
    public bool HasLostEvents => hasLostEvents;
    public bool HasVisibleRows => !RowsView.IsEmpty;
    public bool IsCollecting => IsRunning && hasSample;
    public bool IsRunning => channel != null;
    public bool IsStarting => IsRunning && !hasSample;
    public string MonitorLabel =>
        failed
            ? failedAfterSample
                ? "监测失败"
                : "启动失败"
            : IsStarting
                ? "启动中"
                : IsCollecting
                    ? hasLostEvents
                        ? "统计不完整"
                        : "监测中"
                    : hasStarted
                        ? "已停止"
                        : "未开启";
    public ObservableCollection<SoftwareTrafficRow> Rows { get; } = [];
    public IReadOnlyList<SoftwareTrafficReading> Readings { get; private set; } = [];
    public ICollectionView RowsView { get; }

    /// <summary>
    /// 只筛选已发布的软件名称与路径，不修改采集范围或采集会话
    /// </summary>
    public string Search
    {
        get => search;
        set
        {
            if (search == value)
                return;
            search = value;
            RowsView.Refresh();
            Notify();
            NotifyEmptyState();
        }
    }

    public bool ShowOnlyActive
    {
        get => showOnlyActive;
        set
        {
            if (showOnlyActive == value)
                return;
            showOnlyActive = value;
            RowsView.Refresh();
            Notify();
            NotifyEmptyState();
        }
    }

    public ICommand Start { get; }
    public string State => state;
    public ICommand Stop { get; }
    public string Unattributed => unattributed;

    #endregion
    #region Ctor
    public SoftwareTrafficViewModel(Func<IReadOnlyList<SoftwareGroup>> groups)
    {
        this.groups = groups;
        RowsView = CollectionViewSource.GetDefaultView(Rows);
        RowsView.Filter = row =>
            row is SoftwareTrafficRow traffic
            && (!showOnlyActive || traffic.HasTraffic)
            && (
                traffic.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase)
                || traffic.Path.Contains(search, StringComparison.OrdinalIgnoreCase)
            );
        RowsView.SortDescriptions.Add(
            new(nameof(SoftwareTrafficRow.TotalRate), ListSortDirection.Descending)
        );
        RowsView.SortDescriptions.Add(
            new(nameof(SoftwareTrafficRow.TotalBytes), ListSortDirection.Descending)
        );
        RowsView.SortDescriptions.Add(
            new(nameof(SoftwareTrafficRow.Name), ListSortDirection.Ascending)
        );
        if (RowsView is ICollectionViewLiveShaping live)
        {
            if (live.CanChangeLiveSorting)
                live.IsLiveSorting = true;
            if (live.CanChangeLiveFiltering)
            {
                live.LiveFilteringProperties.Add(nameof(SoftwareTrafficRow.HasTraffic));
                live.IsLiveFiltering = true;
            }
        }
        Start = new ActionCommand(
            async _ => await StartAsync(),
            () => !disposed && channel == null && !busy
        );
        Stop = new ActionCommand(_ => StopMonitoring(), () => channel != null);
        timer.Tick += OnTick;
    }

    #endregion
    #region Override IDisposable
    /// <inheritdoc />
    public void Dispose()
    {
        disposed = true;
        StopMonitoring();
        timer.Tick -= OnTick;
    }

    #endregion
    #region 流量采样
    /// <summary>
    /// 显式创建采集会话；拒绝 UAC 或采集失败时保持可重试状态
    /// </summary>
    internal async Task StartAsync()
    {
        hasStarted = true;
        hasSample = false;
        failed = false;
        failedAfterSample = false;
        hasLostEvents = false;
        unattributed = "—";
        eventsLost = "—";
        aggregator = new();
        Rows.Clear();
        channel = new();
        state = "正在启动软件流量监测，请完成管理员授权…";
        Publish();
        await SampleAsync(true);
        if (channel != null && !disposed)
            timer.Start();
    }

    /// <summary>
    /// 搜索、筛选和采集快照更新后同步空态，区分未知、停止和无匹配
    /// </summary>
    private void NotifyEmptyState()
    {
        Notify(nameof(HasVisibleRows));
        Notify(nameof(EmptyHeading));
        Notify(nameof(EmptyDetail));
    }

    /// <summary>
    /// 使用独立计时器，避免软件扫描或网络操作阻塞监测速率
    /// </summary>
    private async void OnTick(object? sender, EventArgs e) => await SampleAsync();

    /// <summary>
    /// 发布监测状态并刷新命令可用性
    /// </summary>
    private void Publish()
    {
        Notify(nameof(State));
        Notify(nameof(Coverage));
        Notify(nameof(IsRunning));
        Notify(nameof(IsStarting));
        Notify(nameof(IsCollecting));
        Notify(nameof(HasFailed));
        Notify(nameof(HasLostEvents));
        Notify(nameof(MonitorLabel));
        Notify(nameof(Unattributed));
        Notify(nameof(EventsLost));
        NotifyEmptyState();
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>
    /// 串行读取快照，迟到结果不覆盖新会话；连接失败后停止且不自动重复提权
    /// </summary>
    private async Task SampleAsync(bool start = false)
    {
        if (busy || disposed || channel == null)
            return;
        var active = channel;
        busy = true;
        CommandManager.InvalidateRequerySuggested();
        try
        {
            var snapshot = await active.ReadAsync(start);
            if (disposed || !ReferenceEquals(active, channel))
                return;
            var known = groups();
            var currentAggregator = aggregator;
            var readings = await Task.Run(() => currentAggregator.Update(snapshot, known));
            if (disposed || !ReferenceEquals(active, channel))
                return;
            Readings = readings;
            Sampled?.Invoke(snapshot, readings);
            hasSample = true;
            hasLostEvents = snapshot.EventsLost != 0;
            unattributed = TrafficViewModel.FormatBytes(snapshot.UnattributedBytes);
            eventsLost = snapshot.EventsLost.ToString("N0");
            var existing = Rows.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
            foreach (var reading in Readings)
            {
                if (existing.Remove(reading.Id, out var row))
                    row.Update(reading);
                else
                    Rows.Add(new(reading));
            }
            foreach (var removed in existing.Values)
                Rows.Remove(removed);
            state =
                snapshot.EventsLost == 0
                    ? "软件流量监测中 · 约每秒刷新"
                    : "软件流量监测中 · 已丢失事件，统计不完整";
            coverage =
                $"{snapshot.LocalTime:yyyy-MM-dd HH:mm:ss} · {Readings.Count(x => x.Received + x.Sent > 0)} / {Readings.Count} 款有流量 · 上传 {TrafficViewModel.FormatBytes(Readings.Sum(x => x.Sent))} / 下载 {TrafficViewModel.FormatBytes(Readings.Sum(x => x.Received))} · 未归属 {TrafficViewModel.FormatBytes(snapshot.UnattributedBytes)} · 丢失 {snapshot.EventsLost} 个事件";
            Publish();
            Updated?.Invoke();
        }
        catch (Exception error)
        {
            if (disposed || !ReferenceEquals(active, channel))
                return;
            StopMonitoring();
            failed = true;
            failedAfterSample = hasSample;
            state = "软件流量监测失败，可重新开始：" + error.Message;
            Publish();
        }
        finally
        {
            busy = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>
    /// 关闭独立采集连接，保留累计快照并清除旧速率
    /// </summary>
    private void StopMonitoring()
    {
        timer.Stop();
        channel?.Dispose();
        channel = null;
        Readings = [];
        foreach (var row in Rows)
            row.Stop();
        state = "软件流量监测已停止";
        Publish();
        Updated?.Invoke();
    }
    #endregion
}
