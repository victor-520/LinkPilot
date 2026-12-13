using LinkPilot.Core;

namespace LinkPilot.Checks;

/// <summary>
/// 验证全禁模式单应用例外及原生过滤器描述，不安装实际 WFP 规则
/// </summary>
internal static class PolicyExceptionChecks
{
    #region 联网例外检查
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
            removed.ToggleApplication(second).Plan().SequenceEqual(blocked.Plan()),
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
    #endregion


    #region 配置恢复检查
    /// <summary>
    /// 在独立临时目录模拟授权、回读和提交失败，核对跨启动规则与快照
    /// </summary>
    /// <returns>表示离线恢复检查完成的任务</returns>
    internal static async Task RunRecoveryAsync()
    {
        const string first = @"C:\Apps\first.exe";
        const string second = @"C:\Apps\second.exe";
        var group = new SoftwareGroup(
            new("exe:second", "Second", second, []),
            [new DiscoveredApp(second, "Second", false, "test")]
        );
        var directory = Directory.CreateTempSubdirectory("LinkPilot-recovery-");
        var store = new ConfigStore { DirectoryPath = directory.FullName };
        try
        {
            Require(!store.Load().Desired.RequiresControl(), "首次启动无需授权");
            Require(
                !new Policy().SetSoftware(group, false).RequiresControl(),
                "仅放行的软件规则无需启动控制会话"
            );
            Require(
                new Policy { SoftwareRules = [new() { Blocked = true }] }.RequiresControl(),
                "暂时缺少组件的阻止规则仍需恢复"
            );
            await File.WriteAllTextAsync(
                store.FilePath,
                """{"Desired":{"Blocked":["C:\\Apps\\first.exe"]},"Previous":{"Mode":"all"}}"""
            );
            var original = store.Load();
            Require(
                original.Desired.RequiresControl() && original.Desired.IsBlocked(first),
                "旧版路径规则可读并需要恢复"
            );
            var edit = original.Desired.SetSoftware(group, true);
            Require(
                edit.IsBlocked(first) && edit.IsBlocked(second),
                "基于已保存方案继续编辑可保留其他应用规则"
            );
            var entering = original.WithPolicy(edit.OnlySoftware(group), original.Desired, true);
            var originalBytes = await File.ReadAllBytesAsync(store.FilePath);
            try
            {
                await store.SaveAsync(
                    entering,
                    () => throw new System.ComponentModel.Win32Exception(1223)
                );
                throw new InvalidOperationException("模拟取消未中止保存");
            }
            catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 1223)
            { }
            Require(
                originalBytes.SequenceEqual(await File.ReadAllBytesAsync(store.FilePath))
                    && entering.SavedAt == default,
                "取消授权后正式文件、快照和保存时间均保留"
            );
            try
            {
                await store.SaveAsync(
                    entering,
                    () => Task.FromException(new InvalidDataException("模拟规则核对失败"))
                );
                throw new InvalidOperationException("模拟核对失败未中止保存");
            }
            catch (InvalidDataException) { }
            Require(
                originalBytes.SequenceEqual(await File.ReadAllBytesAsync(store.FilePath)),
                "规则核对失败不会覆盖恢复点"
            );
            var verified = 0;
            await store.SaveAsync(
                entering,
                () =>
                {
                    verified++;
                    Require(
                        originalBytes.SequenceEqual(File.ReadAllBytes(store.FilePath)),
                        "回读确认前仍可读取原始方案"
                    );
                    return Task.CompletedTask;
                }
            );
            var reopened = new ConfigStore { DirectoryPath = directory.FullName }.Load();
            Require(
                verified == 1
                    && reopened.Desired.Mode == "exclusive"
                    && !reopened.Desired.IsBlocked(second),
                "核对成功后重新打开可恢复独占目标"
            );
            Require(
                reopened.Previous!.IsBlocked(first) && reopened.ExclusiveBaseline!.IsBlocked(first),
                "重开保留全局操作快照与独占前基线"
            );
            var switched = reopened.WithPolicy(reopened.Desired.Copy(), reopened.Desired, true);
            Require(
                switched.ExclusiveBaseline!.IsBlocked(first)
                    && switched.Previous!.Mode == "exclusive",
                "在独占中切换目标保留初始基线"
            );
            var savedBytes = await File.ReadAllBytesAsync(store.FilePath);
            var live = reopened.Desired;
            var rollbacks = 0;
            using (
                var held = File.Open(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read)
            )
            {
                try
                {
                    var replacement = reopened.WithPolicy(new(), reopened.Desired, true);
                    await store.SaveAsync(
                        replacement,
                        () =>
                        {
                            live = replacement.Desired;
                            return Task.CompletedTask;
                        },
                        () =>
                        {
                            live = reopened.Desired;
                            rollbacks++;
                            return Task.FromResult("已回退模拟规则。");
                        }
                    );
                    throw new InvalidOperationException("锁定配置未阻止替换");
                }
                catch (IOException) { }
            }
            Require(
                savedBytes.SequenceEqual(await File.ReadAllBytesAsync(store.FilePath)),
                "替换被拒绝时正式配置仍完整"
            );
            Require(
                rollbacks == 1 && live.Mode == "exclusive",
                "回读成功后替换被拒绝会回退已生效的规则"
            );
            Require(
                !Directory.EnumerateFiles(directory.FullName, "*.tmp").Any(),
                "成功、取消和失败均清理本次临时配置"
            );
            await File.WriteAllTextAsync(
                store.FilePath,
                """{"Desired":{"SoftwareRules":[null]}}"""
            );
            try
            {
                store.Load();
                throw new InvalidOperationException("损坏的软件规则被接受");
            }
            catch (InvalidDataException) { }
            Require(File.ReadAllText(store.FilePath).Contains("[null]"), "损坏配置保留原文");
            Console.WriteLine("PASS 配置恢复、授权取消、规则核对、快照、写入失败和旧格式兼容");
        }
        finally
        {
            File.Delete(store.FilePath);
            directory.Delete();
        }
    }
    #endregion


    #region 检查结果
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
    #endregion
}
