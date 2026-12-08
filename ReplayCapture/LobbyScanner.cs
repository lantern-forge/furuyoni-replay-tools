using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using Il2CppFuruyoni.Core.Data.Messages;
using Il2CppSteamworks;
using UnityEngine;

namespace FuruyoniReplayCapture
{
    /// <summary>一个大厅房间的信息（来自 Steam 大厅数据，不依赖游戏界面）。</summary>
    internal class RoomInfo
    {
        public ulong LobbyId, Host, Host2;
        public string Name1 = "", Name2 = "";
        public int Status, Season = -1, CardPool, Rule, Mode, Version, SpectatingLimit, TimeLimit, RoomLimit;
        public bool IsRank;
        public int Rank1 = -1, Rank2 = -1;      // 段位：0 = 一段 … 9 = 十段，-1 = 未知
        public float SeenAt;
        // 双方阵容（女神 id）：负数 = 被禁用，0 = 还没选。三拾一舍每人 3 个，其他规则每人 2 个
        public int[] Chars1 = Array.Empty<int>(), Chars2 = Array.Empty<int>();
        public bool HasLineup => Chars1.Length > 0 || Chars2.Length > 0;
        public string Name => $"{Name1} vs {Name2}";

        public SimpleLobbyInfo ToSimple()
        {
            return new SimpleLobbyInfo
            {
                LobbyId = LobbyId, Mode = Mode, CardPool = CardPool, TimeLimit = TimeLimit, RoomLimit = RoomLimit,
                SpectatingLimit = SpectatingLimit, Rule = Rule, Version = Version, Status = Status, IsRank = IsRank,
                PlayerName = Name1, PlayerIdentity = Host, PlayerName2 = Name2, PlayerIdentity2 = Host2,
                PlayerRank = Math.Max(0, Rank1), PlayerRank2 = Math.Max(0, Rank2),
            };
        }
    }

    /// <summary>
    /// 自己向 Steam 查询房间列表（与游戏 RoomList 相同的条件：V=版本、T=0、全球范围），
    /// 再解析每个大厅的 L_META（base64 的 MessagePack，字段名为键）、S（状态）、R（是否排位）、SEASON。
    /// </summary>
    internal static class LobbyScanner
    {
        public static readonly Dictionary<ulong, RoomInfo> Rooms = new();
        public static float LastScan = -999f;
        public static string LastError = "";
        private static ulong _call;           // 进行中的 SteamAPICall_t
        private static float _callAt;
        private static bool _loggedSample;
        private static int _lastCount = -1;

        public static bool Busy => _call != 0;

        public static void Tick(float interval)
        {
            float now = Time.realtimeSinceStartup;
            try
            {
                if (_call != 0) { Poll(now); return; }
                if (now - LastScan < interval) return;
                Request(now);
            }
            catch (Exception e)
            {
                LastError = e.Message;
                Plugin.L.LogWarning($"LobbyScanner: {e}");
                _call = 0; LastScan = now;
            }
        }

        public static void ForceSoon() => LastScan = -999f;

        /// <summary>把游戏房间列表里的条目转成 RoomInfo（赛季从大厅数据读）。</summary>
        public static RoomInfo FromSimple(SimpleLobbyInfo s)
        {
            if (Rooms.TryGetValue(s.LobbyId, out var known)) return known;
            var r = new RoomInfo
            {
                LobbyId = s.LobbyId, Host = s.PlayerIdentity, Host2 = s.PlayerIdentity2,
                Name1 = s.PlayerName ?? "", Name2 = s.PlayerName2 ?? "", Status = s.Status, CardPool = s.CardPool,
                Rule = s.Rule, Mode = s.Mode, Version = s.Version, SpectatingLimit = s.SpectatingLimit, IsRank = s.IsRank,
                Rank1 = s.PlayerRank, Rank2 = s.PlayerRank2,
            };
            try
            {
                var id = new CSteamID { m_SteamID = s.LobbyId };
                if (int.TryParse(SteamMatchmaking.GetLobbyData(id, "SEASON"), out var se)) r.Season = se;
                ParseLineup(r, SteamMatchmaking.GetLobbyData(id, "L_C"));
            }
            catch { }
            return r;
        }

        /// <summary>
        /// 大厅数据 "L_C"：房主的女神在前、另一方在后，用逗号连接；被禁用的取负数，没选的是 0。
        /// </summary>
        internal static void ParseLineup(RoomInfo r, string s)
        {
            if (string.IsNullOrEmpty(s)) return;
            var ids = new List<int>();
            foreach (var p in s.Split(','))
                if (int.TryParse(p.Trim(), out var v)) ids.Add(v);
            if (ids.Count == 0) return;
            int per = r.Rule == 2 ? 3 : 2;
            if (ids.Count != per * 2) per = (ids.Count + 1) / 2;
            r.Chars1 = ids.GetRange(0, Math.Min(per, ids.Count)).ToArray();
            r.Chars2 = ids.Count > per ? ids.GetRange(per, ids.Count - per).ToArray() : Array.Empty<int>();
        }

