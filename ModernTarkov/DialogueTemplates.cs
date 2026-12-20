using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using EFT.Dialogs;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ModernTarkov
{
    internal static class DialogueTemplates
    {
        // Menu rebuilds can replace the backend object. This server-wide table can survive those rebuilds.
        private static readonly ConcurrentDictionary<Uri, CacheEntry> Servers = new ConcurrentDictionary<Uri, CacheEntry>();
        private static readonly AsyncLocal<(Uri Endpoint, string Version)> ActiveRequest = new AsyncLocal<(Uri, string)>();

        [HarmonyPatch]
        internal static class RequestPatch
        {
            private static MethodBase TargetMethod()
            {
                var request = AccessTools.DeclaredMethod(typeof(Class308), nameof(Class308.GetTraderDialogs));
                return AccessTools.DeclaredMethod(request.GetCustomAttribute<AsyncStateMachineAttribute>().StateMachineType, "MoveNext");
            }

            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                var code = instructions.ToList();
                var request = code.Single(instruction => instruction.opcode == OpCodes.Call &&
                    instruction.operand is MethodInfo method && method.DeclaringType == typeof(Class304) &&
                    method.Name == nameof(Class304.method_3) && method.IsGenericMethod &&
                    method.GetGenericArguments()[0] == typeof(TraderDialogsDTO));
                request.operand = AccessTools.DeclaredMethod(typeof(DialogueTemplates), nameof(Read));
                return code;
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
                    Uri.Compare(endpoint, actual, UriComponents.HttpRequestUrl, UriFormat.UriEscaped,
                        StringComparison.Ordinal) == 0)
                    ClientVersionPatch.TryAddHeader(Feature.Dialogue, actual, __result, DialogueProtocol.VersionHeader, version);
            }
        }

        private static async Task<TraderDialogsDTO> Read(Class304 backend, LegacyParamsStruct request)
        {
            if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var endpoint) ||
                !ClientVersionPatch.IsEnabled(Feature.Dialogue, endpoint))
                return await backend.method_3<TraderDialogsDTO>(request);

            var entry = Servers.GetOrAdd(endpoint, _ => new CacheEntry());
            await entry.Gate.WaitAsync();
            try
            {
                var previous = ActiveRequest.Value;
                ActiveRequest.Value = (endpoint, entry.Version ?? DialogueProtocol.ColdRequest);
                JObject body;
                try { body = await backend.method_3<JObject>(request); }
                finally { ActiveRequest.Value = previous; }

                if (body == null)
                    return null;
                if (body[DialogueProtocol.VersionField] == null)
                    return await Task.Run(() => Parse(body.ToString(Formatting.None)));

                var version = body.Value<string>(DialogueProtocol.VersionField);
                if (body.Value<bool?>(DialogueProtocol.UnchangedField) == true && version == entry.Version && entry.Json != null)
                    return await Task.Run(() => Parse(entry.Json));

                if (version?.Length == 64 && body[DialogueProtocol.TemplatesField] is JObject templates &&
                    templates["elements"] is JArray)
                {
                    var (json, decoded) = await Task.Run(() =>
                    {
                        var snapshot = templates.ToString(Formatting.None);
                        return (snapshot, Parse(snapshot));
                    });
                    if (decoded != null)
                    {
                        entry.Version = version;
                        entry.Json = json;
                    }
                    return decoded;
                }

                // Keep the normal game request as recovery for an unrecognized acknowledgement.
                return await backend.method_3<TraderDialogsDTO>(request);
            }
            finally { entry.Gate.Release(); }
        }

        private static TraderDialogsDTO Parse(string json) => JsonParserClass.ParseJsonTo<TraderDialogsDTO>(json);

        private sealed class CacheEntry
        {
            internal readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);
            internal string Version;
            internal string Json;
        }
    }
}
