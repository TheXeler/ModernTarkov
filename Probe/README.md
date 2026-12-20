# ModernTarkovProbe

适用于 SPT 4.0.13。将 `ModernTarkovProbe.dll` 放入 `BepInEx/plugins/ModernTarkov/`，移走旧的 `XelerTarkovDebug.dll`，然后启动游戏。可以单独安装探针，主插件、Fika 和 UIFixes 均为可选项。探针不检查更新，不清理其他插件。

## 快速定位一次卡顿

在 `Logs/ModernTarkovProbe/` 下打开本次启动新建的目录。先读 `summary.log` 查看帧率、耗时峰值和流量排行，再到 `timing.log` 按本地时间、帧号或 `HTTP#` 查找相邻事件。后台约每 5 秒刷新一次。以下为示例读数。

```log
10:23:11 [long_frame] LateUpdate | 122.500 ms | t=15031.000 ms | 帧=800->801 | 线程=1->1 | GC0=0
```

- `long_frame` 记录相邻两次 LateUpdate 之间的间隔。`GC0` 是期间第 0 代回收次数。时间戳指向区间开始，嵌套事件包含子调用，异步计时包含等待，不能直接相加。
- `frame_window` 约每秒统计帧间隔分布。P95 表示约 95% 的帧间隔不超过该值。`process` 的 CPU 按整机逻辑处理器总容量计算。`startup` 从探针初始化计到首次 LateUpdate，`scene` 从活动场景切换计到首次 LateUpdate。
- `traffic.log` 记录 HTTP 包体大小、耗时及可用的 Fika UDP 计数。Unity HTTP 耗时含完成通知派发等待。`?` 表示未知。Windows 可选的 `tcp-summary.log` 和 `tcp-connections.log` 包含 TCP 层统计，可能需要管理员权限，不能与 HTTP 包体重复加总。

## 配置

首次运行后编辑 `BepInEx/config/xeler.moderntarkovprobe.cfg`，重启游戏生效。只看常规性能时可关闭 `GameTiming` 和 `Network`。

```ini
[Recording]
Enabled = true
FrameAndCallbackTiming = true
LongFrameMilliseconds = 50
GameTiming = true
Network = true
TcpConnectionCounters = true
```

`FrameAndCallbackTiming` 控制帧、进程、场景、自定义计时及专项计时。`GameTiming` 控制仓库、任务、商人、市场和相关模组的专项计时。`Network` 控制网络采样，关闭后 TCP 计数也会停用。

## 为其他模组计时

引用 `ModernTarkovProbe.dll`，声明对 `xeler.moderntarkovprobe` 的依赖，在需要测量的位置添加作用域。建议使用固定的操作名称，便于累计排名。

```csharp
using (ModernTarkovProbe.ProbeTimer.Measure("MyMod.Refresh"))
{
    Refresh();
}
```

在仓库根目录运行 `build.bat -ProbeOnly` 构建并部署探针。加 `-NoDeploy` 只验证编译。
