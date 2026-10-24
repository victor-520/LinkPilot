# 每款软件实时流量实施计划

按现有软件组件归属汇总真实 TCP/UDP、IPv4/IPv6 网络事件，显示实时收发及本次监测当天累计。用户已明确授权新增 TraceEvent 依赖、Debug / x64 构建及非破坏性验证；在当前工作区顺序执行，不委派、不提交或推送。

| 步骤 | 文件与验证 |
| --- | --- |
| 统计模型 | `SoftwareTrafficChecks.cs` 先验证缺失实现；`SoftwareTrafficAggregator.cs` 按精确路径与已有目录归属汇总，覆盖跨日、缺口、丢事件与冲突 |
| 事件采集 | `ProcessTrafficCollector.cs` 使用已缓存的 Microsoft TraceEvent 3.2.6；独立命名 ETW 会话，仅网络与进程生命周期事件，不接管他人会话 |
| 进程隔离 | `ProcessTrafficChannel.cs` 与 App 的 `--traffic-broker` 模式复用受限管道构造方式并双向核验 PID / SID；只读采集不打开 WFP |
| 界面 | `SoftwareTrafficViewModel.cs` 每秒后台快照，提供开始/停止按钮、软件表格、状态与丢失提示；网络控制列表同步速率 |
| 验证与记录 | 目标 C# 原生 CodeMaid → CSharpier、目标 XAML Styler、Debug/x64 构建、非破坏检查及获准范围内的本地通信验证；更新已有流量记录 |

采集需用户点击并完成管理员 UAC；停止、UI 断开或心跳超时释放本工具会话。以进程启动时间与事件时间防止 PID 复用误归属；无法确认路径的字节单独累计，不伪造零流量。代理、VPN 与回环流量按内核进程归属，不声称等于网卡或运营商计费；整机网卡选择不改变按软件统计范围。首次快照无速率，超过十秒或新增事件丢失时速率不可用。短命进程不能解析完整路径时明确计入未归属。
