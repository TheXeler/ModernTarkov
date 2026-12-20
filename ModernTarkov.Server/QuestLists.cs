using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HarmonyLib;
using Microsoft.AspNetCore.Http;
using SPTarkov.Server.Core.Callbacks;
using SPTarkov.Server.Core.Servers.Http;

namespace ModernTarkov.Server;

internal static class QuestLists
{
    private static readonly AsyncLocal<string?> RequestedVersion = new();

    internal static void Install(Harmony harmony)
    {
        var handle = ProtocolNegotiation.HttpHandler;
        harmony.Patch(handle, new HarmonyMethod(typeof(QuestLists), nameof(BeginRequest)),
            finalizer: new HarmonyMethod(typeof(QuestLists), nameof(EndRequest)));

        var condition = new HarmonyMethod(typeof(QuestLists), nameof(ApplyCondition));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(QuestCallbacks), nameof(QuestCallbacks.ListQuests)), postfix: condition);
        harmony.Patch(AccessTools.DeclaredMethod(typeof(QuestCallbacks), nameof(QuestCallbacks.ActivityPeriods)), postfix: condition);
    }

    private static void BeginRequest(HttpContext __1, out string? __state)
    {
        __state = RequestedVersion.Value;
        var request = __1.Request;
        RequestedVersion.Value = request.Path.Value is { } path && QuestListProtocol.IsRoute(path) &&
                                 request.Headers.TryGetValue(QuestListProtocol.VersionHeader, out var header) &&
                                 header.Count == 1 && (header[0] == QuestListProtocol.ColdRequest || header[0]?.Length == 64) &&
                                 ProtocolNegotiation.AcceptsOptimizedResponses(request, Feature.Quests)
            ? header[0] : null;
    }

    private static void EndRequest(string? __state) => RequestedVersion.Value = __state;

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

    internal static string BuildResponse(string response, string requested)
    {
        using var document = JsonDocument.Parse(response);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("err", out var error) ||
            error.ValueKind != JsonValueKind.Number || !error.TryGetInt32(out var status) || status != 0 ||
            !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return response;

        var json = Encoding.UTF8.GetBytes(data.GetRawText());
        var version = Convert.ToHexString(SHA256.HashData(json));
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
            writer.WriteString(QuestListProtocol.VersionField, version);
            if (unchanged)
                writer.WriteBoolean(QuestListProtocol.UnchangedField, true);
            else
            {
                writer.WritePropertyName(QuestListProtocol.ListField);
                writer.WriteRawValue(json, skipInputValidation: true);
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
