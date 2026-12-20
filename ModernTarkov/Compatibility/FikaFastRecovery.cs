#if !SPT41
using System;
using System.Collections;
using System.Collections.Generic;
using Comfort.Common;
using EFT;
using EFT.InputSystem;
using EFT.UI;
using UnityEngine;

namespace ModernTarkov.Compatibility
{
    internal static partial class FikaStartupDisconnect
    {
        private sealed class Recovery
        {
            internal bool Waiting, Matched, ReleaseButtons;
            internal readonly List<ECommand> Neutral = new List<ECommand>(5);
            internal float[] Axes;
            internal double Started, Next;
            internal int Attempts, Mismatches;

            internal void Begin(double now)
            {
                Waiting = ReleaseButtons = true;
                Started = Next = now;
                Matched = false;
                Attempts = Mismatches = 0;
            }

            // The last probe starts at 170s and its reply remains valid until 180s.
            internal bool Expired(double now) => Waiting && now >= Started + FastWindow;

            internal bool CanResume(double now, bool settled, float silence, ulong sent, ulong current) =>
                Waiting && Matched && !Expired(now) && now < Next && settled && silence < 1500 &&
                sent != 0 && sent == current;

            internal bool Due(double now)
            {
                if (!Waiting || Attempts >= MaxChecks || now < Next || Expired(now)) return false;
                // Anchor both phases to the outage. Skip missed slots after a frame stall.
                var elapsed = now - Started;
                if (elapsed < FirstPhase)
                {
                    Attempts = 1 + (int)(elapsed / RetrySeconds);
                    Next = Started + Attempts * RetrySeconds;
                }
                else
                {
                    var late = 1 + (int)((elapsed - FirstPhase) / LateRetrySeconds);
                    Attempts = ChecksPerPhase + late;
                    Next = Started + FirstPhase + late * LateRetrySeconds;
                }
                Matched = false;
                return true;
            }
        }

        private static bool blocked => local?.Recovery.Waiting == true;
        internal static bool IsRecoveryPeer(object peer) => local != null && ReferenceEquals(local.Peer,peer);
        internal static bool IsFastPeer(object peer) => IsRecoveryPeer(peer) && local.Grace > 0;
        private static UIEventSystem pausedUi;

        internal static void EndFast()
        {
            var old = local;
            local = null;
            if (old != null) ForgetFast(old.Peer);
            Unlock();
        }

        private static void Unlock()
        {
            if (pausedUi != null) pausedUi.Enable();
            pausedUi = null;
        }

        private static void LimitInput(InputNode __instance, ref List<ECommand> __0, ref float[] __1)
        {
            if (!blocked || !(__instance is PlayerOwner owner) || owner.Player != local.Player) return;
            // Give the owner neutral axes. Don't clear shared command lists for the UI.
            var state = local.Recovery;
            state.Neutral.Clear();
            __0 = state.Neutral;
            if (__1 != null)
            {
                if (state.Axes?.Length != __1.Length) state.Axes = new float[__1.Length];
                else Array.Clear(state.Axes,0,state.Axes.Length);
                __1 = state.Axes;
            }
            if (local.Recovery.ReleaseButtons)
            {
                local.Recovery.ReleaseButtons = false;
                __0.Add(ECommand.EndShooting);
                __0.Add(ECommand.EndInteracting);
                __0.Add(ECommand.EndSprinting);
                __0.Add(ECommand.EndBreathing);
                __0.Add(ECommand.StopTalk);
            }
        }

        private static bool LimitInventory(Callback __1)
        {
            if (!blocked) return true;
            __1?.Invoke(new FailedResult("正在恢复连接，请稍后重试。", 0));
            return false;
        }

        internal static void DrawFast()
        {
            if (!blocked) return;
            var state = local.Recovery;
            var left = Mathf.Max(0,Mathf.CeilToInt((float)(state.Next - Clock)));
            var rect = new Rect((Screen.width - 380f) / 2, Screen.height * .38f, 380, 86);
            GUI.Box(rect, $"正在重新连接   {state.Attempts} / {MaxChecks}\n" +
                (state.Attempts == MaxChecks ? $"等待最后一次响应   {left} 秒" : $"下次重试   {left} 秒") +
                "\nEsc  返回主菜单");
        }

        private static bool Settled(Link link)
        {
            var client = FikaReconnect.ActiveClient;
            if (client == null) return false;
            var pending = (ICollection)fast.Operations.GetValue(client);
            var callbacks = (IDictionary)fast.Callbacks.GetValue(link.Player);
            return pending?.Count == 0 && callbacks?.Count == 0;
        }

