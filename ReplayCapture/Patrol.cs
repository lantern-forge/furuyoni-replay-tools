using System;
using System.Collections.Generic;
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
        }

        private static bool _loggedDataFlow;

        /// <summary>Patches 在观战结束（保存完成）时调用。</summary>
        public static void OnSpectateFinished(bool saved)
        {
            if (saved) SavedCount++;
            if (_currentLobby != 0) Skip[_currentLobby] = Now + DoneCooldown;
            _currentLobby = 0;
            ResetTransient();
            _busyUntil = Now + 8f; // 等场景切回主菜单
        }

        public static void Tick()
        {
            if (!Enabled || Now < _busyUntil || Patches.EndHandling) return;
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
                    Plugin.L.LogInfo($"WatchRoom shown, viewing side A of lobby {_currentLobby}.");
                    _clickedView = true;
                    _inGameSince = now;
                    watchRoom.ViewSideA();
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
        }
    }
}
