using System.Net;
using System.Net.Sockets;
using LinkPilot.Core;
using Microsoft.Diagnostics.Tracing.Session;

namespace LinkPilot.Checks;

/// <summary>
/// 仅通过本机回环 TCP/UDP 验证真实采集与认证管道，不修改 WFP 或访问外网
/// </summary>
internal static class SoftwareTrafficLiveChecks
{
    #region 软件流量实时检查
    /// <summary>
    /// 经 UAC 创建只读采集进程，逐项核对 IPv4/IPv6 收发归属，并输出验证证据
    /// </summary>
    /// <param name="reportPath">本次验证报告的绝对文件路径</param>
    internal static async Task RunAsync(string reportPath)
    {
        List<string> report = [];
        try
        {
            using var channel = new ProcessTrafficChannel();
            var sample = await channel.ReadAsync(true);
            report.Add("PASS 流量采集进程启动及双向 SID/PID 认证；未创建网络过滤器");
            foreach (var address in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
            {
                if (address.AddressFamily == AddressFamily.InterNetworkV6 && !Socket.OSSupportsIPv6)
                {
                    report.Add("SKIP 本机未启用 IPv6");
                    continue;
                }
                foreach (var udp in new[] { false, true })
                {
                    sample = await channel.ReadAsync();
                    var before = Find(sample);
                    await TransferAsync(address, udp);
                    var observed = false;
                    for (var i = 0; i < 12; i++)
                    {
                        await Task.Delay(500);
                        sample = await channel.ReadAsync();
                        var after = Find(sample);
                        if (after.Received > before.Received && after.Sent > before.Sent)
                        {
                            report.Add(
                                $"PASS {address.AddressFamily} {(udp ? "UDP" : "TCP")} 本机收发归属：下载 +{after.Received - before.Received} B，上传 +{after.Sent - before.Sent} B"
                            );
                            observed = true;
                            break;
                        }
                    }
                    if (!observed)
                        throw new InvalidOperationException(
                            $"{address.AddressFamily} {(udp ? "UDP" : "TCP")} 未观察到本进程完整路径的收发字节。"
                        );
                }
            }
            report.Add(
                $"采样完整性：未归属 {sample.UnattributedBytes} B；丢事件 {sample.EventsLost}"
            );
            var software = new SoftwareTrafficAggregator().Update(sample, []);
            var rawReceived = sample.Counters.Sum(x => x.Received);
            var rawSent = sample.Counters.Sum(x => x.Sent);
            if (
                software.Sum(x => x.Received) != rawReceived
                || software.Sum(x => x.Sent) != rawSent
            )
                throw new IOException("软件归组前后的累计字节不一致。");
            report.Add(
                $"PASS 真实快照归组：{software.Count(x => x.Received + x.Sent > 0)} 款有流量，上传 {rawSent} B、下载 {rawReceived} B，归组前后守恒"
            );
            foreach (var row in software.OrderByDescending(x => x.Received + x.Sent).Take(5))
                report.Add(
                    $"软件快照：{row.Name} / 上传 {row.Sent} B / 下载 {row.Received} B / {row.Path}"
                );
            var sessionName = sample.SessionName;
            if (
                string.IsNullOrWhiteSpace(sessionName)
                || !TraceEventSession.GetActiveSessionNames().Contains(sessionName)
            )
                throw new IOException("无法确认本次 ETW 会话处于运行状态。");
            channel.Dispose();
            for (
                var i = 0;
                i < 12 && TraceEventSession.GetActiveSessionNames().Contains(sessionName);
                i++
            )
                await Task.Delay(500);
            if (TraceEventSession.GetActiveSessionNames().Contains(sessionName))
                throw new IOException("关闭管道后 ETW 会话未按预期释放：" + sessionName);
            report.Add("PASS 关闭认证管道后已回读确认本次 ETW 会话释放；未触发外网请求");
        }
        catch (Exception error)
        {
            report.Add("FAIL " + error);
            Environment.ExitCode = 1;
        }
        await File.WriteAllLinesAsync(reportPath, report);
        foreach (var line in report)
            Console.WriteLine(line);
    }

    /// <summary>
    /// 只读取当前检查程序完整路径的合计，不将其他进程流量当作验证通过
    /// </summary>
    private static ProcessTrafficCounter Find(ProcessTrafficSnapshot sample) =>
        sample.Counters.FirstOrDefault(x =>
            string.Equals(x.Path, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)
        ) ?? new(Environment.ProcessPath!, 0, 0);

    /// <summary>
    /// 在回环地址双向传输固定数据，不依赖互联网或修改网络规则
    /// </summary>
    private static async Task TransferAsync(IPAddress address, bool udp)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var payload = new byte[udp ? 4096 : 256 * 1024];
        if (udp)
        {
            using var receiver = new UdpClient(new IPEndPoint(address, 0));
            using var sender = new UdpClient(address.AddressFamily);
            var endpoint = (IPEndPoint)receiver.Client.LocalEndPoint!;
            await sender.SendAsync(payload, endpoint, timeout.Token);
            var packet = await receiver.ReceiveAsync(timeout.Token);
            await receiver.SendAsync(packet.Buffer, packet.RemoteEndPoint, timeout.Token);
            var echo = await sender.ReceiveAsync(timeout.Token);
            if (echo.Buffer.Length != payload.Length)
                throw new IOException("UDP 回环载荷不完整。");
            return;
        }
        using var listener = new TcpListener(address, 0);
        listener.Start();
        using var client = new TcpClient(address.AddressFamily);
        var accept = listener.AcceptTcpClientAsync(timeout.Token);
        await client.ConnectAsync(
            address,
            ((IPEndPoint)listener.LocalEndpoint).Port,
            timeout.Token
        );
        using var server = await accept;
        var send = client.GetStream().WriteAsync(payload, timeout.Token);
        await server.GetStream().ReadExactlyAsync(payload, timeout.Token);
        await send;
        var echoSend = server.GetStream().WriteAsync(payload, timeout.Token);
        await client.GetStream().ReadExactlyAsync(payload, timeout.Token);
        await echoSend;
    }
    #endregion
}
