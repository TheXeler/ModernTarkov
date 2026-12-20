using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using EFT.UI;
using HarmonyLib;
using UnityEngine;

namespace ModernTarkov
{
    [HarmonyPatch(typeof(NotesTask), nameof(NotesTask.Close))]
    internal static class TaskScreenClosePatch
    {
        private static readonly FieldInfo DescriptionField =
            AccessTools.Field(typeof(NotesTask), "notesTaskDescriptionShort_0");

        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var getTransform = AccessTools.PropertyGetter(typeof(Component), nameof(Component.transform));
            var isChildOf = AccessTools.Method(typeof(Transform), nameof(Transform.IsChildOf));

            // Follow the existing skip branch so the progress view and task row still close.
            if (code.Count < 7 || code[0].opcode != OpCodes.Ldarg_0 ||
                !code[1].LoadsField(DescriptionField) || !code[2].Calls(getTransform) ||
                code[3].opcode != OpCodes.Ldarg_0 || !code[4].Calls(getTransform) ||
                !code[5].Calls(isChildOf) ||
                (code[6].opcode != OpCodes.Brfalse && code[6].opcode != OpCodes.Brfalse_S) ||
                !(code[6].operand is Label skipDescription))
            {
                throw new InvalidOperationException("The game version has an unexpected NotesTask.Close implementation.");
            }

            code.InsertRange(0, new[]
            {
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldfld, DescriptionField),
                CodeInstruction.Call(typeof(TaskScreenClosePatch), nameof(HasDescription)),
                new CodeInstruction(OpCodes.Brfalse, skipDescription)
            });
            return code;
        }

        private static bool HasDescription(NotesTaskDescriptionShort description)
        {
            return description != null;
        }
    }
}
