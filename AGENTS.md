# ModernTarkov 工程说明

## 工程结构

- `ModernTarkov/` 是 BepInEx 客户端插件，目标框架为 `netstandard2.1`，插件 ID 为 `xeler.moderntarkov`。启动入口是 `Plugin.cs`。
- `ModernTarkov.Server/` 是 SPT 服务端 Mod，目标框架为 `net9.0`，Mod GUID 为 `xeler.moderntarkov.server`。启动入口是 `Mod.cs`。
- `ModernTarkov.Shared/` 存放双端共同编译的协议源码与 `Version.props`。修改协议字段或版本规则时，从这里维护共享定义。

## 构建

ModernTarkov 客户端和服务端的所有构建（包括编译验证）必须从仓库根目录通过 `build.bat` 执行。禁止直接调用 `dotnet build`、`build.ps1` 或其他构建入口绕过该脚本。

```powershell
.\build.bat
```

`build.bat` 调用 `build.ps1`，以 Release 配置构建双端，将版本化 DLL 输出到 `build/` 并部署到 `C:/EFT` 下的对应安装目录。检查脚本退出码。仅编译验证使用 `-NoDeploy`，产物仅留在临时目录。SPT 4.0.13 可用 `-WithProbe` 同时构建探针，或 `-ProbeOnly` 只构建探针。探针也必须使用根目录 `build.bat`。

部署时覆盖同名 DLL，清理同一组件的旧版本，确保加载目录只保留当前版本。复制完成后核对目标 DLL 的 SHA-256 与构建产物一致。游戏程序集、Mod 二进制、构建产物、日志、存档和本机配置均不提交到仓库。

| 组件 | 安装位置 |
| --- | --- |
| ModernTarkov 客户端 | `C:/EFT/BepInEx/plugins/ModernTarkov/ModernTarkov.<版本>.dll` |
| ModernTarkov 服务端 | `C:/EFT/SPT/user/mods/ModernTarkov/ModernTarkov.Server.<版本>.dll` |
| ModernTarkovProbe | `C:/EFT/BepInEx/plugins/ModernTarkov/ModernTarkovProbe.dll` |

## GitHub Release

