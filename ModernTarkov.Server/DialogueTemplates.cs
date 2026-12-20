using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HarmonyLib;
using Microsoft.AspNetCore.Http;
using SPTarkov.Server.Core.Callbacks;
using SPTarkov.Server.Core.Servers.Http;
#if SPT41
using SPTarkov.Server.Core.Models.Spt.Servers;
#endif

namespace ModernTarkov.Server;

internal static class DialogueTemplates
{
    private static readonly AsyncLocal<string?> RequestedVersion = new();

    private static SPTarkov.Server.Core.Utils.JsonUtil serializer = null!;

    internal static void Install(Harmony harmony, SPTarkov.Server.Core.Utils.JsonUtil json)
    {
        serializer = json;
        var handle = ProtocolNegotiation.HttpHandler;
        harmony.Patch(handle, new HarmonyMethod(typeof(DialogueTemplates), nameof(BeginRequest)),
            finalizer: new HarmonyMethod(typeof(DialogueTemplates), nameof(EndRequest)));

        var dialogue = AccessTools.DeclaredMethod(typeof(DataCallbacks), nameof(DataCallbacks.GetDialogue));
        harmony.Patch(dialogue, postfix: new HarmonyMethod(typeof(DialogueTemplates), nameof(ApplyCondition)));
    }

    private static void BeginRequest(HttpContext __1, out string? __state)
    {
        __state = RequestedVersion.Value;
        var request = __1.Request;
        RequestedVersion.Value = string.Equals(request.Path.Value, DialogueProtocol.Path, StringComparison.Ordinal) &&
                                 request.Headers.TryGetValue(DialogueProtocol.VersionHeader, out var value) &&
                                 value.Count == 1 && (value[0] == DialogueProtocol.ColdRequest || value[0]?.Length == 64) &&
                                 ProtocolNegotiation.AcceptsOptimizedResponses(request, Feature.Dialogue)
            ? value[0] : null;
    }

    private static void EndRequest(string? __state) => RequestedVersion.Value = __state;

#if SPT41
    private static void ApplyCondition(ref ValueTask<StreamedJsonBody> __result)
    {
        if (RequestedVersion.Value is { } requested)
            __result = WrapStream(__result, requested);
    }

    private static async ValueTask<StreamedJsonBody> WrapStream(ValueTask<StreamedJsonBody> pending, string requested)
    {
        var body = await pending.ConfigureAwait(false);
        try
        {
            var original = serializer.Serialize(body.Payload);
            if (original == null) return body;
            var transformed = BuildResponse(original, requested);
            if (transformed == original) return body;
            return new(JsonSerializer.Deserialize<JsonElement>(transformed)) { ExtensionData = body.ExtensionData };
        }
        catch (JsonException) { return body; }
    }
#else
    private static void ApplyCondition(ref ValueTask<string> __result)
    {
        if (RequestedVersion.Value is { } requested)
            __result = WrapResponse(__result, requested);
    }

    private static async ValueTask<string> WrapResponse(ValueTask<string> pending, string requested)
    {
        var response = await pending.ConfigureAwait(false);
        try { return BuildResponse(response, requested); }
        catch (JsonException) { return response; }
    }

#endif
    internal static string BuildResponse(string response, string requested)
    {
        var utf8 = Encoding.UTF8.GetBytes(response);
        using var document = JsonDocument.Parse(utf8);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("err", out var error) ||
            error.ValueKind != JsonValueKind.Number || !error.TryGetInt32(out var status) || status != 0 ||
            !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("elements", out var elements) || elements.ValueKind != JsonValueKind.Array)
            return response;

        // Hash the actual response so replacements by server mods or a reload also invalidate the cache.
        var version = Convert.ToHexString(SHA256.HashData(utf8));
        var unchanged = string.Equals(version, requested, StringComparison.Ordinal);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var field in root.EnumerateObject())
            {
                if (!field.NameEquals("data"))
                    field.WriteTo(writer);
            }
            writer.WriteStartObject("data");
            writer.WriteString(DialogueProtocol.VersionField, version);
            if (unchanged)
                writer.WriteBoolean(DialogueProtocol.UnchangedField, true);
            else
            {
                writer.WritePropertyName(DialogueProtocol.TemplatesField);
                writer.WriteRawValue(data.GetRawText(), skipInputValidation: true);
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
