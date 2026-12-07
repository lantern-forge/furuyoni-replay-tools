using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using HarmonyLib;
using Il2CppFuruyoniNetwork.Server;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppSteamworks;
using UnityEngine;

namespace FuruyoniReplayCapture
{
    /// <summary>
    /// 通道 3（观战）消息分流。
    ///
    /// 游戏里有两类代码读通道 3：
    ///  - SteamAudienceConnection.RefreshMessageOnChannel：观众端，只要自己房主发来的消息，别人的直接丢弃；
    ///  - SteamLocalServer.ReceiveAudienceMessages：自己作为对局玩家时，给看自己的观众回数据。
    /// 后台同时观战多个房间时，这些调用会互相“抢”消息。这里在最底层的
    /// SteamNetworkingMessages.ReceiveMessagesOnChannel 上做分流：真正从 Steam 收到的消息先放进待领取队列，
    /// 每个调用方只拿到属于它的那部分（消息指针原样交给游戏，由游戏自己 Release）。
    /// 没有后台观战时完全不介入。
    /// </summary>
    internal static class Net
    {
        private enum Ctx { None, Audience, HostServer }

        private static Ctx _ctx;
        private static ulong _ctxHost;
        private static bool _real;

        private struct Pending { public IntPtr Msg; public ulong Sender; public float Time; }
        private static readonly List<Pending> Queue = new();
        private static readonly Dictionary<ulong, float> AudienceHosts = new(); // 最近在拉数据的观战房主
        private static Il2CppStructArray<IntPtr> _buf;
        public static long Received, Expired;

        private static bool Active => MultiWatch.ActiveCount > 0 || Queue.Count > 0;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(SteamAudienceConnection), "RefreshMessageOnChannel")]
        private static void Audience_Prefix(SteamAudienceConnection __instance)
        {
            _ctx = Ctx.Audience;
            try { _ctxHost = __instance.watchPlayerIdentity.m_SteamID; } catch { _ctxHost = 0; }
            AudienceHosts[_ctxHost] = Time.realtimeSinceStartup;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(SteamAudienceConnection), "RefreshMessageOnChannel")]
        private static void Audience_Postfix() => _ctx = Ctx.None;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(SteamLocalServer), "ReceiveAudienceMessages")]
        private static void Host_Prefix() => _ctx = Ctx.HostServer;

        [HarmonyPostfix]
        [HarmonyPatch(typeof(SteamLocalServer), "ReceiveAudienceMessages")]
        private static void Host_Postfix() => _ctx = Ctx.None;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(SteamNetworkingMessages), nameof(SteamNetworkingMessages.ReceiveMessagesOnChannel))]
        private static bool Receive_Prefix(int nLocalChannel, Il2CppStructArray<IntPtr> ppOutMessages, int nMaxMessages,
            ref int __result)
        {
            if (_real || nLocalChannel != 3 || !Active) return true;
            try
            {
                PumpReal();
                int n = 0;
                float now = Time.realtimeSinceStartup;
                int max = Math.Min(nMaxMessages, ppOutMessages?.Length ?? 0);
                for (int i = 0; i < Queue.Count && n < max;)
                {
                    if (Wants(Queue[i].Sender, now))
                    {
                        ppOutMessages[n++] = Queue[i].Msg;
                        Queue.RemoveAt(i);
                    }
                    else i++;
                }
                __result = n;
                return false;
            }
            catch (Exception e)
            {
                Plugin.L.LogError($"Net demux failed: {e}");
                __result = 0;
                return false;
            }
        }

        private static bool Wants(ulong sender, float now)
        {
            switch (_ctx)
            {
                case Ctx.Audience:
                    return sender == _ctxHost;
                default:
                    // 自己对局的观众（或未知调用方）：拿走所有“不是我们正在观战的房主”发来的消息
                    if (MultiWatch.IsWatchedHost(sender)) return false;
                    return !(AudienceHosts.TryGetValue(sender, out var t) && now - t < 10f);
            }
        }

        private static void PumpReal()
        {
            _buf ??= new Il2CppStructArray<IntPtr>(64);
            float now = Time.realtimeSinceStartup;
            for (int round = 0; round < 8; round++)
            {
                int n;
                _real = true;
                try { n = SteamNetworkingMessages.ReceiveMessagesOnChannel(3, _buf, 64); }
                finally { _real = false; }
                if (n <= 0) break;
                for (int i = 0; i < n; i++)
                {
                    IntPtr p = _buf[i];
                    if (p == IntPtr.Zero) continue;
                    // SteamNetworkingMessage_t: m_identityPeer @16，其中 steamID64 @24
                    ulong sender = (ulong)Marshal.ReadInt64(p, 24);
                    Queue.Add(new Pending { Msg = p, Sender = sender, Time = now });
                    Received++;
                }
                if (n < 64) break;
            }
            // 30 秒没人领取的消息：释放
            for (int i = Queue.Count - 1; i >= 0; i--)
            {
                if (now - Queue[i].Time <= 30f) continue;
                try { SteamNetworkingMessage_t.Release(Queue[i].Msg); } catch { }
                Queue.RemoveAt(i);
                Expired++;
            }
        }
    }
}
