using System.Reflection;
using System.Text.Json;
using HarmonyLib;
using Microsoft.AspNetCore.Http;
using SPTarkov.Server.Core.Helpers;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Request;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Inventory;
using SPTarkov.Server.Core.Models.Eft.ItemEvent;
using SPTarkov.Server.Core.Models.Eft.Quests;
using SPTarkov.Server.Core.Routers;
using SPTarkov.Server.Core.Servers.Http;
using SPTarkov.Server.Core.Utils;
using SPTarkov.Server.Core.Utils.Cloners;

namespace ModernTarkov.Server;

internal static class MoveReceipts
{
    private static readonly AsyncLocal<(string? Receipt, string? Skills, bool QuestProgress)> RequestVersions = new();
    private static readonly AsyncLocal<MoveBatch?> CurrentBatch = new();
    private static ProfileHelper profiles = null!;
    private static TimeUtil clock = null!;
    private static JsonUtil json = null!;
    private static ICloner cloner = null!;
    private static Action<EventOutputHolder, MoneyTransferLimits> resetMoneyTransferLimit = null!;
    private static Func<EventOutputHolder, Dictionary<MongoId, Production?>, MongoId, Dictionary<MongoId, Production>?> readProductions = null!;
    private static Func<EventOutputHolder, PmcData, Dictionary<MongoId, HideoutImprovement>> readImprovements = null!;
    private static Action<EventOutputHolder, Dictionary<MongoId, Production?>> cleanProductions = null!;

    internal static void Install(Harmony harmony, ProfileHelper profileHelper, TimeUtil timeUtil, JsonUtil serializer, ICloner objectCloner)
    {
        profiles = profileHelper;
        clock = timeUtil;
        json = serializer;
        cloner = objectCloner;
        resetMoneyTransferLimit = OutputMethod<Action<EventOutputHolder, MoneyTransferLimits>>("ResetMoneyTransferLimit");
        readProductions = OutputMethod<Func<EventOutputHolder, Dictionary<MongoId, Production?>, MongoId, Dictionary<MongoId, Production>?>>(
            "GetProductionsFromProfileAndFlagComplete");
        readImprovements = OutputMethod<Func<EventOutputHolder, PmcData, Dictionary<MongoId, HideoutImprovement>>>(
            "GetImprovementsFromProfileAndFlagComplete");
        cleanProductions = OutputMethod<Action<EventOutputHolder, Dictionary<MongoId, Production?>>>("CleanUpCompleteCraftsInProfile");
        harmony.Patch(ProtocolNegotiation.HttpHandler, new HarmonyMethod(typeof(MoveReceipts), nameof(BeginRequest)),
            finalizer: new HarmonyMethod(typeof(MoveReceipts), nameof(EndRequest)));
#if SPT41
        var callback = AccessTools.DeclaredMethod(typeof(SPTarkov.Server.Core.Callbacks.ItemEventCallbacks), "HandleEvents",
            [typeof(string), typeof(ItemEventRouterRequest), typeof(MongoId), typeof(CancellationToken)]);
        if (callback?.ReturnType != typeof(ValueTask<string>)) throw new MissingMethodException("HandleEvents");
        harmony.Patch(callback, new HarmonyMethod(typeof(MoveReceipts), nameof(BeginBatch)),
            finalizer: new HarmonyMethod(typeof(MoveReceipts), nameof(EndBatch)));
        harmony.Patch(AccessTools.AsyncMoveNext(callback),
            transpiler: new HarmonyMethod(typeof(MoveReceipts), nameof(FilterClonedResponse)));
#else
        Hook(harmony, typeof(ItemEventRouter), nameof(ItemEventRouter.HandleEvents), nameof(BeginBatch),
            nameof(ObserveBatch), nameof(EndBatch));
#endif
        Hook(harmony, typeof(EventOutputHolder), nameof(EventOutputHolder.UpdateOutputProperties), nameof(BuildOutput));
    }

    private static T OutputMethod<T>(string name) where T : Delegate =>
        (AccessTools.DeclaredMethod(typeof(EventOutputHolder), name) ??
         throw new MissingMethodException(typeof(EventOutputHolder).FullName, name)).CreateDelegate<T>();

    private static void Hook(Harmony harmony, Type target, string method, string prefix, string? postfix = null,
        string? finalizer = null)
    {
        var original = AccessTools.DeclaredMethod(target, method) ?? throw new MissingMethodException(target.FullName, method);
        harmony.Patch(original, new HarmonyMethod(typeof(MoveReceipts), prefix),
            postfix == null ? null : new HarmonyMethod(typeof(MoveReceipts), postfix),
            finalizer: finalizer == null ? null : new HarmonyMethod(typeof(MoveReceipts), finalizer));
    }

