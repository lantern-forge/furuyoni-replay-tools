using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BepInEx;
using Il2CppFuruyoniReplay;

namespace FuruyoniReplayCapture
{
    /// <summary>
    /// 录像库索引：扫描录像文件夹，读出每个录像的对局信息（玩家、女神、赛季、回合数…），
    /// 再加上收藏/备注。索引和收藏都存在 BepInEx/config/FuruyoniReplayCapture/ 下，不改动录像文件本身。
    /// </summary>
    internal static class ReplayIndex
    {
        public class Entry
        {
            public string Name { get; set; }          // 不带扩展名（游戏 LoadReplay 用的就是这个）
            public long Size { get; set; }
            public long MTime { get; set; }
            public long Time { get; set; }            // 录像里的时间（Unix 秒）
            public int Local { get; set; }            // 录像的默认视角玩家
            public string Name1 { get; set; } = "";
            public string Name2 { get; set; } = "";
            public int[] Played1 { get; set; } = Array.Empty<int>();
            public int[] Played2 { get; set; } = Array.Empty<int>();
            public int[] Picked1 { get; set; } = Array.Empty<int>();
            public int[] Picked2 { get; set; } = Array.Empty<int>();
            public int Season { get; set; } = -1;
            public int CardPool { get; set; } = -1;
            public int Rule { get; set; } = -1;
            public int Mode { get; set; } = -1;
            public int Winner { get; set; }           // 0 = 未知/平局
            public bool Interrupted { get; set; }
            public int Turns { get; set; }
            public int Records { get; set; }
            public bool Bad { get; set; }             // 读取失败
            public bool Ended { get; set; }           // 有对局结束记录
            public int V { get; set; }                // 解析版本，旧版本缓存会重新读取

            public string PlayerName(int id) => id == 1 ? Name1 : id == 2 ? Name2 : "?";
            public int[] Played(int id) => id == 1 ? Played1 : Played2;
            public int[] Picked(int id) => id == 1 ? Picked1 : Picked2;
        }

        public class Meta
        {
            public bool Fav { get; set; }
            public string Note { get; set; } = "";
        }

        private const int ParserVersion = 2;
        private static readonly object Lock = new();
        private static Dictionary<string, Entry> _entries = new();
        private static Dictionary<string, Meta> _meta = new();
        private static Task _scan;
        private static bool _metaLoaded;
        public static int Version;            // 每次内容变化 +1，界面据此刷新
        public static bool Scanning => _scan != null && !_scan.IsCompleted;
        public static string Status = "";

        private static string Dir => Path.Combine(Paths.ConfigPath, "FuruyoniReplayCapture");
        private static string IndexPath => Path.Combine(Dir, "replay_index.json");
        private static string MetaPath => Path.Combine(Dir, "replay_meta.json");
        private static string RanksPath => Path.Combine(Dir, "replay_ranks.json");
        private static Dictionary<string, int[]> _ranks;   // 录像名 → [玩家1段位, 玩家2段位]（录像文件里没有段位，保存时从大厅数据记下来）
        private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

        public static string Root
        {
            get { try { return ReplayManager.Instance?.ReplayRootPath; } catch { return null; } }
        }

        public static List<Entry> Snapshot()
        {
            lock (Lock) return _entries.Values.ToList();
        }

        public static Meta GetMeta(string name)
        {
            EnsureMeta();
            lock (Lock) return _meta.TryGetValue(name, out var m) ? m : null;
        }

        public static void SetFav(string name, bool fav)
        {
            EnsureMeta();
            lock (Lock)
            {
                if (!_meta.TryGetValue(name, out var m)) _meta[name] = m = new Meta();
                m.Fav = fav;
            }
            SaveMeta();
        }

        public static void SetNote(string name, string note)
        {
            EnsureMeta();
            lock (Lock)
            {
                if (!_meta.TryGetValue(name, out var m)) _meta[name] = m = new Meta();
                m.Note = note ?? "";
            }
            SaveMeta();
        }

        // ------------------------------------------------------------------ 段位

