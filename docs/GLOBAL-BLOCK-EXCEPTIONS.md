# 全禁后的单应用操作

“全部禁止联网”后，行内按钮仍可按应用添加或撤销放行例外；全禁默认规则继续阻止其他应用及新启动的应用。“仅此应用”沿用原有独占语义。

| 场景 | 结果 |
| --- | --- |
| 全禁后点击某行“允许联网” | 当前 EXE 路径加入放行例外；其他应用保持原状态 |
| 再放行另一个应用 | 两个应用各自保留例外 |
| 点击已放行行的“禁止联网” | 只撤销该应用例外 |
| 再次点击“全部禁止联网” | 清空例外，回到纯全禁 |
| 自定义模式行内操作 | 仍使用原有逐应用阻止列表 |
| 严格独占模式 | “允许 / 禁止”仍禁用，使用“退出独占模式”或“仅此应用” |

## 原因与规则实现

根因是 `MainViewModel.Toggle` 的 `CanExecute` 只允许 `custom` 模式，同时 `Policy` 原先没有全禁例外列表。仅取消按钮禁用不能改变原有无条件阻止过滤器的结果。

新增 `Allowed` 列表，在同一 LinkPilot WFP 子层内使用高权重的逐应用软允许，以及低权重的无条件阻止，覆盖原有 IPv4 / IPv6 入站与出站 ALE 层。更新继续在原有 WFP 事务中完成，不修改其他提供方子层或系统防火墙配置。软允许仍可被其他子层阻止。

原生描述使用 `FWP_UINT8` 权重区间：放行例外为 1、默认阻止为 0；不设置 `FWPM_FILTER_FLAG_CLEAR_ACTION_RIGHT`。参见微软的[过滤仲裁](https://learn.microsoft.com/en-us/windows/win32/fwp/filter-arbitration)与[权重分配](https://learn.microsoft.com/en-us/windows/win32/fwp/filter-weight-assignment)。

界面权限判断、行内切换与规则计划共用 `Policy` 的路径语义；例外列表随现有配置保存、快照复制和恢复，旧配置缺失该字段时默认为空。不会自动豁免系统 DNS、代理或共享宿主，目标应用的依赖仍可能受全禁影响。

## 验证边界

本轮验证只使用 Debug / x64 构建、非破坏性断言、原生过滤器描述检查和命令可执行状态检查，不在当前主机实际应用全禁或例外过滤器。实际联网放行、系统阻止规则优先级以及 DNS / 代理依赖仍需隔离环境验收。

| 检查 | 本轮结果 |
| --- | --- |
| Debug / x64 构建 | `dotnet build LinkPilot.sln -c Debug -p:PlatformTarget=x64 -p:UseSharedCompilation=false --no-restore -m:1 -v:minimal`：0 警告、0 错误 |
| 非破坏性断言 | `dotnet LinkPilot.Checks/bin/Debug/net8.0-windows/LinkPilot.Checks.dll`：全部通过；覆盖例外增删、多个例外、新应用默认阻止、快照不变、路径去重、旧配置与序列化、原生动作及权重、拒绝无条件允许 |
| 命令运行检查 | 直接实例化实际 MainViewModel，只在内存设定策略，检查全禁与自定义的 CanExecute、busy 禁用、独占原有禁用行为及按钮文字；通过。未执行按钮命令、启动 broker、保存配置或安装过滤器 |
| C# | 5 / 5 通过 VS CodeMaid → CSharpier、内容保留及稳定性检查；报告 `.vs/FormatLogs/20261023-211907-f6324026` |
| XAML 与差异 | MainWindow 通过 XAML Styler 内容保留及稳定性检查；`git diff --check` 通过 |
