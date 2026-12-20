using System.Security.Cryptography;
using System.Text;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.ItemEvent;
using SPTarkov.Server.Core.Utils;

namespace ModernTarkov.Server;

internal sealed class TradeRepairSkills
{
    private readonly SkillSnapshot before;
    private readonly string offeredVersion;

    internal TradeRepairSkills(Skills? skills, string offeredVersion, JsonUtil json)
    {
        before = new SkillSnapshot(skills, json);
        this.offeredVersion = offeredVersion;
    }

    internal ProfileChange Attach(ProfileChange delta, Skills skills, JsonUtil json)
    {
        var after = new SkillSnapshot(skills, json);
        var canUseDelta = offeredVersion == before.Version &&
                          before.Common.Select(entry => entry.Id).SequenceEqual(after.Common.Select(entry => entry.Id)) &&
                          before.Mastery.Select(entry => entry.Id).SequenceEqual(after.Mastery.Select(entry => entry.Id), StringComparer.Ordinal);
        if (canUseDelta && after.Version == before.Version)
            return delta;

        var metadata = delta.ExtensionData ?? [];
        metadata[TradeRepairProtocol.VersionField] = after.Version;
        if (canUseDelta)
        {
            var commonIndices = ChangedIndices(before.CommonJson, after.CommonJson);
            var masteringIndices = ChangedIndices(before.MasteryJson, after.MasteryJson);
            metadata[TradeRepairProtocol.BaseField] = before.Version;
            metadata[TradeRepairProtocol.CommonIndices] = commonIndices;
            metadata[TradeRepairProtocol.MasteringIndices] = masteringIndices;
            skills = skills with
            {
                Common = commonIndices.Select(index => after.Common[index]).ToArray(),
                Mastering = masteringIndices.Select(index => after.Mastery[index]).ToArray()
            };
        }

        return delta with { Skills = skills, ExtensionData = metadata };
    }

    private static int[] ChangedIndices(string?[] before, string?[] after) =>
        Enumerable.Range(0, after.Length)
            .Where(index => before[index] != after[index]).ToArray();

    private sealed class SkillSnapshot
    {
        internal readonly CommonSkill[] Common;
        internal readonly MasterySkill[] Mastery;
        internal readonly string?[] CommonJson;
        internal readonly string?[] MasteryJson;
        internal readonly string Version;

        internal SkillSnapshot(Skills? skills, JsonUtil json)
        {
            Common = skills?.Common?.ToArray() ?? [];
            Mastery = skills?.Mastering?.ToArray() ?? [];
            CommonJson = Common.Select(entry => json.Serialize(entry, false)).ToArray();
            MasteryJson = Mastery.Select(entry => json.Serialize(entry, false)).ToArray();

            // The version covers the entire skill block so a partial update can be used only with its exact base.
            var content = json.Serialize(new { Common, Mastering = Mastery }, false) ?? string.Empty;
            Version = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        }
    }
}
