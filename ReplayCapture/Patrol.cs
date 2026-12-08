using System;
using System.Collections.Generic;
using Il2CppCysharp.Threading.Tasks;
using Il2CppFuruyoni.Core.Data.Messages;
using Il2CppFuruyoniNetwork;
using Il2CppFuruyoniUI;
using Il2CppFuruyoniUI.MenuGroup;
using UnityEngine;
using Object = UnityEngine.Object;

namespace FuruyoniReplayCapture
{
    /// <summary>
    /// 自动巡房：主菜单 → 绚烂竞演 → 房间列表 → 选一个可观战的房间 → 观战(A方视角)
    /// → [Patches 负责结束时保存并返回主菜单] → 循环。
    /// 每秒根据当前界面状态决定下一步，任何一步卡住都会超时恢复。
    /// </summary>
    internal static class Patrol
    {
        public static bool Enabled;
        public static bool InGame => Enabled && _inGameSince > 0;
        public static string Status = "";
        public static int SavedCount;

        private const float FreshListSeconds = 6f;   // 刷新后多久内的列表算“新鲜”
        private const float JoinTimeout = 25f;       // 点观战后多久没进入观战界面算失败
        private const float WatchRoomTimeout = 40f;  // 观战房间界面停留多久算卡住
        private const float NotMenuTimeout = 90f;    // 不在主菜单也不在观战，超过多久强制返回
        private const float FailedCooldown = 120f;   // 失败的房间多久后可再试
        private const float DoneCooldown = 300f;     // 已保存的房间多久后可再试（同房间再战）

        private static float _busyUntil;
        private static float _lastRefresh = -999f;
        private static bool _noCandidates;
        private static float _joiningSince;
        private static float _watchRoomSeen;
        private static bool _clickedView;
        private static float _notMenuSince;
        private static float _navStartedAt = -999f;
        private static float _lastBattleModeClick = -999f; // 避免反复触发 StartNewServer
        private static float _inGameSince;                  // 点了观看视角的时间；>0 表示观战中
        private static float _lastWatchClick = -999f;
        private static string _currentName = "";
        private const float NoDataTimeout = 60f;            // 点观看视角后多久收不到数据算失败
        private const float MinWatchInterval = 15f;         // 两次点“观战”的最短间隔
        private static ulong _currentLobby;
        public static ulong CurrentLobby => _currentLobby;
        private static readonly Dictionary<ulong, float> Skip = new();   // lobbyId -> 可再试的时间

        private static float Now => Time.realtimeSinceStartup;

        // ------------------------------------------------------------------ 单场：录像采集页右键一场比赛 → 进房间观战
        // 直接用房间号加入（和房间列表“观战”按钮 RoomList.OnWatchMatch 做的一样：RequestJoinAudience → 打开 WatchRoom），
        // 不经过绚烂竞演 / 房间列表页面；之后的观战、结束时自动保存并返回主菜单都和巡房相同。
        private static ulong _onceLobby;
        private static RoomInfo _onceRoom;
        private static bool _onceHadBg;          // 进房前这场在后台观战（已停掉；进房失败时重新开始后台观战）
        private static int _onceMiss;
        private static int _onceSide = 1;        // 观看哪一方的视角：1 = A 方（左 / 房主），2 = B 方
        private static int _direct;              // 0 = 还没开始，3 = 已启动联机服务（稍等再申请），1 = 已申请加入（等结果），2 = 已打开观战房间界面
        private static UniTask<AudienceLobbyInfo> _joinTask;
        private static float _directSince, _roomShownAt = -1f;
        public static bool Once => _onceLobby != 0;
        public static ulong OnceLobby => _onceLobby;
        public static string Notice = "";
        public static float NoticeAt = -999f;

        private static void Note(string msg) { Notice = msg; NoticeAt = Now; Plugin.L.LogInfo($"[watch] {msg}"); }

        /// <summary>进入房间观战这一场。返回 null 表示已开始，否则是不能开始的原因。</summary>
        private static bool _leaving;            // 正在离开当前画面（看录像 / 观战另一场），回到主菜单后再进房
        private static float _leavingSince;
        private static RoomInfo _resumeBg;       // 回到主菜单后要恢复后台观战的房间
        private static float _resumeAt;

