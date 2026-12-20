using System;
using System.Globalization;
using System.IO;
using BepInEx.Logging;
using HarmonyLib;
using Newtonsoft.Json;

namespace ModernTarkov
{
    internal static class GlobalsResponse
    {
        private const string ResetPath = "data." + GlobalsProtocol.ConfigField + "." + GlobalsProtocol.ResetField;
        private static ManualLogSource log;

        internal static void Install(Harmony harmony, ManualLogSource logger)
        {
            log = logger;
            var method = AccessTools.DeclaredMethod(typeof(DataHandlerClass), "method_5", new[] { typeof(Class312), typeof(GClass650) });
            if (method?.ReturnType != typeof(string))
                throw new MissingMethodException(typeof(DataHandlerClass).FullName, "method_5");

            harmony.Patch(method, postfix: new HarmonyMethod(typeof(GlobalsResponse), nameof(Postfix)));
            ClientVersionPatch.Register(Feature.GlobalsIntegral);
        }

        private static void Postfix(Class312 __0, GClass650 __1, ref string __result)
        {
            if (__1.responseCode == 200 && !string.IsNullOrEmpty(__result) &&
                Uri.TryCreate(__0.CurSelectedURLFull, UriKind.Absolute, out var url) &&
                url.AbsolutePath.EndsWith(GlobalsProtocol.Path, StringComparison.Ordinal) &&
                !ClientVersionPatch.IsEnabled(Feature.GlobalsIntegral, url))
                __result = Normalize(__result, message => log.LogWarning(message));
        }

        internal static string Normalize(string response, Action<string> warn)
        {
            try
            {
                using var input = new StringReader(response);
                using var reader = new JsonTextReader(input) { DateParseHandling = DateParseHandling.None };
                var statusOk = false;
                var complete = false;
                var found = false;
                var valid = false;
                var alreadyIntegral = false;
                var start = 0;
                var end = 0;
                var rounded = 0;
                while (reader.Read())
                {
                    if (reader.TokenType == JsonToken.EndObject && reader.Depth == 0)
                        complete = true;
                    if (reader.Path == "err" && reader.TokenType != JsonToken.PropertyName)
                        statusOk = reader.TokenType == JsonToken.Integer && Equals(reader.Value, 0L);

                    if (reader.TokenType != JsonToken.PropertyName || reader.Path != ResetPath)
                        continue;
                    if (found)
                    {
                        warn("Duplicate config.SkillFatigueReset in /client/globals.");
                        return response;
                    }

                    found = true;
                    start = Offset(response, reader.LineNumber, reader.LinePosition);
                    if (!reader.Read())
                        break;
                    end = Offset(response, reader.LineNumber, reader.LinePosition);
                    while (start < end && char.IsWhiteSpace(response[start]))
                        start++;
                    if (start < end && (reader.TokenType == JsonToken.Integer || reader.TokenType == JsonToken.Float ||
                                        reader.TokenType == JsonToken.String))
                    {
                        var raw = response.Substring(start, end - start);
                        var number = reader.TokenType == JsonToken.String && raw[0] == '"' ? reader.Value as string : raw;
                        alreadyIntegral = reader.TokenType == JsonToken.Integer &&
                                          int.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _);
                        valid = alreadyIntegral ||
                                (double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
                                 GlobalsProtocol.TryRoundReset(value, out rounded));
                    }
                }

                if (!statusOk || !found)
                    return response;
                if (!complete)
                {
                    warn("Incomplete /client/globals JSON response.");
                    return response;
                }
                if (!valid)
                {
                    warn("Cannot normalize /client/globals SkillFatigueReset to Int32.");
                    return response;
                }

                // Replace only the value token so unrelated JSON numbers keep their original precision.
                return alreadyIntegral
                    ? response
                    : response.Substring(0, start) + rounded.ToString(CultureInfo.InvariantCulture) + response.Substring(end);
            }
            catch (JsonReaderException exception)
            {
                warn($"Could not read /client/globals for SkillFatigueReset normalization: {exception.Message}");
                return response;
            }
        }

        private static int Offset(string response, int line, int column)
        {
            var offset = 0;
            for (var current = 1; current < line; current++)
            {
                while (response[offset] != '\r' && response[offset] != '\n')
                    offset++;
                if (response[offset++] == '\r' && offset < response.Length && response[offset] == '\n')
                    offset++;
            }
            return offset + column;
        }
    }
}
