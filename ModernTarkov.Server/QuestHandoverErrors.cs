using System.Reflection.Emit;
using HarmonyLib;
using SPTarkov.Server.Core.Controllers;

namespace ModernTarkov.Server;

internal static class QuestHandoverErrors
{
    internal static void Install(Harmony harmony)
    {
        var original = AccessTools.DeclaredMethod(typeof(QuestController), "ShowQuestItemHandoverMatchError") ??
                       throw new MissingMethodException(typeof(QuestController).FullName, "ShowQuestItemHandoverMatchError");
        harmony.Patch(original, transpiler: new HarmonyMethod(typeof(QuestHandoverErrors), nameof(FixMissingTemplateId)));
    }

    private static IEnumerable<CodeInstruction> FixMissingTemplateId(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var missingTemplate = code.SingleOrDefault(instruction => instruction.opcode == OpCodes.Ldstr &&
                                                               Equals(instruction.operand, "UNKNOWN"));
        // SPT converts this diagnostic placeholder to MongoId before appending its normal warning.
        if (missingTemplate != null)
            missingTemplate.operand = "000000000000000000000000";
        return code;
    }
}