        /// <summary>
        /// 对战场景（"Game"：自己打的对局、看录像、观战都是它）是否已载入。
        /// 注意不能用 MenuScene 是否启用来判断：从房间列表进入观战时菜单场景一直是启用的。
        /// </summary>
        public static bool InBattle()
        {
            try { return UnityEngine.SceneManagement.SceneManager.GetSceneByName("Game").isLoaded; } catch { return true; }
        }

        private static bool InMenu() => !InBattle();

        /// <summary>当前画面上正在观战的房间（没有 = 0）。</summary>
        private static ulong ScreenLobby()
        {
            if (_currentLobby != 0) return _currentLobby;
            try { return FuruyoniClient.Lobby?.CurrentRoom?.LobbyId ?? 0; } catch { return 0; }
        }

        /// <summary>
        /// 进入房间观战这一场。可以在主菜单、看录像、观战另一场时调用：不在主菜单就先像“设定 → 返回”那样退出当前画面，回到主菜单再进房。
        /// 返回 null 表示已开始，否则是不能开始的原因。
        /// </summary>
        public static string WatchNow(RoomInfo r, int side = 1)
        {
            if (r == null) return "房间信息无效";
            if (ReplayControl.Busy) return "录像正在载入，请稍等";
            if (Once && _onceLobby == r.LobbyId) return "正在进入这场比赛的房间";
            bool inMenu = InMenu();
            bool spectating = false;
            if (!inMenu)
            {
                // 只认游戏自己的“观众”状态（和我们的观战状态），绝不能把自己正在打的对局当成观战退出
                try { spectating = InGame || Patches.EndHandling || (FuruyoniClient.Lobby != null && FuruyoniClient.Lobby.IsAudience); } catch { }
                if (!spectating && !ReplayControl.Active) return "正在对局中（或画面还没准备好），请先回到主菜单";
                if (spectating && ScreenLobby() == r.LobbyId) return "已经在观战这场比赛";
            }

            // 正在看的那一场如果是从后台观战转过来的，离开后交回后台继续采集（与中途退出同样处理）
            if (Once && _onceHadBg && _onceRoom != null && _onceLobby != r.LobbyId) { _resumeBg = _onceRoom; _resumeAt = Now + 1f; }

            _onceHadBg = MultiWatch.IsBusyLobby(r.LobbyId);
            // 后台观战和屏幕观战用的是同一个房主连接，不能同时进行：先停掉后台的（屏幕观战进房后会收到完整记录）
            if (_onceHadBg) MultiWatch.StopDiscard(r.LobbyId, handOver: true);
            _onceLobby = r.LobbyId;
            _onceRoom = r;
            _onceSide = side == 2 ? 2 : 1;
            _onceMiss = 0;
            Skip.Remove(r.LobbyId);
            _lastWatchClick = -999f;
            _currentLobby = 0;
            Enabled = true;
            ResetTransient();
            _busyUntil = Now + (_onceHadBg ? 2f : 0f);   // 等后台连接退出大厅
            Status = "进入房间";
            if (!inMenu)
            {
                _leaving = true; _leavingSince = Now;
                // 上一场已经结束、正在自动保存的话，等它保存完自己返回；否则直接返回主菜单（不保存）
                if (!Patches.EndHandling) Patches.ReturnFromGame();
            }
            Note($"正在进入房间观战：{r.Name1} vs {r.Name2}" + (_onceHadBg ? "（已转为屏幕观战，结束时保存一份录像）" : ""));
            return null;
        }

        private static void ResumeBackground()
        {
            if (_resumeBg == null || Now < _resumeAt || Patches.EndHandling) return;
            if (!InMenu())
            {
                if (Now - _resumeAt > 60f) { Plugin.L.LogWarning($"[watch] gave up resuming background watch of {_resumeBg.LobbyId}"); _resumeBg = null; }
                return;
            }
            var r = _resumeBg;
            _resumeBg = null;
            if (MultiWatch.IsBusyLobby(r.LobbyId)) return;
            // 用扫描到的最新房间信息（比赛可能已经结束了）
            if (LobbyScanner.Rooms.TryGetValue(r.LobbyId, out var fresh) && fresh != null) r = fresh;
            if (!MultiWatch.CanWatch(r)) { Note("这场比赛已经不能观战了，没有恢复后台观战"); return; }
            MultiWatch.StartManual(r);
            Note($"已恢复后台观战：{r.Name1} vs {r.Name2}");
        }

