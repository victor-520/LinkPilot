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
    #region Field
    /// <summary>
    /// 当前显示的软件流量快照
    /// </summary>
    private SoftwareTrafficReading current = reading;
    #endregion

    #region Prop

    /// <summary>
    /// 软件下载速率格式化文本；首样本或监测停止时显示占位符
    /// </summary>
    public string Download =>
        current.HasRate ? TrafficViewModel.FormatBytes(current.Download) + "/s" : "—";

    /// <summary>
    /// 软件下载速率数值，单位为字节每秒
    /// </summary>
    public double DownloadRate => current.Download;

    /// <summary>
    /// 当前软件是否累计到非零流量
    /// </summary>
    public bool HasTraffic => TotalBytes > 0;

    /// <summary>
    /// 软件分组的稳定标识
    /// </summary>
    public string Id => current.Id;

    /// <summary>
    /// 软件显示名称
    /// </summary>
    public string Name => current.Name;

    /// <summary>
    /// 软件主程序路径
    /// </summary>
    public string Path => current.Path;

    /// <summary>
    /// 接收字节数的格式化文本
    /// </summary>
    public string Received => TrafficViewModel.FormatBytes(current.Received);

    /// <summary>
    /// 接收累计字节数
    /// </summary>
    public long ReceivedBytes => current.Received;

    /// <summary>
    /// 发送字节数的格式化文本
    /// </summary>
    public string Sent => TrafficViewModel.FormatBytes(current.Sent);

    /// <summary>
    /// 发送累计字节数
    /// </summary>
    public long SentBytes => current.Sent;

    /// <summary>
    /// 收发累计字节总数
    /// </summary>
    public long TotalBytes => current.Received + current.Sent;

    /// <summary>
    /// 下载和上传速率之和，单位为字节每秒
    /// </summary>
    public double TotalRate => current.Download + current.Upload;

    /// <summary>
    /// 软件上传速率格式化文本；首样本或监测停止时显示占位符
    /// </summary>
    public string Upload =>
        current.HasRate ? TrafficViewModel.FormatBytes(current.Upload) + "/s" : "—";

    /// <summary>
    /// 软件上传速率数值，单位为字节每秒
    /// </summary>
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
/// 独立于联网控制的按软件监测，优先连接后台服务，未安装时使用管理员采集通道
/// </summary>
public sealed class SoftwareTrafficViewModel : Observable, IDisposable
{
    #region Field
    /// <summary>
    /// 获取当前软件目录的函数，采样时用于归组进程路径
    /// </summary>
    private readonly Func<IReadOnlyList<SoftwareGroup>> groups;

