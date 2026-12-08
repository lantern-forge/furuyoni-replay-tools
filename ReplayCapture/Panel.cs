using System;
using System.Diagnostics;
using System.Linq;
using Il2CppFuruyoniReplay;
using UnityEngine;
using UnityEngine.EventSystems;

namespace FuruyoniReplayCapture
{
    /// <summary>F9 打开/关闭的控制面板（IMGUI）。</summary>
    internal static class Panel
    {
        public static bool Visible;
        public static int Tab;            // 0 = 收集，1 = 录像库
        private static Rect _rect = new(10, 10, 620, 200);
        private static Font _font;
        private static bool _blockingUi, _wasVisible;
        private static EventSystem _disabledEs;

        private const float W = 620f, Row = 26f, Pad = 8f;

        public static void Update()
        {
            // 鼠标在面板上时屏蔽游戏界面的点击，避免点穿
            var mp = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);
            bool over = Visible || (ReplayControl.BarVisible && (ReplayControl.BarRect.Contains(mp) || ReplayControl.PopupRect.Contains(mp) || ReplayControl.ListBridge.Contains(mp)))
                        || (HomeButton.Visible && HomeButton.Rect.Contains(mp))
                        || Addons.Blocks(mp);
            // 注意：EventSystem 被禁用后 EventSystem.current 会变成 null，所以要记住被禁用的那个对象，之后恢复它
            if (over == _blockingUi) return;
            _blockingUi = over;
            try
            {
                if (over)
                {
                    _disabledEs = EventSystem.current;
                    if (_disabledEs != null) _disabledEs.enabled = false;
                }
                else
                {
                    if (_disabledEs != null) _disabledEs.enabled = true;
                    _disabledEs = null;
                }
            }
            catch (Exception e) { Plugin.L.LogWarning($"EventSystem toggle: {e.Message}"); _disabledEs = null; }
        }

        public static void Draw()
        {
            if (Visible && !_wasVisible)
            {
                if (Filters.OptionsLoaded) Filters.Relabel();
                if (Tab == 1) LibraryView.OnShow();
            }
            _wasVisible = Visible;
            if (!Visible)
            {
                if (Patrol.Once && Patrol.Notice.Length > 0 && !Patrol.InGame)
                {
                    Setup();
                    GUI.Label(new Rect(10, 30, 1200, 24), "[录像采集] " + Patrol.Notice);
                }
                if (Plugin.ShowOverlay.Value && MultiWatch.ActiveCount > 0)
                {
                    Setup();
                    GUI.Label(new Rect(10, 6, 1200, 24),
                        $"[录像采集] 后台观战 {MultiWatch.ActiveCount} 场 · 已存 {MultiWatch.SavedCount}  （{Plugin.PanelHotkey.Value} 打开面板）");
                }
                return;
            }
            Setup();

            if (Tab == 1)
            {
                // 录像库：全屏
                LibraryView.Draw();
                return;
            }

            Ui.Begin();
            Ui.PushFonts(16);
            try { DrawCollect(); }
            finally { Ui.PopFonts(); }
        }

        /// <summary>收集页（全屏，和录像库同样的缩放）。</summary>
        private static void DrawCollect()
        {
            float LW = Ui.LW, LH = Ui.LH;
            _rect = new Rect(0, 0, Screen.width, Screen.height);
            Art.Fill(_rect, new Color(0.055f, 0.055f, 0.07f, 0.97f));
            var e = Event.current;
            if (_pick != null && Time.frameCount - _pickSeen > 5) _pick = null;   // 面板关过又打开：不保留上次的选择小窗
            _pickSeen = Time.frameCount;
            if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape)
            {
                if (_pick != null) _pick = null; else Visible = false;
                e.Use(); return;
            }
            PickInput(e);   // 选择视角的小窗打开时，点击和滚轮先给它，下面的按钮收不到