        /// <summary>右键进房时用选定的一方视角，巡房一律 A 方。</summary>
        private static void ViewSide(WatchRoom wr)
        {
            if (Once && _onceSide == 2) wr.ViewSideB();
            else wr.ViewSideA();
        }

        private static void AbortOnce(string why)
        {
            var room = _onceRoom;
            bool restore = _onceHadBg;
            _onceLobby = 0; _onceRoom = null; _onceHadBg = false;
            _currentLobby = 0; _leaving = false;
            Enabled = false;
            ResetTransient();
            Status = "";
            if (restore && room != null) { _resumeBg = room; _resumeAt = Now; why += "，回到主菜单后恢复后台观战"; }
            Note("进入房间失败：" + why);
        }

        public static void Toggle()
        {
            Enabled = !Enabled;
            ResetTransient();
            Status = Enabled ? "启动中" : "已关闭";
            // 开启时如果已经在观战（手动进入的对局），接管为“观战中”，避免在对局里乱导航
            try
            {
                var wr = Object.FindObjectOfType<WatchRoom>();
                bool inWatchRoom = wr != null && wr.Visibility;
                if (Enabled && !inWatchRoom && FuruyoniClient.Lobby != null && FuruyoniClient.Lobby.IsAudience)
                {
                    Plugin.L.LogInfo("Already spectating, adopting current game.");
                    _inGameSince = Now;
                }
            }
            catch (Exception e) { Plugin.L.LogWarning($"Adopt check failed: {e.Message}"); }
            Plugin.L.LogInfo($"Patrol {(Enabled ? "ENABLED" : "DISABLED")}");
        }

        private static void ResetTransient()
        {
            _busyUntil = 0; _lastRefresh = -999f; _noCandidates = false; _joiningSince = 0;
            _watchRoomSeen = 0; _clickedView = false; _notMenuSince = 0; _navStartedAt = -999f;
            _inGameSince = 0; _loggedDataFlow = false;
            _direct = 0; _roomShownAt = -1f;
        }

        /// <summary>每帧：右键进房间时尽快推进（申请加入的结果、观战房间界面出来后立即选视角），不用等每秒一次的 Tick。</summary>
        public static void Frame()
        {
            if (!Once || _leaving || Patches.EndHandling || _inGameSince > 0) return;
            float now = Now;
            try
            {
                if (_direct == 0)
                {
                    if (now < _busyUntil || !InMenu() || Object.FindObjectOfType<MenuPage>() == null) return;
                    // 和点“绚烂竞演”时一样先启动联机用的本地服务（MenuPage.OnBattleOnlineMode → StartNewServer(2)），
                    // 否则加入请求发不出去，游戏会提示“加入失败”
                    var client = FuruyoniClient.Instance;
                    if (client == null) { AbortOnce("联机模块还没准备好"); return; }
                    client.StartNewServer((GameNetworkType)2);
                    _direct = 3;
                    _directSince = now;
                    Status = "进入房间";
                    return;
                }
                if (_direct == 3)
                {
                    if (now - _directSince < 0.5f) return;
                    StartDirectJoin(now);
                    return;
                }
                if (_direct == 1)
                {
                    var st = _joinTask.Status;
                    if (st == UniTaskStatus.Pending)
                    {
                        if (now - _directSince > JoinTimeout) AbortOnce("加入房间超时");
                        return;
                    }
                    if (st != UniTaskStatus.Succeeded) { AbortOnce(st == UniTaskStatus.Canceled ? "加入房间被取消" : "加入房间失败"); return; }
                    var info = _joinTask.GetAwaiter().GetResult();
                    if (info == null) { AbortOnce("房间不允许观战（可能已经结束）"); return; }
                    _direct = 2;
                    _directSince = now;
                    Plugin.L.LogInfo($"[watch] joined lobby {_onceLobby} as audience after {now - _joiningSince:F1}s, opening WatchRoom");
                    MenuScene.UIManager.OpenPanel("WatchRoom", new Il2CppNekonabe.Framework.UI.IUIArgs(info.Pointer), false).Forget();
                    return;
                }
                // _direct == 2：观战房间界面拿到房间信息后马上选 A 方视角
                var wr = Object.FindObjectOfType<WatchRoom>();
                if (wr == null || !wr.Visibility || wr._audienceSnapInfo == null)
                {
                    if (now - _directSince > WatchRoomTimeout) AbortOnce("观战房间界面没有打开");
                    return;
                }
                if (_roomShownAt < 0) { _roomShownAt = now; return; }
                if (now - _roomShownAt < 0.3f) return;
                Status = "entering game view";
                Plugin.L.LogInfo($"[watch] WatchRoom ready, viewing side {(_onceSide == 2 ? "B" : "A")} of lobby {_onceLobby}");
                _clickedView = true;
                _watchRoomSeen = _roomShownAt;
                _inGameSince = now;
                _joiningSince = 0;
                ViewSide(wr);
                _busyUntil = now + 3f;
            }
            catch (Exception e) { AbortOnce("进入房间出错：" + e.Message); Plugin.L.LogWarning($"[watch] direct join: {e}"); }
        }

