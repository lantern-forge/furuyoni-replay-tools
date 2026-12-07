using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using BepInEx;
using UnityEngine;
using Object = UnityEngine.Object;

namespace FuruyoniReplayCapture
{
    /// <summary>
    /// 局域网网页版录像库：手机和电脑连同一个 WiFi，浏览器打开 http://电脑IP:端口 就能看双方阵容和卡组。
    /// 只读、只响应 GET。网络部分在后台线程；凡是要调用游戏代码的（读牌组、牌名、导出头像/卡面图片）
    /// 都放进队列交给 Unity 主线程执行（IL2CPP 对象不能在别的线程碰）。
    /// 头像和卡面图片导出一次后缓存在 BepInEx\cache\FuruyoniReplayCapture\web\。
    /// </summary>
    internal static class WebServer
    {
        private class Job
        {
            public Func<byte[]> Work;
            public byte[] Result;
            public float Deadline;
            public readonly ManualResetEventSlim Done = new(false);
        }

        private static TcpListener _listener;
        private static Thread _thread;
        private static volatile bool _running;
        private static readonly ConcurrentQueue<Job> Incoming = new();
        private static readonly List<Job> Waiting = new();          // 只在主线程访问
        private static bool _indexKicked;
        private static readonly Regex NameRe = new(@"^[A-Za-z0-9_\-]+$");
        private static readonly Regex CardRe = new(@"^[a-z0-9_]+$");

        public static string[] Urls = Array.Empty<string>();
        public static string Error = "";
        public static bool Running => _running;
        public static bool NeedsCards => Waiting.Count > 0;

        private static string CacheDir => Path.Combine(Paths.CachePath, "FuruyoniReplayCapture", "web");

        // ------------------------------------------------------------------ 启停

        public static void Start()
        {
            if (_running) return;
            Error = "";
            int port = Plugin.WebPort.Value;
            try
            {
                _listener = new TcpListener(IPAddress.Any, port);
                _listener.Start();
                _running = true;
                _thread = new Thread(AcceptLoop) { IsBackground = true, Name = "FRC_Web" };
                _thread.Start();
                Urls = LocalAddresses().Select(a => $"http://{a}:{port}/").ToArray();
                Plugin.L.LogInfo($"Web library listening on port {port}: {string.Join("  ", Urls)}");
            }
            catch (Exception e)
            {
                _running = false;
                Error = e is SocketException se && se.SocketErrorCode == SocketError.AddressAlreadyInUse
                    ? $"端口 {port} 已被占用（可在配置 [Web] Port 换一个）" : e.Message;
                Plugin.L.LogWarning($"Web library start failed: {e.Message}");
            }
        }

        public static void Stop()
        {
            _running = false;
            try { _listener?.Stop(); } catch { }
            _listener = null;
            Urls = Array.Empty<string>();
        }