    private static void BeginRequest(HttpContext __1, out (string? Receipt, string? Skills, bool QuestProgress) __state)
    {
        __state = RequestVersions.Value;
        RequestVersions.Value = default;
        var request = __1.Request;
        if (!string.Equals(request.Path.Value, TradeRepairProtocol.Path, StringComparison.Ordinal) ||
            !request.Headers.TryGetValue(TradeRepairProtocol.ReceiptHeader, out var receipt) ||
            receipt.Count != 1 || receipt[0] is not ("1" or "2") || !ProtocolNegotiation.AcceptsOptimizedResponses(request, Feature.Receipts))
            return;

        var skills = ProtocolNegotiation.Supports(Feature.Skills) &&
                     request.Headers.TryGetValue(TradeRepairProtocol.SkillsHeader, out var offered) &&
                     offered.Count == 1 && (offered[0] == TradeRepairProtocol.ColdRequest || offered[0]?.Length == 64)
            ? offered[0] : null;
        var questProgress = ProtocolNegotiation.Supports(Feature.QuestProgress) &&
                            request.Headers.TryGetValue(TradeRepairProtocol.QuestProgressHeader, out var progress) &&
                            progress.Count == 1 && progress[0] == "1";
        RequestVersions.Value = (receipt[0], skills, questProgress);
    }

    private static void EndRequest((string? Receipt, string? Skills, bool QuestProgress) __state) => RequestVersions.Value = __state;

#if SPT41
    private static void BeginBatch(ItemEventRouterRequest __1, MongoId __2, out MoveBatch? __state)
        => StartBatch(__1, __2, out __state);

    private static void StartBatch(ItemEventRouterRequest __0, MongoId __1, out MoveBatch? __state)
#else
    private static void BeginBatch(ItemEventRouterRequest __0, MongoId __1, out MoveBatch? __state)
#endif
    {
        __state = CurrentBatch.Value;
        CurrentBatch.Value = null;
        var (version, skillVersion, questProgress) = RequestVersions.Value;
#if SPT41
        if (version == null || __0.Data is not { Count: > 0 } data) return;
        var commands = new List<BaseInteractionRequestData>(data.Count);
        foreach (var element in data)
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty("Action", out var field) ||
                field.ValueKind != JsonValueKind.String || field.GetString() is not { } actionName) return;
            try
            {
                BaseInteractionRequestData? command = actionName switch
                {
                    "Move" => json.Deserialize<InventoryMoveRequestData>(element.GetRawText()),
                    "QuestHandover" => json.Deserialize<HandoverQuestRequestData>(element.GetRawText()),
                    _ => new BaseInteractionRequestData { Action = actionName }
                };
                if (command == null) return;
                commands.Add(command);
            }
            catch (JsonException) { return; }
        }
#else
        if (version == null || __0.Data is not { Count: > 0 } commands)
            return;

