using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using Il2CppFuruyoniUI;
using Il2CppFuruyoniUI.Config;
using Il2CppFuruyoniUI.MenuGroup;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using Object = UnityEngine.Object;

namespace FuruyoniReplayCapture
{
    /// <summary>
    /// 比赛类型筛选：赛季（大厅数据 SEASON）、卡池（CardPool）、规则（Rule）。
    /// 选项列表和名字直接取自游戏自己的配置（房间列表筛选 / 创建房间界面用的 OptionsConfig），
    /// 名字用游戏的 LocalizationManager.UIText 翻译。空集合 = 不限。
    /// </summary>
    internal static class Filters
    {
        public class Option { public int Value; public string Key, Label; }
        public class Dim
        {
            public string Title;
            public ConfigEntry<string> Entry;
            public List<Option> Options = new();
            public HashSet<int> Selected = new();
            public bool Matches(int v) => Selected.Count == 0 || Selected.Contains(v);
        }

        public static readonly Dim Season = new() { Title = "赛季" };
        public static readonly Dim CardPool = new() { Title = "卡池" };
        public static readonly Dim Rule = new() { Title = "规则" };
        public static readonly Dim[] All = { Season, CardPool, Rule };
        public static bool OptionsLoaded;

        // ---- 段位：最低段位（-1 = 不限）；Both = 双方都要达到，否则任一方达到即可
        public static ConfigEntry<int> MinRankEntry;
        public static ConfigEntry<bool> RankBothEntry;
        public static int MinRank => MinRankEntry?.Value ?? -1;
        public static bool RankBoth => RankBothEntry?.Value ?? true;
        public const int RankCount = 10;
        private static readonly string[] RankNames = { "一段", "二段", "三段", "四段", "五段", "六段", "七段", "八段", "九段", "十段" };
        public static string RankName(int r) => r >= 0 && r < RankNames.Length ? RankNames[r] : r < 0 ? "?" : (r + 1) + "段";

        public static void SetMinRank(int r) { MinRankEntry.Value = r; LobbyScanner.ForceSoon(); }
        public static void SetRankBoth(bool b) { RankBothEntry.Value = b; LobbyScanner.ForceSoon(); }

        public static bool MatchRank(RoomInfo r)
        {
            int min = MinRank;
            if (min < 0) return true;
            return RankBoth ? r.Rank1 >= min && r.Rank2 >= min : Math.Max(r.Rank1, r.Rank2) >= min;
        }

        public static void Bind(ConfigFile cfg)
        {
            Season.Entry = cfg.Bind("Filter", "Seasons", "", "只保存这些赛季的比赛（游戏内部数值，逗号分隔；空 = 不限）。可在 F9 面板里勾选。");
            CardPool.Entry = cfg.Bind("Filter", "CardPools", "", "只保存这些卡池的比赛（同上）。");
            Rule.Entry = cfg.Bind("Filter", "Rules", "", "只保存这些规则的比赛（同上）。");
            MinRankEntry = cfg.Bind("Filter", "MinRank", -1, "只保存对战者段位不低于此值的比赛：0 = 一段，1 = 二段 … 9 = 十段；-1 = 不限。可在 F9 面板里选。");
            RankBothEntry = cfg.Bind("Filter", "MinRankBothPlayers", true, "true = 双方都要达到最低段位；false = 任一方达到即可。");
            foreach (var d in All)
                foreach (var s in d.Entry.Value.Split(',', StringSplitOptions.RemoveEmptyEntries))
                    if (int.TryParse(s.Trim(), out var v)) d.Selected.Add(v);
        }

        public static void Toggle(Dim d, int value)
        {
            if (!d.Selected.Remove(value)) d.Selected.Add(value);
            d.Entry.Value = string.Join(",", d.Selected.OrderBy(x => x));
            LobbyScanner.ForceSoon();
        }

        public static void Clear(Dim d)
        {
            d.Selected.Clear();
            d.Entry.Value = "";
            LobbyScanner.ForceSoon();
        }

        public static bool Match(RoomInfo r) =>
            (Season.Selected.Count == 0 || Season.Selected.Any(v => SeasonVersion(v) == r.Season))
            && CardPool.Matches(r.CardPool) && Rule.Matches(r.Rule) && MatchRank(r);

        /// <summary>
        /// 赛季选项值 → 大厅数据 SEASON 里存的版本号（与 RoomList.RefreshRoomList 相同：0 = 最新版，其它 = S10-2）。
        /// </summary>
        public static int SeasonVersion(int option)
        {
            try { return option == 0 ? Il2CppFuruyoni.Constants.GameVersion.LATEST : Il2CppFuruyoni.Constants.GameVersion.S10_2; }
            catch { return -1; }
        }

