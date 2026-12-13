using LinkPilot.Core;

namespace LinkPilot.Checks;

/// <summary>
/// 验证整机流量差分的边界，不创建网络连接或过滤器
/// </summary>
internal static class TrafficChecks
{
    #region 网卡流量累计检查
    /// <summary>
    /// 使用确定性网卡计数验证启动、间隔、回退、热插拔和跨日行为
    /// </summary>
    internal static void Run()
    {
        var meter = new TrafficAccumulator();
        var now = new DateTimeOffset(2026, 10, 23, 12, 0, 0, TimeSpan.FromHours(8));
        NetworkCounter[] Sample(long received, long sent) => [new("a", "Ethernet", received, sent)];
        var first = meter.Update(Sample(10000, 20000), now, TimeSpan.Zero);
        Require(!first.HasRate && first.Received == 0 && first.Sent == 0, "启动前计数不计入累计");
        var next = meter.Update(Sample(12000, 21000), now.AddSeconds(2), TimeSpan.FromSeconds(2));
        Require(
            next.HasRate
                && next.Download == 1000
                && next.Upload == 500
                && next.Received == 2000
                && next.Sent == 1000,
            "真实两秒间隔差分与方向"
        );
        var reset = meter.Update(Sample(100, 22000), now.AddSeconds(3), TimeSpan.FromSeconds(3));
        Require(
            reset.Received == 2000 && reset.Sent == 2000,
            "计数回退不产生负数或尖峰，另一方向仍有效"
        );
        var added = meter.Update(
            [new("a", "Ethernet", 200, 23000), new("b", "Wi-Fi", 90000, 80000)],
            now.AddSeconds(4),
            TimeSpan.FromSeconds(4)
        );
        Require(added.Received == 2100 && added.Sent == 3000, "新增网卡仅建立基线");
        meter.Update([], now.AddSeconds(5), TimeSpan.FromSeconds(5));
        var returned = meter.Update(
            Sample(8000, 90000),
            now.AddSeconds(6),
            TimeSpan.FromSeconds(6)
        );
        Require(returned.Received == 2100 && !returned.HasRate, "断开重连不补算未知间隔");
        var gap = meter.Update(Sample(9000, 91000), now.AddMinutes(1), TimeSpan.FromMinutes(1));
        Require(gap.Received == 2100 && !gap.HasRate && gap.Gaps > 0, "休眠缺口重新建基线");
        var day = meter.Update(
            Sample(10000, 92000),
            now.AddDays(1),
            TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1)
        );
        Require(day.Received == 0 && day.Sent == 0 && !day.HasRate, "跨日清零且不挪用上一日间隔");
        var invalid = meter.Update(
            Sample(11000, 93000),
            now.AddDays(1),
            TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1)
        );
        Require(!invalid.HasRate && invalid.Received == 0, "零间隔不除零也不累计");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var live = NetworkTrafficSampler.Capture(clock);
        Require(live.Counters.All(x => x.Received >= 0 && x.Sent >= 0), "真实网卡计数非负");
        Require(
            live.Counters.Select(x => x.Id).Distinct().Count() == live.Counters.Count,
            "真实网卡标识唯一"
        );
        Console.WriteLine(
            $"PASS 真实网卡快照：{live.Counters.Count} 个已连接网卡，{live.Failed} 个读取失败"
        );
        Console.WriteLine("PASS 流量边界：启动、方向、实际间隔、回退、热插拔、休眠、跨日、零间隔");
    }

    /// <summary>
    /// 在统计口径不符合预期时终止检查
    /// </summary>
    /// <param name="condition">断言是否成立</param>
    /// <param name="message">失败场景</param>
    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
    #endregion
}
