using LinkPilot.Core;

namespace LinkPilot.Checks;

/// <summary>
/// 验证软件归属和整组规则，不读取安装环境、不安装过滤器
/// </summary>
internal static class SoftwareChecks
{
    #region 软件目录与规则检查
    /// <summary>
    /// 验证软件目录归属、升级路径和整组规则行为
    /// </summary>
    internal static void Run()
    {
        var main = new DiscoveredApp(@"C:\Apps\Clash\clash-verge.exe", "Clash Verge", true, "test");
        var core = new DiscoveredApp(@"C:\Apps\Clash\verge-mihomo.exe", "mihomo", false, "test");
        var other = new DiscoveredApp(@"C:\Apps\ClashOther\other.exe", "Other", true, "test");
        var nested = new DiscoveredApp(@"C:\Apps\Clash\Other\other.exe", "Nested", false, "test");
        var definitions = new[]
        {
            new SoftwareInstallation("clash", "Clash Verge", main.Path, [@"C:\Apps\Clash"]),
            new SoftwareInstallation("other", "Nested", nested.Path, [@"C:\Apps\Clash\Other"]),
        };
        var groups = SoftwareCatalog.Group([main, core, other, nested], definitions);
        var clash = groups.Single(x => x.Id == "clash");
        var serviceRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "clash-verge-service"
        );
        var servicePath = Path.Combine(serviceRoot, "bin", "clash-verge-service.exe");
        var serviceCore = core with
        {
            Path = Path.Combine(serviceRoot, "cores", "verge-mihomo.exe"),
        };
        var linked = SoftwareCatalog.WithClashService(definitions[0], servicePath, true);
        Require(
            SoftwareCatalog.Group([main, core, serviceCore], [linked]).Single().Components.Count
                == 3,
            "同一服务二进制的 ProgramData 核心归入主软件"
        );
        Require(
            SoftwareCatalog.WithClashService(definitions[0], servicePath, false) == definitions[0],
            "同名但二进制未确认的服务不得归入主软件"
        );
        Require(
            SoftwareCatalog.WithClashService(
                definitions[0],
                @"C:\Other\bin\clash-verge-service.exe",
                true
            ) == definitions[0],
            "服务归属不扩展到任意外部目录"
        );
        Require(
            clash.Components.Count == 2 && clash.Running,
            "界面与未运行内核同组，任一组件运行即运行"
        );
        Require(groups.Count == 3, "相邻前缀与嵌套独立安装不误合并");
        var conflict = SoftwareCatalog.Group(
            [main],
            [definitions[0], definitions[0] with { Id = "conflict" }]
        );
        Require(conflict.Single().Id != "clash", "同目录归属冲突保留独立路径");
        var system = new DiscoveredApp(@"C:\Windows\System32\svchost.exe", "Host", true, "test");
        Require(
            SoftwareCatalog.Group([main, system], [definitions[0] with { Roots = [@"C:\"] }]).Count
                == 2,
            "拒绝磁盘根目录合并"
        );
        Require(
            SoftwareCatalog
                .Group([system], [new("windows", "Windows", system.Path, [@"C:\Windows"])])
                .Single()
                .Id != "windows",
            "共享系统宿主不并入软件"
        );
        Require(
            !SoftwareCatalog.SafeRoot(@"C:\Users\Test")
                && !SoftwareCatalog.SafeRoot(@"C:\Users\Test\.cache"),
            "整个用户目录和共享缓存不能作为软件目录"
        );

        var package = new DiscoveredApp(
            @"C:\Program Files\WindowsApps\OpenAI.Codex_1.0_x64__pub\app\ChatGPT.exe",
            "Codex",
            true,
            "test"
        );
        var runtime = new DiscoveredApp(
            @"C:\Users\Test\AppData\Local\OpenAI\Codex\bin\hash\codex.exe",
            "codex",
            true,
            "test"
        );
        var known = SoftwareCatalog.PackageInstallations(
            [package, runtime],
            @"C:\Users\Test\AppData\Local",
            @"C:\Users\Test"
        );
        var spoof = package with
        {
            Path = @"C:\Downloads\WindowsApps\OpenAI.Codex_1.0_x64__pub\app\ChatGPT.exe",
        };
        Require(
            SoftwareCatalog
                .PackageInstallations([spoof], @"C:\Users\Test\AppData\Local", @"C:\Users\Test")
                .Count == 0,
            "非系统包目录的同名文件不能冒充 Codex 包"
        );
        Require(
            SoftwareCatalog.Group([package, runtime], known).Single().Name == "Codex",
            "Codex 包与专用运行目录归一"
        );

        var legacy = new Policy { Mode = "all", Allowed = [main.Path] };
        Require(legacy.Permission(clash) == "部分允许", "旧规则不一致时显示部分允许");
        var allowed = legacy.SetSoftware(clash, false);
        Require(
            !allowed.IsBlocked(core.Path) && allowed.IsBlocked(other.Path),
            "整组放行且其他软件仍阻止"
        );
        Require(legacy.IsBlocked(core.Path), "整组操作不修改旧快照");
        Require(
            allowed.Plan().Count == 8
                && allowed
                    .Plan()
                    .Count(x => x.Permit && !x.DnsOnly && x.Support == NetworkSupport.None) == 2,
            "整组展开为精确路径放行"
        );
        var blocked = allowed.SetSoftware(clash, true);
        Require(
            blocked.IsBlocked(main.Path) && blocked.IsBlocked(core.Path),
            "撤销整组放行覆盖旧路径例外"
        );
        var custom = new Policy { Blocked = [main.Path] }.SetSoftware(clash, false);
        Require(
            !custom.IsBlocked(main.Path) && !custom.IsBlocked(core.Path),
            "自定义模式整组撤销旧路径阻止"
        );
        Require(custom.SetSoftware(clash, true).Plan().Count == 2, "自定义模式整组阻止");
        var exclusive = allowed.OnlySoftware(clash);
        Require(
            !exclusive.IsBlocked(core.Path) && exclusive.IsBlocked(other.Path),
            "仅此软件包含内核并阻止其他软件"
        );
        Require(
            exclusive.Plan().Count == 8
                && exclusive
                    .Plan()
                    .Count(x => x.Permit && !x.DnsOnly && x.Support == NetworkSupport.None) == 2,
            "整组独占使用多个精确放行加默认阻止"
        );
        var added = new DiscoveredApp(@"C:\Apps\Clash\new.exe", "new", false, "test");
        var updatedGroup = SoftwareCatalog.Group([main, core, added], definitions).Single();
        Require(
            !allowed.Reconcile([updatedGroup]).IsBlocked(added.Path),
            "新发现组件继承已保存软件意图"
        );
        Require(
            !exclusive.Reconcile([updatedGroup]).IsBlocked(added.Path),
            "独占组的新组件继承放行"
        );
        Require(
            blocked.Reconcile([updatedGroup]).IsBlocked(added.Path),
            "阻止软件的新组件继续阻止"
        );
        var copy = System.Text.Json.JsonSerializer.Deserialize<Policy>(
            System.Text.Json.JsonSerializer.Serialize(allowed)
        )!;
        Require(!copy.IsBlocked(core.Path) && copy.SoftwareRules.Count == 1, "软件意图序列化保留");
        Require(
            allowed.Reconcile([]).Plan().SequenceEqual(new Policy { Mode = "all" }.Plan()),
            "软件暂不可发现时收回旧成员放行并保留意图"
        );
        Require(
            exclusive.Reconcile([]).Plan().Single().Path == null
                && exclusive.Reconcile([]).IsBlocked(main.Path),
            "独占目标消失时不退回旧版单路径允许"
        );
        Console.WriteLine(
            "PASS 软件归属、共享目录边界、旧配置、整组操作及新组件继承；未安装过滤器"
        );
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
