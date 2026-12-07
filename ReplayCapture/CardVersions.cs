using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Il2CppFuruyoni.Constants;
using Il2CppFuruyoni.Core.CardScripts;
using Il2CppFuruyoniUI.Utility;

namespace FuruyoniReplayCapture
{
    /// <summary>
    /// 标出录像牌组里“之后的赛季改订过”的卡。
    /// 游戏给每次改订的卡换一个编号（如 na_01_yurina_o_n_5_s9_2）。从录像所在赛季之后、到当前赛季
    /// （GameVersion.LATEST）为止，逐个赛季看它的实际卡表：第一个“这张卡换成了别的编号”的赛季就是改动的赛季。
    /// 注意不能只用 ScriptUtils.GetCurrentVersionCardNumber(基础编号, 赛季)：再演卡表里很多卡是
    /// re_ 标准编号，要经过 CardToolUtility.ConvertCardNumber 才是实际用的（可能仍是 na_…_s9_2 这样的旧版）。
    /// </summary>
    internal static class CardVersions
    {
        private static List<(int Version, string Label)> _seasons;
        private static int _latest = -1;
        private static bool _broken;
        private static readonly Dictionary<(string, int), string> Memo = new();

        /// <summary>返回“S2-1已改动”这样的标注；没改动或不确定返回 null。season = 录像的赛季版本号。</summary>
        public static string ChangedTag(string num, int season)
        {
            string s = ChangedIn(num, season);
            return s == null ? null : s + "已改动";
        }

        /// <summary>这张卡在录像赛季之后第一次被改订的赛季名；没改过返回 null。</summary>
        public static string ChangedIn(string num, int season)
        {
            if (string.IsNullOrEmpty(num) || season < 0 || _broken) return null;
            if (Memo.TryGetValue((num, season), out var hit)) return hit;
            string result = null;
            try
            {
                Init();
                if (_latest > season)
                {
                    string slot = Slot(num);
                    foreach (var (v, label) in _seasons)
                    {
                        if (v <= season || v > _latest) continue;
                        // 只和同一系列的后续赛季比：新幕（S10-2 一直作为独立赛制保留）不和再演比
                        if (IsRe(v) != IsRe(season)) continue;
                        var cards = CardsIn(v);
                        if (cards.Contains(num)) continue;                  // 这个赛季还在用同一个编号：没改
                        if (cards.Any(c => Slot(c) == slot)) { result = label; break; }   // 同一张卡换了编号：改订了
                        // 这个赛季没有这张卡（比如女神没出场），看不出来，继续看下一个赛季
                    }
                }
            }
            catch (Exception e)
            {
                _broken = true;
                Plugin.L.LogWarning($"CardVersions: {e.Message}");
                return null;
            }
            Memo[(num, season)] = result;
            return result;
        }

        private static readonly Dictionary<int, HashSet<string>> SeasonCards = new();

        /// <summary>再演赛季的版本号是 0x10xx（RE_S1 = 0x1010），新幕是 0x10…0x105。</summary>
        private static bool IsRe(int v) => v >= 0x1000;

        /// <summary>
        /// 某赛季实际使用的全部卡牌编号：GameSeasonInfo.GetAllVersionCards 给出卡表（可能是基础编号，
        /// 或带“!”前缀、固定用某个旧版本的编号），再用和对战服务器相同的 ConvertCardNumber 换成实际编号。
        /// </summary>
        private static HashSet<string> CardsIn(int v)
        {
            if (SeasonCards.TryGetValue(v, out var set)) return set;
            set = new HashSet<string>();
            var arr = GameSeasonInfo.GetAllVersionCards(v);
            if (arr != null)
                for (int i = 0; i < arr.Length; i++)
                {
                    string x = arr[i];
                    if (string.IsNullOrEmpty(x)) continue;
                    string n = CardToolUtility.ConvertCardNumber(x, v);
                    set.Add(string.IsNullOrEmpty(n) ? x.TrimStart('!') : n);
                }
            SeasonCards[v] = set;
            return set;
        }

