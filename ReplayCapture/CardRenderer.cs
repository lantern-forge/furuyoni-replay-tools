using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx;
using Il2CppFuruyoniUI;
using Il2CppFuruyoniUI.BattleScene.Widgets;
using Il2CppNekonabe.Framework.Utils;
using UnityEngine;
using System.Threading.Tasks;
using Object = UnityEngine.Object;

namespace FuruyoniReplayCapture
{
    /// <summary>
    /// 把游戏自己的卡牌控件（CardSelectableItem，和游戏“查看牌组”里一样，带牌名、数值、效果文字）
    /// 放在屏幕外，用一个专用相机渲染到 RenderTexture，再交给 IMGUI 画出来。
    /// 每帧最多处理一张：设置卡牌 → 等几帧让卡图/文字就绪 → 渲染 → 存到硬盘 → 放进显存缓存。
    /// 硬盘上存 .dxt：压成 DXT1 的显卡原生格式（约 186KB），读的时候不用解码、直接交给显卡，
    /// 一帧能读完一整副牌组；显存里也是 DXT1，所以可以留几百张。手机网页要的 .jpg 等手机来要时才生成（Jpg()）。
    /// 改订过的卡游戏会换一个卡牌编号，所以按编号缓存不会拿到旧图。
    /// </summary>
    internal static class CardRenderer
    {
        private const int Layer = 30;
        private const int TexHeight = 720;
        private const int MaxCache = 400;    // 显存里最多留 400 张（DXT1 每张约 186KB，共约 75MB）
        private static readonly Color32 Bg = new(21, 21, 27, 255);    // jpg 圆角外的底色（和网页版底色一致）

        /// <summary>网页版缓存根目录（头像放这里）。</summary>
        public static string Root => Path.Combine(Paths.CachePath, "FuruyoniReplayCapture", "web");

        /// <summary>卡面 jpg 的硬盘缓存（游戏内和网页版共用），按游戏语言分目录：卡面上的文字跟着游戏语言走。</summary>
        public static string Dir => Path.Combine(Root, "cards-" + (_lang ?? "default"));
        public static string FilePath(string num) => Path.Combine(Dir, $"card_{num}.jpg");
        private static string DxtPath(string num) => Path.Combine(Dir, $"card_{num}.dxt");

        /// <summary>当前缓存对应的游戏语言（zh-Hant / zh-Hans / en / ja / ko）；网页版图片地址也带上它，避免浏览器缓存旧语言的图。</summary>
        public static string Lang => _lang ?? "default";
        private static volatile string _lang;
        private static bool _migrated;

        private static HashSet<string> _onDisk, _onDiskDxt;
        /// <summary>硬盘上有 jpg 的卡。</summary>
        private static HashSet<string> OnDisk { get { ListDisk(); return _onDisk; } }
        /// <summary>硬盘上有 dxt 的卡。</summary>
        private static HashSet<string> OnDiskDxt { get { ListDisk(); return _onDiskDxt; } }

        private static void ListDisk()
        {
            if (_onDisk != null) return;
            _onDisk = new HashSet<string>();
            _onDiskDxt = new HashSet<string>();
            try
            {
                if (!Directory.Exists(Dir)) return;
                foreach (var f in Directory.GetFiles(Dir, "card_*.*"))
                {
                    string n = Path.GetFileNameWithoutExtension(f).Substring(5), ext = Path.GetExtension(f);
                    if (ext == ".jpg") _onDisk.Add(n); else if (ext == ".dxt") _onDiskDxt.Add(n);
                }
            }
            catch (Exception e) { Plugin.L.LogWarning($"CardRenderer: list cache failed: {e.Message}"); }
        }

        /// <summary>这张卡硬盘上有缓存（马上就能读出来，不用渲染）。</summary>
        public static bool OnDiskCached(string num) =>
            _lang != null && !string.IsNullOrEmpty(num) && (OnDiskDxt.Contains(num) || OnDisk.Contains(num));

