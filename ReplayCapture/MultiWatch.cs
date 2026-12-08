using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Il2CppFuruyoni.Core;
using Il2CppFuruyoni.Core.Data.Messages;
using Il2CppFuruyoniNetwork.Server;
using Il2CppFuruyoniReplay;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppNekonabe.Framework.Utils;
using Il2CppSteamworks;
using UnityEngine;
using UnityEngine.Events;

namespace FuruyoniReplayCapture
{
    /// <summary>
    /// 方案 B：后台同时观战多个房间（不显示画面，只收数据），结束时自己拼出 ReplayFile 保存。
    ///
    /// 依据（反汇编）：
    ///  - SteamAudienceConnection 每个实例独立维护请求序号，向房主轮询录像（通道 3）。
    ///  - 房主只接受同一 Steam 大厅成员的 P2P 会话 → 每个房间都要先 JoinLobby。
    ///  - 但 RefreshMessageOnChannel 会把“不是自己房主”发来的消息直接丢掉，多个连接会互相抢消息，
    ///    消息分流见 Net.cs。房间来源见 LobbyScanner.cs（直接查 Steam，不依赖游戏界面）。
    /// </summary>
    internal static class MultiWatch
    {
        private enum St { Joining, Connecting, Watching, Done, Failed }

        private class Watch
        {
            public ulong Lobby, Host;
            public string Name, Tags = "";
            public SimpleLobbyInfo Info;
            public RoomInfo Room;
            public bool Manual;
            public St State;
            public float Since, LastData;
            public SteamAudienceConnection Conn;
            public AudienceInitGameMessage Init;
            public readonly SortedDictionary<int, ReplayRecord> Records = new();
            public bool Ended;
            public string Key;
            public int LastLogged = -1;
        }

        private const float JoinTimeout = 20f;
        private const float InitTimeout = 60f;
        private const float StallTimeout = 300f;
        private const float RetryCooldown = 300f;

        private static readonly Dictionary<ulong, Watch> Watches = new();      // lobby -> watch
        private static readonly Dictionary<ulong, float> Cooldown = new();     // lobby -> retry time
        public static int SavedCount;
        private static float Now => Time.realtimeSinceStartup;

        public static bool IsBusyLobby(ulong lobby) => Watches.ContainsKey(lobby);
        public static int ActiveCount => Watches.Count;

        /// <summary>给面板用的观战状态快照。</summary>
        public class View
        {
            public RoomInfo Room;
            public string State;
            public bool Watching;
            public int Records;
            public float Ago;
        }

        public static View Get(ulong lobby)
        {
            if (!Watches.TryGetValue(lobby, out var w)) return null;
            return new View
            {
                Room = w.Room, State = StateText(w.State), Watching = w.State == St.Watching,
                Records = w.Records.Count, Ago = Now - w.LastData,
            };
        }

        public static IEnumerable<RoomInfo> WatchedRooms() => Watches.Values.Select(w => w.Room).Where(r => r != null).ToList();

        /// <summary>自己是这场比赛的玩家（不能观战自己）。</summary>
        public static bool IsMine(RoomInfo r)
        {
            try { var me = SteamUser.GetSteamID().m_SteamID; return r.Host == me || r.Host2 == me; }
            catch { return false; }
        }

        public static bool CanWatch(RoomInfo r) =>
            r != null && r.Status == 3 && r.SpectatingLimit != 0 && r.Host != 0 && r.LobbyId != Patrol.CurrentLobby && r.LobbyId != Patrol.OnceLobby && !IsMine(r);

        /// <summary>手动开始观战某个房间（不受上限和冷却限制）。</summary>
        public static void StartManual(RoomInfo r)
        {
            if (!CanWatch(r) || Watches.ContainsKey(r.LobbyId)) return;
            Start(r, Now);
            Watches[r.LobbyId].Manual = true;
        }

