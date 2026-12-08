using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using Il2CppInterop.Runtime.Injection;
using UnityEngine;

namespace FuruyoniReplayCapture
{
    [BepInPlugin(Guid, Name, Version)]
    public partial class Plugin : BasePlugin
    {
        public const string Guid = "local.furuyoni.replaycapture";
        public const string Name = "Furuyoni Replay Capture";
        public const string Version = "0.8.0";

        internal static ManualLogSource L;
        internal static BepInEx.Configuration.ConfigFile Cfg;
        internal static ConfigEntry<bool> AutoSaveWhenSpectating;
        internal static ConfigEntry<bool> AutoReturnAfterSave;
        internal static ConfigEntry<float> SaveDelaySeconds;
        internal static ConfigEntry<float> ReturnDelaySeconds;
        internal static ConfigEntry<KeyCode> PanelHotkey;
        internal static ConfigEntry<float> ScanSeconds;
        internal static ConfigEntry<bool> PatrolOnStart;
        internal static ConfigEntry<float> RefreshSeconds;
        internal static ConfigEntry<bool> WatchBeforeStart;
        internal static ConfigEntry<float> StallSeconds;
        internal static ConfigEntry<bool> SavePartialOnStall;
        internal static ConfigEntry<bool> ShowOverlay;
        internal static ConfigEntry<bool> BgEnabled;
        internal static ConfigEntry<int> BgMaxWatchers;
        internal static ConfigEntry<float> SeekTimeScale;
        internal static ConfigEntry<bool> InPlaceReload;
        internal static ConfigEntry<float> SeekTweenScale;
        internal static ConfigEntry<bool> SeekSkip;
        internal static ConfigEntry<bool> SeekInstant;
        internal static ConfigEntry<bool> ReplayBar;
        internal static ConfigEntry<bool> ReplayBarTop;
        internal static ConfigEntry<string> ReplayBarPos;
        internal static ConfigEntry<float> LibListWidth;
#if WEB
        internal static ConfigEntry<bool> WebEnabled;
        internal static ConfigEntry<int> WebPort;
#endif
        internal static ConfigEntry<bool> LibListCollapsed;
        internal static ConfigEntry<bool> ReplayDebug;
        internal static ConfigEntry<bool> ShowBothHands;

        /// <summary>本地附加功能的初始化（ReplayCapture\local\ 里实现；没有时编译器直接去掉这次调用）。</summary>
        static partial void LoadLocal(ConfigFile cfg);

        public override void Load()
        {
            L = Log;
            Cfg = Config;

            AutoSaveWhenSpectating = Config.Bind("Spectate", "AutoSave", true,
                "观战结束时自动保存录像。");
            AutoReturnAfterSave = Config.Bind("Spectate", "AutoReturn", true,
                "自动保存后自动返回主菜单。");
            SaveDelaySeconds = Config.Bind("Spectate", "SaveDelaySeconds", 2.0f,
                "观战结束后等待多少秒再保存。");
            ReturnDelaySeconds = Config.Bind("Spectate", "ReturnDelaySeconds", 2.0f,
                "保存后等待多少秒再返回。");

            PanelHotkey = Config.Bind("UI", "PanelHotkey", KeyCode.F9,
                "打开/关闭控制面板的按键。");
            PatrolOnStart = Config.Bind("Patrol", "EnableOnStart", false,
                "游戏启动后自动开启巡房。");
            RefreshSeconds = Config.Bind("Patrol", "RefreshSeconds", 20f,
                "没有可观战房间时，多少秒刷新一次房间列表。");
            WatchBeforeStart = Config.Bind("Patrol", "WatchBeforeStart", true,
                "也观战还没正式开打（状态=准备中）的房间。");
            StallSeconds = Config.Bind("Patrol", "StallSeconds", 600f,
                "观战中超过多少秒收不到新记录，就认为对局卡死并退出。");
            SavePartialOnStall = Config.Bind("Patrol", "SavePartialOnStall", true,
                "对局卡死退出时，仍然保存已收到的部分录像。");
            ShowOverlay = Config.Bind("Patrol", "ShowOverlay", true,
                "在屏幕左上角显示巡房状态。");

            BgEnabled = Config.Bind("Background", "Enabled", false,
                "（实验）在后台同时观战多个房间，只收数据不显示，结束时自动保存。");
            BgMaxWatchers = Config.Bind("Background", "MaxWatchers", 3,
                "后台同时观战的房间数上限。");
            ScanSeconds = Config.Bind("Background", "ScanSeconds", 30f,
                "多少秒向 Steam 查询一次房间列表。");
            Filters.Bind(Config);
            Charas.Bind(Config);
            ReplayBar = Config.Bind("Replay", "ShowControlBar", true,
                "看回放时显示回放控制条（步进/步退/回合跳转/进度条）。");
            ReplayBarTop = Config.Bind("Replay", "BarAtTop", true,
                "控制条默认放在屏幕顶部（false = 底部）。拖动过控制条后以 BarPosition 为准。");
            ReplayBarPos = Config.Bind("Replay", "BarPosition", "",
                "控制条被拖动后的位置（逻辑坐标 x,y，按 1600×900 计）。留空 = 默认位置。");
#if WEB
            WebEnabled = Config.Bind("Web", "Enabled", true,
                "局域网网页版录像库：手机连同一个 WiFi，用浏览器打开“录像采集”页上显示的地址，查看双方阵容和卡组（只读）。");
            WebPort = Config.Bind("Web", "Port", 8765, "网页版录像库的端口。");
#endif
            LibListWidth = Config.Bind("Library", "ListWidth", 500f,
                "录像库左侧列表宽度（逻辑像素，按 1600×900 计）。可在录像库里拖动列表右边的分隔条调整。");
            LibListCollapsed = Config.Bind("Library", "ListCollapsed", false, "录像库左侧列表是否收起。");
            ShowBothHands = Config.Bind("Replay", "ShowBothHands", true,
                "从录像库播放时公开双方手牌（无论用哪一方视角）。false = 隐藏对手手牌。回放控制条上也可以随时切换。");
            ReplayDebug = Config.Bind("Replay", "DebugLog", false,
                "在日志里记录回放控制的内部状态（排查问题用）。");
            SeekTimeScale = Config.Bind("Replay", "SeekTimeScale", 100f,
                "跳转时的快进倍速（Unity 上限 100）。");
            InPlaceReload = Config.Bind("Replay", "InPlaceReload", true,
                "后退/换视角/公开手牌时直接重载对战画面，不经过主菜单（false = 旧做法：先回主菜单再进入）。");
            SeekTweenScale = Config.Bind("Replay", "SeekTweenScale", 20f,
                "跳转时 DOTween 动画（卡牌/樱花结晶移动等）在 SeekTimeScale 之上再加速的倍数。");
            SeekSkip = Config.Bind("Replay", "SeekSkip", true,
                "跳转时跳过中间的局面同步记录和阶段横幅（只影响快进速度，不影响停下后的局面）。");
            SeekInstant = Config.Bind("Replay", "SeekInstant", true,
                "跳转时让游戏等待的动画和延时立即完成（需要 SeekSkip 也开着）。");

            ConsoleFix.DisableQuickEdit();
            ConsoleFix.Hide();
            LoadLocal(Config);

            ClassInjector.RegisterTypeInIl2Cpp<Scheduler>();
            AddComponent<Scheduler>();

            var harmony = new Harmony(Guid);
            harmony.PatchAll(typeof(Patches));
            harmony.PatchAll(typeof(Net));
            harmony.PatchAll(typeof(ReplayControl));
#if WEB
            if (WebEnabled.Value) WebServer.Start();
#endif
            L.LogInfo($"{Name} {Version} loaded. Press {PanelHotkey.Value} for the control panel.");
        }
    }