            // ---- 顶栏
            float y = 10, h = 32;
            Ui.Text(Ui.R(14, y, 140, h), "<b>录像采集</b>", 22);
            if (GUI.Button(Ui.R(130, y + 2, 80, 28), "录像库")) { Tab = 1; LibraryView.OnShow(); return; }
            Ui.Text(Ui.R(222, y, 600, h), $"<color=#a8a8a8>Furuyoni 录像工具 {Plugin.Version}　·　{Plugin.PanelHotkey.Value} 打开/关闭</color>", 14);
            float topX = LW - 104 - 8;
            if (Addons.TopBar != null) { try { topX = Addons.TopBar(topX, y + 2); } catch (Exception ex) { Plugin.L.LogError($"[addon topbar] {ex}"); } }
            if (GUI.Button(Ui.R(LW - 104, y + 2, 92, 28), "关闭 (Esc)")) Visible = false;
            y += h + 14;

            const float RowH = 34f;
            float x = 24, colW = Mathf.Min(820f, LW * 0.55f);
            float rx = x + colW + 30, rw = LW - rx - 24;

            string tip = null;

            // ---- 左栏：批量采集
            Section(x, ref y, colW, "批量采集");
            var bgRect = Ui.R(x, y, 230, RowH);
            if (GUI.Button(bgRect, Plugin.BgEnabled.Value ? "后台观战：开" : "后台观战：关"))
                Plugin.BgEnabled.Value = !Plugin.BgEnabled.Value;
            if (bgRect.Contains(e.mousePosition))
                tip = "<color=#ffd24a><b>关闭后台观战不会中断正在进行中的观战。</b></color>\n开启时会自动观战右侧列表里符合筛选的比赛（受同时观战上限限制），结束时自动保存。";
            Ui.Text(Ui.R(x + 244, y, 130, RowH), "同时观战上限");
            if (GUI.Button(Ui.R(x + 374, y, 34, RowH), "-") && Plugin.BgMaxWatchers.Value > 1) Plugin.BgMaxWatchers.Value--;
            Ui.Text(Ui.R(x + 410, y, 36, RowH), Plugin.BgMaxWatchers.Value.ToString(), 16, TextAnchor.MiddleCenter);
            if (GUI.Button(Ui.R(x + 448, y, 34, RowH), "+") && Plugin.BgMaxWatchers.Value < 10) Plugin.BgMaxWatchers.Value++;
            var stopRect = Ui.R(x + 500, y, colW - 500, RowH);
            if (GUI.Button(stopRect, "全停")) { MultiWatch.StopAll(); Plugin.BgEnabled.Value = false; }
            if (stopRect.Contains(e.mousePosition)) tip = "关闭后台观战，并立即停止所有观战（已收到的数据丢弃）。";
            y += RowH + 10;

            float ago = Time.realtimeSinceStartup - LobbyScanner.LastScan;
            Ui.Text(Ui.R(x, y, colW - 250, RowH),
                $"本次已保存 {MultiWatch.SavedCount} 个" + (LobbyScanner.LastScan > 0 ? $"　｜　房间列表 {ago:F0}s 前更新" : "　｜　正在查询房间列表…"), 15);
            if (GUI.Button(Ui.R(x + colW - 240, y, 90, RowH), "刷新")) LobbyScanner.ForceSoon();
            if (GUI.Button(Ui.R(x + colW - 142, y, 142, RowH), "录像文件夹")) OpenReplayFolder();
            y += RowH + 4;
            if (!string.IsNullOrEmpty(LobbyScanner.LastError)) { Ui.Text(Ui.R(x, y, colW, 26), "<color=#ff9090>房间查询：" + LobbyScanner.LastError + "</color>", 15); y += 28; }
            y += 12;

