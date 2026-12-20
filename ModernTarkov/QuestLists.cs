using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ModernTarkov
{
    internal static class QuestLists
    {
        private static readonly ConditionalWeakTable<Class304, ConcurrentDictionary<(Uri, string), CacheEntry>> Sessions =
            new ConditionalWeakTable<Class304, ConcurrentDictionary<(Uri, string), CacheEntry>>();
        private static readonly AsyncLocal<(Uri Endpoint, string Version)> ActiveRequest =
            new AsyncLocal<(Uri, string)>();

        [HarmonyPatch]
        internal static class RequestPatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.DeclaredMethod(typeof(Class308), nameof(Class308.RequestQuestsTemplates));
                yield return AccessTools.DeclaredMethod(typeof(Class308), nameof(Class308.GetDailyQuests));
            }

            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> source, MethodBase __originalMethod)
            {
                var instructions = new List<CodeInstruction>(source);
                var replacements = 0;
                foreach (var instruction in instructions)
                {
                    if (instruction.opcode != OpCodes.Call || !(instruction.operand is MethodInfo request) ||
                        request.DeclaringType != typeof(Class304) || request.Name != nameof(Class304.method_3) ||
                        !request.IsGenericMethod)
                        continue;

                    var resultType = request.GetGenericArguments()[0];
                    if (resultType != typeof(List<RawQuestClass>) && resultType != typeof(DailyQuestClass[]))
                        continue;

                    instruction.operand = AccessTools.DeclaredMethod(typeof(QuestLists), nameof(Read)).MakeGenericMethod(resultType);
                    replacements++;
                }

                if (replacements != 1)
                    throw new InvalidOperationException($"Unexpected quest request implementation in {__originalMethod.Name}.");
                return instructions;
            }
        }

        [HarmonyPatch(typeof(DataHandlerClass), "method_3", typeof(Class312))]
        internal static class HeaderPatch
        {
            private static void Postfix(Class312 __0, Dictionary<string, string> __result)
            {
                var (endpoint, version) = ActiveRequest.Value;
                if (endpoint != null && __result != null &&
                    Uri.TryCreate(__0.CurSelectedURLFull, UriKind.Absolute, out var actual) &&
                    Uri.Compare(actual, endpoint, UriComponents.HttpRequestUrl, UriFormat.UriEscaped,
                        StringComparison.Ordinal) == 0)
                    ClientVersionPatch.TryAddHeader(Feature.Quests, actual, __result, QuestListProtocol.VersionHeader, version);
            }
        }

        private static async Task<T> Read<T>(Class304 backend, LegacyParamsStruct request)
        {
            if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var endpoint) ||
                !ClientVersionPatch.IsEnabled(Feature.Quests, endpoint))
                return await backend.method_3<T>(request);

            var key = (endpoint, request.Params == null ? string.Empty : JsonConvert.SerializeObject(request.Params));
            var cache = Sessions.GetValue(backend, _ => new ConcurrentDictionary<(Uri, string), CacheEntry>());
            var entry = cache.GetOrAdd(key, _ => new CacheEntry());
            await entry.Gate.WaitAsync();
            try
            {
                var previous = ActiveRequest.Value;
                ActiveRequest.Value = (endpoint, entry.Version ?? QuestListProtocol.ColdRequest);
                JToken response;
                try { response = await backend.method_3<JToken>(request); }
                finally { ActiveRequest.Value = previous; }

                if (response is JArray legacy)
                    return await Task.Run(() => Parse<T>(legacy.ToString(Formatting.None)));
                if (response == null || response.Type == JTokenType.Null)
                    return default;

                if (response is JObject body && body.Value<string>(QuestListProtocol.VersionField) is string version &&
                    version.Length == 64)
                {
                    if (body.Value<bool?>(QuestListProtocol.UnchangedField) == true &&
                        version == entry.Version && entry.Json != null)
                        return await Task.Run(() => Parse<T>(entry.Json));

                    if (body[QuestListProtocol.ListField] is JArray quests)
                    {
                        var (json, result) = await Task.Run(() =>
                        {
                            var snapshot = quests.ToString(Formatting.None);
                            return (snapshot, Parse<T>(snapshot));
                        });
                        entry.Json = json;
                        entry.Version = version;
                        return result;
                    }
                }

                return await backend.method_3<T>(request);
            }
            finally { entry.Gate.Release(); }
        }

        private static T Parse<T>(string json) => JsonParserClass.ParseJsonTo<T>(json);

        private sealed class CacheEntry
        {
            internal readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);
            internal string Version;
            internal string Json;
        }
    }
}