        private static void StartDirectJoin(float now)
        {
            var lobby = FuruyoniClient.Lobby;
            if (lobby == null) { AbortOnce("还没有连接到大厅"); return; }
            var msg = new JoinRoomMessage();
            msg.LobbyId = _onceLobby;
            _currentLobby = _onceLobby;
            _currentName = _onceRoom != null ? $"{_onceRoom.Name1} vs {_onceRoom.Name2}" : _onceLobby.ToString();
            Skip[_onceLobby] = now + FailedCooldown;
            _lastWatchClick = now;
            _joiningSince = now;
            _directSince = now;
            _direct = 1;
            Status = "joining " + _currentName;
            Plugin.L.LogInfo($"[watch] direct join lobby {_onceLobby}: {_currentName}");
            _joinTask = lobby.RequestJoinAudience(msg);
        }

        private static bool _loggedDataFlow;

        /// <summary>Patches 在观战结束（保存完成）时调用。</summary>
        /// <param name="userLeft">用户自己点“返回”中途退出（比赛还没结束）。</param>
        public static void OnSpectateFinished(bool saved, bool userLeft = false)
        {
            if (saved) SavedCount++;
            // 已经在去下一场的路上：这是上一场的收尾（保存完返回），不影响下一场
            if (_leaving) return;
            if (_currentLobby != 0) Skip[_currentLobby] = Now + DoneCooldown;
            _currentLobby = 0;
            ResetTransient();
            if (Once)
            {
                var room = _onceRoom;
                bool hadBg = _onceHadBg;
                _onceLobby = 0; _onceRoom = null; _onceHadBg = false;
                Enabled = false; Status = "";
                if (userLeft && hadBg && room != null)
                {
                    // 进房前在后台观战的：中途退出后回到后台继续采集（会重新收到完整记录，结束时保存一份）
                    _resumeBg = room; _resumeAt = Now + 2f;
                    Note("已退出观战，回到主菜单后恢复后台观战");
                }
                else Note(saved ? "观战结束，录像已保存" : "已退出观战");
            }
            _busyUntil = Now + 8f; // 等场景切回主菜单
        }

        public static void Tick()
        {
            ResumeBackground();
            if (!Enabled || Now < _busyUntil || Patches.EndHandling) return;
            if (_leaving)
            {
                // 等退回主菜单
                if (!InMenu())
                {
                    Status = "返回主菜单";
                    if (Now - _leavingSince > 40f) AbortOnce("退出当前画面超时");
                    return;
                }
                _leaving = false;
                _busyUntil = Now + 1f;
                return;
            }
            try { Step(); }
            catch (Exception e) { Plugin.L.LogError($"Patrol step failed: {e}"); _busyUntil = Now + 5f; }
        }

