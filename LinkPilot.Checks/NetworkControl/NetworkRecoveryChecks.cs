using LinkPilot.Core;

namespace LinkPilot.Checks;

/// <summary>
/// 验证断线恢复所需的系统例外和隔离边界；不改变网卡状态、不安装 WFP 过滤器
/// </summary>
internal static class NetworkRecoveryChecks
{
    #region 网络恢复检查
    /// <summary>
    /// 验证系统网络例外在策略和 WFP 条件构造中的范围限制
    /// </summary>
    internal static void Run()
    {
        const string target = @"C:\Apps\GameViewer\bin\GameViewer.exe";
        const string unrelated = @"C:\Apps\Other\other.exe";
        var policies = new[]
        {
            new Policy { Mode = "exclusive", Target = target },
            new Policy
            {
                Mode = "exclusive",
                Target = target,
                ExclusivePaths = [target],
            },
            new Policy { Mode = "all", Allowed = [target] },
        };
        var ipv4 = new Guid("c38d57d1-05a7-4c33-904f-7fbceee60e82");
        var ipv6 = new Guid("4a72393b-319f-44bc-84c3-ba54dcb3b6b4");
        var inbound4 = new Guid("e1cd9fe7-f4b5-4273-96c0-592e487b8650");
        var inbound6 = new Guid("a3b42c97-9f04-4672-b87e-cee9c483257f");
        foreach (var policy in policies)
        {
            Require(
                !policy.IsBlocked(target) && policy.IsBlocked(unrelated),
                "网络依赖不放行其他软件"
            );
            var plans = policy.Plan();
            var dns = plans.Single(p => p.DnsOnly);
            var bindings = Wfp.ServiceBindings(policy.Mode, dns).ToArray();
            string[] services =
                policy.Mode == "all" ? ["Dnscache", "NlaSvc", "netprofm"] : ["Dnscache"];
            Require(
                bindings.Length == services.Length * 2
                    && Wfp.FilterLayers(dns).SequenceEqual(new[] { ipv4, ipv6 }),
                "系统 DNS 仅匹配 IPv4 和 IPv6 出站层"
            );
            foreach (byte protocol in new byte[] { 6, 17 })
            {
                var query = Wfp.BuildDnsConditions(new IntPtr(1), new IntPtr(2), protocol);
                Require(
                    bindings
                        .Where(b => b.Protocol == protocol)
                        .Select(b => b.Service)
                        .SequenceEqual(services)
                        && query.Length == 4
                        && query[0].Value.Pointer == new IntPtr(1)
                        && query[1].Value.Pointer == new IntPtr(2)
                        && query[2].Value.UInt8 == protocol
                        && query[3].Value.UInt16 == 53,
                    "联网探测 DNS 仅授权指定系统服务的 TCP/UDP 53，独占模式保留原范围"
                );
            }
            Require(
                plans
                    .Where(p => !p.DnsOnly && p.Support == NetworkSupport.None)
                    .All(p => Wfp.ServiceBindings(policy.Mode, p).Single().Service == null),
                "普通应用和兜底阻止规则不附加服务条件"
            );
            var support = plans.Where(x => x.Support != NetworkSupport.None).ToList();
            Require(
                support.Count == 4 && support.All(x => x.Permit),
                "新旧独占及全禁放行都保留重连依赖"
            );
            foreach (var plan in support)
            {
                var conditions = Wfp.BuildNetworkSupportConditions(
                    plan.Support,
                    new IntPtr(1),
                    new IntPtr(2)
                );
                Require(
                    conditions.All(x => x.Match == 0)
                        && conditions[0].Key == new Guid("d78e1e87-8644-4ea5-9437-d809ecefc971")
                        && conditions[0].Value.Type == 12
                        && conditions[0].Value.Pointer == new IntPtr(1)
                        && conditions[1].Key == new Guid("af043a0a-b34d-4f86-979c-c90371af6e66")
                        && conditions[1].Value.Type == 14
                        && conditions[1].Value.Pointer == new IntPtr(2),
                    "系统例外始终联合匹配宿主路径和服务访问身份"
                );
                var layers = Wfp.FilterLayers(plan);
                if (plan.Support is NetworkSupport.DhcpV4 or NetworkSupport.DhcpV6)
                {
                    var v4 = plan.Support == NetworkSupport.DhcpV4;
                    Require(
                        Wfp.ServiceBindings(policy.Mode, plan).Single().Service == "Dhcp"
                            && conditions.Length == 5
                            && conditions[2].Value.UInt8 == 17
                            && conditions[3].Value.UInt16 == (v4 ? 67 : 547)
                            && conditions[4].Key == new Guid("0c1ba1af-5765-453f-af22-a8f791ac775b")
                            && conditions[4].Value.UInt16 == (v4 ? 68 : 546),
                        "DHCP 精确限定 UDP 客户端和服务器端口"
                    );
                    Require(
                        layers.SequenceEqual(
                            v4 ? new[] { ipv4, inbound4 } : new[] { ipv6, inbound6 }
                        ),
                        "DHCP 请求与入站响应覆盖且不跨地址族"
                    );
                }
                else
                {
                    Require(
                        conditions.Length == 4
                            && conditions[2].Value.UInt8 == 6
                            && conditions[3].Value.UInt16 == 80
                            && layers.SequenceEqual(new[] { ipv4, ipv6 }),
                        "联网检测仅允许 HTTP 出站探测"
                    );
                }
                var filter = Wfp.BuildFilter(
                    plan,
                    layers[0],
                    Guid.NewGuid(),
                    new IntPtr(1),
                    (uint)conditions.Length
                );
                Require(
                    filter.Flags == 0 && filter.Action.Type == 0x1002,
                    "系统例外继续服从其他系统策略"
                );
                Reject(() =>
                    Wfp.BuildFilter(
                        plan with
                        {
                            Path = target,
                        },
                        layers[0],
                        Guid.NewGuid(),
                        new IntPtr(1),
                        (uint)conditions.Length
                    )
                );
                Reject(() =>
                    Wfp.BuildFilter(
                        plan,
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        new IntPtr(1),
                        (uint)conditions.Length
                    )
                );
                Reject(() => Wfp.BuildFilter(plan, layers[0], Guid.NewGuid(), new IntPtr(1), 1));
                Reject(() =>
                    Wfp.BuildFilter(
                        plan with
                        {
                            DnsOnly = true,
                        },
                        layers[0],
                        Guid.NewGuid(),
                        new IntPtr(1),
                        (uint)conditions.Length
                    )
                );
            }
        }
        var system = new IntPtr(3);
        var discovery = Wfp.DiscoveryFilters("all", policies[2].Plan(), system).ToArray();
        Require(
            discovery.Length == 6
                && discovery.All(x =>
                    x.Conditions.Length == 4
                    && x.Conditions.All(c => c.Match == 0)
                    && x.Conditions[0].Key == new Guid("d78e1e87-8644-4ea5-9437-d809ecefc971")
                    && x.Conditions[0].Value.Pointer == system
                    && x.Conditions[1].Key == new Guid("3971ef2b-623e-4f9a-8cb1-6e79b806b9a7")
                    && x.Conditions[1].Value.UInt8 == 58
                    && x.Conditions[2].Key == new Guid("0c1ba1af-5765-453f-af22-a8f791ac775b")
                    && x.Conditions[3].Key == new Guid("c35a604d-d22b-4e1a-91b4-68f674ee674b")
                    && x.Conditions[3].Value.UInt16 == 0
                ),
            "IPv6 发现只匹配系统 ICMPv6，代码为零"
        );
        Require(
            discovery
                .Where(x => x.Layer == ipv6)
                .Select(x => x.Conditions[2].Value.UInt16)
                .Order()
                .SequenceEqual(new ushort[] { 133, 135, 136 })
                && discovery
                    .Where(x => x.Layer == inbound6)
                    .Select(x => x.Conditions[2].Value.UInt16)
                    .Order()
                    .SequenceEqual(new ushort[] { 134, 135, 136 }),
            "路由请求仅出站、路由通告仅入站，邻居请求和通告双向匹配"
        );
        var blocked = new Policy { Mode = "all" }.Plan();
        Require(
            !Wfp.DiscoveryFilters("all", blocked, system).Any()
                && !Wfp.DiscoveryFilters("custom", new Policy { Blocked = [target] }.Plan(), system)
                    .Any()
                && policies.Take(2).All(p => !Wfp.DiscoveryFilters(p.Mode, p.Plan(), system).Any()),
            "纯全禁、自定义与独占模式不附加 IPv6 发现例外"
        );
        Require(
            !Wfp.SystemDhcpFilters(new Policy { Blocked = [target] }.Plan(), system).Any(),
            "自定义阻止规则不添加 System 例外"
        );
        foreach (var plans in policies.Select(p => p.Plan()).Append(blocked))
        {
            var dhcp = Wfp.SystemDhcpFilters(plans, system).ToArray();
            Require(
                dhcp.Length == 4
                    && new[] { ipv4, ipv6, inbound4, inbound6 }.All(layer =>
                    {
                        var conditions = dhcp.Single(item => item.Layer == layer).Conditions;
                        var v4 = layer == ipv4 || layer == inbound4;
                        return conditions.Length == 4
                            && conditions[0].Value.Pointer == system
                            && conditions[1].Value.UInt8 == 17
                            && conditions[2].Value.UInt16 == (v4 ? 67 : 547)
                            && conditions[3].Value.UInt16 == (v4 ? 68 : 546);
                    }),
                "System 仅补充双栈 DHCP 客户端端口对"
            );
        }
        Require(
            blocked.Count == 3
                && blocked.Contains(new RulePlan(null, false))
                && blocked.Any(x => x.Permit && !x.DnsOnly && x.Support == NetworkSupport.DhcpV4)
                && blocked.Any(x => x.Permit && !x.DnsOnly && x.Support == NetworkSupport.DhcpV6),
            "纯全禁仅保留双栈 DHCP，不放行应用、DNS 或联网检测"
        );
        Require(
            new Policy { Blocked = [target] }
                .Plan()
                .All(x => !x.Permit),
            "自定义阻止不新增系统放行规则"
        );
        Reject(() =>
            Wfp.BuildNetworkSupportConditions((NetworkSupport)999, new IntPtr(1), new IntPtr(2))
        );
        Reject(() =>
            Wfp.BuildNetworkSupportConditions(NetworkSupport.DhcpV4, IntPtr.Zero, new IntPtr(2))
        );
        Console.WriteLine(
            "PASS 双栈 DHCP、系统 DNS、联网检测、IPv6 邻居发现及软件隔离边界；未安装过滤器"
        );
    }

    /// <summary>
    /// 确认指定操作因输入越界而拒绝执行
    /// </summary>
    /// <param name="action">预期抛出 <see cref="InvalidOperationException"/> 的操作</param>
    private static void Reject(Action action)
    {
        try
        {
            action();
        }
        catch (InvalidOperationException)
        {
            return;
        }
        throw new InvalidOperationException("系统网络例外未拒绝越界条件");
    }

    /// <summary>
    /// 条件不成立时中止检查并报告失败原因
    /// </summary>
    /// <param name="condition">需要成立的检查条件</param>
    /// <param name="message">条件不成立时的失败说明</param>
    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
    #endregion
}