        private static string GameLang()
        {
            try
            {
                var lm = SingletonBehaviour<LocalizationManager>.Instance;
                if (lm == null) return null;
                return lm.CurrentLang switch
                {
                    SystemLanguage.ChineseTraditional => "zh-Hant",
                    SystemLanguage.ChineseSimplified or SystemLanguage.Chinese => "zh-Hans",
                    SystemLanguage.English => "en",
                    SystemLanguage.Japanese => "ja",
                    SystemLanguage.Korean => "ko",
                    var other => other.ToString(),
                };
            }
            catch { return null; }
        }

        /// <summary>
        /// 跟踪游戏语言：第一次确定语言时把旧版本（0.6.0）不分语言的缓存搬进当前语言目录；
        /// 中途切换语言时清掉显存里的卡面和卡名/效果文字缓存，重新读对应语言的。返回 false = 语言还没就绪。
        /// </summary>
        private static bool CheckLang()
        {
            string lang = GameLang();
            if (lang == null) return false;
            if (lang == _lang) return true;
            bool switched = _lang != null;
            _lang = lang;
            _onDisk = _onDiskDxt = null;
            if (switched)
            {
                Plugin.L.LogInfo($"CardRenderer: game language changed to {lang}, reloading card faces");
                foreach (var t in Cache.Values) if (t != null) Object.Destroy(t);
                Cache.Clear(); Lru.Clear(); Bad.Clear();
                Loading.Clear();
                _current = null;
                Art.ClearTextCache();
            }
            if (!_migrated)
            {
                _migrated = true;
                try
                {
                    if (Directory.Exists(Root))
                    {
                        var old = Directory.GetFiles(Root, "card_*.jpg");
                        if (old.Length > 0)
                        {
                            Directory.CreateDirectory(Dir);
                            foreach (var f in old)
                            {
                                string dst = Path.Combine(Dir, Path.GetFileName(f));
                                if (File.Exists(dst)) File.Delete(f); else File.Move(f, dst);
                            }
                            Plugin.L.LogInfo($"CardRenderer: moved {old.Length} cached card faces into {Path.GetFileName(Dir)}");
                        }
                    }
                }
                catch (Exception e) { Plugin.L.LogWarning($"CardRenderer: migrate cache failed: {e.Message}"); }
            }
            DeleteOtherLangs();
            return true;
        }

        /// <summary>
        /// 删掉其他语言的卡面缓存（玩家一般只用一种语言；切回去时看过的卡会重新渲染一次）。
        /// 只删缓存根目录下名字是 cards-xxx 的子目录，不碰头像和别的文件；在后台线程删，不卡画面。
        /// </summary>
        private static void DeleteOtherLangs()
        {
            string root, keep;
            try
            {
                root = Path.GetFullPath(Root).TrimEnd('\\') + "\\";
                keep = Path.GetFullPath(Dir).TrimEnd('\\');
                if (!Directory.Exists(root)) return;
            }
            catch { return; }
            Task.Run(() =>
            {
                try
                {
                    foreach (var d in Directory.GetDirectories(root, "cards-*"))
                    {
                        string full = Path.GetFullPath(d).TrimEnd('\\');
                        // 再确认一次：必须正好是缓存根目录下的 cards-xxx，且不是当前语言
                        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                        string name = full.Substring(root.Length);
                        if (!name.StartsWith("cards-") || name.Contains('\\') || full.Equals(keep, StringComparison.OrdinalIgnoreCase)) continue;
                        Directory.Delete(full, true);
                        Plugin.L.LogInfo($"CardRenderer: deleted card cache of other language: {name}");
                    }
                }
                catch (Exception e) { Plugin.L.LogWarning($"CardRenderer: delete other language cache failed: {e.Message}"); }
            });
        }

        private static GameObject _root;
        private static Camera _cam;
        private static RectTransform _canvasRt;
        private static CardSelectableItem _item;
        private static float _nextTemplateTry;
        private static RenderTexture _scratch;

        private static readonly Dictionary<string, Texture2D> Cache = new();
        private static readonly LinkedList<string> Lru = new();
        private static readonly List<string> Queue = new();
        private static readonly HashSet<string> Bad = new();
        private static string _current;
        private static int _wait;
        private static float _started;