        /// <summary>玩家段位：0 = 一段 … 9 = 十段；-1 = 未知（旧录像、自己对局）。</summary>
        public static int Rank(string name, int pid)
        {
            EnsureRanks();
            lock (Lock) return _ranks.TryGetValue(name, out var r) && r.Length == 2 && (pid == 1 || pid == 2) ? r[pid - 1] : -1;
        }

        public static void SetRanks(string name, int r1, int r2)
        {
            if (r1 < 0 && r2 < 0) return;
            EnsureRanks();
            lock (Lock) _ranks[name] = new[] { r1, r2 };
            SaveRanks();
        }

        private static void EnsureRanks()
        {
            if (_ranks != null) return;
            var d = new Dictionary<string, int[]>();
            try
            {
                if (File.Exists(RanksPath))
                    d = JsonSerializer.Deserialize<Dictionary<string, int[]>>(File.ReadAllText(RanksPath), Json) ?? d;
            }
            catch (Exception ex) { Plugin.L.LogWarning($"Load replay ranks: {ex.Message}"); }
            lock (Lock) _ranks ??= d;
        }

        private static void SaveRanks()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                string s;
                lock (Lock) s = JsonSerializer.Serialize(_ranks, Json);
                File.WriteAllText(RanksPath, s);
                Version++;
            }
            catch (Exception ex) { Plugin.L.LogWarning($"Save replay ranks: {ex.Message}"); }
        }

        // ------------------------------------------------------------------ 删除

        /// <summary>把录像移到回收站（可以从回收站恢复），并从索引里去掉。返回错误信息，成功返回 null。</summary>
        public static string Delete(string name)
        {
            string root = Root;
            if (string.IsNullOrEmpty(root)) return "录像文件夹未知";
            string path = Path.Combine(root, name + ".reply");
            try
            {
                if (File.Exists(path))
                {
                    if (!Recycle.ToRecycleBin(path)) return "移到回收站失败";
                    if (File.Exists(path)) return "文件仍然存在（可能正被占用）";
                }
                Dictionary<string, Entry> copy;
                lock (Lock)
                {
                    _entries.Remove(name);
                    copy = new Dictionary<string, Entry>(_entries);
                    _meta.Remove(name);
                    _ranks?.Remove(name);
                }
                SaveIndexFile(copy);
                Status = $"共 {copy.Count} 个录像";
                SaveMeta();
                if (_ranks != null) SaveRanks();
                Version++;
                Plugin.L.LogInfo($"Replay {name} moved to recycle bin");
                return null;
            }
            catch (Exception ex) { Plugin.L.LogWarning($"Delete replay {name}: {ex}"); return ex.Message; }
        }

        /// <summary>开始（重新）扫描录像文件夹；已索引且没变化的文件直接复用。</summary>
        public static void Refresh()
        {
            if (Scanning) return;
            string root = Root;
            if (string.IsNullOrEmpty(root)) { Status = "录像文件夹未知（进入主菜单后再试）"; return; }
            EnsureMeta();
            _scan = Task.Run(() => Scan(root));
        }

        private static void Scan(string root)
        {
            try
            {
                Status = "正在扫描录像…";
                Dictionary<string, Entry> old;
                lock (Lock) old = new Dictionary<string, Entry>(_entries);
                if (old.Count == 0) old = LoadIndexFile();

                var files = Directory.Exists(root) ? Directory.GetFiles(root, "*.reply") : Array.Empty<string>();
                var result = new Dictionary<string, Entry>();
                int parsed = 0;
                foreach (var f in files)
                {
                    var fi = new FileInfo(f);
                    string name = Path.GetFileNameWithoutExtension(f);
                    long mtime = fi.LastWriteTimeUtc.Ticks;
                    if (old.TryGetValue(name, out var e) && e.Size == fi.Length && e.MTime == mtime && !e.Bad && e.V == ParserVersion)
                    {
                        result[name] = e;
                        continue;
                    }
                    e = Parse(f, name);
                    e.Size = fi.Length; e.MTime = mtime;
                    result[name] = e;
                    if (++parsed % 20 == 0) { Status = $"正在扫描录像… {result.Count}/{files.Length}"; Publish(result); }
                }
                Publish(result);
                SaveIndexFile(result);
                Status = $"共 {result.Count} 个录像" + (parsed > 0 ? $"（新读取 {parsed} 个）" : "");
                Plugin.L.LogInfo($"Replay index: {result.Count} files, {parsed} parsed");
            }
            catch (Exception ex) { Status = "扫描失败：" + ex.Message; Plugin.L.LogError($"Replay scan: {ex}"); }
        }

        private static void Publish(Dictionary<string, Entry> d)
        {
            lock (Lock) _entries = new Dictionary<string, Entry>(d);
            Version++;
        }

        /// <summary>读取一个录像文件的概要信息（纯托管代码，可在后台线程运行）。</summary>
        public static Entry Parse(string path, string name)
        {
            var e = new Entry { Name = name, V = ParserVersion };
            try
            {
                var d = MiniMsgPack.ReadMap(File.ReadAllBytes(path));
                e.Local = I(d, "LocalPlayerId");
                e.Time = L(d, "Time");
                e.Interrupted = d.TryGetValue("IsInterrupted", out var ii) && ii is bool b && b;
                if (d.TryGetValue("PlayersMeta", out var pm) && pm is Dictionary<string, object> pmd)
                {
                    e.Name1 = pmd.TryGetValue("1", out var n1) ? n1 as string ?? "" : "";
                    e.Name2 = pmd.TryGetValue("2", out var n2) ? n2 as string ?? "" : "";
                }
                var picked = Ints(d, "CharaIds");
                var oppPicked = Ints(d, "OpponentCharaIds");
                int other = e.Local == 1 ? 2 : 1;
                if (e.Local == 1) { e.Picked1 = picked; e.Picked2 = oppPicked; } else { e.Picked2 = picked; e.Picked1 = oppPicked; }
                _ = other;

                if (d.TryGetValue("MatchSetting", out var ms) && ms is Dictionary<string, object> msd)
                {
                    e.Season = I(msd, "Version", -1); e.CardPool = I(msd, "CardPool", -1);
                    e.Rule = I(msd, "Rule", -1); e.Mode = I(msd, "Mode", -1);
                }
                if (d.TryGetValue("InitData", out var init) && init is Dictionary<string, object> id
                    && id.TryGetValue("PlayersData", out var pdo) && pdo is object[] pds)
                {
                    foreach (var po in pds)
                    {
                        if (po is not Dictionary<string, object> p) continue;
                        int pid = I(p, "ID");
                        var ch = Ints(p, "CharaIds");
                        if (pid == 1) e.Played1 = ch; else if (pid == 2) e.Played2 = ch;
                    }
                }
                if (d.TryGetValue("Records", out var ro) && ro is object[] recs)
                {
                    e.Records = recs.Length;
                    int turn = 0;
                    foreach (var o in recs)
                    {
                        if (o is not Dictionary<string, object> r) continue;
                        if (r.TryGetValue("Action", out var ao) && ao is Dictionary<string, object> a)
                        {
                            int t = I(a, "ActionType");
                            var pl = Payload(a);
                            if (t == 11 && pl != null) turn = Math.Max(turn, I(pl, "Turn"));
                            else if (t == 306 && pl != null)
                            {
                                // GameResult：1 = 该玩家胜，0 = 该玩家负，其它 = 平局
                                int pid = I(a, "PlayerId"), gr = I(pl, "GameResult");
                                e.Ended = true;
                                e.Winner = gr == 1 ? pid : gr == 0 ? (pid == 1 ? 2 : 1) : 0;
                            }
                        }
                    }
                    e.Turns = turn;
                }
                // 没有 306 记录时，用文件头的胜负（相对于 LocalPlayerId）
                if (!e.Ended && !e.Interrupted && d.TryGetValue("Result", out var res) && res is bool rb)
                {
                    e.Ended = true;
                    e.Winner = rb ? e.Local : (e.Local == 1 ? 2 : 1);
                }
            }
            catch (Exception ex) { e.Bad = true; Plugin.L.LogWarning($"Parse {name}: {ex.Message}"); }
            return e;
        }

        private static Dictionary<string, object> Payload(Dictionary<string, object> a)
        {
            if (!a.TryGetValue("Payload", out var p)) return null;
            if (p is object[] arr && arr.Length == 2) return arr[1] as Dictionary<string, object>;
            return p as Dictionary<string, object>;
        }

        private static int I(Dictionary<string, object> d, string k, int def = 0) =>
            d.TryGetValue(k, out var v) && v is long l ? (int)l : def;
        private static long L(Dictionary<string, object> d, string k) =>
            d.TryGetValue(k, out var v) && v is long l ? l : 0;
        private static int[] Ints(Dictionary<string, object> d, string k) =>
            d.TryGetValue(k, out var v) && v is object[] a ? a.OfType<long>().Select(x => (int)x).ToArray() : Array.Empty<int>();

        // ------------------------------------------------------------------ 持久化

        private static Dictionary<string, Entry> LoadIndexFile()
        {
            try
            {
                if (File.Exists(IndexPath))
                {
                    var list = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(IndexPath), Json);
                    if (list != null) return list.Where(x => x?.Name != null).GroupBy(x => x.Name).ToDictionary(g => g.Key, g => g.First());
                }
            }
            catch (Exception ex) { Plugin.L.LogWarning($"Load replay index: {ex.Message}"); }
            return new Dictionary<string, Entry>();
        }

        private static void SaveIndexFile(Dictionary<string, Entry> d)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                File.WriteAllText(IndexPath, JsonSerializer.Serialize(d.Values.ToList(), Json));
            }
            catch (Exception ex) { Plugin.L.LogWarning($"Save replay index: {ex.Message}"); }
        }

        private static void EnsureMeta()
        {
            if (_metaLoaded) return;
            _metaLoaded = true;
            try
            {
                if (File.Exists(MetaPath))
                {
                    var m = JsonSerializer.Deserialize<Dictionary<string, Meta>>(File.ReadAllText(MetaPath), Json);
                    if (m != null) lock (Lock) _meta = m;
                }
            }
            catch (Exception ex) { Plugin.L.LogWarning($"Load replay meta: {ex.Message}"); }
        }

        private static void SaveMeta()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                string s;
                lock (Lock) s = JsonSerializer.Serialize(_meta.Where(kv => kv.Value.Fav || !string.IsNullOrEmpty(kv.Value.Note))
                                                               .ToDictionary(kv => kv.Key, kv => kv.Value),
                                                         new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
                File.WriteAllText(MetaPath, s);
                Version++;
            }
            catch (Exception ex) { Plugin.L.LogWarning($"Save replay meta: {ex.Message}"); }
        }

        /// <summary>新录像保存后调用，让索引马上包含它。</summary>
        public static void NotifySaved() => Scheduler.After(1f, "IndexRefresh", Refresh);
    }

    /// <summary>Windows 回收站（SHFileOperation + FOF_ALLOWUNDO）。</summary>
    internal static class Recycle
    {
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private struct SHFILEOPSTRUCT
        {
            public IntPtr hwnd;
            public uint wFunc;
            public string pFrom;
            public string pTo;
            public ushort fFlags;
            public int fAnyOperationsAborted;
            public IntPtr hNameMappings;
            public string lpszProgressTitle;
        }

        [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int SHFileOperation(ref SHFILEOPSTRUCT op);

        private const uint FO_DELETE = 3;
        private const ushort FOF_SILENT = 0x4, FOF_NOCONFIRMATION = 0x10, FOF_ALLOWUNDO = 0x40, FOF_NOERRORUI = 0x400;

        public static bool ToRecycleBin(string path)
        {
            var op = new SHFILEOPSTRUCT
            {
                wFunc = FO_DELETE,
                pFrom = Path.GetFullPath(path) + "\0\0",
                fFlags = (ushort)(FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI),
            };
            return SHFileOperation(ref op) == 0 && op.fAnyOperationsAborted == 0;
        }
    }
}
