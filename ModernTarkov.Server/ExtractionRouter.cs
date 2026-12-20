using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Utils;

namespace ModernTarkov.Server;

[Injectable]
public sealed class ExtractionRouter(JsonUtil json, SaveServer profiles) : StaticRouter(json,
[
    new RouteAction<ExtractionRequest>(VersionProtocol.ExtractionPath,
#if SPT41
        (_, request, session, _, _) =>
#else
        (_, request, session, _) =>
#endif
            new ValueTask<string>(Check(profiles, session, request)))
])
{
    private static readonly HashSet<MongoId> Negotiated = [];
    private static readonly Dictionary<string, (MongoId Session, Guid Raid, long Until)> Hosts = [];

    internal static void Login(MongoId session, bool enabled)
    {
        lock (Negotiated)
        {
            if (enabled) Negotiated.Add(session);
            else
            {
                Negotiated.Remove(session);
                foreach (var key in Hosts.Where(p => p.Value.Session.Equals(session)).Select(p => p.Key).ToArray())
                    Hosts.Remove(key);
            }
        }
    }

    private static string Check(SaveServer profiles, MongoId session, ExtractionRequest? request)
    {
        if (!ProtocolNegotiation.Supports(Feature.EmergencyExtract) || request?.Host is not { Length: 24 } host ||
            !VersionProtocol.IsCompatible(request.Version) || request.Raid == Guid.Empty)
            return "0";

        lock (Negotiated)
        {
            if (session.IsEmpty || !Negotiated.Contains(session) || !profiles.ProfileExists(session)) return "0";
            long now = Environment.TickCount64;
            if (request.Publish)
            {
                var characters = profiles.GetProfile(session).CharacterData;
                if (characters?.PmcData?.Id?.ToString() != host && characters?.ScavData?.Id?.ToString() != host)
                    return "0";
                Hosts[host] = (session, request.Raid, now + 45000);
            }

            if (!Hosts.TryGetValue(host, out var entry) || entry.Raid != request.Raid || entry.Until <= now)
                return "0";
            return ((entry.Until - now) / 1000).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}

public sealed record ExtractionRequest(string? Version, string? Host, Guid Raid, bool Publish) : IRequestData;
