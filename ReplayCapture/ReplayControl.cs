using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2CppCysharp.Threading.Tasks;
using Il2CppFuruyoni.Core;
using Il2CppFuruyoniReplay;
using Il2CppFuruyoniUI;
using Il2CppFuruyoniUI.BattleScene.Widgets;
using Il2CppFuruyoniUI.MenuGroup;
using UnityEngine;
using Object = UnityEngine.Object;

namespace FuruyoniReplayCapture
{
    /// <summary>
    /// 回放控制：步进/步退、上/下一回合、进度条拖动、切换视角。
    ///
    /// 游戏的回放机制（反汇编 ReplayManager）：
    ///   Records = 记录列表；_playIndex = 最后处理到的位置；_autoPlay = 是否自动播放；_processing = 正在处理一条记录。
    ///   SetAutoPlay(true) 循环 { _playIndex++; await HandleRecord(); }，每条记录等动画播完；
    ///   GameState 记录处理完会直接接着处理下一条。快进按钮只是改 Time.timeScale。
    /// 这里的做法：
    ///   - 往前跳：在 HandleRecord 前拦截，到达目标位置就停（StopAt），中间用高倍速 + 不限帧率快速播放。
    ///   - 往回跳：没法倒放，只能重新载入同一个录像再快进到目标（按记录的 Index 定位，换视角也能对上）。
    ///   - 换视角：载入时把录像文件里的 LocalPlayerId 等换成另一方。
    /// </summary>
    internal static class ReplayControl
    {
        // ------------------------------------------------------------------ 当前录像
        public static string File;
        public static bool ShowHand;
        public static int ViewAs;          // 0 = 录像默认视角
        public static int CurrentLocal;    // 实际使用的视角玩家
        public static string Name1 = "", Name2 = "";
        private static int _nextViewAs;
        private static bool _inLoad, _swapped;
        private static ReplayFile _loadedFile;
        private static float _seekStart;

        // ------------------------------------------------------------------ 时间轴
        public class Mark { public int Pos, Player, Count, Reason; }
        public static readonly List<int> Steps = new();       // 每个“动作”开始的位置
        public static readonly List<int> TurnStarts = new();  // 每个回合开始的位置
        public static readonly List<int> TurnNos = new();
        public static readonly List<Mark> Damage = new();     // 命伤（不含再构成）
        public static int Count;
        private static int[] _recIndex = Array.Empty<int>();  // 位置 → 记录的 Index
        private static IntPtr _recordsPtr;

        // ------------------------------------------------------------------ 状态
        public static bool Active;
        private static float _activeSince;
        private static ReplayManager _rm;
        private static UIReplayButtons _buttons;
        public static int StopAt = -1;
        private static bool _wantPlay, _seeking, _stopHit;
        public static float Speed = 1f;
        private static int _savedFps = -1, _savedVsync = 1;
        private static float _savedVolume = 1f;
        private static float _nextCheck;
        public static string Status = "";

        // 重新载入（往回跳 / 换视角 / 从录像库打开）
        private static int _reloadStage;        // 0 无；1 等回到菜单；2 等回放画面就绪
        private static int _reloadTarget = -1;  // 目标记录 Index（-1 = 从头）
        private static float _reloadDeadline, _menuSince;

        public static int Pos { get { try { return _rm != null ? _rm._playIndex : -1; } catch { return -1; } } }
        public static bool Busy => _reloadStage != 0 || _seeking;
        public static bool IsPlaying { get { try { return _wantPlay || (_rm != null && _rm._autoPlay && !_seeking); } catch { return false; } } }

        // ================================================================== Harmony

