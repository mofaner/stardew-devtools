using System;

namespace SdvKb
{
    public static partial class CliApp
    {
        private static void PrintHelp(string? topic)
        {
            if (!string.IsNullOrWhiteSpace(topic))
            {
                PrintTopicHelp(topic!.Trim().ToLowerInvariant());
                return;
            }

            Console.WriteLine(@"sdv-dev — 星露谷物语 1.6 模组开发资料库、免 SDK 构建、静态体检与实机自动化工具

用法: sdv-dev <命令> [参数]  |  子命令详情: `sdv-dev help <命令>` 或 `sdv-dev <命令> --help`

知识检索:
  api / decompile             模糊搜索 C# 符号（含私有成员）或实时反编译源码（支持 `--grep`）
  schema / data / doc         查询 1.6 GameData 字段定义、原版解包 JSON/音效与开发文档
  status / sync               查看知识库状态或同步重建本地索引

构建、体检与发版:
  deps / new / gen-gmcm       依赖解析与拉取、创建模组骨架、按 `ModConfig.cs` 生成 GMCM 代码
  shader / build              内置 `.fx -> .mgfxo` 编译与免 SDK C# 构建（`--deploy` 默认仅写隔离目录）
  check                       1.6 深度静态校验（唯一触发静态体检的入口：GameData/NPC/.fx/Harmony/渲染AST/.tmx）
  pack / publish              纯规范化打 `.zip` 包；通过 Nexus Mods API v3 原样直传指定 `.zip`

地图与贴图:
  map <子命令>                地图工具链：`inspect` / `render` / `check` / `find-space` / `prefab` / `extract` / `stamp` / `autotile`
  tilesheet / sprite          导出原版贴图编号网格；精灵图/肖像切分体检与预览

实机控制、热更与验证:
  live / window / saves       进程与窗口/VSync 状态查询；运行期切换前后台、窗口模式、`--maximize` 与 `--vsync`
  start / restart / stop      隔离环境启停与编译门禁热重启（默认无黑框且直进测试档；支持 `--background`、`--hold`、`--show-console`）
  reload                      零重启双层 C# 热更新 + `.fx`/CP 热刷（纯刷着色器与资产加 `--assets-only`）
  config / env / warp / wait  免重启读写模组配置；天气/时间/季节/雷电/缩放/跨夜控制；清锁瞬移与帧等待
  screenshot                  实机截图：`--at` / `--zoom` / `--tour` 多站总览 / `--ab-compare` / `--burst`
  input                       无焦点键鼠与手柄模拟（`--hold`/`--press`/`--move`，手柄加 `--gamepad`）
  eval / cmd / player / ui / logs / menu
  bench / profile / asset / harmony   原生帧率与 Present/VSync 压测、热点采样、运行时资产与 Harmony IL 透视

高级专项 (`sdv-dev help <命令>` 查看用法):
  checkpoint / event-play / schedule-check / mp / interact
  daemon <start|status|stop>");
        }

        private static void PrintTopicHelp(string topic)
        {
            switch (topic)
            {
                case "deps":
                    Console.WriteLine(@"# sdv-dev deps — 项目依赖管理（前置模组解析、自动拉取与接口反编译）

用法：
  sdv-dev deps [--project <ModDir>] [--game-path <GameDir>] [--offline]
  sdv-dev deps list [<关键词>] [--game-path <GameDir>]
  sdv-dev deps add <UniqueID|别名> [--project <ModDir>] [--game-path <GameDir>] [--optional] [--no-ref] [--github <owner/repo>] [--min-version <Ver>]
  sdv-dev deps remove <UniqueID|别名> [--project <ModDir>] [--game-path <GameDir>]
  sdv-dev deps api <UniqueID|别名> [<TypeOrMethod>] [--lines 260] [--game-path <GameDir>]

常用别名：
  `cp`, `gmcm`, `spacecore`, `ftm`, `sve`, `automate`, `lookupanything`, `stardewhack`, `kokoro`");
                    break;

                case "input":
                    Console.WriteLine(@"# sdv-dev input — 无焦点键鼠 / 农具蓄力 / 鼠标悬停 Tooltip / 手柄模拟

用法：
  sdv-dev input --hold <Button[+Button2]> [--ticks 30] [--aim-tile <x,y>] [--settle-ticks <N>] [--out <shot.png>] [--screen <host|farmhand|0..3>] [--instance <Name>]
  sdv-dev input --move <uiX,uiY> [--ticks 4] [--click left|right] [--scroll -120] [--settle-ticks <N>] [--out <hover.png>] [--screen <host|farmhand|0..3>] [--instance <Name>]
  sdv-dev input [--gamepad] --press <Btn1[,Btn2:Ticks,...]> [--interval-ticks 4] [--settle-ticks <N>] [--out <shot.png>] [--screen <host|farmhand|0..3>] [--instance <Name>]
      加 `--gamepad` 启用手柄模式（同步写入真实 `GamePadState`，单字母 `A`/`B`/`X`/`Y` 自动映射为手柄 `ControllerA..Y`）；分屏副屏同样支持虚拟鼠标移动/点击/滚轮。

常用按键名：
  手柄：`LT`, `RT`, `LB`, `RB`, `L3`/`LeftStick`, `R3`/`RightStick`, `DPadUp`/`Down`/`Left`/`Right`, `A`/`B`/`X`/`Y`, `Start`, `Back`
  键鼠：`W`,`A`,`S`,`D`, `C`(工具), `X`(交互), `E`/`Escape`, `LeftShift`, `MouseLeft`, `MouseRight`");
                    break;

                case "tilesheet":
                case "map":
                case "map inspect":
                case "map render":
                case "map prefab":
                case "map extract":
                case "map stamp":
                case "map autotile":
                case "map check":
                case "map find-space":
                    Console.WriteLine(@"# sdv-dev map / tilesheet — 地图与贴图离线检视、渲染、拼块与体检工具链

1. 贴图与原版地图检视（无 `Content (unpacked)` 时自动按需直读 `Content\*.xnb`）：
   sdv-dev tilesheet Maps/island_tilesheet_1 --grid --out sheet_grid.png [--tile-size 16] [--zoom 1..6] [--game-path <GameDir>]
   sdv-dev map inspect IslandSouth [--rect 14,32,8,6 [--layer <Layer>]] [--full] [--game-path <GameDir>]

2. 免进游戏 1 秒离线渲染 `.tmx` 与 Content Patcher `EditMap` 补丁预览：
   sdv-dev map render assets/CoralBay.tmx --out preview.png [--season summer] [--zoom 1..4] [--debug-overlay] [--show-paths] [--game-path <GameDir>]
   sdv-dev map render Maps/Town --cp <ModDir> --auto-crop --debug-overlay --out town_patch.png
   sdv-dev map render Maps/BusStop --rect 8,6,14,10 --debug-overlay --out busstop.png
   - `--debug-overlay` 图例：红=阻挡，蓝=`Water=T`，绿=Warp，黄=Action/TouchAction，青=光源。

3. `.tmx` 静态体检与实机空地扫描：
   sdv-dev map check assets/CoralBay.tmx [--entry 15,2] [--json] [--game-path <GameDir>]
   sdv-dev map find-space Beach --size 5x4 [--near 40,20] [--limit 10]

4. 原版跨层预制件与字符地形自动拼块：
   sdv-dev map prefab
   sdv-dev map extract IslandSouth --rect 38,23,4,6 --out palm.prefab.json [--name <Name>] [--include-back] [--game-path <GameDir>]
   sdv-dev map stamp assets/CoralBay.tmx --prefab @island-palm --at 12,8 [--clear] [--include-back] [--game-path <GameDir>]
   sdv-dev map autotile terrain.txt --out assets/CoralBay.tmx [--theme island|beach] [--game-path <GameDir>]");
                    break;

                case "warp":
                case "wait":
                    Console.WriteLine(@"# sdv-dev warp / wait — 实机清锁瞬移与帧等待

用法：
  sdv-dev warp <LocationName> [x,y] [--facing 0..3] [--allow-events] [--no-bypass-festival] [--screen <host|farmhand|0..3>] [--instance <Name>]
  sdv-dev wait [--ticks 20] [--until-ready] [--screen <host|farmhand|0..3>] [--instance <Name>]

说明：
  - `warp` 自动清掉残留状态锁（`killScreen`、`fadeToBlack`、`globalFade`），测试沙盒/带坐标切图默认绕过节庆封路，落地核验防假成功；
  - `wait` 用于推进指定帧数或等待切图黑幕消退（`--until-ready`），支持指定分屏 `--screen` 与 LAN 客机 `--instance`。");
                    break;

                case "eval":
                    Console.WriteLine(@"# sdv-dev eval — SMAPI 主线程实时动态 C# 求值（支持 --stdin 与顶层 using）

用法：
  @'
  using xTile.Layers;
  var tile = Location.Map.GetLayer(""Buildings"")?.Tiles[10, 12];
  return new { loc = Location.NameOrUniqueName, hasBuildingTile = tile != null };
  '@ | sdv-dev eval --stdin [--screen <host|farmhand|0..3>] [--instance <Name>]
  sdv-dev eval --file <script.cs> | --code ""<C#>"" [--screen <host|farmhand|0..3>] [--instance <Name>] [--game-path <GameDir>]

防踩坑提示：
  - 优先用 PowerShell `@' ... '@ | sdv-dev eval --stdin` 避免命令行引号转义问题；
  - 调镜头缩放请用 `sdv-dev env --zoom 0.8` 或 `screenshot --zoom 0.8`（避免未重建 `@Game1.screen` 导致 UV 撕裂）；
  - 内置变量：`Helper` (`IModHelper`), `Monitor` (`IMonitor`), `Player` (`Farmer`), `Location` (`GameLocation`)。");
                    break;

                case "reload":
                    Console.WriteLine(@"# sdv-dev reload — 零重启双层 C# 热更新 + `.fx` 着色器与 Content Patcher 资产热刷

用法：
  sdv-dev reload [--project <ModDir>] [--tier auto|patch|remount] [--dry-run [--out <patch.dll>]] [--assets <A,B>] [--reload-map] [--force] [--instance <Name>] [--game-path <GameDir>]
  sdv-dev reload [--project <ModDir>] --assets-only [--assets <A,B>] [--reload-map] [--instance <Name>] [--game-path <GameDir>]
  sdv-dev reload [--id <ModId>] [--assets <A,B>] [--reload-map] [--instance <Name>]

说明：
  - 默认（C# 模组）：若自上次构建/热更以来未改任何 `.cs` 源码，自动 0.2s 跳过 Roslyn 编译直走纯 `.fx`/资产热刷（含单参/多参 Shader 包装类自动重绑）；有 C# 改动则自动路由 Tier 1 或 Tier 2；
  - 双进程 LAN 联机下省略 `--instance` 时会自动同步热更 `host` 与全部运行中的 `client*` 客机（防止主客机模组代码版本漂移）；显式传 `--instance` 可仅热更单一实例；
  - 也可显式传 `--assets-only` 强制只刷着色器与资产，或 `--force` 强制重编译 C#；所有分支均不隐式跑 `check`。");
                    break;

                case "start":
                case "restart":
                case "window":
                case "live":
                case "saves":
                case "stop":
                case "menu":
                case "ui":
                case "player":
                case "cmd":
                case "logs":
                    Console.WriteLine(@"# sdv-dev 实机生命周期、窗口控制、隔离环境与检视命令

启停、保活与窗口：
  sdv-dev live [--instance <Name>]                                     无锁查看进程、窗口可见性与实时加载进度（默认附带全部 LAN 客机）
  sdv-dev start [--project <dir>] [--mods-path <dir>] [--extra-mods Id1,Id2] [--save <SaveFolder> | --reset-test-world] [--window-mode windowed|borderless|fullscreen] [--maximize] [--vsync on|off] [--size WxH] [--show-console] [--focus] [--background] [--hold] [--timeout 90] [--idle-timeout 25] [--game-path <GameDir>]
      默认启用隔离测试目录（不碰正式 `Mods\`）、默认隐藏 SMAPI 黑框、默认不抢焦点、默认直进专属测试档；在含 `manifest.json` 的目录中可省略 `--project`；冷启动传 `--project` 时会自动检测 `.cs`/`.fx` 源码新旧并增量重编（不隐式跑 `check`）；显式传 `--mods-path` 时绝不清空既有目录（仅增量合入 `--project` 与桥接层）；AI 沙盒终端中推荐以宿主 `IsDaemon: true` 跑 `start --hold` 保活。
  sdv-dev window [--mode windowed|borderless|fullscreen] [--maximize] [--vsync on|off] [--size WxH] [--show | --background] [--no-console | --show-console] [--focus] [--instance <Name>]
  sdv-dev restart [--project <dir>] [--mods-path <dir>] [--extra-mods Id1,Id2] [--save <SaveFolder> | --reset-test-world] [--force] [--window-mode windowed|borderless|fullscreen] [--maximize] [--vsync on|off] [--size WxH] [--show-console] [--focus] [--background] [--hold] [--timeout 90] [--idle-timeout 25] [--game-path <GameDir>]
      先编译（失败保留原进程，不隐式跑 `check`），通过后无锁暂存并在旧进程退出后自动替换 DLL 冷重启；热刷 C#/CP/.fx 统一用 `sdv-dev reload`。
  sdv-dev menu [--instance <Name>] / sdv-dev stop [--instance <Name>] [--force] / sdv-dev saves
      `stop` 不传 `--instance` 时一并清理全部托管 LAN 客机与主机进程。

游戏内检视与操作：
  sdv-dev player [--godmode [on|off]] [--speed +5|off] [--heal] [--screen <host|farmhand|0..3>] [--instance <Name>]
  sdv-dev ui [--id <n> | --match <text> | --response <idx> | --xy <x,y> | --close] [--screen <host|farmhand|0..3>] [--instance <Name>]
  sdv-dev cmd [--instance <Name>] ""patch summary""
  sdv-dev logs [--level Trace|Debug|Info|Warn|Error|Alert] [--tail 40] [--instance <Name>]
      `--level Warn` 含 Warn+Error，`--level Error` 仅含 Error，`--level Alert` 单独查看紫色玩家提醒；`--instance client` 自动读取客机专属 `SMAPI-latest.player-N.txt`。");
                    break;

                case "api":
                    Console.WriteLine(@"# sdv-dev api — 模糊搜索 C# 类、方法（含私有方法）、属性、字段与 SMAPI 事件

用法：
  sdv-dev api <keywords> [--kind class|method|property|event|field|constructor] [--asm sdv|smapi|gamedata|monogame|xtile|harmony|toolkit] [--limit 15] [--json] [--db <DbPath>]");
                    break;

                case "decompile":
                    Console.WriteLine(@"# sdv-dev decompile — 覆盖 Stardew / SMAPI / MonoGame / xTile / Harmony 的实时 C# 反编译

用法：
  sdv-dev decompile <Type | Type.Member> [--lines 200] [--full] [--grep <pattern> [--context 15]] [--game-path <GameDir>]");
                    break;

                case "shader":
                    Console.WriteLine(@"# sdv-dev shader — 内置免安装 HLSL (.fx) -> MonoGame DesktopGL (.mgfxo) 编译器

用法：
  sdv-dev shader <file.fx> [--out <file.mgfxo>] [--defines A=1;B=2] [--debug] [--force]
  sdv-dev shader <modProjectDir> [--force]");
                    break;

                case "config":
                    Console.WriteLine(@"# sdv-dev config — 免重启 0.05 秒实时读取/修改/重置模组配置（兼容 C# SMAPI 模组与 CP 包）

用法：
  sdv-dev config <ModUniqueID> [--get <Key>] [--instance <Name>]
  sdv-dev config <ModUniqueID> Key1=Val1 [Key2=Val2 ...] [--no-save] [--instance <Name>]
  sdv-dev config <ModUniqueID> --reset [--no-save] [--instance <Name>]");
                    break;

                case "screenshot":
                    Console.WriteLine(@"# sdv-dev screenshot — 实机截图、黑屏告警、单令造景、--tour 巡检、A/B 对比、四宫格连拍与整窗分屏截屏

用法：
  sdv-dev screenshot [--mode screen|map] [--scale <0.25..2.0>] [--at <Loc[:x,y]>] [--time 1630] [--weather sun|rain|storm] [--season summer] [--flash 0.95] [--godmode] [--settle-ticks 3] [--zoom 0.75] [--ui-overlay] [--screen <host|farmhand|0..3|all>] [--instance <Name>] --out <shot.png>
      - `--screen all` 直接抓取 `GameRunner.Draw` 合成后的整张双屏/四屏主窗口 BackBuffer（不可与 `--mode map`/`--ui-overlay`/`--zoom`/`--tour`/`--ab-compare`/`--burst` 混用）。
  sdv-dev screenshot --tour ""<Loc1[:x,y][@time]>;<Loc2[:x,y][@time]>..."" | --tour-file <stops.txt> [--settle-ticks 4] [--zoom 0.8] [--screen <host|farmhand|0..3>] [--instance <Name>] --out <tour_grid.png>
  sdv-dev screenshot --ab-compare <ModId[:BoolProp]> [--at <Loc:x,y>] [--zoom 0.8] [--screen <host|farmhand|0..3>] [--instance <Name>] --out <ab.png>
  sdv-dev screenshot --burst [2..9] [--interval-ticks 15] [--pan <dx,dy>] [--zoom 0.8] [--screen <host|farmhand|0..3>] [--instance <Name>] --out <grid.png>");
                    break;

                case "schema":
                    Console.WriteLine(@"# sdv-dev schema — 查询 1.6 GameData 数据表强类型定义

用法：
  sdv-dev schema <TypeOrAssetPath> [--limit 5] [--json] [--db <DbPath>]
  sdv-dev schema --list [--json] [--db <DbPath>]");
                    break;

                case "data":
                    Console.WriteLine(@"# sdv-dev data — 中英文双语检索原版解包 JSON 数据与 XACT 音效

用法：
  sdv-dev data <中文名|英文名|条目ID> [--asset Data/AssetName] [--limit 5] [--json] [--db <DbPath>]
  sdv-dev data --list [--json] [--db <DbPath>]");
                    break;

                case "doc":
                    Console.WriteLine(@"# sdv-dev doc — 全文检索开发文档、Wiki 与 1.6 内建语法表

用法：
  sdv-dev doc <query> [--cat ContentPatcher|Wiki|GameStateQuery|TriggerAction|EventCommand|Harmony|SMAPI|GameData] [--limit 4] [--json] [--db <DbPath>]
  sdv-dev doc --list [--cat <Category>] [--json] [--db <DbPath>]");
                    break;

                case "sync":
                case "status":
                    Console.WriteLine(@"# sdv-dev sync / status — 本地 SQLite 知识库同步与状态查看

用法：
  sdv-dev status [--game-path <GameDir>] [--db <DbPath>]
  sdv-dev sync [--game-path <GameDir>] [--db <DbPath>] [--docs-out <Dir>] [--unpack] [--offline] [--docs-only]");
                    break;

                case "new":
                case "gen-gmcm":
                case "check":
                case "build":
                case "pack":
                    Console.WriteLine(@"# sdv-dev new / gen-gmcm / check / build / pack — 工程脚手架、静态体检、构建与打包

用法：
  sdv-dev new <cp|csharp> --name <ModName> [--author <Author>] [--out <ParentDir>]
  sdv-dev gen-gmcm [<ModDir>] [--config <ModConfig.cs>]
  sdv-dev check [<ModDir>] [--json] [--game-path <GameDir>]
      唯一触发静态体检的入口：1.6 GameData/外键/NPC/GSQ/i18n/HLSL `.fx`/Harmony 验签/MonoGame 渲染 AST/分屏与联机隐患（`ModEntry` 非 `PerScreen` 字段、`IsMainPlayer` 守卫、`BackBufferWidth` 误用）/ `.tmx`。
  sdv-dev build [<ModDir>] [--deploy [--mods-path <Dir>]] [--game-path <GameDir>]
      免 SDK 纯编译 .NET 6.0 C# 模组与全部 `*.fx -> .mgfxo`（不隐式跑 `check`）；`--deploy` 仅写隔离测试目录 `isolated-mods`（或显式 `--mods-path`）。
  sdv-dev pack [<ModDir>] [--out <Release.zip>]
      纯发布打包（不重编译、不跑 `check`）：内置剔除源码/`.fx`/PDB/临时配置、任意层级 `.md` 与 `docs/`/`scripts/`/`tools/`/`screenshots/`/`tests/`、设计源文件（`.psd`/`.aseprite`/`.xcf`/`.blend`）及可执行脚本（防 Nexus Mods 误报毒），并自动读取工程 `sdv-project.json` 中的 `packExclude` 自定义排除列表（支持目录、路径与 `*`/`**` 通配），输出纯英文顶层目录 `.zip` 与 SHA256。");
                    break;

                case "publish":
                    Console.WriteLine(@"# sdv-dev publish — Nexus Mods 官方 API v3 指定 `.zip` 直传发版

API Key 配置（也可设环境变量 `NEXUS_API_KEY`）：
  sdv-dev publish --set-key <YOUR_PERSONAL_API_KEY>
  sdv-dev publish --key-status | --clear-key

上传更新（职责解耦：只原样上传指定 `.zip`，绝不重编译或跑 `check`）：
  sdv-dev publish <Archive.zip> --dry-run
  sdv-dev publish <Archive.zip> --changelog ""<更新日志>"" [--description ""<=255字简述""]
  sdv-dev publish <Archive.zip> --changelog-file CHANGELOG.md [--api-key <Key>] [--nexus-id <id>] [--file-id <id> | --new-file] [--file-name <Title>] [--version <ver>] [--category main|optional|miscellaneous] [--no-archive] [--no-update-version] [--force]");
                    break;

                case "sprite":
                    Console.WriteLine(@"# sdv-dev sprite — 物品/建筑/NPC 动作帧与肖像表情格切分体检与预览

用法：
  sdv-dev sprite <PngOrAsset> [--preset auto|object|craftable|npc|portrait] [--cell <WxH>] [--out <preview.png>] [--zoom 1..8] [--no-bbox] [--game-path <GameDir>]");
                    break;

                case "asset":
                case "harmony":
                case "profile":
                case "bench":
                    Console.WriteLine(@"# sdv-dev bench / profile / asset / harmony — 帧率压测、热点采样、资产追踪与 Harmony IL 透视

用法：
  sdv-dev bench [--ticks 300] [--walk-dir right|left|up|down|circle] [--zoom 1.05] [--godmode] [--uncapped] [--ab <ModId[:BoolProp]>] [--screen <host|farmhand|0..3>] [--instance <Name>]
      输出全帧 `avgFps`、`onePercentLowFps`、`drawMs`、`updateMs`、`presentWaitMs`、`clr`（进程内 GC 堆/Gen2/LOH 增量/GC 停顿占比、锁竞争、`FirstChanceException` 异常计数与 Top 异常类型、线程池状态）、`screenCount`（分屏下额外输出 `perScreen[]`）、`gpuRenderer`、`windowMode`、`vsyncEnabled`、`hotReloadGeneration` 与 `bottleneck`；
      - `--uncapped`：采样期间临时关闭 `IsFixedTimeStep` 与 VSync 并同步 `glFinish()` 测真实 GPU 帧率上限（测完自动恢复）；
      - `--ab <ModId[:BoolProp]>`：同机位自动跑 OFF / ON 两轮并恢复原配置，直接输出单个模块/开关的 `fpsDelta`、`drawMsDelta` 与 `allocMbPerSecDelta`！
  sdv-dev profile [--mode callbacks|alloc|stacks] [--seconds 5] [--top 12] [--instance <Name>]
      - `--mode callbacks`（默认）：临时注入 Harmony 计时探针（测完自动 `UnpatchAll`），精确统计 SMAPI 事件回调与 Harmony 补丁的调用次数、总耗时与单次峰值；
      - `--mode alloc`：零外部工具纯托管 EventPipe 内存分配与 GC 停顿采样（关闭 1kHz `SampleProfiler` 异步挂起，完全规避 .NET 6 下 `ntdll!RtlVirtualUnwind` 撞上高频 Harmony 跳板触发的 `0xC00000FF` 原生崩溃），完整输出窗口内 STW GC 停顿明细（`gc`）与分配归因（`allocations.byCaller` 穿透引擎/SMAPI/`SMAPI.Toolkit`、`byType`、`topSites`）；
      - `--mode stacks`：在 `--mode alloc` 基础上额外开启 1kHz CPU 全调用栈下钻（`cpu.topSelf`/`topInclusive`/`byAssembly`）；若目标场景高频经过大量 Harmony 跳板，建议缩短 `--seconds 2..3` 或改用 `--mode alloc` + `--mode callbacks`。
  sdv-dev asset <TargetAsset> [--key <EntryKeyOrKeyword>] [--out <out.json|out.png>] [--cp-trace] [--limit 10] [--instance <Name>]
  sdv-dev harmony [<TypeOrMethodKeyword>] [--mod <OwnerUniqueID>] [--il] [--limit 40] [--instance <Name>]");
                    break;

                case "env":
                    Console.WriteLine(@"# sdv-dev env — 环境天气、雷电定格、时间季节、镜头缩放与世界状态推进

用法：
  sdv-dev env --weather sun|rain|storm|wind|snow|greenrain [--time 1930] [--season summer] [--day 15] [--year 1] [--instance <Name>]
  sdv-dev env --weather storm --time 2000 --flash 0.95        定格雷暴闪电高光（`--flash off` 关闭）
  sdv-dev env --zoom 0.80                                     安全调整缩放并同步重建全部活跃分屏 `@Game1.screen`
  sdv-dev env --money 50000 --friendship Abigail:1000 --add-item (O)74:5:4 --mail MyMod_Letter [--screen <host|farmhand|0..3>] [--instance <Name>]
  sdv-dev env --advance-days 3                                驱动真实的 `Game1.NewDay` 跨夜结算（自动协同全部分屏与 LAN 客机越过屏障，纯内存不脏档）
  sdv-dev env [--screen <host|farmhand|0..3>] [--instance <Name>]  无参数直接查看当前天气、时间、缩放与缓冲状态");
                    break;

                case "interact":
                    Console.WriteLine(@"# sdv-dev interact — 世界地块/机器/NPC/农具交互模拟

用法：
  sdv-dev interact --place <ItemId> <x,y> [--no-move] [--screen <host|farmhand|0..3>] [--instance <Name>]
  sdv-dev interact --drop-in <ItemId[:数量[:品质]]> <x,y> [--screen <host|farmhand|0..3>] [--instance <Name>]
  sdv-dev interact --right-click [<x,y>] [--screen <host|farmhand|0..3>] [--instance <Name>]
  sdv-dev interact --use-tool <Hoe|Pickaxe|Axe|WateringCan|Scythe|ItemId> <x,y> [--power 1] [--screen <host|farmhand|0..3>] [--instance <Name>]");
                    break;

                case "event-play":
                    Console.WriteLine(@"# sdv-dev event-play — 剧情事件实时排演沙盒

用法：
  sdv-dev event-play [--screen <host|farmhand|0..3>] [--instance <Name>]
  sdv-dev event-play <Location> <EventId> [--keep-seen] [--screen <host|farmhand|0..3>] [--instance <Name>]
  sdv-dev event-play <Location> --script ""<EventStr>"" | --file <event.txt> | --stdin [--screen <host|farmhand|0..3>] [--instance <Name>]
  sdv-dev event-play --step | --skip [--screen <host|farmhand|0..3>] [--instance <Name>]");
                    break;

                case "mp":
                    Console.WriteLine(@"# sdv-dev mp — 本地分屏（2P~4P）与本机双进程真实 LAN 联机自动化测试

用法：
  sdv-dev mp
      查看主机与全部客机进程、各分屏 `screenIndex`/`instanceId`/位置/视口、LAN 服务器监听状态、在线 Peers/Ping 与空闲小屋槽位。

  本地分屏（单进程 `PerScreen<T>` / 分屏渲染 / 多视角 / 手柄验证；所有支持 `--screen` 的命令均接受 `host`/`farmhand` 或 `0..3`）：
    sdv-dev mp add-farmhand [--name <Name>] [--no-auto-join] [--timeout 45]
        自动补建完整小屋与 Farmhand 槽位，拉起分屏并默认自动选槽捏脸直到 `inWorld=true`（传 `--no-auto-join` 仅停留在角色选择界面）。
    sdv-dev mp remove-farmhand [--screen <1..3>]
        移除指定分屏副屏（省略 `--screen` 时移除最后一个副屏）。

  本机双进程真实 LAN 联机（`127.0.0.1:24642`，零 Steam 依赖，触发真实 `IsOnHostComputer=false` / `HasRemotePlayers=true` 与网络序列化）：
    sdv-dev mp add-client [--name <Name>] [--instance <Name>] [--size WxH] [--background] [--show-console] [--focus] [--no-auto-join] [--timeout 90] [--game-path <GameDir>]
        主机自动开启本地 `LidgrenServer` 并补建小屋，复用隔离 Mods 启动独立客机进程直连入场（可传 `--size 1920x1080` 等指定客机分辨率）；后续全部实机命令（`warp`/`player`/`eval`/`screenshot`/`logs`/`bench`/`config`/`reload` 等）加 `--instance client` 即可定向操控。
    sdv-dev mp remove-client [--instance <Name|all>] [--force]
        优雅关闭指定或最后一个 LAN 客机（`--instance all` 关闭全部客机）。

  SMAPI `ModMessage` 双向网络报文抓包遥测：
    sdv-dev mp messages [--instance <Name>] [--limit 50] [--clear]
        查看指定实例最近发出与收到的 `Helper.Multiplayer.SendMessage` 报文记录（方向、ModID、Type、收发玩家 ID 与预览）。");
                    break;

                case "checkpoint":
                    Console.WriteLine(@"# sdv-dev checkpoint — 测试档秒级时光机快照

用法：
  sdv-dev checkpoint save <快照名>
  sdv-dev checkpoint load <快照名> [--force]
  sdv-dev checkpoint list
  sdv-dev checkpoint delete <快照名>");
                    break;

                case "schedule-check":
                    Console.WriteLine(@"# sdv-dev schedule-check — NPC 日程跨图寻路实机推演

用法：
  sdv-dev schedule-check <NpcName> [--key spring] [--instance <Name>]");
                    break;

                case "daemon":
                    Console.WriteLine(@"# sdv-dev daemon — 热驻加速守护进程管理

用法：
  sdv-dev daemon status       查看后台热驻守护进程状态
  sdv-dev daemon stop         停止运行中的守护进程
  sdv-dev daemon start        前台启动常驻守护进程（供 AI 宿主 IsDaemon: true 跨轮保活使用）");
                    break;

                default:
                    PrintHelp(null);
                    break;
            }
        }
    }
}
