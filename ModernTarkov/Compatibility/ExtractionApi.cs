using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using Comfort.Common;
using EFT;
using EFT.Interactive;

namespace ModernTarkov.Compatibility
{
    // Resolve the optional Fika API once. No Fika assembly reference in the client.
    internal sealed class ExtractionApi
    {
        internal readonly Type Game, Player;
        internal readonly MethodInfo CameraUpdate, Controller, IsServer, Handler, QuitState, Extract, Stop,
            ExitStatus, ExitLocation, SetLocation, Extracted, Server, Network, PeerCount;
        internal readonly FieldInfo NetId, HadPeer, LastDisconnect;
        internal readonly object Finished;
        internal readonly Func<bool> Spectator;
        internal readonly Func<string> Group;
        internal readonly Func<Guid> Raid;
        private readonly object settings;
        private readonly MethodInfo allowCamera, cameraButton;

        internal ExtractionApi(Assembly assembly)
        {
            Type Fika(string name) => assembly.GetType("Fika.Core." + name, true);
            MethodInfo Method(Type type, string name, Type result, bool shared, params Type[] args)
            {
                var method = type.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic |
                    (shared ? BindingFlags.Static : BindingFlags.Instance), null, args, null);
                if (method == null || method.ReturnType != result || method.ContainsGenericParameters ||
                    method.IsStatic != shared)
                    throw new MissingMethodException(type.FullName, name);
                return method;
            }
            FieldInfo Field(Type type, string name, Type expected)
            {
                var field = type.GetField(name, BindingFlags.Public | BindingFlags.Instance);
                if (field?.FieldType != expected) throw new MissingFieldException(type.FullName, name);
                return field;
            }
            Func<T> Backend<T>(string property) => (Func<T>)Method(Fika("Main.Utils.FikaBackendUtils"),
                "get_" + property, typeof(T), true).CreateDelegate(typeof(Func<T>));

            Game = Fika("Main.GameMode.CoopGame");
            Player = Fika("Main.Players.FikaPlayer");
            if (!Game.IsSubclassOf(typeof(AbstractGame)) || !Player.IsSubclassOf(typeof(EFT.Player)))
                throw new TypeLoadException("Unexpected Fika game or player base class.");
            Spectator = Backend<bool>("IsSpectator");
            Group = Backend<string>("GroupId");
            Raid = Backend<Guid>("ServerGuid");
            NetId = Field(Player, "NetId", typeof(int));
            Extracted = Method(Game, "get_ExtractedPlayers", typeof(List<int>), false);
            Extract = Method(Game, "Extract", typeof(void), false, Player, typeof(ExfiltrationPoint), typeof(TransitPoint));
            Stop = Method(Game, "Stop", typeof(void), false, typeof(string), typeof(ExitStatus), typeof(string), typeof(float));
            ExitStatus = Method(Game, "get_ExitStatus", typeof(ExitStatus), false);
            ExitLocation = Method(Game, "get_ExitLocation", typeof(string), false);
            SetLocation = Method(Game, "set_ExitLocation", typeof(void), false, typeof(string));
            var controller = Fika("Main.GameMode.BaseGameController");
            var handler = Fika("Main.Components.CoopHandler");
            var state = Fika("Main.Components.CoopHandler+EQuitState");
            Controller = Method(Game, "get_GameController", controller, false);
            IsServer = Method(controller, "get_IsServer", typeof(bool), false);
            Handler = Method(controller, "get_CoopHandler", handler, false);
            QuitState = Method(handler, "get_QuitState", state, false);
            Finished = Enum.Parse(state, "Extracted");

            var server = Fika("Networking.FikaServer");
            var network = Fika("Networking.LiteNetLib.NetManager");
            Server = Method(typeof(Singleton<>).MakeGenericType(server), "get_Instance", server, true);
            Network = Method(server, "get_NetServer", network, false);
            PeerCount = Method(network, "get_ConnectedPeersCount", typeof(int), false);
            HadPeer = Field(server, "HasHadPeer", typeof(bool));
            LastDisconnect = Field(server, "TimeSinceLastPeerDisconnected", typeof(DateTime));

            var plugin = Fika("FikaPlugin");
            var config = Fika("FikaConfig");
            settings = Method(plugin, "get_Settings", config, false).Invoke(
                Method(plugin, "get_Instance", plugin, true).Invoke(null, null), null)
                ?? throw new InvalidOperationException("Missing Fika settings.");
            allowCamera = Method(config, "get_AllowFreeCam", typeof(bool), false);
            cameraButton = Method(config, "get_FreeCamButton", typeof(ConfigEntry<KeyboardShortcut>), false);
            CameraUpdate = Method(Fika("Main.FreeCamera.FreeCameraController"), "Update", typeof(void), false);
        }

        internal bool CameraPressed() => (bool)allowCamera.Invoke(settings, null) &&
            ((ConfigEntry<KeyboardShortcut>)cameraButton.Invoke(settings, null)).Value.IsDown();

        internal bool HasExtracted(AbstractGame game, Player player) =>
            ((List<int>)Extracted.Invoke(game, null)).Contains((int)NetId.GetValue(player));

        internal bool CanStop(object controller)
        {
            var handler = Handler.Invoke(controller, null);
            if (handler == null || !Finished.Equals(QuitState.Invoke(handler, null))) return false;
            if (!(bool)IsServer.Invoke(controller, null)) return true;
            var server = Server.Invoke(null, null);
            var network = server == null ? null : Network.Invoke(server, null);
            return network != null && (int)PeerCount.Invoke(network, null) == 0 &&
                (!(bool)HadPeer.GetValue(server) ||
                 (DateTime.Now - (DateTime)LastDisconnect.GetValue(server)).TotalSeconds >= 5);
        }
    }
}
