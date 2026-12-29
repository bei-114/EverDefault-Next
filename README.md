# EverDefault Next

[![Windows preview](https://github.com/bei-114/EverDefault-Next/actions/workflows/ci.yml/badge.svg)](https://github.com/bei-114/EverDefault-Next/actions/workflows/ci.yml)

检查 [EverDefault 2.x](https://github.com/BUGJI/EverDefault) 的备份，再用独立后台观察系统目标，验证规则和运行时机。

**3.0.0-preview.2 · Windows 11 x64 · 观察预览**

Next 使用 C#、.NET 10、WPF 和 SQLite。默认打开离线预览。主动启用归档版本后，后台才会读取匹配的注册表目标。**本版只观察和报告差异，不会更改默认应用、写入策略、删除注册表值或自动启停 2.x。** 需要实际保护时请继续使用 2.x。

![后台观察与版本切换，使用合成规则演示](docs/runtime.png)

## 后台观察和版本切换

1. 从 2.x 取一份同一时点的完整离线副本，单独存放在本机。需要 `rules.json` 和 `settings.json`，有自定义注册表规则时还需要 `baselines.json`。单个导出文档只能用于离线预览。源码内的 `Tests/Fixtures/v2` 是可供测试的合成副本。
2. 在 **后台观察** 中选择 **归档离线目录**。目录内所有普通文件都会原样归档，包括日志、设置和基线。可先预览，核对后选择 **启动后台**。关闭窗口后用户进程继续运行，重新打开该页可连接或停止。
3. 仅在隔离试用机上退出 2.x 后台，再点击 **启用所选版本**。退出原版会中断它提供的保护。在 Next 中可以暂停、继续或立即检查，也可以选择历史版本重新启用。检测到原版后台或无法确认其状态时，Next 会拒绝启用或停止观察。不要同时运行两套后台。
4. 选择 **回到 2.x**，确认观察已停止，然后重新启动原版即可。原版数据始终留在原位。如需恢复指定时点的资料，使用 **导出原始副本**，在所选位置生成单独的新目录。先比较版本，避免用旧副本覆盖后来更改的内容。**停止后台** 还会退出 Next 后台进程。

### 检查行为

| 模式 | 运行时机 |
| --- | --- |
| 实时 | 首次检查后按具体键合并通知，安静 250 毫秒或持续 2 秒后排队。最多维持 128 个键的原生订阅，每 60 秒补查并重试缺失的订阅。 |
| 定时 | 使用原规则周期，最短 5 秒。休眠错过多个周期时仅补查一次，恢复时优先使用已保存的期限。 |
| 手动 | 点击“立即检查”后，排队检查当前允许的全部规则，包含手动规则。 |

暂停到期后会重新核对冲突。停用、阻止和冲突规则跳过。读取失败保留未知状态，自动任务按 1、2、4 秒递增重试，最长间隔 60 秒。后台可只读核对默认应用的 ProgId、明确的 HKCU / HKLM 路径与基线或定值、具体目录下的资源管理器 GUID 入口。其他用户、通配符、正则和无法还原语义的目标留待复核。单次检查只反映读取时的状态，不记录每次瞬时变化。

### 进度、隐私与故障恢复

- 归档与工作进度以明文保存在 `%LOCALAPPDATA%\EverDefault.Next\runtime`。版本保留相对路径、空目录和主文件流的原始字节，用 SHA-256 核对。不会复制 NTFS 权限、时间戳或备用数据流。每个归档最多 2,048 项、16 层，单文件最多 64 MiB，总计 256 MiB。输入 JSON 另受下文的导入上限约束。
- 每个版本独立保存调度期限、累计次数和最近 60 条检查摘要。摘要含规则名，不含读取到的原始注册表值。进度变化后约每 2 秒保存一次，异常中断可能丢失最近一次未提交的检查记录。重新启动会校验版本，恢复已确认的选择和暂停状态。
- 开启后台的窗口保持打开时，用户进程异常退出后最多自动重试三次。窗口已关闭时可重新打开并启动后台。不会设置开机自启。清除“本机副本”只清除预览数据库。若需清除全部归档和运行记录，请先停止 Next 后台，确认导出所需资料，再移除上述 `runtime` 目录。
- 后台通过当前用户专用的版本化命名管道响应命令。默认使用 `EverDefault.Next.exe --worker` 用户进程。另提供名为 `EverDefaultNext` 的 Windows 服务入口 `EverDefault.Next.exe --service`，仅供服务控制管理器调用，要求与桌面相同的普通用户和可用的本地配置目录。便携包不注册服务，服务账号、登录和注销场景尚待独立部署验证。

## 离线预览

![示例中，照片查看器和图片编辑器同时指定了 .png 的默认应用](docs/preview.png)

1. 解压整个 `EverDefault-Next-win-x64.zip`，直接运行 `EverDefault.Next.exe`。便携包自带运行时，无需管理员权限。也可以从 [Windows 构建记录](https://github.com/bei-114/EverDefault-Next/actions/workflows/ci.yml) 中选择成功的任务，登录 GitHub 后下载同名构建产物。
2. 选择 **查看示例规则** 即可试用。按 `Ctrl+F` 搜索 `.png`，可看到两个相互冲突的默认应用。点开“恢复编辑器配色”可查看缺少基线的提示。
3. 要检查自己的配置，请选用下表中的一种来源。点击状态卡片筛选规则，再从右侧查看原因。按 `Ctrl+E` 可把全部规则的检查结果导出为新的 Markdown 文件。

| 来源 | 可检查的内容 | 需要留意 |
| --- | --- | --- |
| 选择 JSON 文件（Ctrl+O） | 2.x 导出的 Version 1 规则文档 | 导出不含原始 ID、单项暂停时间、全局设置或基线。预览会为每条规则生成临时 ID。 |
| 选择文件夹 | 同一时点的离线副本，含 `rules.json`，可另含 `settings.json` 和 `baselines.json` | 请先复制到独立目录。不要直接选择正在使用的 2.x 数据目录。文件缺失会提示，格式损坏或被占用会中止本次导入。 |
| 重新打开 | 上一次主动保存的 Next 副本 | 重新按当前时间判断暂停是否到期。 |

## 如何读结果

- **有冲突** 表示多条当前适用的规则给同一目标指定了不同操作或预期结果。暂停、停用和已阻止的规则不参与本次冲突判断。
- **需复核** 包括删除、写策略、通配符范围不明和基线缺失等情况。基线指规则记录的原始状态。没有记录、记录不完整和明确记录原值不存在会分别说明。
- **可预览** 只表示文件提供了足够的配置信息。离线分析不会读取当前注册表，不会求值外部正则表达式，也不会估算实际会更改多少项。
- 系统版本采用备份中的指定值，未指定时按 Windows 11 预览。每次打开得到当时的检查结果，时间和暂停状态不会在后台刷新。

## 数据与限制

打开或关闭预览不会将备份自动存入 Next 数据库。按 `Ctrl+S` 确认后，Next 才会在 `%LOCALAPPDATA%\EverDefault.Next\preview.sqlite` 保存一份**未加密**的本机副本。它包含规则、已提供的设置和基线，可能有个人路径或敏感值。每次保存用一个事务替换前一份数据。可在“本机副本”页清除已保存的记录，原始文件和已导出的报告保留。

报告会包含规则名、目标路径和应用标识，不包含原始基线值、期望数据或整份设置。分享前请检查内容。每个输入文件最多 16 MiB，最多 10,000 条规则、100,000 条基线，单个目标数组最多 4,096 项。未知类型、重复字段和不兼容的数据库版本会被拒绝。

## 从源码运行

在 Windows 11 x64 安装 .NET 10 SDK，克隆本仓库后在根目录运行以下 PowerShell 命令。无需克隆 2.x。

```powershell
dotnet restore EverDefault.Next.slnx
dotnet build EverDefault.Next.slnx -c Release --no-restore
dotnet test Tests/Next.Tests.csproj -c Release --no-build
dotnet run --project Smoke/Next.Smoke.csproj -c Release --no-build -- artifacts/render Tests/sample-rules.json
dotnet run --project App/Next.App.csproj -c Release --no-build
```

生成自包含目录可运行以下命令。

```powershell
dotnet publish App/Next.App.csproj -c Release -r win-x64 --self-contained true -p:DebugType=None -p:DebugSymbols=false -o artifacts/win-x64
```

`Model` 保留 2.x 数据模型和路径解析。`Core` 负责导入、规则分析与报告。`Storage` 负责 SQLite 快照。`App` 提供 WPF 界面。`Tests` 中的合成样本由 2.x 的 .NET Framework 模型与 Newtonsoft.Json 序列化器生成。`Smoke` 在不显示窗口的情况下渲染浅色、深色界面并检查关键交互。

`Runtime` 提供调度、实时通知、检查和进程通信。`Smoke` 在临时目录内验证 SQLite 中断恢复，并用独立子进程和专用管道验证后台异常退出、恢复和交接。真实键值变更用例只在 GitHub 托管的 Windows 运行器中创建随机测试子键并在结束时清理。

## 项目来源

本项目独立维护，感谢 BUGJI 提供原始规则模型、主题、图标和样例。详见 [来源说明](NOTICE.md) 和 [MIT 许可](LICENSE)。
