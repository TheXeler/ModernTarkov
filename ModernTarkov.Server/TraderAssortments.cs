using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HarmonyLib;
using Microsoft.AspNetCore.Http;
using SPTarkov.Server.Core.Callbacks;
using SPTarkov.Server.Core.Servers.Http;

namespace ModernTarkov.Server;

internal static class TraderAssortments
{
    private static readonly AsyncLocal<string?> RequestedVersion = new();

    internal static void Install(Harmony harmony)
    {
        var handle = ProtocolNegotiation.HttpHandler;
        var getAssort = AccessTools.DeclaredMethod(typeof(TraderCallbacks), nameof(TraderCallbacks.GetAssort));
        harmony.Patch(handle, new HarmonyMethod(typeof(TraderAssortments), nameof(BeginRequest)),
            finalizer: new HarmonyMethod(typeof(TraderAssortments), nameof(EndRequest)));
        harmony.Patch(getAssort, postfix: new HarmonyMethod(typeof(TraderAssortments), nameof(ApplyCondition)));
    }

    private static void BeginRequest(HttpContext __1, out string? __state)
    {
        __state = RequestedVersion.Value;
        var request = __1.Request;
        RequestedVersion.Value = request.Path.Value?.StartsWith(AssortProtocol.PathPrefix, StringComparison.Ordinal) == true &&
                                 request.Headers.TryGetValue(AssortProtocol.VersionHeader, out var header) &&
                                 header.Count == 1 && (header[0] == AssortProtocol.ColdRequest || header[0]?.Length == 64) &&
                                 ProtocolNegotiation.AcceptsOptimizedResponses(request, Feature.Assortments)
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
            !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return response;

        var details = data.EnumerateObject().Where(field => !field.NameEquals(AssortProtocol.ResupplyField) &&
            !field.NameEquals(AssortProtocol.VersionField) && !field.NameEquals(AssortProtocol.UnchangedField)).ToArray();
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var field in details)
                field.WriteTo(writer);
            writer.WriteEndObject();
        }

        var version = Convert.ToHexString(SHA256.HashData(buffer.WrittenSpan));
        var unchanged = string.Equals(version, requested, StringComparison.Ordinal);
        buffer.Clear();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var field in root.EnumerateObject())
            {
                if (!field.NameEquals("data"))
                    field.WriteTo(writer);
            }

            writer.WriteStartObject("data");
            writer.WriteString(AssortProtocol.VersionField, version);
            if (data.TryGetProperty(AssortProtocol.ResupplyField, out var resupply))
            {
                writer.WritePropertyName(AssortProtocol.ResupplyField);
                resupply.WriteTo(writer);
            }

            if (unchanged)
                writer.WriteBoolean(AssortProtocol.UnchangedField, true);
            else
            {
                foreach (var field in details)
                    field.WriteTo(writer);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
