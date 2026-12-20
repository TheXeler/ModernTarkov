#if !SPT41
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using Comfort.Common;
using EFT;
using EFT.UI;
using JsonType;
using UnityEngine.UI;

namespace ModernTarkov.Compatibility
{
    // Bind against the installed plugin only. Fika owns both room discovery and joining.
    internal sealed class FikaReconnectApi
    {
        internal readonly MethodInfo Menu, SelectSide, BrowserStart, Loading, Init, Drop, Leave, Death, Extract, Stop;
        internal readonly MethodInfo Refresh, JoinMethod;
        private readonly FieldInfo matches, rows;
        internal readonly FieldInfo Play, Accept, Back, Settings, Reason, Callback;
        internal readonly Func<string, string, Button, bool, Task<bool>> Join;
        internal readonly Func<bool> Spectator, Transit, Client, Headless;
        internal readonly Func<string> Group;
        internal readonly Func<Guid> GuidOfRaid;
        internal readonly Action<string> SetLocation;
        internal readonly Func<Profile> ProfileOfClient;
        private readonly MethodInfo rooms, host;
        private readonly ConstructorInfo hostRequest;
        private readonly FieldInfo serverId, status, players, location, side, time, serverGuid;
        private readonly object timeout, playing, complete, remoteClosed, unreachable, noNetwork, peerLost;