            // ---- 左栏：筛选
            Section(x, ref y, colW, "筛选比赛（都不勾 = 不限；右侧只显示符合的比赛）");
            if (!Filters.OptionsLoaded) { Ui.Text(Ui.R(x, y, colW, RowH), "（进入主菜单后加载选项…）"); y += RowH; }
            else
            {
                foreach (var d in Filters.All)
                {
                    Ui.Text(Ui.R(x, y, 50, RowH), d.Title);
                    float cx = x + 54;
                    bool any = d.Selected.Count == 0;
                    if (GUI.Toggle(Ui.R(cx, y, 64, RowH), any, "不限", GUI.skin.button) && !any) Filters.Clear(d);
                    cx += 70;
                    foreach (var o in d.Options)
                    {
                        float bw = Mathf.Max(70, GUI.skin.button.CalcSize(new GUIContent(o.Label)).x / Ui.U + 20);
                        if (cx + bw > x + colW) { cx = x + 124; y += RowH + 4; }
                        bool on = d.Selected.Contains(o.Value);
                        if (GUI.Toggle(Ui.R(cx, y, bw, RowH), on, o.Label, GUI.skin.button) != on) Filters.Toggle(d, o.Value);
                        cx += bw + 6;
                    }
                    y += RowH + 8;
                }
            }
            // 段位（大厅数据里带双方段位）
            Ui.Text(Ui.R(x, y, 50, RowH), "段位");
            {
                float cx = x + 54;
                int min = Filters.MinRank;
                if (GUI.Toggle(Ui.R(cx, y, 64, RowH), min < 0, "不限", GUI.skin.button) && min >= 0) Filters.SetMinRank(-1);
                cx += 70;
                for (int k = 0; k < Filters.RankCount; k++)
                {
                    const float bw = 58;
                    if (cx + bw > x + colW) { cx = x + 124; y += RowH + 4; }
                    var br = Ui.R(cx, y, bw, RowH);
                    bool on = min == k;
                    if (GUI.Toggle(br, on, on ? Filters.RankName(k) + "+" : Filters.RankName(k), GUI.skin.button) && !on) Filters.SetMinRank(k);
                    cx += bw + 6;
                }
                y += RowH + 4;
                if (min >= 0)
                {
                    bool both = Filters.RankBoth;
                    Ui.Text(Ui.R(x + 54, y, 300, RowH), $"{Filters.RankName(min)}及以上：", 15);
                    if (GUI.Toggle(Ui.R(x + 250, y, 100, RowH), both, "双方都是", GUI.skin.button) && !both) Filters.SetRankBoth(true);
                    if (GUI.Toggle(Ui.R(x + 356, y, 100, RowH), !both, "任一方是", GUI.skin.button) && both) Filters.SetRankBoth(false);
                    y += RowH + 4;
                }
                y += 4;
            }

            y += 12;

#if WEB
            // ---- 左栏：手机查看
            Section(x, ref y, colW, "手机查看录像库（局域网）");
            if (GUI.Button(Ui.R(x, y, 170, RowH), WebServer.Running ? "网页版：开" : "网页版：关"))
            {
                if (WebServer.Running) { WebServer.Stop(); Plugin.WebEnabled.Value = false; }
                else { Plugin.WebEnabled.Value = true; WebServer.Start(); }
            }
            if (WebServer.Running && WebServer.Urls.Length > 0)
            {
                Ui.Text(Ui.R(x + 184, y, colW - 184, RowH), "手机浏览器打开：<b><color=#ffd24a>" + WebServer.Urls[0] + "</color></b>", 17);
                y += RowH + 2;
                if (WebServer.Urls.Length > 1)
                {
                    Ui.Text(Ui.R(x + 184, y, colW - 184, 24), "<color=#909090>打不开的话试试：" + string.Join("  ", WebServer.Urls.Skip(1).Take(3)) + "</color>", 13);
                    y += 26;
                }
                Ui.Text(Ui.R(x + 184, y, colW - 184, 24), "<color=#909090>手机要和电脑连同一个 WiFi，游戏要开着；第一次 Windows 防火墙询问时请允许“专用网络”。</color>", 13);
                y += 30;
            }
            else
            {
                Ui.Text(Ui.R(x + 184, y, colW - 184, RowH),
                    string.IsNullOrEmpty(WebServer.Error) ? "<color=#909090>已关闭</color>" : "<color=#ff9090>" + WebServer.Error + "</color>", 15);
                y += RowH + 8;
            }

#endif
            y += 12;
            GUI.Label(Ui.R(x, y, colW, 50), "<color=#a0a0a0>提示：右侧左键点一场比赛就在后台观战它（不占用游戏画面，自己打对局时也可以开着），再点一次停止并丢弃已收到的数据；右键点则先选择看哪一方的视角，再进入房间在画面上观战。两种观战结束时都会自动保存录像，并记下双方段位。</color>", Ui.T(14, TextAnchor.UpperLeft, false, true));

