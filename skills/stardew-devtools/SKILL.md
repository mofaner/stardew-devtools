---
name: stardew-devtools
description: 开发、调试或测试星露谷物语 (Stardew Valley 1.6) 模组（C# / Content Patcher / .fx 着色器 / .tmx 地图）时使用，通过 sdv-dev CLI 完成资料检索、静态体检与实机自动化验收。
---

# stardew-devtools 规范

1. **以 `--help` 为唯一用法源**：本技能不重复介绍子命令与参数；调用前或不确定选项时，直接运行 `sdv-dev --help` 或 `sdv-dev help <命令>`，禁止盲猜参数。
2. **跨轮游戏保活（防宿主作业组连坐回收）**：同步命令（`IsDaemon: false`）退出时宿主 Job Object 会回收子进程；需跨轮保持游戏存活时，直接以 `IsDaemon: true` 执行 `sdv-dev start ... --hold`（或先以 `IsDaemon: true` 启动 `sdv-dev daemon start`），禁止在测试中途调用 `sdv-dev daemon stop`。
3. **开发纪律与安全红线**：
   - **先查后写**：原版/SMAPI/MonoGame/xTile 接口、1.6 数据字段、音效与前置 API 一律先检索或反编译核实，不凭记忆硬写。
   - **先检后跑、实机必查日志**：进档或热刷前先通过静态体检；实机测试**严禁忽略 SMAPI 日志**——即使游戏表面正常运行、画面未报错，日志中仍可能潜藏异常栈、Harmony/CP 警告或隐性加载失败，每轮启动、热更与实机操作后必须用 `sdv-dev logs --level Warn`（涵盖 Warn/Error）核查潜在问题。
   - **热更与性能签收纪律**：日常改 C# 方法/类或 `.fx` 着色器优先用 `sdv-dev reload` 零重启热更验证；用 `bench` 测帧率时须结合 `presentWaitMs`、`vsyncEnabled`、`windowMode` 与 `bottleneck` 区分 CPU 瓶颈与窗口 DWM/VSync 分频锁帧（可用 `window --maximize --vsync off` 排障）；若 `hotReloadGeneration > 0`，发版前最终性能数据须冷启动复核。
   - **会话与存档保护**：启动、重启或关闭前先跑 `sdv-dev live`，若存在 `bridgeConnected=false` 的玩家手动会话，未经授权严禁强关；严禁关闭 `steam.exe`；优先使用隔离环境与专属测试档，禁止污染玩家个人存档（真实存档破坏性验证后需不保存退回主菜单）。