#endif
        var profile = profiles.GetPmcProfile(__1);
        if (profile == null)
            return;

        var placement = IsStashPlacement(profile, commands);
        if (!placement && version == "1")
            return;

        var batch = new MoveBatch(__1, profile, placement);
        if (version == "2")
        {
            if (!placement || NeedsHideoutUpdate(profile, clock.GetTimeStamp()))
                batch.Before = ProfileSections.Capture(profile, json, placement);
            if (skillVersion != null && commands.Any(command => command?.Action is { } action && TradeRepairProtocol.IsAction(action)))
                batch.Skills = new TradeRepairSkills(profile.Skills, skillVersion, json);
#if !SPT41
            batch.DirectTransactions = commands.All(command => command?.Action is { } action &&
                (TradeRepairProtocol.IsAction(action) || action == "QuestHandover"));
#endif
            if (questProgress)
                batch.Handovers = commands.OfType<HandoverQuestRequestData>().ToArray();
        }
        CurrentBatch.Value = batch;
    }

    private static void EndBatch(MoveBatch? __state) => CurrentBatch.Value = __state;

    internal static bool IsStashPlacement(PmcData profile, IReadOnlyList<BaseInteractionRequestData> commands)
    {
        var inventory = profile.Inventory;
        if (inventory?.Stash is not { } stash || inventory.Items == null || commands.Count == 0)
            return false;

        var stashId = stash.ToString();
        var ownerId = profile.Id?.ToString();
        foreach (var command in commands)
        {
            if (command is not InventoryMoveRequestData { Action: "Move", Item: { } itemId, To: { } destination } ||
                !IsPmcOwner(command.FromOwner, ownerId) || !IsPmcOwner(command.ToOwner, ownerId) ||
                destination.Id != stashId || destination.Container != "hideout" ||
                destination.Location is not JsonElement { ValueKind: JsonValueKind.Object })
                return false;

            var item = inventory.Items.Find(candidate => candidate.Id == itemId);
            if (item?.ParentId != stashId || item.SlotId != "hideout" ||
                (inventory.FastPanel?.ContainsValue(itemId) ?? false))
                return false;
        }

        return true;
    }

    private static bool IsPmcOwner(OwnerInfo? owner, string? profileId) =>
        owner == null || (profileId != null && owner.Id == profileId &&
                          !string.Equals(owner.Type, "Trader", StringComparison.OrdinalIgnoreCase) &&
                          !string.Equals(owner.Type, "Mail", StringComparison.OrdinalIgnoreCase));

    private static bool BuildOutput(EventOutputHolder __instance, MongoId __0)
    {
        var batch = CurrentBatch.Value;
        if (batch == null || batch.Session != __0)
            return true;

        var output = __instance.GetOutput(__0);
        if (!batch.Placement || !CanSendReceipt(output, __0))
        {
            if (batch.Before != null && output.ProfileChanges?.TryGetValue(__0, out var change) == true)
            {
                batch.Explicit = ProfileSections.GetExplicitSections(change, batch.Before, json);
                if (batch.DirectTransactions && IsEmpty(output.Warnings))
                {
                    batch.Before.BuildTransactionSections(batch.Profile, change, batch.Explicit, batch.Skills != null, json, cloner);
                    UpdateMaintenance(__instance, batch, change, includeEmptySections: true);
                    batch.DirectOutput = true;
                    return false;
                }
            }
            return true;
        }

        if (batch.Before != null)
        {
            var change = output.ProfileChanges[__0];
            change.Experience = null;
            change.Skills = null!;
            change.Health = null!;
            UpdateMaintenance(__instance, batch, change, includeEmptySections: false);
            return false;
        }

        if (NeedsHideoutUpdate(batch.Profile, clock.GetTimeStamp()))
            return true;

        var transferLimit = batch.Profile.MoneyTransferLimitData;
        if (transferLimit?.NextResetTime is { } reset && reset < clock.GetTimeStamp())
        {
            var remaining = transferLimit.RemainingLimit;
            resetMoneyTransferLimit(__instance, transferLimit);
            if (remaining != transferLimit.RemainingLimit || reset != transferLimit.NextResetTime)
                batch.UpdatedTransferLimit = transferLimit with { };
        }

        batch.Lightweight = true;
        return false;
    }

    private static void UpdateMaintenance(EventOutputHolder holder, MoveBatch batch, ProfileChange change, bool includeEmptySections)
    {
        var profile = batch.Profile;
        var production = profile.Hideout?.Production;
        if (production != null && (includeEmptySections || production.Count > 0) && cloner.Clone(production) is { } snapshot)
            change.Production = readProductions(holder, snapshot, batch.Session);
        if (profile.Hideout?.Improvements is { } improvements && (includeEmptySections || improvements.Count > 0))
            change.Improvements = cloner.Clone(readImprovements(holder, profile));
        if (profile.MoneyTransferLimitData is { } limit)
        {
            resetMoneyTransferLimit(holder, limit);
            change.MoneyTransferLimitData = limit;
        }
        if (production is { Count: > 0 })
            cleanProductions(holder, production);
    }

    internal static bool NeedsHideoutUpdate(PmcData profile, long now) =>
        profile.Hideout?.Production is { Count: > 0 } ||
        (profile.Hideout?.Improvements?.Values.Any(improvement => improvement.Completed != true &&
            improvement.ImproveCompleteTimestamp is { } completion && completion <= now) ?? false);

#if SPT41
    // Filter only the detached response, after SPT has updated the authoritative profile.
    private static IEnumerable<CodeInstruction> FilterClonedResponse(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var clone = code.Single(i => i.operand is MethodInfo method && method.DeclaringType == typeof(ICloner) &&
            method.Name == nameof(ICloner.Clone) && method.ReturnType == typeof(ItemEventRouterResponse));
        code.Insert(code.IndexOf(clone) + 1, CodeInstruction.Call(typeof(MoveReceipts), nameof(FilterResponse)));
        return code;
    }

    private static ItemEventRouterResponse FilterResponse(ItemEventRouterResponse output) =>
        output != null && CurrentBatch.Value is { } batch ? FinishResponse(output, batch) : output!;
