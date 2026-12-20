using System;
using System.IO;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;

namespace ModernTarkov
{
    [BepInPlugin(PluginId, "ModernTarkov", VersionProtocol.Current)]
#if SPT41
    [BepInDependency("com.SPT.custom", "4.1.6")]
#else
    [BepInDependency("com.SPT.custom", "4.0.13")]
#endif
    [BepInDependency("com.matsix.SPTVRAMCleaner", BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(LegacyPluginId, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Compatibility.QuestsExtended.Id, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Compatibility.UIFixes.Id, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Compatibility.FikaPresence.Id, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Compatibility.FastSellInFlea.Id, BepInDependency.DependencyFlags.SoftDependency)]
    public sealed partial class Plugin : BaseUnityPlugin
    {
        public const string PluginId = "xeler.moderntarkov";
        private const string LegacyPluginId = "local.xeler.jiangzhoufixed";

#if SPT41
        // No acquisition hook in 4.1. Do not offer a manifest digest without a verified index.
        internal static string BundleDigest => null;
        internal static void CheckBundleDigest(string remote) { }
#else
        private enum BundleCrcMode { optimize, @false, @true }
        private static ConfigEntry<BundleCrcMode> bundleCrcMode;
#endif
        private static ManualLogSource log;

        private void Awake()
        {
            log = Logger;
            ImportLegacyConfig();
            PluginMaintenance.Start(Config, Logger, Info.Location);
#if !SPT41
            bundleCrcMode = Config.Bind(
                "Bundles",
                "SkipCachedBundleCrc",
                BundleCrcMode.optimize,
                "Remote bundle cache: optimize = reuse verified CRCs when path, size, UTC and server CRC match. " +
                "false = use SPT checks. true = skip CRC for nonempty files, which can miss updates or damage.");
#endif

            var harmony = new Harmony(PluginId);

            if (Chainloader.PluginInfos.ContainsKey(LegacyPluginId))
            {
                try
                {
                    foreach (var suffix in new[] { "", ".transaction-skills", ".prices", ".assorts", ".quests", ".dialogue" })
                        Harmony.UnpatchID(LegacyPluginId + suffix);
                    Logger.LogWarning($"Disabled patches from {LegacyPluginId}. Remove the older DLL from BepInEx/plugins.");
                }
                catch (Exception exception)
                {
                    Logger.LogError($"Could not disable the previous plugin's patches. Remove {LegacyPluginId} and restart: {exception}");
                    return;
                }
            }

            BundleConflictPatch.Install(Config.Bind("Bundles", "BundleConflictMode", BundleConflictMode.Repair,
                "After SPT sync: Off disables CAB checks, Detect logs duplicate IDs, Repair loads isolated copies " +
                "for supported conflicts. Restart required.").Value);
            MemoryCleanup.Install(Config, Logger);
            Compatibility.QuestsExtended.Install(Logger);
            if (Config.Bind("Emergency Extraction", "Enabled", true,
                    "Allow unstuck and emergency extraction in approved Fika raids. Restart required.").Value)
                Compatibility.EmergencyExtract.Install(Config, Logger);
            Compatibility.UIFixes.Install(Logger);
#if !SPT41
            Compatibility.FikaReconnect.Install(Config, Logger);
            Compatibility.FikaStartupDisconnect.ConfigureFast(Config);
#endif
            if (Config.Bind("Compatibility", "GuardFikaStartupDisconnect", true,
                    "Delay Fika deployment until state sync and check active players when the host exits.").Value)
                Compatibility.FikaStartupDisconnect.Install(Logger, Config.Bind("Compatibility", "FikaDeploymentWaitSeconds", 30,
                    new ConfigDescription("Host wait for slow players after bot initialization. Zero disables the timeout.",
                        new AcceptableValueRange<int>(0, 600))).Value);
            if (Config.Bind("Compatibility", "AsyncFikaPresence", true,
                    "Send Fika presence updates in the background when switching screens.").Value)
                Compatibility.FikaPresence.Install(Logger);

            if (Config.Bind("Quests", "SharedInventoryQueries", true,
                    "Share inventory enumeration and template matching during task updates.").Value)
            {
                var questInventory = new Harmony(PluginId + ".quest-inventory");
                try
                {
                    QuestInventoryQueries.Install(questInventory);
                    Logger.LogInfo("Shared quest inventory queries enabled.");
                    if (Config.Bind("Quests", "ShareTraderInventoryQueries", true,
                        "Reuse the inventory snapshot while building trader lists, cards and quest lists. Requires SharedInventoryQueries.").Value)
                    {
                        var traders = new Harmony(PluginId + ".trader-quest-inventory");
                        try
                        {
                            QuestInventoryQueries.InstallTraderRefresh(traders);
                            Logger.LogInfo("Shared trader inventory queries enabled.");
                        }
                        catch (Exception error)
                        {
                            traders.UnpatchSelf();
                            Logger.LogWarning($"Skipping trader inventory sharing: {error.Message}");
                        }
                    }
                }
                catch (Exception exception)
                {
                    questInventory.UnpatchSelf();
                    Logger.LogError($"Could not enable shared quest inventory queries: {exception}");
                }
            }

            var protocol = new Harmony(PluginId + ".protocol");
            try
            {
                protocol.CreateClassProcessor(typeof(ClientVersionPatch.ResponsePatch)).Patch();
                protocol.CreateClassProcessor(typeof(ClientVersionPatch)).Patch();
            }
            catch (Exception exception)
            {
                protocol.UnpatchSelf();
                Logger.LogError($"Could not enable ModernTarkov protocol negotiation: {exception}");
            }

            var globals = new Harmony(PluginId + ".globals");
            try
            {
                GlobalsResponse.Install(globals, Logger);
            }
            catch (Exception exception)
            {
                globals.UnpatchSelf();
                Logger.LogError($"Could not enable globals integer compatibility: {exception}");
            }

#if !SPT41
            try
            {
                harmony.CreateClassProcessor(typeof(ShouldAcquirePatch)).Patch();
                harmony.CreateClassProcessor(typeof(DownloadBundlePatch)).Patch();
                ClientVersionPatch.Register(Feature.BundleDigest);
                Logger.LogInfo("Local mod bundles are used for cache misses when their CRC matches the server manifest.");
                if (bundleCrcMode.Value == BundleCrcMode.@true)
                    Logger.LogWarning("Skipping CRC for nonempty remote bundle files. Same-name updates and damaged files may be missed.");
                else
                    Logger.LogInfo($"SkipCachedBundleCrc = {bundleCrcMode.Value}");
            }
            catch (Exception exception)
            {
                Logger.LogError($"Could not install the bundle cache patch: {exception}");
            }
#endif

            try
            {
                harmony.CreateClassProcessor(typeof(TaskScreenClosePatch)).Patch();
            }
            catch (Exception exception)
            {
                Logger.LogError($"Could not install the task screen close guard: {exception}");
            }

#if !SPT41
            TraderHandbookPatch.Install(Logger);
#endif

            if (Config.Bind("Network", "CombinedListingFees", true,
                    "Include the fee in the listing command when supported by the server.").Value)
                FleaFees.Install(Logger);

            if (Config.Bind("Network", "LightweightMoveReceipts", true,
                    "Request transaction-specific profile changes from a ModernTarkov-enabled SPT server.").Value)
            {
                try
                {
                    harmony.CreateClassProcessor(typeof(MoveReceiptPatch)).Patch();
                    ClientVersionPatch.Register(Feature.Receipts);
                }
                catch (Exception exception)
                {
                    Logger.LogError($"Could not enable lightweight move receipts: {exception}");
                }

                var transactions = new Harmony(PluginId + ".transaction-skills");
                try
                {
                    transactions.CreateClassProcessor(typeof(TradeRepairSkills.QueuePatch)).Patch();
                    transactions.CreateClassProcessor(typeof(TradeRepairSkills.HeaderPatch)).Patch();
                    transactions.CreateClassProcessor(typeof(QuestHandoverProgress)).Patch();
                    ClientVersionPatch.Register(Feature.Skills | Feature.QuestProgress);
                }
                catch (Exception exception)
                {
                    transactions.UnpatchSelf();
                    Logger.LogError($"Could not enable transaction skill and quest progress updates: {exception}");
                }
            }

            if (Config.Bind("Network", "SharedTraderPrices", true,
                    "Share the server's base price table and currency rates between traders.").Value)
            {
                var prices = new Harmony(PluginId + ".prices");
                try
                {
                    prices.CreateClassProcessor(typeof(TraderPrices.SupplyDataPatch)).Patch();
                    prices.CreateClassProcessor(typeof(TraderPrices.PriceHeaderPatch)).Patch();
                    ClientVersionPatch.Register(Feature.Prices);
                }
                catch (Exception exception)
                {
                    prices.UnpatchSelf();
                    Logger.LogError($"Could not enable shared trader prices: {exception}");
                }
            }

            MarketPrices.Install(Config, Logger);
            var listingGrid = Config.Bind("Market", "VirtualizeListingGrid", true,
                "Load visible stash rows in the flea listing window. Restart after changing.").Value;
            var stashGrid = Config.Bind("Inventory", "VirtualizeStashGrid", true,
                "Load visible rows in large player stash grids without a native magnifier. Restart after changing.").Value;
            if (listingGrid || stashGrid)
                MarketUi.Install(Logger, listingGrid, stashGrid);
            if (Config.Bind("Network", "MarketCategoryDeltas", true,
                    "Reuse the previous market category counts while requesting live offers.").Value)
                MarketCategories.Install(Logger);
            if (Config.Bind("Network", "ConditionalTraderAssortments", true,
                    "Check the current trader's assortment against the local copy when opening or refreshing that trader.").Value)
            {
                var assorts = new Harmony(PluginId + ".assorts");
                try
                {
                    assorts.CreateClassProcessor(typeof(TraderAssortments.RequestPatch)).Patch();
                    assorts.CreateClassProcessor(typeof(TraderAssortments.HeaderPatch)).Patch();
                    ClientVersionPatch.Register(Feature.Assortments);
                    var visits = new Harmony(PluginId + ".assort-visits");
                    try
                    {
                        TraderAssortments.VisitPatch.Install(visits);
                    }
                    catch (Exception exception)
                    {
                        visits.UnpatchSelf();
                        Logger.LogWarning($"Could not enable assortment checks when opening a trader: {exception.Message}");
                    }
                }
                catch (Exception exception)
                {
                    assorts.UnpatchSelf();
                    Logger.LogError($"Could not enable conditional trader assortments: {exception}");
                }
            }

            if (Config.Bind("Network", "ConditionalQuestLists", true,
                    "Reuse the current session's quest lists when the server confirms that they have not changed.").Value)
            {
                var quests = new Harmony(PluginId + ".quests");
                try
                {
                    quests.CreateClassProcessor(typeof(QuestLists.RequestPatch)).Patch();
                    quests.CreateClassProcessor(typeof(QuestLists.HeaderPatch)).Patch();
                    ClientVersionPatch.Register(Feature.Quests);
                }
                catch (Exception exception)
                {
                    quests.UnpatchSelf();
                    Logger.LogError($"Could not enable conditional quest lists: {exception}");
                }
            }

            if (Config.Bind("Network", "ConditionalTraderDialogue", true,
                    "Reuse trader dialogue templates when the server confirms the cached version.").Value)
            {
                var dialogue = new Harmony(PluginId + ".dialogue");
                try
                {
                    dialogue.CreateClassProcessor(typeof(DialogueTemplates.RequestPatch)).Patch();
                    dialogue.CreateClassProcessor(typeof(DialogueTemplates.HeaderPatch)).Patch();
                    ClientVersionPatch.Register(Feature.Dialogue);
                }
                catch (Exception exception)
                {
                    dialogue.UnpatchSelf();
                    Logger.LogError($"Could not enable conditional trader dialogue templates: {exception}");
                }
            }
        }

        private void OnGUI()
        {
#if !SPT41
            Compatibility.FikaStartupDisconnect.DrawFast();
#endif
        }

        private void LateUpdate()
        {
            MemoryCleanup.Advance();
            MarketUi.Update();
            Compatibility.EmergencyExtract.Tick();
#if !SPT41
            Compatibility.FikaStartupDisconnect.TickFast();
            Compatibility.FikaReconnect.Tick();
#endif
        }

        public static event Action<string> MarketDiagnostic;
        internal static bool HasMarketDiagnostic => MarketDiagnostic != null;
        internal static void ReportMarket(string action)
        {
            try { MarketDiagnostic?.Invoke(action); }
            catch (Exception error) { log.LogWarning($"Market diagnostic failed: {error.Message}"); }
        }

        internal static void LogProtocol(Version serverVersion, Feature enabled)
        {
            log.LogInfo($"Network negotiation: client {VersionProtocol.Current}, server {serverVersion?.ToString() ?? "unknown"}, {NetworkFeatures.Count(enabled)} enabled.");
        }

        private void ImportLegacyConfig()
        {
            var legacyPath = Path.Combine(Path.GetDirectoryName(Config.ConfigFilePath), LegacyPluginId + ".cfg");
            if (File.Exists(Config.ConfigFilePath) || !File.Exists(legacyPath))
                return;

            try
            {
                File.Copy(legacyPath, Config.ConfigFilePath);
                Config.Reload();
                Logger.LogInfo($"Imported settings from {LegacyPluginId}.cfg.");
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                Logger.LogWarning($"Could not import the previous ModernTarkov settings: {exception.Message}");
            }
        }
    }
}