        private static void Request(float now)
        {
            SteamMatchmaking.AddRequestLobbyListStringFilter("V", Application.version, ELobbyComparison.k_ELobbyComparisonEqual);
            SteamMatchmaking.AddRequestLobbyListStringFilter("T", "0", ELobbyComparison.k_ELobbyComparisonEqual);
            SteamMatchmaking.AddRequestLobbyListStringFilter("S", "3", ELobbyComparison.k_ELobbyComparisonEqual); // 只要对局中的
            int season = Filters.SingleSeason();
            if (season >= 0)
                SteamMatchmaking.AddRequestLobbyListStringFilter("SEASON", season.ToString(), ELobbyComparison.k_ELobbyComparisonEqual);
            SteamMatchmaking.AddRequestLobbyListDistanceFilter(ELobbyDistanceFilter.k_ELobbyDistanceFilterWorldwide);
            SteamMatchmaking.AddRequestLobbyListResultCountFilter(100);
            _call = SteamMatchmaking.RequestLobbyList().m_SteamAPICall;
            _callAt = now;
        }

        private static void Poll(float now)
        {
            var h = new SteamAPICall_t { m_SteamAPICall = _call };
            bool failed;
            if (!SteamUtils.IsAPICallCompleted(h, out failed))
            {
                if (now - _callAt > 20f) { LastError = "lobby list timeout"; Plugin.L.LogWarning("Lobby scan timed out"); _call = 0; LastScan = now; }
                return;
            }
            // 结果结构体已被 Steamworks.NET 的回调分发取走，直接按索引读到无效 ID 为止
            _call = 0; LastScan = now;
            int count = 0;
            var seen = new HashSet<ulong>();
            for (int i = 0; i < 200; i++)
            {
                var id = SteamMatchmaking.GetLobbyByIndex(i);
                if (!id.IsValid()) break;
                count++;
                var r = Parse(id, now);
                if (r == null) continue;
                Rooms[r.LobbyId] = r;
                seen.Add(r.LobbyId);
            }
            // 本次没出现的房间（已结束）移除
            var stale = new List<ulong>();
            foreach (var k in Rooms.Keys) if (!seen.Contains(k)) stale.Add(k);
            foreach (var k in stale) Rooms.Remove(k);
            if (count != _lastCount)
                Plugin.L.LogInfo($"Lobby scan: {count} lobbies in game, {seen.Count} parsed");
            _lastCount = count;
            LastError = "";
        }

        internal static RoomInfo Parse(CSteamID id, float now)
        {
            string meta = SteamMatchmaking.GetLobbyData(id, "L_META");
            if (string.IsNullOrEmpty(meta)) return null;
            Dictionary<string, object> m;
            try { m = MiniMsgPack.ReadMap(Convert.FromBase64String(meta)); }
            catch (Exception e) { if (!_loggedSample) Plugin.L.LogWarning($"L_META parse failed: {e.Message}"); return null; }
            if (m == null) return null;

            var r = new RoomInfo
            {
                LobbyId = id.m_SteamID,
                Host = U64(m, "PlayerIdentity"), Host2 = U64(m, "PlayerIdentity2"),
                Name1 = Str(m, "PlayerName"), Name2 = Str(m, "PlayerName2"),
                Mode = I32(m, "Mode"), CardPool = I32(m, "CardPool"), Rule = I32(m, "Rule"), Version = I32(m, "Version"),
                SpectatingLimit = I32(m, "SpectatingLimit"), TimeLimit = I32(m, "TimeLimit"), RoomLimit = I32(m, "RoomLimit"),
                Status = I32(m, "Status"), IsRank = I32(m, "IsRank") != 0,
                SeenAt = now,
                Rank1 = m.ContainsKey("PlayerRank") ? I32(m, "PlayerRank") : -1,
                Rank2 = m.ContainsKey("PlayerRank2") ? I32(m, "PlayerRank2") : -1,
            };
            if (int.TryParse(SteamMatchmaking.GetLobbyData(id, "S"), out var s)) r.Status = s;
            if (int.TryParse(SteamMatchmaking.GetLobbyData(id, "R"), out var rk)) r.IsRank = rk != 0;
            if (int.TryParse(SteamMatchmaking.GetLobbyData(id, "SEASON"), out var se)) r.Season = se;
            if (int.TryParse(SteamMatchmaking.GetLobbyData(id, "CP"), out var cp)) r.CardPool = cp;
            ParseLineup(r, SteamMatchmaking.GetLobbyData(id, "L_C"));

            if (!_loggedSample)
            {
                _loggedSample = true;
                var sb = new StringBuilder();
                foreach (var kv in m) sb.Append(kv.Key).Append('=').Append(kv.Value is byte[] ? "bin" : kv.Value).Append(' ');
                int n = SteamMatchmaking.GetLobbyDataCount(id);
                sb.Append("| lobbyData:");
                for (int i = 0; i < n; i++)
                {
                    string k, v;
                    if (SteamMatchmaking.GetLobbyDataByIndex(id, i, out k, 64, out v, 256) && k != "L_META")
                        sb.Append(' ').Append(k).Append('=').Append(v);
                }
                Plugin.L.LogInfo($"Sample lobby {r.LobbyId}: {sb}");
            }
            return r;
        }

