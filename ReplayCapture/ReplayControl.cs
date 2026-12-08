using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Il2CppCysharp.Threading.Tasks;
using Il2CppFuruyoni.Core;
using Il2CppFuruyoniNetwork;
using Il2CppFuruyoniNetwork.Client;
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
        private static readonly Dictionary<int, int> _displayFrom = new(); // 打牌停点 → 宣言位置：这段记录快进时照常显示提示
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
        private static float _savedVolume = 1f, _savedMaxDt = 0.3333333f;
        /// <summary>跳转用的 timeScale（Unity 上限 100）。</summary>
        private static float SeekScale => Mathf.Clamp(Plugin.SeekTimeScale.Value, 1f, 100f);
        /// <summary>
        /// 跳转期间放开单帧 deltaTime 上限（Unity 默认 1/3 秒）：高倍速 × 帧间隔超过上限时，游戏时间会被截断，
        /// 实际倍速达不到设定值。
        /// </summary>
        private const float SeekMaxDeltaTime = 10f;
        private static float _nextCheck;
        public static string Status = "";

        // 重新载入（往回跳 / 换视角 / 从录像库打开）
        private static int _reloadStage;        // 0 无；1 等回到菜单；2 等回放画面就绪；3 原地重载：等旧对战画面卸载
        private static int _reloadTarget = -1;  // 目标记录 Index（-1 = 从头）
        private static float _reloadDeadline, _menuSince, _inPlaceSince;
        private static bool _inPlace;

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
            _replayStarted = false; _idleFrames = 0;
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
            if (_seeking) { int ty = -2; try { var rr = __instance.Records[__instance._playIndex]; ty = rr.Action != null ? rr.Action.ActionType : -1; } catch { } CountRecord(ty); }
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

        /// <summary>
        /// 快进时跳过中间的“局面同步”记录：每条都是同一批卡牌/双方/场地状态的完整快照，后一条完全覆盖前一条，
        /// 只需要应用目标位置之前的最后一条（每条应用一次约 13ms，是快进的主要 CPU 开销）。
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(GameActionComponent), nameof(GameActionComponent.SyncGameState))]
        private static bool SyncGameState_Prefix(ref UniTask __result)
        {
            if (!_seeking || !Plugin.SeekSkip.Value || StopAt < 0 || !Active || _rm == null || _nextGsAfter == null) return true;
            int pi;
            try { pi = _rm._playIndex; } catch { return true; }
            if (pi < 0 || pi >= _nextGsAfter.Length || _nextGsAfter[pi] >= StopAt) return true;
            _skipGs++;
            __result = new UniTask();
            return false;
        }

        /// <summary>快进时不播“开始/主要/结束阶段”横幅（Animation + 按游戏时间等待，每次约 10 帧）。</summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(UIPhaseChange), nameof(UIPhaseChange.Play))]
        private static bool PhaseChangePlay_Prefix(ref UniTask __result)
        {
            if (!_seeking || !Plugin.SeekSkip.Value || !Active || InDisplayWindow()) return true;
            _skipBanner++;
            __result = new UniTask();
            return false;
        }

        /// <summary>快进时不打开纯提示用的面板（阶段名、先后手/攻击等标记）。打开面板每次要好几帧。</summary>
        /// <summary>正在处理目标停点前的那段打牌记录（宣言→使用中→攻击信息）：这段的提示照常显示，停下后能看到。</summary>
        private static bool InDisplayWindow()
        {
            if (StopAt < 0 || !_displayFrom.TryGetValue(StopAt, out int from)) return false;
            try { return _rm != null && _rm._playIndex >= from; } catch { return false; }
        }

        private static readonly HashSet<string> SkipPanels = new() { "UIGameStatusInfo", "UIGameMark" };
        private static readonly Dictionary<string, int> PanelSeen = new();

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Il2CppNekonabe.Framework.UI.UIManager), nameof(Il2CppNekonabe.Framework.UI.UIManager.OpenPanel))]
        private static bool OpenPanel_Prefix(string key, ref UniTask __result)
        {
            if (!_seeking || !Active || key == null) return true;
            if (Plugin.ReplayDebug.Value) { PanelSeen.TryGetValue(key, out var n); PanelSeen[key] = n + 1; }
            if (!Plugin.SeekSkip.Value || !SkipPanels.Contains(key) || InDisplayWindow()) return true;
            _skipBanner++;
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
            _replayStarted = true;
            if (Plugin.ReplayDebug.Value) Plugin.L.LogInfo($"[rc] StartReplay{SeekClock()}");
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
            // 重新载入期间每帧检测，画面一就绪就继续（平时 0.5 秒一次）
            if (now >= _nextCheck || _reloadStage != 0) { _nextCheck = now + 0.5f; Detect(now); }
            // 新的对战场景启动时游戏会把 timeScale 设回 1（开场动画因此按原速播放），跳转期间一直保持快进倍速
            if (_seeking && Time.timeScale != SeekScale) Time.timeScale = SeekScale;
            if (_seeking && Time.maximumDeltaTime != SeekMaxDeltaTime) Time.maximumDeltaTime = SeekMaxDeltaTime;
            if (_seeking) _seekFrames++;
            SeekInstant.Frame();

            if (_reloadStage == 1) { ReloadWaitMenu(now); return; }
            if (_reloadStage == 3) { ReloadWaitUnload(now); return; }
            if (!Active || _rm == null) { if (_reloadStage == 2 && now > _reloadDeadline) AbortReload("载入超时"); return; }

            try
            {
                RebuildIfNeeded();

                if (_reloadStage == 2)
                {
                    // 等游戏开始播放（StartReplay）并处理完开场记录：连续 2 帧空闲就继续。
                    // 万一没等到 StartReplay（不应该发生），按旧做法画面出现 0.5 秒后继续。
                    _idleFrames = _rm._processing || Count == 0 ? 0 : _idleFrames + 1;
                    if (_idleFrames < 2 || (!_replayStarted && now - _activeSince < 0.5f)) return;
                    _reloadStage = 0;
                    if (_reloadTarget >= 0) Plugin.L.LogInfo($"Replay reload ({(_inPlace ? "in place" : "via menu")}) ready after {now - _seekStart:F2}s");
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
            if (Active && !was) { _activeSince = now; Plugin.L.LogInfo($"Replay screen detected{SeekClock()}"); }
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

        private static int _gsLogged;
        internal static bool InstantActive => _seeking && Active && Plugin.SeekSkip.Value && Plugin.SeekInstant.Value;
        private static bool _replayStarted;
        private static int _idleFrames;
        private static int[] _nextGsAfter;      // 每条记录之后的下一条“局面同步”记录位置（没有 = int.MaxValue）
        private static int _skipGs, _skipBanner;
        private static void RebuildIfNeeded()
        {
            var recs = _rm.Records;
            if (recs == null) return;
            if (recs.Pointer == _recordsPtr && recs.Count == Count) return;
            _recordsPtr = recs.Pointer;
            Steps.Clear(); TurnStarts.Clear(); TurnNos.Clear(); Damage.Clear(); _displayFrom.Clear();
            Count = recs.Count;
            _recIndex = new int[Count];
            _nextGsAfter = new int[Count];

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
                if (a == null)
                {
                    prevGs = r.GameState != null;
                    if (prevGs && Plugin.ReplayDebug.Value && _gsLogged < 6)
                    {
                        _gsLogged++;
                        try { var gs = r.GameState; Plugin.L.LogInfo($"[rc] GameState #{i}: cards={gs.CardsStatus?.Count} proxy={gs.ProxyStatus?.Count} players={gs.PlayerStatus?.Count} actions={gs.BasicActionsStatus?.Count} seal={gs.SealStatus?.Count} allCards={_rm.InitData?.AllCardsData?.Count}"); } catch { }
                    }
                    continue;
                }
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
            MoveStepsToPlayedCards(recs);
            BuildStepInfos(recs);
            {
                int next = int.MaxValue;
                for (int i = Count - 1; i >= 0; i--)
                {
                    _nextGsAfter[i] = next;
                    try { var r = recs[i]; if (r != null && r.Action == null && r.GameState != null) next = i; } catch { }
                }
            }
            Plugin.L.LogInfo($"Replay timeline: {Count} records, {Steps.Count} steps, {TurnStarts.Count} turns, {Damage.Count} life-damage marks");
        }

        private static void AddStep(int i) { if (Steps.Count == 0 || Steps[^1] != i) Steps.Add(i); }

        /// <summary>
        /// 打出卡牌时，步进点从“宣言使用”之前挪到卡牌已经浮现在使用区之后：
        /// 宣言(205) → 移到使用区 → 使用中(206) [→ 攻击宣言(300) → 攻击信息(200)]，停在最后这条之后、结算之前。
        /// 中途打出的对应牌也会多一个停点。
        /// </summary>
        private static void MoveStepsToPlayedCards(Il2CppSystem.Collections.Generic.List<ReplayRecord> recs)
        {
            var set = new HashSet<int>(Steps);
            int moved = 0;
            for (int i = 0; i < Count; i++)
            {
                var a = ActionAt(recs, i);
                if (a == null || a.ActionType != 205) continue;
                uint g = a.Group;
                int j = -1;
                for (int k = i + 1; k < Count && k <= i + 40; k++)
                {
                    var b = ActionAt(recs, k);
                    if (b == null) continue;
                    if (b.ActionType == 205) break;
                    if (b.ActionType == 206 && b.Group == g) { j = k; break; }
                }
                if (j < 0) continue;
                int e = j + 1;
                for (int k = j + 1; k < Count; k++)
                {
                    ReplayRecord r;
                    try { r = recs[k]; } catch { break; }
                    if (r == null) break;
                    if (r.Action == null) { if (r.GameState != null) continue; break; }
                    int t = r.Action.ActionType;
                    if (t == 300 || t == 200) e = k + 1; else break;
                }
                set.Remove(i);
                set.Add(e);
                _displayFrom[e] = i;
                moved++;
            }
            Steps.Clear();
            Steps.AddRange(set.OrderBy(x => x));
            if (Plugin.ReplayDebug.Value) Plugin.L.LogInfo($"[rc] {moved} card-play steps moved to the using-card moment");
        }

        // ------------------------------------------------------------------ 每一步的说明

        private struct StepInfo
        {
            public int Kind;      // 0 其它 1 使用卡牌 2 對應 3 基本動作 4 阶段 5 某张牌的效果 6 承受伤害 7 选择 8 女神能力 9 卡牌发动 10 卡牌结算完 11 再起
            public int Player, Basic, Phase, Dmg1, Dmg2;
            public string Card;   // 卡牌编号（显示时再翻译成卡名）
        }
        private static readonly List<StepInfo> StepInfos = new();

        private static string CardNum(int id)
        {
            try { var all = _rm.InitData?.AllCardsData; if (all != null && all.ContainsKey(id)) return all[id]; } catch { }
            return null;
        }

        private static void BuildStepInfos(Il2CppSystem.Collections.Generic.List<ReplayRecord> recs)
        {
            StepInfos.Clear();
            // 每条记录处理时“正在使用中”的牌（宣言时入栈，从使用区移走时出栈；對應会叠在上面）
            var curAt = new string[Count];
            var stack = new List<(int id, string num)>();
            for (int i = 0; i < Count; i++)
            {
                var a = ActionAt(recs, i);
                if (a != null)
                {
                    try
                    {
                        if (a.ActionType == 205)
                        {
                            var cp = a.Payload?.TryCast<CardPayload>();
                            if (cp != null) stack.Add((cp.CardId, CardNum(cp.CardId)));
                        }
                    }
                    catch { }
                }
                curAt[i] = stack.Count > 0 ? stack[^1].num : null;
                if (a != null && a.ActionType == 1 && a.ActionReason == 5 && stack.Count > 0)
                {
                    try
                    {
                        var mv = a.Payload?.TryCast<CardMovePayload>();
                        if (mv?.CardIds != null)
                            for (int k = stack.Count - 1; k >= 0; k--)
                                if (mv.CardIds.Contains(stack[k].id)) { stack.RemoveAt(k); break; }
                    }
                    catch { }
                }
            }

            foreach (int st in Steps)
            {
                var info = new StepInfo();
                try
                {
                    int src = _displayFrom.TryGetValue(st, out int from) ? from : st;
                    var a = src < Count ? ActionAt(recs, src) : null;
                    if (a == null) { }
                    else if (a.ActionType == 205)
                    {
                        var cp = a.Payload?.TryCast<CardPayload>();
                        info.Kind = a.ActionReason == 11 ? 2 : 1;
                        info.Player = a.PlayerId;
                        info.Card = cp != null ? CardNum(cp.CardId) : null;
                    }
                    else if (a.ActionType == 11)
                    {
                        var cp = a.Payload?.TryCast<ChangePhasePayload>();
                        info.Kind = 4; info.Player = a.PlayerId; info.Phase = cp?.PhaseType ?? 0;
                    }
                    else
                    {
                        uint g = a.Group;
                        int player = a.PlayerId;
                        for (int k = src; k < Count && k < src + 12 && g > 0; k++)
                        {
                            var b = ActionAt(recs, k);
                            if (b == null) continue;
                            if (b.Group != g) break;
                            if (player <= 0 && b.PlayerId > 0) player = b.PlayerId;
                            if (b.ActionType == 5)
                            {
                                var mk = b.Payload?.TryCast<ShowMarkPayload>();
                                if (mk != null && mk.Type >= 1 && mk.Type <= 6) { info.Kind = 3; info.Basic = mk.Type; }
                            }
                        }
                        info.Player = player;
                        if (info.Kind == 0)
                        {
                            switch (a.ActionType)
                            {
                                case 301:
                                    info.Kind = 6;
                                    info.Basic = a.Payload?.TryCast<AssignDamagePayload>()?.DamageChoose ?? 0;
                                    break;
                                case 303: info.Kind = 7; break;
                                case 9: info.Kind = 8; break;
                                case 4: info.Kind = 11; break;
                                case 19:
                                    var sc = a.Payload?.TryCast<ShowCardPayload>();
                                    if (sc != null) { info.Kind = 9; info.Card = CardNum(sc.CardId); }
                                    break;
                                case 1 when a.ActionReason == 5:
                                    var mv = a.Payload?.TryCast<CardMovePayload>();
                                    if (mv?.CardIds != null && mv.CardIds.Count > 0) { info.Kind = 10; info.Card = CardNum(mv.CardIds[0]); }
                                    break;
                            }
                            if ((info.Kind == 9 || info.Kind == 10) && info.Card == null) info.Kind = 0;
                        }
                        if (info.Kind == 0 && curAt[Math.Min(src, Count - 1)] != null) { info.Kind = 5; info.Card = curAt[Math.Min(src, Count - 1)]; }
                    }
                }
                catch { }
                StepInfos.Add(info);
            }

            // 命伤算到它所在的那一步
            foreach (var m in Damage)
            {
                int k = StepAt(m.Pos) - 1;
                if (k < 0 || k >= StepInfos.Count) continue;
                var inf = StepInfos[k];
                if (m.Player == 1) inf.Dmg1 += m.Count; else inf.Dmg2 += m.Count;
                StepInfos[k] = inf;
            }
        }

        private static readonly string[] BasicNames = { "", "前進", "後退", "裝付", "聚氣", "離脫", "基本動作" };

        /// <summary>第 idx 步（从 0 开始）的说明文字（带颜色）。</summary>
        public static string StepText(int idx, bool withDamage = true)
        {
            if (idx < 0 || idx >= StepInfos.Count) return "";
            var s = StepInfos[idx];
            bool me = s.Player == CurrentLocal;
            string who = s.Player is 1 or 2 ? (me ? "<color=#7fc0ff>我方</color>" : "<color=#ff8a80>對方</color>") : "";
            string card = string.IsNullOrEmpty(s.Card) ? "?" : Art.CardName(s.Card);
            string t = s.Kind switch
            {
                1 => $"{who} 使用「{card}」",
                2 => $"{who} <color=#d0a0ff>對應</color>「{card}」",
                3 => $"{who} {BasicNames[s.Basic]}",
                4 => s.Phase switch { 1 => "回合開始", 2 => $"{who}回合 開始階段", 4 => "結束階段", _ => "階段" },
                5 => $"「{card}」的效果",
                6 => $"{who} 承受傷害" + (s.Basic == 1 ? "（裝）" : s.Basic == 2 ? "（命）" : ""),
                7 => $"{who} 選擇",
                8 => $"{who} 女神能力",
                9 => $"「{card}」發動",
                10 => $"「{card}」結算完畢",
                11 => $"{who} 再起",
                _ => who.Length > 0 ? $"{who} 效果處理" : "效果處理",
            };
            if (withDamage)
            {
                int mine = CurrentLocal == 1 ? s.Dmg1 : s.Dmg2, theirs = CurrentLocal == 1 ? s.Dmg2 : s.Dmg1;
                if (theirs > 0) t += $"  <color=#ff8a80>對方命-{theirs}</color>";
                if (mine > 0) t += $"  <color=#7fc0ff>我方命-{mine}</color>";
            }
            return t;
        }

        private static ActionMessage ActionAt(Il2CppSystem.Collections.Generic.List<ReplayRecord> recs, int i)
        {
            try { return recs[i]?.Action; } catch { return null; }
        }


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
            _reloadDeadline = Time.realtimeSinceStartup + 40f;
            Status = why + "：重新载入中…";
            Plugin.L.LogInfo($"Replay reload ({why}) file={file} viewAs={viewAs} target={targetIndex}");
            BeginFast();
            _inPlace = false;
            if (Active && Plugin.InPlaceReload.Value && ReloadInPlace()) return;
            ReloadViaMenu();
        }

        private static void ReloadViaMenu()
        {
            _reloadStage = 1;
            _menuSince = -1;
            try { Patches.ReturnFromGame(); }
            catch (Exception e) { AbortReload("返回失败：" + e.Message); }
        }

        /// <summary>
        /// 原地重载：不回主菜单，直接重新载入录像并重载对战场景。
        /// 游戏回菜单时并不卸载菜单场景（只卸载 "Game" 场景再恢复菜单），菜单的 SwitchBattleScene 监听一直在；
        /// MenuScene.OnLoadGameScene 发现 "Game" 已载入会先卸载再重新载入。这里先做 CloseGame 里的 FuruyoniClient.ResetGame
        /// （停 BGM、清 DOTween），跳过 RecoverScene（恢复菜单页面、播菜单 BGM）。
        /// </summary>
        private static bool ReloadInPlace()
        {
            try
            {
                if (MenuScene.Instance == null) return false;
                try { FuruyoniClient.Instance?.ResetGame(); }
                catch (Exception e) { Plugin.L.LogWarning($"ResetGame: {e.Message}"); }
                LoadAndSwitch(File, ShowHand, ViewAs);
                _inPlace = true;
                _reloadStage = 3;
                _inPlaceSince = Time.realtimeSinceStartup;
                return true;
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning($"In-place reload failed, going via menu: {e.Message}");
                return false;
            }
        }

        /// <summary>原地重载：等旧的对战画面卸载（回放画面消失）后，按正常流程等新画面就绪。</summary>
        private static void ReloadWaitUnload(float now)
        {
            if (!Active) { if (Plugin.ReplayDebug.Value) Plugin.L.LogInfo($"[rc] old battle scene gone{SeekClock()}"); _reloadStage = 2; _reloadDeadline = now + 40f; return; }
            if (now - _inPlaceSince > 3f)
            {
                // 对战画面没有被重载（菜单的监听不在？），退回旧做法
                Plugin.L.LogWarning("In-place reload: battle scene did not unload, going via menu");
                _inPlace = false;
                ReloadViaMenu();
            }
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
                _savedMaxDt = Time.maximumDeltaTime;
                _seekFrames = 0; _seekRecs = 0; _skipGs = 0; _skipBanner = 0; PanelSeen.Clear(); SeekInstant.ResetStats(); _lastRecType = int.MinValue; RecStats.Clear();
                if (Plugin.ReplayDebug.Value) { try { Plugin.Cfg.Reload(); } catch { } }
            }
            Time.timeScale = SeekScale;
            Time.maximumDeltaTime = SeekMaxDeltaTime;
            try { Il2CppDG.Tweening.DOTween.timeScale = Plugin.SeekTweenScale.Value; } catch { }
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = 1000;
            AudioListener.volume = 0f;
        }

        private static string SeekClock() => _seeking ? $" (+{Time.realtimeSinceStartup - _seekStart:F2}s)" : "";

        // ---- 跳转耗时统计（调试用）
        private static int _seekFrames, _seekRecs, _lastRecType;
        private static float _lastRecAt;
        private static readonly Dictionary<int, (int n, float t, int f)> RecStats = new();
        private static int _lastRecFrame;

        private static void CountRecord(int type)
        {
            float t = Time.realtimeSinceStartup; int f = Time.frameCount;
            if (_lastRecType != int.MinValue)
            {
                RecStats.TryGetValue(_lastRecType, out var s);
                RecStats[_lastRecType] = (s.n + 1, s.t + (t - _lastRecAt), s.f + (f - _lastRecFrame));
            }
            _lastRecType = type; _lastRecAt = t; _lastRecFrame = f; _seekRecs++;
        }

        private static void LogSeekStats(float total)
        {
            var parts = new List<string>();
            foreach (var kv in RecStats) parts.Add($"{kv.Key}:{kv.Value.n}x/{kv.Value.t:F2}s/{kv.Value.f}f");
            parts.Sort((a, b) => float.Parse(b.Split('/')[1].TrimEnd('s')).CompareTo(float.Parse(a.Split('/')[1].TrimEnd('s'))));
            Plugin.L.LogInfo($"[rc] seek stats: {total:F2}s, {_seekFrames} frames ({_seekFrames / Math.Max(total, 0.001f):F0} fps), {_seekRecs} records, skipped {_skipGs} states / {_skipBanner} banners, instant {SeekInstant.Completed} tweens in {SeekInstant.Rounds} rounds; panels: {string.Join(" ", PanelSeen.Select(kv => kv.Key + "x" + kv.Value))}; by type: {string.Join(" ", parts)}");
        }

        private static void EndSeek()
        {
            if (_seeking)
            {
                _seeking = false;
                float total = Time.realtimeSinceStartup - _seekStart;
                Plugin.L.LogInfo($"Replay jump finished in {total:F1}s");
                if (Plugin.ReplayDebug.Value) LogSeekStats(total);
                try { Il2CppDG.Tweening.DOTween.timeScale = 1f; } catch { }
                QualitySettings.vSyncCount = _savedVsync;
                Application.targetFrameRate = _savedFps;
                AudioListener.volume = _savedVolume;
                Time.maximumDeltaTime = _savedMaxDt;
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
            if (!BarVisible) { BarRect = default; PopupRect = default; return; }
            Ui.Begin();
            Ui.PushFonts(15);
            try { DrawBar(); }
            finally { Ui.PopFonts(); }
        }

        private static void DrawBar()
        {
            float LW = Ui.LW, LH = Ui.LH;
            const float H = 102f, bh = 30f;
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

            // 当前这一步是什么
            int cur = StepAt(pos) - 1;
            if (!busy && cur >= 0)
                Ui.Text(Ui.R(x + 28, y + bh + 38, W - 36, 22), $"<color=#ffe680>步 {cur + 1}</color>　{StepText(cur)}", 14);

            var track = Ui.R(x + 28, y + bh + 6, W - 36, 28);
            DrawTrack(track, pos, busy);
            DrawTurnList(track, pos, busy);
        }

        // ------------------------------------------------------------------ 进度条悬浮：该回合的步骤列表

        public static Rect PopupRect;
        private static int _listTurn = -2;       // 正在显示的回合在 TurnStarts 里的下标（-1 = 第一回合之前）

        private static int TurnIndexAt(int pos)
        {
            int ti = -1;
            for (int i = 0; i < TurnStarts.Count && TurnStarts[i] <= pos; i++) ti = i;
            return ti;
        }

        private static void DrawTurnList(Rect track, int pos, bool busy)
        {
            var e = Event.current;
            var mp = e.mousePosition;
            int n = Math.Max(1, Count);
            bool overTrack = track.Contains(mp) && !_dragging;
            bool overList = _listTurn > -2 && PopupRect.Contains(mp);
            if (overTrack)
            {
                int at = Mathf.RoundToInt((mp.x - track.x) / track.width * n);
                _listTurn = TurnIndexAt(at);
            }
            else if (!overList) { _listTurn = -2; PopupRect = default; return; }

            int lo = _listTurn < 0 ? 0 : TurnStarts[_listTurn];
            int hi = _listTurn + 1 < TurnStarts.Count ? TurnStarts[_listTurn + 1] : int.MaxValue;
            var rows = new List<int>();
            for (int i = 0; i < Steps.Count; i++) if (Steps[i] >= lo && Steps[i] < hi) rows.Add(i);
            if (rows.Count == 0) { PopupRect = default; return; }

            const float rowH = 24f, colW = 300f, pad = 8f, headH = 26f;
            float barBottom = BarRect.yMax / Ui.U, barTop = BarRect.y / Ui.U;
            bool below = barTop + (BarRect.height / Ui.U) / 2 < Ui.LH / 2;
            float room = (below ? Ui.LH - barBottom : barTop) - 2 * pad - headH - 6;
            int perCol = Math.Max(4, (int)(room / rowH));
            int cols = Math.Min(3, (rows.Count + perCol - 1) / perCol);
            int shown = Math.Min(rows.Count, perCol * cols);
            int inCol = (shown + cols - 1) / cols;
            float w = colW * cols + 2 * pad, h = headH + inCol * rowH + 2 * pad;
            float lx = Mathf.Clamp(mp.x / Ui.U - (overTrack ? w / 2 : 0), 0, Ui.LW - w);
            if (!overTrack) lx = PopupRect.x / Ui.U;
            float ly = below ? barBottom + 2 : barTop - h - 2;
            // 列表和进度条之间不留空隙，鼠标移过去时不会关掉
            PopupRect = Ui.R(lx, ly, w, h);
            var hold = below ? Ui.R(lx, barBottom - 42, w, 46) : Ui.R(lx, barTop - 4, w, 50);
            if (!overTrack && !PopupRect.Contains(mp) && !hold.Contains(mp)) { _listTurn = -2; PopupRect = default; return; }

            Panel.Backdrop(PopupRect);
            int turnNo = _listTurn >= 0 ? TurnNos[_listTurn] : 0;
            Ui.Text(Ui.R(lx + pad, ly + pad, w - 2 * pad, headH - 4), _listTurn >= 0 ? $"<b>回合 {turnNo}</b>　<color=#aaaaaa>点击跳到该步</color>" : "<b>开局</b>", 14);
            int curStep = StepAt(pos) - 1;
            int hoverRow = -1;
            for (int k = 0; k < shown; k++)
            {
                int idx = rows[k];
                int c = k / inCol, r = k % inCol;
                var rr = Ui.R(lx + pad + c * colW, ly + pad + headH + r * rowH, colW - 6, rowH - 2);
                bool hot = rr.Contains(mp);
                if (hot) hoverRow = idx;
                if (idx == curStep) Art.Fill(rr, new Color(1f, 0.85f, 0.3f, 0.22f));
                else if (hot) Art.Fill(rr, new Color(1f, 1f, 1f, 0.12f));
                string mark = idx == curStep ? "<color=#ffe680>▶</color>" : "　";
                Ui.Text(rr, $"{mark}<color=#999999>{idx + 1,3}</color>  {StepText(idx)}", 13);
                if (!busy && e.type == EventType.MouseDown && e.button == 0 && hot) { e.Use(); SeekTo(Steps[idx]); }
            }

            // 在进度条上标出鼠标所指那一步的位置
            if (hoverRow >= 0)
            {
                var old = GUI.color;
                GUI.color = new Color(1f, 1f, 1f, 0.95f);
                float tx = track.x + track.width * Mathf.Clamp01(Steps[hoverRow] / (float)n);
                GUI.DrawTexture(new Rect(tx - Ui.U, track.y - 4 * Ui.U, 2 * Ui.U, track.height + 8 * Ui.U), Texture2D.whiteTexture);
                GUI.color = old;
            }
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
            foreach (var m in Damage)
            {
                bool self = m.Player == CurrentLocal;
                float h = Mathf.Min(r.height / 2f, (4f + 3f * m.Count) * Ui.U);
                float mx = X(m.Pos) - 2 * Ui.U;
                var mr = new Rect(mx, self ? r.yMax - h : r.y, 4 * Ui.U, h);
                GUI.color = self ? new Color(0.35f, 0.7f, 1f, 0.95f) : new Color(1f, 0.35f, 0.3f, 0.95f);
                GUI.DrawTexture(mr, white);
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
