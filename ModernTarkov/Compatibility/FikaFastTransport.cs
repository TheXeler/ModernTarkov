#if !SPT41
using System;
using System.Collections;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Comfort.Common;
using EFT;
using EFT.InventoryLogic;
using Newtonsoft.Json;
using SPT.Common.Http;
using UnityEngine;

namespace ModernTarkov.Compatibility
{
    internal static partial class FikaStartupDisconnect
    {
        // A committed link keeps the same LiteNetLib peer, ordered queues and scene.
        // Never attach a replacement peer to an existing world.
        private static readonly ConditionalWeakTable<object, Link> Links = new ConditionalWeakTable<object, Link>();
        private static Link local;
        private enum Message : byte { Hello = 1, Echo, Check, Match, Changed, Ended }
        private const int Size = 24;
        private const uint Magic = 0x01544DF4; // F4 M T revision 1
        private sealed class Link
        {
            internal object Peer, Login, Coop;
            internal AbstractGame Game;
            internal LocalPlayer Player;
            internal string Id;
            internal long Stamp;
            internal int NetId, Sequence, LastReply, Grace;
            internal double Last, Next, NextSync;
            internal Task<int> Offer;
            internal bool Allowed, Failed, Final;
            internal readonly Recovery Recovery = new Recovery();
            internal ulong Digest;
            internal string Failure;
            internal bool Host;
            internal int Queries;
        }

        private static Link CreateLink(object peer, LocalPlayer player, bool host)
        {
            var login = ClientVersionPatch.ConnectionFor(Feature.FikaContinuity);
            var game = Singleton<AbstractGame>.Instance;
            if (login == null || game == null || player == null || deployment.Transit() ||
                player.HealthController?.IsAlive != true || !playerType.IsInstanceOfType(player)) return null;
            return new Link
            {
                Peer = peer, Login = login, Game = game, Player = player, Id = player.ProfileId,
                NetId = (int)fast.NetId.GetValue(player), Stamp = (long)deployment.Stamp.Invoke(peer,null),
                Host = host, Last = Clock, Next = Clock
            };
        }

        private static double Clock => Time.realtimeSinceStartupAsDouble;

        private static void OfferFast(object server, object peer, LocalPlayer player)
        {
            if (fast == null || Links.TryGetValue(peer, out _)) return;
            var link = CreateLink(peer, player, true);
            if (link == null) return;
            link.Coop = handler.GetValue(server);
            if (link.Coop == null) return;
            Links.Add(peer, link);
            link.Offer = PublishOffer(link);
        }

        private static async Task<int> PublishOffer(Link link)
        {
            // The first snapshot can arrive while the backend is still loading.
            for (int i = 0; i < 5; i++)
            {
                if (i > 0)
                {
                    await Task.Delay(3000);
                    if (!Links.TryGetValue(link.Peer, out var current) || current != link ||
                        !Connections.TryGetValue(link.Peer, out var seat) || !seat.Active ||
                        !ReferenceEquals(seat.Owner, link.Peer) || link.Game == null ||
                        !ReferenceEquals(link.Game, Singleton<AbstractGame>.Instance) || deployment.Transit() ||
                        !ReferenceEquals(link.Login, ClientVersionPatch.ConnectionFor(Feature.FikaContinuity))) return 0;
                }
                if (await Negotiate(link) == 1) return 1;
            }
            log.LogWarning($"Fika fast reconnect offer failed for NetId {link.NetId}.");
            return 0;
        }

        private static async Task<int> Negotiate(Link link)
        {
            try
            {
                var body = JsonConvert.SerializeObject(new
                {
                    Version = VersionProtocol.Current, Host = deployment.Host(), Raid = deployment.Raid(),
                    Player = link.Id, Connection = link.Stamp, Publish = link.Host, Window = FastWindow
                });
                var answer = await RequestHandler.PostJsonAsync(VersionProtocol.ContinuityPath,body).ConfigureAwait(false);
                return int.TryParse(answer, out var n) ? n : 0;
            }
            catch (Exception e)
            {
                log.LogWarning($"Fika fast reconnect negotiation unavailable: {e.GetBaseException().Message}");
                return 0;
            }
        }

