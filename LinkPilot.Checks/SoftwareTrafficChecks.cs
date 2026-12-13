using LinkPilot.Core;

namespace LinkPilot.Checks;

/// <summary>
/// 使用确定性事件计数验证软件组件归组和速率，不开启 ETW 或修改网络权限
/// </summary>
internal static class SoftwareTrafficChecks
{
    #region 软件流量聚合检查
    /// <summary>
    /// 覆盖多组件、多实例合流、晚出现路径、缺口、丢事件及跨日
    /// </summary>
    internal static void Run()
    {
        var installation = new SoftwareInstallation(
            "suite",
            "测试软件",
            @"C:\Apps\Suite\main.exe",
            [@"C:\Apps\Suite"]
        );
        SoftwareGroup[] groups =
        [
            new(installation, [new(installation.MainPath, "主程序", true, "test")]),
        ];
        var now = new DateTimeOffset(2026, 10, 24, 12, 0, 0, TimeSpan.FromHours(8));
        var meter = new SoftwareTrafficAggregator();
        ProcessTrafficSnapshot Sample(double seconds, long received, long sent, long lost = 0) =>
            new(
                true,
                "",
                now.AddSeconds(seconds),
                seconds,
                [
                    new(installation.MainPath, received, sent),
                    new(@"C:\Apps\Suite\helper.exe", received, sent),
                ],
                0,
                lost
            );
        var first = meter.Update(Sample(1, 100, 50), groups).Single();
        Require(
            first.Received == 200 && first.Sent == 100 && !first.HasRate,
            "组件累计来自本次已采集事件，首样本无速率"
        );
        var next = meter.Update(Sample(3, 1100, 550), groups).Single();
        Require(
            next.Download == 1000 && next.Upload == 500 && next.HasRate,
            "组件按真实两秒间隔汇总收发"
        );
        var added = Sample(4, 1200, 650) with
        {
            Counters = [.. Sample(4, 1200, 650).Counters, new(@"C:\Other\new.exe", 600, 300)],
        };
        var rows = meter.Update(added, groups);
        Require(
            rows.Count == 2 && rows.Single(x => x.Id != "suite").Download == 600,
            "新路径保留真实已采集字节并独立显示"
        );
        var loss = meter.Update(Sample(5, 1300, 750, 2), groups).Single();
        Require(!loss.HasRate, "新增丢事件时不显示完整速率");
        Require(
            !meter.Update(Sample(20, 1400, 850, 2), groups).Single().HasRate,
            "长采样缺口不显示平均尖峰"
        );
        var day = Sample(21, 20, 10, 2) with { LocalTime = now.AddDays(1), ElapsedSeconds = 21 };
        var reset = meter.Update(day, groups).Single();
        Require(
            reset.Received == 40 && reset.Sent == 20 && !reset.HasRate,
            "跨日使用新日期事件累计，清除速率基线"
        );
        var conflict = new SoftwareInstallation(
            "other",
            "冲突软件",
            installation.MainPath,
            [@"C:\Apps\Suite"]
        );
        var ambiguous = new SoftwareTrafficAggregator().Update(
            Sample(1, 100, 50),
            [groups[0], new(conflict, [])]
        );
        Require(
            ambiguous
                .Where(x => x.Id.StartsWith("exe:", StringComparison.Ordinal))
                .Sum(x => x.Received) == 200,
            "同等目录归属冲突时不重复分摊字节"
        );
        Console.WriteLine(
            "PASS 软件流量：组件归组、收发速率、新进程路径、丢事件、采样缺口、跨日、归属冲突"
        );
    }

    /// <summary>
    /// 统计不符合业务口径时终止检查
    /// </summary>
    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
    #endregion
}
