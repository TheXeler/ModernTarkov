# Fika 2.2.6 消息索引

[返回协议正文](fika-protocol-2.2.6.md) · [固定提交](https://github.com/project-fika/Fika-Plugin/tree/02c0de7ad77c1a46436f4189e7e369dc88312fdd)

## 顶层 Serializable 消息

按 [主机](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/FikaServer.cs#L419) 和 [客户端](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/FikaClient.cs#L238) 的 RegisterPacketsAndTypes 汇总。勾选表示该端注册了接收函数，实际发送方向、转发与可靠性取决于调用点。点击类型查看条件字段和序列化分支。短码为数值，在线路上低字节在前。

|短码|类型与源码|主机接收|客户端接收|注册方法|
|---|---|:---:|:---:|---|
|0xDA15|[BTRInteractionPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/World/BTRInteractionPacket.cs)|✓|✓|RegisterPacket|
|0xD133|[BotStatePacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Communication/BotStatePacket.cs)|✓|✓|RegisterPacket|
|0x1FA7|[BufferZonePacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/World/BufferZonePacket.cs)|—|✓|RegisterPacket|
|0x5D32|[CommonPlayerPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Player/Common/CommonPlayerPacket.cs)|✓|✓|RegisterNetReusable|
|0x7A74|[EventControllerEventPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Communication/EventControllerEventPacket.cs)|—|✓|RegisterPacket|
|0x7DD6|[EventControllerInteractPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Communication/EventControllerInteractPacket.cs)|✓|✓|RegisterPacket|
|0x74DB|[FlareSuccessPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Communication/FlareSuccessPacket.cs)|—|✓|RegisterPacket|
|0xD26F|[GenericPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Generic/GenericPacket.cs)|✓|✓|RegisterNetReusable|
|0x6442|[HalloweenEventPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/World/HalloweenEventPacket.cs)|—|✓|RegisterPacket|
|0x5ADE|[InRaidQuestPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Backend/InraidQuestPacket.cs)|✓|✓|RegisterPacket|
|0xF54C|[InformationPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Backend/InformationPacket.cs)|✓|✓|RegisterPacket|
|0x7849|[InteractableInitPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/World/InteractableInitPacket.cs)|✓|✓|RegisterPacket|
|0x0D82|[LoadingProfilePacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Backend/LoadingProfilePacket.cs)|✓|✓|RegisterPacket|
|0xDD87|[LoadingScreenPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Backend/LoadingScreenPacket.cs)|✓|✓|RegisterPacket|
|0x34CA|[LoadingScreenPlayersPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Backend/LoadingScreenPlayersPacket.cs)|✓|✓|RegisterPacket|
|0x6A4C|[MessagePacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Communication/MessagePacket.cs)|—|✓|RegisterPacket|
|0xCAF6|[NetworkSettingsPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Backend/NetworkSettingsPacket.cs)|✓|✓|RegisterPacket|
|0xFDBA|[QuestConditionPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Communication/QuestConditionPacket.cs)|✓|✓|RegisterPacket|
|0x8F74|[QuestDropItemPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Communication/QuestDropItemPacket.cs)|✓|✓|RegisterPacket|
|0xDD27|[QuestItemPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Communication/QuestItemPacket.cs)|✓|✓|RegisterPacket|
|0x58A5|[ReconnectPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/World/ReconnectPacket.cs)|✓|✓|RegisterPacket|
|0x87B5|[RequestPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/World/RequestPacket.cs)|✓|✓|RegisterPacket|
|0x2531|[ResyncInventoryIdPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Communication/ResyncInventoryIdPacket.cs)|✓|✓|RegisterPacket|
|0x25AD|[SideEffectPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Player/SideEffectPacket.cs)|✓|✓|RegisterPacket|
|0xB309|[SpawnSyncObjectPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/World/SpawnSyncObjectPacket.cs)|—|✓|RegisterPacket|
|0xEC70|[StashesPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Backend/StashesPacket.cs)|—|✓|RegisterPacket|
|0xACB0|[StatisticsPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Backend/StatisticsPacket.cs)|—|✓|RegisterPacket|
|0xDB7E|[SyncEventPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Communication/SyncEventPacket.cs)|—|✓|RegisterPacket|
|0xCE2B|[SyncTransitControllersPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/World/SyncTransitControllersPacket.cs)|✓|✓|RegisterPacket|
|0x8570|[SyncTrapsPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/World/SyncTrapsPacket.cs)|—|✓|RegisterPacket|
|0x7863|[TextMessagePacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Communication/TextMessagePacket.cs)|✓|✓|RegisterPacket|
|0x741E|[TransitEventPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Communication/TransitEventPacket.cs)|—|✓|RegisterPacket|
|0x8236|[TransitInteractPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Communication/TransitInteractPacket.cs)|✓|—|RegisterPacket|
|0x8A53|[WeaponPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/FirearmController/WeaponPacket.cs)|✓|✓|RegisterNetReusable|
|0x3D9F|[WorldLootPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/World/WorldLootPacket.cs)|✓|✓|RegisterPacket|
|0x1E00|[WorldPacket](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/World/WorldPacket.cs)|✓|✓|RegisterReusable|

共 36 个不同顶层类型，主机注册 25 个，客户端注册 35 个。对表内类型按完整类型名重新计算短码，未发现重复。扩展 Mod 的动态注册与其他 EPacketType 不计入此表。

## 子包枚举

每组独立编号，按源码枚举声明顺序列出。实际内容由对应子包序列化器决定。

### [ERequestSubPacketType](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/ERequestSubPacketType.cs)

|值|名称|值|名称|
|---:|---|---:|---|
|0|SpawnPoint|1|Weather|
|2|Exfiltration|3|TraderServices|
|4|CharacterSync|| |

### [EFirearmSubPacketType](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/FirearmController/EFirearmSubPacketType.cs)

|值|名称|值|名称|
|---:|---|---:|---|
|0|ShotInfo|1|ChangeFireMode|
|2|ToggleAim|3|ExamineWeapon|
|4|CheckAmmo|5|CheckChamber|
|6|CheckFireMode|7|ToggleLightStates|
|8|ToggleScopeStates|9|ToggleLauncher|
|10|ToggleInventory|11|Loot|
|12|ReloadMag|13|QuickReloadMag|
|14|ReloadWithAmmo|15|CylinderMag|
|16|ReloadLauncher|17|ReloadBarrels|
|18|Grenade|19|CancelGrenade|
|20|CompassChange|21|Knife|
|22|FlareShot|23|RocketShot|
|24|ReloadBoltAction|25|RollCylinder|
|26|UnderbarrelSightingRangeUp|27|UnderbarrelSightingRangeDown|
|28|ToggleBipod|29|LeftStanceChange|

### [EGenericSubPacketType](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Generic/EGenericSubPacketType.cs)

|值|名称|值|名称|
|---:|---|---:|---|
|0|ClientExtract|1|ClientConnected|
|2|ClientDisconnected|3|ExfilCountdown|
|4|ClearEffects|5|UpdateBackendData|
|6|SecretExfilFound|7|BorderZone|
|8|Mine|9|DisarmTripwire|
|10|MuffledState|11|SpawnBTR|
|12|CharacterSync|13|InventoryOperation|
|14|OperationCallback|15|Ping|
|16|SendCharacter|17|SyncableItem|
|18|SpawnAI|| |

### [ECommonSubPacketType](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Packets/Player/Common/ECommonSubPacketType.cs)

|值|名称|值|名称|
|---:|---|---:|---|
|0|Phrase|1|WorldInteraction|
|2|ContainerInteraction|3|Proceed|
|4|HeadLights|5|InventoryChanged|
|6|Drop|7|Stationary|
|8|Vault|9|Interaction|
|10|Mounting|11|Damage|
|12|ArmorDamage|13|HealthSync|
|14|UsableItem|| |

## HTTP 调用索引

按 [FikaRequestHandler](https://github.com/project-fika/Fika-Plugin/blob/02c0de7ad77c1a46436f4189e7e369dc88312fdd/Fika.Core/Networking/Http/FikaRequestHandler.cs) 封装方法列出。类型名采用 C# 写法，Task 表示异步完成，void 或无泛型 Task 表示调用方未解析响应模型。这里只列插件此处直接封装的路由。

|方法|路径|参数|返回类型|
|---|---|---|---|
|GET|`/fika/client/config`|`—`|`ClientConfigModel`|
|GET|`/fika/natpunchserver/config`|`—`|`NatPunchServerConfigModel`|
|GET|`/fika/headless/restartafterraidamount`|`—`|`RestartAfterRaidAmountModel`|
|PUT|`/fika/update/ping`|`PingRequest data`|`Task`|
|PUT|`/fika/update/setstatus`|`SetStatusModel data`|`Task`|
|PUT|`/fika/update/playerspawn`|`PlayerSpawnRequest data`|`Task`|
|PUT|`/fika/update/sethost`|`SetHostRequest data`|`void`|
|PUT|`/fika/raid/leave`|`PlayerLeftRequest data`|`void`|
|POST|`/fika/raid/join`|`MatchJoinRequest data`|`CreateMatch`|
|PUT|`/fika/update/addplayer`|`AddPlayerRequest data`|`void`|
|PUT|`/fika/raid/create`|`CreateMatch data`|`Task`|
|POST|`/fika/raid/gethost`|`GetHostRequest data`|`GetHostResponse`|
|POST|`/fika/location/raids`|`RaidSettings data`|`LobbyEntry[]`|
|POST|`/fika/senditem/availablereceivers`|`AvailableReceiversRequest data`|`Dictionary<string, string>`|
|POST|`/fika/raid/getsettings`|`RaidSettingsRequest data`|`Task<RaidSettingsResponse>`|
|GET|`/fika/profile/download`|`—`|`Task<DownloadProfileResponse>`|
|POST|`/fika/raid/headless/start`|`StartHeadlessRequest request`|`Task<StartHeadlessResponse>`|
|GET|`/fika/headless/available`|`—`|`AvailableHeadlessClientsRequest[]`|
|PUT|`/fika/raid/registerPlayer`|`RegisterPlayerRequest request`|`Task`|
|PUT|`/fika/update/playerdied`|`AddPlayerRequest request`|`Task`|
|GET|`/fika/client/check/version`|`—`|`CheckVersionResponse`|
|GET|`/fika/presence/get`|`—`|`FikaPlayerPresence[]`|
|PUT|`/fika/presence/set`|`FikaSetPresence data`|`void`|
|POST|`/fika/presence/setget`|`FikaSetPresence data`|`FikaPlayerPresence[]`|
|GET|`/fika/admin/get`|`—`|`CurrentSettingsResponse`|
|POST|`/fika/admin/set`|`SetSettingsRequest request`|`SetSettingsResponse`|
