using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.ItemEvent;
using SPTarkov.Server.Core.Utils;
using SPTarkov.Server.Core.Utils.Cloners;

namespace ModernTarkov.Server;

internal sealed class ProfileSections
{
    private readonly int? experience;
    private readonly string? health;
    private readonly string? commonSkills;
    private readonly string? mastering;
    private readonly Dictionary<MongoId, TraderData> traders;
    private readonly Dictionary<MongoId, string?> productions;
    private readonly Dictionary<MongoId, string?> improvements;
    private readonly string? transferLimit;

    private ProfileSections(PmcData profile, JsonUtil json, bool stashPlacement)
    {
        experience = profile.Info?.Experience;
        health = stashPlacement ? null : json.Serialize(profile.Health, false);
        commonSkills = stashPlacement ? null : json.Serialize(profile.Skills?.Common, false);
        mastering = stashPlacement ? null : json.Serialize(profile.Skills?.Mastering, false);
        traders = stashPlacement ? [] : profile.TradersInfo?.ToDictionary(pair => pair.Key, pair => TraderChange(pair.Value)) ?? [];
        productions = Snapshot(profile.Hideout?.Production, json);
        improvements = Snapshot(profile.Hideout?.Improvements, json);
        transferLimit = json.Serialize(profile.MoneyTransferLimitData, false);
    }

    internal static ProfileSections Capture(PmcData profile, JsonUtil json, bool stashPlacement) =>
        new(profile, json, stashPlacement);

    internal readonly record struct ExplicitSections(bool Production, bool Improvements, bool Skills, bool Health);

    internal static ExplicitSections GetExplicitSections(ProfileChange change, ProfileSections before, JsonUtil json) => new(
        !IsEmpty(change.Production), !IsEmpty(change.Improvements),
        !IsEmpty(change.Skills?.Common) || !IsEmpty(change.Skills?.Mastering),
        change.Health != null && json.Serialize(change.Health, false) != before.health);

    internal void BuildTransactionSections(PmcData profile, ProfileChange change, ExplicitSections sections,
        bool negotiateSkills, JsonUtil json, ICloner cloner)
    {
        change.Experience = profile.Info?.Experience;
        change.Health = sections.Health || json.Serialize(profile.Health, false) != health
            ? cloner.Clone(profile.Health)! : null!;

        if (profile.Skills is { } current && (negotiateSkills || sections.Skills ||
            json.Serialize(current.Common, false) != commonSkills || json.Serialize(current.Mastering, false) != mastering))
        {
            var skills = (change.Skills ?? new Skills()) with { Common = current.Common, Mastering = current.Mastering };
            // The skill protocol selects the rows before we copy the response data.
            change.Skills = negotiateSkills ? skills : cloner.Clone(skills);
        }
        else
        {
            change.Skills = null!;
        }

        change.TraderRelations = null;
        if (profile.TradersInfo == null)
            return;
        foreach (var (id, trader) in profile.TradersInfo)
        {
            if (!traders.TryGetValue(id, out var previous) || previous.SalesSum != trader.SalesSum ||
                previous.Loyalty != trader.LoyaltyLevel || previous.Standing != trader.Standing ||
                previous.Unlocked != trader.Unlocked || previous.Disabled != trader.Disabled)
                (change.TraderRelations ??= []).Add(id, TraderChange(trader));
        }
    }

    private static TraderData TraderChange(TraderInfo trader) => new()
    {
        SalesSum = trader.SalesSum,
        Loyalty = trader.LoyaltyLevel,
        Standing = trader.Standing,
        Unlocked = trader.Unlocked,
        Disabled = trader.Disabled
    };