            // ---- 右栏：可观战的比赛
            DrawRooms(rx, 56, rw, LH, e, ref tip);

            if (tip != null) DrawTip(tip, e.mousePosition);
        }

        private static float _roomScroll;

        private static void DrawRooms(float rx, float ry, float rw, float LH, Event e, ref string tip)
        {
            var all = LobbyScanner.Rooms.Values.Where(MultiWatch.CanWatch).ToList();
            var rows = all.Where(Filters.Match).ToList();
            foreach (var w in MultiWatch.WatchedRooms())
                if (!rows.Any(r => r.LobbyId == w.LobbyId)) rows.Add(w);
            rows = rows.OrderBy(r => r.Rule).ThenBy(r => r.Season).ThenBy(r => r.CardPool)
                       .ThenByDescending(r => Math.Max(r.Rank1, r.Rank2)).ThenBy(r => r.LobbyId).ToList();

            Section(rx, ref ry, rw, $"可观战的比赛（显示 {rows.Count} / 共 {all.Count}）　观战中 {MultiWatch.ActiveCount}");
            if (Time.realtimeSinceStartup - Patrol.NoticeAt < 8f && Patrol.Notice.Length > 0)
            {
                Ui.Text(Ui.R(rx, ry, rw, 24), "<color=#ffd24a>" + Patrol.Notice + "</color>", 14);
                ry += 26;
            }
            float viewH = LH - ry - 20;
            var listR = Ui.R(rx, ry, rw, viewH);
            Art.Fill(listR, new Color(0, 0, 0, 0.3f));

            const float rowH = 74f, gap = 4f;
            float contentH = rows.Count * (rowH + gap) + 12;
            if (e.type == EventType.ScrollWheel && listR.Contains(e.mousePosition)) { _roomScroll += e.delta.y * 14f; e.Use(); }
            _roomScroll = Mathf.Clamp(_roomScroll, 0, Mathf.Max(0, contentH - viewH));

            if (rows.Count == 0)
            {
                string empty = LobbyScanner.LastScan < 0 ? "正在查询房间列表…"
                    : all.Count == 0 ? "现在没有可观战的比赛" : "没有符合筛选条件的比赛（左侧调整筛选）";
                Ui.Text(Ui.R(rx + 14, ry + 8, rw - 28, 30), "<color=#909090>" + empty + "</color>", 15);
                return;
            }

            bool inList = _pick == null && listR.Contains(e.mousePosition);
            GUI.BeginGroup(listR);
            float yy = 8 - _roomScroll;
            foreach (var r in rows)
            {
                if (yy + rowH < 0 || yy > viewH) { yy += rowH + gap; continue; }
                var rr = Ui.R(8, yy, rw - 16, rowH);
                var v = MultiWatch.Get(r.LobbyId);
                bool hover = inList && rr.Contains(Event.current.mousePosition);
                Color bg = v != null ? new Color(0.85f, 0.65f, 0.15f, hover ? 0.32f : 0.22f)
                                     : new Color(1, 1, 1, hover ? 0.12f : 0.05f);
                Art.Fill(rr, bg);
                if (v != null) Art.Fill(Ui.R(8, yy, 4, rowH), new Color(1f, 0.8f, 0.3f, 0.95f));

                // 第一行：赛季/卡池/规则 …… 状态
                string tags = $"{Filters.SeasonLabel(r.Season)}/{Filters.Label(Filters.CardPool, r.CardPool)}/{Filters.Label(Filters.Rule, r.Rule)}";
                Ui.Text(Ui.R(22, yy + 3, rw - 16 - 22 - 250, 22), $"<color=#a0a0a0>{tags}</color>", 13);
                string st = v == null ? "<color=#8fcf8f>可观战</color>"
                    : v.Watching ? $"<color=#ffd24a><b>观战中</b></color>  <color=#c8c8c8>记录 {v.Records}（{v.Ago:F0}s 前）</color>"
                    : $"<color=#9ec9ff>{v.State}…</color>";
                Ui.Text(Ui.R(rw - 16 - 236, yy + 2, 226, 24), st, 14, TextAnchor.MiddleRight);

                // 第二行：[A 方阵容] 名字 段位　vs　段位 名字 [B 方阵容]（禁用的变灰打叉，没选的是空框）
                int slots = Slots(r);
                const float aw = 36f, ah = 42f;
                float ay = yy + 27, span = slots * (aw + 2), right = rw - 16 - 6;
                DrawChars(r.Chars1, slots, 20, ay, aw, ah, false);
                DrawChars(r.Chars2, slots, right, ay, aw, ah, true);
                float nl = 20 + span + 6, nr = right - span - 6, nw = (nr - nl - 44) / 2;
                Ui.Text(Ui.R(nl, ay, nw, ah), $"<b>{r.Name1}</b>{RankTag(r.Rank1)}", 15);
                Ui.Text(Ui.R(nl + nw, ay, 44, ah), "<color=#a0a0a0>vs</color>", 14, TextAnchor.MiddleCenter);
                Ui.Text(Ui.R(nr - nw, ay, nw, ah), $"{RankTag(r.Rank2, true)}<b>{r.Name2}</b>", 15, TextAnchor.MiddleRight);

                if (hover) tip = (v == null ? "左键：后台观战这场比赛（结束时自动保存）" : "左键：停止后台观战，已收到的数据直接丢弃")
                                 + "\n右键：选择看哪一方的视角，然后进入房间观战（画面上看这场比赛，结束时自动保存一份录像）";
                // 右键：弹出选择视角的小窗，选好后进房间观战（已经在后台观战的会转成屏幕观战，只保存一份）
                if (inList && e.type == EventType.MouseDown && e.button == 1 && rr.Contains(e.mousePosition))
                {
                    e.Use();
                    _pick = r;
                    _pickAt = (e.mousePosition + listR.position) / Ui.U;
                }
                if (GUI.Button(rr, GUIContent.none, GUIStyle.none) && inList)
                {
                    if (v == null) MultiWatch.StartManual(r);
                    else MultiWatch.StopDiscard(r.LobbyId);
                }
                yy += rowH + gap;
            }
            GUI.EndGroup();

            if (_pick != null) { tip = null; DrawPick(e); }
        }

        private static string RankTag(int k, bool before = false) =>
            k < 0 ? "" : before ? $"<color=#ffd24a>{Filters.RankName(k)}</color> " : $" <color=#ffd24a>{Filters.RankName(k)}</color>";

        /// <summary>每人几个女神位：三拾一舍 3 个，其他 2 个（大厅数据多给了就按实际的）。</summary>
        private static int Slots(RoomInfo r) => Math.Max(r.Rule == 2 ? 3 : 2, Math.Max(r.Chars1.Length, r.Chars2.Length));

        /// <summary>画一方阵容（逻辑坐标）。fromRight：x 是右边界，整组靠右。被禁用的变灰打红叉，还没选的画空框。</summary>
        private static void DrawChars(int[] ids, int slots, float x, float y, float w, float h, bool fromRight)
        {
            float x0 = fromRight ? x - slots * (w + 2) + 2 : x;
            for (int k = 0; k < slots; k++)
            {
                int id = k < ids.Length ? ids[k] : 0;
                var r = Ui.R(x0 + k * (w + 2), y, w, h);
                if (id == 0)
                {
                    Art.Fill(r, new Color(1, 1, 1, 0.05f));
                    Art.Frame(r, new Color(1, 1, 1, 0.16f), Mathf.Max(1, Ui.U));
                    continue;
                }
                bool banned = id < 0;
                var old = GUI.color;
                if (banned) GUI.color = new Color(0.45f, 0.45f, 0.45f, 0.9f);
                Art.Draw(r, Art.Avatar(Math.Abs(id)));
                GUI.color = old;
                if (banned)
                {
                    float m = r.width * 0.2f, t = Mathf.Max(2, 3 * Ui.U);
                    var red = new Color(0.9f, 0.12f, 0.12f, 0.95f);
                    Art.Line(new Vector2(r.x + m, r.y + m), new Vector2(r.xMax - m, r.yMax - m), red, t);
                    Art.Line(new Vector2(r.xMax - m, r.y + m), new Vector2(r.x + m, r.yMax - m), red, t);
                }
            }
        }

        // ------------------------------------------------------------------ 右键：选择视角的小窗

        private static RoomInfo _pick;
        private static Vector2 _pickAt;          // 右键时的鼠标位置（逻辑坐标）
        private static int _pickSeen;
        private const float PickW = 470f, PickOptH = 62f;

        private static Rect PickRect()
        {
            float h = 10 + 34 + PickOptH * 2 + 6 + 10 + 34 + 10;
            float x = Mathf.Max(8, Mathf.Min(_pickAt.x, Ui.LW - PickW - 8));
            float y = Mathf.Max(8, Mathf.Min(_pickAt.y, Ui.LH - h - 8));
            return new Rect(x, y, PickW, h);
        }
        private static Rect PickOpt(Rect p, int side) => new(p.x + 10, p.y + 44 + (side - 1) * (PickOptH + 6), p.width - 20, PickOptH);
        private static Rect PickCancel(Rect p) => new(p.xMax - 10 - 110, p.yMax - 10 - 34, 110, 34);
        private static Rect Px(Rect r) => Ui.R(r.x, r.y, r.width, r.height);

        private static void PickInput(Event e)
        {
            if (_pick == null) return;
            if (e.type == EventType.ScrollWheel) { e.Use(); return; }
            if (e.type != EventType.MouseDown) return;
            var p = PickRect();
            var m = e.mousePosition;
            e.Use();
            int side = Px(PickOpt(p, 1)).Contains(m) ? 1 : Px(PickOpt(p, 2)).Contains(m) ? 2 : 0;
            if (side == 0 && Px(p).Contains(m) && !Px(PickCancel(p)).Contains(m)) return;   // 小窗里的空白处：不关
            var r = _pick;
            _pick = null;                                                                    // 取消 / 点到小窗外：关掉
            if (side == 0 || e.button != 0) return;
            string err = Patrol.WatchNow(r, side);
            if (err == null) Visible = false;
            else { Patrol.Notice = err; Patrol.NoticeAt = Time.realtimeSinceStartup; }
        }

        private static void DrawPick(Event e)
        {
            var r = _pick;
            var p = PickRect();
            var m = e.mousePosition;
            var pr = Px(p);
            Art.Fill(new Rect(0, 0, Screen.width, Screen.height), new Color(0, 0, 0, 0.35f));
            Art.Fill(pr, new Color(0.06f, 0.06f, 0.08f, 0.98f));
            Art.Frame(pr, new Color(1f, 0.82f, 0.35f, 0.85f), Mathf.Max(1, Ui.U));
            Ui.Text(Ui.R(p.x + 14, p.y + 10, p.width - 28, 28), "<b>选择观看哪一方的视角</b>", 16);
            int slots = Slots(r);
            for (int side = 1; side <= 2; side++)
            {
                var o = PickOpt(p, side);
                var orr = Px(o);
                bool hov = orr.Contains(m);
                Art.Fill(orr, new Color(1, 1, 1, hov ? 0.16f : 0.06f));
                if (hov) Art.Frame(orr, new Color(1f, 0.82f, 0.35f, 0.9f), Mathf.Max(1, Ui.U));
                DrawChars(side == 1 ? r.Chars1 : r.Chars2, slots, o.x + 8, o.y + (PickOptH - 48) / 2, 42, 48, false);
                float tx = o.x + 8 + slots * 44 + 10;
                string name = side == 1 ? r.Name1 : r.Name2;
                int rank = side == 1 ? r.Rank1 : r.Rank2;
                Ui.Text(Ui.R(tx, o.y, o.xMax - tx - 8, PickOptH),
                    $"<color=#a0a0a0>{(side == 1 ? "A 方" : "B 方")}</color>　<b>{name}</b>{RankTag(rank)}", 16);
            }
            var cr = Px(PickCancel(p));
            Art.Fill(cr, new Color(1, 1, 1, cr.Contains(m) ? 0.16f : 0.07f));
            Ui.Text(cr, "取消", 15, TextAnchor.MiddleCenter);
        }

        /// <summary>鼠标旁的提示框。</summary>
        private static void DrawTip(string text, Vector2 mouse)
        {
            var st = Ui.T(14, TextAnchor.UpperLeft, false, true);
            float w = 460 * Ui.U;
            float h = st.CalcHeight(new GUIContent(text), w - 20 * Ui.U) + 16 * Ui.U;
            float x = mouse.x + 16 * Ui.U, y = mouse.y + 18 * Ui.U;
            if (x + w > Screen.width) x = mouse.x - w - 8 * Ui.U;
            if (y + h > Screen.height) y = mouse.y - h - 8 * Ui.U;
            var r = new Rect(x, y, w, h);
            Art.Fill(r, new Color(0.04f, 0.04f, 0.05f, 0.96f));
            Art.Frame(r, new Color(1f, 0.82f, 0.35f, 0.8f), Mathf.Max(1, Ui.U));
            GUI.Label(new Rect(x + 10 * Ui.U, y + 8 * Ui.U, w - 20 * Ui.U, h - 16 * Ui.U), text, st);
        }

        private static void Section(float x, ref float y, float w, string title)
        {
            Ui.Text(Ui.R(x, y, w, 28), "<b>" + title + "</b>", 17);
            y += 30;
            Art.Fill(Ui.R(x, y, w, 1), new Color(1, 1, 1, 0.18f));
            y += 10;
        }

        /// <summary>深色不透明底，避免游戏背景干扰阅读。</summary>
        public static void Backdrop(Rect r)
        {
            var c = GUI.color;
            GUI.color = new Color(0.08f, 0.08f, 0.1f, 0.93f);
            GUI.DrawTexture(r, Texture2D.whiteTexture);
            GUI.color = c;
            GUI.Box(r, "");
        }

        public static void Setup()
        {
            if (_font == null)
            {
                try { _font = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft YaHei UI", "Microsoft YaHei", "SimHei", "Arial Unicode MS" }, 15); }
                catch { }
            }
            if (_font != null) GUI.skin.font = _font;
            GUI.skin.label.richText = true;
        }

        private static void OpenReplayFolder()
        {
            try
            {
                string root = ReplayManager.Instance?.ReplayRootPath;
                if (string.IsNullOrEmpty(root)) return;
                Process.Start(new ProcessStartInfo { FileName = root.Replace('/', '\\'), UseShellExecute = true });
            }
            catch (Exception e) { Plugin.L.LogWarning($"Open folder failed: {e.Message}"); }
        }
    }
}