        internal static void TickFast()
        {
            if (fast == null) return;
            try
            {
                var peer = CurrentPeerInstance;
                if (!FikaReconnect.FastAllowed || peer == null || !ClientVersionPatch.IsEnabled(Feature.FikaContinuity))
                {
                    if (local != null) EndFast();
                    return;
                }
                if (local != null && (!ReferenceEquals(peer,local.Peer) || !Valid(local)))
                {
                    EndFast();
                    return;
                }
                if (local == null)
                {
                    var game = Singleton<AbstractGame>.Instance;
                    if (game == null || game.Status != GameStatus.Started) return;
                    var player = Singleton<GameWorld>.Instance?.MainPlayer as LocalPlayer;
                    local = CreateLink(peer,player,false);
                    if (local == null) return;
                    local.Coop = fast.ClientHandler.Invoke(FikaReconnect.ActiveClient,null);
                    if (local.Coop == null)
                    {
                        local = null;
                        return;
                    }
                    Links.Add(peer,local);
                    local.Next = Clock + 1;
                }
                UpdateLink(local,Clock);
            }
            catch (Exception e)
            {
                log.LogError($"Fika fast recovery failed: {e.GetBaseException().Message}");
                if (blocked) Fallback(local, "local verification failed");
                else if (local != null) local.Failed = true;
            }
        }

        private static void UpdateLink(Link link, double now)
        {
            if (link.Failed) return;
            if (!link.Allowed)
            {
                if (link.Offer == null)
                {
                    if (now < link.Next) return;
                    link.Queries++;
                    link.Offer = Negotiate(link);
                    return;
                }
                if (!link.Offer.IsCompleted) return;
                if (link.Offer.Result != FastWindow)
                {
                    link.Offer = null;
                    link.Next = now + 3;
                    link.Failed = link.Queries >= 12;
                    if (link.Failed) log.LogWarning("Fika fast reconnect unavailable after 12 backend checks.");
                    return;
                }
                link.Allowed = true;
                link.Last = link.Next = now;
                log.LogInfo($"Fika {version} fast reconnect negotiated for current raid.");
            }
            if (link.Failure != null)
            {
                Fallback(link,link.Failure);
                return;
            }
            var state = link.Recovery;
            if (!state.Waiting)
            {
                if (link.Grace == 0 || now - link.Last < warningDelay)
                {
                    if (now >= link.Next)
                    {
                        if (link.Grace == 0 && link.Sequence == 5)
                            log.LogWarning("Fika fast reconnect is awaiting the first heartbeat reply. Native timeout still applies.");
                        link.Next = now + 1;
                        Send(link,Message.Hello,++link.Sequence);
                    }
                    return;
                }
                state.Begin(now);
                var ui = UIEventSystem.Instance;
                if (ui != null && (bool)fast.UiEnabled.GetValue(ui))
                {
                    pausedUi = ui;
                    ui.Disable();
                }
                link.Player.Move(Vector2.zero);
                log.LogWarning($"Fika {version} connection interrupted. Retaining scene for {FastWindow}s.");
            }

            if (Input.GetKeyDown(KeyCode.Escape) || state.Expired(now))
            {
                link.Final = true;
                Fallback(link,state.Expired(now) ? $"{FastWindow}s recovery window expired" : "cancelled");
                return;
            }
            if (state.Matched && state.CanResume(now, Settled(link), fast.Silence(link.Peer),
                link.Digest, CharacterDigest(link)))
            {
                state.Waiting = false;
                link.Last = link.Next = now;
                Unlock();
                log.LogInfo($"Fika {version} scene resumed after {now-state.Started:F1}s, {state.Attempts} attempts.");
                return;
            }
            // A valid reply may arrive one frame before Fika drains its callbacks.
            // Due resets Matched for each new request. CanResume rechecks the digest.
            if (!state.Due(now)) return;
            var settled = Settled(link);
            link.Digest = settled ? CharacterDigest(link) : 0;
            Send(link, Message.Check, ++link.Sequence, link.Digest);
            log.LogInfo($"Fika recovery check {state.Attempts}/{MaxChecks}, seq={link.Sequence}, settled={settled}, ready={link.Digest != 0}, silenceMs={fast.Silence(link.Peer):F0}, mismatches={state.Mismatches}.");
        }

        private static void Fallback(Link link, string cause)
        {
            if (link == null || link.Failed) return;
            link.Failed = true;
            if (link.Final) FikaReconnect.StopRetries();
            log.LogWarning($"Fika fast reconnect stopped: {cause}.");
            ForgetFast(link.Peer);
            // Notify the remote peer when possible. Keep the room membership,
            // then let the existing menu recovery own the local scene teardown.
            try
            {
                fast.Disconnect.Invoke(link.Peer,null);
            }
            catch (Exception error)
            {
                log.LogWarning($"Fika transport teardown failed: {error.GetBaseException().Message}");
            }
            finally { FikaReconnect.RecoverLocally(); }
        }
    }
}
#endif