    internal ProfileChange Filter(ProfileChange change, ExplicitSections explicitSections, JsonUtil json)
    {
        var skills = change.Skills;
        var sameSkills = skills == null || !explicitSections.Skills &&
            json.Serialize(skills.Common, false) == commonSkills && json.Serialize(skills.Mastering, false) == mastering;
        return change with
        {
            Experience = change.Experience == experience ? null : change.Experience,
            Health = !explicitSections.Health && change.Health != null && json.Serialize(change.Health, false) == health
                ? null! : change.Health!,
            Skills = sameSkills ? null! : skills!,
            TraderRelations = RemoveUnchanged(change.TraderRelations, traders, (current, previous) =>
                current.SalesSum == previous.SalesSum && current.Loyalty == previous.Loyalty &&
                current.Standing == previous.Standing && current.Unlocked == previous.Unlocked &&
                current.Disabled == previous.Disabled && IsEmpty(current.ExtensionData)),
            MoneyTransferLimitData = json.Serialize(change.MoneyTransferLimitData, false) == transferLimit
                ? null : change.MoneyTransferLimitData,
            Production = explicitSections.Production ? change.Production :
                RemoveUnchanged(change.Production, productions, (current, previous) =>
                    current?.Progress is not > 0 && current?.AvailableForFinish != true && current?.SptIsComplete != true &&
                    json.Serialize(current, false) == previous),
            Improvements = explicitSections.Improvements ? change.Improvements :
                RemoveUnchanged(change.Improvements, improvements, (current, previous) => json.Serialize(current, false) == previous),
            Items = HasItems(change.Items) ? change.Items : null,
            Quests = IsEmpty(change.Quests) ? null : change.Quests,
            QuestsStatus = IsEmpty(change.QuestsStatus) ? null : change.QuestsStatus,
            RagFairOffers = IsEmpty(change.RagFairOffers) ? null : change.RagFairOffers,
            WeaponBuilds = IsEmpty(change.WeaponBuilds) ? null : change.WeaponBuilds,
            EquipmentBuilds = IsEmpty(change.EquipmentBuilds) ? null : change.EquipmentBuilds,
            ChangedHideoutStashes = IsEmpty(change.ChangedHideoutStashes) ? null : change.ChangedHideoutStashes
        };
    }

    internal static bool HasPayload(ProfileChange change) =>
        change.Experience != null || change.Health != null || change.Skills != null || change.Items != null ||
        change.MoneyTransferLimitData != null || !IsEmpty(change.TraderRelations) || !IsEmpty(change.Quests) ||
        !IsEmpty(change.QuestsStatus) || change.RepeatableQuests != null || !IsEmpty(change.RagFairOffers) ||
        !IsEmpty(change.WeaponBuilds) || !IsEmpty(change.EquipmentBuilds) || !IsEmpty(change.Production) ||
        !IsEmpty(change.Improvements) || change.RecipeUnlocked != null || !IsEmpty(change.ChangedHideoutStashes) ||
        !IsEmpty(change.ExtensionData);

    private static bool HasItems(ItemChanges? items) => items != null &&
        (!IsEmpty(items.NewItems) || !IsEmpty(items.ChangedItems) || !IsEmpty(items.DeletedItems) || !IsEmpty(items.ExtensionData));

    private static Dictionary<MongoId, string?> Snapshot<T>(Dictionary<MongoId, T>? values, JsonUtil json) =>
        values?.ToDictionary(pair => pair.Key, pair => json.Serialize(pair.Value, false)) ?? [];

    private static Dictionary<MongoId, T>? RemoveUnchanged<T, TPrevious>(Dictionary<MongoId, T>? values,
        Dictionary<MongoId, TPrevious> previous, Func<T, TPrevious, bool> isSame)
    {
        if (values == null || values.Count == 0)
            return null;

        Dictionary<MongoId, T> changes = [];
        foreach (var (id, value) in values)
        {
            if (!previous.TryGetValue(id, out var prior) || !isSame(value, prior))
                changes.Add(id, value);
        }

        return changes.Count == 0 ? null : changes;
    }

    private static bool IsEmpty<T>(IEnumerable<T>? values) => values == null || !values.Any();
}