#else
    private static void ObserveBatch(ref ValueTask<ItemEventRouterResponse> __result)
    {
        if (CurrentBatch.Value is { } batch)
            __result = FinishBatch(__result, batch);
    }

    private static async ValueTask<ItemEventRouterResponse> FinishBatch(ValueTask<ItemEventRouterResponse> pending,
        MoveBatch batch)
    {
        return FinishResponse(await pending.ConfigureAwait(false), batch);
    }
#endif

    private static ItemEventRouterResponse FinishResponse(ItemEventRouterResponse output, MoveBatch batch)
    {
        if (batch.Before != null && IsEmpty(output.Warnings) &&
            output.ProfileChanges?.TryGetValue(batch.Session, out var change) == true)
        {
            var delta = batch.Before.Filter(change, batch.Explicit, json);
            if (batch.Skills != null && change.Skills != null)
            {
                delta = batch.Skills.Attach(delta, change.Skills, json);
                if (batch.DirectOutput && delta.Skills != null)
                    delta.Skills = cloner.Clone(delta.Skills);
            }
            AddQuestProgress(delta, batch);
            var profileChanges = new Dictionary<MongoId, ProfileChange>(output.ProfileChanges);
            if (ProfileSections.HasPayload(delta))
                profileChanges[batch.Session] = delta;
            else
                profileChanges.Remove(batch.Session);
            return output with { ProfileChanges = profileChanges };
        }

        if (!batch.Lightweight || !CanSendReceipt(output, batch.Session))
            return output;

        Dictionary<MongoId, ProfileChange> changes = [];
        if (batch.UpdatedTransferLimit is { } transferLimit)
        {
            changes.Add(batch.Session, new ProfileChange
            {
                Id = output.ProfileChanges![batch.Session].Id,
                MoneyTransferLimitData = transferLimit
            });
        }

        return output with { ProfileChanges = changes };
    }

    private static void AddQuestProgress(ProfileChange delta, MoveBatch batch)
    {
        if (batch.Handovers.Length == 0 || batch.Profile.TaskConditionCounters is not { } counters)
            return;
        Dictionary<string, int> progress = [];
        foreach (var request in batch.Handovers)
        {
            if (counters.TryGetValue(request.ConditionId, out var counter) && counter.SourceId == request.QuestId &&
                counter.Value is >= 0 and <= int.MaxValue and var value && value == Math.Truncate(value))
                progress[request.ConditionId.ToString()] = (int)value;
        }
        if (progress.Count > 0)
            (delta.ExtensionData ??= [])[TradeRepairProtocol.QuestProgressField] = progress;
    }

    internal static bool CanSendReceipt(ItemEventRouterResponse output, MongoId session)
    {
        if (!IsEmpty(output.Warnings) || !IsEmpty(output.ExtensionData) ||
            output.ProfileChanges is not { Count: 1 } changes || !changes.TryGetValue(session, out var change))
            return false;

        var items = change.Items;
        return items != null && IsEmpty(items.NewItems) && IsEmpty(items.ChangedItems) && IsEmpty(items.DeletedItems) &&
               IsEmpty(items.ExtensionData) && IsEmpty(change.ExtensionData) && IsEmpty(change.Quests) &&
               IsEmpty(change.QuestsStatus) && IsEmpty(change.RepeatableQuests) && IsEmpty(change.RagFairOffers) &&
               IsEmpty(change.WeaponBuilds) && IsEmpty(change.EquipmentBuilds) && IsEmpty(change.RecipeUnlocked) &&
               IsEmpty(change.ChangedHideoutStashes) && IsEmpty(change.Production) && IsEmpty(change.Improvements) &&
               IsEmpty(change.TraderRelations) && change.MoneyTransferLimitData == null &&
               IsEmpty(change.Skills?.Common) && IsEmpty(change.Skills?.Mastering);
    }

    private static bool IsEmpty<T>(IEnumerable<T>? values) => values == null || !values.Any();

    private sealed class MoveBatch(MongoId session, PmcData profile, bool placement)
    {
        internal readonly MongoId Session = session;
        internal readonly PmcData Profile = profile;
        internal readonly bool Placement = placement;
        internal ProfileSections? Before;
        internal TradeRepairSkills? Skills;
        internal HandoverQuestRequestData[] Handovers = [];
        internal bool DirectTransactions = false;
        internal bool DirectOutput;
        internal ProfileSections.ExplicitSections Explicit;
        internal bool Lightweight;
        internal MoneyTransferLimits? UpdatedTransferLimit;
    }
}