        /// <summary>只选了一个赛季时，可以直接让 Steam 按赛季过滤（返回版本号）。</summary>
        public static int SingleSeason() => Season.Selected.Count == 1 ? SeasonVersion(Season.Selected.First()) : -1;

        /// <summary>房间的赛季版本号 → 显示名。</summary>
        public static string SeasonLabel(int version)
        {
            foreach (var o in Season.Options) if (SeasonVersion(o.Value) == version) return o.Label;
            return version.ToString();
        }

        public static string Describe()
        {
            string D(Dim d) => d.Selected.Count == 0 ? "不限"
                : string.Join("/", d.Selected.Select(v => d.Options.FirstOrDefault(o => o.Value == v)?.Label ?? v.ToString()));
            string rk = MinRank < 0 ? "不限" : $"{RankName(MinRank)}及以上（{(RankBoth ? "双方" : "任一方")}）";
            return $"赛季:{D(Season)} 卡池:{D(CardPool)} 规则:{D(Rule)} 段位:{rk}";
        }

        public static string Label(Dim d, int v) => d.Options.FirstOrDefault(o => o.Value == v)?.Label ?? v.ToString();

        /// <summary>从游戏配置读取选项（菜单场景加载后才有）。</summary>
        public static void TryLoadOptions()
        {
            if (OptionsLoaded) return;
            try
            {
                OptionsConfig season = null, cardPool = null, rule = null;
                var menu = MenuScene.Instance;
                if (menu != null) { season = menu.seasonConfigData; cardPool = menu.cardPoolConfigData; rule = menu.ruleConfigData; }
                var rl = Object.FindObjectOfType<RoomList>(true);
                if (rl != null) { season ??= rl.seasonConfigData; cardPool ??= rl.cardPoolConfigData; }
                if (season == null || cardPool == null || rule == null) return;
                Fill(Season, season); Fill(CardPool, cardPool); Fill(Rule, rule);
                OptionsLoaded = true;
                foreach (var d in All)
                    Plugin.L.LogInfo($"Filter options {d.Title}: " + string.Join(", ", d.Options.Select(o => $"{o.Value}={o.Label}({o.Key})")));
            }
            catch (Exception e) { Plugin.L.LogWarning($"Load filter options failed: {e.Message}"); OptionsLoaded = true; }
        }

        /// <summary>重新翻译选项名（游戏语言可能在加载后才切换）。</summary>
        public static void Relabel()
        {
            foreach (var d in All) foreach (var o in d.Options) o.Label = Localize(o.Key);
        }

        private static void Fill(Dim d, OptionsConfig cfg)
        {
            d.Options.Clear();
            var opts = cfg.Options;
            if (opts == null) return;
            for (int i = 0; i < opts.Length; i++)
            {
                var o = opts[i];
                if (o == null) continue;
                if (o.OptionValue == 100) continue; // “全部”选项
                if (d.Options.Any(x => x.Value == o.OptionValue)) continue;
                d.Options.Add(new Option { Value = o.OptionValue, Key = o.OptionKey, Label = Localize(o.OptionKey) });
            }
        }

        private static string Localize(string key)
        {
            try
            {
                // 选项按钮用的是 Unity Localization 的 "UI" 表（UIButtonGroup → CommonUtility.SetLocalizedString）
                var db = UnityEngine.Localization.Settings.LocalizationSettings.StringDatabase;
                if (db != null)
                {
                    var s = db.GetLocalizedString(
                        (UnityEngine.Localization.Tables.TableReference)"UI",
                        (UnityEngine.Localization.Tables.TableEntryReference)key,
                        null, UnityEngine.Localization.Settings.FallbackBehavior.UseProjectSettings,
                        new Il2CppReferenceArray<Il2CppSystem.Object>(0));
                    if (!string.IsNullOrEmpty(s) && !s.StartsWith("No translation")) return s;
                }
            }
            catch (Exception e) { Plugin.L.LogWarning($"Localize {key}: {e.Message}"); }
            try
            {
                var lm = LocalizationManager.Instance;
                if (lm != null)
                {
                    var s = lm.UIText(key, new Il2CppReferenceArray<Il2CppSystem.Object>(0));
                    if (!string.IsNullOrEmpty(s)) return s;
                }
            }
            catch { }
            return key;
        }
    }
}