        // Only the network thread uses this hook. No Unity API, reflection or session lookup here.
        private static int PeerTimeout(int normal, object peer) =>
            Links.TryGetValue(peer, out var link) ? Math.Max(normal, Volatile.Read(ref link.Grace)) : normal;

        private static void ForgetFast(object peer)
        {
            if (Links.TryGetValue(peer, out var link)) Volatile.Write(ref link.Grace, 0);
            Links.Remove(peer);
        }

        private static bool FastPending(object peer) =>
            fast != null && Links.TryGetValue(peer, out var link) && link.Host && link.Grace > 0 &&
            (link.Final || Clock - link.Last >= warningDelay + 1);

        private static bool Valid(Link link) =>
            link.Game != null && ReferenceEquals(link.Game, Singleton<AbstractGame>.Instance) &&
            link.Game.Status == GameStatus.Started && !deployment.Transit() &&
            ReferenceEquals(link.Login, ClientVersionPatch.ConnectionFor(Feature.FikaContinuity)) &&
            link.Player != null && link.Player.ProfileId == link.Id && link.Player.HealthController?.IsAlive == true;

        private static void Send(Link link, Message kind, int sequence, ulong digest = 0)
        {
            var frame = Encode(kind, sequence, link.NetId, digest);
            fast.Send.Invoke(link.Peer, new[] { frame, fast.Reliable });
        }

        private static byte[] Encode(Message kind, int sequence, int id, ulong digest)
        {
            var data = new byte[Size];
            BitConverter.TryWriteBytes(data.AsSpan(), Magic);
            data[4] = (byte)kind;
            BitConverter.TryWriteBytes(data.AsSpan(8),sequence);
            BitConverter.TryWriteBytes(data.AsSpan(12),id);
            BitConverter.TryWriteBytes(data.AsSpan(16),digest);
            return data;
        }

        private static bool HostControl(object __0, object __1, byte __2, object __3) =>
            ReceiveControl(true,__0,__1,__2,__3);

        private static bool ClientControl(object __0, object __1, byte __2, object __3) =>
            ReceiveControl(false,__0,__1,__2,__3);

        private static bool ReceiveControl(bool host, object peer, object reader, byte channel, object mode)
        {
            if (channel != 0 || fast.Length(reader) != Size || !fast.Reliable.Equals(mode)) return true;
            var buffer = fast.Buffer(reader);
            int pos = fast.Offset(reader);
            if (BitConverter.ToUInt32(buffer,pos) != Magic) return true;
            if (!Links.TryGetValue(peer,out var link) || link.Host != host ||
                link.NetId != BitConverter.ToInt32(buffer,pos+12)) return false;
            var kind = (Message)buffer[pos+4];
            int seq = BitConverter.ToInt32(buffer,pos+8);
            try
            {
                if (host)
                {
                    if (kind != Message.Hello && kind != Message.Check) return false;
                    if (link.Game != null && link.Game.Status != GameStatus.Started && link.Grace == 0) return false;
                    if (!Connections.TryGetValue(peer, out var seat) || !ReferenceEquals(seat.Owner,peer) ||
                        !seat.Active || !seat.Deployed || !Valid(link) ||
                        !ReferenceEquals(((IDictionary)deployment.Players.Invoke(link.Coop,null))[link.NetId], link.Player))
                    {
                        Send(link,Message.Ended,seq);
                        return false;
                    }
                    if (link.Offer?.IsCompleted != true || link.Offer.Result != 1) return false;
                    if (seq <= link.LastReply) return false;
                    link.LastReply = seq;
                    link.Last = Clock;
                    if (link.Grace == 0) log.LogInfo($"Fika host received first heartbeat for NetId {link.NetId}.");
                    Volatile.Write(ref link.Grace,(FastWindow + 15) * 1000);
                    if (kind == Message.Hello)
                    {
                        link.Final = false;
                        Send(link, Message.Echo,seq);
                    }
                    else
                    {
                        var digest = CharacterDigest(link);
                        bool same = digest != 0 && digest == BitConverter.ToUInt64(buffer,pos+16);
                        // Remain pending for host exit until a subsequent heartbeat
                        // confirms that the client actually received our verdict.
                        link.Final = true;
                        log.LogInfo($"Fika host recovery NetId {link.NetId}, seq={seq}, match={same}, hostReady={digest != 0}, clientReady={BitConverter.ToUInt64(buffer,pos+16) != 0}.");
                        if (!same && Clock >= link.NextSync)
                        {
                            link.NextSync = Clock + RetrySeconds;
                            fast.Sync.Invoke(link.Coop,null);
                        }
                        Send(link, same ? Message.Match : Message.Changed,seq,digest);
                    }
                }
                else if (ReferenceEquals(link,local) && seq > link.LastReply && seq <= link.Sequence)
                {
                    if (kind == Message.Ended)
                    {
                        link.Failure = "host no longer has a live character";
                        link.Final = true;
                    }
                    else if (kind == Message.Echo && !link.Recovery.Waiting)
                    {
                        link.LastReply = seq;
                        link.Last = Clock;
                        if (link.Grace == 0) log.LogInfo($"Fika fast reconnect armed after heartbeat round trip for NetId {link.NetId}.");
                        Volatile.Write(ref link.Grace,(FastWindow + warningDelay + 3) * 1000);
                    }
                    else if (link.Recovery.Waiting && seq == link.Sequence &&
                             (kind == Message.Match || kind == Message.Changed))
                    {
                        link.LastReply = seq;
                        if (kind == Message.Match && link.Digest != 0 &&
                            link.Digest == BitConverter.ToUInt64(buffer,pos+16))
                            link.Recovery.Matched = true;
                        else link.Recovery.Mismatches++;
                        log.LogInfo($"Fika recovery response seq={seq}, result={kind}, hostReady={BitConverter.ToUInt64(buffer,pos+16) != 0}.");
                    }
                }
            }
            catch (Exception e)
            {
                if (!host) link.Failure = e.GetBaseException().Message;
                else log.LogWarning($"Fika host recovery check failed: {e.GetBaseException().Message}");
            }
            return false;
        }