        internal FikaReconnectApi(Assembly assembly)
        {
            Type F(string name) => assembly.GetType("Fika.Core." + name, true);
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            MethodInfo Method(Type type, string name, bool shared, Type result, params Type[] args)
            {
                var method = type.GetMethod(name, flags | BindingFlags.ExactBinding |
                    (shared ? BindingFlags.Static : BindingFlags.Instance), null, args, null);
                if (method?.ReturnType != result || method.IsGenericMethod || method.IsStatic != shared)
                    throw new MissingMethodException(type.FullName, name);
                return method;
            }
            FieldInfo Field(Type type, string name, Type expected)
            {
                var field = type.GetField(name, flags | BindingFlags.Instance);
                if (field?.FieldType != expected || field.IsStatic)
                    throw new MissingFieldException(type.FullName, name);
                return field;
            }
            Func<T> Getter<T>(string name) => (Func<T>)Method(F("Main.Utils.FikaBackendUtils"),
                "get_" + name, true, typeof(T)).CreateDelegate(typeof(Func<T>));

            var http = F("Networking.Http.FikaRequestHandler");
            var lobby = F("UI.Models.LobbyEntry");
            var state = F("UI.Models.LobbyEntry+ELobbyStatus");
            var query = F("Networking.Models.GetHostRequest");
            var response = F("Networking.Models.GetHostResponse");
            var browser = F("UI.Custom.MatchMakerUIScript");
            var client = F("Networking.FikaClient");
            var game = F("Main.GameMode.CoopGame");
            var player = F("Main.Players.FikaPlayer");
            var info = F("Networking.LiteNetLib.DisconnectInfo");
            var reason = F("Networking.LiteNetLib.DisconnectReason");
            if (!state.IsEnum || !reason.IsEnum || !info.IsValueType || !lobby.IsValueType ||
                !typeof(Player).IsAssignableFrom(player) || !typeof(UnityEngine.MonoBehaviour).IsAssignableFrom(browser) ||
                game.BaseType != typeof(BaseLocalGame<EftGamePlayerOwner>))
                throw new TypeLoadException("Unexpected Fika menu or raid types.");

            Menu = Method(typeof(MenuScreen), "Show", false, typeof(void), typeof(Profile),
                typeof(MatchmakerPlayerControllerClass), typeof(ESessionMode));
            Play = Field(typeof(MenuScreen), "_playButton", typeof(DefaultUIButton));
            Field(typeof(DefaultUIButton), "OnClick", typeof(UnityEngine.Events.UnityEvent));
            SelectSide = Method(typeof(MainMenuControllerClass), "method_44", false, typeof(void));
            Method(typeof(MainMenuControllerClass), "method_52", false, typeof(void));
            Field(typeof(MainMenuControllerClass), "RaidSettings_0", typeof(RaidSettings));
            Field(typeof(MainMenuControllerClass), "ISession", typeof(ISession));
            Callback = Field(game.BaseType, "callback_0", typeof(Callback<ExitStatus, TimeSpan, MetricsClass>));
            BrowserStart = Method(browser, "Start", false, typeof(void));
            Loading = Method(browser, "ToggleLoading", false, typeof(void), typeof(bool));
            Accept = Field(browser, "AcceptButton", typeof(DefaultUIButton));
            Back = Field(browser, "BackButton", typeof(DefaultUIButton));
            Settings = Field(browser, "RaidSettings", typeof(RaidSettings));
            matches = Field(browser, "_matches", lobby.MakeArrayType());
            rows = Field(browser, "_matchesListObjects", typeof(List<UnityEngine.GameObject>));
            Refresh = Method(browser, "RefreshUI", false, typeof(void));
            JoinMethod = Method(browser, "JoinMatch", true,
                typeof(Task<bool>), typeof(string), typeof(string), typeof(Button), typeof(bool));
            Join = (Func<string, string, Button, bool, Task<bool>>)JoinMethod
                .CreateDelegate(typeof(Func<string, string, Button, bool, Task<bool>>));
            rooms = Method(http, "LocationRaids", true, lobby.MakeArrayType(), typeof(RaidSettings));
            host = Method(http, "GetHost", true, response, query);
            hostRequest = query.GetConstructor(new[] { typeof(string) }) ?? throw new MissingMethodException(query.FullName, ".ctor");
            serverId = Field(lobby, "ServerId", typeof(string));
            players = Field(lobby, "Players", typeof(Dictionary<string, bool>));
            status = Field(lobby, "Status", state);
            location = Field(lobby, "Location", typeof(string));
            side = Field(lobby, "Side", typeof(ESideType));
            time = Field(lobby, "Time", typeof(EDateTime));
            serverGuid = Field(response, "ServerGuid", typeof(Guid));
            playing = Enum.Parse(state, "IN_GAME");
            complete = Enum.Parse(state, "COMPLETE");
            timeout = Enum.Parse(reason, "Timeout");
            remoteClosed = Enum.Parse(reason, "RemoteConnectionClose");
            unreachable = Enum.Parse(reason, "HostUnreachable");
            noNetwork = Enum.Parse(reason, "NetworkUnreachable");
            peerLost = Enum.Parse(reason, "PeerNotFound");
            Reason = Field(info, "Reason", reason);
            Init = Method(client, "Init", false, typeof(Task));
            Drop = Method(client, "OnPeerDisconnected", false, typeof(void), F("Networking.LiteNetLib.NetPeer"), info);
            Leave = Method(http, "RaidLeave", true, typeof(void), F("Networking.Models.PlayerLeftRequest"));
            Death = Method(player, "OnDead", false, typeof(void), typeof(EDamageType));
            Extract = Method(F("Main.GameMode.ClientGameController"), "Extract", false, typeof(void), player,
                typeof(EFT.Interactive.ExfiltrationPoint), typeof(EFT.Interactive.TransitPoint));
            Stop = Method(game, "Stop", false, typeof(void), typeof(string), typeof(ExitStatus), typeof(string), typeof(float));
            Group = Getter<string>("GroupId");
            ProfileOfClient = Getter<Profile>("Profile");
            SetLocation = (Action<string>)Method(F("Main.Utils.FikaBackendUtils"), "set_HostLocationId",
                true, typeof(void), typeof(string)).CreateDelegate(typeof(Action<string>));
            GuidOfRaid = Getter<Guid>("ServerGuid");
            Spectator = Getter<bool>("IsSpectator");
            Client = Getter<bool>("IsClient");
            Transit = Getter<bool>("IsTransit");
            Headless = Getter<bool>("IsHeadless");
        }