        private static object Get(Dictionary<string, object> m, string k) => m.TryGetValue(k, out var v) ? v : null;
        private static int I32(Dictionary<string, object> m, string k) => Get(m, k) switch
        {
            long l => (int)l, ulong u => (int)u, bool b => b ? 1 : 0, _ => 0,
        };
        private static ulong U64(Dictionary<string, object> m, string k) => Get(m, k) switch
        {
            long l => (ulong)l, ulong u => u, _ => 0,
        };
        private static string Str(Dictionary<string, object> m, string k) => Get(m, k) as string ?? "";
    }

    /// <summary>够用的 MessagePack 读取器（只读顶层 map，嵌套值尽量解析）。</summary>
    internal static class MiniMsgPack
    {
        public static Dictionary<string, object> ReadMap(byte[] b)
        {
            int p = 0;
            return Read(b, ref p) as Dictionary<string, object>;
        }

        private static object Read(byte[] b, ref int p)
        {
            byte c = b[p++];
            if (c <= 0x7f) return (long)c;
            if (c >= 0xe0) return (long)(sbyte)c;
            if ((c & 0xf0) == 0x80) return Map(b, ref p, c & 0x0f);
            if ((c & 0xf0) == 0x90) return Arr(b, ref p, c & 0x0f);
            if ((c & 0xe0) == 0xa0) return Str(b, ref p, c & 0x1f);
            switch (c)
            {
                case 0xc0: return null;
                case 0xc2: return false;
                case 0xc3: return true;
                case 0xc4: return Bin(b, ref p, b[p++]);
                case 0xc5: return Bin(b, ref p, BE(b, ref p, 2));
                case 0xc6: return Bin(b, ref p, BE(b, ref p, 4));
                case 0xca: p += 4; return 0L;
                case 0xcb: p += 8; return 0L;
                case 0xcc: return (long)b[p++];
                case 0xcd: return (long)BE(b, ref p, 2);
                case 0xce: return (long)BE(b, ref p, 4);
                case 0xcf: return BE(b, ref p, 8);
                case 0xd0: return (long)(sbyte)b[p++];
                case 0xd1: return (long)(short)BE(b, ref p, 2);
                case 0xd2: return (long)(int)BE(b, ref p, 4);
                case 0xd3: return (long)BE(b, ref p, 8);
                case 0xd9: return Str(b, ref p, b[p++]);
                case 0xda: return Str(b, ref p, (int)BE(b, ref p, 2));
                case 0xdb: return Str(b, ref p, (int)BE(b, ref p, 4));
                case 0xdc: return Arr(b, ref p, (int)BE(b, ref p, 2));
                case 0xdd: return Arr(b, ref p, (int)BE(b, ref p, 4));
                case 0xde: return Map(b, ref p, (int)BE(b, ref p, 2));
                case 0xdf: return Map(b, ref p, (int)BE(b, ref p, 4));
                default: throw new FormatException($"msgpack type 0x{c:x2}");
            }
        }

        private static ulong BE(byte[] b, ref int p, int n)
        {
            ulong v = 0;
            for (int i = 0; i < n; i++) v = (v << 8) | b[p++];
            return v;
        }

        private static string Str(byte[] b, ref int p, int n) { var s = Encoding.UTF8.GetString(b, p, n); p += n; return s; }
        private static byte[] Bin(byte[] b, ref int p, ulong n) { var r = new byte[n]; Array.Copy(b, p, r, 0, (int)n); p += (int)n; return r; }
        private static object[] Arr(byte[] b, ref int p, int n) { var a = new object[n]; for (int i = 0; i < n; i++) a[i] = Read(b, ref p); return a; }
        private static Dictionary<string, object> Map(byte[] b, ref int p, int n)
        {
            var m = new Dictionary<string, object>();
            for (int i = 0; i < n; i++) { var k = Read(b, ref p); var v = Read(b, ref p); m[k?.ToString() ?? ""] = v; }
            return m;
        }
    }
}
