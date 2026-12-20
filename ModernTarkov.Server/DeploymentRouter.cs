#if !SPT41
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Utils;
using System.Reflection;

namespace ModernTarkov.Server;

// Carries the host's observation for one Fika connection. Never stores character data.
[Injectable]
public sealed class DeploymentRouter(JsonUtil json, SaveServer profiles, IServiceProvider services) : StaticRouter(json,
[
    new RouteAction<DeploymentRequest>(VersionProtocol.DeploymentPath,
        (_, request, session, _) => new ValueTask<string>(Check(profiles, services, session, request))),
    new RouteAction<ContinuityRequest>(VersionProtocol.ContinuityPath,
        (_, request, session, _) => new ValueTask<string>(Continuity(profiles, services, session, request)))
])
{
    private static readonly HashSet<MongoId> Negotiated = [];
    private static readonly HashSet<MongoId> Fast = [];
    private static readonly Dictionary<(string Host, Guid Raid, string Player, long Connection), (MongoId Owner, long Until, int Window)> Offers = [];
    private static readonly Dictionary<(string Host, Guid Raid, string Player, long Connection), (MongoId Owner, long Until, bool Fresh)> Entries = [];

    internal static void Login(MongoId session, bool enabled, bool fast = false)
    {
        lock (Negotiated)
        {
            if (enabled && fast) Fast.Add(session);
            else Fast.Remove(session);
            if (enabled) Negotiated.Add(session);
            else
            {
                Negotiated.Remove(session);
                foreach (var key in Offers.Where(p => p.Value.Owner.Equals(session)).Select(p => p.Key).ToArray())
                    Offers.Remove(key);
                foreach (var key in Entries.Where(p => p.Value.Owner.Equals(session)).Select(p => p.Key).ToArray())
                    Entries.Remove(key);
            }
        }
    }

    private static string Continuity(SaveServer profiles, IServiceProvider services, MongoId session, ContinuityRequest? req)
    {
        if (!ProtocolNegotiation.Supports(Feature.FikaContinuity) || session.IsEmpty ||
            req?.Host is not { Length: 24 } host || req.Player is not { Length: 24 } player ||
            req.Window is < 5 or > 180 || host == player || req.Connection <= 0 || req.Raid == Guid.Empty ||
            !VersionProtocol.IsCompatible(req.Version)) return "0";
        lock (Negotiated)
        {
            if (!Fast.Contains(session) || !profiles.ProfileExists(session)) return "0";
            var chars = profiles.GetProfile(session).CharacterData;
            var own = req.Publish ? host : player;
            if (chars?.PmcData?.Id?.ToString() != own && chars?.ScavData?.Id?.ToString() != own) return "0";
            var key = (host, req.Raid, player, req.Connection);
            long now = Environment.TickCount64;
            if (req.Publish)
            {
                foreach (var expired in Offers.Where(p => p.Value.Until <= now).Select(p => p.Key).ToArray())
                    Offers.Remove(expired);
                if (Offers.Count >= 2048) return "0";
                Offers[key] = (session, now + 90000, req.Window);
                return "1";
            }
            if (!Offers.TryGetValue(key, out var offer) || offer.Until <= now ||
                chars?.PmcData?.Id is not MongoId pmc || !LiveMember(services, host, req.Raid, pmc)) return "0";
            return Math.Min(offer.Window, req.Window).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static string Check(SaveServer profiles, IServiceProvider services, MongoId session, DeploymentRequest? request)
    {
        if (!ProtocolNegotiation.Supports(Feature.FikaDeployment) || session.IsEmpty ||
            request?.Host is not { Length: 24 } host || request.Player is not { Length: 24 } player ||
            host == player || request.Raid == Guid.Empty || request.Connection <= 0 ||
            !VersionProtocol.IsCompatible(request.Version)) return "0";

        lock (Negotiated)
        {
            if (!Negotiated.Contains(session) || !profiles.ProfileExists(session)) return "0";
            var characters = profiles.GetProfile(session).CharacterData;
            var own = request.Publish ? host : player;
            if (characters?.PmcData?.Id?.ToString() != own && characters?.ScavData?.Id?.ToString() != own)
                return "0";
            if (!request.Publish && (characters?.PmcData?.Id is not MongoId pmc ||
                !LiveMember(services, host, request.Raid, pmc))) return "0";
            return Resolve(request, session, Environment.TickCount64);
        }
    }

    // Fika registers the account's PMC in the lobby even for a scav raid.
    // The in-world character id above can instead belong to the scav.
    private static bool LiveMember(IServiceProvider services, string host, Guid raid, MongoId pmc)
    {
        try
        {
            var assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "FikaServer");
            var type = assembly?.GetType("FikaServer.Services.MatchService");
            if (type == null || !host.All(Uri.IsHexDigit)) return false;
            var service = services.GetService(type);
            return service != null && Matches(service, new MongoId(host), raid, pmc);
        }
        catch (Exception e) when (e is TargetInvocationException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    internal static bool Matches(object service, MongoId host, Guid raid, MongoId pmc)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly;
        var type = service.GetType();
        var match = type.GetMethod("GetMatch", flags, [typeof(MongoId?)])?.Invoke(service, [host]);
        if (match == null || match.GetType().GetProperty("ServerGuid", flags)?.GetValue(match) is not Guid id ||
            id != raid || match.GetType().GetProperty("Status", flags)?.GetValue(match)?.ToString() != "IN_GAME")
            return false;
        var player = type.GetMethod("GetPlayerInMatch", flags, [typeof(MongoId), typeof(MongoId)])?.Invoke(service, [host, pmc]);
        return player != null && player.GetType().GetProperty("IsDead", flags)?.GetValue(player) is false &&
            player.GetType().GetProperty("IsSpectator", flags)?.GetValue(player) is false;
    }

    internal static string Resolve(DeploymentRequest request, MongoId owner, long now)
    {
        var key = (request.Host!, request.Raid, request.Player!, request.Connection);
        if (request.Publish)
        {
            foreach (var expired in Entries.Where(p => p.Value.Until <= now).Select(p => p.Key).ToArray())
                Entries.Remove(expired);
            if (Entries.Count >= 2048) return "0";
            var fresh = request.Fresh && (!Entries.TryGetValue(key, out var prior) || prior.Fresh);
            Entries[key] = (owner, now + 300000, fresh);
            return "0";
        }

        if (!Entries.TryGetValue(key, out var state) || state.Until <= now) return "0";
        Entries.Remove(key);
        return state.Fresh ? "1" : "2";
    }
}

public sealed record DeploymentRequest(string? Version, string? Host, Guid Raid, string? Player,
    long Connection, bool Publish, bool Fresh) : IRequestData;
public sealed record ContinuityRequest(string? Version, string? Host, Guid Raid, string? Player,
    long Connection, bool Publish, int Window) : IRequestData;
#endif
