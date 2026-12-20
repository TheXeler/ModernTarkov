# ModernTarkov 双端协议 1.0

本文以 `40087.1.15` 双端源码为基准。**1.0 是本文档的版本。HTTP 头中发送完整的三段发布版本号**，例如 `40087.1.15`。

SPT 4.1.6 测试服务端使用 `40743.1.15`，协议兼容号仍为 1。两种游戏构建之间不启用协商优化。40743 使用 SPT 原生 Bundle 缓存，双端不提供 `bundle-digest`，第 5 节的本地索引和清单交换仅用于 40087。40743 的交易回执在 SPT 生成并克隆输出后过滤，保留原生交易维护流程。对话模板由流式响应转换，线上字段与第 3.4 节相同。实测范围见[移植评估](spt-4.1.6-port.md)。

ModernTarkov 的网络优化复用 SPT 的路由、登录回包和错误处理。可选的紧急撤离使用独立授权路由。服务端档案决定物品、任务及技能状态。每次登录，客户端列出本机可以使用的网络优化，服务端返回当前连接允许启用的子集。没有确认的项目继续使用原版流程。Bundle 本地索引可以独立工作。

## 1. 版本与登录

发布版本格式为 `游戏构建号.协议兼容号.编译包号`。解析器接受最多 32 个字符，要求能用 `System.Version` 解析并按三段格式原样输出。缺段、四段、前导零、空格和预发布后缀都会导致协商失败。兼容性只比较前两段。

| 客户端 | 服务端 | 当前规则的结果 |
|---|---|---|
| `40087.1.9` | `40087.1.8` | 版本兼容，双方还须支持功能表并逐项确认 |
| 双端版本相同 | 任一端缺少功能表 | 不启用协商优化 |
| `40087.1.9` | `40087.2.0` | 兼容号不同，使用 SPT 原版通信 |
| `40087.1.9` | `40088.1.9` | 游戏构建号不同，协议不启用 |
| 仅客户端安装 | 原版 | 收不到确认头，使用 SPT 原版通信 |
| 原版 | 仅服务端安装 | 没有客户端版本头，保留原版回包 |

该表描述协议判定，不能据此推断不同游戏构建可以登录，或所有历史编译包都支持后续新增功能。全局配置的整数兼容处理支持单端安装，见第 2.1 节。

### 1.1 握手示例

客户端向 `/client/game/start` 发送原版请求，附加以下头。功能表与登录共用一次 HTTP 往返。这个例子中客户端希望使用六项功能。

```http
X-ModernTarkov-Version: 40087.1.9
X-ModernTarkov-Features: 1;receipts=2;skills=1;assorts=1;listing-fees=1;estimates=1;bundle-digest=1
X-ModernTarkov-Bundle-List-V1: 1BB5BF91
```

示例服务端的手续费补丁没有成功安装。HTTP 200 响应保留原版正文，确认另外五项。客户端仍按原版流程单独上报手续费。

```http
X-ModernTarkov-Server-Version: 40087.1.9
X-ModernTarkov-Accepted-Version: 40087.1.9
X-ModernTarkov-Enabled-Features: 1;receipts=2;skills=1;assorts=1;estimates=1;bundle-digest=1
X-ModernTarkov-Bundle-List-V1: 1BB5BF91
```

1. 每次发起登录，客户端替换上次协商状态，记录请求对象、服务器地址及当前 SPT 会话。服务器地址包含协议、主机、端口及 `/client/` 之前的路径前缀。
2. 服务端收到版本头后回报自己的 `X-ModernTarkov-Server-Version`。客户端版本唯一且兼容、请求表唯一且格式有效时，才返回 `X-ModernTarkov-Accepted-Version` 和确认表。确认版本取服务端发布号。
3. 客户端要求响应属于当前登录请求、服务器和会话，HTTP 状态码为 200，确认版本兼容，且服务端版本头如存在必须与确认版本相同。客户端将确认表与本次请求表取交集，并检查依赖。缺少确认表、表无效或协商失败时清空全部网络优化，登录仍按 SPT 处理。
4. 后续条件读取及增量回执请求携带版本头和对应功能头。服务端逐请求检查版本、功能可用性及业务字段，不保存完整协商表。紧急撤离单独记录已协商的 SPT 会话，每次重新登录时撤销该会话原有的主机确认。上架手续费随命令传递。估价复用和 Fika 异步发送不改变各自的 HTTP 格式。

### 1.2 功能表格式

两种头使用同一个编码。开头的 `1` 是功能表格式版本，单独的 `1` 表示空表。后面每项写成 `;名称=修订号`，顺序不限。名称区分大小写，仅允许小写 ASCII 字母、数字和连字符。修订号是无前导零的正 Int32 十进制整数。整个值至多 1024 个字符，不含空格。格式版本未知、重复名称、重复头、空项或非法数字使整表失效。合法的未知名称或不匹配的修订号只跳过该项。

