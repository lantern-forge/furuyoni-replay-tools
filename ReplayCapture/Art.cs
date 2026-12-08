using System;
using System.Collections.Generic;
using System.Linq;
using Il2CppFuruyoniUI;
using Il2CppNekonabe.Framework;
using Il2CppNekonabe.Framework.Utils;
using Il2CppFuruyoniUI.Utility;
using UnityEngine;

namespace FuruyoniReplayCapture
{
    /// <summary>
    /// 直接用游戏的美术资源（女神六角头像、卡图）在 IMGUI 里绘制。
    /// 注意：GUI.DrawTextureWithTexCoords 在互操作层是重新实现的，调用会出错，
    /// 所以这里用“裁剪组 + 整张图集 DrawTexture”的方式画出图集里的一块。
    /// </summary>
    internal static class Art
    {
        private static readonly Dictionary<int, Sprite> Avatars = new();
        private static readonly Dictionary<string, Sprite> Cards = new();
        private static readonly Dictionary<string, string> CardNames = new();

        private static bool Alive(Sprite s)
        {
            try { return s != null && !s.WasCollected && s.texture != null; } catch { return false; }
        }

        private static readonly Dictionary<int, float> AvatarMissAt = new();

        public static Sprite Avatar(int charaId)
        {
            if (Avatars.TryGetValue(charaId, out var s) && Alive(s)) return s;
            // 取不到的过 2 秒再试（比如切换游戏语言后资源在重新加载），不要永久记成“没有”
            float now = Time.realtimeSinceStartup;
            if (AvatarMissAt.TryGetValue(charaId, out var t) && now - t < 2f) return null;
            try { s = ResourceUtility.GetAvatarSprite(charaId); } catch { s = null; }
            if (Alive(s)) { Avatars[charaId] = s; AvatarMissAt.Remove(charaId); return s; }
            Avatars.Remove(charaId);
            AvatarMissAt[charaId] = now;
            return null;
        }

        private static readonly Dictionary<string, float> CardRequested = new();

        /// <summary>
        /// 卡图。游戏的 GetCardSprite 只取已加载的资源，没加载过的要先通过 AddressablesManager 异步加载，
        /// 所以第一次返回 null，加载完后的帧里就能取到。
        /// </summary>
        public static Sprite Card(string cardNumber)
        {
            if (string.IsNullOrEmpty(cardNumber)) return null;
            if (Cards.TryGetValue(cardNumber, out var s) && Alive(s)) return s;
            s = null;
            try { s = ResourceUtility.GetCardSprite(cardNumber); } catch { }
            if (s != null) { Cards[cardNumber] = s; return s; }
            float now = Time.realtimeSinceStartup;
            if (!CardRequested.TryGetValue(cardNumber, out var t) || now - t > 10f)
            {
                CardRequested[cardNumber] = now;
                try
                {
                    // 和游戏自己显示卡牌时一样：加载完成后 GetCardSprite 就能取到
                    SingletonBehaviour<CardResourceManager>.Instance.LoadCardImageAsync(cardNumber);
                }
                catch (Exception e) { Plugin.L.LogWarning($"Load card {cardNumber}: {e.Message}"); }
            }
            return null;
        }

        /// <summary>按 女神编号 / 形态 / 通常或王牌 / 序号 排序用的键。</summary>
        public static string CardSortKey(string n)
        {
            var p = (n ?? "").Split('_');
            if (p.Length < 6) return n ?? "";
            int.TryParse(p[1], out var chara);
            int.TryParse(p[5], out var idx);
            return $"{chara:D3}_{p[3]}_{p[4]}_{idx:D2}_{n}";
        }

        public static string CardName(string cardNumber)
        {
            if (string.IsNullOrEmpty(cardNumber)) return "";
            if (CardNames.TryGetValue(cardNumber, out var n)) return n;
            n = null;
            try
            {
                var lm = SingletonBehaviour<LocalizationManager>.Instance;
                n = lm.CardName(cardNumber);
                if (string.IsNullOrEmpty(n)) n = lm.CardName(CardToolUtility.RemoveSeason(cardNumber));
                if (!string.IsNullOrEmpty(n)) n = CardToolUtility.GetDisplayCardName(n);
            }
            catch { n = null; }
            if (string.IsNullOrEmpty(n)) return cardNumber;   // 本地化可能还没就绪，下次再试
            CardNames[cardNumber] = n;
            return n;
        }

        public class CardInfo { public string Kind = "", Stats = "", Text = ""; }
        private static readonly Dictionary<string, CardInfo> Infos = new();

        /// <summary>游戏切换语言后清掉卡名/效果文字缓存，重新从本地化表读。</summary>
        public static void ClearTextCache() { CardNames.Clear(); Infos.Clear(); }

