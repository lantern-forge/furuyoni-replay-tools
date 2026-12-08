using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace FuruyoniReplayCapture
{
    /// <summary>
    /// 全屏录像库：左边是录像列表（双方 3 选 1 禁阵容一眼可见），右边是选中录像的简要信息和双方牌组（游戏卡图）。
    /// 所有坐标按 1600×900 的逻辑尺寸写，再按屏幕高度等比放大（字号也一起放大，保证清晰）。
    /// </summary>
    internal static class LibraryView
    {
        private static readonly HashSet<int> SelMegami = new();
        private static readonly HashSet<int> SelSeason = new();     // 版本号
        private static readonly HashSet<int> SelPool = new();
        private static bool _favOnly, _includeBanned;
        private static int _minRank = -1;            // 段位筛选：-1 = 不限，0 = 一段 …
        private static bool _rankBoth = true;
        private static bool _megaCombo;              // 女神：true = 组合（同一方阵容，最多 3 位），false = 单选（任一方出现任一位即可）
        private const int MenuNone = 0, MenuMegami = 1, MenuSeason = 2, MenuPool = 3, MenuRank = 4;
        private static int _open;                    // 当前展开的下拉菜单（同时只展开一个）
        private static readonly PressDrag _split = new();   // 分隔条 / 收起后的竖栏：按住拖动调宽度，点一下收起/展开
        private static bool _sbDrag;                           // 正在拖列表的滚动条
        private static float _sbOffset;
        private static float _listViewH = 300f;
        private static string _confirmDelete;        // 正在确认删除的录像
        private static string _search = "";
        private static Vector2 _scroll;
        private static string _editing, _editText = "";
        private static List<ReplayIndex.Entry> _list = new();
        private static List<int> _megamiPresent = new();
        private static int _builtVersion = -1;
        private static string _builtKey = "";
        private static bool _opened;
        private static string _selected;
        private static string _hoverCard;
        public static string Message = "";

        private static float U = 1f;                 // 逻辑单位 → 像素
        private const float RowH = 92f, MinListW = 430f, Splitter = 14f, CollapsedW = 26f;
        private static readonly Color Gold = new(1f, 0.82f, 0.3f);
        private static readonly Color Dim = new(1f, 1f, 1f, 0.07f);

        public static void OnShow()
        {
            if (!_opened || !ReplayIndex.Scanning) ReplayIndex.Refresh();
            _opened = true;
        }

        private static Rect R(float x, float y, float w, float h) => new(x * U, y * U, w * U, h * U);
        private static int Fs(float s) => Mathf.Max(8, Mathf.RoundToInt(s * U));

        // ------------------------------------------------------------------ 字号

        private static int _oldLabel, _oldButton, _oldToggle, _oldText;
        private static void PushFonts()
        {
            var sk = GUI.skin;
            _oldLabel = sk.label.fontSize; _oldButton = sk.button.fontSize; _oldToggle = sk.toggle.fontSize; _oldText = sk.textField.fontSize;
            sk.label.fontSize = sk.button.fontSize = sk.toggle.fontSize = sk.textField.fontSize = Fs(15);
        }
        private static void PopFonts()
        {
            var sk = GUI.skin;
            sk.label.fontSize = _oldLabel; sk.button.fontSize = _oldButton; sk.toggle.fontSize = _oldToggle; sk.textField.fontSize = _oldText;
        }

        private static GUIStyle _txt;
        /// <summary>可指定字号/颜色/对齐的文字样式（每次调用都会改同一个样式对象，立即使用）。</summary>
        private static GUIStyle T(float size, TextAnchor anchor = TextAnchor.MiddleLeft, bool bold = false)
        {
            _txt ??= new GUIStyle { richText = true, clipping = TextClipping.Clip, wordWrap = false };
            _txt.font = GUI.skin.font;
            _txt.fontSize = Fs(size);
            _txt.alignment = anchor;
            _txt.fontStyle = bold ? FontStyle.Bold : FontStyle.Normal;
            _txt.normal.textColor = Color.white;
            return _txt;
        }

        private static void Text(Rect r, string s, float size = 15, TextAnchor anchor = TextAnchor.MiddleLeft, bool bold = false) =>
            GUI.Label(r, s, T(size, anchor, bold));

        // ------------------------------------------------------------------ 主绘制

        public static void Draw()
        {
            U = Mathf.Max(0.6f, Mathf.Min(Screen.height / 900f, Screen.width / 1600f));
            float W = Screen.width / U, H = Screen.height / U;
            PushFonts();
            try
            {
                Rebuild();
                _hoverCard = null;
                Art.Fill(new Rect(0, 0, Screen.width, Screen.height), new Color(0.055f, 0.055f, 0.07f, 0.97f));
                bool modal = _confirmDelete != null;
                if (Event.current.type == EventType.KeyDown && Event.current.keyCode == KeyCode.Escape && _editing == null)
                {
                    if (modal) _confirmDelete = null; else Panel.Visible = false;
                    Event.current.Use(); return;
                }
                bool oldEnabled = GUI.enabled;
                if (modal) GUI.enabled = false;     // 确认框打开时，后面的界面不响应点击

                float y = DrawTopBar(W);
                y = DrawFilters(W, y);

                float listTop = y + 4, listH = H - listTop - 10;
                var sel = _list.FirstOrDefault(e => e.Name == _selected) ?? _list.FirstOrDefault();
                if (sel != null) _selected = sel.Name;
                if (!modal && _editing == null) HandleKeys();
                float dx;
                if (Plugin.LibListCollapsed.Value)
                {
                    // 收起：只剩一条竖栏，点一下展开；按住往右拖直接拉出列表
                    var strip = R(12, listTop, CollapsedW, listH);
                    Art.Fill(strip, new Color(1, 1, 1, _split.Down ? 0.2f : strip.Contains(Event.current.mousePosition) ? 0.14f : 0.08f));
                    Text(R(12, listTop + listH / 2 - 90, CollapsedW, 180), "▶\n\n录\n像\n列\n表", 14, TextAnchor.MiddleCenter);
                    if (_split.Handle(strip) == PressDrag.Result.Click || _split.Dragging) Plugin.LibListCollapsed.Value = false;
                    dx = 12 + CollapsedW + 10;
                }
                else
                {
                    float maxW = Mathf.Max(MinListW, W * 0.55f);
                    float lw = Mathf.Clamp(Plugin.LibListWidth.Value, MinListW, maxW);
                    DrawList(12, listTop, lw, listH);
                    lw = DrawSplitter(12 + lw, listTop, listH, MinListW, maxW, lw);
                    dx = 12 + lw + Splitter;
                }
                // 详情区里滚动鼠标滚轮 = 上一个/下一个录像
                var ev = Event.current;
                if (!modal && _editing == null && ev.type == EventType.ScrollWheel &&
                    R(dx, listTop, W - dx - 12, listH).Contains(ev.mousePosition) && Mathf.Abs(ev.delta.y) > 0.01f)
                {
                    Move(ev.delta.y > 0 ? 1 : -1);
                    sel = _list.FirstOrDefault(e2 => e2.Name == _selected) ?? sel;
                    ev.Use();
                }
                DrawDetail(sel, dx, listTop, W - dx - 12, listH);

                GUI.enabled = oldEnabled;
                if (modal) DrawConfirmDelete(W, H);
                else if (_hoverCard != null) DrawCardZoom(_hoverCard, W, H);
            }
            finally { PopFonts(); }
        }

        private static float DrawTopBar(float W)
        {
            float y = 10, h = 32;
            Text(R(14, y, 120, h), "<b>录像库</b>", 22);
            // 和录像采集页的“录像库”按钮同一位置，点同一个地方来回切换
            if (GUI.Button(R(130, y + 2, 80, 28), "录像采集")) { Panel.Tab = 0; }
            _favOnly = GUI.Toggle(R(232, y + 6, 100, 24), _favOnly, " 只看收藏");
            _includeBanned = GUI.Toggle(R(336, y + 6, 136, 24), _includeBanned, " 筛选含被禁女神");
            bool hide = GUI.Toggle(R(476, y + 6, 130, 24), !Plugin.ShowBothHands.Value, " 隐藏对手手牌");
            if (hide == Plugin.ShowBothHands.Value) Plugin.ShowBothHands.Value = !hide;
            Text(R(614, y, 44, h), "搜索");
            _search = GUI.TextField(R(658, y + 3, 180, 26), _search ?? "");
            string status = $"{_list.Count} 个录像" + (ReplayIndex.Status.Length > 0 ? " · " + ReplayIndex.Status : "");
            Text(R(848, y, W - 848 - 110, h), $"<color=#a8a8a8>{Esc(status)}</color>", 14);
            if (GUI.Button(R(W - 104, y + 2, 92, 28), "关闭 (Esc)")) Panel.Visible = false;
            return y + h + 6;
        }

        private const float ChipW = 40, ChipH = 45, ChipGap = 4, ChipRowH = ChipH + 20;

        /// <summary>
        /// 筛选区一行：女神 / 赛季 / 卡池 / 段位，都是下拉按钮，点开在下面展开选项区；
        /// 同时只展开一个，打开另一个时自动收起前一个。
        /// </summary>
        private static float DrawFilters(float W, float y)
        {
            float by = y + 2, x = 14;
            Text(R(x, by, 40, 28), "女神");
            x += 42;
            string ml = SelMegami.Count == 0 ? "不限" : $"{(_megaCombo ? "组合" : "单选")} {SelMegami.Count} 位";
            x = DropButton(x, by, ml, MenuMegami, SelMegami.Count > 0) + 6;
            if (_open != MenuMegami && SelMegami.Count > 0)
            {
                // 收起时显示已选的女神（点一下取消）
                foreach (var b in OrderedSel())
                {
                    if (x > W * 0.4f) { Text(R(x, by, 20, 28), "…"); x += 20; break; }
                    var r = R(x, by - 2, 28, 32);
                    Art.Draw(r, Art.Avatar(b));
                    if (r.Contains(Event.current.mousePosition)) Art.Frame(r, Gold, Mathf.Max(1, U));
                    if (GUI.Button(r, GUIContent.none, GUIStyle.none)) SelMegami.Remove(b);
                    x += 30;
                }
            }
            x += 24;
            if (Filters.OptionsLoaded)
            {
                Text(R(x, by, 40, 28), "赛季");
                x = DropButton(x + 42, by, Labels(Filters.Season.Options.Select(o => (Filters.SeasonVersion(o.Value), o.Label)), SelSeason), MenuSeason, SelSeason.Count > 0) + 24;
                Text(R(x, by, 40, 28), "卡池");
                x = DropButton(x + 42, by, Labels(Filters.CardPool.Options.Select(o => (o.Value, o.Label)), SelPool), MenuPool, SelPool.Count > 0) + 24;
            }
            Text(R(x, by, 40, 28), "段位");
            string rl = _minRank < 0 ? "不限" : $"{Filters.RankName(_minRank)}+（{(_rankBoth ? "双方" : "任一方")}）";
            DropButton(x + 42, by, rl, MenuRank, _minRank >= 0);
            y += 36;

            if (_open == MenuMegami) y = DrawMegamiGrid(W, y);
            else if (_open == MenuSeason && Filters.OptionsLoaded)
                y = DrawOptionBar(W, y, Filters.Season.Options.Select(o => (Filters.SeasonVersion(o.Value), o.Label)), SelSeason);
            else if (_open == MenuPool && Filters.OptionsLoaded)
                y = DrawOptionBar(W, y, Filters.CardPool.Options.Select(o => (o.Value, o.Label)), SelPool);
            else if (_open == MenuRank) y = DrawRankBar(W, y);

            string msg = Message.Length > 0 ? Message : ReplayControl.Status;
            if (!string.IsNullOrEmpty(msg))
            {
                Text(R(14, y, W - 28, 22), "<color=#ffd080>" + Esc(msg) + "</color>", 14);
                y += 22;
            }
            return y;
        }

        /// <summary>下拉按钮：显示当前选择，点击展开/收起（会收起其它已展开的菜单）。返回右边界。</summary>
        private static float DropButton(float x, float y, string text, int id, bool hasValue)
        {
            bool open = _open == id;
            string l = text + (open ? " ▴" : " ▾");
            float bw = Mathf.Max(76, GUI.skin.button.CalcSize(new GUIContent(l)).x / U + 16);
            bool active = open || hasValue;
            if (GUI.Toggle(R(x, y, bw, 28), active, l, GUI.skin.button) != active) _open = open ? MenuNone : id;
            return x + bw;
        }

        private static string Labels(IEnumerable<(int value, string label)> opts, HashSet<int> sel)
        {
            if (sel.Count == 0) return "不限";
            var ls = opts.Where(o => sel.Contains(o.value)).Select(o => o.label).ToList();
            return ls.Count == 0 ? "不限" : string.Join(" / ", ls);
        }

        private static List<int> OrderedSel() =>
            _megamiPresent.Where(SelMegami.Contains).Concat(SelMegami.Where(m => !_megamiPresent.Contains(m))).ToList();

        /// <summary>展开的赛季/卡池选项栏（可多选）。</summary>
        private static float DrawOptionBar(float W, float y, IEnumerable<(int value, string label)> opts, HashSet<int> sel)
        {
            Art.Fill(R(10, y, W - 20, 36), new Color(1, 1, 1, 0.06f));
            float x = 18, by = y + 4;
            if (GUI.Toggle(R(x, by, 52, 28), sel.Count == 0, "不限", GUI.skin.button) && sel.Count > 0) sel.Clear();
            x += 60;
            foreach (var (v, label) in opts)
            {
                float bw = Mathf.Max(60, GUI.skin.button.CalcSize(new GUIContent(label)).x / U + 16);
                bool on = sel.Contains(v);
                if (GUI.Toggle(R(x, by, bw, 28), on, label, GUI.skin.button) != on) { if (on) sel.Remove(v); else sel.Add(v); }
                x += bw + 4;
            }
            return y + 42;
        }

        /// <summary>展开的女神选择区：第一行“不限 / 组合 / 单选”，下面是全部女神头像（自动换行）。</summary>
        private static float DrawMegamiGrid(float W, float y)
        {
            int rows = 1;
            {   // 先算行数，画底色
                float tx = 18; int lb = -1;
                foreach (var b in _megamiPresent)
                {
                    float gx = lb >= 0 && Charas.Base(b) != lb ? 7 : 0;
                    if (tx + gx + ChipW > W - 18) { rows++; tx = 18; gx = 0; }
                    tx += gx + ChipW + ChipGap; lb = Charas.Base(b);
                }
            }
            const float head = 38;
            Art.Fill(R(10, y, W - 20, head + rows * ChipRowH + 8), new Color(1, 1, 1, 0.05f));
            float hy = y + 6;
            if (GUI.Toggle(R(18, hy, 52, 28), SelMegami.Count == 0, "不限", GUI.skin.button) && SelMegami.Count > 0) SelMegami.Clear();
            if (GUI.Toggle(R(84, hy, 64, 28), _megaCombo, "组合", GUI.skin.button) && !_megaCombo)
            {
                _megaCombo = true;
                // 组合最多 3 位：多出来的去掉
                foreach (var extra in OrderedSel().Skip(3)) SelMegami.Remove(extra);
            }
            if (GUI.Toggle(R(152, hy, 64, 28), !_megaCombo, "单选", GUI.skin.button) && _megaCombo) _megaCombo = false;

            float x = 18, yy = y + head + 6;
            int lastBase = -1;
            foreach (var b in _megamiPresent)
            {
                // 同一位女神的不同形态（原版 / A1 / A2…）挨在一起，不同女神之间留一点空
                float gx = lastBase >= 0 && Charas.Base(b) != lastBase ? 7 : 0;
                if (x + gx + ChipW > W - 18) { x = 18; yy += ChipRowH; gx = 0; }
                x += gx;
                lastBase = Charas.Base(b);
                var r = R(x, yy, ChipW, ChipH);
                bool on = SelMegami.Contains(b);
                bool full = _megaCombo && !on && SelMegami.Count >= 3;
                var old = GUI.color;
                if (full) GUI.color = new Color(0.35f, 0.35f, 0.35f, 0.6f);
                else if (SelMegami.Count > 0 && !on) GUI.color = new Color(0.55f, 0.55f, 0.55f, 0.8f);
                Art.Draw(r, Art.Avatar(b));
                GUI.color = old;
                if (on) Art.Frame(R(x - 2, yy - 2, ChipW + 4, ChipH + 4), Gold, Mathf.Max(1, 2 * U));
                Text(R(x - 6, yy + ChipH, ChipW + 12, 16), on ? $"<color=#ffd24a>{Charas.Name(b)}</color>" : Charas.Name(b), 11, TextAnchor.UpperCenter);
                if (GUI.Button(R(x, yy, ChipW, ChipH + 16), GUIContent.none, GUIStyle.none))
                {
                    if (on) SelMegami.Remove(b);
                    else if (!full) SelMegami.Add(b);
                }
                x += ChipW + ChipGap;
            }
            return y + head + rows * ChipRowH + 14;
        }

        /// <summary>列表和详情之间的分隔条：整条都能按住拖动调宽度，点一下收起列表。</summary>
        private static float DrawSplitter(float x, float y, float h, float minW, float maxW, float lw)
        {
            var e = Event.current;
            var bar = R(x, y, Splitter, h);
            bool hover = bar.Contains(e.mousePosition);
            Art.Fill(R(x + 2, y, Splitter - 4, h), new Color(1, 1, 1, _split.Dragging ? 0.3f : hover || _split.Down ? 0.18f : 0.07f));
            Text(R(x, y + h / 2 - 44, Splitter, 20), "◀", 11, TextAnchor.MiddleCenter);
            for (int k = 0; k < 3; k++) Art.Fill(R(x + Splitter / 2 - 1, y + h / 2 - 12 + k * 10, 2, 6), new Color(1, 1, 1, 0.6f));
            var r = _split.Handle(bar);
            if (_split.Dragging)
            {
                lw = Mathf.Clamp(e.mousePosition.x / U - 12 - Splitter / 2, minW, maxW);
                Plugin.LibListWidth.Value = Mathf.Round(lw);
            }
            if (r == PressDrag.Result.Click) Plugin.LibListCollapsed.Value = true;
            return lw;
        }

        /// <summary>↑/↓ 切换上一个/下一个录像（列表收起时也能用）。</summary>
        private static void HandleKeys()
        {
            var e = Event.current;
            if (e.type != EventType.KeyDown || _list.Count == 0) return;
            if (GUIUtility.keyboardControl != 0) return;     // 正在搜索框里打字
            int d = e.keyCode == KeyCode.UpArrow ? -1 : e.keyCode == KeyCode.DownArrow ? 1 : 0;
            if (d == 0) return;
            Move(d);
            e.Use();
        }

        /// <summary>选中上一个（-1）/下一个（+1）录像，并让列表滚到它。</summary>
        private static void Move(int d)
        {
            if (_list.Count == 0) return;
            int idx = _list.FindIndex(x => x.Name == _selected);
            idx = Mathf.Clamp(idx + d, 0, _list.Count - 1);
            _selected = _list[idx].Name;
            // 让列表滚到选中项
            float top = idx * RowH * U, view = _listViewH * U;
            if (top < _scroll.y) _scroll.y = top;
            else if (top + RowH * U > _scroll.y + view) _scroll.y = top + RowH * U - view;
        }

        /// <summary>展开的段位选项栏。</summary>
        private static float DrawRankBar(float W, float y)
        {
            Art.Fill(R(10, y, W - 20, 36), new Color(1, 1, 1, 0.06f));
            float x = 18, by = y + 4;
            Text(R(x, by, 70, 28), "最低段位");
            x += 72;
            if (GUI.Toggle(R(x, by, 52, 28), _minRank < 0, "不限", GUI.skin.button) && _minRank >= 0) _minRank = -1;
            x += 56;
            for (int k = 0; k < Filters.RankCount; k++)
            {
                bool on = _minRank == k;
                if (GUI.Toggle(R(x, by, 54, 28), on, on ? Filters.RankName(k) + "+" : Filters.RankName(k), GUI.skin.button) && !on) _minRank = k;
                x += 58;
            }
            x += 16;
            if (GUI.Toggle(R(x, by, 84, 28), _rankBoth, "双方都是", GUI.skin.button) && !_rankBoth) _rankBoth = true;
            x += 88;
            if (GUI.Toggle(R(x, by, 84, 28), !_rankBoth, "任一方是", GUI.skin.button) && _rankBoth) _rankBoth = false;
            x += 100;
            return y + 42;
        }

        // ------------------------------------------------------------------ 列表

        private static void DrawList(float x, float y, float w, float h)
        {
            Art.Fill(R(x, y, w, h), new Color(0, 0, 0, 0.35f));
            _listViewH = h;
            var view = R(x, y, w, h);
            float contentH = Math.Max(h, _list.Count * RowH);
            var content = new Rect(0, 0, (w - 18) * U, contentH * U);
            ListScrollbar(x, y, w, h, contentH);
            // 不用 IMGUI 自带的滚动条（太窄，稍微偏一点就按到列表行上），自己画一个判定区更宽的
            _scroll = GUI.BeginScrollView(view, _scroll, content, false, false, GUIStyle.none, GUIStyle.none);
            int first = Mathf.Max(0, (int)(_scroll.y / U / RowH) - 1);
            int last = Mathf.Min(_list.Count, first + (int)(h / RowH) + 3);
            for (int i = first; i < last; i++) DrawRow(_list[i], i * RowH, w - 18, i);
            if (_list.Count == 0)
                Text(R(12, 12, w - 40, 28), ReplayIndex.Scanning ? "正在读取录像…" : "没有符合条件的录像");
            GUI.EndScrollView();
            DrawListScrollbar(x, y, w, h, contentH);
        }

        private const float SbW = 18f, SbHit = 34f;   // 滚动条显示宽度 / 判定宽度（向列表里多伸出一截）

        private static Rect ThumbRect(float x, float y, float w, float h, float contentH, out float track, out float maxScroll)
        {
            float thumbH = Mathf.Max(40f, h * h / contentH);
            track = h - thumbH;
            maxScroll = (contentH - h) * U;
            float frac = maxScroll > 0 ? Mathf.Clamp01(_scroll.y / maxScroll) : 0f;
            return R(x + w - SbW + 4, y + track * frac, SbW - 8, thumbH);
        }

        /// <summary>滚动条的输入：要在列表行之前处理，按在判定区里就不会点到行上。</summary>
        private static void ListScrollbar(float x, float y, float w, float h, float contentH)
        {
            var e = Event.current;
            if (contentH <= h) { _sbDrag = false; return; }
            var thumb = ThumbRect(x, y, w, h, contentH, out float track, out float maxScroll);
            var hit = R(x + w - SbHit, y, SbHit, h);
            if (e.type == EventType.MouseDown && e.button == 0 && hit.Contains(e.mousePosition))
            {
                _sbDrag = true;
                _sbOffset = e.mousePosition.y >= thumb.y && e.mousePosition.y <= thumb.yMax ? e.mousePosition.y - thumb.y : thumb.height / 2;
            }
            if (!_sbDrag) return;
            if (e.type == EventType.MouseUp || (e.type == EventType.Repaint && !Input.GetMouseButton(0))) { _sbDrag = false; if (e.type == EventType.MouseUp) e.Use(); return; }
            if (track > 0) _scroll.y = Mathf.Clamp01((e.mousePosition.y - _sbOffset - y * U) / (track * U)) * maxScroll;
            if (e.type == EventType.MouseDown || e.type == EventType.MouseDrag) e.Use();
        }

        private static void DrawListScrollbar(float x, float y, float w, float h, float contentH)
        {
            if (contentH <= h) return;
            var thumb = ThumbRect(x, y, w, h, contentH, out _, out _);
            bool hover = R(x + w - SbHit, y, SbHit, h).Contains(Event.current.mousePosition);
            Art.Fill(R(x + w - SbW + 6, y, SbW - 12, h), new Color(1, 1, 1, 0.05f));
            Art.Fill(thumb, new Color(1, 1, 1, _sbDrag ? 0.55f : hover ? 0.42f : 0.28f));
        }

        private static void DrawRow(ReplayIndex.Entry e, float y, float w, int i)
        {
            bool selected = e.Name == _selected;
            var row = R(0, y, w, RowH - 4);
            if (selected) Art.Fill(row, new Color(0.95f, 0.75f, 0.25f, 0.18f));
            else if (i % 2 == 0) Art.Fill(row, Dim);
            if (selected) Art.Frame(row, new Color(1f, 0.8f, 0.3f, 0.8f), Mathf.Max(1, 2 * U));

            var meta = ReplayIndex.GetMeta(e.Name);
            bool fav = meta?.Fav ?? false;
            if (GUI.Button(R(4, y + 4, 28, 24), fav ? "<color=#ffd24a>★</color>" : "☆", T(18, TextAnchor.MiddleCenter))) ReplayIndex.SetFav(e.Name, !fav);

            string date = e.Time > 0 ? DateTimeOffset.FromUnixTimeSeconds(e.Time).LocalDateTime.ToString("MM-dd HH:mm") : e.Name;
            string res = e.Bad ? "<color=#ff8080>读取失败</color>" : !e.Ended ? "<color=#909090>未完</color>" : e.Winner == 0 ? "平局" : "";
            string note = meta?.Note;
            Text(R(34, y + 4, w - 40, 24),
                $"<color=#d8d8d8>{date}</color>  <color=#909090>{Esc(Filters.OptionsLoaded ? Filters.Label(Filters.CardPool, e.CardPool) : "")}</color>  {res}" +
                (string.IsNullOrEmpty(note) ? "" : $"  <color=#9cc8ff>{Esc(Trunc(note, 14))}</color>"), 14);

            // 第二行：[3 头像] 名字  VS  名字 [3 头像]
            // 获胜方放左边
            int lp = LeftPlayer(e), rp = 3 - lp;
            float hy = y + 30, hw = 40, hh = 45;
            DrawLineup(e, lp, 6, hy, hw, hh, false);
            DrawLineup(e, rp, w - 6 - 3 * (hw + 2), hy, hw, hh, false);
            float nx = 6 + 3 * (hw + 2) + 4, nw = (w - 2 * nx - 24) / 2;
            Text(R(nx, hy, nw, hh), NameTag(e, lp, nw, true), 14);
            Text(R(nx + nw, hy, 24, hh), "<color=#808080>VS</color>", 12, TextAnchor.MiddleCenter);
            Text(R(nx + nw + 24, hy, nw, hh), NameTag(e, rp, nw, false), 14, TextAnchor.MiddleRight);

            if (GUI.Button(row, GUIContent.none, GUIStyle.none))
            {
                if (_selected != e.Name) { _selected = e.Name; _editing = null; }
            }
        }

        /// <summary>显示在左边（上面）的玩家：获胜方；平局/未完时为玩家 1。</summary>
        private static int LeftPlayer(ReplayIndex.Entry e) => e.Winner == 2 ? 2 : 1;

        private static string NameTag(ReplayIndex.Entry e, int pid, float width, bool left)
        {
            bool win = e.Winner == pid;
            // 按实际显示宽度截断（韩文/日文比英文宽，按字数截会压到 VS 上）
            float avail = (width - (win ? 22 : 0) - 4) * U;
            var st = T(14, TextAnchor.MiddleLeft, true);
            string name = e.PlayerName(pid) ?? "?";
            string shown = name;
            if (st.CalcSize(new GUIContent(shown)).x > avail)
            {
                int n = name.Length;
                while (n > 1 && st.CalcSize(new GUIContent(name.Substring(0, n) + "…")).x > avail) n--;
                shown = name.Substring(0, n) + "…";
            }
            string t = "<b>" + Esc(shown) + "</b>";
            return win ? (left ? t + " <color=#ffd24a>胜</color>" : "<color=#ffd24a>胜</color> " + t) : t;
        }

        /// <summary>画一方的 3 选（被禁的变暗并打红叉）。</summary>
        private static void DrawLineup(ReplayIndex.Entry e, int pid, float x, float y, float hw, float hh, bool big)
        {
            var picked = e.Picked(pid);
            var played = e.Played(pid);
            var show = picked.Length > 0 ? picked : played;
            for (int k = 0; k < show.Length && k < 3; k++)
            {
                int id = show[k];
                bool banned = picked.Length > 0 && played.Length > 0 && !played.Contains(id);
                var r = R(x + k * (hw + 2), y, hw, hh);
                var old = GUI.color;
                if (banned) GUI.color = new Color(0.45f, 0.45f, 0.45f, 0.9f);
                Art.Draw(r, Art.Avatar(id));
                GUI.color = old;
                if (banned)
                {
                    float m = r.width * 0.2f, t = Mathf.Max(2, (big ? 5 : 3) * U);
                    var red = new Color(0.9f, 0.12f, 0.12f, 0.95f);
                    Art.Line(new Vector2(r.x + m, r.y + m), new Vector2(r.xMax - m, r.yMax - m), red, t);
                    Art.Line(new Vector2(r.xMax - m, r.y + m), new Vector2(r.x + m, r.yMax - m), red, t);
                }
                if (big) Text(R(x + k * (hw + 2) - 4, y + hh, hw + 8, 18), banned ? $"<color=#ff7070>{Charas.Name(id)}</color>" : Charas.Name(id), 13, TextAnchor.UpperCenter);
            }
        }

        // ------------------------------------------------------------------ 详情

        private static void DrawDetail(ReplayIndex.Entry e, float x, float y, float w, float h)
        {
            Art.Fill(R(x, y, w, h), new Color(0, 0, 0, 0.35f));
            if (e == null) { Text(R(x + 16, y + 16, w - 32, 28), "← 选择一个录像"); return; }

            // 第一行：时间 · 规则 · 卡池 · 收藏
            string time = e.Time > 0 ? DateTimeOffset.FromUnixTimeSeconds(e.Time).LocalDateTime.ToString("yyyy-MM-dd HH:mm") : "?";
            string rule = Filters.OptionsLoaded ? Filters.Label(Filters.Rule, e.Rule) : e.Rule.ToString();
            string pool = Filters.OptionsLoaded ? Filters.Label(Filters.CardPool, e.CardPool) : e.CardPool.ToString();
            string res = !e.Ended ? "  <color=#909090>（未完）</color>" : e.Winner == 0 ? "  平局" : "";
            Text(R(x + 14, y + 8, w - 224, 30), $"<b>{time}</b>　<color=#a0a0a0>规则</color> {Esc(rule)}　<color=#a0a0a0>卡池</color> {Esc(pool)}{res}", 17);
            var meta = ReplayIndex.GetMeta(e.Name);
            bool fav = meta?.Fav ?? false;
            if (GUI.Button(R(x + w - 116, y + 8, 104, 28), fav ? "★ 已收藏" : "☆ 收藏")) ReplayIndex.SetFav(e.Name, !fav);
            if (GUI.Button(R(x + w - 200, y + 8, 76, 28), "删除")) _confirmDelete = e.Name;

            // 第二行：备注
            float ny = y + 42;
            if (_editing == e.Name)
            {
                _editText = GUI.TextField(R(x + 14, ny, w - 160, 28), _editText ?? "");
                if (GUI.Button(R(x + w - 140, ny, 60, 28), "保存") ||
                    (Event.current.type == EventType.KeyDown && (Event.current.keyCode == KeyCode.Return || Event.current.keyCode == KeyCode.KeypadEnter)))
                { ReplayIndex.SetNote(e.Name, _editText); _editing = null; _builtKey = ""; }
                if (GUI.Button(R(x + w - 74, ny, 60, 28), "取消")) _editing = null;
            }
            else
            {
                if (GUI.Button(R(x + 14, ny, 60, 28), "备注")) { _editing = e.Name; _editText = meta?.Note ?? ""; }
                string note = meta?.Note;
                Text(R(x + 82, ny, w - 96, 28), string.IsNullOrEmpty(note) ? "<color=#707070>（无备注）</color>" : "<color=#9cc8ff>" + Esc(note) + "</color>", 15);
            }

            // 双方：阵容 + 牌组
            var deck = Decks.Get(e);
            float top = ny + 36, bh = (y + h - top) / 2;
            int first = LeftPlayer(e);         // 获胜方在上
            DrawPlayer(e, deck, first, x, top, w, bh);
            Art.Fill(R(x + 14, top + bh - 1, w - 28, 1), new Color(1, 1, 1, 0.15f));
            DrawPlayer(e, deck, 3 - first, x, top + bh, w, bh);
        }

        private static void DrawPlayer(ReplayIndex.Entry e, Decks.Deck deck, int pid, float x, float y, float w, float h)
        {
            const float hw = 54, hh = 61;
            float ix = x + 14, iy = y + 8;
            // 阵容
            DrawLineup(e, pid, ix, iy, hw, hh, true);
            float tx = ix + 3 * (hw + 2) + 14;
            string win = e.Winner == pid ? "  <color=#ffd24a>胜</color>" : "";
            int rank = ReplayIndex.Rank(e.Name, pid);
            string rk = rank >= 0 ? $"  <color=#d0a8ff>{Filters.RankName(rank)}</color>" : "";
            Text(R(tx, iy + 2, w - (tx - x) - 240, 30), $"<b>{Esc(e.PlayerName(pid))}</b>{rk}{win}", 20);
            Text(R(tx, iy + 34, w - (tx - x) - 240, 24),
                $"<color=#a0a0a0>出场：</color>{Charas.Names(e.Played(pid))}", 14);
            if (GUI.Button(R(x + w - 226, iy + 14, 212, 36), $"▶ 以 {Trunc(e.PlayerName(pid), 8)} 视角播放")) Open(e, pid);

            // 牌组：7 通常 + 3 王牌
            float cy = iy + hh + 42, avail = y + h - cy - 26;
            if (deck == null) return;
            var normals = deck.Normal(pid);
            var specials = deck.Special(pid);
            if (normals.Length + specials.Length == 0)
            {
                Text(R(ix, cy, w - 28, 28), $"<color=#909090>（读不到牌组{(deck.Error != null ? "：" + Esc(deck.Error) : "")}）</color>");
                return;
            }
            const float gap = 6, groupGap = 22, aspect = 0.716f;
            float cwByW = (w - 28 - groupGap - gap * 8) / 10f;
            float cw = Mathf.Min(cwByW, avail / 1f * aspect);
            float ch = cw / aspect;
            float cx = ix;
            Text(R(cx, cy - 20, 200, 18), "<color=#a0a0a0>通常牌</color>", 13);
            for (int k = 0; k < normals.Length; k++) { DrawCard(normals[k], e.Season, cx, cy, cw, ch); cx += cw + gap; }
            cx += groupGap - gap;
            Text(R(cx, cy - 20, 200, 18), "<color=#e0b860>王牌</color>", 13);
            for (int k = 0; k < specials.Length; k++) { DrawCard(specials[k], e.Season, cx, cy, cw, ch); cx += cw + gap; }
        }

        private static readonly Color ChangedBg = new(0.55f, 0.12f, 0.08f, 0.92f);

        private static void DrawCard(string num, int season, float x, float y, float w, float h)
        {
            var r = R(x, y, w, h);
            var sp = Art.Card(num);
            var face = CardRenderer.Get(num);       // 游戏卡面（带文字），渲染好之前先显示卡图
            if (face != null) GUI.DrawTexture(r, face, ScaleMode.ScaleToFit, true);
            else if (CardRenderer.OnDiskCached(num)) Art.Fill(r, new Color(1, 1, 1, 0.06f));   // 硬盘缓存一两帧就读出来：先空着，不闪一下纯插画
            else if (sp != null) Art.Draw(r, sp);
            else { Art.Fill(r, new Color(1, 1, 1, 0.08f)); Text(R(x + 2, y + 2, w - 4, h - 4), num, 10, TextAnchor.MiddleCenter); }
            // 之后的赛季改订过的卡：卡面顶部标一条“S2-1已改动”
            string changed = CardVersions.ChangedTag(num, season);
            if (changed != null)
            {
                Art.Fill(R(x, y + 2, w, 20), ChangedBg);
                Text(R(x, y + 2, w, 20), $"<b>{changed}</b>", 12, TextAnchor.MiddleCenter);
            }
            Text(R(x - 4, y + h + 2, w + 8, 20), Art.CardName(num), 12, TextAnchor.UpperCenter);
            if (r.Contains(Event.current.mousePosition)) { _hoverCard = num; _hoverSeason = season; Art.Frame(r, Gold, Mathf.Max(1, 2 * U)); }
        }

        private static int _hoverSeason = -1;
        private static GUIStyle _wrap;
        /// <summary>鼠标旁边显示一张卡的大图和效果文字。</summary>
        public static void CardZoom(string num, int season = -1)
        {
            _hoverSeason = season;
            DrawCardZoom(num, Ui.LW, Ui.LH);
        }

        private static void DrawCardZoom(string num, float W, float H)
        {
            var sp = Art.Card(num);
            var info = Art.Info(num);
            float ch = Mathf.Min(500, H - 140), cw = ch * 0.716f, tw = 340, pad = 12;
            float bw = cw + tw + pad * 3, bh = ch + pad * 2;
            var mp = Event.current.mousePosition / U;
            float x = mp.x + 30 + bw < W ? mp.x + 30 : Mathf.Max(10, mp.x - 30 - bw);
            float y = Mathf.Clamp(mp.y - bh / 2, 10, H - bh - 10);
            Art.Fill(R(x, y, bw, bh), new Color(0.04f, 0.04f, 0.05f, 0.96f));
            Art.Frame(R(x, y, bw, bh), new Color(0.85f, 0.68f, 0.35f, 0.8f), Mathf.Max(1, 2 * U));
            var face = CardRenderer.Get(num);
            if (face != null) GUI.DrawTexture(R(x + pad, y + pad, cw, ch), face, ScaleMode.ScaleToFit, true);
            else if (sp != null) Art.Draw(R(x + pad, y + pad, cw, ch), sp);
            float tx = x + cw + pad * 2, ty = y + pad;
            Text(R(tx, ty, tw, 30), "<b>" + Esc(Art.CardName(num)) + "</b>", 22);
            ty += 34;
            string changedIn = CardVersions.ChangedIn(num, _hoverSeason);
            if (changedIn != null)
            {
                Text(R(tx, ty, tw, 22), $"<color=#ff8a6a>{changedIn} 已改动，这里是改动前的版本</color>", 15);
                ty += 26;
            }
            if (info.Kind.Length > 0) { Text(R(tx, ty, tw, 22), $"<color=#e0b860>{info.Kind}</color>", 15); ty += 26; }
            if (info.Stats.Length > 0)
            {
                foreach (var line in info.Stats.Split('\n')) { Text(R(tx, ty, tw, 22), $"<color=#9cc8ff>{Esc(line)}</color>", 15); ty += 24; }
            }
            ty += 6;
            Art.Fill(R(tx, ty, tw, 1), new Color(1, 1, 1, 0.2f));
            ty += 8;
            _wrap ??= new GUIStyle { richText = true, wordWrap = true, alignment = TextAnchor.UpperLeft };
            _wrap.font = GUI.skin.font;
            _wrap.fontSize = Fs(16);
            _wrap.normal.textColor = new Color(0.92f, 0.92f, 0.92f);
            string body = info.Text.Length > 0 ? info.Text :   // 已在 Art.CleanText 里转义
                "<color=#808080>（无效果文字）</color>";
            GUI.Label(R(tx, ty, tw, y + bh - pad - ty), body, _wrap);
        }

        private static void DrawConfirmDelete(float W, float H)
        {
            var e = _list.FirstOrDefault(x => x.Name == _confirmDelete);
            if (e == null) { _confirmDelete = null; return; }
            Art.Fill(new Rect(0, 0, Screen.width, Screen.height), new Color(0, 0, 0, 0.55f));
            float bw = 620, bh = 200, x = (W - bw) / 2, y = (H - bh) / 2;
            Art.Fill(R(x, y, bw, bh), new Color(0.09f, 0.09f, 0.11f, 0.98f));
            Art.Frame(R(x, y, bw, bh), new Color(0.9f, 0.35f, 0.3f, 0.9f), Mathf.Max(1, 2 * U));
            Text(R(x + 24, y + 16, bw - 48, 30), "<b>删除这个录像？</b>", 20);
            string time = e.Time > 0 ? DateTimeOffset.FromUnixTimeSeconds(e.Time).LocalDateTime.ToString("yyyy-MM-dd HH:mm") : e.Name;
            int lp = LeftPlayer(e);
            Text(R(x + 24, y + 54, bw - 48, 26), $"{time}　<b>{Esc(e.PlayerName(lp))}</b> vs <b>{Esc(e.PlayerName(3 - lp))}</b>", 16);
            Text(R(x + 24, y + 84, bw - 48, 26), $"<color=#a0a0a0>文件 {Esc(e.Name)}.reply 会被移到回收站，需要时可以从回收站恢复。</color>", 14);
            if (GUI.Button(R(x + bw - 232, y + bh - 52, 100, 34), "删除"))
            {
                string err = ReplayIndex.Delete(e.Name);
                Message = err == null ? "" : "删除失败：" + err;
                if (err == null)
                {
                    int idx = _list.FindIndex(x2 => x2.Name == e.Name);
                    _list.RemoveAt(idx);
                    _selected = _list.Count > 0 ? _list[Mathf.Clamp(idx, 0, _list.Count - 1)].Name : null;
                }
                _confirmDelete = null;
            }
            if (GUI.Button(R(x + bw - 124, y + bh - 52, 100, 34), "取消")) _confirmDelete = null;
        }

        private static void Open(ReplayIndex.Entry e, int viewAs)
        {
            Message = ReplayControl.Open(e.Name, Plugin.ShowBothHands.Value, viewAs) ?? "";
            if (Message.Length == 0) Panel.Visible = false;
        }

        // ------------------------------------------------------------------ 过滤

        private static void Rebuild()
        {
            string key = $"{_favOnly}|{_includeBanned}|{_search}|{string.Join(",", SelMegami)}|{string.Join(",", SelSeason)}|{string.Join(",", SelPool)}|{_minRank}|{_rankBoth}|{_megaCombo}";
            if (_builtVersion == ReplayIndex.Version && key == _builtKey) return;
            _builtVersion = ReplayIndex.Version; _builtKey = key;

            var all = ReplayIndex.Snapshot();
            _megamiPresent = all.SelectMany(e => e.Played1.Concat(e.Played2).Concat(e.Picked1).Concat(e.Picked2))
                                .Where(id => id > 0).Distinct().OrderBy(Charas.Base).ThenBy(id => id).ToList();
            string s = (_search ?? "").Trim();
            _list = all.Where(e =>
                {
                    if (_favOnly && !(ReplayIndex.GetMeta(e.Name)?.Fav ?? false)) return false;
                    if (SelSeason.Count > 0 && !SelSeason.Contains(e.Season)) return false;
                    if (SelPool.Count > 0 && !SelPool.Contains(e.CardPool)) return false;
                    if (_minRank >= 0)
                    {
                        int r1 = ReplayIndex.Rank(e.Name, 1), r2 = ReplayIndex.Rank(e.Name, 2);
                        if (_rankBoth ? r1 < _minRank || r2 < _minRank : Math.Max(r1, r2) < _minRank) return false;
                    }
                    if (SelMegami.Count > 0)
                    {
                        if (_megaCombo)
                        {
                            // 组合：选中的女神都在同一方。选 3 位时按 3 选阵容（含被禁）比，否则按出场（勾了“含被禁”也按 3 选）
                            bool team = _includeBanned || SelMegami.Count >= 3;
                            bool ok = false;
                            for (int pid = 1; pid <= 2 && !ok; pid++)
                            {
                                var set = e.Played(pid).ToHashSet();
                                if (team) set.UnionWith(e.Picked(pid));
                                ok = SelMegami.All(set.Contains);
                            }
                            if (!ok) return false;
                        }
                        else
                        {
                            // 单选：任一方出现任一位即可（按具体形态：電子 = 忍 A2 与忍分开）
                            var have = e.Played1.Concat(e.Played2);
                            if (_includeBanned) have = have.Concat(e.Picked1).Concat(e.Picked2);
                            var set = have.ToHashSet();
                            if (!SelMegami.Any(set.Contains)) return false;
                        }
                    }
                    if (s.Length > 0)
                    {
                        string note = ReplayIndex.GetMeta(e.Name)?.Note ?? "";
                        if (e.Name1.IndexOf(s, StringComparison.OrdinalIgnoreCase) < 0 &&
                            e.Name2.IndexOf(s, StringComparison.OrdinalIgnoreCase) < 0 &&
                            note.IndexOf(s, StringComparison.OrdinalIgnoreCase) < 0) return false;
                    }
                    return true;
                })
                .OrderByDescending(e => e.Time > 0 ? e.Time : 0).ThenByDescending(e => e.Name).ToList();
        }

        private static string Trunc(string s, int n) => string.IsNullOrEmpty(s) ? "?" : s.Length <= n ? s : s.Substring(0, n) + "…";
        private static string Esc(string s) => (s ?? "").Replace("<", "‹").Replace(">", "›");
    }
}
