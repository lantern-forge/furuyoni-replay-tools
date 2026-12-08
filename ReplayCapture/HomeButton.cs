using System;
using UnityEngine;

namespace FuruyoniReplayCapture
{
    /// <summary>
    /// 主菜单左下角（“尊者”按钮正上方）的常驻“录像库”按钮，点了直接打开全屏录像库，不用按 F9。
    /// 位置跟着游戏的“尊者”按钮算，所以分辨率变化也能对齐；那个按钮不在时（进了别的页面/对局）就不显示。
    /// </summary>
    internal static class HomeButton
    {
        private static RectTransform _anchor;
        private static float _nextFind;
        public static Rect Rect;          // 屏幕 GUI 坐标
        public static bool Visible;

        public static void Update()
        {
            Visible = false;
            // 对战画面（自己打、看录像、观战）载入时不显示：直接进房观战时主菜单底栏不会淡出，只看底栏会误显示
            if (Panel.Visible || ReplayControl.Active || Patrol.InBattle()) return;
            try
            {
                if ((_anchor == null || _anchor.WasCollected) && Time.realtimeSinceStartup >= _nextFind)
                {
                    _nextFind = Time.realtimeSinceStartup + 1f;
                    var go = GameObject.Find("LocalCanvas/BottomMenu/Profile");
                    _anchor = go != null ? go.GetComponent<RectTransform>() : null;
                }
                if (_anchor == null || !_anchor.gameObject.activeInHierarchy) return;
                // 进入子页面时底部菜单是淡出（CanvasGroup 透明）而不是隐藏
                foreach (var g in _anchor.GetComponentsInParent<CanvasGroup>())
                    if (g.alpha < 0.5f) return;
                var img = _anchor.GetComponent<UnityEngine.UI.Image>();
                if (img != null && img.color.a < 0.5f) return;

                var canvas = _anchor.GetComponentInParent<Canvas>();
                Camera cam = null;
                if (canvas != null && canvas.rootCanvas.renderMode != RenderMode.ScreenSpaceOverlay) cam = canvas.rootCanvas.worldCamera;
                var corners = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<Vector3>(4);
                _anchor.GetWorldCorners(corners);
                Vector2 a = RectTransformUtility.WorldToScreenPoint(cam, corners[0]);   // 左下
                Vector2 b = RectTransformUtility.WorldToScreenPoint(cam, corners[2]);   // 右上
                float w = Mathf.Abs(b.x - a.x), h = Mathf.Abs(b.y - a.y);
                if (w < 4 || h < 4 || a.x > Screen.width || b.x < 0) return;
                // 和游戏底部按钮同样大小：上面图标，下面文字
                float bw = w, bh = h;
                float cx = (a.x + b.x) / 2, topGui = Screen.height - Mathf.Max(a.y, b.y);
                Rect = new Rect(cx - bw / 2, topGui - bh - h * 0.08f, bw, bh);
                Visible = true;
            }
            catch (Exception e) { _anchor = null; Plugin.L.LogWarning($"HomeButton: {e.Message}"); }
        }

        private static GUIStyle _style;
        private static Texture2D _label;
        private static bool _labelTried;
        private const int IconChara = 110;     // 絡繰 A1（機器）

        /// <summary>“录像库”毛笔字（华文行楷，黑字白边，仿游戏按钮文字），打包在 DLL 里。</summary>
        private static Texture2D Label()
        {
            if (_label != null && !_label.WasCollected) return _label;
            if (_labelTried) return null;
            _labelTried = true;
            try
            {
                using var st = typeof(HomeButton).Assembly.GetManifestResourceStream("home_label.png");
                if (st == null) return null;
                var ms = new System.IO.MemoryStream();
                st.CopyTo(ms);
                var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false) { name = "FRC_HomeLabel" };
                if (!ImageConversion.LoadImage(tex, ms.ToArray())) return null;
                tex.filterMode = FilterMode.Bilinear;
                tex.wrapMode = TextureWrapMode.Clamp;
                tex.hideFlags = HideFlags.DontUnloadUnusedAsset;
                _label = tex;
            }
            catch (Exception e) { Plugin.L.LogWarning($"HomeButton label: {e.Message}"); }
            return _label;
        }

        public static void Draw()
        {
            if (!Visible || Panel.Visible) return;
            var r = Rect;
            bool hover = r.Contains(Event.current.mousePosition);
            float grow = hover ? 1.06f : 1f;
            // 布局仿游戏按钮：图标占上面大部分，文字压在图标下沿
            float iconH = r.height * 0.74f * grow, iconW = iconH * 0.88f;
            var ir = new Rect(r.center.x - iconW / 2, r.y + r.height * 0.02f - (iconH - r.height * 0.74f) / 2, iconW, iconH);
            var old = GUI.color;
            if (!hover) GUI.color = new Color(0.94f, 0.94f, 0.94f, 1f);
            var av = Art.Avatar(IconChara) ?? Art.Avatar(10);
            if (av != null) Art.Draw(ir, av);
            GUI.color = old;

            float labelH = r.height * 0.31f * grow;
            float labelTop = r.y + r.height * 0.67f - (labelH - r.height * 0.31f) / 2;
            var lab = Label();
            if (lab != null)
            {
                float lw = labelH * lab.width / lab.height;
                GUI.DrawTexture(new Rect(r.center.x - lw / 2, labelTop, lw, labelH), lab, ScaleMode.StretchToFill, true);
            }
            else
            {
                _style ??= new GUIStyle { alignment = TextAnchor.MiddleCenter, richText = false, clipping = TextClipping.Overflow };
                _style.font = GUI.skin.font;
                _style.fontSize = Mathf.RoundToInt(labelH * 0.72f);
                _style.fontStyle = FontStyle.Bold;
                Ui.Outlined(new Rect(r.x - r.width * 0.3f, labelTop, r.width * 1.6f, labelH), "录像库", _style,
                            new Color(0.08f, 0.06f, 0.06f), Color.white, Mathf.Max(1.5f, labelH * 0.07f));
            }
            if (GUI.Button(r, GUIContent.none, GUIStyle.none))
            {
                Panel.Tab = 1;
                Panel.Visible = true;
            }
        }
    }
}