        /// <summary>同一张卡的各个版本共用的标识：去掉“!”、赛季后缀和 na_/re_ 前缀（na_01_yurina_o_n_5_s9_2 → 01_yurina_o_n_5）。</summary>
        private static string Slot(string num)
        {
            string s = CardToolUtility.RemoveSeason(num.TrimStart('!'));
            return s.Length > 3 && s[2] == '_' ? s.Substring(3) : s;
        }

        private static void Init()
        {
            if (_seasons != null) return;
            _seasons = new List<(int, string)>();
            // 赛季常量是 GameVersion 的静态字段（S1…S10_2、RE_S1、RE_S1_2、RE_S2…、LATEST），用反射读，游戏加新赛季也不用改代码
            foreach (var p in typeof(GameVersion).GetProperties(BindingFlags.Public | BindingFlags.Static))
            {
                if (p.PropertyType != typeof(int)) continue;
                int v = (int)p.GetValue(null);
                if (p.Name == "LATEST") { _latest = v; continue; }
                string label = Label(p.Name);
                if (label != null) _seasons.Add((v, label));
            }
            _seasons = _seasons.OrderBy(x => x.Item1).ToList();
            Plugin.L.LogInfo($"CardVersions: latest={Label(NameOf(_latest)) ?? _latest.ToString()} seasons=" +
                             string.Join(",", _seasons.Select(x => x.Item2)));
            if (Plugin.ReplayDebug.Value)
            {
                // 自检：当前赛季的卡表应该包含当前赛季录像里出现过的所有卡（硬盘缓存里的卡面基本都来自这些录像）
                var cur = CardsIn(_latest);
                var seen = System.IO.Directory.Exists(CardRenderer.Dir)
                    ? System.IO.Directory.GetFiles(CardRenderer.Dir, "card_*.jpg").Select(f => System.IO.Path.GetFileNameWithoutExtension(f).Substring(5)).ToList()
                    : new List<string>();
                var missing = seen.Where(n => !cur.Contains(n)).ToList();
                var raw = GameSeasonInfo.GetAllVersionCards(_latest);
                var rawList = new List<string>();
                if (raw != null) for (int i = 0; i < raw.Length; i++) rawList.Add(raw[i]);
                Plugin.L.LogInfo($"CardVersions raw latest: {rawList.Count} entries, '!'={rawList.Count(x => x != null && x.StartsWith("!"))}, sample: " +
                                 string.Join(",", rawList.Where(x => x != null && (x.StartsWith("!") || x.Contains("yurina_o_n"))).Take(12)));
                Plugin.L.LogInfo($"CardVersions self-check: {cur.Count} cards in latest season, cached {seen.Count}, not in season: {missing.Count} " +
                                 string.Join(",", missing.Take(15)));
                foreach (var (v, label) in _seasons.Where(x => x.Item1 >= 0x105 && x.Item1 <= _latest))
                    Plugin.L.LogInfo($"CardVersions {label}: {CardsIn(v).Count} cards; yurina_o_n_5 = " +
                                     string.Join("/", CardsIn(v).Where(c => Slot(c) == "01_yurina_o_n_5")));
            }
        }

        private static string NameOf(int v)
        {
            foreach (var p in typeof(GameVersion).GetProperties(BindingFlags.Public | BindingFlags.Static))
                if (p.PropertyType == typeof(int) && p.Name != "LATEST" && (int)p.GetValue(null) == v) return p.Name;
            return null;
        }

        /// <summary>RE_S2 → S2-1，RE_S1_2 → S1-2；旧的新幕赛季 S9_2 → 新幕S9-2。</summary>
        private static string Label(string name)
        {
            if (name == null) return null;
            bool re = name.StartsWith("RE_S");
            if (!re && !name.StartsWith("S")) return null;
            var parts = name.Substring(re ? 4 : 1).Split('_');
            if (parts.Length == 0 || !int.TryParse(parts[0], out _)) return null;
            string sub = parts.Length > 1 ? parts[1] : (re ? "1" : null);
            return (re ? "S" : "新幕S") + parts[0] + (sub != null ? "-" + sub : "");
        }
    }
}