        private static void Step()
        {
            float now = Now;

            // ---------- 已点了观看视角：观战中，绝不做任何导航 ----------
            // 注意：进入对局后主菜单场景只是被隐藏，MenuPage 依然存在，不能用它判断是否在对局。
            // 只有 OnSpectateFinished（正常结束/卡死处理完）才会退出这个状态。
            if (_inGameSince > 0)
            {
                bool gotRecords = Patches.LastRecordTime >= _inGameSince;
                if (!gotRecords)
                {
                    Status = $"waiting for game data ({now - _inGameSince:F0}s)";
                    if (now - _inGameSince > NoDataTimeout)
                    {
                        Plugin.L.LogWarning($"No game data from lobby {_currentLobby} after {NoDataTimeout}s, leaving.");
                        Skip[_currentLobby] = now + FailedCooldown;
                        var wr = Object.FindObjectOfType<WatchRoom>();
                        if (wr != null && wr.Visibility)
                        {
                            // 还停在观战房间界面，没进对局：直接退回房间列表
                            _currentLobby = 0;
                            ResetTransient();
                            wr.OnBack();
                            _busyUntil = now + 4f;
                            if (Once) AbortOnce("一直收不到对局数据");
                        }
                        else Patches.ForceEndSpectate(false);
                    }
                    return;
                }
                if (!_loggedDataFlow)
                {
                    _loggedDataFlow = true;
                    Plugin.L.LogInfo($"Game data flowing for lobby {_currentLobby}. IsAudience={FuruyoniClient.Lobby?.IsAudience}");
                }
                float idle = now - Patches.LastRecordTime;
                Status = $"watching {_currentName} (last record {idle:F0}s ago)";
                if (idle > Plugin.StallSeconds.Value)
                {
                    Plugin.L.LogWarning($"No records for {idle:F0}s, treating game as stalled.");
                    Patches.ForceEndSpectate(Plugin.SavePartialOnStall.Value);
                }
                return;
            }

            var menu = Object.FindObjectOfType<MenuPage>();
            if (menu == null)
            {
                if (_notMenuSince == 0) _notMenuSince = now;
                Status = $"waiting for scene ({now - _notMenuSince:F0}s)";
                if (now - _notMenuSince > NotMenuTimeout)
                {
                    Plugin.L.LogWarning("Stuck outside menu, forcing return.");
                    _notMenuSince = 0;
                    Patches.ReturnFromGame();
                    _busyUntil = now + 10f;
                }
                return;
            }
            _notMenuSince = 0;

            // ---------- 观战房间界面：选择视角 ----------
            var watchRoom = Object.FindObjectOfType<WatchRoom>();
            if (watchRoom != null && watchRoom.Visibility)
            {
                _joiningSince = 0;
                if (_watchRoomSeen == 0) _watchRoomSeen = now;
                if (!_clickedView && now - _watchRoomSeen > 2f)
                {
                    Status = "entering game view";
                    Plugin.L.LogInfo($"WatchRoom shown, viewing side {(Once && _onceSide == 2 ? "B" : "A")} of lobby {_currentLobby}.");
                    _clickedView = true;
                    _inGameSince = now;
                    ViewSide(watchRoom);
                    _busyUntil = now + 3f;
                }
                else if (now - _watchRoomSeen > WatchRoomTimeout)
                {
                    Plugin.L.LogWarning($"WatchRoom stuck, backing out of lobby {_currentLobby}.");
                    MarkFailed();
                    _watchRoomSeen = 0; _clickedView = false;
                    watchRoom.OnBack();
                    _busyUntil = now + 4f;
                }
                return;
            }
            _watchRoomSeen = 0; _clickedView = false;

            // ---------- 右键进房间：直接加入，由 Frame 推进，不走房间列表 ----------
            if (Once) return;

            // ---------- 刚点了观战，等待结果 ----------
            if (_joiningSince > 0)
            {
                if (now - _joiningSince < JoinTimeout) { Status = "joining..."; return; }
                Plugin.L.LogWarning($"Join lobby {_currentLobby} timed out.");
                MarkFailed();
                _joiningSince = 0;
            }

            // ---------- 导航到房间列表 ----------
            var roomList = Object.FindObjectOfType<RoomList>();
            if (roomList == null || !roomList.Visibility)
            {
                NavigateToRoomList(menu, now);
                return;
            }
            _navStartedAt = -999f;

            // ---------- 房间列表：刷新 / 选房 ----------
            bool fresh = now - _lastRefresh < FreshListSeconds;
            if (!fresh)
            {
                if (_noCandidates && now - _lastRefresh < Plugin.RefreshSeconds.Value)
                {
                    Status = $"no spectatable rooms, refresh in {Plugin.RefreshSeconds.Value - (now - _lastRefresh):F0}s";
                    return;
                }
                Status = "refreshing room list";
                roomList.OnClickRefresh();
                _lastRefresh = now;
                _busyUntil = now + 3f;
                return;
            }

            var pick = PickRoom(roomList);
            if (pick == null && Once)
            {
                // 刷新两次都没在列表里找到：多半已经结束或不允许观战了
                if (++_onceMiss >= 2) AbortOnce("房间列表里找不到这场比赛（可能已经结束）");
                else _lastRefresh = -999f;
                return;
            }
            if (pick == null) { _noCandidates = true; Status = "no spectatable rooms"; return; }
            if (now - _lastWatchClick < MinWatchInterval) { Status = "throttling"; return; }

            _noCandidates = false;
            _currentLobby = pick.LobbyId;
            _currentName = $"{pick.PlayerName} vs {pick.PlayerName2}";
            _lastWatchClick = now;
            // 先占位冷却，任何情况下都不会在短时间内重复进同一房间
            Skip[pick.LobbyId] = now + FailedCooldown;
            Status = $"joining {pick.PlayerName} vs {pick.PlayerName2}";
            Plugin.L.LogInfo($"Watching lobby {pick.LobbyId}: {pick.PlayerName} vs {pick.PlayerName2} (status {pick.Status})");
            _joiningSince = now;
            roomList.OnWatchMatch(pick.LobbyId);
            _busyUntil = now + 2f;
        }

