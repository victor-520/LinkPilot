using LinkPilot.Core;

namespace LinkPilot.Checks;

/// <summary>
/// 验证全禁模式单应用例外及原生过滤器描述，不安装实际 WFP 规则
/// </summary>
internal static class PolicyExceptionChecks
{
    /// <summary>
    /// 验证多应用放行、撤销、路径归一化、配置兼容及放行规则仲裁属性
    /// </summary>
    internal static void Run()
    {
        const string first = @"C:\Apps\a.exe";
        const string second = @"C:\Apps\b.exe";
        var blocked = new Policy { Mode = "all" };
        var one = blocked.ToggleApplication(first);
        Require(
            one.Mode == "all" && !one.IsBlocked(first) && one.IsBlocked(second),
            "全禁下只放行当前应用"
        );
        Require(blocked.Allowed.Count == 0, "行内操作不修改旧快照");
        var two = one.ToggleApplication(second);
        Require(
            two.Plan()
                .Any(x =>
                    x.Permit
                    && x.Path != null
                    && Policy.SamePath(
                        x.Path,
                        Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.System),
                            "svchost.exe"
                        )
                    )
                ),
            "全禁存在软件放行时必须保留系统 DNS 专用例外"
        );
        Require(
            !two.IsBlocked(first) && !two.IsBlocked(second) && two.IsBlocked(@"C:\Apps\new.exe"),
            "多应用例外与新应用仍默认阻止"
        );
        var removed = two.ToggleApplication(@"c:\apps\A.exe");
        Require(removed.IsBlocked(first) && !removed.IsBlocked(second), "忽略大小写撤销指定例外");
        Require(
            removed.ToggleApplication(second).Plan().Single().Path == null,
            "撤销全部例外恢复纯全禁"
        );
        var restored = System.Text.Json.JsonSerializer.Deserialize<Policy>(
            System.Text.Json.JsonSerializer.Serialize(two)
        )!;
        Require(!restored.IsBlocked(first) && !restored.IsBlocked(second), "例外可序列化和恢复");
        Require(
            System.Text.Json.JsonSerializer.Deserialize<Policy>("{\"Mode\":\"all\"}")!.Allowed.Count
                == 0,
            "旧配置无例外列表时保持纯全禁"
        );
        var custom = new Policy().ToggleApplication(first);
        Require(
            custom.IsBlocked(first)
                && !custom.IsBlocked(second)
                && !custom.ToggleApplication(first).IsBlocked(first),
            "自定义模式切换行为保持"
        );
        Require(
            new Policy { Mode = "exclusive", Target = first }.IsBlocked(second),
            "独占仍阻止其他应用"
        );
        var plans = two.Plan();
        var duplicate = new Policy { Mode = "all", Allowed = [first, @"c:\apps\A.exe"] };
        Require(duplicate.Plan().Count == 7, "放行例外按完整路径忽略大小写去重并附加系统重连例外");
        Require(
            plans.Count == 8
                && plans.Count(x => x.Permit && !x.DnsOnly && x.Support == NetworkSupport.None) == 2
                && plans.Count(x => x.DnsOnly) == 1
                && plans.Single(x => !x.Permit).Path == null,
            "全禁默认规则加逐应用允许例外"
        );
        var layer = Guid.NewGuid();
        var sublayer = Guid.NewGuid();
        var permit = Wfp.BuildFilter(plans.First(x => x.Permit), layer, sublayer, new IntPtr(1));
        var deny = Wfp.BuildFilter(plans.Single(x => !x.Permit), layer, sublayer, IntPtr.Zero);
        Require(
            permit.Action.Type == 0x1002 && deny.Action.Type == 0x1001,
            "原生动作正确映射允许与阻止"
        );
        Require(
            permit.Weight.Type == 1
                && deny.Weight.Type == 1
                && permit.Weight.UInt8 > deny.Weight.UInt8,
            "同子层允许例外权重高于全禁"
        );
        Require(
            permit.Flags == 0
                && permit.Count == 1
                && deny.Count == 0
                && permit.SubLayer == deny.SubLayer,
            "软允许保留系统裁决且限定同子层应用条件"
        );
        var rejected = false;
        try
        {
            Wfp.BuildFilter(new(null, false, true), layer, sublayer, IntPtr.Zero);
        }
        catch (InvalidOperationException)
        {
            rejected = true;
        }
        Require(rejected, "拒绝无条件放行，避免意外放开全部应用");
        Require(!blocked.Plan().Any(x => x.DnsOnly), "纯全禁不留下 DNS 例外");
        Require(!custom.Plan().Any(x => x.DnsOnly), "自定义模式不新增 DNS 例外");
        var dns = plans.Single(x => x.DnsOnly);
        var dnsConditions = Wfp.BuildDnsConditions(new IntPtr(1), new IntPtr(2), 17);
        Require(
            dnsConditions.Length == 4
                && dnsConditions.All(x => x.Match == 0)
                && dnsConditions[0].Value.Type == 12
                && dnsConditions[1].Value.Type == 14
                && dnsConditions[2].Value.Type == 1
                && dnsConditions[2].Value.UInt8 == 17
                && dnsConditions[3].Value.Type == 2
                && dnsConditions[3].Value.UInt16 == 53,
            "DNS 原生条件同时限定宿主、服务身份、UDP 协议及 53 端口"
        );
        var dnsFilter = Wfp.BuildFilter(
            dns,
            new Guid("c38d57d1-05a7-4c33-904f-7fbceee60e82"),
            sublayer,
            new IntPtr(1),
            4
        );
        Require(dnsFilter.Count == 4 && dnsFilter.Flags == 0, "DNS 使用四条件软允许");
        rejected = false;
        try
        {
            Wfp.BuildFilter(dns, layer, sublayer, new IntPtr(1), 4);
        }
        catch (InvalidOperationException)
        {
            rejected = true;
        }
        Require(rejected, "DNS 例外不能用于入站或任意其他层");
        rejected = false;
        try
        {
            Wfp.BuildFilter(
                dns,
                new Guid("c38d57d1-05a7-4c33-904f-7fbceee60e82"),
                sublayer,
                new IntPtr(1)
            );
        }
        catch (InvalidOperationException)
        {
            rejected = true;
        }
        Require(rejected, "DNS 例外不能退化为单条件宿主放行");
        Console.WriteLine("PASS 全禁单应用操作、例外增删、配置兼容与原生规则描述；未安装过滤器");
    }

    /// <summary>
    /// 报告未满足的全禁例外约束
    /// </summary>
    /// <param name="condition">约束是否成立</param>
    /// <param name="message">失败场景</param>
    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