        /// <summary>本机的局域网 IPv4 地址（虚拟网卡排在后面）。</summary>
        private static IEnumerable<string> LocalAddresses()
        {
            var list = new List<(string ip, int score)>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    string desc = (ni.Name + " " + ni.Description).ToLowerInvariant();
                    bool virt = desc.Contains("virtual") || desc.Contains("vethernet") || desc.Contains("vmware") ||
                                desc.Contains("hyper-v") || desc.Contains("wsl") || desc.Contains("vpn") || desc.Contains("tap");
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        string ip = ua.Address.ToString();
                        if (ip.StartsWith("169.254.")) continue;
                        bool lan = ip.StartsWith("192.168.") || ip.StartsWith("10.") || Regex.IsMatch(ip, @"^172\.(1[6-9]|2\d|3[01])\.");
                        list.Add((ip, (virt ? 0 : 2) + (lan ? 1 : 0)));
                    }
                }
            }
            catch (Exception e) { Plugin.L.LogWarning($"Web: list addresses: {e.Message}"); }
            return list.OrderByDescending(x => x.score).Select(x => x.ip).Distinct();
        }

        // ------------------------------------------------------------------ 主线程

        /// <summary>每帧在主线程调用：执行网页请求排进来的任务（每帧最多约 6 毫秒）。</summary>
        public static void Pump()
        {
            if (!_running) return;
            while (Incoming.TryDequeue(out var j)) Waiting.Add(j);
            if (!_indexKicked && ReplayIndex.Root != null)
            {
                _indexKicked = true;
                if (!ReplayIndex.Scanning && ReplayIndex.Snapshot().Count == 0) ReplayIndex.Refresh();
            }
            if (Waiting.Count == 0) return;
            float now = Time.realtimeSinceStartup;
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < Waiting.Count && sw.ElapsedMilliseconds < 6; i++)
            {
                var j = Waiting[i];
                if (j.Deadline == 0) j.Deadline = now + 25f;
                byte[] r = null;
                bool done;
                try { r = j.Work(); done = r != null || now > j.Deadline; }
                catch (Exception e) { Plugin.L.LogWarning($"Web job: {e.Message}"); done = true; }
                if (!done) continue;
                j.Result = r;
                j.Done.Set();
                Waiting.RemoveAt(i--);
            }
        }

        /// <summary>在主线程执行 work（返回 null 表示“还没好”，下一帧再试），等结果。</summary>
        private static byte[] OnMain(Func<byte[]> work, int timeoutMs = 30000)
        {
            var j = new Job { Work = work };
            Incoming.Enqueue(j);
            return j.Done.Wait(timeoutMs) ? j.Result : null;
        }

        // ------------------------------------------------------------------ HTTP

        private static void AcceptLoop()
        {
            while (_running)
            {
                TcpClient c;
                try { c = _listener.AcceptTcpClient(); }
                catch { if (!_running) break; Thread.Sleep(100); continue; }
                ThreadPool.QueueUserWorkItem(_ => Handle(c));
            }
        }

        private static void Handle(TcpClient c)
        {
            using (c)
            {
                try
                {
                    c.ReceiveTimeout = 5000;
                    c.SendTimeout = 15000;
                    var s = c.GetStream();
                    string path = ReadRequestPath(s);
                    if (path == null) return;
                    Route(s, path);
                }
                catch (Exception e) { if (Plugin.ReplayDebug.Value) Plugin.L.LogInfo($"Web: {e.Message}"); }
            }
        }

        private static string ReadRequestPath(NetworkStream s)
        {
            var buf = new byte[8192];
            int len = 0;
            while (len < buf.Length)
            {
                int n = s.Read(buf, len, buf.Length - len);
                if (n <= 0) break;
                len += n;
                if (Encoding.ASCII.GetString(buf, 0, len).Contains("\r\n\r\n")) break;
            }
            string head = Encoding.ASCII.GetString(buf, 0, len);
            int eol = head.IndexOf("\r\n", StringComparison.Ordinal);
            var parts = (eol > 0 ? head.Substring(0, eol) : head).Split(' ');
            if (parts.Length < 2) return null;
            if (parts[0] != "GET") { Send(s, 405, "text/plain", Encoding.UTF8.GetBytes("GET only")); return null; }
            string p = parts[1];
            int q = p.IndexOf('?');
            if (q >= 0) p = p.Substring(0, q);
            return Uri.UnescapeDataString(p);
        }

        private static void Route(NetworkStream s, string path)
        {
            if (path == "/" || path == "/index.html")
            {
                Send(s, 200, "text/html; charset=utf-8", Page(), "no-cache");
                return;
            }
            if (path == "/api/list")
            {
                var b = OnMain(ListJson);
                if (b == null) Send(s, 503, "text/plain", Encoding.UTF8.GetBytes("busy"));
                else Send(s, 200, "application/json; charset=utf-8", b, "no-cache");
                return;
            }
            if (path.StartsWith("/api/replay/"))
            {
                string name = path.Substring("/api/replay/".Length);
                if (!NameRe.IsMatch(name)) { Send(s, 404, "text/plain", Array.Empty<byte>()); return; }
                var b = OnMain(() => DetailJson(name));
                if (b == null) Send(s, 404, "text/plain", Array.Empty<byte>());
                else Send(s, 200, "application/json; charset=utf-8", b, "no-cache");
                return;
            }
            if (path.StartsWith("/img/avatar/") && path.EndsWith(".png"))
            {
                string id = path.Substring(12, path.Length - 16);
                if (!int.TryParse(id, out int cid) || cid < 0 || cid > 100000) { Send(s, 404, "text/plain", Array.Empty<byte>()); return; }
                Image(s, $"avatar_{cid}.png", "image/png", () => AvatarPng(cid));
                return;
            }
            if (path.StartsWith("/img/card/") && path.EndsWith(".jpg"))
            {
                string num = path.Substring(10, path.Length - 14);
                if (!CardRe.IsMatch(num)) { Send(s, 404, "text/plain", Array.Empty<byte>()); return; }
                Image(s, $"card_{num}.jpg", "image/jpeg", () => CardJpg(num));
                return;
            }
            Send(s, 404, "text/plain", Encoding.UTF8.GetBytes("not found"));
        }

        private static void Image(NetworkStream s, string file, string type, Func<byte[]> make)
        {
            string p = Path.Combine(CacheDir, file);
            byte[] b = null;
            try { if (File.Exists(p)) b = File.ReadAllBytes(p); } catch { }
            if (b == null)
            {
                b = OnMain(make);
                if (b != null)
                {
                    try { Directory.CreateDirectory(CacheDir); File.WriteAllBytes(p, b); } catch { }
                }
            }
            if (b == null) Send(s, 503, "text/plain", Encoding.UTF8.GetBytes("not ready"));
            else Send(s, 200, type, b, "max-age=604800");
        }

        private static void Send(NetworkStream s, int code, string type, byte[] body, string cache = null)
        {
            string status = code switch { 200 => "OK", 404 => "Not Found", 405 => "Method Not Allowed", 503 => "Service Unavailable", _ => "Error" };
            var h = new StringBuilder();
            h.Append($"HTTP/1.1 {code} {status}\r\n");
            h.Append($"Content-Type: {type}\r\n");
            h.Append($"Content-Length: {body.Length}\r\n");
            if (cache != null) h.Append($"Cache-Control: {cache}\r\n");
            h.Append("Connection: close\r\n\r\n");
            var hb = Encoding.ASCII.GetBytes(h.ToString());
            s.Write(hb, 0, hb.Length);
            if (body.Length > 0) s.Write(body, 0, body.Length);
            s.Flush();
        }

        private static byte[] _page;
        private static byte[] Page()
        {
            if (_page != null) return _page;
            using var st = typeof(WebServer).Assembly.GetManifestResourceStream("web_index.html");
            if (st == null) return Encoding.UTF8.GetBytes("index.html missing");
            var ms = new MemoryStream();
            st.CopyTo(ms);
            return _page = ms.ToArray();
        }

        // ------------------------------------------------------------------ 数据（主线程）

        private static readonly JsonSerializerOptions Json = new()
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        private static Dictionary<string, object> EntryObj(ReplayIndex.Entry e)
        {
            var meta = ReplayIndex.GetMeta(e.Name);
            object P(int pid) => new Dictionary<string, object>
            {
                ["name"] = e.PlayerName(pid),
                ["picked"] = e.Picked(pid),
                ["played"] = e.Played(pid),
                ["rank"] = ReplayIndex.Rank(e.Name, pid),
            };
            return new Dictionary<string, object>
            {
                ["id"] = e.Name,
                ["time"] = e.Time,
                ["season"] = e.Season,
                ["pool"] = e.CardPool,
                ["rule"] = e.Rule,
                ["winner"] = e.Winner,
                ["ended"] = e.Ended,
                ["bad"] = e.Bad,
                ["fav"] = meta?.Fav ?? false,
                ["note"] = meta?.Note ?? "",
                ["p"] = new[] { P(1), P(2) },
            };
        }

        private static byte[] ListJson()
        {
            var all = ReplayIndex.Snapshot().OrderByDescending(e => e.Time).ThenByDescending(e => e.Name).ToList();
            var ids = all.SelectMany(e => e.Played1.Concat(e.Played2).Concat(e.Picked1).Concat(e.Picked2))
                         .Where(id => id > 0).Distinct().OrderBy(Charas.Base).ThenBy(id => id).ToList();
            var seasons = new List<object>();
            var pools = new List<object>();
            var rules = new List<object>();
            if (Filters.OptionsLoaded)
            {
                foreach (var o in Filters.Season.Options) seasons.Add(new { v = Filters.SeasonVersion(o.Value), label = o.Label });
                foreach (var o in Filters.CardPool.Options) pools.Add(new { v = o.Value, label = o.Label });
                foreach (var o in Filters.Rule.Options) rules.Add(new { v = o.Value, label = o.Label });
            }
            var obj = new Dictionary<string, object>
            {
                ["scanning"] = ReplayIndex.Scanning,
                ["megami"] = ids.Select(id => new { id, name = Charas.Name(id), b = Charas.Base(id) }).ToList(),
                ["seasons"] = seasons,
                ["pools"] = pools,
                ["rules"] = rules,
                ["ranks"] = Enumerable.Range(0, Filters.RankCount).Select(Filters.RankName).ToList(),
                ["replays"] = all.Select(EntryObj).ToList(),
            };
            return JsonSerializer.SerializeToUtf8Bytes(obj, Json);
        }

        private static byte[] DetailJson(string name)
        {
            var e = ReplayIndex.Snapshot().FirstOrDefault(x => x.Name == name);
            if (e == null) return Encoding.UTF8.GetBytes("null");
            var obj = EntryObj(e);
            var deck = Decks.Get(e);
            var cards = new Dictionary<string, object>();
            object D(int pid)
            {
                var n = deck?.Normal(pid) ?? Array.Empty<string>();
                var sp = deck?.Special(pid) ?? Array.Empty<string>();
                foreach (var c in n.Concat(sp))
                {
                    if (cards.ContainsKey(c)) continue;
                    var info = Art.Info(c);
                    cards[c] = new { name = Art.CardName(c), kind = info.Kind, stats = info.Stats, text = info.Text };
                }
                return new { normal = n, special = sp };
            }
            obj["decks"] = new[] { D(1), D(2) };
            obj["cards"] = cards;
            obj["deckError"] = deck?.Error;
            return JsonSerializer.SerializeToUtf8Bytes(obj, Json);
        }

        // ------------------------------------------------------------------ 图片（主线程）

        private static readonly Color32 PageBg = new(21, 21, 27, 255);

        private static byte[] AvatarPng(int id)
        {
            var sp = Art.Avatar(id);
            if (sp == null) return null;                // 还没加载好，下一帧再试
            var r = sp.textureRect;
            return Read(sp.texture, new Rect(r.x, r.y, r.width, r.height), false);
        }

        private static byte[] CardJpg(string num)
        {
            var tex = CardRenderer.Get(num);            // 没渲染好会排队，返回 null
            if (tex == null) return null;
            return Read(tex, new Rect(0, 0, tex.width, tex.height), true);
        }

        /// <summary>把（可能压缩、不可读的）纹理的一块读回 CPU，编码成 PNG / JPG。</summary>
        private static byte[] Read(Texture src, Rect area, bool jpg)
        {
            RenderTexture tmp = null;
            var rt = src as RenderTexture;
            if (rt == null)
            {
                tmp = RenderTexture.GetTemporary(src.width, src.height, 0, RenderTextureFormat.ARGB32);
                Graphics.Blit(src, tmp);
                rt = tmp;
            }
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            var t = new Texture2D((int)area.width, (int)area.height, TextureFormat.RGBA32, false);
            try
            {
                t.ReadPixels(area, 0, 0);
                t.Apply();
                if (jpg)
                {
                    // JPG 没有透明：把卡牌圆角外的透明部分垫成网页的底色
                    Color32[] px = t.GetPixels32();
                    for (int i = 0; i < px.Length; i++)
                    {
                        var c = px[i];
                        if (c.a == 255) continue;
                        float a = c.a / 255f;
                        px[i] = new Color32((byte)(c.r * a + PageBg.r * (1 - a)), (byte)(c.g * a + PageBg.g * (1 - a)),
                                            (byte)(c.b * a + PageBg.b * (1 - a)), 255);
                    }
                    t.SetPixels32(px);
                    t.Apply();
                    return (byte[])ImageConversion.EncodeToJPG(t, 88);
                }
                return (byte[])ImageConversion.EncodeToPNG(t);
            }
            finally
            {
                RenderTexture.active = prev;
                if (tmp != null) RenderTexture.ReleaseTemporary(tmp);
                Object.Destroy(t);
            }
        }
    }
}
