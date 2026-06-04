# C盘清理大师

Windows C 盘清理与治理工具原型，基于 .NET 10 + WPF。

## 当前能力

- 左侧模块导航与截图式清理工作台
- C 盘治理任务：Storage Sense、cleanmgr、DISM 普通组件清理等安全入口
- 微信/QQ 目录级专清，不解析私有数据库，不解密 `.dat`
- 重复文件三轮检测策略：大小、头部哈希、全量哈希
- 软件压缩候选限制在用户目录，避开 `Windows` 和 `Program Files`
- 清理策略：移入回收站、直接删除低风险缓存、仅生成报告
- JSONL 操作记录与 AI 输出白名单校验

## 运行

```powershell
dotnet run
```

或运行：

```powershell
bin\Debug\net10.0-windows\CDriveCleanupManager.exe
```

## 安全原则

- 所有清理、迁移、官方工具调用前都需要用户确认。
- 高风险系统项只做说明或引导。
- 不直接删除 `WinSxS`、`pagefile.sys`、系统还原点或系统关键目录。