    /// <summary>
    /// 每分钟刷新软件累计和区间平均速率
    /// </summary>
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMinutes(1) };

    /// <summary>
    /// 对完整进程快照累计并计算软件速率
    /// </summary>
    private SoftwareTrafficAggregator aggregator = new();

    /// <summary>
    /// 是否正在处理快照，防止重叠读取
    /// </summary>
    private bool busy;

    /// <summary>由统计页共享的每日历史。</summary>
    private TrafficHistory? history;

    /// <summary>等待正在进行的采样结束后再请求最终快照。</summary>
    private readonly SemaphoreSlim sampling = new(1);

    /// <summary>本次连接是否使用独立服务。</summary>
    private bool service;

    /// <summary>停止或退出过程中禁止定时采样和重复启动。</summary>
    private bool finishing;

    /// <summary>最终快照已移交，写失败后只重试落盘。</summary>
    private bool drained;

    /// <summary>待完成的停止或退出操作。</summary>
    private Task? completion;

    /// <summary>
    /// 当前管理员采集通道；空值表示未运行
    /// </summary>
    private ProcessTrafficChannel? channel;

    /// <summary>
    /// 当前采集状态或错误详情
    /// </summary>
    private string state = "未开启软件流量监测";

    /// <summary>
    /// 是否已释放视图模型
    /// </summary>
    private bool disposed;

    /// <summary>
    /// 当前采集时间、归属覆盖和数据完整性说明
    /// </summary>
    private string coverage = "点击开始监测并完成管理员授权；显示今日已归档的累计流量。";

    /// <summary>
    /// 最近一次启动或采集是否失败
    /// </summary>
    private bool failed;

    /// <summary>
    /// 失败发生在已有有效采样之后
    /// </summary>
    private bool failedAfterSample;

    /// <summary>
    /// 最近快照是否报告事件丢失
    /// </summary>
    private bool hasLostEvents;

    /// <summary>
    /// 当前会话是否至少收到一份有效快照
    /// </summary>
    private bool hasSample;

    /// <summary>
    /// 本次程序运行中是否尝试过启动监测
    /// </summary>
    private bool hasStarted;

    /// <summary>
    /// 是否仅显示已采集到流量的软件
    /// </summary>
    private bool showOnlyActive = true;

    /// <summary>
    /// 当前软件名称或路径搜索词
    /// </summary>
    private string search = "";

    /// <summary>
    /// 尚未能归属到已知进程路径的字节数文本
    /// </summary>
    private string unattributed = "—";

    /// <summary>
    /// 最近快照报告的丢失事件数量文本
    /// </summary>
    private string eventsLost = "—";

    /// <summary>
    /// 监测状态或软件流量行更新时触发
    /// </summary>
    public event Action? Updated;

    /// <summary>
    /// 收到完整快照和软件归组结果时触发
    /// </summary>
    internal event Action<ProcessTrafficSnapshot, IReadOnlyList<SoftwareTrafficReading>>? Sampled;

    #endregion
    #region Prop
    /// <summary>正常启动时记录服务是否已配置，覆盖启动扫描尚未完成就退出的情况。</summary>
    internal bool BackgroundEnabled { get; set; }

    /// <summary>
    /// 当前采集覆盖范围、累计时段和完整性说明
    /// </summary>
    public string Coverage => coverage;

    /// <summary>
    /// 无可显示行时解释当前空状态的详细原因和操作提示
    /// </summary>
    public string EmptyDetail =>
        IsStarting ? "请完成管理员授权，采集开始后此处将自动更新。"
        : failed ? "可在上方查看错误详情，确认后重新开始监测。"
        : IsRunning || Rows.Count != 0 ? "尝试清空搜索，或关闭仅显示已采集到流量的软件。"
        : "完成管理员授权后开始采集；此处不会将未知流量显示为 0。";

    /// <summary>
    /// 无可显示行时对应的状态标题
    /// </summary>
    public string EmptyHeading =>
        IsStarting ? "正在启动软件流量监测"
        : failed
            ? failedAfterSample ? "软件流量监测失败"
                : "软件流量监测未能启动"
        : IsRunning ? "暂无符合条件的软件"
        : hasStarted && Rows.Count != 0 ? "没有匹配的软件"
        : hasStarted ? "监测已停止，暂无采集数据"
        : "尚未开启软件流量监测";

    /// <summary>
    /// 最近一次采样报告的 ETW 丢失事件数量
    /// </summary>
    public string EventsLost => eventsLost;

    /// <summary>
    /// 当前会话是否发生启动或采集错误
    /// </summary>
    public bool HasFailed => failed;

    /// <summary>
    /// 最近一次采样是否报告事件丢失
    /// </summary>
    public bool HasLostEvents => hasLostEvents;

    /// <summary>
    /// 当前筛选结果中是否存在可见行
    /// </summary>
    public bool HasVisibleRows => !RowsView.IsEmpty;

    /// <summary>
    /// 采集通道已启动且至少收到一份快照
    /// </summary>
    public bool IsCollecting => IsRunning && hasSample;

    /// <summary>
    /// 是否已建立采集通道
    /// </summary>
    public bool IsRunning => channel != null;

    /// <summary>
    /// 采集通道已启动但尚未收到首份快照
    /// </summary>
    public bool IsStarting => IsRunning && !hasSample;

    /// <summary>
    /// 面向界面的简短监测状态标签
    /// </summary>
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

    /// <summary>
    /// 当前已归组的软件流量行
    /// </summary>
    public ObservableCollection<SoftwareTrafficRow> Rows { get; } = [];

    /// <summary>
    /// 最近一次快照计算出的软件流量结果
    /// </summary>
    public IReadOnlyList<SoftwareTrafficReading> Readings { get; private set; } = [];

    /// <summary>
    /// 按搜索条件和活动状态筛选、排序后的软件行视图
    /// </summary>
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

    /// <summary>
    /// 获取或设置是否隐藏尚无累计流量的软件
    /// </summary>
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

    /// <summary>
    /// 请求启动管理员采集会话的命令
    /// </summary>
    public ICommand Start { get; }

    /// <summary>
    /// 当前采集状态或错误详情
    /// </summary>
    public string State => state;

    /// <summary>
    /// 停止当前采集会话的命令
    /// </summary>
    public ICommand Stop { get; }

    /// <summary>
    /// 最近快照中未归属流量的格式化数量
    /// </summary>
    public string Unattributed => unattributed;

    #endregion
    #region Ctor
    /// <summary>
    /// 创建软件流量监测视图模型并配置可筛选、排序的结果列表
    /// </summary>
    /// <param name="groups">获取当前已发现软件分组的函数</param>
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
            () => !disposed && channel == null && !busy && !finishing
        );
        Stop = new ActionCommand(async _ => await StopAsync(), () => channel != null && !finishing);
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
    /// <summary>启动时即显示已落盘的今日累计，不依赖管理员授权。</summary>
    /// <param name="source">统计页共享历史。</param>
    internal void AttachHistory(TrafficHistory source)
    {
        history = source;
        RestoreDay(DateOnly.FromDateTime(DateTime.Now));
    }

    /// <summary>按当前本地日期刷新累计，跨日不保留旧速率。</summary>
    /// <param name="date">当前显示日期。</param>
    internal void RestoreDay(DateOnly date)
    {
        if (history == null)
            return;
        UpdateRows(history.Totals(date, []));
        NotifyEmptyState();
        Updated?.Invoke();
    }

    /// <summary>按软件标识复用界面行，保留已退出程序的今日累计。</summary>
    /// <param name="values">完整的当日读数。</param>
    private void UpdateRows(IReadOnlyList<SoftwareTrafficReading> values)
    {
        Readings = values;
        var existing = Rows.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var reading in values)
            if (existing.Remove(reading.Id, out var row))
                row.Update(reading);
            else
                Rows.Add(new(reading));
        foreach (var removed in existing.Values)
            Rows.Remove(removed);
    }

    /// <summary>连接后台服务或按需启动独立采集，冒烟模式仅使用隔离通道。</summary>
    /// <param name="attach">只连接已有服务，不恢复用户手动暂停的采集。</param>
    /// <param name="smoke">仅供原有真实回环检查。</param>
    internal async Task StartAsync(bool attach = false, bool smoke = false)
    {
        if (disposed || finishing || channel != null)
            return;
        service = !smoke && TrafficServiceClient.Installed;
        drained = false;
        timer.Interval = smoke ? TimeSpan.FromSeconds(1) : TimeSpan.FromMinutes(1);
        hasStarted = true;
        hasSample = false;
        failed = false;
        failedAfterSample = false;
        hasLostEvents = false;
        unattributed = "—";
        eventsLost = "—";
        aggregator = new();

        channel = new();
        state = service ? "正在连接流量服务…" : "正在启动软件流量监测，请完成管理员授权…";
        Publish();
        await SampleAsync(true, attach);
        if (channel != null && !disposed && !finishing)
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
    /// <param name="start">是否首次连接。</param>
    /// <param name="attach">是否保留服务暂停状态。</param>
    /// <param name="final">是否立即归档并等待确认。</param>
    /// <param name="pause">是否同时暂停服务。</param>
    private async Task SampleAsync(
        bool start = false,
        bool attach = false,
        bool final = false,
        bool pause = false
    )
    {
        if (!final && (busy || finishing))
            return;
        await sampling.WaitAsync();
        var active = channel;
        if (disposed || active == null || drained)
        {
            sampling.Release();
            return;
        }
        busy = true;
        CommandManager.InvalidateRequerySuggested();
        try
        {
            var snapshot = service
                ? await TrafficServiceClient.RequestAsync(
                    final
                        ? pause
                            ? "pause"
                            : "flush"
                        : start
                            ? attach
                                ? "attach"
                                : "start"
                            : "read"
                )
                : await active.ReadAsync(start, final);
            if (disposed || !ReferenceEquals(active, channel))
                return;

            var known = groups();
            var readings = await Task.Run(() => aggregator.Update(snapshot, known));
            if (disposed || !ReferenceEquals(active, channel))
                return;
            history?.Import(snapshot, known);
            if (final && (!service || pause))
                drained = true;
            var date = DateOnly.FromDateTime(snapshot.LocalTime.DateTime);
            UpdateRows(history?.Totals(date, readings) ?? readings);
            history?.Commit();
            Sampled?.Invoke(snapshot, Readings);
            if (snapshot.Message == "paused")
            {
                StopMonitoring();
                return;
            }
            failed = false;
            hasSample = true;
            hasLostEvents = snapshot.EventsLost != 0;
            unattributed = TrafficViewModel.FormatBytes(snapshot.UnattributedBytes);
            eventsLost = snapshot.EventsLost.ToString("N0");
            state =
                snapshot.EventsLost == 0
                    ? service
                        ? "后台服务监测中 · 每分钟刷新"
                        : "本次运行监测中 · 每分钟刷新"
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
            if (final)
                throw;
            if (!service && !hasSample && start && !drained)
                StopMonitoring();
            failed = true;
            failedAfterSample = hasSample;
            state =
                (channel == null ? "监测失败，可重新开始：" : "采样或归档失败，将重试：")
                + error.Message;
            Publish();
        }
        finally
        {
            busy = false;
            sampling.Release();
            CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>用户手动停止时暂停服务，保存失败仍可再次点击。</summary>
    internal async Task StopAsync()
    {
        try
        {
            await FinishAsync(true);
        }
        catch (Exception error)
        {
            state = "停止前归档失败，请重试：" + error.Message;
            failed = true;
            Publish();
        }
    }

    /// <summary>与进行中的停止操作共享任务，只有归档确认成功后才允许关闭。</summary>
    /// <param name="pause">手动停止时暂停服务，退出界面时保持服务运行。</param>
    /// <returns>包含写入结果的完成任务。</returns>
    internal Task FinishAsync(bool pause = false)
    {
        if (completion is { IsCompleted: false })
            return completion;
        return completion = FinishCoreAsync(pause);
    }

    /// <summary>串行等待末次快照和本地归档。</summary>
    /// <param name="pause">是否同时暂停后台服务。</param>
    private async Task FinishCoreAsync(bool pause)
    {
        finishing = true;
        timer.Stop();
        try
        {
            if (!pause && BackgroundEnabled && !hasStarted && channel == null)
                await TrafficServiceClient.RequestAsync("flush");
            await SampleAsync(final: true, pause: pause);
            history?.Commit();
            StopMonitoring();
        }
        finally
        {
            finishing = false;
            if (channel != null && !drained && !disposed)
                timer.Start();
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
        Readings = Readings
            .Select(x => x with { HasRate = false, Download = 0, Upload = 0 })
            .ToArray();
        foreach (var row in Rows)
            row.Stop();
        state = "软件流量监测已停止";
        Publish();
        Updated?.Invoke();
    }
    #endregion
}
