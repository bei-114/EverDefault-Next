# Preview 11 的 2.x 兼容性验证

适配基准是 [BUGJI/EverDefault 的 f2fdef5](https://github.com/BUGJI/EverDefault/commit/f2fdef5a88ff15bc178d6cd7031d4eb023120f57)。上游源码版本为 2.1.0，包含后续合并的存储和备份改动。

## 数据交换

在单独的 .NET Framework 测试程序中编译上游模型、序列化、规则与基线提交、v1 读写代码。使用 Newtonsoft.Json 13.0.3 和临时目录。没有启动 2.x 桌面端或服务，也没有使用真实配置。

- 上游 `RuleBackupFile.Write` 生成 8 条合成规则，包含 6 个默认应用分组、1 条应用偏好和 1 条资源管理器规则。Next 导入并导出，上游 `RuleBackupFile.Read` 读回后，逐条比较可移植字段及顺序。[回归样本](https://github.com/bei-114/EverDefault-Next/blob/main/Tests/Fixtures/v21/portable.json) 保留在测试目录中。
- 在 `RuleFilePair.PublishRules` 完成、基线尚未提交时中断。Preview 10 接受了 5 条中间数据。Preview 11 拒绝该目录和分工检查。由 2.x 自行恢复后，Next 再次读到原来的 6 条。
- Next 生成的一万条非空规则文档由 2.x 成功读回。另测缺少路径的自定义规则，Preview 11 在发布备份之前给出行号，保留原文件。

上述跨版本测试为本地专项验证。仓库内的 [Legacy21Tests](https://github.com/bei-114/EverDefault-Next/blob/main/Tests/Legacy21Tests.cs) 用固定样本和临时文件回归，不依赖上游安装。

## 同机对照

对照 [Preview 10](https://github.com/bei-114/EverDefault-Next/commit/0f5ffe671cb85d3e2a67774e8855e33e070f7f34) 与本版，Windows x64、.NET 10、Release、默认分层编译。每组独立启动进程，按 11、10、10、11 的顺序测量。每项预热两次，再取五次的中位数。表中列出每版两组中位数的范围。

| 操作 | Preview 10 | Preview 11 | 单次托管分配变化 |
| --- | ---: | ---: | ---: |
| 一万条规则编辑快照 | 79.7–84.7 ms | 1.8–2.1 ms | 26.54 → 3.65 MiB |
| 一万条 v1 规则导入 | 105.8–156.9 ms | 108.6–116.6 ms | 22.47 → 14.84 MiB |
| 一万条 v1 规则导出并复读 | 197.1–234.7 ms | 147.2–159.1 ms | 52.54 → 22.02 MiB |
| 同一份千条分工文件连续检查 30 次 | 62.9–65.4 ms | 12.5–13.6 ms | 14.77 → 0.43 MiB |

一万条样本各有一个独立合成扩展名，使用同一应用标识。导出计时含临时文件清理。分工测试包含文件读取和范围检查，不含系统进程枚举。分配量来自 `GC.GetAllocatedBytesForCurrentThread`，表示该操作在当前线程累计分配的托管字节。导入耗时区间重叠，无法确定有稳定提速。快照仅是编辑过程中的一个步骤，不能代表整次保存、桌面响应或后台处理速度。