        private static ulong Mix(ulong hash, string text)
        {
            unchecked
            {
                if (text != null)
                    foreach (var c in text) hash = (hash ^ c) * 1099511628211UL;
                return (hash ^ 0xffff) * 1099511628211UL;
            }
        }

        // Compare inventory membership independent of traversal order. A mismatch
        // never writes either inventory or health back into the other copy.
        private static ulong CharacterDigest(Link link)
        {
            var player = link.Player;
            if (player.HealthController?.IsAlive != true || player.InventoryController?.Inventory == null) return 0;
            var roster = (IDictionary)deployment.Players.Invoke(link.Coop,null);
            if (!ReferenceEquals(roster[link.NetId],player) ||
                ((ICollection)deployment.Queue.GetValue(link.Coop)).Count != 0) return 0;
            unchecked
            {
                ulong sum = 0;
                foreach (DictionaryEntry entry in roster)
                {
                    if (!(entry.Value is Player other) || other == null || other.HealthController?.IsAlive != true) continue;
                    sum += ((ulong)(int)entry.Key + 1) * ((ulong)(int)entry.Key + 17) * 1099511628211UL;
                }
                int count = 0;
                foreach (var item in player.InventoryController.Inventory.GetPlayerItems(EPlayerItems.InRaidItems))
                {
                    var container = item.Parent?.Container;
                    ulong hash = Mix(14695981039346656037UL,item.Id);
                    hash = Mix(hash,item.TemplateId.ToString());
                    hash = Mix(hash,container?.ID);
                    hash = Mix(hash,container?.ParentItem?.Id);
                    sum += (hash ^ (uint)item.StackObjectsCount) * 1099511628211UL;
                    count++;
                }
                if (count == 0) return 0;
                var result = Mix(sum ^ (uint)count,player.ProfileId);
                for (var part = EBodyPart.Head; part <= EBodyPart.RightLeg; part++)
                {
                    float hp = player.HealthController.GetBodyPartHealth(part,false).Current;
                    if (!float.IsFinite(hp)) return 0;
                    result = (result ^ (uint)Mathf.RoundToInt(hp)) * 1099511628211UL;
                }
                return result;
            }
        }
    }
}
#endif
