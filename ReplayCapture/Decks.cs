using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Il2CppFuruyoni.Utilities;

namespace FuruyoniReplayCapture
{
    /// <summary>
    /// 从录像文件读出双方的牌组（7 张通常牌 + 3 张王牌）。
    /// 录像里非录制方的牌是加密的编号，用游戏自己的 CardIdEncryptor（密钥 = 录像的 RandomKey）解密，
    /// 和游戏“查看牌组”按钮的做法一样。要调用游戏代码，所以只在主线程、选中录像时按需读取并缓存。
    /// </summary>
    internal static class Decks
    {
        public class Deck
        {
            public string[] Normal1 = Array.Empty<string>(), Special1 = Array.Empty<string>();
            public string[] Normal2 = Array.Empty<string>(), Special2 = Array.Empty<string>();
            public string Error;
            public string[] Normal(int pid) => pid == 1 ? Normal1 : Normal2;
            public string[] Special(int pid) => pid == 1 ? Special1 : Special2;
        }

        private const int ZoneDeck = 257, ZoneSpecial = 261;
        private static readonly Dictionary<string, Deck> Cache = new();

        public static Deck Get(ReplayIndex.Entry e)
        {
            if (e == null) return null;
            string key = e.Name + "|" + e.MTime;
            if (Cache.TryGetValue(key, out var d)) return d;
            d = Load(e);
            if (Cache.Count > 200) Cache.Clear();
            Cache[key] = d;
            return d;
        }

        private static Deck Load(ReplayIndex.Entry e)
        {
            var deck = new Deck();
            try
            {
                string root = ReplayIndex.Root;
                if (string.IsNullOrEmpty(root)) { deck.Error = "录像文件夹未知"; return deck; }
                var d = MiniMsgPack.ReadMap(File.ReadAllBytes(Path.Combine(root, e.Name + ".reply")));
                string rk = d.TryGetValue("RandomKey", out var rko) ? rko as string : null;
                if (!d.TryGetValue("InitData", out var io) || io is not Dictionary<string, object> init) { deck.Error = "没有初始数据"; return deck; }
                var all = init.TryGetValue("AllCardsData", out var ao) && ao is Dictionary<string, object> ad ? ad : new Dictionary<string, object>();
                CardIdEncryptor enc = null;
                if (!string.IsNullOrEmpty(rk)) { try { enc = new CardIdEncryptor(rk); } catch (Exception ex) { Plugin.L.LogWarning($"CardIdEncryptor: {ex.Message}"); } }

                string Num(long c)
                {
                    int id = (int)c;
                    if (id < 0)
                    {
                        if (enc == null) return null;
                        try { id = enc.DecryptCard(id); } catch { return null; }
                    }
                    return all.TryGetValue(id.ToString(), out var n) ? n as string : null;
                }

                if (init.TryGetValue("CardZones", out var zo) && zo is object[] zones)
                {
                    foreach (var z in zones.OfType<Dictionary<string, object>>())
                    {
                        int pid = z.TryGetValue("PlayerId", out var p) && p is long pl ? (int)pl : 0;
                        int type = z.TryGetValue("Type", out var t) && t is long tl ? (int)tl : 0;
                        if ((pid != 1 && pid != 2) || (type != ZoneDeck && type != ZoneSpecial)) continue;
                        var cards = z.TryGetValue("Cards", out var co) && co is object[] ca ? ca : Array.Empty<object>();
                        var nums = cards.OfType<long>().Select(Num).Where(n => n != null).OrderBy(Art.CardSortKey, StringComparer.Ordinal).ToArray();
                        if (type == ZoneDeck) { if (pid == 1) deck.Normal1 = nums; else deck.Normal2 = nums; }
                        else { if (pid == 1) deck.Special1 = nums; else deck.Special2 = nums; }
                    }
                }
                if (Plugin.ReplayDebug.Value)
                    Plugin.L.LogInfo($"[deck] {e.Name}: P1 {deck.Normal1.Length}+{deck.Special1.Length} P2 {deck.Normal2.Length}+{deck.Special2.Length}");
            }
            catch (Exception ex) { deck.Error = ex.Message; Plugin.L.LogWarning($"Deck {e.Name}: {ex}"); }
            return deck;
        }
    }
}