        /// <summary>手动停止观战某个房间，已收到的数据直接丢弃。</summary>
        public static void StopDiscard(ulong lobby, bool handOver = false)
        {
            if (!Watches.TryGetValue(lobby, out var w)) return;
            Plugin.L.LogInfo(handOver ? $"[bg {lobby}] handed over to on-screen spectating ({w.Records.Count} records dropped; the screen watch gets the full log)"
                                      : $"[bg {lobby}] stopped by user, discarding {w.Records.Count} records");
            Finish(w, false);
        }


        // ------------------------------------------------------------------ 调度

        /// <summary>每秒调用：补充新的后台观战、推进各个状态机。</summary>
        public static void Tick()
        {
            float now = Now;
            foreach (var w in Watches.Values.ToList())
            {
                try { Step(w, now); }
                catch (Exception e) { Plugin.L.LogError($"[bg {w.Lobby}] step failed: {e}"); Finish(w, false); }
            }
            if (Plugin.BgEnabled.Value && Watches.Count < Plugin.BgMaxWatchers.Value) TryStartNew(now);
        }

        /// <summary>每帧调用：驱动连接收发数据。</summary>
        public static void Frame()
        {
            foreach (var w in Watches.Values)
            {
                if (w.Conn == null || w.State is St.Done or St.Failed) continue;
                try { w.Conn.RefreshData(); }
                catch (Exception e) { Plugin.L.LogWarning($"[bg {w.Lobby}] RefreshData: {e.Message}"); }
            }
        }

        private static void TryStartNew(float now)
        {
            RoomInfo best = null;
            foreach (var r in LobbyScanner.Rooms.Values)
            {
                if (!CanWatch(r) || Watches.ContainsKey(r.LobbyId)) continue;
                if (Cooldown.TryGetValue(r.LobbyId, out var t) && now < t) continue;
                if (!Filters.Match(r)) continue;
                if (best == null || r.SeenAt > best.SeenAt) best = r;
            }
            if (best == null) return;
            Start(best, now);
        }

        /// <summary>立即停止所有后台观战（不保存）。</summary>
        public static void StopAll()
        {
            foreach (var w in Watches.Values.ToList()) Finish(w, false);
        }

        public static bool IsWatchedHost(ulong host)
        {
            foreach (var w in Watches.Values) if (w.Host == host) return true;
            return false;
        }

        public static IEnumerable<string> Lines()
        {
            float now = Now;
            foreach (var w in Watches.Values)
                yield return $"{w.Name}  [{w.Tags}]  {StateText(w.State)}  记录 {w.Records.Count}" +
                             (w.State == St.Watching ? $"  ({now - w.LastData:F0}s 前)" : "");
        }

        private static string StateText(St s) => s switch
        {
            St.Joining => "加入中", St.Connecting => "连接中", St.Watching => "观战中", St.Done => "完成", _ => "失败",
        };

        private static void Start(RoomInfo room, float now)
        {
            var info = room.ToSimple();
            var w = new Watch
            {
                Lobby = room.LobbyId, Host = room.Host, Info = info, Room = room,
                Name = room.Name, State = St.Joining, Since = now,
                Tags = $"{Filters.SeasonLabel(room.Season)}/{Filters.Label(Filters.CardPool, room.CardPool)}/{Filters.Label(Filters.Rule, room.Rule)}/{Filters.RankName(room.Rank1)}·{Filters.RankName(room.Rank2)}",
            };
            Watches[w.Lobby] = w;
            Cooldown[w.Lobby] = now + RetryCooldown;
            Plugin.L.LogInfo($"[bg {w.Lobby}] start: {w.Name} host={w.Host}");
            SteamMatchmaking.JoinLobby(Sid(w.Lobby));
        }

