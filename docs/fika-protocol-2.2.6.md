# Fika 2.2.6 联机网络协议

本文描述 [project-fika/Fika-Plugin v2.2.6](https://github.com/project-fika/Fika-Plugin/tree/02c0de7ad77c1a46436f4189e7e369dc88312fdd) 的客户端和战局主机实现。固定提交为 `02c0de7ad77c1a46436f4189e7e369dc88312fdd`。本机对照环境为 EFT `0.16.9.0.40087`、Fika.Core `2.2.6.0`，插件声明版本 `2.2.6`。本文是源码推导的维护参考，未做实机抓包验证，其他版本应重新核对。

[消息、短码、子包枚举及 HTTP 索引](fika-packet-index-2.2.6.md) · [ModernTarkov 自有 HTTP 协议](protocol-1.0.md)

## 1. 先区分三种连接

|参与方|传输|职责|
|---|---|---|
|游戏插件 ↔ SPT 上的 Fika 后端|HTTP(S)，应用层 UTF-8 JSON|查询房间、创建和加入、获取主机地址、更新战局状态、离开|
|通知管理器 ↔ 后端|WebSocket，`/fika/notification/`|接收后端通知，有独立的重连流程|
|远程玩家 C ↔ 战局主机 H|UDP 上的内置 LiteNetLib|连接、加载、角色和世界同步、战局事件、语音、断线重连|

普通房主和 Headless 都可以运行 `FikaServer`。下文的 H 指该组件，C 指 `FikaClient`。后端的 HTTP 请求成功只表明相应调用已返回。要确认玩家是否在场，还要检查 H 的连接、角色集合及同步状态。

|标识|来源和用途|
|---|---|
|`serverId`、`raidCode`|后端房间标识与可显示的战局代码|
|`serverGuid`|主机探测时用于匹配目标战局|
|`peer.Id`、端口|LiteNetLib 当前连接的标识和传输端点，重连时可能变化|
|`ProfileId`|档案标识，用于网络编号缓存、查找重连角色|
|`NetId`|战局内实体编号。一般消息使用 i32，玩家快照使用 u16|
|`peer.Tag`|加载档案时写入的主档昵称，供通知显示|

源码见 [HTTP 封装](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Http/FikaRequestHandler.cs)、[通知管理器](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Websocket/FikaNotificationManager.cs)、[主机回调](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/FikaServer.Callbacks.cs)。

## 2. 从房间到战局

### 2.1 后端接口

`FikaRequestHandler` 在调用 HTTP 库前使用 Json.NET 序列化和 UTF-8 编码，解析模型时反向处理。下表表示业务依赖，实际 UI 操作会决定调用顺序。HTTP 库内部的压缩和后端持久化逻辑不在此表内。

|操作|方法与路径|重点数据|
|---|---|---|
|获取配置与版本|GET `/fika/client/config`、`/fika/client/check/version`、`/fika/natpunchserver/config`|客户端配置、后端版本、穿透服务设置|
|创建房间|PUT `/fika/raid/create`|`CreateMatch` 包含 raidCode、serverId、serverGuid、settings、gameVersion、crc32、side 等|
|登记主机|PUT `/fika/update/sethost`|`SetHostRequest`|
|查询房间|POST `/fika/location/raids`|`RaidSettings` → `LobbyEntry[]`|
|请求加入|POST `/fika/raid/join`|`serverId`、`profileId` → `CreateMatch`|
|获取主机|POST `/fika/raid/gethost`|返回 ips、serverGuid、port、natPunch、useFikaNatPunchServer、isHeadless|
|更新状态|PUT `/fika/update/setstatus`、`/fika/update/playerspawn`、`/fika/update/playerdied`|房间状态及玩家生命周期事件|
|离开|PUT `/fika/raid/leave`|`PlayerLeftRequest`|

[JoinMatch](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Main/Utils/FikaBackendUtils.cs#L142) 对加入回包依次比较 `GameVersion` 与本地 `EFTVersionMajor`、`Crc32` 与本地 `FikaPlugin.Crc32`，通过后保存 RaidCode。这里的兼容判断独立于 ModernTarkov 的版本协商，也不同于下文消息分派使用的 CRC-16。

### 2.2 探测和连接

[探测端](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/FikaPingingClient.cs#L220) 和 [主机未连接消息回调](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/FikaServer.cs#L786) 使用 LiteNetLib 的未连接消息，不套用第 3 节的已连接消息头。

- 普通探测写入 `str ServerGuid.ToString()` 和 `bool reconnect`。主机匹配后回复 `fika.hello`。已开局且请求者按首次加入探测时回复 `fika.inprogress`。目标不符时回复 `fika.reject`。
- 局域网广播发现有独立分支，主机回复整数 1。
- [客户端连接](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/FikaClient.cs#L185) 按首次加入或重连选择连接标记。[主机接入](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/FikaServer.cs#L831) 在开局前匹配 `fika.core`，战局已开始时只接受 `fika.reconnect`，其他请求收到 `Raid already started`。开局判据是存在本地战局且 `RaidStarted` 为真。

### 2.3 已连接后的典型时序

```mermaid
sequenceDiagram
    participant C as 远程玩家
    participant H as 战局主机
    participant O as 其他已连接玩家
    Note over C,H: 双方各自处理 OnPeerConnected
    H->>C: 加载名单及已有进度
    C->>H: NetworkSettingsPacket 请求
    C->>H: LoadingProfilePacket 单人档案
    H->>C: NetworkSettingsPacket 参数
    H->>C: LoadingProfilePacket 当前队伍
    H->>O: 当前队伍及上线通知
    C->>H: LoadingScreenPlayersPacket
    H->>O: 转发加载名单
    Note over C,H: 角色和环境加载，多次交换 InformationPacket
    C->>H: ReadyPlayers 增量
    H->>C: ReadyPlayers 总数及主机状态
    C->>H: RemoteNetId
    H->>C: HostReady 及时间参数
    Note over C,H: 进入持续快照和事件同步
```

不同可靠性通道之间没有这张图所示的全局顺序保证。C 在 [OnPeerConnected](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/FikaClient.cs#L447) 取不到本地简化档案时会记录错误并提前返回。拿到档案后连续发出设置请求和加载档案，无需等待第一条回复。

## 3. UDP 应用层封装

以下偏移从 LiteNetLib 交给 `OnNetworkReceive` 的数据起算。IP、UDP、LiteNetLib 传输头、分片和确认帧另计。双端配置 `ChannelsCount = 2`，连接超时为配置的秒数乘 1000。通道数、交付模式和消息类型是三个独立概念。

```text
C → H    broadcast:u8 | kind:u8 | payload
H → C                   kind:u8 | payload
```

H 读到 `broadcast = 1` 时把余下内容按原交付模式发送给除来源外的其他连接，再在本地分派。`GetRemainingBytesSpan()` 默认不推进读指针。下行包从 kind 开始。这里的转发与局域网广播发现属于不同流程。

|kind|名称|payload|典型交付|
|---:|---|---|---|
|0|Serializable|一个或多个 `shortHash:u16 + body`|由发送点选择|
|1|PlayerState|`remoteTime:f64` 后接紧密排列的快照|Unreliable|
|2|BTR|原生 `BTRDataPacketStruct`，H 发往 C|Unreliable|
|3|VOIP|语音模块的原始字节|由语音调用点传入，C 上行的 broadcast 为 0|

- `ReliableOrdered` 用于设置请求和响应、加载档案、重连请求和恢复数据等。
- `ReliableUnordered` 用于连接时推送已有加载名单与进度等。
- `Unreliable` 用于高频状态。发送频率由主机配置和协商返回值决定，不能将某一局的 20 写死为协议常量。

源码见 [类型枚举](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/NetworkUtils.cs#L164)、[H 接收](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/FikaServer.cs#L916)、[C 接收](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/FikaClient.cs#L482)、[H 发送](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/FikaServer.cs#L600)、[C 发送](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/FikaClient.cs#L352)。

### 3.1 数据类型与长度

在本机 Windows x64 环境，原生数值按小端解释。`u8/u16` 为无符号数，`i32/i64` 为有符号数，`f32/f64` 为 IEEE 浮点数。`PutUnmanaged` 写入内存布局，移植时要复核结构体对齐和枚举底层类型。

|记号|编码|
|---|---|
|bool|1 字节。写 0 或 1，读取时仅 1 为真|
|str|空串或 null 写 `u16 0`。非空写 `u16(UTF-8 字节数 + 1)` 后紧跟实际字节，不追加终止符。例 `A` 为 `02 00 41`|
|enum|按声明的底层类型写入。`EPacketType` 是 u8，`EReconnectDataType` 是 i32|
|PutByteArray|`i32 字节数 + 原始字节`。此规则仅适用于 Fika 同名扩展方法|
|CompressAndPutByteArray|先写 i32 原始长度，为 0 时结束。其余写 `PutByteArray(LZ4 压缩块)`，解压后校验长度|
|PutProfile|EFT 档案描述符经 EFT Writer 序列化，再用 CompressAndPutByteArray|
|PutDateTime|`DateTime.ToOADate()` 的 f64|
|PutGameDateTime|两项 `DateTime.ToBinary()` 的 i64，再写 TimeFactor、TimeFactorMod 两个 f32|

源码见 [Writer](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/LiteNetLib/Utils/NetDataWriter.cs#L618)、[Reader](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/LiteNetLib/Utils/NetDataReader.cs#L501)、[Fika 扩展](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/FikaSerializationExtensions.cs)、[压缩](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/NetworkUtils.cs#L24)。

### 3.2 Serializable 的类型短码

[NetPacketProcessor](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/LiteNetLib/Utils/NetPacketProcessor.cs#L27) 对 `typeof(T).ToString()` 的每个字符计算 16 位短码。初值 `0xFFFF`，每个字符左移 8 位后与当前值异或，再按最高位执行 8 轮左移及多项式 `0x1021` 运算，每轮保留低 16 位。表中类型名均为 ASCII，可按 CRC-16/CCITT-FALSE 复算。短码的输入是完整类型名，不含包体。

`ReadAllPackets` 连续读取 u16 短码并调用对应反序列化器，直到剩余数据耗尽。单条消息没有通用 body 长度。短码未知时 `GetCallbackFromData` 抛出 `ParseException`。同名类型修改字段顺序也可能保持相同短码，因此要核对两端的 Serialize 和 Deserialize。

**离线校验样例**　假定 H 返回 SendRate 20、NetId 4、AllowVOIP false，单条设置回复的应用层长度为 13 字节。

```text
00 | F6 CA | 00 | 14 00 00 00 | 04 00 00 00 | 00
类   短码    响应   SendRate       NetId          AllowVOIP
```

这是按源码构造的字段示例，未取自抓包。

## 4. 设置、加载与开局

以下字段顺序以写入函数为准，省略第 3 节的公共头与短码。`[]` 表示条件段，`× N` 表示重复。

### 4.1 网络参数与队伍

|消息|方向与字段顺序|
|---|---|
|NetworkSettingsPacket · 0xCAF6|C → H 写 `true, ProfileId:str`。H → C 写 `false, SendRate:i32, NetId:i32, AllowVOIP:bool`|
|LoadingProfilePacket|`count:i32, (Profile, isLeader:bool) × count`。C 初次上传单人简化档案，H 发回当前集合|
|LoadingScreenPlayersPacket|`n:u16, NetId:i32 × n, m:u16, nickname:str × m`。两个数组各自带长度|
|LoadingScreenPacket|`NetId:i32, Progress:f32`|

H 的 [参数处理](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/FikaServer.Callbacks.cs#L121) 按 ProfileId 查 `_cachedConnections`，未命中时分配新的 NetId。C 收到参数后更新发送频率、编号和语音开关，并向 H 发送带转发标志的加载名单。

[加载档案处理](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/FikaServer.Callbacks.cs#L198) 先取收到的第一项，按 ProfileId 合并到 `_visualProfiles`，然后把消息的 Profiles 替换为整个队伍并广播。需要关联连接和单个档案时，应区分处理前后的消息对象。加载页面出现昵称只表明 UI 数据可用。

### 4.2 InformationPacket · 0xF54C

[双端读写定义](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Backend/InformationPacket.cs) 中，`HostReceivedLocation` 在线路上先于 `HostLoaded`。HostReady 为假时 body 长 17 字节，为真时长 57 字节。

|偏移|字段|宽度与解释|
|---:|---|---|
|0|RaidStarted|bool，主机启动标志|
|1|RequestStart|bool，向主机请求开始|
|2|ReadyPlayers|i32，C 上报增量，H 返回累计值|
|6|AmountOfPeers|i32，H 的信息回调取当前连接数加一，C 仅在正数时更新人数|
|10|HostReady|bool，决定下一段是否存在|
|11，仅为真|GameTime、SessionTime、GameDateTime|8 + 8 + 24 字节，依次为 OLE 日期、TimeSpan.Ticks、游戏日期及倍率|
|11 或 51|HostReceivedLocation|bool，来自 LocationReceived|
|12 或 52|HostLoaded|bool，来自 RaidInitialized|
|13 或 53|RemoteNetId|i32，用于把连接映射到已存在的玩家|

[客户端等待逻辑](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Main/GameMode/ClientGameController.cs#L88) 先等 `AmountOfHumans` 达到目标，再上报 `ReadyPlayers = 1`，等累计数达到目标后发送 `RemoteNetId`。[主机信息回调](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/FikaServer.Callbacks.cs#L601) 累加 ReadyPlayers，在 RemoteNetId 非零且 Players 能查到实体时才设置 `peer.Player`。因此启动早期可能只有加载档案，还没有 peer.Player。

[主机等待逻辑](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Main/GameMode/HostGameController.cs#L475) 进入方法时把 PlayerAmount 复制为本次等待目标。人数不超过一时主机增加就绪数后直接返回。多人时先等角色数，再等就绪数。Headless 在角色数阶段减去无头实例，在就绪数阶段加回。两个等待循环约每 100 ms 检查一次。等待期间连接人数变化和局部等待目标可能不同，排查卡加载时应同时记录两者。

[主机初始化](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Main/GameMode/HostGameController.cs#L164) 设置 HostReady。`RaidStarted`、`HostLoaded`、`HostReady` 和某个玩家是否仍在线分别表达不同状态。主机回调先构造响应对象，再处理 RequestStart，因此判断开始状态时要结合后续更新。

## 5. 持续同步

### 5.1 玩家快照

[PlayerStateData](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Player/PlayerStateData.cs#L38) 采用顺序布局、Pack = 1。对照本机 DLL 的实例字段和游戏 `EPlayerState` 的 byte 底层类型，推导每份快照为 **40 字节**。静态字段 PacketSize 不进入数据。以下偏移相对快照起点。

|偏移|类型|字段和量化范围|
|---:|---|---|
|0–11|3 × f32|Position 的 x、y、z|
|12–15|f32|角色旋转 yaw|
|16–17|u16|倾斜量，−5 至 5|
|18–25|4 × u16|移动速度、冲刺速度、姿态等级、重叠量，各 0 至 1|
|26–28|3 × u8|头部 yaw −50 至 20、头部 pitch −40 至 40、角色 pitch −90 至 90|
|29–30|2 × u8|移动方向 x、y，各 −1 至 1|
|31–32|u16|NetId|
|33–34|2 × u8|Step、BlindFire，整数 −1、0、1 映射为 0、127、255|
|35|u8|EPlayerState|
|36|u8|状态位，从 bit 0 到 6 依次为卧姿、冲刺、禁用左侧姿态、接地、体力耗尽、氧气耗尽、手部耐力耗尽|
|37–39|3 × u8|速度 x、y、z，各 −25 至 25|

浮点量化先限制范围，再按 `RoundToInt((x − min) / (max − min) × M)` 取整，M 为 255 或 65535。反算近似值为 `min + q / M × (max − min)`。整数状态使用截断，不能混用浮点取整规则。

C 上行写 `1, 1, NetworkTime:f64, snapshot`，总长 50 字节。H 读取一份快照。C 下行读取一个时间戳，然后将余下字节按结构体数组解释，总长 `9 + 40 × N`，没有单独的 N。单份下行为 49 字节。读取端用 NetId 查找角色，把远端时间、本地接收时间和快照一起交给 Snapshotter。诊断解码时可用余长是否为 40 的倍数检查版本与起始偏移。

### 5.2 请求和事件

- [RequestPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/World/RequestPacket.cs) 写 `Type:u8, hasSubPacket:bool, [子包]`。类型 0 至 4 依次是 SpawnPoint、Weather、Exfiltration、TraderServices、CharacterSync。前三类可在无子包时生成默认请求，后两类需要内容。
- `GenericPacket`、`CommonPlayerPacket` 和 `WeaponPacket` 分别使用独立的子包枚举，公共顺序为 `NetId:i32, Type:u8, [对应子包]`。例如 Generic 的 ClientDisconnected 与 ClientExtract 是不同事件。枚举值只在所属父包内有意义。
- `WorldPacket` 走 RegisterReusable，以上三种事件包走 RegisterNetReusable。复用对象的字段会在后续消息中变化，诊断时应当场记录值。各子包编号和顶层读写定义见[索引](fika-packet-index-2.2.6.md)。

## 6. 断线与两阶段重连

### 6.1 失去连接

[H 的 OnPeerDisconnected](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/FikaServer.cs#L850) 在有昵称时显示并发送 ClientDisconnected，减少 PlayerAmount，发出 UpdateBackendData，最后一个连接断开时记录时间。Headless 还有单独的停止逻辑。[ClientDisconnected.Execute](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Generic/SubPackets/ClientDisconnected.cs#L26) 处理界面通知。不能用这条通知推断角色已经撤离、死亡或从世界中移除。

### 6.2 ReconnectPacket · 0x58A5

[序列化定义](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/World/ReconnectPacket.cs) 的公共前缀为 `IsRequest:bool, InitialRequest:bool, ProfileId:str`。仅当 IsRequest 为假时继续写 `Type:i32` 和相应内容。响应写出的 ProfileId 可能为空，不能依赖其回显。

|Type|内容|说明|
|---:|---|---|
|0 Throwable|PutThrowableData|场景中需要恢复的烟雾数据|
|1 Interactives|PutInteractivesStates|有变化的交互物状态|
|2 LampControllers|PutLampStates|灯光状态|
|3 Windows|PutWindowBreakerStates|可同步的损坏窗户|
|4 OwnCharacter|PutProfile、PutByteArray、原生 Vector3|中间项为健康档案 JSON 经 SimpleZlib 等级 4 压缩，与档案的 LZ4 编码不同|
|5 Finished|无后续字段|客户端收到后设置 ReconnectDone|

1. **取回本人。** C 发送 `true, true, ProfileId`。H 遍历 HumanPlayers，寻找档案匹配的 ObservedPlayer，向该连接发送 OwnCharacter。C 恢复 Profile、Health 和位置，每 250 ms 检查档案是否就绪，再加载资源。找不到对应实体时，这段处理没有构造替代档案。
2. **恢复世界。** C 发送 `true, false, ProfileId`。H 按需发送类型 0 至 3，跳过空集合。其他角色经 Generic 的 SendCharacter 分发，还涉及场景控制器及 StashesPacket。最后发送 Finished。C 每 1000 ms 检查 ReconnectDone。两处间隔都是本地等待检查周期。
3. **解释完成状态。** H 收到第二次请求、H 发出 Finished、C 收到 Finished 是三个不同观测点。第二次请求只能证明已进入世界同步阶段。

源码见 [C 发起](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Main/GameMode/CoopGame.cs#L400)、[H 恢复](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/FikaServer.Callbacks.cs#L314)、[C 应用](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/FikaClient.Callbacks.cs#L563)。

## 7. 用日志定位启动断线

|观测点|能确认的事实|后续应核对|
|---|---|---|
|Connection established|H 已接受连接|设置与档案是否到达、分配了哪个 NetId|
|Peer disconnected，Timeout|该连接已超时|是否有新连接接管同一 ProfileId|
|Raid has been started|主机进入开局流程|就绪总数、角色集合、HostReady|
|AddClientToBotEnemies|已进入注册协程|是否通过等待条件并实际调用 AddActivePLayer|
|All players are loaded|主机的整体等待流程已经继续|具体玩家是否在线、是否仍有快照|
|重连卡在本人档案或世界加载|只能定位当前等待阶段|分别检查 OwnCharacter 或 Finished 的收发|

[CoopHandler.AddClientToBotEnemies](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Main/Components/CoopHandler.cs#L513) 在第一行日志之后才等待游戏运行或 AI 控制器启用，再等 BotSpawner 可用，最后才调用 AddActivePLayer。因此，先超时、后出现协程日志这一顺序能说明启动流程仍在处理角色，单凭它无法确认 AI 注册已完成，更无法证明生命值异常。

**本仓库的兼容补丁**　[40087.1.12](release-40087.1.12.md) 在主机收到角色的第一份状态快照后确认部署。加载档案只关联连接，重新连接后也需要新连接实际发送状态才计入主机退出检查。主机对未部署对象的暂停不会自动传播给其他客户端。补丁保留 Fika 的消息格式，等待及超时处理属于本地行为。

### 7.1 ModernTarkov 40087.1.13 重连入口

1.14 起，准备阶段的成员名单还须匹配本地记录才显示菜单入口。手动恢复复查后使用 Fika 对应房间的加入按钮。下述预览和进度移除仅在主机尚未启动战局时执行。

主机收到已部署存活队员换连接后的首个位置快照时，先调用该角色的 PlayerSnapshotter.Clear，再交给 AddSnapshot。发送时间取自客户端 Unity 进程，重启后可能比缓存中的最后时间小。仅切换连接时清空插值历史，同一连接的短暂中断保留原缓冲和乱序过滤。

Fika 在房主初始化网络后把房间标为 COMPLETE，此时可普通加入。点击开始后切换为 IN_GAME，原成员改走重连。LOADING 期间保留缓存。开局后若本人完整角色数据尚未送达，双方经 SPT 协商确认首次部署后才补传角色，仍保留第二阶段 Reconnect 世界同步。

加载阶段，房主按连接与档案绑定关系从预览名单和进度表移除离线玩家，保留 NetId 和房间资格。已协商的房主在名单变化时用 ReliableOrdered 发出原生 LoadingProfilePacket 和完整 LoadingScreenPlayersPacket。客户端收到含房主编号 1 的有序全表后移除缺席项，忽略随后到达的无序旧名单；队员的一人增量不用于判断其他玩家离线。未更新的客户端可能仍保留旧进度条。每条连接最多增加一次就绪计数，断开时撤销该连接的贡献。

[菜单恢复实现](../ModernTarkov/Compatibility/FikaReconnect.cs) 将网络超时后的自动尝试和主菜单的“重新连接”接到同一条原生匹配路径。重启后用当前档案查找可恢复的战局，菜单不附加地图或状态说明。主机、死亡玩家、已结束的战局及其他档案均不应看到入口。缓存用途与开关见 [协议维护说明](protocol-1.0.md#39-fika-战局恢复)。

联机回归时应分别覆盖加载中断、部署后掉线、重试时按 Esc、重启后手动恢复、房主换局、掉线后死亡、已撤离和普通匹配。核对主机是否只保留一个角色、恢复位置和装备是否一致，以及菜单关闭后是否仍有旧任务发起加入。客户端本地测试可在双端构建后从仓库根目录运行 `dotnet run --file tests/FikaReconnect.cs`，测试仅读取程序集，不启动游戏。

### 7.2 40087.1.14 局内快速恢复

本节描述 ModernTarkov 的可选扩展。启用条件见[双端协商](protocol-1.0.md#310-fika-局内快速恢复)。只在双方完成协商的同一条 LiteNetLib 连接上使用。应用层保留原场景、远程角色、可靠消息队列、Fika 快照和正常的角色同步。丢失的非可靠快照由后续更新覆盖，不逐份重放。

扩展帧为通道 0 的 ReliableOrdered 独立消息，长度 24 字节。接收钩子在 Fika 读取普通消息头之前识别。双方均从偏移 0 开始，无 Broadcast 前缀，不向队友转发。

|偏移|内容|
|---:|---|
|0–3|固定字节 F4 4D 54 01|
|4|1 心跳、2 心跳回复、3 恢复核对、4 一致、5 需继续同步、6 原角色已不可恢复|
|5–7|保留为 0|
|8–11|i32 递增序号，主机回复沿用请求序号|
|12–15|i32 当前角色 NetId|
|16–23|u64 状态摘要，心跳和无有效摘要时为 0|

客户端每秒发出一次心跳。默认 3 秒没有往返确认后，暂停本地角色输入与新物品操作，从进入恢复状态开始计时。第 0 至 55 秒每 5 秒核对一次，第 60 至 170 秒每 10 秒核对一次，共 24 次。最后一次等待 10 秒，第 180 秒到期。卡帧时跳过错过的重试，避免集中补发。主机对已协商的连接保留至少 195 秒传输超时，客户端保留至少 180 秒加告警延迟和 3 秒余量。正常退出、转场和其他连接不延长。

恢复消息和既有的可靠有序消息共用队列。核对数据包括存活实体编号、本人的档案 ID、随身物品 ID、模板、数量、父物品与容器、七个部位取整生命值。等待物品回调、排队中的物品操作或角色创建未完成时不恢复控制。状态有差异时房主触发 Fika 的角色名单同步，最多每 5 秒一次。客户端仅接受本次请求的回复，重新核对本地状态后才恢复操作。该摘要用于发现差异，不能证明地图上的全部物品、耐久、效果和每个交互对象完全一致。

Esc 或次数耗尽会断开本地连接并回到主菜单。房主关闭、角色失效时停止重试。原传输已被销毁、场景已释放或客户端重启，仍需通过完整恢复流程取得角色与世界状态。局内恢复没有延长参战资格、回滚装备或重建死亡角色的权限。

## 8. 版本复核与边界

- 升级时先对比两端 RegisterPacketsAndTypes、类型全名、枚举值、Serialize 与 Deserialize，再检查原生结构体大小。不同主机和客户端注册集合应分别核对。
- 短码可用完整 ASCII 类型名的 CRC-16 复算。例如 `Fika.Core.Networking.Packets.Backend.NetworkSettingsPacket` 得到 `0xCAF6`。长度校验应同时覆盖 HostReady 两个分支和上下行两个方向。
- 本文覆盖插件可见的应用层格式与关键流程。索引指向其余消息的实现，未逐字段展开所有 EFT 描述符、语音编解码、LiteNetLib 内部传输及第三方 Mod 扩展。后端路由以插件调用为依据，未审计独立后端实现。