    /// <summary>主线程调度：延时任务、巡房心跳、热键、状态显示。</summary>
    public class Scheduler : MonoBehaviour
    {
        public Scheduler(IntPtr ptr) : base(ptr) { }

        private static readonly List<(float due, string tag, Action act)> Pending = new();
        private float _nextTick;

        public static void After(float seconds, string tag, Action act)
        {
            Pending.Add((Time.realtimeSinceStartup + seconds, tag, act));
        }

        private void Update()
        {
            float now = Time.realtimeSinceStartup;

            if (Input.GetKeyDown(Plugin.PanelHotkey.Value)) Panel.Visible = !Panel.Visible;
            HomeButton.Update();
            Panel.Update();

            for (int i = Pending.Count - 1; i >= 0; i--)
            {
                var p = Pending[i];
                if (p.due > now) continue;
                Pending.RemoveAt(i);
                try { p.act(); }
                catch (Exception e) { Plugin.L.LogError($"[{p.tag}] {e}"); }
            }

            MultiWatch.Frame();
            ReplayControl.Frame();
            Patrol.Frame();
            Addons.Call(Addons.Frame, "addon");
#if WEB
            WebServer.Pump();
            if (Panel.Visible || WebServer.NeedsCards || Addons.Any(Addons.NeedsCards)) CardRenderer.Frame();
#else
            if (Panel.Visible || Addons.Any(Addons.NeedsCards)) CardRenderer.Frame();
#endif

            if (now >= _nextTick)
            {
                _nextTick = now + 1f;
                Patrol.Tick();
                try
                {
                    Filters.TryLoadOptions();
                    if (Plugin.BgEnabled.Value || Panel.Visible || MultiWatch.ActiveCount > 0)
                        LobbyScanner.Tick(Panel.Visible && Panel.Tab == 0 ? Mathf.Min(10f, Plugin.ScanSeconds.Value) : Plugin.ScanSeconds.Value);
                    MultiWatch.Tick();
                }
                catch (Exception e) { Plugin.L.LogError($"MultiWatch tick: {e}"); }
            }
        }

        private void OnGUI()
        {
            try { Panel.Draw(); }
            catch (Exception e) { Plugin.L.LogError($"Panel: {e}"); Panel.Visible = false; }
            try { Panel.Setup(); ReplayControl.Draw(); HomeButton.Draw(); }
            catch (Exception e) { Plugin.L.LogError($"ReplayBar: {e}"); }
            if (!Panel.Visible && Addons.Gui != null)
            {
                Panel.Setup();
                Addons.Call(Addons.Gui, "addon gui");
            }
        }
    }
}