        /// <summary>取卡面；显存里没有就排队（硬盘缓存里有就直接读，没有就渲染）并返回 null。</summary>
        public static Texture Get(string num)
        {
            if (string.IsNullOrEmpty(num) || Bad.Contains(num)) return null;
            if (Cache.TryGetValue(num, out var t))
            {
                if (t != null) { Touch(num); return t; }
                Cache.Remove(num);
                Lru.Remove(num);
            }
            if (num != _current && !Queue.Contains(num) && !Loading.Any(p => p.Num == num)) Queue.Add(num);
            return null;
        }

        private static void Touch(string num)
        {
            Lru.Remove(num);
            Lru.AddFirst(num);
        }

        public static void Frame()
        {
            if (_current == null && Queue.Count == 0 && Loading.Count == 0) return;
            try
            {
                if (!CheckLang()) return;
                LoadFromDisk();
                if (_current == null && Queue.Count == 0) return;
                if (!EnsureStage()) return;
                if (_current == null)
                {
                    // 先渲染卡图已经加载好的（没加载的顺便触发加载）；硬盘上有的留给 LoadFromDisk
                    int idx = Queue.FindIndex(n => !OnDiskCached(n) && Art.Card(n) != null);
                    if (idx < 0) return;
                    _current = Queue[idx];
                    Queue.RemoveAt(idx);
                    var data = SingletonBehaviour<CardResourceManager>.Instance.LoadCardData(_current);
                    if (data == null) { Bad.Add(_current); _current = null; return; }
                    _item.gameObject.SetActive(true);
                    _item.SetCard(data);
                    SetLayer(_item.gameObject);
                    _wait = 3;
                    _started = Time.realtimeSinceStartup;
                    return;
                }
                if (--_wait > 0) return;
                RenderCurrent();
                _current = null;
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning($"CardRenderer: {e}");
                if (_current != null) Bad.Add(_current);
                _current = null;
            }
        }

        private static bool EnsureStage()
        {
            if (_item != null && !_item.WasCollected && _cam != null) return true;
            if (Time.realtimeSinceStartup < _nextTemplateTry) return false;
            _nextTemplateTry = Time.realtimeSinceStartup + 2f;

            // 找一个已加载的卡牌控件当模板（各个面板的 cardPrefab 引用的都是它）
            CardSelectableItem template = null;
            foreach (var c in Resources.FindObjectsOfTypeAll<CardSelectableItem>())
            {
                if (c == null || c.WasCollected) continue;
                if (_item != null && c.Pointer == _item.Pointer) continue;
                template = c;
                if (!c.gameObject.scene.IsValid()) break;      // 优先用预制体本身
            }
            if (template == null) { Plugin.L.LogInfo("CardRenderer: no card template loaded yet"); return false; }

            if (_root == null)
            {
                _root = new GameObject("FRC_CardStage");
                Object.DontDestroyOnLoad(_root);
                _root.transform.position = new Vector3(0, -30000, 0);

                var camGo = new GameObject("FRC_CardCam");
                camGo.transform.SetParent(_root.transform, false);
                camGo.transform.localPosition = new Vector3(0, 0, -500);
                _cam = camGo.AddComponent<Camera>();
                _cam.orthographic = true;
                _cam.clearFlags = CameraClearFlags.SolidColor;
                _cam.backgroundColor = new Color(0, 0, 0, 0);
                _cam.cullingMask = 1 << Layer;
                _cam.nearClipPlane = 1f;
                _cam.farClipPlane = 1000f;
                _cam.enabled = false;

                var canvasGo = new GameObject("FRC_CardCanvas");
                canvasGo.layer = Layer;
                canvasGo.transform.SetParent(_root.transform, false);
                var canvas = canvasGo.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.WorldSpace;
                canvas.worldCamera = _cam;
                _canvasRt = canvasGo.GetComponent<RectTransform>();
                _canvasRt.sizeDelta = new Vector2(1000, 1000);
            }

            _item = Object.Instantiate(template, _canvasRt, false);
            _item.name = "FRC_Card";
            var rt = _item.GetComponent<RectTransform>();
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = Vector2.zero;
            rt.localScale = Vector3.one;
            rt.localRotation = Quaternion.identity;
            SetLayer(_item.gameObject);
            Plugin.L.LogInfo($"CardRenderer: template {template.name}, size {rt.rect.size}");
            return true;
        }

