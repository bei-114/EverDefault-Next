# EverDefault Next

[![Windows preview](https://github.com/bei-114/EverDefault-Next/actions/workflows/ci.yml/badge.svg)](https://github.com/bei-114/EverDefault-Next/actions/workflows/ci.yml)

在迁移前，先检查 [EverDefault 2.x](https://github.com/BUGJI/EverDefault) 备份中的规则、暂停状态、目标冲突和还原基线。

**3.0.0-preview.1 · Windows 11 x64 · 只读预览**

本版不会接管保护、连接 2.x 后台、扫描当前注册表或执行规则。可以继续使用原版。Next 使用 C#、.NET 10、WPF 和 SQLite，独立构建。

![示例中，照片查看器和图片编辑器同时指定了 .png 的默认应用](docs/preview.png)

## 开始检查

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
- **可预览** 只表示文件提供了足够的配置信息。工具不会验证本机是否安装了目标应用，不会求值外部正则表达式，也不会估算实际会更改多少项。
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

`Smoke` 还会在独立的临时目录启动一个测试进程，让它在 SQLite 事务提交前直接退出，再重新打开该测试库。若发现未完成的回滚日志，Next 允许 SQLite 在已有的本机预览库中做恢复。此过程不涉及 2.x 的数据目录。

## 项目来源

本项目独立维护，感谢 BUGJI 提供原始规则模型、主题、图标和样例。详见 [来源说明](NOTICE.md) 和 [MIT 许可](LICENSE)。