正式发布使用官方仓库 [TheXeler/ModernTarkov](https://github.com/TheXeler/ModernTarkov)。客户端自动更新按自身游戏构建号在正式 Release 中选择版本最高的客户端 DLL，并校验 GitHub 提供的附件 SHA-256 摘要。40087 和 40743 的更新各自匹配对应的构建号。

1. 核对目标游戏构建、SPT 版本、`ModernTarkov.Shared/Version.props` 和 `ChangeLog.txt`。确认工作区干净、待发布提交已推送，并检查完整版本号对应的标签和 Release 是否已存在。
2. 从仓库根目录运行 `build.bat` 构建、部署并生成 `build/` 中的发布 DLL，检查退出码、双端版本和部署校验结果。默认目标 SPT 4.0.13 对应 EFT 40087。SPT 4.1.7 使用 `-Target 4.1.7`，对应 EFT 40743，产物写入 `build/4.1.7/`，按游戏构建号分别打包。SHA-256 Git 仓库由构建入口关闭当前 SDK 不兼容的 Source Link 查询。
3. 双端包命名为 `ModernTarkov-Full-<版本>.zip`，按游戏根目录布局打包 DLL，附上许可证和更新日志。另上传 `ModernTarkov.<版本>.dll` 和 `ModernTarkov.Server.<版本>.dll`，供单端安装。自动更新依赖单独上传、文件名带完整版本号的客户端 DLL。为 ZIP 和 DLL 生成 `SHA256SUMS.txt`。
4. 将完整版本号作为 Git 标签推送，标签指向实际用于构建的提交。建立 Release 草稿，写明适用版本、变更和安装方式，上传附件后逐个比对文件大小与 GitHub 提供的 SHA-256 摘要。核对通过后发布正式版，并确认公开页面、标签指向及附件可用。旧版 40087 客户端仍读取 GitHub Latest，发布 40743 时保留 40087 的 Latest 设置。

## 双端协议与版本

- 改进或修改任何网络协议前，必须先阅读并核对现行协议文档 [docs/protocol-1.0.md](docs/protocol-1.0.md)，确认受影响的握手、功能表、请求与回包、缓存校验及兼容回退规则。协议行为有变动时，必须在同一次修改中同步更新该文档。
- 新增网络优化时，在共享功能表中定义功能标识和版本。客户端只启用本地允许且当前登录已获服务端确认的功能。
- 客户端和服务端均可单独安装。登录继续使用 SPT 的 `/client/game/start` 回包格式。客户端收到兼容服务端的确认头后，才为当前连接启用网络优化。
- 缺少任一端、协议版本不兼容或协商未成功时，使用 SPT 原版请求和回包。改动增量回执或缓存校验时，要覆盖双端兼容、客户端单装、服务端单装、版本不兼容四种情况。
- 服务端档案是物品和任务状态的权威来源。增量回执与校验码只影响网络传输和客户端缓存。
- 发布版本由 `ModernTarkov.Shared/Version.props` 统一生成。格式为 `游戏构建号.协议兼容号.编译包号`，协商比较前两段。程序集版本和 Windows 文件版本使用 `1.0.0.0`。发布文件名使用 `ModernTarkov.<版本>.dll` 与 `ModernTarkov.Server.<版本>.dll`。

## 修改与验证

- 从 `40087.1.13`（简称 `1.13`）起，每次新增、调整或移除功能，以及修复问题、优化性能或改进兼容性后，必须在同一次修改中更新仓库根目录的 `ChangeLog.txt`。首次记录时创建文件，无需补写 `40087.1.12` 及更早版本。
- 更新日志按完整发布版本号倒序排列，同一版本的改动合并在同一标题下。用中文简述玩家或服主能感知的变化，涉及配置、安装要求或兼容性变化时写明影响。仅修改文档或排版时无需添加条目。

- 修改 Harmony 钩子时，核对目标游戏或 SPT 程序集中的方法签名。涉及响应格式的改动同时检查客户端解析与服务端生成逻辑，并编译两端。

## 客户端第三方 Mod 兼容性

- 兼容补丁按目标插件分别放在 `ModernTarkov/Compatibility/`，使用独立的 Harmony ID。在 `Plugin.cs` 声明 BepInEx 软依赖，按插件 GUID 检测。未安装时直接跳过，避免引入第三方 DLL 编译依赖。
- 每个补丁用 `System.Version` 定义 `MinimumVersion` 和 `MaximumVersion`，按数值比较，包含两个端点。`MaximumVersion = null` 表示无上限，所有达到最低版本的插件均进入签名检查。需要限定单一版本时将上下限设为同一值。
- 版本匹配后核对目标程序集中的类型、方法参数、返回类型、字段类型及静态属性。签名不匹配或安装失败时记录原因并跳过该补丁，其他功能继续加载。日志使用实际插件版本。
- 只拦截已确认的异常条件，保留正常流程，避免吞掉无关异常。验证插件缺失、低于下限、等于下限、无上限时的更高版本，以及设置上限后的边界和越界行为。

## 性能探针

`Probe/ModernTarkovProbe.csproj` 是独立的 BepInEx 探针，固定输出 `ModernTarkovProbe.dll`，与主插件同目录。安装与配置见 `Probe/README.md`。更新和清理由主插件负责，探针不参与。

按会话查看 `C:/EFT/Logs/ModernTarkovProbe/`。从 `summary.log` 查看峰值排行，用 `timing.log` 对齐长帧、回调、线程、GC 和 HTTP 编号，用 `traffic.log` 检查耗时与包体大小。Unity HTTP 耗时截至托管完成通知，包含该通知的派发等待。
