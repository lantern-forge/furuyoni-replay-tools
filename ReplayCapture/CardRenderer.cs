using System;
using System.Collections.Generic;
using System.Linq;
using Il2CppFuruyoniUI;
using Il2CppFuruyoniUI.BattleScene.Widgets;
using Il2CppNekonabe.Framework.Utils;
using UnityEngine;
using Object = UnityEngine.Object;

namespace FuruyoniReplayCapture
{
    /// <summary>
    /// 把游戏自己的卡牌控件（CardSelectableItem，和游戏“查看牌组”里一样，带牌名、数值、效果文字）
    /// 放在屏幕外，用一个专用相机渲染到 RenderTexture，再交给 IMGUI 画出来。
    /// 每帧最多处理一张：设置卡牌 → 等几帧让卡图/文字就绪 → 渲染 → 缓存。
    /// </summary>
    internal static class CardRenderer
    {
        private const int Layer = 30;
        private const int TexHeight = 720;
        private const int MaxCache = 90;

        private static GameObject _root;
        private static Camera _cam;
        private static RectTransform _canvasRt;
        private static CardSelectableItem _item;
        private static bool _failed;
        private static float _nextTemplateTry;

        private static readonly Dictionary<string, RenderTexture> Cache = new();
        private static readonly LinkedList<string> Lru = new();
        private static readonly List<string> Queue = new();
        private static readonly HashSet<string> Bad = new();
        private static string _current;
        private static int _wait;
        private static float _started;

        /// <summary>取渲染好的卡面；还没好就排队并返回 null。</summary>
        public static Texture Get(string num)
        {
            if (string.IsNullOrEmpty(num) || _failed || Bad.Contains(num)) return null;
            if (Cache.TryGetValue(num, out var rt))
            {
                if (rt != null && rt.IsCreated()) { Touch(num); return rt; }
                Cache.Remove(num);
            }
            if (num != _current && !Queue.Contains(num)) Queue.Add(num);
            return null;
        }

        private static void Touch(string num)
        {
            Lru.Remove(num);
            Lru.AddFirst(num);
        }

        public static void Frame()
        {
            if (_failed || (_current == null && Queue.Count == 0)) return;
            try
            {
                if (!EnsureStage()) return;
                if (_current == null)
                {
                    // 先渲染卡图已经加载好的（没加载的顺便触发加载）
                    int idx = Queue.FindIndex(n => Art.Card(n) != null);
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
            int th = TexHeight, tw = Mathf.Max(8, Mathf.RoundToInt(TexHeight * w / h));
            var tex = new RenderTexture(tw, th, 24, RenderTextureFormat.ARGB32) { name = "FRC_" + _current };
            tex.Create();
            _cam.transform.position = new Vector3(b.center.x, b.center.y, rt.position.z - 500);
            _cam.orthographicSize = h / 2f;
            _cam.aspect = w / h;
            _cam.targetTexture = tex;
            _cam.Render();
            _cam.targetTexture = null;

            Cache[_current] = tex;
            Touch(_current);
            while (Lru.Count > MaxCache)
            {
                var old = Lru.Last.Value;
                Lru.RemoveLast();
                if (Cache.TryGetValue(old, out var ot)) { Cache.Remove(old); if (ot != null) { ot.Release(); Object.Destroy(ot); } }
            }
            if (Plugin.ReplayDebug.Value)
                Plugin.L.LogInfo($"[cardrender] {_current} {tw}x{th} in {Time.realtimeSinceStartup - _started:F2}s");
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