        private static void Step(Watch w, float now)
        {
            switch (w.State)
            {
                case St.Joining:
                    if (IsMember(w.Lobby))
                    {
                        Plugin.L.LogInfo($"[bg {w.Lobby}] joined lobby after {now - w.Since:F1}s, connecting to host");
                        Connect(w);
                        w.State = St.Connecting; w.Since = now;
                    }
                    else if (now - w.Since > JoinTimeout)
                    {
                        Plugin.L.LogWarning($"[bg {w.Lobby}] join timed out");
                        Finish(w, false);
                    }
                    break;

                case St.Connecting:
                    if (w.Init != null) { w.State = St.Watching; w.LastData = now; break; }
                    if (now - w.Since > InitTimeout)
                    {
                        Plugin.L.LogWarning($"[bg {w.Lobby}] no init message after {InitTimeout}s");
                        Finish(w, false);
                    }
                    break;

                case St.Watching:
                    if (w.Records.Count != w.LastLogged && (w.Records.Count - w.LastLogged >= 50 || w.LastLogged < 0))
                    {
                        w.LastLogged = w.Records.Count;
                        Plugin.L.LogInfo($"[bg {w.Lobby}] records {w.Records.Count}");
                    }
                    if (w.Ended)
                    {
                        Plugin.L.LogInfo($"[bg {w.Lobby}] game ended, records={w.Records.Count}");
                        Finish(w, Save(w, interrupted: false));
                    }
                    else if (now - w.LastData > StallTimeout)
                    {
                        Plugin.L.LogWarning($"[bg {w.Lobby}] stalled for {StallTimeout}s");
                        Finish(w, Plugin.SavePartialOnStall.Value && w.Records.Count > 0 && Save(w, interrupted: true));
                    }
                    break;
            }
        }

        private static void Connect(Watch w)
        {
            var conn = new SteamAudienceConnection(w.Host, w.Info);
            conn.OnStartAudienceGame.AddListener(DelegateSupport.ConvertDelegate<UnityAction<AudienceInitGameMessage>>(
                new Action<AudienceInitGameMessage>(m =>
                {
                    if (w.Init != null) return;
                    w.Init = m;
                    Plugin.L.LogInfo($"[bg {w.Lobby}] init received (localPlayer={m.LocalPlayerId})");
                })));
            conn.OnReceiveAudienceRecords.AddListener(DelegateSupport.ConvertDelegate<UnityAction<AudienceRecordsMessage>>(
                new Action<AudienceRecordsMessage>(m =>
                {
                    w.LastData = Now;
                    var list = m.Records;
                    if (list != null)
                        for (int i = 0; i < list.Count; i++) { var r = list[i]; if (r != null) w.Records[r.Index] = r; }
                    if (m.IsEnd) { w.Ended = true; w.Key = m.ReplayKey; }
                })));
            w.Conn = conn;
            conn.StartConnection();
        }

        private static void Finish(Watch w, bool saved)
        {
            w.State = saved ? St.Done : St.Failed;
            if (saved) SavedCount++;
            try { w.Conn?.CloseConnection(); } catch (Exception e) { Plugin.L.LogWarning($"[bg {w.Lobby}] close: {e.Message}"); }
            // 绝不离开界面本身正在使用的大厅
            if (w.Lobby != Patrol.CurrentLobby)
                try { SteamMatchmaking.LeaveLobby(Sid(w.Lobby)); } catch { }
            Watches.Remove(w.Lobby);
            Cooldown[w.Lobby] = Now + RetryCooldown;
            Plugin.L.LogInfo($"[bg {w.Lobby}] finished, saved={saved}");
        }

        // ------------------------------------------------------------------ 保存

