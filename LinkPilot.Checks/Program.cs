using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using LinkPilot.Core;

if (args is ["--policy-recovery"])
{
    await LinkPilot.Checks.PolicyExceptionChecks.RunRecoveryAsync();
    return;
}

if (
    args.Length == 3
    && args[0] == "--traffic-broker"
    && int.TryParse(args[2], out var trafficParent)
)
{
    await ProcessTrafficChannel.RunBrokerAsync(args[1], trafficParent);
    return;
}
if (args.Length == 2 && args[0] == "--traffic-live")
{
    await LinkPilot.Checks.SoftwareTrafficLiveChecks.RunAsync(args[1]);
    return;
}

if (args.Contains("--scan-services"))
{
    var initial = Scanner.Scan([]);
    var clash = initial.Software.Single(x =>
        Path.GetFileName(x.Path).Equals("clash-verge.exe", StringComparison.OrdinalIgnoreCase)
    );
    var expanded = Scanner.Scan([], [clash.Installation]);
    var group = expanded.Software.Single(x => x.Id == clash.Id);
    var actualCore = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "clash-verge-service",
        "cores",
        "verge-mihomo.exe"
    );
    Check(
        group.Components.Any(x => Policy.SamePath(x.Path, actualCore)),
        "Clash 整组包含 ProgramData 实际代理核心"
    );
    Check(!expanded.Incomplete.Contains(group.Id), "管理员服务组件扫描完整");
    var unrelatedRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "other-product"
    );
    var forged = new SoftwareInstallation(
        "unregistered-service-scan",
        "Fake",
        clash.Path,
        [unrelatedRoot]
    );
    var restricted = Scanner.Scan([], [forged], registeredOnly: true);
    Check(
        restricted.Installations.All(x => x.Id != forged.Id),
        "管理员扫描忽略客户端未登记的目录定义"
    );
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(group));
    return;
}

if (args.Contains("--scan-software"))
{
    var scan = Scanner.Scan([]);
    var selected = scan
        .Software.Where(x =>
            x.Name.Contains("Clash", StringComparison.OrdinalIgnoreCase)
            || x.Name == "Codex"
            || x.Name.Contains("Microsoft Edge", StringComparison.OrdinalIgnoreCase)
        )
        .ToList();
    var expanded = Scanner.Scan([], selected.Select(x => x.Installation));
    foreach (var software in expanded.Software.Where(x => selected.Any(s => s.Id == x.Id)))
        Console.WriteLine(
            $"SCAN {software.Name}: {software.Components.Count} programs; mihomo={software.Components.Any(x => x.Path.EndsWith("verge-mihomo.exe", StringComparison.OrdinalIgnoreCase))}; codex-runtime={software.Components.Any(x => x.Path.Contains(@"OpenAI\Codex\", StringComparison.OrdinalIgnoreCase))}; main={software.Path}"
        );
    Console.WriteLine(
        $"SCAN software={expanded.Software.Count}; incomplete={expanded.Incomplete.Count}; skipped={expanded.Skipped}; no filters installed"
    );
    if (expanded.Incomplete.Count != 0)
        throw new IOException("软件扫描不完整");
    if (expanded.Software.Count(x => x.Name == "Microsoft Edge") > 1)
        throw new InvalidOperationException("Edge 登记别名不应产生多款软件");
    return;
}

LinkPilot.Checks.TrafficChecks.Run();
LinkPilot.Checks.SoftwareTrafficChecks.Run();
LinkPilot.Checks.PolicyExceptionChecks.Run();
LinkPilot.Checks.NetworkRecoveryChecks.Run();
LinkPilot.Checks.SoftwareChecks.Run();
var state = new Policy { Blocked = [@"C:\Apps\a.exe"] };
var copy = state.Copy();
copy.Blocked.Clear();
Check(state.Blocked.Count == 1, "快照隔离");
Check(Policy.Normalize(@"C:\Apps\..\Apps\A.exe") == @"C:\Apps\A.exe", "规范化路径");
Check(Policy.SamePath(@"C:\Apps\a.exe", @"c:\apps\A.exe"), "路径大小写去重");
Check(
    new Policy { Mode = "exclusive", Target = @"C:\Apps\a.exe" }
        .Plan()
        .Where(x => !x.Permit)
        .All(x => x.NotEqual),
    "旧版独占保留反向匹配并附加系统 DNS 例外"
);
Check(
    new Policy { Mode = "all" }
        .Plan()
        .Single(x => !x.Permit)
        .Path == null,
    "全局阻止无应用条件"
);
Check(state.Plan().Single().NotEqual == false, "单应用正向匹配");
Check(new Policy().Plan().Count == 0, "全部允许只移除工具过滤器");
Check(Marshal.SizeOf<Wfp.Value>() == 16, "FWP_VALUE0 x64 布局");
Check(Marshal.SizeOf<Wfp.Filter>() == 200, "FWPM_FILTER0 x64 布局");
Check(Marshal.SizeOf<Wfp.Condition>() == 40, "FWPM_FILTER_CONDITION0 x64 布局");
Check(
    Marshal.OffsetOf<Wfp.Filter>(nameof(Wfp.Filter.Context)).ToInt32() == 152,
    "原生上下文联合体按 8 字节对齐"
);
Check(
    Marshal.OffsetOf<Wfp.Filter>(nameof(Wfp.Filter.EffectiveWeight)).ToInt32() == 184,
    "原生有效权重偏移"
);
using (var identity = WindowsIdentity.GetCurrent())
using (var server = ControlChannel.CreateServer("LinkPilot-check-" + Guid.NewGuid().ToString("N")))
{
    var security = server.GetAccessControl();
    Check(
        Equals(security.GetOwner(typeof(SecurityIdentifier)), identity.User),
        "管道所有者使用用户 SID"
    );
    var rules = security
        .GetAccessRules(true, true, typeof(SecurityIdentifier))
        .Cast<PipeAccessRule>()
        .ToList();
    Check(
        rules.Count == 1
            && rules[0].IdentityReference.Equals(identity.User)
            && rules[0].AccessControlType == AccessControlType.Allow,
        "管道仅授权当前用户 SID"
    );
    Check(security.AreAccessRulesProtected, "管道 ACL 禁用继承");
}
Console.WriteLine("所有非破坏性检查通过；未创建网络过滤器。");

/// <summary>
/// 检查条件并输出通过结果
/// </summary>
/// <param name="ok">需要成立的检查条件</param>
/// <param name="name">检查项名称</param>
static void Check(bool ok, string name)
{
    if (!ok)
        throw new Exception(name);
    Console.WriteLine("PASS " + name);
}