        [HarmonyPrefix]
        [HarmonyPatch(typeof(ReplayManager), nameof(ReplayManager.LoadReplay))]
        private static void LoadReplay_Prefix(string filename, bool showHand)
        {
            File = filename; ShowHand = showHand; ViewAs = _nextViewAs; _nextViewAs = 0;
            _inLoad = true;
            _recordsPtr = IntPtr.Zero;
            Plugin.L.LogInfo($"LoadReplay {filename} showHand={showHand} viewAs={ViewAs}");
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(ReplayManager), nameof(ReplayManager.LoadReplay))]
        private static void LoadReplay_Postfix(ReplayManager __instance, bool showHand)
        {
            _inLoad = false;
            // 换到“非录制方”视角时，这一方自己的牌在录像里是加密的；游戏只在“公开手牌”时解密（会连对手一起公开）。
            // 这里只解密这一方自己的动作，让他的手牌正常显示，对手仍然隐藏。
            if (!_swapped || showHand || _loadedFile == null) return;
            try
            {
                if (__instance.Encryptor == null || _loadedFile.Version < 2) return;
                var recs = _loadedFile.Records;
                int n = 0;
                for (int i = 0; i < recs.Count; i++)
                {
                    var a = recs[i]?.Action;
                    if (a == null || a.PlayerId != CurrentLocal) continue;
                    __instance.UnMaskCardPayload(a);
                    n++;
                }
                Plugin.L.LogInfo($"Unmasked {n} actions of player {CurrentLocal}");
            }
            catch (Exception e) { Plugin.L.LogWarning($"Unmask: {e.Message}"); }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(ReplayManager), nameof(ReplayManager.ReadReplayFile))]
        private static void ReadReplayFile_Postfix(ReplayFile __result)
        {
            if (!_inLoad || __result == null) return;
            try
            {
                _loadedFile = __result;
                _swapped = ViewAs != 0 && __result.LocalPlayerId != ViewAs;
                if (_swapped) Swap(__result);
                CurrentLocal = __result.LocalPlayerId;
                var pm = __result.PlayersMeta;
                Name1 = pm != null && pm.ContainsKey(1) ? pm[1] : "P1";
                Name2 = pm != null && pm.ContainsKey(2) ? pm[2] : "P2";
            }
            catch (Exception e) { Plugin.L.LogWarning($"ReadReplayFile postfix: {e.Message}"); }
        }

        /// <summary>到达目标位置时拦下这次 HandleRecord，让回放停在目标“之前”。</summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(ReplayManager), nameof(ReplayManager.HandleRecord))]
        private static bool HandleRecord_Prefix(ReplayManager __instance, ref UniTask __result)
        {
            if (StopAt < 0) return true;
            int pi = __instance._playIndex;
            if (pi < StopAt) return true;
            if (Plugin.ReplayDebug.Value) Plugin.L.LogInfo($"[rc] stop hit pi={pi} stopAt={StopAt}");
            __instance._playIndex = StopAt - 1;
            __instance._autoPlay = false;
            __instance._processing = false;
            StopAt = -1;
            _stopHit = true;
            __result = new UniTask();
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(ReplayManager), nameof(ReplayManager.SetAutoPlay))]
        private static void SetAutoPlay_Prefix(ReplayManager __instance, bool status)
        {
            if (Plugin.ReplayDebug.Value) Plugin.L.LogInfo($"[rc] SetAutoPlay({status}) pi={__instance._playIndex} auto={__instance._autoPlay} proc={__instance._processing}");
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(ReplayManager), nameof(ReplayManager.StartReplay))]
        private static void StartReplay_Prefix()
        {
            if (Plugin.ReplayDebug.Value) Plugin.L.LogInfo("[rc] StartReplay");
        }

        private static void Swap(ReplayFile f)
        {
            int other = f.LocalPlayerId == 1 ? 2 : 1;
            f.LocalPlayerId = other;
            (f.CharaIds, f.OpponentCharaIds) = (f.OpponentCharaIds, f.CharaIds);
            if (!f.IsDraw) f.Result = !f.Result;
            var m = f.MatchSetting;
            if (m != null)
            {
                (m.PlayerSleeve, m.OpponentSleeve) = (m.OpponentSleeve, m.PlayerSleeve);
                (m.SelfLife, m.OpponentLife) = (m.OpponentLife, m.SelfLife);
                (m.SelfAura, m.OpponentAura) = (m.OpponentAura, m.SelfAura);
                (m.SelfFlare, m.OpponentFlare) = (m.OpponentFlare, m.SelfFlare);
            }
            Plugin.L.LogInfo($"Replay perspective switched to player {other}");
        }

        // ================================================================== 每帧

        private static string _lastState = "";
        private static void DebugState(string tag = "")
        {
            try
            {
                if (_rm == null) return;
                string st = $"pi={_rm._playIndex} auto={_rm._autoPlay} proc={_rm._processing} stop={StopAt} want={_wantPlay} seek={_seeking} reload={_reloadStage}";
                if (st != _lastState || tag.Length > 0) { _lastState = st; Plugin.L.LogInfo($"[rc] {tag} {st}"); }
            }
            catch { }
        }

        public static void Frame()
        {
            float now = Time.realtimeSinceStartup;
            if (Plugin.ReplayDebug.Value && Active) DebugState();
            if (now >= _nextCheck) { _nextCheck = now + 0.5f; Detect(now); }

            if (_reloadStage == 1) { ReloadWaitMenu(now); return; }
            if (!Active || _rm == null) { if (_reloadStage == 2 && now > _reloadDeadline) AbortReload("载入超时"); return; }

            try
            {
                RebuildIfNeeded();

                if (_reloadStage == 2)
                {
                    if (now - _activeSince < 0.5f || _rm._processing || Count == 0) return;
                    _reloadStage = 0;
                    if (_reloadTarget >= 0 && Plugin.ReplayDebug.Value) Plugin.L.LogInfo($"[rc] reload ready after {now - _seekStart:F1}s");
                    if (_reloadTarget >= 0)
                    {
                        int pos = PosOfIndex(_reloadTarget);
                        _reloadTarget = -1;
                        if (pos > Pos + 1) SeekTo(pos);
                        else EndSeek();
                    }
                    else EndSeek();
                    return;
                }

                if (_wantPlay && !_rm._processing && !_rm._autoPlay)
                {
                    _wantPlay = false;
                    if (_rm._playIndex < Count) _rm.SetAutoPlay(true);
                }
                if (_seeking && (_stopHit || (StopAt < 0 && !_wantPlay && !_rm._autoPlay && !_rm._processing)))
                {
                    _stopHit = false;
                    EndSeek();
                }

                if (!Panel.Visible && !Busy) Hotkeys();
            }
            catch (Exception e) { Plugin.L.LogWarning($"ReplayControl: {e.Message}"); }
        }

        private static void Detect(float now)
        {
            bool was = Active;
            try
            {
                _buttons = Object.FindObjectOfType<UIReplayButtons>();
                _rm = ReplayManager.Instance;
                Active = _buttons != null && _rm != null && _rm.Records != null && _rm.Records.Count > 0;
            }
            catch { Active = false; }
            if (Active && !was) { _activeSince = now; Plugin.L.LogInfo("Replay screen detected"); }
            if (!Active && was)
            {
                _recordsPtr = IntPtr.Zero; Count = 0;
                if (_seeking && _reloadStage == 0) EndSeek();
                StopAt = -1; _wantPlay = false;
            }
        }

        private static void Hotkeys()
        {
            if (Plugin.ReplayDebug.Value && (Input.GetKeyDown(KeyCode.RightArrow) || Input.GetKeyDown(KeyCode.LeftArrow))) Plugin.L.LogInfo("[rc] arrow key");
            if (Input.GetKeyDown(KeyCode.Space)) TogglePlay();
            else if (Input.GetKeyDown(KeyCode.RightArrow)) StepForward();
            else if (Input.GetKeyDown(KeyCode.LeftArrow)) StepBack();
            else if (Input.GetKeyDown(KeyCode.PageDown) || Input.GetKeyDown(KeyCode.DownArrow)) NextTurn();
            else if (Input.GetKeyDown(KeyCode.PageUp) || Input.GetKeyDown(KeyCode.UpArrow)) PrevTurn();
        }

        // ================================================================== 时间轴

        private static void RebuildIfNeeded()
        {
            var recs = _rm.Records;
            if (recs == null) return;
            if (recs.Pointer == _recordsPtr && recs.Count == Count) return;
            _recordsPtr = recs.Pointer;
            Steps.Clear(); TurnStarts.Clear(); TurnNos.Clear(); Damage.Clear();
            Count = recs.Count;
            _recIndex = new int[Count];

            var life = new Dictionary<int, int>();
            try
            {
                var zones = _rm.InitData?.TokenZones;
                if (zones != null)
                    for (int i = 0; i < zones.Count; i++) { var z = zones[i]; if (z != null && z.Type == 513) life[z.ID] = z.PlayerId; }
            }
            catch { }

            var seen = new HashSet<uint>();
            bool prevGs = false;
            int lastTurn = -1;
            for (int i = 0; i < Count; i++)
            {
                var r = recs[i];
                if (r == null) continue;
                _recIndex[i] = r.Index;
                var a = r.Action;
                if (a == null) { prevGs = r.GameState != null; continue; }
                int t = a.ActionType;
                uint g = a.Group;
                if (t == 11)
                {
                    var cp = a.Payload?.TryCast<ChangePhasePayload>();
                    if (cp != null)
                    {
                        if (cp.Turn != lastTurn) { lastTurn = cp.Turn; TurnStarts.Add(i); TurnNos.Add(cp.Turn); }
                        if (cp.PhaseType != 3) AddStep(i);
                    }
                }
                else if (g > 0 && prevGs && !seen.Contains(g)) AddStep(i);
                if (g > 0) seen.Add(g);

                if (t == 2 && a.ActionReason != 10003)
                {
                    var tm = a.Payload?.TryCast<TokenMovePayload>();
                    if (tm != null && tm.MoveCount > 0 && life.TryGetValue(tm.OriginZoneId, out int owner))
                        Damage.Add(new Mark { Pos = i, Player = owner, Count = tm.MoveCount, Reason = a.ActionReason });
                }
                prevGs = false;
            }
            Plugin.L.LogInfo($"Replay timeline: {Count} records, {Steps.Count} steps, {TurnStarts.Count} turns, {Damage.Count} life-damage marks");
        }

        private static void AddStep(int i) { if (Steps.Count == 0 || Steps[^1] != i) Steps.Add(i); }

        private static int PosOfIndex(int recordIndex)
        {
            for (int i = 0; i < _recIndex.Length; i++) if (_recIndex[i] >= recordIndex) return i;
            return Count;
        }

        public static int TurnAt(int pos)
        {
            int turn = 0;
            for (int i = 0; i < TurnStarts.Count && TurnStarts[i] <= pos; i++) turn = TurnNos[i];
            return turn;
        }

        public static int StepAt(int pos)
        {
            int n = 0;
            for (int i = 0; i < Steps.Count && Steps[i] <= pos; i++) n = i + 1;
            return n;
        }

        /// <summary>离 pos 最近的动作起点。</summary>
        public static int Snap(int pos)
        {
            int best = 0, bd = int.MaxValue;
            foreach (var s in Steps) { int d = Math.Abs(s - pos); if (d < bd) { bd = d; best = s; } }
            if (Math.Abs(Count - pos) < bd) best = Count;
            return best;
        }

        // ================================================================== 操作

        public static void TogglePlay() { if (IsPlaying) Pause(); else Play(); }

        public static void Play()
        {
            if (!Active || Busy) return;
            StopAt = -1;
            Time.timeScale = Speed;
            SyncButtons(true);
            if (!_rm._autoPlay) _wantPlay = true;
        }

        public static void Pause()
        {
            _wantPlay = false;
            StopAt = -1;
            try { if (_rm != null && _rm._autoPlay) _rm._autoPlay = false; } catch { }
            SyncButtons(false);
        }

        public static void SetSpeed(float s)
        {
            Speed = s;
            if (!_seeking) Time.timeScale = s;
        }

        // 位置约定：“停在 b” = 已处理完 b 之前的所有记录（_playIndex = b - 1），下一条要处理的是 b。
        private static int Next => Pos + 1;

        public static void StepForward()
        {
            int n = Next;
            foreach (var s in Steps) if (s > n) { SeekTo(s); return; }
            SeekTo(Count);
        }

        public static void StepBack()
        {
            int n = Next, target = 0;
            foreach (var s in Steps) { if (s < n) target = s; else break; }
            SeekTo(target);
        }

        public static void NextTurn()
        {
            int n = Next;
            foreach (var s in TurnStarts) if (s > n) { SeekTo(s); return; }
            SeekTo(Count);
        }

        public static void PrevTurn()
        {
            int n = Next, target = 0;
            foreach (var s in TurnStarts) { if (s < n) target = s; else break; }
            SeekTo(target);
        }

        /// <summary>跳到位置 b（停在 b 之前）。</summary>
        public static void SeekTo(int b)
        {
            if (!Active || _rm == null) return;
            b = Math.Max(0, Math.Min(b, Count));
            int n = Next;
            if (Plugin.ReplayDebug.Value) DebugState($"SeekTo b={b} next={n}");
            if (b == n) { Pause(); return; }
            if (b > n)
            {
                _wantPlay = false;
                StopAt = b >= Count ? -1 : b;
                BeginFast();
                if (!_rm._autoPlay) _wantPlay = true;
                Status = "";
                return;
            }
            // 往回：重新载入后快进
            int target = b < _recIndex.Length ? _recIndex[b] : int.MaxValue;
            StartReload(File, ShowHand, ViewAs, target, "后退");
        }

        /// <summary>换到另一方视角，停在当前位置。</summary>
        public static void SwitchView()
        {
            if (!Active || Busy || string.IsNullOrEmpty(File)) return;
            int target = Next < _recIndex.Length ? _recIndex[Math.Max(0, Next)] : int.MaxValue;
            if (Next <= 0) target = -1;
            StartReload(File, ShowHand, CurrentLocal == 1 ? 2 : 1, target, "切换视角");
        }

        /// <summary>公开/隐藏对手手牌，停在当前位置。</summary>
        public static void ToggleHands()
        {
            if (!Active || Busy || string.IsNullOrEmpty(File)) return;
            bool show = !ShowHand;
            Plugin.ShowBothHands.Value = show;
            int target = Next > 0 && Next < _recIndex.Length ? _recIndex[Next] : -1;
            StartReload(File, show, CurrentLocal, target, show ? "公开双方手牌" : "隐藏对手手牌");
        }

        /// <summary>从录像库打开录像。</summary>
        public static string Open(string name, bool showHand, int viewAs)
        {
            if (Busy) return "正在载入/跳转，请稍等";
            if (Patrol.InGame || Patrol.Enabled) return "请先关闭巡房";
            if (Active) { StartReload(name, showHand, viewAs, -1, "打开"); return null; }
            if (!InMenu()) return "请先回到主菜单再播放";
            try
            {
                LoadAndSwitch(name, showHand, viewAs);
                _reloadStage = 2; _reloadTarget = -1; _reloadDeadline = Time.realtimeSinceStartup + 40f;
                return null;
            }
            catch (Exception e) { Plugin.L.LogError($"Open replay: {e}"); return "打开失败：" + e.Message; }
        }

        private static void StartReload(string file, bool showHand, int viewAs, int targetIndex, string why)
        {
            Pause();
            File = file; ShowHand = showHand; ViewAs = viewAs;
            _reloadTarget = targetIndex;
            _reloadStage = 1;
            _menuSince = -1;
            _reloadDeadline = Time.realtimeSinceStartup + 40f;
            Status = why + "：重新载入中…";
            Plugin.L.LogInfo($"Replay reload ({why}) file={file} viewAs={viewAs} target={targetIndex}");
            BeginFast();
            try { Patches.ReturnFromGame(); }
            catch (Exception e) { AbortReload("返回失败：" + e.Message); }
        }

        private static void ReloadWaitMenu(float now)
        {
            if (now > _reloadDeadline) { AbortReload("返回菜单超时"); return; }
            if (Active || !InMenu()) { _menuSince = -1; return; }
            if (_menuSince < 0) { _menuSince = now; return; }
            if (now - _menuSince < 0.3f) return;
            try
            {
                LoadAndSwitch(File, ShowHand, ViewAs);
                _reloadStage = 2;
                _reloadDeadline = now + 40f;
            }
            catch (Exception e) { AbortReload("载入失败：" + e.Message); }
        }

        /// <summary>与录像页“播放”按钮相同：LoadReplay，然后发 SwitchBattleScene 事件切到对战画面。</summary>
        private static void LoadAndSwitch(string name, bool showHand, int viewAs)
        {
            _nextViewAs = viewAs;
            ReplayManager.Instance.LoadReplay(name, showHand);
            Il2CppNekonabe.Framework.Neko.Events.Invoke("SwitchBattleScene");
        }

        private static void AbortReload(string why)
        {
            Plugin.L.LogWarning("Replay reload aborted: " + why);
            _reloadStage = 0; _reloadTarget = -1;
            Status = why;
            EndSeek();
        }

        private static bool InMenu()
        {
            try { var m = MenuScene.Instance; return m != null && m.isActiveAndEnabled; } catch { return false; }
        }

        private static void BeginFast()
        {
            if (!_seeking)
            {
                _seeking = true;
                _seekStart = Time.realtimeSinceStartup;
                _savedFps = Application.targetFrameRate;
                _savedVsync = QualitySettings.vSyncCount;
                _savedVolume = AudioListener.volume;
            }
            Time.timeScale = Plugin.SeekTimeScale.Value;
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = 1000;
            AudioListener.volume = 0f;
        }

        private static void EndSeek()
        {
            if (_seeking)
            {
                _seeking = false;
                Plugin.L.LogInfo($"Replay jump finished in {Time.realtimeSinceStartup - _seekStart:F1}s");
                QualitySettings.vSyncCount = _savedVsync;
                Application.targetFrameRate = _savedFps;
                AudioListener.volume = _savedVolume;
            }
            Time.timeScale = Speed;
            if (_reloadStage == 0 && Status.EndsWith("中…")) Status = "";
            SyncButtons(false);
        }

        /// <summary>让游戏自带的播放按钮显示正确的状态。</summary>
        private static void SyncButtons(bool playing)
        {
            try
            {
                var b = _buttons;
                if (b == null) return;
                b._isAutoPlay = playing;
                b._isAccelerate = false;
                var img = b.playButton?.image;
                if (img != null) img.sprite = playing ? b.pauseImage : b.playImage;
            }
            catch { }
        }

        // ================================================================== 界面

        public static bool BarVisible => Active && Plugin.ReplayBar.Value && !Panel.Visible;
        public static Rect BarRect;
        private static bool _collapsed, _dragging;
        private static float _dragX;
        private static readonly float[] Speeds = { 1f, 2f, 4f, 8f };

        private static bool _moving;
        private static Vector2 _moveOffset;
        private static Vector2? _barPos;           // 逻辑坐标（左上角）

        public static void Draw()
        {
            if (!BarVisible) { BarRect = default; return; }
            Ui.Begin();
            Ui.PushFonts(15);
            try { DrawBar(); }
            finally { Ui.PopFonts(); }
        }

        private static void DrawBar()
        {
            float LW = Ui.LW, LH = Ui.LH;
            const float H = 78f, bh = 30f;
            float W = Mathf.Min(1180f, LW - 20f);

            if (_collapsed)
            {
                // 收起：屏幕左侧中部的竖条
                var tab = Ui.R(0, LH * 0.4f, 44, 140);
                BarRect = tab;
                Panel.Backdrop(tab);
                if (GUI.Button(tab, GUIContent.none, GUIStyle.none)) _collapsed = false;
                Ui.Text(tab, "回\n放\n控\n制\n▶", 18,TextAnchor.MiddleCenter, true);
                return;
            }

            if (_barPos == null)
            {
                var parts = (Plugin.ReplayBarPos.Value ?? "").Split(',');
                if (parts.Length == 2 && float.TryParse(parts[0], out var px) && float.TryParse(parts[1], out var py)) _barPos = new Vector2(px, py);
                else _barPos = new Vector2((LW - W) / 2f, Plugin.ReplayBarTop.Value ? 4f : LH - H - 4f);
            }
            var p = _barPos.Value;
            p.x = Mathf.Clamp(p.x, 0, Mathf.Max(0, LW - W));
            p.y = Mathf.Clamp(p.y, 0, Mathf.Max(0, LH - H));
            _barPos = p;
            float x = p.x, y0 = p.y;
            BarRect = Ui.R(x, y0, W, H);
            Panel.Backdrop(BarRect);

            // 左边的拖动把手
            var grip = Ui.R(x, y0, 22, H);
            var e = Event.current;
            bool gripHover = grip.Contains(e.mousePosition);
            Art.Fill(grip, new Color(1, 1, 1, _moving ? 0.3f : gripHover ? 0.2f : 0.12f));
            // 2×4 的小圆点，一看就知道能拖
            for (int gx = 0; gx < 2; gx++)
                for (int gy = 0; gy < 4; gy++)
                    Art.Fill(Ui.R(x + 7 + gx * 6, y0 + H / 2 - 13 + gy * 7, 3, 3), new Color(1, 1, 1, 0.75f));
            if (e.type == EventType.MouseDown && e.button == 0 && grip.Contains(e.mousePosition))
            { _moving = true; _moveOffset = e.mousePosition / Ui.U - p; e.Use(); }
            if (_moving && e.type == EventType.MouseDrag) { _barPos = e.mousePosition / Ui.U - _moveOffset; e.Use(); }
            if (_moving && e.type == EventType.MouseUp)
            {
                _moving = false; e.Use();
                Plugin.ReplayBarPos.Value = $"{_barPos.Value.x:F0},{_barPos.Value.y:F0}";
            }

            float y = y0 + 6, cx = x + 28;
            bool busy = Busy;
            GUI.enabled = !busy;
            if (GUI.Button(Ui.R(cx, y, 84, bh), "上一回合")) PrevTurn(); cx += 87;
            if (GUI.Button(Ui.R(cx, y, 68, bh), "上一步")) StepBack(); cx += 71;
            if (GUI.Button(Ui.R(cx, y, 62, bh), IsPlaying ? "暂停" : "播放")) TogglePlay(); cx += 65;
            if (GUI.Button(Ui.R(cx, y, 68, bh), "下一步")) StepForward(); cx += 71;
            if (GUI.Button(Ui.R(cx, y, 84, bh), "下一回合")) NextTurn(); cx += 94;

            Ui.Text(Ui.R(cx, y, 40, bh), "速度"); cx += 38;
            foreach (var sp in Speeds)
            {
                bool on = Mathf.Approximately(Speed, sp);
                if (GUI.Toggle(Ui.R(cx, y, 42, bh), on, $"{sp:0}x", GUI.skin.button) && !on) SetSpeed(sp);
                cx += 45;
            }
            cx += 8;
            string viewName = CurrentLocal == 2 ? Name2 : Name1;
            if (GUI.Button(Ui.R(cx, y, 170, bh), "视角：" + Trunc(viewName, 7) + " ⇄")) SwitchView();
            cx += 175;
            if (GUI.Button(Ui.R(cx, y, 124, bh), ShowHand ? "手牌：全公开" : "手牌：仅己方")) ToggleHands();
            cx += 130;
            GUI.enabled = true;

            int pos = Math.Max(0, Next);
            string info = busy ? (Status.Length > 0 ? Status : "跳转中…")
                : $"回合 {TurnAt(pos)}/{(TurnNos.Count > 0 ? TurnNos[^1] : 0)}　步 {StepAt(pos)}/{Steps.Count}";
            if (!busy && Status.Length > 0) info += "　" + Status;
            Ui.Text(Ui.R(cx, y, x + W - cx - 44, bh), info, 14);
            if (GUI.Button(Ui.R(x + W - 38, y, 32, bh), "◀")) { _collapsed = true; _moving = false; }

            DrawTrack(Ui.R(x + 28, y + bh + 6, W - 36, 28), pos, busy);
        }

        private static void DrawTrack(Rect r, int pos, bool busy)
        {
            var white = Texture2D.whiteTexture;
            var old = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.55f); GUI.DrawTexture(r, white);
            int n = Math.Max(1, Count);
            float X(int p) => r.x + r.width * Mathf.Clamp01(p / (float)n);

            // 已播放部分
            GUI.color = new Color(1f, 1f, 1f, 0.12f);
            GUI.DrawTexture(new Rect(r.x, r.y, X(pos) - r.x, r.height), white);

            // 回合刻度
            int every = TurnStarts.Count > 24 ? 5 : TurnStarts.Count > 12 ? 2 : 1;
            for (int i = 0; i < TurnStarts.Count; i++)
            {
                float tx = X(TurnStarts[i]);
                GUI.color = new Color(1f, 1f, 1f, 0.35f);
                GUI.DrawTexture(new Rect(tx, r.y, 1, r.height), white);
                if (TurnNos[i] % every == 0)
                {
                    GUI.color = new Color(1f, 1f, 1f, 0.6f);
                    GUI.Label(new Rect(tx + 2 * Ui.U, r.y + 2 * Ui.U, 30 * Ui.U, 18 * Ui.U), TurnNos[i].ToString(), SmallStyle());
                }
            }

            // 命伤：对手在上半，自己在下半；高度 ∝ 伤害量
            Mark hover = null;
            var mp = Event.current.mousePosition;
            foreach (var m in Damage)
            {
                bool self = m.Player == CurrentLocal;
                float h = Mathf.Min(r.height / 2f, (4f + 3f * m.Count) * Ui.U);
                float mx = X(m.Pos) - 2 * Ui.U;
                var mr = new Rect(mx, self ? r.yMax - h : r.y, 4 * Ui.U, h);
                GUI.color = self ? new Color(0.35f, 0.7f, 1f, 0.95f) : new Color(1f, 0.35f, 0.3f, 0.95f);
                GUI.DrawTexture(mr, white);
                if (new Rect(mx - 3 * Ui.U, r.y, 10 * Ui.U, r.height).Contains(mp)) hover = m;
            }

            // 当前位置
            GUI.color = Color.yellow;
            GUI.DrawTexture(new Rect(X(pos) - Ui.U, r.y - 2 * Ui.U, 2 * Ui.U, r.height + 4 * Ui.U), white);

            // 拖动
            var e = Event.current;
            if (!busy && e.type == EventType.MouseDown && e.button == 0 && r.Contains(e.mousePosition)) { _dragging = true; _dragX = e.mousePosition.x; e.Use(); }
            if (_dragging && e.type == EventType.MouseDrag) { _dragX = e.mousePosition.x; e.Use(); }
            int dragPos = Snap(Mathf.RoundToInt((Mathf.Clamp(_dragX, r.x, r.xMax) - r.x) / r.width * n));
            if (_dragging)
            {
                GUI.color = new Color(1f, 1f, 1f, 0.9f);
                GUI.DrawTexture(new Rect(X(dragPos) - Ui.U, r.y - 4 * Ui.U, 2 * Ui.U, r.height + 8 * Ui.U), white);
                GUI.color = old;
                GUI.Label(new Rect(X(dragPos) + 4 * Ui.U, r.yMax + Ui.U, 160 * Ui.U, 22 * Ui.U), $"→ 回合 {TurnAt(dragPos)}", SmallStyle());
                if (e.type == EventType.MouseUp) { _dragging = false; e.Use(); SeekTo(dragPos); }
            }
            GUI.color = old;

            if (hover != null && !_dragging)
            {
                string who = hover.Player == 1 ? Name1 : Name2;
                string why = hover.Reason == 10000 ? "攻击" : "效果";
                GUI.Label(new Rect(mp.x + 10 * Ui.U, r.yMax + Ui.U, 300 * Ui.U, 22 * Ui.U), $"回合 {TurnAt(hover.Pos)}：{Trunc(who, 10)} 命 -{hover.Count}（{why}）", SmallStyle());
            }
        }

        private static GUIStyle _small;
        private static GUIStyle SmallStyle()
        {
            if (_small == null) { _small = new GUIStyle { richText = true }; _small.normal.textColor = Color.white; }
            _small.font = GUI.skin.font;
            _small.fontSize = Ui.Fs(13);
            return _small;
        }

        private static string Trunc(string s, int n) => string.IsNullOrEmpty(s) ? "?" : s.Length <= n ? s : s.Substring(0, n) + "…";
    }
}
