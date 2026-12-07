using System;
using HarmonyLib;
using Il2CppFuruyoniNetwork;
using Il2CppFuruyoniNetwork.Client;
using Il2CppFuruyoniReplay;
using UnityEngine;

namespace FuruyoniReplayCapture
{
    /// <summary>
    /// 观战结束流程（由反汇编确认）：
    ///   LobbyComponent.OnReceiveAudienceRecords(msg)
    ///     -> ReplayManager.AddRecords(msg.Records)
    ///     -> if (msg.IsEnd) { StopAudienceGame(); ReplayManager.SetReplayKey(msg.ReplayKey); ... }
    /// 之后游戏停在对局画面，不弹结算界面。
    /// 菜单里的“保存录像”= ReplayManager.SaveReplay(FuruyoniClient.GetEncryptorKey(), true)
    /// 菜单里的“返回”    = FuruyoniClient.GameAction.CloseGame(0, -1, true)
    /// </summary>
    internal static class Patches
    {
        /// <summary>观战已结束、正在等待自动保存/返回。</summary>
        public static bool EndHandling;
        /// <summary>最近一次收到观战记录的时间（realtimeSinceStartup）。</summary>
        public static float LastRecordTime;

        private static bool _inAudienceRecords;
        private static bool _endedInThisMessage;
        private static bool _awaitingSave;      // 观战已结束、还没保存
        private static int _endCount;           // 用来作废过期的定时任务

        [HarmonyPrefix]
        [HarmonyPatch(typeof(LobbyComponent), "OnReceiveAudienceRecords")]
        private static void OnReceiveAudienceRecords_Prefix()
        {
            _inAudienceRecords = true;
            _endedInThisMessage = false;
            LastRecordTime = Time.realtimeSinceStartup;
        }