        // 樱花结晶区域代号 → 中文（游戏卡牌文字里用 $编号:X→Y:数量$ 表示结晶移动）
        private static readonly Dictionary<string, string> Zones = new()
        {
            ["D"] = "距", ["S"] = "虛", ["SA"] = "自裝", ["SF"] = "自氣", ["SL"] = "自命", ["SS"] = "自流",
            ["OA"] = "敵裝", ["OF"] = "敵氣", ["OL"] = "敵命", ["G"] = "遊戲外", ["L"] = "惑",
        };
        // 機巧的齿轮颜色：R=攻擊(红) B=行動(蓝) G=付與(绿) P=對應(紫) T=全力(黄)，X/Y 是变量
        private static readonly Dictionary<char, string> Gears = new()
        {
            ['R'] = "<color=#e04848>◆</color>", ['B'] = "<color=#4870e8>◆</color>", ['G'] = "<color=#40c060>◆</color>",
            ['P'] = "<color=#b060e0>◆</color>", ['T'] = "<color=#e8c040>◆</color>", ['X'] = "X", ['Y'] = "Y",
        };
        private static readonly System.Text.RegularExpressions.Regex MarkRe = new(@"^\[\[\s*([A-Za-z]+)(?::([^\]]*))?\s*$");
        private static readonly System.Text.RegularExpressions.Regex TokenRe =
            new(@"\$(?:\d+:)?([A-Z]+)\s*(→|↔)\s*([A-Z]+)\s*:\s*(\d+)\$");
        private static readonly System.Text.RegularExpressions.Regex KwRe = new(@"\[\[[ \t]*([^\]\r\n]*?)[ \t]*\]\]");

        /// <summary>卡牌类型、数值和效果文字（来自游戏的卡牌数据和本地化表，和极境神社卡牌一览同一来源）。</summary>
        public static CardInfo Info(string num)
        {
            if (string.IsNullOrEmpty(num)) return new CardInfo();
            if (Infos.TryGetValue(num, out var ci)) return ci;
            ci = new CardInfo();
            try
            {
                var d = SingletonBehaviour<CardResourceManager>.Instance.LoadCardData(num);
                var lm = SingletonBehaviour<LocalizationManager>.Instance;
                string text = lm.FullCardText(num);
                if (string.IsNullOrEmpty(text)) text = lm.CardText(num);
                ci.Text = CleanText(text ?? "");
                if (d != null)
                {
                    string kind = d.Type == 2 ? "王牌" : "通常牌";
                    string main = d.MainType switch { 1 => "攻擊", 2 => "付與", 3 => "行動", _ => "" };
                    string sub = d.SubType switch { 1 => "對應", 2 => "全力", _ => "" };
                    ci.Kind = string.Join(" · ", new[] { kind, main, sub }.Where(x => x.Length > 0));
                    var st = new List<string>();
                    if (d.MainType == 1)
                    {
                        if (!string.IsNullOrEmpty(d.Distance1))
                        {
                            st.Add($"閉傘 適正距 {d.Distance1}　{Dmg(d.Aura1)}/{Dmg(d.Life1)}");
                            if (!string.IsNullOrEmpty(d.Distance2)) st.Add($"開傘 適正距 {d.Distance2}　{Dmg(d.Aura2)}/{Dmg(d.Life2)}");
                        }
                        else st.Add($"適正距 {d.OriginDistance}　{Dmg(d.OriginAura)}/{Dmg(d.OriginLife)}");
                    }
                    if (d.OriginCharge > 0) st.Add($"納 {d.OriginCharge}");
                    if (d.Type == 2) st.Add($"消費 {d.OriginCost}");
                    ci.Stats = string.Join("\n", st);
                }
                if (Plugin.ReplayDebug.Value) Plugin.L.LogInfo($"[card] {num}: {ci.Kind} | {ci.Stats} | {text}");
            }
            catch (Exception e) { Plugin.L.LogWarning($"Card info {num}: {e.Message}"); return ci; }
            Infos[num] = ci;
            return ci;
        }

        private static string Dmg(int v) => v < 0 ? "-" : v.ToString();