| 功能及修订号 | 用途 | 启用条件 |
|---|---|---|
| `receipts=2` | 物品事件精简回执 | 双端物品回执补丁可用 |
| `skills=1` | 技能增量 | 已确认 `receipts=2`，且客户端队列补丁可用 |
| `quest-progress=1` | 任务交付进度 | 已确认 `receipts=2`，且客户端交付补丁可用 |
| `prices=1` | 商人物价共享 | 双端价格补丁可用 |
| `assorts=1` | 商人货单校验 | 双端货单补丁可用，仍逐次校验库存 |
| `market-categories=1` | 跳蚤市场分类数量增量 | 双端搜索补丁可用且客户端启用 `MarketCategoryDeltas` |
| `packed-categories=1` | 大批分类按列紧凑编码 | 已确认 `market-categories=1` 且服务端允许紧凑编码 |
| `quests=1` | 任务及周期任务校验 | 双端任务列表补丁可用 |
| `dialogue=1` | 对话模板校验 | 双端对话补丁可用 |
| `listing-fees=1` | 合并上架手续费 | 双端手续费补丁可用，独立于回执模式 |
| `estimates=1` | 单品市场估价短期复用 | 客户端缓存时间大于零 |
| `bundle-digest=1` | 登录时交换 Bundle 摘要 | 客户端携带摘要头且服务端摘要可用 |
| `emergency-extract=1` | Fika 脱困和紧急撤离 | 客户端成功加载兼容模块、服务端允许，使用前另需本局主机确认 |
| `fika-deployment=1` | Fika 加载名单同步与首次部署恢复 | 40087，房主和队员分别协商，服务端允许 |
| `fika-continuity=1` | Fika 局内短时恢复 | 40087，依赖 fika-deployment=1，须另行确认同一连接 |
| `fika-presence=1` | 后台发送 Fika 在线状态 | 客户端已安装匹配版本的 Fika 并成功加载补丁 |
| `globals-integral=1` | 由服务端处理全局配置的整数兼容 | 双端补丁可用，客户端收到当前连接的确认后跳过本地处理 |

客户端只登记本地配置允许且补丁安装成功的项目。服务端在模块安装完成后汇总可用项目。估价和 Fika 只改变客户端调度，服务端默认允许这两项。技能和交付进度可以各自关闭，缺少回执时两者都禁用。登录前的 Bundle 本地文件校验、内存清理及本地任务扫描不依赖网络功能表。

旧端即使与新端发布号相同，也可能只认识版本头或旧的 `X-ModernTarkov-Listing-Fee`。这两种头都不能替代功能表。服务端启动摘要只记录服务端版本及可用总数。客户端登录摘要只记录双端版本和本次实际启用的总数，协商失败时为 0，未报告版本显示为 `unknown`。日志省略明细，HTTP 头仍传递完整功能表。服务端内部查询算法不改变数据格式，不占用协商条目。

## 2. 路由速查

下表给出服务端匹配的路径。以 `/` 结尾的两行按前缀匹配，其余逐字匹配，区分大小写。保留 SPT 原有拼写 `repeatalbeQuests`。

| 路径 | 功能头 | 首次请求 | 已有缓存或后续请求 |
|---|---|---|---|
| `/moderntarkov/emergency-extract/v1` | 无，版本在 JSON 正文中 | 主机登记或队员查询 | 返回本局确认剩余秒数 |
| `/moderntarkov/fika/deployment/v1` | 无，版本在 JSON 正文中 | 房主上报或队员读取本次连接的角色状态 | 0 未确认，1 首次上传，2 复用已有角色流程 |
| `/moderntarkov/fika/continuity/v1` | 无，版本在 JSON 正文中 | 房主登记与队员查询恢复窗口 | 0 未确认，1 登记成功，查询成功返回窗口秒数 |
| `/client/game/start` | `X-ModernTarkov-Features` | 本机请求表 | 每次登录重新协商 |
| `/client/globals` | 无 | 普通读取 | 每次按第 2.1 节处理当前值 |
| `/client/game/start` | `X-ModernTarkov-Bundle-List-V1` | 可选，扫描未完成时为 `pending` | 8 位 CRC32 |
| `/client/items/prices/` | `X-ModernTarkov-Price-Version` | 省略 | 价格表摘要 |
| `/client/trading/api/getTraderAssort/` | `X-ModernTarkov-Assort-Version` | `1` | 货单摘要 |
| `/client/ragfair/find` | `X-ModernTarkov-Market-Categories` | `1` | 上次分类快照的 32 位十六进制标识 |
| 同一搜索请求 | `X-ModernTarkov-Packed-Categories` | 确认紧凑编码后发送 `1` | 同左 |
| `/client/quest/list` | `X-ModernTarkov-Quest-Version` | `1` | 任务列表摘要 |
| `/client/repeatalbeQuests/activityPeriods` | `X-ModernTarkov-Quest-Version` | `1` | 周期任务列表摘要 |
| `/client/dialogue` | `X-ModernTarkov-Dialogue-Version` | `1` | 对话模板摘要 |
| `/client/game/profile/items/moving` | `X-ModernTarkov-Move-Receipt` | 当前发送 `2` | 服务端支持 `1` 和 `2` |
| 同一物品事件请求 | `X-ModernTarkov-Skills-Version` | 可选，`1` | 技能摘要 |
| 同一物品事件请求 | `X-ModernTarkov-Quest-Progress` | 可选，`1` | 仍为 `1` |
| 同一物品事件请求 | 命令字段 `modernTarkovListingFee` | 仅已协商的上架操作 | 每笔报价独立 |