        private static bool _forcing;    // 我们自己调用 StopAudienceGame / CloseGame 时置位
        private static int _lastLoggedCount = -1;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(LobbyComponent), nameof(LobbyComponent.StopAudienceGame))]
        private static void StopAudienceGame_Prefix()
        {
            if (_inAudienceRecords) { _endedInThisMessage = true; return; }
            if (_forcing || EndHandling) return;
            // 不是因为收到 IsEnd 而停止观战：房主断线/房间解散等异常结束
            int n = SafeRecordCount();
            Plugin.L.LogWarning($"StopAudienceGame called without IsEnd (records={n}).");
            if (Patrol.InGame)
            {
                Plugin.L.LogWarning("Spectate ended abnormally; saving what we have.");
                ScheduleSaveAndReturn(Plugin.SavePartialOnStall.Value && n > 0);
            }
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Il2CppFuruyoniNetwork.Server.SteamLocalServer), "LeaveRoom")]
        private static void SteamLocalServer_LeaveRoom()
        {
            Plugin.L.LogInfo($"SteamLocalServer.LeaveRoom (records={SafeRecordCount()}, endHandling={EndHandling})");
            // 巡房观战中被动离开房间（房主退出/断线，不会再有 IsEnd）：15 秒内没有新记录就保存已有部分并返回
            if (!Patrol.InGame || EndHandling) return;
            float at = Time.realtimeSinceStartup;
            Scheduler.After(15f, "HostLeft", () =>
            {
                if (!Patrol.InGame || EndHandling || LastRecordTime > at) return;
                Plugin.L.LogWarning("Host left the room without ending the game; saving what we have.");
                ForceEndSpectate(Plugin.SavePartialOnStall.Value);
            });
        }

        // 用户手动“返回”退出观战：通知巡房结束这一场
        [HarmonyPrefix]
        [HarmonyPatch(typeof(GameActionComponent), nameof(GameActionComponent.CloseGame))]
        private static void CloseGame_Prefix()
        {
            if (_forcing || EndHandling) return;
            if (Patrol.InGame)
            {
                Plugin.L.LogInfo($"Game closed manually (records={SafeRecordCount()}).");
                Patrol.OnSpectateFinished(false);
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(LobbyComponent), "OnReceiveAudienceRecords")]
        private static void OnReceiveAudienceRecords_Postfix()
        {
            _inAudienceRecords = false;
            int n = SafeRecordCount();
            if (n != _lastLoggedCount)
            {
                _lastLoggedCount = n;
                Plugin.L.LogInfo($"Audience records: {n}");
            }
            if (!_endedInThisMessage) return;
            _endedInThisMessage = false;

            Plugin.L.LogInfo($"Spectated game ended. records={SafeRecordCount()}");
            if (!Plugin.AutoSaveWhenSpectating.Value && !Patrol.Enabled) return;
            ScheduleSaveAndReturn(save: true);
        }

        /// <summary>巡房检测到对局卡死时调用：可选保存不完整录像，然后返回。</summary>
        public static void ForceEndSpectate(bool savePartial)
        {
            if (EndHandling) return;
            _forcing = true;
            try { FuruyoniClient.Lobby?.StopAudienceGame(); } catch (Exception e) { Plugin.L.LogWarning($"StopAudienceGame failed: {e.Message}"); }
            finally { _forcing = false; }
            ScheduleSaveAndReturn(savePartial && SafeRecordCount() > 0);
        }

        private static void ScheduleSaveAndReturn(bool save)
        {
            EndHandling = true;
            _awaitingSave = save;
            int token = ++_endCount;
            Scheduler.After(Plugin.SaveDelaySeconds.Value, "AutoSave", () =>
            {
                if (token != _endCount) return;
                bool saved = false;
                try
                {
                    if (!save) { }
                    else if (!_awaitingSave) { Plugin.L.LogInfo("Already saved manually, skip auto-save."); saved = true; }
                    else saved = SaveSpectatedReplay();
                }
                catch (Exception e) { Plugin.L.LogError($"Auto-save failed: {e}"); }

                bool doReturn = Plugin.AutoReturnAfterSave.Value || Patrol.Enabled;
                if (!doReturn) { EndHandling = false; Patrol.OnSpectateFinished(saved); return; }
                Scheduler.After(Plugin.ReturnDelaySeconds.Value, "AutoReturn", () =>
                {
                    if (token != _endCount) return;
                    try { ReturnFromGame(); }
                    catch (Exception e) { Plugin.L.LogError($"Auto-return failed: {e}"); }
                    finally
                    {
                        EndHandling = false;
                        Patrol.OnSpectateFinished(saved);
                    }
                });
            });
        }

        private static bool SaveSpectatedReplay()
        {
            var rm = ReplayManager.Instance;
            var client = FuruyoniClient.Instance;
            if (rm == null || client == null) { Plugin.L.LogWarning("ReplayManager/FuruyoniClient missing, cannot save."); return false; }
            Plugin.L.LogInfo("Auto-saving spectated replay...");
            // 与“设定 → 保存录像”完全相同的调用
            rm.SaveReplay(client.GetEncryptorKey(), true);
            ReplayIndex.NotifySaved();
            return true;
        }

        public static void ReturnFromGame()
        {
            var ga = FuruyoniClient.GameAction;
            if (ga == null) { Plugin.L.LogWarning("GameAction missing, cannot return."); return; }
            Plugin.L.LogInfo("Returning from spectated game...");
            // 与“设定 → 返回”相同：CloseGame(type: 0, matchResult: -1, returnMenu: true)
            _forcing = true;
            try { ga.CloseGame(0, -1, true); }
            finally { _forcing = false; }
        }

        private static int SafeRecordCount()
        {
            try { return ReplayManager.Instance?.Records?.Count ?? -1; } catch { return -1; }
        }

        // 记录每次保存；如果用户已经手动保存，就不再自动保存
        [HarmonyPrefix]
        [HarmonyPatch(typeof(ReplayManager), nameof(ReplayManager.SaveReplay))]
        private static void ReplayManager_SaveReplay(ReplayManager __instance, string key, bool interrupted)
        {
            _awaitingSave = false;
            int count = -1;
            try { count = __instance.Records?.Count ?? -1; } catch { }
            Plugin.L.LogInfo($"ReplayManager.SaveReplay interrupted={interrupted} " +
                             $"complete={__instance.IsComplete} records={count}");
            try { OwnRanks.OnSave(); } catch (Exception e) { Plugin.L.LogWarning($"[ranks] {e.Message}"); }
        }
    }
}