        internal static string CleanText(string t)
        {
            // 结果是 IMGUI 富文本：先去掉游戏的 TMP 标签、转义尖括号，再加我们自己的颜色标签
            t = t.Replace("\r", "");
            t = System.Text.RegularExpressions.Regex.Replace(t, @"</?(size|align|color|b|i|u|sprite|style|font|line-height|voffset|indent)[^>]*>", "");
            t = t.Replace("<", "‹").Replace(">", "›");
            t = TokenRe.Replace(t, m =>
            {
                string Z(string k) => Zones.TryGetValue(k, out var z) ? z : k;
                return $"{Z(m.Groups[1].Value)}（{m.Groups[4].Value}）{m.Groups[2].Value}{Z(m.Groups[3].Value)}";
            });
            // 关键字行：[[ 設置 不可被對應 ]] → 〔設置〕〔不可被對應〕
            t = KwRe.Replace(t, m => m.Groups[1].Value.Length > 0 && !MarkRe.IsMatch("[[ " + m.Groups[1].Value)
                ? "〔" + System.Text.RegularExpressions.Regex.Replace(m.Groups[1].Value.Trim(), @"\s+", "〕〔") + "〕" : m.Value);

            var lines = t.Split('\n').Select(l => l.Trim()).ToList();
            var outLines = new List<string>();
            string pending = null;           // 分段标记（如【閉傘】），并到下一行文字前面
            foreach (var raw in lines)
            {
                var l = raw;
                var mm = MarkRe.Match(l);
                if (mm.Success) { pending = Marker(mm.Groups[1].Value, mm.Groups[2].Value.Trim()); continue; }
                if (l == "]]") { pending = null; continue; }
                l = l.Replace("]]", "").Trim();
                if (l.Length == 0) continue;
                if (pending != null) { l = pending + l; pending = null; }
                outLines.Add(l);
            }
            return string.Join("\n", outLines);
        }

        /// <summary>
        /// 分段标记 [[ 名称:参数 → 中文。标记里不要放半角空格：IMGUI 自动换行优先在空格处断行，
        /// 后面紧跟一长段没有空格的中文时，会在“【機巧”后面就换行。
        /// </summary>
        private static string Marker(string name, string arg)
        {
            switch (name)
            {
                case "Umbrella": return arg == "Open" ? "【開傘】" : "【閉傘】";
                case "Resurgence": return arg == "Imd" ? "【即再起】" : "【再起】";
                case "KiKou":
                {
                    var g = new System.Text.StringBuilder("【機巧");
                    foreach (var ch in arg) { if (char.IsDigit(ch) || ch == ',') break; g.Append(Gears.TryGetValue(ch, out var s) ? s : ch.ToString()); }
                    return g.Append("】").ToString();
                }
                case "KinKi":
                {
                    var digits = new string(arg.TakeWhile(char.IsDigit).ToArray());
                    return $"【禁忌{digits}】";
                }
                case "Plan": return arg == "Divine" ? "【神算】" : arg == "Devious" ? "【鬼謀】" : $"【計略：{arg}】";
                case "CP": return $"【CP{arg}】";
                default: return $"【{name}{(arg.Length > 0 ? "：" + arg : "")}】";
            }
        }

        /// <summary>把精灵画进 r（按比例缩放并居中）。返回实际绘制区域。</summary>
        public static Rect Draw(Rect r, Sprite sp, bool keepAspect = true)
        {
            if (sp == null) return r;
            Texture2D tex;
            Rect tr;
            try { tex = sp.texture; tr = sp.textureRect; } catch { return r; }
            if (tex == null || tr.width <= 0 || tr.height <= 0) return r;
            if (keepAspect)
            {
                float a = tr.width / tr.height;
                if (r.width / r.height > a) { float w = r.height * a; r = new Rect(r.x + (r.width - w) / 2, r.y, w, r.height); }
                else { float h = r.width / a; r = new Rect(r.x, r.y + (r.height - h) / 2, r.width, h); }
            }
            float sx = r.width / tr.width, sy = r.height / tr.height;
            GUI.BeginGroup(r);
            GUI.DrawTexture(new Rect(-tr.x * sx, -(tex.height - tr.y - tr.height) * sy, tex.width * sx, tex.height * sy),
                            tex, ScaleMode.StretchToFill, true);
            GUI.EndGroup();
            return r;
        }

        public static void Fill(Rect r, Color c)
        {
            var old = GUI.color;
            GUI.color = c;
            GUI.DrawTexture(r, Texture2D.whiteTexture);
            GUI.color = old;
        }

        public static void Frame(Rect r, Color c, float t = 2f)
        {
            Fill(new Rect(r.x, r.y, r.width, t), c);
            Fill(new Rect(r.x, r.yMax - t, r.width, t), c);
            Fill(new Rect(r.x, r.y, t, r.height), c);
            Fill(new Rect(r.xMax - t, r.y, t, r.height), c);
        }

        /// <summary>画一条线（用旋转矩阵画细长矩形）。</summary>
        public static void Line(Vector2 a, Vector2 b, Color c, float width)
        {
            var m = GUI.matrix;
            float len = Vector2.Distance(a, b);
            float ang = Mathf.Atan2(b.y - a.y, b.x - a.x) * Mathf.Rad2Deg;
            GUIUtility.RotateAroundPivot(ang, a);
            Fill(new Rect(a.x, a.y - width / 2, len, width), c);
            GUI.matrix = m;
        }
    }
}
