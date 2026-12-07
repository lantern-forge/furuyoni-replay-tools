using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Il2CppFuruyoni.Core;
using Il2CppFuruyoniNetwork;
using Il2CppFuruyoniReplay;
using Il2CppSteamworks;
using UnityEngine;

namespace FuruyoniReplayCapture
{
    /// <summary>
    /// 自己打的对局 / 屏幕观战保存的录像（走游戏的 ReplayManager.SaveReplay）也记下双方段位。
    /// 保存那一刻从游戏里收集“玩家名 → 段位”，等 replay 文件夹里出现新录像，
    /// 用录像里的双方玩家名对上后写进 replay_ranks.json（和后台观战同一份）。
    /// </summary>
    internal static class OwnRanks
    {
        private class Capture
        {
            public DateTime SavedUtc;
            public float Time;
            public Dictionary<string, int> Ranks;
        }

        private static readonly List<Capture> Waiting = new();
        private const float GiveUpAfter = 120f;

        /// <summary>在 ReplayManager.SaveReplay 之前调用（主线程）。</summary>
        public static void OnSave()
        {
            var found = new Dictionary<string, int>();
            var log = new List<string>();

            // strong = 这个来源的 0 一定表示“一段”（而不是没填）
            void Add(string src, string name, int rank, int point, bool strong)
            {
                if (string.IsNullOrEmpty(name)) return;
                log.Add($"{src}:{name}={rank}/{point}");
                if (rank < 0 || rank >= Filters.RankCount) return;
                if (!(strong || rank > 0 || point > 0)) return;
                if (!found.TryGetValue(name, out var old) || rank > old) found[name] = rank;
            }

            void AddList(string src, Il2CppSystem.Collections.Generic.List<PlayerInfo> list)
            {
                if (list == null) return;
                for (int i = 0; i < list.Count; i++)
                {
                    var p = list[i];
                    if (p != null) Add(src, p.playerName, p.playerRank, p.playerRankPoint, false);
                }
            }

            void Try(string src, Action a)
            {
                try { a(); } catch (Exception e) { log.Add($"{src}!{e.Message}"); }
            }

            Try("replay", () => AddList("replay", ReplayManager.Instance?.Players));
            var lc = FuruyoniClient.Lobby;
            if (lc != null)
            {
                Try("room", () => AddList("room", lc.PlayersInRoom));
                Try("lobby", () => AddList("lobby", lc.CurrentRoom?.LobbyPlayers));
                Try("self", () =>
                {
                    var u = lc.UserInfo;
                    if (u != null) Add("self", u.playerName, u.playerRank, u.playerRankPoint, true);
                });
                Try("steam", () =>
                {
                    ulong id = lc.CurrentRoom?.LobbyId ?? 0;
                    if (id == 0) id = lc.SelfMatchLobbyId;
                    if (id == 0) return;
                    var sid = new CSteamID { m_SteamID = id };
                    var r = LobbyScanner.Parse(sid, Time.realtimeSinceStartup);
                    if (r == null) { log.Add($"steam:{id}=无数据"); return; }
                    if (r.Rank1 >= 0) Add("steam", r.Name1, r.Rank1, 0, true);
                    if (r.Rank2 >= 0) Add("steam", r.Name2, r.Rank2, 0, true);
                });
            }

            Plugin.L.LogInfo($"[ranks] 保存录像时收集到：{string.Join("  ", log)} → " +
                             (found.Count == 0 ? "无" : string.Join(", ", found.Select(kv => $"{kv.Key}={Filters.RankName(kv.Value)}"))));
            if (found.Count == 0) return;

            Waiting.Add(new Capture { SavedUtc = DateTime.UtcNow, Time = Time.realtimeSinceStartup, Ranks = found });
            foreach (var s in new[] { 2f, 6f, 15f, 40f, GiveUpAfter + 1f })
                Scheduler.After(s, "ranks", Match);
        }

        /// <summary>把等待中的段位对应到保存后新出现的录像文件。</summary>
        private static void Match()
        {
            if (Waiting.Count == 0) return;
            string root = ReplayIndex.Root;
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return;
            float now = Time.realtimeSinceStartup;

            DateTime oldest = Waiting.Min(c => c.SavedUtc).AddSeconds(-10);
            var files = new DirectoryInfo(root).GetFiles("*.reply")
                .Where(f => f.LastWriteTimeUtc >= oldest)
                .OrderBy(f => f.LastWriteTimeUtc).ToList();

            foreach (var f in files)
            {
                string name = Path.GetFileNameWithoutExtension(f.Name);
                if (ReplayIndex.Rank(name, 1) >= 0 || ReplayIndex.Rank(name, 2) >= 0) continue;   // 已有（例如后台观战）
                ReplayIndex.Entry e;
                try { e = ReplayIndex.Parse(f.FullName, name); }
                catch { continue; }
                if (e == null || e.Bad) continue;

                foreach (var c in Waiting)
                {
                    if (f.LastWriteTimeUtc < c.SavedUtc.AddSeconds(-10)) continue;
                    int r1 = c.Ranks.TryGetValue(e.Name1 ?? "", out var a) ? a : -1;
                    int r2 = c.Ranks.TryGetValue(e.Name2 ?? "", out var b) ? b : -1;
                    if (r1 < 0 && r2 < 0) continue;
                    ReplayIndex.SetRanks(name, r1, r2);
                    Plugin.L.LogInfo($"[ranks] {name}: {e.Name1}={Filters.RankName(r1)}  {e.Name2}={Filters.RankName(r2)}");
                    Waiting.Remove(c);
                    break;
                }
                if (Waiting.Count == 0) return;
            }

            for (int i = Waiting.Count - 1; i >= 0; i--)
            {
                if (now - Waiting[i].Time < GiveUpAfter) continue;
                Plugin.L.LogWarning("[ranks] 保存后没找到对应的录像文件，这局的段位没记上");
                Waiting.RemoveAt(i);
            }
        }
    }
}