        internal bool TimedOut(object info) => timeout.Equals(Reason.GetValue(info));
        internal bool RemoteClosed(object info) => remoteClosed.Equals(Reason.GetValue(info));
        internal bool TransportGone(object info)
        {
            var value = Reason.GetValue(info);
            return unreachable.Equals(value) || noNetwork.Equals(value) || peerLost.Equals(value);
        }

        internal Button JoinButton(object browser, string hostId)
        {
            var list = (List<UnityEngine.GameObject>)rows.GetValue(browser);
            // RefreshUI destroys old rows at end of frame. Prefer the newest row.
            for (int i = list.Count - 1; i >= 0; --i)
            {
                var row = list[i];
                if (row == null || !row.activeInHierarchy || row.name != hostId) continue;
                foreach (var button in row.GetComponentsInChildren<Button>())
                    if (button.name.StartsWith("JoinButton", StringComparison.Ordinal) &&
                        button.isActiveAndEnabled && button.IsInteractable()) return button;
                break;
            }
            return null;
        }

        internal bool CurrentRoom(object browser, FikaReconnect.Room room, string profile)
        {
            if (!(matches.GetValue(browser) is Array entries)) return false;
            foreach (var entry in entries)
                if ((string)serverId.GetValue(entry) == room.Host)
                    return (room.Started ? playing : complete).Equals(status.GetValue(entry)) &&
                        (string)location.GetValue(entry) == room.Location && room.Side.Equals(side.GetValue(entry)) &&
                        room.Time.Equals(time.GetValue(entry)) &&
                        players.GetValue(entry) is Dictionary<string, bool> members &&
                        members.TryGetValue(profile, out var dead) && !dead;
            return false;
        }

        internal bool WaitingRoom(object browser, string hostId, string profile)
        {
            if (!(matches.GetValue(browser) is Array entries)) return false;
            foreach (var entry in entries)
                if ((string)serverId.GetValue(entry) == hostId && complete.Equals(status.GetValue(entry)) &&
                    players.GetValue(entry) is Dictionary<string, bool> members &&
                    members.TryGetValue(profile, out var dead) && !dead) return true;
            return false;
        }

        // Called off the Unity thread with an isolated settings object.
        internal FikaReconnect.Room Find(string profile, FikaReconnect.Record saved, RaidSettings filter)
        {
            var list = (Array)rooms.Invoke(null, new object[] { filter });
            if (list == null) throw new InvalidOperationException("Fika did not return a lobby list.");
            return SelectRoom(profile, saved, list, id =>
            {
                var details = host.Invoke(null, new[] { hostRequest.Invoke(new object[] { id }) });
                return (Guid)serverGuid.GetValue(details);
            });
        }

        private FikaReconnect.Room SelectRoom(string profile, FikaReconnect.Record saved, Array list, Func<string, Guid> identify)
        {
            FikaReconnect.Room found = null;
            foreach (var entry in list)
            {
                var id = (string)serverId.GetValue(entry);
                if (string.IsNullOrEmpty(id) || id == profile || (saved != null && saved.Host != id)) continue;
                var state = status.GetValue(entry);
                // The lobby can retain a departing player until Leave is processed.
                if (saved == null && complete.Equals(state)) continue;
                if (!complete.Equals(state) && !playing.Equals(state) && saved != null)
                    throw new InvalidOperationException("Fika host is still loading.");
                var members = (Dictionary<string, bool>)players.GetValue(entry);
                if ((!playing.Equals(state) && !complete.Equals(state)) ||
                    members == null || !members.TryGetValue(profile, out var dead) || dead) continue;
                if (found != null) return null;
                var guid = identify(id);
                if (guid == Guid.Empty || (saved != null && saved.Raid != guid)) continue;
                found = new FikaReconnect.Room
                {
                    Host = id, Raid = guid, Started = playing.Equals(state), Location = (string)location.GetValue(entry),
                    Side = (ESideType)side.GetValue(entry), Time = (EDateTime)time.GetValue(entry)
                };
            }
            return found;
        }
    }
}
#endif
