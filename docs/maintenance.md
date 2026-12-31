# 维护 EverDefault Next

## 先看用户要做什么

用户想让一项设置保持期望值。**规则** 描述目标和期望，**观察** 检查实际值，**保护** 在用户允许的范围内还原普通应用偏好。用户可以只观察，也可以只保存。后台负责调度，保存历史用来回退。日常使用不需要选择归档编号。

以「停用编辑器配色」为例，桌面端先确认用户正在看的规则是否生效。

| 当前看到的内容 | 点击停用后 | 如何判断完成 |
| --- | --- | --- |
| 正在运行的规则 | 保存新副本，向后台发送 `ApplyEdits` | 核对后台回执。若没有剩余目标，后台应停止观察 |
| 草稿或导入预览 | 只保存修改 | 原有运行状态不变 |
| 后台拒绝或连接中断 | 保存成功时仍保留副本 | 标明未确认，重新查询后台，不能把保存成功当成停用成功 |

`App/RuleWorkspace.cs` 决定优先打开哪一份、主按钮和回执校验。`App/MainWindow.Library.cs` 编排界面交互。`Runtime/WorkerEngine.cs` 核对请求中的运行修订号、原归档编号和分工范围，保留仍存在规则的暂停时间，解除旧授权。重新授权和撤销之前的修复是两件独立的事。

**与 2.x 分工** 只划分检查范围。Next 不会调用 2.x 去执行还原。双后台测试程序独立于产品，测试里的 2.x 进程和临时数据不会打包到 Next。

通过「仅保存」或采集基线而生成草稿时，桌面端在本次会话中记录其来源。对当前列表的连续修改使用 `ApplyEdits`。恢复独立的旧归档时，界面会提示可能结束临时暂停。定时规则的编号、模式和间隔都没变时，应用更改会保留到期时间。最后一条停用时如果无法写入停止状态，后台解除保护、明确报告失败，原观察可能继续。

## 改哪里，测什么

| 要改的行为 | 首先打开 | 对应验证 |
| --- | --- | --- |
| 首次配置与关联选择 | `App/DefaultPicker.xaml.cs`、`Core/DefaultRuleCoverage.cs`、`App/RuleEditor.Associations.cs` | `Smoke/FirstEditorChecks.cs`、`Smoke/PickerChecks.cs`、`Tests/DefaultRuleCoverageTests.cs` |
| 当前规则、草稿与停用 | `App/RuleWorkspace.cs`、`App/MainWindow.Library.cs`、`Runtime/WorkerEngine.cs` | `Smoke/Program.cs`、`Smoke/WorkerProbe.cs`、`Tests/WorkerEngineTests.cs` |
| 设置页保存、分工预检 | `App/SettingsView.xaml.cs`、`App/NextPreferences.cs` | `Smoke/SettingsSaveChecks.cs`、`Smoke/PreferenceIntegrityChecks.cs` |
| 登录时恢复或说明阻止原因 | `App/DesktopSession.cs`、`App/MainWindow.Updates.cs`、`Runtime/RememberedGrants.cs` | `Smoke/DesktopProbe.cs`、`Tests/RememberedGrantsTests.cs` |
| 状态超时、旧回复、后台退出 | `App/WorkerConnectionState.cs`、`App/MainWindow.Runtime.cs` | `Smoke/DesktopRecoveryChecks.cs` |
| 托盘提醒漏报或重复 | `App/AlertCursor.cs`、`App/MainWindow.Desktop.cs` | `Smoke/AlertChecks.cs` |
| 导入、编辑、保存 | `Core/LegacyReader.cs`、`Core/RuleBook.cs`、`Storage/EditionWriter.cs` | `Tests/Legacy21Tests.cs`、`Tests/RuleBookTests.cs` |
| 分工范围、规则筛选、暂停 | `Runtime/WorkerScope.cs`、`Runtime/ObservationPlan.cs`、`Runtime/ObservationSession.cs` | `Tests/ObservationPlanTests.cs`、`Tests/WorkerEngineTests.cs` |
| 实时事件、延迟、合并 | `Runtime/RuntimeEnvironment.cs`、`Runtime/RuleScheduler.cs` | `Tests` 中按 `RuleScheduler` 和 `RegistryMonitor` 筛选 |
| 用户授权、修复、撤销 | `Runtime/WorkerEngine.Consent.cs`、`Runtime/ActiveProtection.cs`、`Runtime/RepairJournal.cs` | `Tests/ActiveProtectionTests.cs`、`Tests/RememberedGrantsTests.cs` |