        private static void NavigateToRoomList(MenuPage menu, float now)
        {
            if (_navStartedAt < 0 || now - _navStartedAt > 20f) _navStartedAt = now;
            float t = now - _navStartedAt;
            // 反汇编确认：OnBattleOnlineMode 把 currentIndex 设为 1（主菜单为 0）；
            // showSubMenu 只在打开房间列表等子面板后才为 true。
            if (menu.currentIndex == 0)
            {
                if (now - _lastBattleModeClick < 10f) { Status = "waiting 绚烂竞演"; return; }
                _lastBattleModeClick = now;
                Status = "opening 绚烂竞演";
                Plugin.L.LogInfo($"Nav: battle online mode (index={menu.currentIndex})");
                menu.OnClickBattleOnlineMode();
                _busyUntil = now + 3f;
            }
            else
            {
                Status = "opening room list";
                Plugin.L.LogInfo($"Nav: room list (index={menu.currentIndex}, sub={menu.showSubMenu}, panel={menu.currentPanelName}, t={t:F0}s)");
                menu.OnClickRoomList();
                _lastRefresh = now - FreshListSeconds + 3f; // 列表打开时会自动刷新，3 秒后可读
                _busyUntil = now + 4f;
            }
        }

        private static SimpleLobbyInfo PickRoom(RoomList roomList)
        {
            var rooms = roomList._cachedRooms;
            if (rooms == null) return null;
            float now = Now;
            SimpleLobbyInfo best = null;
            if (Once)
            {
                for (int i = 0; i < rooms.Count; i++)
                {
                    var r = rooms[i];
                    if (r != null && r.LobbyId == _onceLobby && r.SpectatingLimit != 0 && r.Status >= 2) return r;
                }
                return null;
            }
            for (int i = 0; i < rooms.Count; i++)
            {
                var r = rooms[i];
                if (r == null) continue;
                // 与游戏中“观战”按钮出现的条件相同：允许观战 且 状态 >= BeforeStart(2)
                if (r.SpectatingLimit == 0 || r.Status < 2) continue;
                if (r.Status == 2 && !Plugin.WatchBeforeStart.Value) continue;
                if (Skip.TryGetValue(r.LobbyId, out var until) && now < until) continue;
                if (MultiWatch.IsBusyLobby(r.LobbyId)) continue; // 后台已经在看
                if (!Filters.Match(LobbyScanner.FromSimple(r))) continue;
                if (best == null || r.Status > best.Status) best = r; // 优先已经开打的(3)
            }
            return best;
        }

        private static void MarkFailed()
        {
            if (_currentLobby != 0) Skip[_currentLobby] = Now + FailedCooldown;
            _currentLobby = 0;
            if (Once) AbortOnce("加入房间超时");
        }
    }
}