        private static void SetLayer(GameObject go)
        {
            foreach (var t in go.GetComponentsInChildren<Transform>(true)) t.gameObject.layer = Layer;
        }

        private static void RenderCurrent()
        {
            var rt = _item.GetComponent<RectTransform>();
            Canvas.ForceUpdateCanvases();
            // 卡牌实际大小：取所有子图形的包围盒（控件本身的 rect 有时是 0）
            var b = Bounds(rt);
            float w = b.size.x, h = b.size.y;
            if (w < 10 || h < 10) { w = 250; h = 350; b = new Bounds(rt.position, new Vector3(w, h, 1)); }
            // 宽度取 4 的倍数（DXT 压缩以 4×4 为块）
            int th = TexHeight, tw = Mathf.Max(8, Mathf.RoundToInt(TexHeight * w / h / 4f) * 4);
            // 渲染用一块共用的带深度/模板缓冲的画布（UI 遮罩要用模板）；缓存里只存读回来的颜色
            if (_scratch == null || !_scratch.IsCreated() || _scratch.width != tw || _scratch.height != th)
            {
                if (_scratch != null) { _scratch.Release(); Object.Destroy(_scratch); }
                _scratch = new RenderTexture(tw, th, 24, RenderTextureFormat.ARGB32) { name = "FRC_CardScratch" };
                _scratch.Create();
            }
            _cam.transform.position = new Vector3(b.center.x, b.center.y, rt.position.z - 500);
            _cam.orthographicSize = h / 2f;
            _cam.aspect = (float)tw / th;
            _cam.targetTexture = _scratch;
            _cam.Render();
            _cam.targetTexture = null;

            // 读回 CPU，把圆角外的透明部分垫成深色底，压成 DXT1 存盘（网页版要的 jpg 等手机来要时再从这里生成）
            var prev = RenderTexture.active;
            RenderTexture.active = _scratch;
            var tex = new Texture2D(tw, th, TextureFormat.RGBA32, false) { name = "FRC_" + _current };
            try
            {
                tex.ReadPixels(new Rect(0, 0, tw, th), 0, 0);
            }
            finally { RenderTexture.active = prev; }
            var px = tex.GetPixels32();
            for (int i = 0; i < px.Length; i++)
            {
                var c = px[i];
                if (c.a == 255) continue;
                float a = c.a / 255f;
                px[i] = new Color32((byte)(c.r * a + Bg.r * (1 - a)), (byte)(c.g * a + Bg.g * (1 - a)), (byte)(c.b * a + Bg.b * (1 - a)), 255);
            }
            Object.Destroy(tex);
            var rgb = new Texture2D(tw, th, TextureFormat.RGB24, false) { name = "FRC_" + _current };
            rgb.SetPixels32(px);
            SaveDxtAndCache(_current, rgb);
            if (Plugin.ReplayDebug.Value)
                Plugin.L.LogInfo($"[cardrender] {_current} {tw}x{th} rendered in {Time.realtimeSinceStartup - _started:F2}s");
        }

        /// <summary>
        /// 网页版要的卡面 jpg（主线程调用）。硬盘上有就直接读；没有就从显存里的卡面（DXT1）转一份 jpg 存下来；
        /// 显存里也没有就排队（读 dxt 或渲染），返回 null，网页那边下一帧再来要。
        /// 这样只有用手机看过的卡才会多存一份 jpg。
        /// </summary>
        public static byte[] Jpg(string num)
        {
            string path = FilePath(num);
            if (File.Exists(path)) return File.ReadAllBytes(path);
            if (!CheckLang()) return null;
            if (!(Get(num) is Texture2D tex)) return null;
            var rt = RenderTexture.GetTemporary(tex.width, tex.height, 0, RenderTextureFormat.ARGB32);
            var prev = RenderTexture.active;
            var t = new Texture2D(tex.width, tex.height, TextureFormat.RGB24, false);
            try
            {
                Graphics.Blit(tex, rt);
                RenderTexture.active = rt;
                t.ReadPixels(new Rect(0, 0, tex.width, tex.height), 0, 0);
                t.Apply(false, false);
                byte[] jpg = ImageConversion.EncodeToJPG(t, 88);
                Directory.CreateDirectory(Dir);
                string tmp = path + ".tmp";
                File.WriteAllBytes(tmp, jpg);
                File.Move(tmp, path, true);              // 先写临时文件再改名：网页线程不会读到写了一半的文件
                OnDisk.Add(num);
                if (Plugin.ReplayDebug.Value) Plugin.L.LogInfo($"[cardrender] {num} jpg made for web");
                return jpg;
            }
            finally
            {
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(rt);
                Object.Destroy(t);
            }
        }

