using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Comfort.Common;
using EFT;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using QueueData = ProfileEndpointFactoryAbstractClass.QueueData;
using HandoverCommand = Class64<string, string, string, GClass1433[]>;

namespace ModernTarkov
{
    internal static class TradeRepairSkills
    {
        private static readonly ConditionalWeakTable<ProfileEndpointFactoryAbstractClass, SkillCache> Sessions =
            new ConditionalWeakTable<ProfileEndpointFactoryAbstractClass, SkillCache>();
        private static readonly AsyncLocal<(Uri Endpoint, string Version, bool QuestProgress)> ActiveRequest =
            new AsyncLocal<(Uri, string, bool)>();
        private static readonly HashSet<Type> TransactionCommands = new HashSet<Type>
        {
            typeof(Class8<,,,,,,>), typeof(Class10<,,,,>), typeof(Class12<,,>),
            typeof(Class14<,,>), typeof(Class50<,>), typeof(Class57<,,>), typeof(Class62<,,,>), typeof(Class63<,,>)
        };

        [HarmonyPatch(typeof(ProfileEndpointFactoryAbstractClass), "method_16")]
        internal static class QueuePatch
        {
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> source)
            {
                var instructions = new List<CodeInstruction>(source);
                var calls = instructions.Where(instruction => instruction.opcode == OpCodes.Call &&
                    instruction.operand is MethodInfo method && method.DeclaringType == typeof(Class304) &&
                    method.Name == nameof(Class304.method_5) && method.IsGenericMethod &&
                    method.GetGenericArguments()[0] == typeof(QueueData)).ToArray();
                if (calls.Length != 1)
                    throw new InvalidOperationException("Unexpected item event queue implementation.");

                calls[0].operand = AccessTools.DeclaredMethod(typeof(TradeRepairSkills), nameof(Send));
                return instructions;
            }
        }

        [HarmonyPatch(typeof(DataHandlerClass), "method_3", typeof(Class312))]
        internal static class HeaderPatch
        {
            private static void Postfix(Class312 __0, Dictionary<string, string> __result)
            {
                var (expected, version, questProgress) = ActiveRequest.Value;
                if (expected == null || __result == null ||
                    !Uri.TryCreate(__0.CurSelectedURLFull, UriKind.Absolute, out var actual) ||
                    Uri.Compare(expected, actual, UriComponents.HttpRequestUrl, UriFormat.UriEscaped,
                        StringComparison.Ordinal) != 0)
                    return;

                if (!ClientVersionPatch.TryAddHeader(Feature.Receipts, actual, __result, TradeRepairProtocol.ReceiptHeader, "2"))
                    return;
                if (version != null && ClientVersionPatch.IsEnabled(Feature.Skills, actual))
                    __result[TradeRepairProtocol.SkillsHeader] = version;
                if (questProgress && ClientVersionPatch.IsEnabled(Feature.QuestProgress, actual))
                    __result[TradeRepairProtocol.QuestProgressHeader] = "1";
            }
        }

        private static Task Send(ProfileEndpointFactoryAbstractClass backend, LegacyParamsStruct request,
            Callback<QueueData> onFinished)
        {
            if (!(request.Params is Class6<object[], int, int> batch) ||
                !Uri.TryCreate(request.Url, UriKind.Absolute, out var endpoint) || !ClientVersionPatch.IsEnabled(Feature.Receipts, endpoint))
                return backend.method_5(request, onFinished);

            var skills = false;
            var allowSkills = ClientVersionPatch.IsEnabled(Feature.Skills, endpoint);
            var allowProgress = ClientVersionPatch.IsEnabled(Feature.QuestProgress, endpoint);
            List<HandoverCommand> handovers = null;
            foreach (var command in batch.data)
            {
                if (allowProgress && command is HandoverCommand handover)
                    (handovers ??= new List<HandoverCommand>()).Add(handover);
                else if (allowSkills && !skills)
                    skills = UsesSkillVersion(command);
            }
            if ((!skills && handovers == null) || backend.Profile?.ProfileId == null)
                return backend.method_5(request, onFinished);

            return SendTransaction(backend, request, endpoint, backend.Profile, onFinished, skills,
                handovers ?? (IReadOnlyList<HandoverCommand>)Array.Empty<HandoverCommand>());
        }

        private static bool UsesSkillVersion(object command)
        {
            var type = command?.GetType();
            return type?.IsGenericType == true && TransactionCommands.Contains(type.GetGenericTypeDefinition()) &&
                   AccessTools.Property(type, "Action")?.GetValue(command) is string action && TradeRepairProtocol.IsAction(action);
        }

