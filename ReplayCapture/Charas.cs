using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;

namespace FuruyoniReplayCapture
{
    /// <summary>
    /// 女神（角色）编号 → 显示名。
    /// 游戏的角色名是图片，本地化表里没有文字，所以这里用内置的“武器名”表，可在配置文件里改。
    /// 编号规则（来自游戏角色表 CharacterData）：1~26 = 原版，101+/201+ = 异变（另一种形态），编号 % 100 = 对应的原版女神。
    /// </summary>
    internal static class Charas
    {
        // 名字按用户提供的对照表（繁体象征武器名），表里缺的 106/113/116/216/226 按 sdrice.name/random 的组卡器补全。
        private static readonly Dictionary<int, string> Default = new()
        {
            [1] = "刀", [101] = "古刀", [201] = "心",
            [2] = "薙刀", [102] = "琵琶", [202] = "拒",
            [3] = "銃", [103] = "炎",
            [4] = "扇", [104] = "笛", [204] = "恐怖",
            [5] = "忍", [105] = "戰略", [205] = "電子",
            [6] = "傘", [106] = "社交",
            [7] = "書", [107] = "經",
            [8] = "錘", [108] = "鐵砧",
            [9] = "毒", [109] = "絆",
            [10] = "絡繰", [110] = "機器", [210] = "友情",
            [11] = "騎", [111] = "新型",
            [12] = "爪", [112] = "嵐",
            [13] = "鐮", [113] = "塵",
            [14] = "旗", [114] = "勾玉",
            [15] = "橇", [115] = "試煉",
            [16] = "鏡", [116] = "花", [216] = "魂",
            [17] = "槳", [117] = "信賴",
            [18] = "兜",
            [19] = "槤枷", [119] = "終端",
            [20] = "面具",
            [21] = "劍",
            [22] = "衣", [122] = "遺物",
            [23] = "算盤",
            [24] = "鋸",
            [25] = "弓",
            [26] = "槍過去", [126] = "槍現在", [226] = "槍未來",
        };
        /// <summary>筛选按钮上用的原版名（和具体形态名不同时）。</summary>
        private static readonly Dictionary<int, string> BaseLabel = new() { [26] = "槍" };

        private static ConfigEntry<string> _names;
        private static Dictionary<int, string> _map = new(Default);

        public static void Bind(ConfigFile cfg)
        {
            _names = cfg.Bind("Library", "MegamiNames", "",
                "自定义女神显示名，格式：编号=名字，逗号分隔，例如 106=簪,113=鐮A1。编号见日志或录像库。留空 = 用内置名字。");
            foreach (var part in _names.Value.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split('=', 2);
                if (kv.Length == 2 && int.TryParse(kv[0].Trim(), out var id) && kv[1].Trim().Length > 0) { _map[id] = kv[1].Trim(); _overridden.Add(id); }
            }
        }

        /// <summary>原版女神编号（异变形态归到原版）。</summary>
        public static int Base(int id) => id <= 0 ? id : (id % 100 == 0 ? id : id % 100);

        public static string BaseName(int baseId) =>
            BaseLabel.TryGetValue(baseId, out var l) && !_overridden.Contains(baseId) ? l : _map.TryGetValue(baseId, out var n) ? n : "#" + baseId;
        private static readonly HashSet<int> _overridden = new();

        /// <summary>具体形态的名字，例如 101 → 刀(A1)。</summary>
        public static string Name(int id)
        {
            if (_map.TryGetValue(id, out var exact)) return exact;
            int b = Base(id), v = id / 100;
            string bn = BaseName(b);
            if (v == 0) return bn;
            // 26 号的不同形态（o1/o2/o3）不是异变，只标序号
            return b == 26 ? $"{bn}{v + 1}" : b == 16 && v == 2 ? $"{bn}(AA)" : $"{bn}(A{v})";
        }

        public static string Names(IEnumerable<int> ids) => string.Join("/", ids.Select(Name));
    }
}
