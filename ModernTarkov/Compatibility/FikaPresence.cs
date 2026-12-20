using System;
using System.Reflection;
using System.Threading.Tasks;
using BepInEx.Bootstrap;
using BepInEx.Logging;
using HarmonyLib;

namespace ModernTarkov.Compatibility
{
    internal static class FikaPresence
    {
        internal const string Id = "com.fika.core";
        private static readonly Version MinimumVersion = new Version(2, 2, 6);
        private static readonly Version MaximumVersion = MinimumVersion;
        private static readonly object Gate = new object();
        private static object pending;
        private static object pendingConnection;
        private static bool running;
        private static MethodInfo put;
        private static ManualLogSource log;
        private static Version version;

        private static bool Supported(Version value, Version minimum, Version maximum) =>
            value >= minimum && (maximum == null || value <= maximum);

        internal static void Install(ManualLogSource logger)
        {
            if (!Chainloader.PluginInfos.TryGetValue(Id, out var plugin))
                return;

            version = plugin.Metadata.Version;
            if (!Supported(version, MinimumVersion, MaximumVersion))
            {
                logger.LogInfo($"Fika {version} outside supported range for asynchronous presence. Skipping.");
                return;
            }

            var harmony = new Harmony(Plugin.PluginId + ".fika-presence");
            try
            {
                var assembly = plugin.Instance.GetType().Assembly;
                var handler = assembly.GetType("Fika.Core.Networking.Http.FikaRequestHandler", true);
                var payload = assembly.GetType("Fika.Core.Networking.Models.Presence.FikaSetPresence", true);
                var state = assembly.GetType("Fika.Core.UI.FikaUIGlobals+EFikaPlayerPresence", true);
                var raid = assembly.GetType("Fika.Core.Networking.Models.Presence.RaidInformation", true);
                const BindingFlags fields = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;
                if (!payload.IsValueType || !state.IsEnum ||
                    payload.GetField("Presence", fields)?.FieldType != state ||
                    payload.GetField("RaidInformation", fields)?.FieldType != typeof(Nullable<>).MakeGenericType(raid))
                    throw new InvalidOperationException("Unexpected FikaSetPresence fields.");

                const BindingFlags flags = BindingFlags.Static | BindingFlags.DeclaredOnly;
                var target = handler.GetMethod("SetPresence", flags | BindingFlags.Public, null, new[] { payload }, null);
                var asyncPut = handler.GetMethod("PutJsonAsync", flags | BindingFlags.NonPublic);
                if (target?.ReturnType != typeof(void) || target.IsGenericMethod ||
                    asyncPut == null || !asyncPut.IsGenericMethodDefinition || asyncPut.GetGenericArguments().Length != 1)
                    throw new InvalidOperationException("Unexpected SetPresence or PutJsonAsync signature.");
                put = asyncPut.MakeGenericMethod(payload);
                var args = put.GetParameters();
                if (put.ReturnType != typeof(Task<byte[]>) || args.Length != 2 ||
                    args[0].ParameterType != typeof(string) || args[1].ParameterType != payload)
                    throw new InvalidOperationException("Unexpected PutJsonAsync parameters or result.");

                log = logger;
                harmony.Patch(target, prefix: new HarmonyMethod(typeof(FikaPresence), nameof(QueuePresence)));
                ClientVersionPatch.Register(Feature.FikaPresence);
                logger.LogInfo($"Fika {version} asynchronous presence ready for negotiation.");
            }
            catch (Exception error)
            {
                harmony.UnpatchSelf();
                logger.LogWarning($"Skipping asynchronous presence for Fika {version}: {error.Message}");
            }
        }

        // Fika has already applied its throttle. Harmony boxes a copy of the value type.
        private static bool QueuePresence(object __0)
        {
            var connection = ClientVersionPatch.ConnectionFor(Feature.FikaPresence);
            if (connection == null)
                return true;
            lock (Gate)
            {
                pending = __0;
                pendingConnection = connection;
                if (!running)
                {
                    running = true;
                    _ = Task.Run(DrainAsync);
                }
            }
            return false;
        }

        private static async Task DrainAsync()
        {
            while (true)
            {
                object next;
                object connection;
                lock (Gate)
                {
                    next = pending;
                    if (next == null)
                    {
                        running = false;
                        return;
                    }
                    pending = null;
                    connection = pendingConnection;
                    pendingConnection = null;
                }

                if (!ReferenceEquals(connection, ClientVersionPatch.ConnectionFor(Feature.FikaPresence)))
                    continue;
                try
                {
                    var request = (Task<byte[]>)put.Invoke(null, new[] { "/fika/presence/set", next });
                    await request.ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    log.LogWarning($"Fika {version} presence update failed: {error.GetBaseException().Message}");
                }
            }
        }
    }
}