        private static async Task SendTransaction(ProfileEndpointFactoryAbstractClass backend, LegacyParamsStruct request,
            Uri endpoint, Profile profile, Callback<QueueData> onFinished, bool skillsRequested, IReadOnlyList<HandoverCommand> handovers)
        {
            var cache = Sessions.GetValue(backend, _ => new SkillCache());
            var cached = cache.Read(profile);
            var previous = ActiveRequest.Value;
            var versionRequested = skillsRequested ? cached?.Version ?? TradeRepairProtocol.ColdRequest : null;
            ActiveRequest.Value = (endpoint, versionRequested, handovers.Count > 0);
            Result<JObject> response;
            try { response = await backend.method_9<JObject>(request); }
            finally { ActiveRequest.Value = previous; }

            if (response.Value == null)
            {
                onFinished?.Invoke(new Result<QueueData>(null, response.Error, response.ErrorCode));
                return;
            }

            var body = response.Value;
            if (response.Succeed && body["profileChanges"] is JObject changes)
            {
                foreach (var field in changes.Properties())
                {
                    if (!(field.Value is JObject change))
                        continue;

                    if (change[TradeRepairProtocol.QuestProgressField] is JObject progress)
                    {
                        foreach (var handover in handovers)
                        {
                            var count = progress[handover.conditionId];
                            if (count?.Type == JTokenType.Integer && int.TryParse(count.ToString(), out var value))
                                QuestHandoverProgress.Confirm(handover.items, value);
                        }
                    }

                    if (!skillsRequested ||
                        !(change[TradeRepairProtocol.VersionField] is JValue versionToken) ||
                        !(versionToken.Value is string version) || version.Length != 64)
                        continue;

                    var baseVersion = change.Value<string>(TradeRepairProtocol.BaseField);
                    var skills = change["skills"] as JObject;
                    var restored = skills == null ? null : baseVersion == null ? (JObject)skills.DeepClone() :
                        cached?.Version == baseVersion ? Merge(cached.Data, skills, change) : null;
                    change["skills"] = restored;
                    cache.Store(profile, restored == null ? null : new SkillTable(version, (JObject)restored.DeepClone()));
                    break;
                }
            }

            var result = await Task.Run(() => JsonParserClass.ParseJsonTo<QueueData>(body.ToString(Formatting.None)));
            onFinished?.Invoke(new Result<QueueData>(result, response.Error, response.ErrorCode));
        }

        private static JObject Merge(JObject baseline, JObject changes, JObject receipt)
        {
            var result = (JObject)baseline.DeepClone();
            foreach (var field in changes.Properties())
            {
                if (field.Name != TradeRepairProtocol.Common && field.Name != TradeRepairProtocol.Mastering)
                    result[field.Name] = field.Value.DeepClone();
            }

            return ApplyRows(result, changes, receipt, TradeRepairProtocol.Common, TradeRepairProtocol.CommonIndices) &&
                   ApplyRows(result, changes, receipt, TradeRepairProtocol.Mastering, TradeRepairProtocol.MasteringIndices)
                ? result : null;
        }

        private static bool ApplyRows(JObject baseline, JObject changes, JObject receipt, string section, string indicesField)
        {
            if (!(receipt[indicesField] is JArray indices) || !(changes[section] is JArray rows) || rows.Count != indices.Count)
                return false;
            if (rows.Count == 0)
                return true;
            if (!(baseline[section] is JArray target))
                return false;

            for (var row = 0; row < indices.Count; row++)
            {
                if (indices[row].Type != JTokenType.Integer || !int.TryParse(indices[row].ToString(), out var index) ||
                    index < 0 || index >= target.Count || !(rows[row] is JObject update) ||
                    !(target[index] is JObject existing) || !JToken.DeepEquals(existing["Id"], update["Id"]))
                    return false;

                target[index] = update.DeepClone();
            }

            return true;
        }

        private sealed class SkillCache
        {
            private Profile profile;
            private SkillTable table;

            internal SkillTable Read(Profile current) => ReferenceEquals(profile, current) ? table : null;

            internal void Store(Profile current, SkillTable value)
            {
                profile = current;
                table = value;
            }
        }

        private sealed class SkillTable
        {
            internal readonly string Version;
            internal readonly JObject Data;

            internal SkillTable(string version, JObject data)
            {
                Version = version;
                Data = data;
            }
        }
    }
}
