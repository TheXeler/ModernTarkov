using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;

namespace ModernTarkov
{
    [HarmonyPatch]
    internal static class QuestHandoverProgress
    {
        private static readonly ConditionalWeakTable<GClass1433[], Progress> Confirmed =
            new ConditionalWeakTable<GClass1433[], Progress>();

        private static MethodBase TargetMethod()
        {
            var method = AccessTools.DeclaredMethod(typeof(LocalQuestControllerClass), "HandoverItem");
            var stateMachine = method.GetCustomAttribute<AsyncStateMachineAttribute>().StateMachineType;
            return AccessTools.DeclaredMethod(stateMachine, "MoveNext");
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var code = instructions.ToList();
            var setter = AccessTools.PropertySetter(typeof(TaskConditionCounterClass), nameof(TaskConditionCounterClass.Value));
            var items = original.DeclaringType.GetFields(AccessTools.all)
                .Single(field => field.FieldType == typeof(GClass1433[]));
            var write = code.Single(instruction => instruction.Calls(setter));
            var index = code.IndexOf(write);
            write.opcode = OpCodes.Ldarg_0;
            write.operand = null;
            code.InsertRange(index + 1, new[]
            {
                new CodeInstruction(OpCodes.Ldfld, items),
                new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(QuestHandoverProgress), nameof(SetProgress)))
            });
            return code;
        }

        internal static void Confirm(GClass1433[] items, int value)
        {
            if (items != null)
                Confirmed.GetOrCreateValue(items).Value = value;
        }

        private static void SetProgress(TaskConditionCounterClass counter, int localValue, GClass1433[] items)
        {
            if (items != null && Confirmed.TryGetValue(items, out var progress))
            {
                Confirmed.Remove(items);
                localValue = progress.Value;
            }
            counter.Value = localValue;
        }

        private sealed class Progress
        {
            public Progress() { }
            internal int Value;
        }
    }
}
