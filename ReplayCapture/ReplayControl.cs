using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Il2CppCysharp.Threading.Tasks;
using Il2CppFuruyoni.Core;
using Il2CppFuruyoni.Utilities;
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
        private static readonly List<Mark> AuraDamage = new(); // 裝受到的伤害（只在步骤列表里显示）
        private static readonly List<Mark> ShuffleDamage = new(); // 重組牌庫的命伤（步骤里单独标成“重組牌庫”）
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
            LiveSpectate = false;
            FromFile = true; _fileInBattle = false;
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
            if (!_swapped || _loadedFile == null) return;
            SwapSelectedCards(__instance);
            if (showHand) return;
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

        /// <summary>
        /// 游戏右键牌山时用 InitData.SelectedCards（录制方自己的通常牌）减去其他区域里的牌来算“牌山里还剩哪些”。
        /// 换视角后这份列表仍是录制方的，牌山就会显示成对方的牌；这里换成当前这一方自己的通常牌（解密后的编号）。
        /// </summary>
        private static void SwapSelectedCards(ReplayManager rm)
        {
            try
            {
                var init = _loadedFile.InitData;
                var enc = rm.Encryptor;
                if (init?.CardZones == null || init.SelectedCards == null) return;
                var ids = new List<int>();
                foreach (var z in init.CardZones)
                {
                    if (z == null || z.PlayerId != CurrentLocal || z.Type != 257 || z.Cards == null) continue;
                    foreach (int c in z.Cards)
                    {
                        int id = c;
                        if (id < 0) { if (enc == null) return; id = enc.DecryptCard(id); }
                        ids.Add(id);
                    }
                }
                if (ids.Count == 0) return;
                ids.Sort();
                init.SelectedCards.Clear();
                foreach (int id in ids) init.SelectedCards.Add(id);
                Plugin.L.LogInfo($"SelectedCards -> player {CurrentLocal}: {string.Join(",", ids)}");
            }
            catch (Exception e) { Plugin.L.LogWarning($"SwapSelectedCards: {e.Message}"); }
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
            // 第一次出现新卡（游戏中途生成的牌，编号 ≥ 50）的同步记录必须应用：卡牌状态只由同步记录建立，
            // 跳过的话后面的记录查不到这张牌，游戏在 UsingCardItem.SetCardEffect 里报空引用，回放卡在“跳转中”。
            if (_gsNewCards != null && pi < _gsNewCards.Length && _gsNewCards[pi]) { _keptGs++; return true; }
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
            if (_reloadStage == 4) { ReloadWaitPage(now); return; }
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
                if (_seeking) Watchdog(now);
                if (_seeking && (_stopHit || (StopAt < 0 && !_wantPlay && !_rm._autoPlay && !_rm._processing)))
                {
                    _stopHit = false;
                    EndSeek();
                }

                if (!Panel.Visible && !Busy) Hotkeys();
            }
            catch (Exception e) { Plugin.L.LogWarning($"ReplayControl: {e.Message}"); }
        }

        private static int _stallPi = -1, _stallTries;
        private static float _stallSince;

        /// <summary>
        /// 快进时游戏处理某条记录出错（游戏自己的异常会让这条记录永远“处理中”），回放就会一直停在“跳转中”。
        /// 同一条记录卡住超过 3 秒：先让游戏重新处理，还不行就跳过这条记录继续。
        /// </summary>
        private static void Watchdog(float now)
        {
            if (_reloadStage != 0 || !_rm._processing) { _stallPi = -1; return; }
            int pi = _rm._playIndex;
            if (pi != _stallPi) { _stallPi = pi; _stallSince = now; _stallTries = 0; return; }
            if (now - _stallSince < 3f) return;
            _stallTries++;
            if (_stallTries >= 2) _rm._playIndex = pi + 1;
            Plugin.L.LogWarning($"Replay jump stalled at record {pi}, {(_stallTries >= 2 ? "skipping it" : "retrying")}");
            _rm._processing = false;
            _stallSince = now;
            if (_stallTries >= 2) _stallPi = -1;
        }

        /// <summary>正在实时观战（观战画面也有回放按钮，但不能用控制条）。收到观战记录时置位，载入录像文件时清除。</summary>
        public static bool LiveSpectate;

        /// <summary>
        /// 当前对战画面是从录像文件载入的（LoadReplay 置位；进过对战画面后离开超过 3 秒清除）。
        /// 自己打对局时场上也有 UIReplayButtons，不能只看它。
        /// </summary>
        public static bool FromFile;
        private static bool _fileInBattle;
        private static float _fileLeftAt = -1f;

        private static void Detect(float now)
        {
            bool was = Active;
            bool inBattle = Patrol.InBattle();
            if (LiveSpectate && !inBattle) LiveSpectate = false;   // 观战结束、对战场景已卸载
            if (FromFile)
            {
                if (inBattle) { _fileInBattle = true; _fileLeftAt = -1f; }
                else if (_fileInBattle)
                {
                    if (_fileLeftAt < 0) _fileLeftAt = now;
                    else if (now - _fileLeftAt > 3f) { FromFile = false; _fileInBattle = false; _fileLeftAt = -1f; }
                }
            }
            try
            {
                _buttons = Object.FindObjectOfType<UIReplayButtons>();
                _rm = ReplayManager.Instance;
                Active = FromFile && !LiveSpectate && _buttons != null && _rm != null && _rm.Records != null && _rm.Records.Count > 0;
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
        private static int _skipGs, _skipBanner, _keptGs;
        private static bool[] _gsNewCards;      // 这条“局面同步”记录里有之前的同步记录都没出现过的卡
        private static void RebuildIfNeeded()
        {
            var recs = _rm.Records;
            if (recs == null) return;
            if (recs.Pointer == _recordsPtr && recs.Count == Count) return;
            _recordsPtr = recs.Pointer;
            Steps.Clear(); TurnStarts.Clear(); TurnNos.Clear(); Damage.Clear(); AuraDamage.Clear(); ShuffleDamage.Clear(); _displayFrom.Clear();
            Count = recs.Count;
            _recIndex = new int[Count];
            _nextGsAfter = new int[Count];

            var life = new Dictionary<int, int>();
            var aura = new Dictionary<int, int>();
            try
            {
                var zones = _rm.InitData?.TokenZones;
                if (zones != null)
                    for (int i = 0; i < zones.Count; i++) { var z = zones[i]; if (z == null) continue; if (z.Type == 513) life[z.ID] = z.PlayerId; else if (z.Type == 514) aura[z.ID] = z.PlayerId; }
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

                if (t == 2 && a.ActionReason == 10003)
                {
                    var tm = a.Payload?.TryCast<TokenMovePayload>();
                    if (tm != null && tm.MoveCount > 0 && life.TryGetValue(tm.OriginZoneId, out int so))
                        ShuffleDamage.Add(new Mark { Pos = i, Player = so, Count = tm.MoveCount, Reason = a.ActionReason });
                }
                if (t == 2 && a.ActionReason != 10003)
                {
                    var tm = a.Payload?.TryCast<TokenMovePayload>();
                    if (tm != null && tm.MoveCount > 0 && life.TryGetValue(tm.OriginZoneId, out int owner))
                        Damage.Add(new Mark { Pos = i, Player = owner, Count = tm.MoveCount, Reason = a.ActionReason });
                    else if (tm != null && tm.MoveCount > 0 && a.ActionReason >= 10000 && a.ActionReason <= 10002 && aura.TryGetValue(tm.OriginZoneId, out int ao))
                        AuraDamage.Add(new Mark { Pos = i, Player = ao, Count = tm.MoveCount, Reason = a.ActionReason });
                }
                prevGs = false;
            }
            MoveStepsToPlayedCards(recs);
            MoveStepsAfterActions(recs);
            BuildStepInfos(recs);
            {
                int next = int.MaxValue;
                for (int i = Count - 1; i >= 0; i--)
                {
                    _nextGsAfter[i] = next;
                    try { var r = recs[i]; if (r != null && r.Action == null && r.GameState != null) next = i; } catch { }
                }
                _gsNewCards = new bool[Count];
                var cardIds = new HashSet<int>();
                int nNew = 0;
                for (int i = 0; i < Count; i++)
                {
                    try
                    {
                        var r = recs[i];
                        var cs = r != null && r.Action == null ? r.GameState?.CardsStatus : null;
                        if (cs == null) continue;
                        for (int k = 0; k < cs.Count; k++) { var c = cs[k]; if (c != null && cardIds.Add(c.ID)) _gsNewCards[i] = true; }
                        if (_gsNewCards[i]) nNew++;
                    }
                    catch { _gsNewCards[i] = true; }
                }
                if (Plugin.ReplayDebug.Value) Plugin.L.LogInfo($"[rc] {nNew} state records introduce new cards ({cardIds.Count} cards)");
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

        /// <summary>
        /// 基本動作和“選擇”：停点从动作开始挪到动作做完（同一组记录之后），停下时看到的就是结果。
        /// </summary>
        private static void MoveStepsAfterActions(Il2CppSystem.Collections.Generic.List<ReplayRecord> recs)
        {
            var list = Steps.ToList();
            var set = new HashSet<int>(list);
            for (int si = 0; si < list.Count; si++)
            {
                int st = list[si];
                if (_displayFrom.ContainsKey(st) || st >= Count) continue;
                var a = ActionAt(recs, st);
                if (a == null || a.Group == 0 || a.ActionType == 11 || a.ActionType == 205) continue;
                uint g = a.Group;
                bool basic = false, choose = a.ActionType == 303;
                int last = st;
                int limit = si + 1 < list.Count ? list[si + 1] : Count;
                for (int k = st; k < limit && k < st + 16; k++)
                {
                    ReplayRecord r;
                    try { r = recs[k]; } catch { break; }
                    if (r == null) break;
                    var b = r.Action;
                    if (b == null) { if (r.GameState != null) continue; break; }
                    bool log = b.ActionType == 1000 || b.ActionType == 1001;
                    if (b.Group != g && !(choose && log)) break;
                    if (b.ActionType == 5)
                    {
                        var mk = b.Payload?.TryCast<ShowMarkPayload>();
                        if (mk != null && mk.Type >= 1 && mk.Type <= 6) basic = true;
                    }
                    last = k;
                }
                if (!basic && !choose) continue;
                int e = last + 1;
                if (e >= limit || e == st) continue;
                set.Remove(st); set.Add(e);
                _displayFrom[e] = st;
            }
            Steps.Clear();
            Steps.AddRange(set.OrderBy(x => x));
        }

        // ------------------------------------------------------------------ 每一步的说明

        private class StepInfo
        {
            public int Src;       // 这一步对应的事件从哪条记录开始（打牌 = 宣言；基本動作 = 动作开始）
            public int Kind;      // 0 其它 1 使用卡牌 2 對應 3 基本動作 4 阶段 5 某张牌的效果 6 承受伤害 7 选择 8 女神能力 9 卡牌发动 10 卡牌结算完 11 再起 12 破棄 13 重組牌庫
            public int Player, Basic, Phase;
            public int Life1, Life2, Aura1, Aura2;
            public int DistBefore = -1, DistAfter = -1;   // 这一步前后的实际距离（局面同步记录里的 RealDistance）
            public string Card;   // 卡牌编号（显示时再翻译成卡名）
            public string Cover;  // 基本動作盖的牌
            public string Option; // 选择的选项
            public readonly List<string> Destroyed = new();   // 这一步里被破棄的付與牌
            public readonly List<string> Resurged = new();    // 这一步里再起的王牌
        }
        private static readonly List<StepInfo> StepInfos = new();
        private static readonly Dictionary<int, int> _cardOwner = new();
        private static readonly Dictionary<int, int> _zoneType = new();

        private static int Decrypt(int id)
        {
            if (id >= 0) return id;
            try { var enc = _rm.Encryptor; if (enc != null) return enc.DecryptCard(id); } catch { }
            return id;
        }

        private static string CardNum(int id)
        {
            try
            {
                id = Decrypt(id);
                var all = _rm.InitData?.AllCardsData;
                if (id > 0 && all != null && all.ContainsKey(id)) return all[id];
            }
            catch { }
            return null;
        }

        private static string OptionText(ActionMessage a)
        {
            try
            {
                var p = a.Payload?.TryCast<ChooseOptionPayload>();
                string t = DataParser.ParseEffectTextWithArray(a.ActionReason, p?.DescriptionArgs);
                if (string.IsNullOrEmpty(t)) return null;
                t = Art.CleanText(t).Replace("\n", " ").Trim();
                return t.Length > 24 ? t.Substring(0, 24) + "…" : t;
            }
            catch { return null; }
        }

        private static void BuildStepInfos(Il2CppSystem.Collections.Generic.List<ReplayRecord> recs)
        {
            StepInfos.Clear();
            _cardOwner.Clear(); _zoneType.Clear();
            try
            {
                var zs = _rm.InitData?.CardZones;
                if (zs != null)
                    for (int i = 0; i < zs.Count; i++)
                    {
                        var z = zs[i];
                        if (z == null) continue;
                        _zoneType[z.ID] = z.Type;
                        if (z.Cards != null) for (int c = 0; c < z.Cards.Count; c++) _cardOwner[Decrypt(z.Cards[c])] = z.PlayerId;
                    }
            }
            catch { }

            // 每条记录处理时“正在使用中”的牌（宣言时入栈，从使用区移走时出栈；對應会叠在上面）
            var curAt = new string[Count];
            var stack = new List<(int id, string num)>();
            for (int i = 0; i < Count; i++)
            {
                var a = ActionAt(recs, i);
                if (a != null && a.ActionType == 205)
                {
                    try { var cp = a.Payload?.TryCast<CardPayload>(); if (cp != null) stack.Add((cp.CardId, CardNum(cp.CardId))); } catch { }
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
                int src = _displayFrom.TryGetValue(st, out int from) ? from : st;
                info.Src = src;
                try
                {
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
                        for (int k = src; k < Count && k < src + 16 && g > 0; k++)
                        {
                            var b = ActionAt(recs, k);
                            if (b == null) continue;
                            if (b.Group != g) { if (b.ActionType == 1000 || b.ActionType == 1001) { info.Option ??= OptionText(b); } continue; }
                            if (player <= 0 && b.PlayerId > 0) player = b.PlayerId;
                            if (b.ActionType == 5)
                            {
                                var mk = b.Payload?.TryCast<ShowMarkPayload>();
                                if (mk != null && mk.Type >= 1 && mk.Type <= 6) { info.Kind = 3; info.Basic = mk.Type; }
                            }
                            else if (b.ActionType == 1 && b.ActionReason == 3)
                            {
                                var mv = b.Payload?.TryCast<CardMovePayload>();
                                if (mv?.CardIds != null && mv.CardIds.Count > 0) info.Cover = CardNum(mv.CardIds[0]) ?? "";
                            }
                        }
                        info.Player = player;
                        if (info.Kind == 0)
                        {
                            switch (a.ActionType)
                            {
                                case 301:
                                    var ad = a.Payload?.TryCast<AssignDamagePayload>();
                                    info.Kind = ad != null && ad.DamageReason == 10003 ? 13 : 6;
                                    info.Basic = ad?.DamageChoose ?? 0;
                                    break;
                                case 303: info.Kind = 7; break;
                                case 9: info.Kind = 8; break;
                                case 4:
                                    var rm = a.Payload?.TryCast<ShowMarkPayload>();
                                    if (rm != null) { info.Kind = 11; info.Card = CardNum(rm.Description); info.Player = _cardOwner.TryGetValue(rm.Description, out var ow) ? ow : 0; }
                                    break;
                                case 19:
                                    var sc = a.Payload?.TryCast<ShowCardPayload>();
                                    if (sc != null) { info.Kind = 9; info.Card = CardNum(sc.CardId); }
                                    break;
                                case 1 when a.ActionReason == 5:
                                    var mv = a.Payload?.TryCast<CardMovePayload>();
                                    if (mv?.CardIds != null && mv.CardIds.Count > 0)
                                    {
                                        info.Card = CardNum(mv.CardIds[0]);
                                        info.Kind = _zoneType.TryGetValue(mv.OriginZoneId, out var zt) && zt == 262 ? 12 : 10;
                                    }
                                    break;
                            }
                            if (info.Kind is 9 or 10 or 11 or 12 && info.Card == null) info.Kind = 0;
                        }
                        if (info.Kind == 0 && curAt[Math.Min(src, Count - 1)] != null) { info.Kind = 5; info.Card = curAt[Math.Min(src, Count - 1)]; }
                    }
                }
                catch { }
                StepInfos.Add(info);
            }

            // 每一步的事件范围 = [Src, 下一步的 Src)：伤害、破棄、再起都算到所在的那一步
            int StepOf(int pos)
            {
                int k = -1;
                for (int i = 0; i < StepInfos.Count && StepInfos[i].Src <= pos; i++) k = i;
                return k;
            }
            foreach (var m in Damage)
            {
                int k = StepOf(m.Pos); if (k < 0) continue;
                if (m.Player == 1) StepInfos[k].Life1 += m.Count; else StepInfos[k].Life2 += m.Count;
            }
            foreach (var m in ShuffleDamage)
            {
                int k = StepOf(m.Pos); if (k < 0) continue;
                if (m.Player == 1) StepInfos[k].Life1 += m.Count; else StepInfos[k].Life2 += m.Count;
            }
            foreach (var m in AuraDamage)
            {
                int k = StepOf(m.Pos); if (k < 0) continue;
                if (m.Player == 1) StepInfos[k].Aura1 += m.Count; else StepInfos[k].Aura2 += m.Count;
            }

            // 距离：每条记录处理完时最近一次局面同步的 RealDistance
            var distAt = new int[Count];
            var gsAt = new bool[Count];
            int dist = -1;
            for (int i = 0; i < Count; i++)
            {
                try
                {
                    var r = recs[i];
                    if (r != null && r.Action == null && r.GameState != null)
                    {
                        var bs = r.GameState.BoardStatus;
                        if (bs != null) { dist = bs.RealDistance; gsAt[i] = true; }
                    }
                }
                catch { }
                distAt[i] = dist;
            }
            for (int k = 0; k < StepInfos.Count; k++)
            {
                var inf = StepInfos[k];
                int end = k + 1 < StepInfos.Count ? StepInfos[k + 1].Src : Count;   // 事件范围 [Src, end)
                inf.DistBefore = inf.Src > 0 ? distAt[Math.Min(inf.Src, Count) - 1] : -1;
                inf.DistAfter = end > 0 ? distAt[Math.Min(end, Count) - 1] : -1;
                if (inf.Kind == 3)
                {
                    // 基本動作：取动作做完后的第一个局面同步
                    for (int i = Steps[k]; i < Math.Min(end, Count); i++) if (gsAt[i]) { inf.DistAfter = distAt[i]; break; }
                }
            }
            for (int i = 0; i < Count; i++)
            {
                var a = ActionAt(recs, i);
                if (a == null) continue;
                try
                {
                    if (a.ActionType == 1 && a.ActionReason != 14)
                    {
                        var mv = a.Payload?.TryCast<CardMovePayload>();
                        if (mv?.CardIds == null || mv.CardIds.Count == 0) continue;
                        if (!_zoneType.TryGetValue(mv.OriginZoneId, out var zo) || zo != 262) continue;
                        if (!_zoneType.TryGetValue(mv.TargetZoneId, out var zt) || zt < 259 || zt > 261) continue;
                        int k = StepOf(i); if (k < 0) continue;
                        string n = CardNum(mv.CardIds[0]);
                        if (n != null && !(StepInfos[k].Kind == 12 && StepInfos[k].Card == n)) StepInfos[k].Destroyed.Add(n);
                    }
                    else if (a.ActionType == 4 && a.ActionReason == 15)
                    {
                        var rm = a.Payload?.TryCast<ShowMarkPayload>();
                        int k = StepOf(i); if (rm == null || k < 0) continue;
                        string n = CardNum(rm.Description);
                        if (n != null && !(StepInfos[k].Kind == 11 && StepInfos[k].Card == n)) StepInfos[k].Resurged.Add(n);
                    }
                }
                catch { }
            }
        }

        private static readonly string[] BasicNames = { "", "前進", "後退", "裝付", "聚氣", "離脫", "基本動作" };

        private static string Side(int player) =>
            player is 1 or 2 ? (player == CurrentLocal ? "<color=#7fc0ff>我方</color>" : "<color=#ff8a80>對方</color>") : "";

        private static string Name(string num) => string.IsNullOrEmpty(num) ? "?" : Art.CardName(num);

        /// <summary>第 idx 步（从 0 开始）的说明文字（带颜色）。</summary>
        public static string StepText(int idx, bool withDamage = true)
        {
            if (idx < 0 || idx >= StepInfos.Count) return "";
            var s = StepInfos[idx];
            string who = Side(s.Player);
            string card = Name(s.Card);
            string t;
            switch (s.Kind)
            {
                case 1: t = $"{who} 使用「{card}」"; break;
                case 2: t = $"{who} <color=#d0a0ff>對應</color>「{card}」"; break;
                case 3:
                    t = $"{who} {BasicNames[s.Basic]}";
                    if ((s.Basic is 1 or 2 or 5) && s.DistAfter >= 0) t += $"<color=#ffe680>{s.DistAfter}</color>";
                    if (s.Cover != null)
                        t += ShowHand || s.Player == CurrentLocal || s.Cover.Length == 0
                            ? (s.Cover.Length > 0 ? $"（蓋「{Name(s.Cover)}」）" : "（蓋牌）") : "（蓋牌）";
                    break;
                case 4: t = s.Phase switch { 1 => "回合開始", 2 => $"{who}回合 開始階段", 4 => "結束階段", _ => "階段" }; break;
                case 5: t = $"「{card}」的效果"; break;
                case 6: t = $"{who} 承受傷害" + (s.Basic == 1 ? "（裝）" : s.Basic == 2 ? "（命）" : ""); break;
                case 13: t = $"{who} 重組牌庫"; break;
                case 7: t = s.Option != null ? $"{who} 選擇「{s.Option}」" : $"{who} 選擇"; break;
                case 8: t = $"{who} 女神能力"; break;
                case 9: t = $"「{card}」發動"; break;
                case 10: t = $"「{card}」結算完畢"; break;
                case 11: t = $"{who} 「{card}」<color=#ffd27f>再起</color>"; break;
                case 12: t = $"「{card}」<color=#c0c0c0>破棄</color>"; break;
                default: t = who.Length > 0 ? $"{who} 效果處理" : "效果處理"; break;
            }
            if (s.Kind != 3 && s.DistBefore >= 0 && s.DistAfter >= 0 && s.DistBefore != s.DistAfter)
                t += $" · 距離<color=#ffe680>{s.DistBefore}→{s.DistAfter}</color>";
            foreach (var n in s.Resurged) t += $" · 「{Name(n)}」<color=#ffd27f>再起</color>";
            foreach (var n in s.Destroyed) t += $" · 「{Name(n)}」<color=#c0c0c0>破棄</color>";
            if (withDamage)
            {
                bool p1 = CurrentLocal == 1;
                t += Dmg("對方", "#ffb4ac", "#ff4a3d", p1 ? s.Aura2 : s.Aura1, p1 ? s.Life2 : s.Life1);
                t += Dmg("我方", "#b4dcff", "#3d9bff", p1 ? s.Aura1 : s.Aura2, p1 ? s.Life1 : s.Life2);
            }
            return t;
        }

        /// <summary>伤害标注：裝伤颜色浅，命伤颜色深（加粗）。</summary>
        private static string Dmg(string who, string light, string deep, int aura, int life)
        {
            if (aura <= 0 && life <= 0) return "";
            var t = $"  <color={light}>{who}</color>";
            if (aura > 0) t += $"<color={light}>裝-{aura}</color>";
            if (life > 0) t += (aura > 0 ? " " : "") + $"<b><color={deep}>命-{life}</color></b>";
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
                File = name; ShowHand = showHand; ViewAs = viewAs;
                _reloadTarget = -1;
                StartFromMenu(Time.realtimeSinceStartup);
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
            try { StartFromMenu(now); }
            catch (Exception e) { AbortReload("载入失败：" + e.Message); }
        }

        /// <summary>
        /// 在主菜单开始播放 File。游戏只从“回放”页进入录像，看完点“回到主介面”时 MenuScene.RecoverScene 会关掉最上层的页面再打开主菜单；
        /// 最上层不是回放页（例如刚启动、页面栈是空的）时它会一直卡在 Loading 黑屏。所以先像点“回放”按钮那样打开回放页，再载入录像。
        /// </summary>
        private static void StartFromMenu(float now)
        {
            string page = MenuPageName();
            if (page == "ReplayPage") { LaunchFile(now); return; }
            try
            {
                var bm = Object.FindObjectOfType<BottomMenu>();
                if (bm == null) { Plugin.L.LogWarning($"[rc] no BottomMenu (page={page}), launching directly"); LaunchFile(now); return; }
                bm.EnterReplayPage();
            }
            catch (Exception e) { Plugin.L.LogWarning($"[rc] EnterReplayPage: {e.Message}"); LaunchFile(now); return; }
            _reloadStage = 4;
            _pageSince = -1f;
            _reloadDeadline = now + 5f;
        }

        private static float _pageSince = -1f;

        private static void ReloadWaitPage(float now)
        {
            if (MenuPageName() == "ReplayPage")
            {
                if (_pageSince < 0) { _pageSince = now; return; }
                if (now - _pageSince < 0.3f) return;     // 等打开页面的动画走完
            }
            else if (now < _reloadDeadline) return;
            else Plugin.L.LogWarning($"[rc] replay page did not open (page={MenuPageName()}), launching anyway");
            try { LaunchFile(now); }
            catch (Exception e) { AbortReload("载入失败：" + e.Message); }
        }

        private static void LaunchFile(float now)
        {
            LoadAndSwitch(File, ShowHand, ViewAs);
            _reloadStage = 2;
            _reloadDeadline = now + 40f;
        }

        private static string MenuPageName()
        {
            try { return MenuScene.Instance?.CurrentPageName ?? ""; } catch { return ""; }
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
                _seekFrames = 0; _seekRecs = 0; _skipGs = 0; _skipBanner = 0; _keptGs = 0; _stallPi = -1; PanelSeen.Clear(); SeekInstant.ResetStats(); _lastRecType = int.MinValue; RecStats.Clear();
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
            Plugin.L.LogInfo($"[rc] seek stats: {total:F2}s, {_seekFrames} frames ({_seekFrames / Math.Max(total, 0.001f):F0} fps), {_seekRecs} records, skipped {_skipGs} states (kept {_keptGs} with new cards) / {_skipBanner} banners, instant {SeekInstant.Completed} tweens in {SeekInstant.Rounds} rounds; panels: {string.Join(" ", PanelSeen.Select(kv => kv.Key + "x" + kv.Value))}; by type: {string.Join(" ", parts)}");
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

        // 把手 / 悬浮球：按下后移动超过几像素或按住超过 HoldSeconds 就算拖动；松开时没拖动才算点击（展开/收起）
        private static readonly PressDrag _grip = new();
        private static Vector2 _moveOffset;
        private static Texture2D _circle, _ring;
        // 位置用“锚点”记：把手的水平中心 + 控制条顶边（逻辑坐标）。悬浮球的中心就在锚点正下方 H/2 处，
        // 所以收起/展开时把手和球在同一个地方。球在屏幕右侧、往右展开放不下时，控制条往左展开，把手在右端。
        private static Vector2? _anchor;
        private static bool _gripRight, _sideDirty = true;
        private const float GripW = 24f, GripC = 12f, BallD = 48f;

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

            if (_anchor == null)
            {
                var parts = (Plugin.ReplayBarPos.Value ?? "").Split(',');
                if (parts.Length == 2 && float.TryParse(parts[0], out var px) && float.TryParse(parts[1], out var py)) _anchor = new Vector2(px, py);
                else _anchor = new Vector2((LW - W) / 2f + GripC, Plugin.ReplayBarTop.Value ? 4f : LH - H - 4f);
            }
            var a = _anchor.Value;
            var e = Event.current;

            if (_collapsed)
            {
                // 收起：悬浮球，按住拖动、点一下展开
                a.x = Mathf.Clamp(a.x, BallD / 2, Mathf.Max(BallD / 2, LW - BallD / 2));
                a.y = Mathf.Clamp(a.y, BallD / 2 - H / 2, Mathf.Max(BallD / 2 - H / 2, LH - BallD / 2 - H / 2));
                _anchor = a;
                var ball = Ui.R(a.x - BallD / 2, a.y + H / 2 - BallD / 2, BallD, BallD);
                BarRect = ball;
                DrawBall(ball, "回放", _grip.Down || ball.Contains(e.mousePosition));
                Grip(ball);
                return;
            }

            // 刚展开（或第一次显示）时决定把手在哪一端：往右放得下就在左端，否则在右端
            if (_sideDirty) { _gripRight = a.x - GripC + W > LW; _sideDirty = false; }
            a.x = _gripRight ? Mathf.Clamp(a.x, W - GripC, Mathf.Max(W - GripC, LW - GripC))
                             : Mathf.Clamp(a.x, GripC, Mathf.Max(GripC, LW - W + GripC));
            a.y = Mathf.Clamp(a.y, 0, Mathf.Max(0, LH - H));
            _anchor = a;
            float x = _gripRight ? a.x + GripC - W : a.x - GripC, y0 = a.y;
            float padL = _gripRight ? 8f : GripW + 6f, padR = _gripRight ? GripW + 6f : 8f;
            BarRect = Ui.R(x, y0, W, H);
            Panel.Backdrop(BarRect);

            // 把手：按住拖动，点一下收起成悬浮球
            float gx0 = _gripRight ? x + W - GripW : x;
            var grip = Ui.R(gx0, y0, GripW, H);
            bool gripHover = grip.Contains(e.mousePosition);
            Art.Fill(grip, new Color(1, 1, 1, _grip.Dragging ? 0.3f : gripHover ? 0.2f : 0.12f));
            // 2×4 的小圆点，一看就知道能拖
            for (int gx = 0; gx < 2; gx++)
                for (int gy = 0; gy < 4; gy++)
                    Art.Fill(Ui.R(gx0 + 8 + gx * 6, y0 + H / 2 - 13 + gy * 7, 3, 3), new Color(1, 1, 1, 0.75f));
            Ui.Text(Ui.R(gx0, y0 + H - 22, GripW, 18), _gripRight ? "▶" : "◀", 11, TextAnchor.MiddleCenter);
            Grip(grip);

            float y = y0 + 6, cx = x + padL;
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
            Ui.Text(Ui.R(cx, y, x + W - cx - padR, bh), info, 14);

            // 当前这一步是什么
            int cur = StepAt(pos) - 1;
            if (!busy && cur >= 0)
                Ui.Text(Ui.R(x + padL, y + bh + 38, W - padL - padR, 22), $"<color=#ffe680>步 {cur + 1}</color>　{StepText(cur)}", 14);

            var track = Ui.R(x + padL, y + bh + 6, W - padL - padR, 28);
            DrawTrack(track, pos, busy);
            DrawTurnList(track, pos, busy);
        }

        private static void Grip(Rect hit)
        {
            var e = Event.current;
            bool wasDown = _grip.Down;
            var r = _grip.Handle(hit);
            if (!wasDown && _grip.Down) _moveOffset = _grip.Start / Ui.U - _anchor.Value;
            if (_grip.Dragging) _anchor = e.mousePosition / Ui.U - _moveOffset;
            if (r == PressDrag.Result.DragEnd) Plugin.ReplayBarPos.Value = $"{_anchor.Value.x:F0},{_anchor.Value.y:F0}";
            else if (r == PressDrag.Result.Click) { _collapsed = !_collapsed; if (!_collapsed) _sideDirty = true; }
        }

        /// <summary>悬浮球：深色圆底 + 金色圆环 + 文字（回放控制条等共用）。</summary>
        public static void DrawBall(Rect ball, string label, bool hot)
        {
            var old = GUI.color;
            GUI.color = new Color(0.08f, 0.08f, 0.1f, hot ? 0.95f : 0.82f);
            GUI.DrawTexture(ball, Circle());
            GUI.color = new Color(1f, 0.9f, 0.5f, hot ? 1f : 0.85f);
            var ring = new Rect(ball.x + 3 * Ui.U, ball.y + 3 * Ui.U, ball.width - 6 * Ui.U, ball.height - 6 * Ui.U);
            GUI.DrawTexture(ring, Ring());
            GUI.color = old;
            Ui.Text(ball, label, 14, TextAnchor.MiddleCenter, true);
        }

        /// <summary>悬浮球用的圆形 / 圆环贴图（抗锯齿边缘）。</summary>
        private static Texture2D Circle() => _circle != null ? _circle : (_circle = MakeDisc(0f));
        private static Texture2D Ring() => _ring != null ? _ring : (_ring = MakeDisc(0.86f));

        private static Texture2D MakeDisc(float inner)
        {
            const int N = 96;
            var tex = new Texture2D(N, N, TextureFormat.RGBA32, false) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            tex.hideFlags = HideFlags.HideAndDontSave;
            float c = (N - 1) / 2f, R = N / 2f - 1f, Ri = R * inner;
            for (int yy = 0; yy < N; yy++)
                for (int xx = 0; xx < N; xx++)
                {
                    float d = Mathf.Sqrt((xx - c) * (xx - c) + (yy - c) * (yy - c));
                    float a = Mathf.Clamp01(R - d + 0.5f);
                    if (inner > 0) a *= Mathf.Clamp01(d - Ri + 0.5f);
                    tex.SetPixel(xx, yy, new Color(1, 1, 1, a));
                }
            tex.Apply();
            return tex;
        }

        // ------------------------------------------------------------------ 进度条悬浮：该回合的步骤列表

        public static Rect PopupRect;
        private static int _listTurn = -2;       // 正在显示的回合在 TurnStarts 里的下标（-1 = 第一回合之前）
        public static Rect ListBridge => _listBridge;
        private static Rect _listBridge;         // 进度条和列表之间的区域：鼠标经过这里列表不关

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
            bool overList = _listTurn > -2 && (PopupRect.Contains(mp) || _listBridge.Contains(mp));
            if (_dragging) { _listTurn = -2; PopupRect = default; _listBridge = default; return; }
            if (overTrack)
            {
                int at = Mathf.RoundToInt((mp.x - track.x) / track.width * n);
                _listTurn = TurnIndexAt(at);
            }
            if (!overTrack && !overList) { _listTurn = -2; PopupRect = default; _listBridge = default; return; }

            int lo = _listTurn < 0 ? 0 : TurnStarts[_listTurn];
            int hi = _listTurn + 1 < TurnStarts.Count ? TurnStarts[_listTurn + 1] : int.MaxValue;
            var rows = new List<int>();
            for (int i = 0; i < Steps.Count; i++) if (Steps[i] >= lo && Steps[i] < hi) rows.Add(i);
            if (rows.Count == 0) { PopupRect = default; return; }

            const float rowH = 24f, colW = 400f, pad = 8f, headH = 26f;
            float barBottom = BarRect.yMax / Ui.U, barTop = BarRect.y / Ui.U;
            bool below = barTop + (BarRect.height / Ui.U) / 2 < Ui.LH / 2;
            float room = (below ? Ui.LH - barBottom : barTop) - 2 * pad - headH - 6;
            int perCol = Math.Max(4, (int)(room / rowH));
            int cols = Math.Min(3, (rows.Count + perCol - 1) / perCol);
            int shown = Math.Min(rows.Count, perCol * cols);
            int inCol = (shown + cols - 1) / cols;
            float w = colW * cols + 2 * pad, h = headH + inCol * rowH + 2 * pad;
            float lx = Mathf.Clamp(mp.x / Ui.U - (overTrack ? w / 2 : 0), 0, Ui.LW - w);
            if (!overTrack && PopupRect.width > 0) lx = PopupRect.x / Ui.U;
            float ly = below ? barBottom + 2 : barTop - h - 2;
            PopupRect = Ui.R(lx, ly, w, h);
            // 进度条到列表之间（控制条下半部分）也算在列表里
            float ty = track.y / Ui.U, tb = track.yMax / Ui.U;
            _listBridge = below ? Ui.R(lx, tb - 2, w, ly - tb + 4) : Ui.R(lx, ly + h - 2, w, ty - (ly + h) + 4);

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

            // 命伤（含重組牌庫扣的命）：对手在上半，自己在下半；高度 ∝ 伤害量
            foreach (var m in Damage.Concat(ShuffleDamage))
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
