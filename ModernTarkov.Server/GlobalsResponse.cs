using System.Reflection.Emit;
using System.Text.Json;
using System.Text.Json.Nodes;
using HarmonyLib;
using SPTarkov.Server.Core.Callbacks;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Utils;
#if SPT41
using SPTarkov.Server.Core.Models.Spt.Servers;
using Globals = SPTarkov.Server.Core.Models.Spt.Tables.GlobalTable;
#endif

namespace ModernTarkov.Server;

internal static class GlobalsResponse
{
    private static Action<string> warn = null!;

    internal static void Install(Harmony harmony, Action<string> warning)
    {
        warn = warning;
        var callback = AccessTools.DeclaredMethod(typeof(DataCallbacks), nameof(DataCallbacks.GetGlobals),
            [typeof(string), typeof(EmptyRequestData), typeof(MongoId)])
            ?? throw new MissingMethodException(nameof(DataCallbacks.GetGlobals));
        harmony.Patch(callback, transpiler: new HarmonyMethod(typeof(GlobalsResponse), nameof(ReplaceBodyWriter)));
    }

    private static IEnumerable<CodeInstruction> ReplaceBodyWriter(IEnumerable<CodeInstruction> instructions)
    {
#if SPT41
        const string bodyWriter = nameof(HttpResponseUtil.GetStreamedBody);
#else
        const string bodyWriter = nameof(HttpResponseUtil.GetBody);
#endif
        var original = AccessTools.DeclaredMethod(typeof(HttpResponseUtil), bodyWriter, generics: [typeof(Globals)])
            ?? throw new MissingMethodException(typeof(HttpResponseUtil).FullName, bodyWriter);
        var replacement = AccessTools.DeclaredMethod(typeof(GlobalsResponse), nameof(WriteBody));
        var code = instructions.ToList();
        var call = code.Single(instruction => instruction.Calls(original));
        call.opcode = OpCodes.Call;
        call.operand = replacement;
        return code;
    }

#if SPT41
    private static StreamedJsonBody WriteBody(HttpResponseUtil response, Globals globals, BackendErrorCodes error, string? message)
    {
        return CreateSnapshot(globals) is { } snapshot
            ? response.GetStreamedBody(snapshot, error, message)
            : response.GetStreamedBody(globals, error, message);
    }
#else
    private static string WriteBody(HttpResponseUtil response, Globals globals, BackendErrorCodes error, string? message, bool sanitize)
    {
        return CreateSnapshot(globals) is { } snapshot
            ? response.GetBody(snapshot, error, message, sanitize)
            : response.GetBody(globals, error, message, sanitize);
    }
#endif

    private static JsonObject? CreateSnapshot(Globals globals)
    {
        if (globals?.Configuration is not { } configuration)
            return null;

        var value = configuration.SkillFatigueReset;
        if (!GlobalsProtocol.TryRoundReset(value, out var rounded))
        {
            warn("Cannot normalize /client/globals SkillFatigueReset to Int32.");
            return null;
        }
        if (value == rounded)
            return null;

        try
        {
            var snapshot = JsonSerializer.SerializeToNode(globals, JsonUtil.JsonSerializerOptionsNoIndent) as JsonObject;
            if (snapshot?[GlobalsProtocol.ConfigField] is JsonObject config && config.ContainsKey(GlobalsProtocol.ResetField))
            {
                config[GlobalsProtocol.ResetField] = rounded;
                return snapshot;
            }
            warn("Could not find config.SkillFatigueReset in the /client/globals response snapshot.");
        }
        catch (JsonException exception)
        {
            warn($"Could not prepare the /client/globals response snapshot: {exception.Message}");
        }
        return null;
    }
}
