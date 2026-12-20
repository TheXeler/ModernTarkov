using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using BepInEx;
using HarmonyLib;

namespace ModernTarkovProbe
{
    [BepInPlugin(Id, "ModernTarkovProbe", "1.0.0")]
    [BepInDependency("Tyfon.UIFixes", BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency("com.choochoo.tradermodding", BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency("xeler.moderntarkov", BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency("katrin0522.FastSellInFlea", BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency("com.SPT.custom", "4.0.13")]
    [BepInDependency("com.fika.core", BepInDependency.DependencyFlags.SoftDependency)]
    public sealed class Plugin : BaseUnityPlugin
    {
        private const string Id = "xeler.moderntarkovprobe";
        private static Plugin instance;
        private readonly List<Harmony> hooks = new List<Harmony>();
        private int captureWarning;
        private TrafficReport report;
        private TcpTraffic tcp;
        private PerformanceTiming performance;

        internal static TrafficReport Report => instance?.report;

        private void Awake()
        {
            if (!Config.Bind("Recording", "Enabled", true,
                    "Enable the performance probe. Changes take effect after restart.").Value)
                return;

            var folder = Path.Combine(BepInEx.Paths.GameRootPath, "Logs", "ModernTarkovProbe",
                $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
            try
            {
                report = new TrafficReport(folder, Logger);
            }
            catch (Exception exception)
            {
                Logger.LogError($"Could not open traffic report: {exception.Message}");
                return;
            }

            instance = this;
            var network = Config.Bind("Recording", "Network", true, "Monitor HTTP, Fika UDP and optional TCP counters.").Value;
            if (network)
            {
                Install("unity-http", "Unity HTTP", HttpTraffic.InstallUnity);
                Install("dotnet-http", ".NET HTTP", HttpTraffic.InstallHttpClient);
                Install("eft-web-request", "EFT WebRequest", HttpTraffic.InstallEftWebRequest);
                Install("fika-udp", "Fika UDP", FikaTraffic.Install);
            }
            if (Config.Bind("Recording", "FrameAndCallbackTiming", true,
                    "Record frame rates, long frames and callback timings in timing.log.").Value)
            {
                try
                {
                    var threshold = Config.Bind("Recording", "LongFrameMilliseconds", 50,
                        "Record frame intervals at least this many milliseconds long.").Value;
                    report.EnableTiming(folder, Math.Max(1, threshold));
                    performance = new PerformanceTiming(report.Timing);
                    if (network)
                    {
                        Install("unity-dispatch", "Unity HTTP callback dispatch", HttpTraffic.InstallUnityDispatch);
                        Install("sync-json", "Synchronous SPT HTTP calls", MarketTiming.InstallSync);
                    }
                    if (Config.Bind("Recording", "GameTiming", true, "Monitor inventory, quests, menus, traders, market and optional mod integrations.").Value)
                        InstallGameTiming();
                }
                catch (Exception exception)
                {
                    Logger.LogWarning($"Could not start frame and callback timing ({exception.GetType().Name}).");
                }
            }
            report.Start();
            if (network && Config.Bind("Recording", "TcpConnectionCounters", true,
                    "Record Windows TCP connection counters on launch when the game has administrator privileges.").Value &&
                System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
                tcp = new TcpTraffic(folder, Logger);
            Logger.LogInfo($"Recording performance logs in {folder}");
        }

        private void InstallGameTiming()
        {
            Install("profile-timing", "Profile and quest UI callback timing", CallbackTiming.Install);
            Install("quest-actions", "Quest acknowledgement timing", CallbackTiming.InstallQuestActions);
            Install("quest-queue", "Quest response queue stages", QuestTiming.InstallQueue);
            Install("quest-ui", "Quest UI actions and refresh stages", QuestTiming.InstallUi);
            Install("quest-inventory", "Quest handover inventory scans", QuestTiming.InstallInventory);
            Install("quest-controller", "Quest status and progress continuations", QuestTiming.InstallController);
            Install("raid-menu", "Raid Escape menu and memory cleanup timing", CallbackTiming.InstallRaidMenu);
            Install("market", "Market screen and offer list timing", MarketTiming.InstallMarket);
            Install("market-requests", "Market search, refresh and purchase tasks", MarketTiming.InstallRequests);
            Install("market-cleanup", "Listing window cleanup stages", MarketTiming.InstallCleanup);
            Install("grid-close", "Stash and listing grid releases", GridTiming.Install);
            Install("market-return", "Inventory and menu transitions", MarketTiming.InstallReturn);
            Install("market-exit", "Market exit to LateUpdate", ExitTiming.Install);
            Install("market-trader", "Trader screen rebuilds", ExitTiming.InstallTraders);
            Install("trader-batch", "Trader avatar and inventory totals", TraderTiming.Install);
            Install("trader-icons", "UIFixes hand-in checks", TraderTiming.InstallIcons);
            Install("trader-sale", "Trader selection, grid rebuild and sale callbacks", TraderTiming.InstallSale);
            Install("market-canvas", "Canvas updates after market exit", ExitTiming.InstallCanvas);
            Install("market-modding", "Trader Modding synchronous waits", ExitTiming.InstallModding);
            Install("presence", "Fika presence timing", MarketTiming.InstallPresence);
            Install("listing", "Flea listing stages", MarketTiming.InstallListing);
            Install("quick-listing", "FastSellInFlea listing stages", MarketTiming.InstallQuickListing);
            Install("market-decisions", "ModernTarkov market cache and fee decisions", MarketTiming.Subscribe);
            Install("inventory-detail", "Inventory removal, notifications and hideout timing", InventoryTiming.Install);
            Install("trade-grids", "Trader stock and player grid timing", InventoryTiming.InstallGrids);
        }

        private void LateUpdate()
        {
            performance?.LateUpdate();
            ExitTiming.LateUpdate();
            report?.Timing?.SampleFrame();
        }

        private void Install(string idSuffix, string name, Func<Harmony, bool> install)
        {
            var harmony = new Harmony(Id + "." + idSuffix);
            try
            {
                if (install(harmony))
                {
                    hooks.Add(harmony);
                    Logger.LogInfo($"Monitoring {name}");
                }
            }
            catch (Exception exception)
            {
                harmony.UnpatchSelf();
                Logger.LogWarning($"Could not monitor {name}: {exception.Message}");
            }
        }

        internal static void Warn(Exception exception)
        {
            var plugin = instance;
            if (plugin != null && Interlocked.Exchange(ref plugin.captureWarning, 1) == 0)
                plugin.Logger.LogWarning($"Traffic sample unavailable ({exception.GetType().Name}).");
        }

        private void OnDestroy()
        {
            if (instance != this)
                return;

            foreach (var harmony in hooks)
                harmony.UnpatchSelf();
            MarketTiming.Unsubscribe();
            ExitTiming.Reset();
            performance?.Dispose();
            instance = null;
            tcp?.Dispose();
            report.Dispose();
            report = null;
            FikaTraffic.Clear();
        }
    }
}
