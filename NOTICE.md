# 来源与许可

EverDefault Next 是独立维护的迁移预览项目。上游项目为 [BUGJI/EverDefault](https://github.com/BUGJI/EverDefault/tree/5f3069c20821ebdc1d54c00314c12d9fe01e9fd2)。本仓库及其预览包由本仓库维护者发布，不代表上游稳定版。

Copyright (c) 2026 BUGJI

以下文件沿用上游的 MIT 许可，完整条款见 [LICENSE](LICENSE)。

| 本仓库 | 上游路径 |
| --- | --- |
| `Model/AppSettings.cs`、`BaselineRecord.cs`、`Enums.cs`、`RuleDocument.cs`、`Rules.cs` | `src/EverDefault.Core/Model/` |
| `Model/Wildcard.cs` | `src/EverDefault.Core/Util/Wildcard.cs` |
| `Model/RegPath.cs`、`RegistryHiveRoot.cs` | `src/EverDefault.Registry/Access/` |
| `App/Themes/Light.xaml`、`Dark.xaml` | `src/EverDefault.App/Themes/` |
| `App/Assets/logo.ico`、`logo.png` | `src/EverDefault.App/Assets/` |
| `Tests/sample-rules.json` | `packaging/sample-rules.json` |

Next 的窗口参照上游应用的布局和视觉风格。新增的代码也按 MIT 许可提供。

## 运行组件

自包含版本随附 .NET 和 Windows Desktop Runtime。数据库访问使用 Windows 自带的 SQLite。

* .NET runtime and Windows Desktop Runtime — Copyright (c) .NET Foundation and Contributors. [MIT](licenses/DotNet-MIT.txt) · [Third-party notices](licenses/DotNet-ThirdParty.txt)
* [Microsoft.Data.Sqlite.Core](https://www.nuget.org/packages/Microsoft.Data.Sqlite.Core) — © Microsoft Corporation. All rights reserved. [MIT](licenses/DotNet-MIT.txt)
* System.ServiceProcess.ServiceController and System.Diagnostics.EventLog — © Microsoft Corporation. All rights reserved. [MIT](licenses/DotNet-MIT.txt)
* [SQLitePCLRaw.core and SQLitePCLRaw.provider.winsqlite3](https://github.com/ericsink/SQLitePCL.raw) — Copyright 2014-2024 SourceGear, LLC. [Apache License 2.0](licenses/Apache-2.0.txt)
