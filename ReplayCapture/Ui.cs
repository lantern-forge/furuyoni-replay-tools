using UnityEngine;

namespace FuruyoniReplayCapture
{
    /// <summary>
    /// IMGUI 缩放工具：界面按 1600×900 的逻辑尺寸写，再按屏幕大小等比放大；
    /// 字号也一起放大（而不是用 GUI.matrix 拉伸），文字才清晰。
    /// </summary>
    internal static class Ui
    {
        public static float U = 1f;
        public static float LW => Screen.width / U;     // 逻辑宽
        public static float LH => Screen.height / U;    // 逻辑高

        public static void Begin(float extra = 1f) =>
            U = Mathf.Max(0.6f, Mathf.Min(Screen.height / 900f, Screen.width / 1600f)) * extra;

        public static Rect R(float x, float y, float w, float h) => new(x * U, y * U, w * U, h * U);
        public static Rect ToLogical(Rect px) => new(px.x / U, px.y / U, px.width / U, px.height / U);
        public static int Fs(float s) => Mathf.Max(8, Mathf.RoundToInt(s * U));

        private static int _l, _b, _t, _f, _depth;
        public static void PushFonts(float size = 15)
        {
            if (_depth++ > 0) return;
            var sk = GUI.skin;
            _l = sk.label.fontSize; _b = sk.button.fontSize; _t = sk.toggle.fontSize; _f = sk.textField.fontSize;
            sk.label.fontSize = sk.button.fontSize = sk.toggle.fontSize = sk.textField.fontSize = Fs(size);
        }
        public static void PopFonts()
        {
            if (--_depth > 0) return;
            _depth = 0;
            var sk = GUI.skin;
            sk.label.fontSize = _l; sk.button.fontSize = _b; sk.toggle.fontSize = _t; sk.textField.fontSize = _f;
        }

        private static GUIStyle _txt;
        public static GUIStyle T(float size, TextAnchor anchor = TextAnchor.MiddleLeft, bool bold = false, bool wrap = false)
        {
            _txt ??= new GUIStyle { richText = true, clipping = TextClipping.Clip };
            _txt.font = GUI.skin.font;
            _txt.fontSize = Fs(size);
            _txt.alignment = anchor;
            _txt.wordWrap = wrap;
            _txt.fontStyle = bold ? FontStyle.Bold : FontStyle.Normal;
            _txt.normal.textColor = Color.white;
            return _txt;
        }

        public static void Text(Rect px, string s, float size = 15, TextAnchor anchor = TextAnchor.MiddleLeft, bool bold = false) =>
            GUI.Label(px, s, T(size, anchor, bold));

        /// <summary>带描边的文字（像游戏按钮下面的字）。</summary>
        public static void Outlined(Rect px, string s, GUIStyle st, Color fill, Color outline, float w)
        {
            var old = st.normal.textColor;
            st.normal.textColor = outline;
            for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                    if (dx != 0 || dy != 0) GUI.Label(new Rect(px.x + dx * w, px.y + dy * w, px.width, px.height), s, st);
            st.normal.textColor = fill;
            GUI.Label(px, s, st);
            st.normal.textColor = old;
        }
    }

    /// <summary>
    /// 按住拖动 / 点击 共用一个区域：按下后移动超过几像素或按住超过 HoldSeconds 就算拖动；
    /// 松开时没拖动（且还在区域里）才算点击，避免想拖的时候误触发点击。
    /// </summary>
    internal sealed class PressDrag
    {
        public enum Result { None, Click, DragEnd }
        public const float HoldSeconds = 0.4f;
        public bool Down, Dragging;
        public Vector2 Start;        // 按下时的鼠标位置（像素）
        private float _time;

        public Result Handle(Rect hit)
        {
            var e = Event.current;
            var mp = e.mousePosition;
            if (e.type == EventType.MouseDown && e.button == 0 && hit.Contains(mp))
            {
                Down = true; Dragging = false; Start = mp; _time = Time.realtimeSinceStartup;
                e.Use();
                return Result.None;
            }
            if (!Down) return Result.None;
            if (!Dragging && ((mp - Start).magnitude > 5 * Ui.U || Time.realtimeSinceStartup - _time > HoldSeconds)) Dragging = true;
            if (e.type == EventType.MouseDrag) { e.Use(); return Result.None; }
            if (e.type == EventType.MouseUp || (e.type == EventType.Repaint && !Input.GetMouseButton(0)))
            {
                bool dragged = Dragging, click = !Dragging && hit.Contains(mp);
                Down = false; Dragging = false;
                if (e.type == EventType.MouseUp) e.Use();
                return dragged ? Result.DragEnd : click ? Result.Click : Result.None;
            }
            return Result.None;
        }
    }
}