除 Bundle 外，表中的摘要均为 SHA-256 的 64 位大写十六进制字符串。比较时区分大小写。服务端先检查值的数量及长度，再比较内容。长度正确但内容不同的摘要不能命中。货单、任务、对话及技能头中的 `1` 表示请求建立基线。价格表没有这个标记。

### 2.1 全局配置整数兼容

EFT 将 `data.config.SkillFatigueReset` 读作 Int32。服务端补丁在生成 SPT 回包前检查当前值，必要时为本次响应生成副本并把该字段写成 JSON 整数。服务端的浮点属性、配置文件与存档保留原值。客户端补丁在游戏反序列化回包前处理同一字段，也接受用 JSON 字符串承载的数字。

双端按最接近的整数舍入，中点向远离零的方向取整，例如 `0.1 → 0`、`1.5 → 2`、`-1.5 → -2`。无法安全转换为 Int32 时保留原值并记录告警。

服务端补丁对所有客户端生效。客户端补丁在服端缺少功能、协议不兼容或握手未完成时生效。当前服务器及会话确认 `globals-integral=1` 后，客户端跳过重复检查。该路由沿用原有 SPT 封装和压缩，不增加请求头或缓存状态。

## 3. 条件读取

以下各节描述 SPT 响应的 `data`。货单、任务、对话只改写 `err` 为整数 0 且数据结构符合预期的响应，保留其余顶层字段。命中通过响应内容表达，不使用 HTTP 304。客户端也能解析未启用对应功能的服务端发来的原版数据。

### 3.1 商人物价

客户端按服务器缓存基础价格表与汇率表，各商人共用。首次没有有效缓存时发送普通请求。两表均非空时保存，并在下次请求中提供版本。磁盘缓存位于 BepInEx 缓存目录下的 `ModernTarkov/`，加载时重新计算摘要。

服务端仅在两表非空且版本相同时将 `Prices` 与 `CurrencyCourses` 同时设为 null，保留其他字段。序列化器可能省略空值。客户端只在本次实际发送过版本头且两表都为空引用时，用本次提供的缓存副本补齐。只缺一张表时不做成对替换。

摘要输入使用 .NET `BinaryWriter`，按以下顺序写入。

1. 写入 Int32 常量 `1`。
2. 先写价格表，再写汇率表。每张表按字符串键的 `StringComparer.Ordinal` 顺序排列，先写 Int32 条目数。
3. 每条记录写入字符串键及 Double 值。价格键由物品 ID 转为字符串。字符串为 7 位变长编码的 UTF-8 字节数加 UTF-8 正文，数值使用小端序。

### 3.2 商人货单

要求 `data` 为对象且 `items` 为数组。服务端从 `data` 排除 `nextResupply`、`modernTarkovAssortVersion`、`modernTarkovAssortUnchanged`，将剩余字段按原枚举顺序使用默认 `Utf8JsonWriter` 写成对象，再计算摘要。

| 状态 | 返回的 data |
|---|---|
| 首次或变化 | `modernTarkovAssortVersion`、原有货单详情及原本存在的 `nextResupply` |
| 命中 | `modernTarkovAssortVersion`、`modernTarkovAssortUnchanged: true` 及原本存在的 `nextResupply` |

客户端按会话后端和完整 URI 保存货单，同一 URI 的并发请求共用进行中的任务。命中时重新解析缓存快照，并应用回包中的补货时间。若收到未变化标记却没有匹配缓存，使用 `1` 重试一次。仍无法匹配时返回错误。

### 3.3 任务与周期任务

要求原始 `data` 为数组。摘要覆盖 `data.GetRawText()` 的 UTF-8 字节，包含数组内部的原始空白。客户端按会话后端、URI 和序列化请求参数区分缓存，无参数时以空字符串为键。

假设原始数组是 `[]`，首次请求携带 `X-ModernTarkov-Quest-Version: 1`。服务端返回的 `data` 如下。

```json
{
  "modernTarkovQuestVersion": "4F53CDA18C2BAA0C0354BB5F9A3ECBE5ED12AB4D8E11BA873C2F11161202B945",
  "quests": []
}
```

再次请求将上述摘要放入版本头。数组未变化时，服务端返回以下 `data`。

```json
{
  "modernTarkovQuestVersion": "4F53CDA18C2BAA0C0354BB5F9A3ECBE5ED12AB4D8E11BA873C2F11161202B945",
  "unchanged": true
}
```

客户端只在版本一致且持有快照时复用。收到原版数组时直接解析。收到无法使用的包装对象时，再走一次原版读取。空响应按原流程返回默认值。