        private static void Put(string num, Texture2D tex)
        {
            if (Cache.TryGetValue(num, out var old) && old != null && old != tex) Object.Destroy(old);
            Cache[num] = tex;
            Touch(num);
            while (Lru.Count > MaxCache)
            {
                var o = Lru.Last.Value;
                Lru.RemoveLast();
                if (Cache.TryGetValue(o, out var ot)) { Cache.Remove(o); if (ot != null) Object.Destroy(ot); }
            }
        }

        /// <summary>把（可读的 RGB24）纹理压成 DXT1，存 .dxt 文件，放进显存缓存（释放内存里的像素副本）。</summary>
        private static void SaveDxtAndCache(string num, Texture2D rgb)
        {
            rgb.Compress(true);
            try
            {
                if (rgb.format != TextureFormat.DXT1) throw new Exception("compress gave " + rgb.format);
                byte[] raw = rgb.GetRawTextureData();
                var head = new byte[16];
                head[0] = (byte)'F'; head[1] = (byte)'R'; head[2] = (byte)'C'; head[3] = (byte)'1';
                BitConverter.GetBytes(rgb.width).CopyTo(head, 4);
                BitConverter.GetBytes(rgb.height).CopyTo(head, 8);
                BitConverter.GetBytes((int)rgb.format).CopyTo(head, 12);
                Directory.CreateDirectory(Dir);
                string path = DxtPath(num), tmp = path + ".tmp";
                using (var fs = File.Create(tmp)) { fs.Write(head, 0, 16); fs.Write(raw, 0, raw.Length); }
                File.Move(tmp, path, true);
                OnDiskDxt.Add(num);
            }
            catch (Exception e) { Plugin.L.LogWarning($"CardRenderer: save dxt {num} failed: {e.Message}"); }
            rgb.wrapMode = TextureWrapMode.Clamp;
            rgb.Apply(false, true);
            Put(num, rgb);
        }

        private class Pending { public string Num; public Task<byte[]> Read; public float Started; public int Frame; }
        private static readonly List<Pending> Loading = new();

