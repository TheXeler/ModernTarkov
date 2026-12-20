using HarmonyLib;
using SPTarkov.Server.Core.Loaders;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Helpers;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Utils;
using SPTarkov.Server.Core.Utils.Cloners;

namespace ModernTarkov.Server;

#if SPT41
public sealed record ModMetadata : IModMetadata
{
    internal const string Id = "xeler.moderntarkov.server";
    public string ModGuid { get; init; } = Id;
    public string Name { get; init; } = "ModernTarkov.Server";
    public string Author { get; init; } = "Xeler";
    public List<string>? Contributors { get; init; }
    public SemanticVersioning.Version Version { get; init; } = new(VersionProtocol.Current);
    public SemanticVersioning.Range SptVersion { get; init; } = new("4.1.6");
    public bool HasPrepatcher { get; init; }
    public List<string>? Incompatibilities { get; init; }
    public Dictionary<string, SemanticVersioning.Range>? ModDependencies { get; init; }
    public string? Url { get; init; }
    public string License { get; init; } = "UNLICENSED";
}
#else
public sealed record ModMetadata : AbstractModMetadata
{
    public ModMetadata() => BundleCache.InstallEarly();

    internal const string Id = "xeler.moderntarkov.server";
    public override string ModGuid { get; init; } = Id;
    public override string Name { get; init; } = "ModernTarkov.Server";
    public override string Author { get; init; } = "Xeler";
    public override List<string>? Contributors { get; init; }
    public override SemanticVersioning.Version Version { get; init; } = new(VersionProtocol.Current);
    public override SemanticVersioning.Range SptVersion { get; init; } = new("~4.0.13");
    public override List<string>? Incompatibilities { get; init; }
    public override Dictionary<string, SemanticVersioning.Range>? ModDependencies { get; init; }
    public override string? Url { get; init; }
    public override bool? IsBundleMod { get; init; } = false;
    public override string License { get; init; } = "UNLICENSED";
}

#endif

[Injectable]
public sealed class Mod(ISptLogger<Mod> logger, ProfileHelper profiles, TimeUtil clock, JsonUtil json, ICloner cloner, BundleLoader bundles) : IOnLoad
{
#if SPT41
    public Task OnLoadAsync(CancellationToken cancellationToken)
#else
    public Task OnLoad()
#endif
    {
        var config = ServerConfig.Load(message => logger.Warning(message));
        // Estimates and Fika scheduling use the original endpoints without server patches.
        var features = Feature.Estimates | Feature.FikaPresence;
        if (config.EmergencyExtract) features |= Feature.EmergencyExtract;
#if !SPT41
        if (config.FikaDeployment) features |= Feature.FikaDeployment;
        if (config.FikaDeployment && config.FastReconnect) features |= Feature.FikaContinuity;
        BundleCache.Publish(bundles, logger);
        if (BundleCache.Digest != null)
            features |= Feature.BundleDigest;
#else
        _ = bundles; // SPT 4.1 owns the bundle CRC cache.
#endif
        if (Install("listing-fees", "combined flea listing fees", FleaFees.Install))
            features |= Feature.ListingFees;
        if (Install("moves", "transaction profile changes", harmony => MoveReceipts.Install(harmony, profiles, clock, json, cloner)))
            features |= Feature.Receipts | Feature.Skills | Feature.QuestProgress;
        if (Install("prices", "shared trader prices", TraderPrices.Install))
            features |= Feature.Prices;
        if (Install("assorts", "conditional trader assortments", TraderAssortments.Install))
            features |= Feature.Assortments;
        if (Install("market-categories", "market category deltas", MarketCategories.Install))
        {
            features |= Feature.MarketCategories;
            if (config.PackedCategories)
                features |= Feature.PackedCategories;
        }
        if (Install("quests", "conditional quest lists", QuestLists.Install))
            features |= Feature.Quests;
        if (Install("dialogue", "conditional trader dialogue templates", h => DialogueTemplates.Install(h, json)))
            features |= Feature.Dialogue;
        if (Install("globals", "globals integer compatibility", h => GlobalsResponse.Install(h, message => logger.Warning(message))))
            features |= Feature.GlobalsIntegral;
        if (Install("client-version", "optional network protocol negotiation",
            harmony => ProtocolNegotiation.Install(harmony, features)))
            logger.Info($"ModernTarkov server {VersionProtocol.Current}, {NetworkFeatures.Count(features)} network features available.");
        Install("market-search", "market search candidate filtering", MarketQueries.InstallSearch);
        Install("market-locks", "indexed trader quest checks", MarketQueries.InstallQuestChecks);
        Install("market-stock", "versioned trader stock lookup", h => MarketStock.Install(h, config.ExtendedMarket));
        Install("market-counts", "single-pass market category counts", MarketQueries.InstallCounts);
        Install("market-pages", "market page slicing", MarketQueries.InstallPages);
        if (config.ExtendedMarket)
        {
#if SPT41
            // 4.1.6 already reads by template under the holder lock and checks expiry in place.
            Install("market-model", "ordered offer index and category snapshots", MarketReadModel.Install);
#else
            if (Install("market-model", "ordered offer index and category snapshots", MarketReadModel.Install))
                Install("market-price-index", "indexed market price lookup", MarketPriceIndex.Install);
#endif
            Install("market-sort", "bounded market page selection", MarketPaging.Install);
            Install("market-aggregate", "live price aggregation", MarketPriceIndex.InstallAggregation);
#if !SPT41
            Install("market-expiry", "expiry candidate selection", MarketExpiry.Install);
#endif
            Install("payment-inventory", "payment inventory parent index", TradeInventory.Install);
        }
        if (config.MarketTiming)
            Install("market-timing", "market timing summaries", h => MarketTiming.Install(h, logger));
        Install("quest-handover", "quest handover error handling", QuestHandoverErrors.Install);
        return Task.CompletedTask;
    }

    private bool Install(string id, string name, Action<Harmony> apply)
    {
        var harmony = new Harmony(ModMetadata.Id + "." + id);
        try
        {
            apply(harmony);
            logger.Info($"ModernTarkov {name} enabled.");
            return true;
        }
        catch (Exception exception)
        {
            logger.Error($"Could not install ModernTarkov {name}.", exception);
            try
            {
                harmony.UnpatchSelf();
            }
            catch (Exception rollbackException)
            {
                logger.Error($"Could not remove the ModernTarkov patches for {name}.", rollbackException);
            }
            return false;
        }
    }
}