### 3.4 对话模板

要求原始 `data` 为对象，且 `data.elements` 为数组。摘要覆盖**改写前整个 SPT 响应字符串**的 UTF-8 字节，顶层字段和空白也会影响结果。

- 首次或变化时，`data.modernTarkovDialogueVersion` 保存摘要，`data.templates` 保存原始 `data` 对象。
- 命中时返回 `data.modernTarkovDialogueVersion` 和 `data.unchanged = true`。
- 客户端按完整 URI 在进程内缓存。无版本字段时按原版对象解析。包装对象无法复用或解析为有效模板时回到原版读取路径。

### 3.5 市场估价与 Fika 状态

确认 `estimates=1` 后，客户端按会话及物品模板复用 `/client/ragfair/itemMarketPrice` 的成功结果。默认从发起请求时起计 5 秒，登录和物品事件请求及回包使缓存失效。`/client/ragfair/find` 的实际可购买报价仍由游戏处理。

确认 `fika-presence=1` 后，客户端保留 Fika 的原有节流，串行发送 `/fika/presence/set`，等待中的状态只保留最新一条。重新协商后丢弃尚未发送的旧连接状态。未确认时使用 Fika 原有发送方式。

### 3.6 跳蚤市场分类数量增量

SPT 继续使用原有 zlib 压缩。搜索仍查询当前市场，保留本次的 `offers`、`offersCount`、`selectedCategory` 和交易限制。只对包含 128 至 32768 个条目的 `categories` 使用本节协议。没有分类表、小表、超大表、未协商或没有合法请求头时走原版路径。

1. 首次请求携带 `1`。完整响应附带 `modernTarkovCategoriesVersion` 和 `modernTarkovCategoriesCount`，分别为本次快照的随机 GUID（N 格式）和完整条目数。此标识仅用于匹配快照，不是内容摘要。
2. 服务端按玩家会话保留最近一次分类数量副本，最多 32 个会话。客户端按连接保存副本。请求头与服务端上一份快照匹配且增删改总数不超过当前条目数的一半时，响应附带 `modernTarkovCategoriesBase` 和 `modernTarkovCategoriesRemoved`。前者为本次请求使用的旧标识，后者为删除的分类 ID 数组。`categories` 只含新增及数量变化的条目。其他情况返回完整分类表。
3. 客户端在请求发起时对应的副本上删除、覆盖和新增条目，核对基线标识、删除项及最终数量，合并后再交给游戏。无法还原时丢弃缓存并以原版搜索重试一次。并发响应乱序或服务端重启可能导致下次全量传输，不会重放上架或购买。

### 3.7 紧凑分类编码

1. 双端确认 `packed-categories=1`，且请求同时携带合法分类快照头和唯一的紧凑编码头 `1` 时，服务端可压缩本次需要发送的分类表。任一端缺少该功能仍可使用 3.6 的普通 JSON 增量。在服务端 DLL 同目录的 `ModernTarkov.Server.cfg` 的 `[Market]` 段设置 `PackedCategories = false`，重启服务端后就不再确认此项。
2. 当完整表或增量中有 n 个条目，128 ≤ n ≤ 32768，所有 ID 均能转成 12 字节且计数非负时，将 `categories` 置为空对象。扩展字段 `modernTarkovPackedCategories` 为标准 Base64 字符串。解码后前 12n 字节依次为每个 ID 的 24 位十六进制文本按字节对转换的结果，随后 4n 字节按相同顺序存放小端 Int32 数量。原来的快照标识、总数、删除项及实时报价都保留，外层仍由 SPT 进行 zlib 压缩。
3. 客户端校验长度、计数范围、重复 ID、声明总数及基线，先还原分类键值对，再按 3.6 合并。未确认的紧凑字段或损坏数据触发一次无优化头的只读查询。服务器内部索引、支付查询和 UI 网格优化不参与握手。

### 3.8 Fika 脱困和紧急撤离

客户端配置 `[Emergency Extraction] Enabled = true`、`Shortcut = F9`，服务端 `ModernTarkov.Server.cfg` 的 `[Raid] EmergencyExtract = true`，修改开关后重启对应端。仅支持通过签名检查的 Fika 2.2.6。独立版 XelerEmergencyExtract 须移出插件目录，它不受此协议约束。

登录协商成功并进入已开始的战局后，主机和队员向 `/moderntarkov/emergency-extract/v1` 发送 POST。以下为主机示例，队员将 `Publish` 设为 `false`。

```json
{"Version":"40087.1.12","Host":"123456781234567812345678","Raid":"a71bbabd-17dc-48c0-a51e-9c5576ae4418","Publish":true}
```