        /// <summary>
        /// 从硬盘缓存读卡面：.dxt 在后台线程读文件，主线程只把数据原样交给显卡（不解码，每张不到 1ms），
        /// 所以一帧能读完一整副牌组。只有 jpg 没有 dxt 的（0.6.0 留下的缓存）解码一次转成 dxt，每帧最多用 8ms。
        /// </summary>
        private static void LoadFromDisk()
        {
            // 取回读完的 dxt
            for (int i = Loading.Count - 1; i >= 0; i--)
            {
                var p = Loading[i];
                if (!p.Read.IsCompleted) continue;
                Loading.RemoveAt(i);
                Texture2D tex = null;
                try
                {
                    byte[] d = p.Read.Result;
                    if (d.Length < 16 || d[0] != 'F' || d[1] != 'R' || d[2] != 'C' || d[3] != '1') throw new Exception("bad header");
                    int w = BitConverter.ToInt32(d, 4), h = BitConverter.ToInt32(d, 8);
                    var fmt = (TextureFormat)BitConverter.ToInt32(d, 12);
                    var raw = new byte[d.Length - 16];
                    Buffer.BlockCopy(d, 16, raw, 0, raw.Length);
                    tex = new Texture2D(w, h, fmt, false) { name = "FRC_" + p.Num, wrapMode = TextureWrapMode.Clamp };
                    tex.LoadRawTextureData(raw);
                    tex.Apply(false, true);
                    Put(p.Num, tex);
                    if (Plugin.ReplayDebug.Value)
                        Plugin.L.LogInfo($"[cardrender] {p.Num} loaded from disk in {(Time.realtimeSinceStartup - p.Started) * 1000:F0}ms, {Time.frameCount - p.Frame} frames");
                }
                catch (Exception e)
                {
                    // 文件坏了：删掉，有 jpg 就从 jpg 转，没有就重新渲染
                    Plugin.L.LogWarning($"CardRenderer: load {p.Num} failed ({(e is AggregateException ae ? ae.InnerException?.Message : e.Message)})");
                    if (tex != null) Object.Destroy(tex);
                    OnDiskDxt.Remove(p.Num);
                    try { File.Delete(DxtPath(p.Num)); } catch { }
                    if (!Queue.Contains(p.Num)) Queue.Add(p.Num);
                }
            }
            // 发起新的读取（按排队顺序，也就是画面上出现的顺序）
            for (int i = 0; i < Queue.Count;)
            {
                string num = Queue[i];
                if (!OnDiskDxt.Contains(num)) { i++; continue; }
                Queue.RemoveAt(i);
                string path = DxtPath(num);
                Loading.Add(new Pending { Num = num, Read = Task.Run(() => File.ReadAllBytes(path)), Started = Time.realtimeSinceStartup, Frame = Time.frameCount });
            }
            // 只有 jpg 的：解码 → 宽度补成 4 的倍数 → 转成 dxt
            float t0 = Time.realtimeSinceStartup;
            for (int i = 0; i < Queue.Count && Time.realtimeSinceStartup - t0 < 0.008f;)
            {
                string num = Queue[i];
                if (!OnDisk.Contains(num)) { i++; continue; }
                Queue.RemoveAt(i);
                Texture2D src = null;
                try
                {
                    src = new Texture2D(2, 2, TextureFormat.RGB24, false);
                    if (!ImageConversion.LoadImage(src, File.ReadAllBytes(FilePath(num)), false)) throw new Exception("decode failed");
                    int w4 = (src.width + 3) / 4 * 4, h4 = (src.height + 3) / 4 * 4;
                    Texture2D rgb;
                    if (w4 == src.width && h4 == src.height) { rgb = src; src = null; }
                    else
                    {
                        var tmp = RenderTexture.GetTemporary(w4, h4, 0, RenderTextureFormat.ARGB32);
                        Graphics.Blit(src, tmp);
                        var prev = RenderTexture.active;
                        RenderTexture.active = tmp;
                        rgb = new Texture2D(w4, h4, TextureFormat.RGB24, false);
                        rgb.ReadPixels(new Rect(0, 0, w4, h4), 0, 0);
                        RenderTexture.active = prev;
                        RenderTexture.ReleaseTemporary(tmp);
                    }
                    rgb.name = "FRC_" + num;
                    SaveDxtAndCache(num, rgb);
                    if (Plugin.ReplayDebug.Value) Plugin.L.LogInfo($"[cardrender] {num} converted jpg → dxt");
                }
                catch (Exception e)
                {
                    Plugin.L.LogWarning($"CardRenderer: convert {num} failed ({e.Message}), re-rendering");
                    OnDisk.Remove(num);
                    try { File.Delete(FilePath(num)); } catch { }
                    Queue.Add(num);
                }
                finally { if (src != null) Object.Destroy(src); }
            }
        }

        private static Bounds Bounds(RectTransform root)
        {
            var corners = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<Vector3>(4);
            bool any = false;
            var b = new Bounds();
            foreach (var g in root.GetComponentsInChildren<UnityEngine.UI.Graphic>(false))
            {
                if (g == null || !g.enabled || !g.gameObject.activeInHierarchy) continue;
                if (g.canvasRenderer != null && g.canvasRenderer.GetAlpha() <= 0.01f) continue;
                g.rectTransform.GetWorldCorners(corners);
                for (int i = 0; i < 4; i++)
                {
                    if (!any) { b = new Bounds(corners[i], Vector3.zero); any = true; }
                    else b.Encapsulate(corners[i]);
                }
            }
            // 以控件自身矩形为准（避免悬停光效等超出卡面的装饰把范围撑大）
            root.GetWorldCorners(corners);
            var self = new Bounds(corners[0], Vector3.zero);
            self.Encapsulate(corners[2]);
            if (self.size.x > 10 && self.size.y > 10) return self;
            return b;
        }
    }
}
