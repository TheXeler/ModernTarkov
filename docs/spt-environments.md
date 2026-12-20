# 本地 SPT 环境

日常游玩和默认部署继续使用 `C:\EFT` 的 4.0.13。两个测试包各自解压到仓库根目录下的独立子目录，原始压缩包保留在 `SPTEnvironment\`。整个目录由 Git 忽略。

| SPT 版本 | 服务端目录 | 服务端框架 | 用途 |
| --- | --- | --- | --- |
| 4.0.13 RELEASE | `C:\EFT\SPT` | .NET 9 | 日常游玩与回归基准 |
| 4.1.7 RELEASE | `SPTEnvironment\4.1.7\SPT_Runtime` | .NET 10 | EFT 40743，需单独准备发行包 |
| [4.1.6 RELEASE](https://sns.oddba.cn/article/DUiNeWtMv8N) | `SPTEnvironment\4.1.6\SPT_Runtime` | .NET 10 | EFT 40743，服务端 731d7a2 |
| [5.0.0 BLEEDINGEDGEMODS](https://sns.oddba.cn/article/Err5h4hidjA) | `SPTEnvironment\5.0.0\SPT_Runtime` | .NET 10 | EFT 48982，服务端 c8ab681，2026-12-11 |

游戏构建号取自压缩包名。两个测试目录保留发行包自带的 BepInEx 和运行时文件，均未包含完整游戏。4.1.6 提供了 Assembly-CSharp.dll 的差分补丁。5.0.0 使用 BepInEx.Unity.IL2CPP 和 SPTushonka 插件，客户端适配需要单独验证。

4.0.13 是日常回归基准。4.1.6 以相同的用户功能为目标，可以采用原生实现。5.0.0 暂停适配，恢复时按相同标准评估。各版本分别使用自己的配置、Mod 和测试档案。请勿同时启动占用同一端口的两个服务端。

| 仓库根目录命令 | 作用 |
| --- | --- |
| `.\build.bat` | 默认构建并部署 4.0.13 双端到日常环境 |
| `.\build.bat -NoDeploy` | 在临时目录编译 4.0.13 双端并清理产物 |
| `.\build.bat -Target 4.1.6 -ServerOnly -NoDeploy` | 仅编译验证 4.1.6 服务端 |
| `.\build.bat -Target 4.1.6 -ServerOnly` | 写入 `build/4.1.6/` 并部署到 4.1.6 的 `SPT_Runtime/user/mods/ModernTarkov/` |
| `.\build.bat -Target 4.1.7 -ServerOnly` | 写入 `build/4.1.7/` 并部署到 4.1.7 的 `SPT_Runtime/user/mods/ModernTarkov/` |

4.1.6 和 4.1.7 的双端构建都要求在各自版本目录提供 EFT 40743 的 `EscapeFromTarkov_Data/Managed/`。入口只使用目标环境的程序集。4.1.6 的历史验证结果见[移植评估](spt-4.1.6-port.md)。