- `Host` 取 Fika 的 GroupId，`Raid` 取本局 ServerGuid。服务端检查协议版本、会话协商记录和档案存在性。只有主机档案 ID 属于请求会话的 PMC 或 Scav 才能登记。每个主机只保留最近一次登记的战局，45 秒后过期。
- 回包为 JSON 整数 0 至 45，表示匹配主机和战局的剩余有效秒数。0 表示禁用。客户端从发出请求时计时，每 15 秒刷新或在到期前 3 秒提前刷新，未获确认时 5 秒后重试。请求失败按 0 处理。切换登录、战局、角色或授权失效时清除二次确认及倒计时，丢弃旧战局回包。
- 未协商、仅安装一端、版本不兼容时不发起授权请求。没有有效确认时按键静默跳过，不占用 Fika 自由镜头按键。授权后先检查四向通行和 3 米内安全落点，找不到落点才允许再次按键开始 60 秒倒计时。再次按键或移动至少 0.2 米取消，到期复查地形和战局时间。
- 服务端只确认主机登记，地形、传送及撤离仍由本地游戏和 Fika 处理。此路由不写档案，不验证客户端程序完整性，也不替代 Fika 的成员管理。

### 3.9 Fika 战局恢复

1.14 对 COMPLETE 额外要求已有相同主机与战局标识的本地记录。仅凭房间名单自动发现只适用于 IN_GAME。手动恢复复查战局后调用原生列表中对应的可用加入按钮。房主开局后断线保留加载界面成员显示，连接就绪计数仍按实际连接维护。

40087.1.13 菜单复用 Fika 2.2.6 的房间查询和加入流程。开局后补传首次角色数据和同步加载名单使用可选功能 `fika-deployment=1`。SPT 登录回包、档案保存、现有缓存校验与其他功能保持原样。

菜单通过 Fika 的 `LocationRaids` 和 `GetHost` 检查原成员、死亡标记、战局状态与 ServerGuid。仅对本人作为非房主且仍存活的队员显示入口。房主初始化中（LOADING）保留已有记录并等待复查。准备完成（COMPLETE）按普通加入返回等待界面。已启动（IN_GAME）使用重连握手。加入前复查地图、时间、阵营和战局标识，使用复查时的阶段。房主重新建局、死亡、撤离或成员资格失效时不能凭旧记录重新部署。

客户端配置位于 `[Fika.Reconnect]`。总开关 `Enabled`、超时后重试 `AutoReconnect`、跨进程记录 `PersistReconnectRecord`、房主退出提示 `WarnHostBeforeClosing` 默认开启。状态复查间隔 `StatusRefreshSeconds` 默认为 15 秒，可设 5–300 秒。房主提醒依赖 `[Compatibility] GuardFikaStartupDisconnect`。缓存按后端和档案隔离，仅存房主 ID 与战局 GUID，位于 `BepInEx/cache/ModernTarkov/Reconnect/`。缓存没有授予加入资格的作用。

普通客户端的 Timeout 会标记本次中断。已开局时通过游戏失败回调返回菜单，加载中则中止仍在轮询的异步等待。1.14 回到菜单并确认原战局后立即尝试加入，失败后每次再等 5 秒，累计最多 12 次。Esc 取消后续尝试，已经发出的原生请求可能需要等它返回。完全重启游戏后只提供手动入口。

#### 首次部署确认

普通房主与队员启用 `[Compatibility] GuardFikaStartupDisconnect`，队员另需启用 `[Fika.Reconnect] Enabled`。服务端 `[Raid] FikaDeployment` 缺省为 true。登录协商成功后向 `/moderntarkov/fika/deployment/v1` 发送 POST。字段为 Version（完整发布号）、Host（房主档案 ID）、Raid（ServerGuid）、Player（本局 PMC 或 Scav 的档案 ID）、Connection（LiteNetPeer.ConnectTime 的 i64 值）、Publish 和 Fresh（布尔值）。

