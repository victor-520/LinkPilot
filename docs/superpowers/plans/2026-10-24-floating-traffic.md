# LinkPilot 悬浮流量窗执行计划

结论：悬浮窗已按用户补充要求改为单行横排，Debug 构建和 13 项定向检查通过；CodeMaid → CSharpier 与 XAML Styler 收尾均已完成。

布局依据：参考 design-md 索引中的 minimal / product-first 方向，仅调整排列与留白，沿用 LinkPilot 配色，未引入完整品牌主题或新依赖。窗口为 460 × 56 DIP，三个图标与数值从左到右依次为上传、下载、总流量；以两条细分隔线区分，边框内边距为 14 × 10 DIP。

| 文件 | 职责 |
| --- | --- |
| `LinkPilot/FloatingTrafficWindow.xaml`、`.xaml.cs` | 无标题栏、三个矢量图标和数值、右下角初始位置、拖动及工作区边界、双击恢复、右键退出 |
| `LinkPilot/MainWindow.xaml.cs` | 关闭与最小化共用悬浮窗，恢复隐藏，退出释放 |
| `LinkPilot/App.xaml.cs`、`FloatingWindowChecks.cs` | 显式 `--floating-check <目录>` 普通权限定向检查；不扫描、不启用控制、不触发 UAC |

- [x] 先检查现有关闭行为，新增真实窗口检查并确认缺少悬浮窗时失败。
- [x] 实现独立 WPF 窗口，直接绑定 `MainViewModel.Traffic`；保持现有统计口径，不新增采集器或依赖。
- [x] 目标 C# 执行 CodeMaid → CSharpier，目标 XAML 执行 XAML Styler。
- [x] 按用户授权执行 `dotnet build LinkPilot/LinkPilot.csproj -c Debug -m:1 -p:UseSharedCompilation=false`，运行生成的 EXE 定向检查。
- [x] 审查差异、运行 `git diff --check`，检查真实控件截图；区分程序设置位置和真实鼠标拖动、高 DPI/多屏验证。

执行约束：当前工作区顺序实现，不委派、不提交、不推送、不发布。仅显示图标、数字及单位；中文解释仅用于悬停、辅助功能及右键操作。初始位置距主屏工作区右下各 16 DIP，同次运行保留拖动后的位置。单实例恢复及托盘菜单沿用原入口。

## 当前验证

构建为 0 警告、0 错误；普通权限检查未扫描软件、提权或修改网络规则。未执行全解决方案构建及其他测试项目。

| 检查 | 证据与边界 |
| --- | --- |
| 关闭、最小化、恢复、重复关闭 | 真实 WPF 窗口检查通过，复用同一小窗并保留程序设置的位置 |
| 数据、默认位置、布局 | 共享真实 `TrafficViewModel`；隐藏期间继续刷新；主屏右下角、三项数值及不截断检查通过 |
| 真正退出 | `Closed=True`、`IsVisible=False`，从应用窗口集合移除；进程已结束。`IsLoaded` 在退出调用当下仍为 True，不能作为窗口关闭依据 |
| 截图和日志 | `artifacts/floating-check-horizontal/floating.png`、`results.txt`，13 项 PASS；已目视检查单行横排、图标及数值，截图为实际 WPF 渲染，非桌面截图 |
| C# 整理 | 四文件清单位于 `artifacts/floating-csharp-targets.json`。唯一 VS 预检通过，VisualStudio CodeMaid + CSharpier 实际处理 4/4，内容保留和格式稳定性通过；报告 `.vs/FormatLogs/20261024-193443-e6743c18/summary.json` |
| XAML | Styler 写回、内容保留、二次稳定性通过；报告 `.vs/FormatBackups/1082201f766d4e9a9c366b8f2c53665b/results.jsonl` |
| 未验证 | 真实鼠标拖动、双击与右键菜单、多屏切换、125%/150%/200% DPI；未将程序设置位置检查等同于真实鼠标验收 |

审批恢复后已补齐上次受阻的格式化，并完成整理后的 Debug 构建、定向检查及差异审查；未更改采样或网络规则逻辑。