        private static bool Save(Watch w, bool interrupted)
        {
            if (w.Init == null || w.Records.Count == 0) return false;
            try
            {
                var init = w.Init;
                var records = new Il2CppSystem.Collections.Generic.List<ReplayRecord>();
                foreach (var r in w.Records.Values) records.Add(r);

                bool result = false;
                string key = w.Key;
                foreach (var r in w.Records.Values.Reverse())
                {
                    var a = r.Action;
                    if (a == null || a.ActionType != 306 || a.Payload == null) continue;
                    var gr = a.Payload.TryCast<GameResultPayload>();
                    if (gr == null) continue;
                    if (string.IsNullOrEmpty(key)) key = gr.ReplayKey;
                    if (a.PlayerId == init.LocalPlayerId) { result = gr.GameResult == 1; break; }
                }

                var file = new ReplayFile
                {
                    Result = result,
                    LocalPlayerId = init.LocalPlayerId,
                    PlayersMeta = init.PlayersMeta,
                    CharaIds = init.CharaIds,
                    OpponentCharaIds = init.OpponentCharaIds,
                    MatchSetting = init.MatchSetting,
                    InitData = init.InitData,
                    Records = records,
                    Seed = init.InitData != null ? init.InitData.Seed : 0,
                    Time = DateTimeOffset.Now.ToUnixTimeSeconds(),
                    Version = 2,
                    IsDraw = false,
                    IsInterrupted = true, // 与游戏内观战手动保存一致
                    RandomKey = key ?? "",
                };

                Il2CppStructArray<byte> data = NekoUtils.SerializeToBytes<ReplayFile>(file);
                var bytes = new byte[data.Length];
                for (int i = 0; i < bytes.Length; i++) bytes[i] = data[i];

                string root = ReplayManager.Instance != null ? ReplayManager.Instance.ReplayRootPath : null;
                if (string.IsNullOrEmpty(root)) { Plugin.L.LogWarning("[bg] replay root unknown"); return false; }
                Directory.CreateDirectory(root);
                var t = DateTime.Now;
                string path;
                do { path = Path.Combine(root, $"{t:yyyy_MM_dd_HH_mm_ss}.reply"); t = t.AddSeconds(1); }
                while (File.Exists(path));
                File.WriteAllBytes(path, bytes);
                SaveRanks(w, init, Path.GetFileNameWithoutExtension(path));
                ReplayIndex.NotifySaved();
                Plugin.L.LogInfo($"[bg {w.Lobby}] saved {Path.GetFileName(path)} ({bytes.Length} bytes, records={w.Records.Count}, " +
                                 $"end={w.Ended}, partial={interrupted}, result={result})");
                return true;
            }
            catch (Exception e) { Plugin.L.LogError($"[bg {w.Lobby}] save failed: {e}"); return false; }
        }

        /// <summary>录像文件里没有段位：按名字把大厅里的双方段位对应到录像的玩家 1/2，另存一份。</summary>
        private static void SaveRanks(Watch w, AudienceInitGameMessage init, string replayName)
        {
            try
            {
                var info = w.Info;
                if (info == null) return;
                var pm = init.PlayersMeta;
                int RankOf(int pid)
                {
                    string n = pm != null && pm.ContainsKey(pid) ? pm[pid] : null;
                    if (n == null) return -1;
                    if (n == info.PlayerName) return info.PlayerRank;
                    if (n == info.PlayerName2) return info.PlayerRank2;
                    return -1;
                }
                int r1 = RankOf(1), r2 = RankOf(2);
                ReplayIndex.SetRanks(replayName, r1, r2);
                Plugin.L.LogInfo($"[bg {w.Lobby}] ranks P1={Filters.RankName(r1)} P2={Filters.RankName(r2)}");
            }
            catch (Exception e) { Plugin.L.LogWarning($"[bg {w.Lobby}] save ranks: {e.Message}"); }
        }

        // ------------------------------------------------------------------ Steam 工具

        private static CSteamID Sid(ulong id) { var c = new CSteamID(); c.m_SteamID = id; return c; }

        private static bool IsMember(ulong lobby)
        {
            var me = SteamUser.GetSteamID().m_SteamID;
            var l = Sid(lobby);
            int n = SteamMatchmaking.GetNumLobbyMembers(l);
            for (int i = 0; i < n; i++)
                if (SteamMatchmaking.GetLobbyMemberByIndex(l, i).m_SteamID == me) return true;
            return false;
        }
    }
}