1. 房主收到开局后的加载档案时用 Publish=true 上报。尚未部署、未完成角色创建、无排队数据、无现存实体且未撤离时 Fresh=true。已有角色或在途资料时 Fresh=false。服务端核对房主身份，仅暂存本次连接的选择，最多 300 秒，重新登录清理房主记录。
2. 队员在请求本人档案前用 Publish=false 查询。服务端核对版本、协商、角色归属、Fika 房间 GUID、IN_GAME 状态和存活非观战成员资格。响应 1 或 2 只能读取一次。1 保留本次 SPT 会话提供的角色，执行 Fika 首次角色上传及注册，并继续第二阶段世界同步。2 走原版档案恢复。0 表示未确认或上报完成。查询最多四次，间隔 350 ms。
3. 单端安装、协议不匹配或未协商时不发送扩展请求。缺少主机确认、后端无法核实或请求失败时保留原版重连，不从简档重建物品。服务端不保存装备副本、不重写档案。转场不走首次补传。加载名单复用原有 Fika 包，见 [Fika 协议](fika-protocol-2.2.6.md#71-moderntarkov-40087113-重连入口)。

### 3.10 Fika 局内快速恢复

1.14 房主上报失败时最多尝试 5 次，队员查询最多 12 次，失败后间隔 3 秒。这是开局时的后端协商，与断网后的 24 次恢复核对分开计数。收到本轮一致回复后，若仍有物品回调，允许在该轮截止前等待回调结束并再次校验状态。

仅适用于 40087、Fika 2.2.6。房主和队员启用加载保护与客户端 `[Fika.Reconnect] FastReconnect`。队员还需启用重连菜单和 AutoReconnect。服务端 `[Raid] FikaDeployment` 与 `FastReconnect` 默认均开启。登录协商必须同时选中 `fika-deployment=1` 和 `fika-continuity=1`，不修改 SPT 登录回包、物品回执、缓存校验或档案。

双方在同一战局、同一玩家、同一条连接上使用 POST `/moderntarkov/fika/continuity/v1`。沿用 3.9 的 Version、Host、Raid、Player、Connection、Publish 字段，以整数 Window 代替 Fresh。房主收到该玩家首份实际快照后登记 180 秒窗口。服务端接受的 Window 上限为 180 秒。服务端核对房主档案和协商状态，记录有效 90 秒，房主重新登录清除。该期限只用于首次协商。

队员使用 Publish=false 查询。服务端复核参战成员、房间、死亡和观战状态后返回双方窗口的较小值。新版客户端仅接受 180。旧房主只提供 60 秒时，新队员回退到完整重连。新版房主配合旧队员时，旧队员仍可协商 60 秒。未确认返回 0。缺少一端、协议不兼容、旧功能表、插件签名变化或查询未成功时，不开启局内扩展，仍使用 Fika 原有传输和完整重连路径。

双方确认后通过原 LiteNetLib 连接交换有序控制消息，详见 [Fika 协议](fika-protocol-2.2.6.md#72-40087114-局内快速恢复)。仅对已收到有效响应的连接延长存活时间，不更改共享网络管理器的超时参数。进入快速恢复后立即尝试，前 12 次每 5 秒一次，后 12 次每 10 秒一次。180 秒到期或主动取消会结束本地恢复，保留手动入口，不再接着执行 12 次菜单重试。原连接已经销毁时无法复用场景。

## 4. 物品事件回执

本节字段位于 `data.profileChanges[会话 ID]` 下。请求批次沿用 SPT 的命令结构。**省略的段表示本次回执没有该段更新，客户端应保留已有状态。** 不应为获取完整回执而自动重放含交易或交付的请求。

### 4.1 回执模式

`X-ModernTarkov-Move-Receipt` 的值只决定回执模式。即使它是 `2`，协议兼容号仍为 `1`。

| 值 | 服务端处理 |
|---|---|
| 缺失、重复或其他值 | 保留原版处理，忽略本次技能和任务进度扩展 |
| `1` | 仅对符合条件的仓库内移动尝试轻量回执 |
| `2` | 包含仓库轻量回执，并支持按批次过滤档案变化、技能增量和任务交付进度 |

**仓库内移动**要求批次非空，全部是 `Move`。物品原本就在当前 PMC 仓库的 `hideout` 槽位，目标仍为该仓库和槽位，目标位置为对象，物品未绑定快捷栏。来源和目标所有者应为空或与当前 PMC 一致，排除商人及邮件。

轻量回执还要求无警告、无额外扩展、仅有当前会话的变化记录，且物品增删改、任务、技能、商人关系、生产等受检项均无需要发送的变化。此时 `profileChanges` 可为 `{}`。若转账限额被重置，可只返回相关更新。存在生产或到期改进时仍需处理藏身处状态，模式 1 回到原版路径，模式 2 可通过前后快照过滤。

**模式 2 的一般批次**比较操作前后的经验、健康、技能、商人关系、生产、改进及转账限额，保留需要发送的显式变化、物品更新和扩展字段。过滤后若当前会话没有载荷，移除该会话条目，保留其他会话条目。出现警告时不执行最终差量过滤。

### 4.2 技能快照与按行增量

客户端识别到以下交易动作时可附加 `X-ModernTarkov-Skills-Version`。服务端要求模式 2 且批次至少包含一个匹配动作。

`TradingConfirm`、`RagFairBuyOffer`、`SellAllFromSavage`、`TraderRepair`、`Repair`、`QuestComplete`。

服务端将完整的 `Common` 和 `Mastering` 数组按此顺序组成对象，使用 SPT 的 `JsonUtil.Serialize(..., false)` 序列化，取 UTF-8 字节的 SHA-256。空缺数组按空数组处理。客户端按后端实例及当前档案对象缓存快照，回传服务端给出的版本。

| 字段 | 类型与含义 |
|---|---|
| `modernTarkovSkillsVersion` | 字符串，操作后完整技能表的摘要 |
| `modernTarkovSkillsBase` | 字符串，按行增量所需的操作前摘要 |
| `modernTarkovSkillsCommonIndices` | 整数数组，对应 `skills.Common` 各行在基线中的零基下标 |
| `modernTarkovSkillsMasteringIndices` | 整数数组，对应 `skills.Mastering` 各行在基线中的零基下标 |

1. 首次发送 `1`。当服务端提供技能快照且客户端没有匹配基线，或两组技能的 ID 序列任一发生变化时，发送完整 `skills` 和新版本，不带基线字段。
2. 仅当请求摘要等于操作前摘要且两组 ID 序列均保持一致，才可省略未变化行。整表未变时无需新增增量元数据。若有变化，服务端返回新版本、基线、两组下标及对应的新行。
3. 例如 `modernTarkovSkillsCommonIndices = [2, 5]` 表示以 `skills.Common[0]` 和 `skills.Common[1]` 覆盖缓存第 2、5 行。没有变化的另一组发送空下标数组及空行数组。
4. 客户端在副本上合并，校验基线、两组下标与行数、整数范围和每行 `Id`。基线不匹配或合并失败时清除技能快照，将本次 `skills` 置空。下次符合条件的交易重新请求基线。

### 4.3 任务交付进度

模式 2 下，含 `QuestHandover` 的请求可带 `X-ModernTarkov-Quest-Progress: 1`。服务端按条件 ID 查找计数器，要求计数器来源任务匹配，且数值为 0 到 2147483647 的整数。以下是单个会话变化记录的片段。

```json
{
  "modernTarkovQuestProgress": {
    "0123456789abcdef01234567": 3
  }
}
```

数值为交付后的累计进度。客户端按本次交付的条件 ID 取值，在更新对应本地计数器时使用一次。没有确认值时保留原有本地计算流程。

### 4.4 上架手续费

确认 `listing-fees=1` 后，客户端在原生或受支持的 FastSellInFlea 上架调用内捕获 `/client/ragfair/offerfees` 的报价，以首个物品 ID 对应的记录填充 `RagFairAddOffer` 命令中的 `modernTarkovListingFee`。字段包含 `version`、`id`、`tpl`、`count` 和 `fee`。同一笔上架只消费一次，离开调用即清除未使用的报价。未确认时仍发送原有手续费请求。

服务端校验版本、物品、模板、数量和金额，按服务端规则计算手续费。报价等于服务端计算值向上取整时采用报价，否则使用服务端结果。合并字段无效时走 SPT 服务端计算，未携带字段时保留原版缓存查询。手续费开关、支付及失败处理由 SPT 控制。

## 5. Bundle 清单校验

`/singleplayer/bundles` 仍提供 SPT 清单和依赖关系。该请求可能早于登录。登录头 `X-ModernTarkov-Bundle-List-V1` 用于比较两端索引，**不会取消清单下载、跳过逐项更新判定或阻止登录**。

### 5.1 三种客户端模式

| `[Bundles] SkipCachedBundleCrc` | 连接远程服务端时的行为 | 登录附加清单头 |
|---|---|---|
| `optimize`，新配置默认值 | 首次进入获取判定时启动并行扫描，最多 4 个工作线程。路径、非零大小、UTC 和清单 CRC 匹配时复用，否则重新校验 | 是 |
| `false` | 交由 SPT 原版判定 | 否 |
| `true` | 跳过非空缓存文件的 CRC 检查，可能漏掉同名更新或损坏 | 否 |

本地连接走 SPT 原版获取判定。远程连接缺失缓存时，独立的本地 Mod 恢复逻辑仍可在验证文件 CRC 与服务端清单相符后替代下载。服务端使用自身的并行 Bundle 加载流程，按路径、大小和 UTC 复用本地 CRC。内容改变但大小和修改时间均保留时，元数据检查可能漏检。

### 5.2 清单字节与交换

两端分别在 `SPT/user/cache/ModernTarkov/client/` 和 `SPT/user/cache/ModernTarkov/server/` 下维护索引。

1. `bundles.crc` 按 Bundle 的相对文件名排序。将反斜杠替换为 `/`，保留大小写，使用 `StringComparer.Ordinal`。依次拼接每项的 BinaryWriter 字符串和小端 UInt32 文件 CRC，无总条目数或文件头。
2. 对整个列表字节计算 CRC32，输出固定 8 位大写十六进制，保留前导零。只有这段摘要参与交换。
3. `bundles.meta` 保存本机路径、Int64 文件大小与 Int64 UTC ticks，行序对应清单。开头 32 字节为其余元数据字节的 SHA-256，接着 32 字节为清单的 SHA-256。完整性校验失败时放弃历史索引。路径、时间和元数据不上传。
4. 登录时客户端尚无完整摘要则发送 `pending`。服务端只在协议兼容、请求带该头且服务端摘要可用时回送自己的摘要。客户端两值齐备后记录比较结果。没有二次握手，摘要不一致也不触发整库重新下载。

**可复算示例**　只有一个文件 `a.bundle`，内容为无换行 ASCII 文本 `123456789`。文件 CRC32 为 `CBF43926`。清单字节为 `08 61 2E 62 75 6E 64 6C 65 26 39 F4 CB`，清单 CRC32 为 `1BB5BF91`。

## 6. 维护与回归

客户端 `[Network]` 中的布尔开关默认开启。将 `MarketEstimateCacheSeconds` 设为 0 可禁用单品估价缓存。Fika 开关位于 `[Compatibility]`，Bundle 配置位于 `[Bundles]`。

| 功能与配置 | 共享定义 | 客户端 | 服务端 |
|---|---|---|---|
| 功能表 | [NetworkFeatures](../ModernTarkov.Shared/NetworkFeatures.cs) | [Plugin](../ModernTarkov/Plugin.cs) | [Mod](../ModernTarkov.Server/Mod.cs) |
| `MarketCategoryDeltas` | [VersionProtocol](../ModernTarkov.Shared/VersionProtocol.cs) | [MarketCategories](../ModernTarkov/MarketCategories.cs) | [MarketCategories](../ModernTarkov.Server/MarketCategories.cs) |
| `CombinedListingFees` | [VersionProtocol](../ModernTarkov.Shared/VersionProtocol.cs) | [FleaFees](../ModernTarkov/FleaFees.cs) | [FleaFees](../ModernTarkov.Server/FleaFees.cs) |
| `MarketEstimateCacheSeconds` | 功能表 | [MarketPrices](../ModernTarkov/MarketPrices.cs) | 原版接口 |
| `EmergencyExtract` | [NetworkFeatures](../ModernTarkov.Shared/NetworkFeatures.cs) | [EmergencyExtract](../ModernTarkov/Compatibility/EmergencyExtract.cs) | [ExtractionRouter](../ModernTarkov.Server/ExtractionRouter.cs) |
| `AsyncFikaPresence` | 功能表 | [FikaPresence](../ModernTarkov/Compatibility/FikaPresence.cs) | Fika 接口 |
| 握手 | [VersionProtocol](../ModernTarkov.Shared/VersionProtocol.cs) | [ClientVersionPatch](../ModernTarkov/ClientVersionPatch.cs) | [ProtocolNegotiation](../ModernTarkov.Server/ProtocolNegotiation.cs) |
| `SharedTraderPrices` | [PriceProtocol](../ModernTarkov.Shared/PriceProtocol.cs) | [TraderPrices](../ModernTarkov/TraderPrices.cs) | [TraderPrices](../ModernTarkov.Server/TraderPrices.cs) |
| `ConditionalTraderAssortments` | [AssortProtocol](../ModernTarkov.Shared/AssortProtocol.cs) | [TraderAssortments](../ModernTarkov/TraderAssortments.cs) | [TraderAssortments](../ModernTarkov.Server/TraderAssortments.cs) |
| `ConditionalQuestLists` | [QuestListProtocol](../ModernTarkov.Shared/QuestListProtocol.cs) | [QuestLists](../ModernTarkov/QuestLists.cs) | [QuestLists](../ModernTarkov.Server/QuestLists.cs) |
| `ConditionalTraderDialogue` | [DialogueProtocol](../ModernTarkov.Shared/DialogueProtocol.cs) | [DialogueTemplates](../ModernTarkov/DialogueTemplates.cs) | [DialogueTemplates](../ModernTarkov.Server/DialogueTemplates.cs) |
| `LightweightMoveReceipts` | [TradeRepairProtocol](../ModernTarkov.Shared/TradeRepairProtocol.cs) | [回执](../ModernTarkov/MoveReceiptPatch.cs)、[技能](../ModernTarkov/TradeRepairSkills.cs)、[交付](../ModernTarkov/QuestHandoverProgress.cs) | [回执](../ModernTarkov.Server/MoveReceipts.cs)、[档案](../ModernTarkov.Server/ProfileSections.cs)、[技能](../ModernTarkov.Server/TradeRepairSkills.cs) |
| `SkipCachedBundleCrc` | [BundleIndex](../ModernTarkov.Shared/BundleIndex.cs) | [BundleCachePatch](../ModernTarkov/BundleCachePatch.cs) | [BundleCache](../ModernTarkov.Server/BundleCache.cs) |

发布号由 [Version.props](../ModernTarkov.Shared/Version.props) 统一维护。新增可选头时，应验证缺少该头的旧端仍能解析原版回包。若既有字段含义或增量合并规则发生不兼容变化且无法通过独立协商隔离，应提升协议兼容号。

修改协议时建议用以下场景验收。此清单列出预期行为，不代表历史版本组合均已实测。

- **协商**　覆盖双端兼容、仅客户端、仅服务端、版本不兼容，再验证登录失败、更换服务器和会话后不会沿用旧确认。
- **功能表**　覆盖空表、未知项、重复名称、缺失依赖、服务端部分模块未安装、客户端关闭功能、旧端缺少功能表，以及未协商时的原版上架与 Fika 请求。
- **条件读取**　分别验证首次、命中、内容变化和缺少本地基线。单独改变补货时间应保留货单命中并刷新时间。
- **物品回执**　对照原版确认空移动、含警告批次、技能基线失效、下标越界、任务部分交付及多次交付的最终档案状态。
- **Bundle**　覆盖清单未就绪、同名更新、空文件、索引损坏及仅依赖关系变化，分别检查三个模式的请求头与实际加载结果。