## 一条规则从界面到后台

1. **保存**　编辑器生成规则。过渡格式在 `Model` 中定义，`Core` 做离线分析，`EditionWriter` 发布一个经过校验的版本。旧版本仍能读。SQLite 中的预览副本不决定后台跑哪个版本。
2. **启用**　`App/RuleLaunch.cs` 组织桌面请求，`Runtime/WorkerHost.cs` 串行处理命令和时钟事件。协议在 `Runtime/Contracts.cs`。扩展命令时保留现有枚举值，给新状态字段留出旧客户端可用的默认值。
3. **观察**　`WorkerEngine.Activate` 在切换前后核对分工。归档读出的私有副本先叠加暂停时间，再由 `ObservationPlan.Owned` 去掉交给 2.x 的规则与基线。登录判断和会话调度复用 `Candidates`。暂停中的规则要保留唤醒时间，但不能单独触发登录启动。
4. **保护**　观察本身不授予写入权限。普通用户进程在用户确认后才能保护支持的应用偏好。恢复时重新核实授权、版本、分工和目标。变化或失败时先解除写入。排查时保留修复日志，撤销与切换版本是两个操作。
5. **显示**　桌面探测失败要撤掉实时控件。连接状态负责判断返回值是否过期，提醒游标负责去重。WPF 窗口处理显示、进程和实际托盘调用。不要用上一次响应代替当前写入许可。

### 三个容易混淆的版本标记

| 标记 | 何时变化 | 用途 |
| --- | --- | --- |
| `NextPreferences.Revision` | 桌面偏好写盘 | 拒绝陈旧的保存请求 |
| `NextPreferences.ScopeRevision` | 分工开关发生变化，包括改回原值 | 防止旧授权在另一种分工下恢复 |
| `WorkerStatus.Revision` | 后台控制状态变化 | 防止命令基于过期的后台状态执行 |

`WorkerConnectionState.Generation` 只在界面进程有效，用于丢弃发出新命令之前开始的状态请求。它不落盘，也不发给后台。

## 验证改动

在装有 .NET 10 SDK 的 Windows 上从仓库根目录运行。下面的命令只用临时数据和离屏窗口。

```powershell
dotnet build EverDefault.Next.slnx -c Release
dotnet test Tests/Next.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~WorkerEngineTests|FullyQualifiedName~ObservationPlanTests"
dotnet run --project Smoke/Next.Smoke.csproj -c Release --no-build -- artifacts/render Tests/sample-rules.json
```

普通构建无需 2.x 源码。托管 Windows 上的 `first-use` 作业在空配置下运行两边的桌面流程，自动保留 7 天对照图，详见[首次使用演练](first-use.md)。`.github/workflows/ci.yml` 的 `preview` 作业跑完整回归、安装和卸载。`coexist` 使用另一台全新的托管 Windows 虚拟机。升级 2.x 时先固定新的上游提交，核对服务版本和只读 IPC 字段，再检查三组[双后台联跑](parity.md#双后台联跑)的输出。

`Smoke/CoexistenceProbe.cs` 编排场景，`Smoke/LegacyWorker.cs` 管理原版进程与只读请求，`Smoke/RestoreFixture.cs` 逐个核对临时值和日志。`integration/LegacySandbox` 只用于 CI，复用 2.x 宿主和普通偏好处理器，不编译原版默认关联模块。它不属于产品解决方案，也不会进入安装包。

## 下一步整理

主窗口仍由多个 partial 文件组成。下一次改动某项行为时，可仿照连接状态的拆分，先写能独立复现问题的测试，再把判断移入无控件依赖的类。控件绑定、对话框和 Dispatcher 留在界面。一次只动一个流程，便于单独审阅、回退和追查。
