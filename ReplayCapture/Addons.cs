using System;
using UnityEngine;

namespace FuruyoniReplayCapture
{
    /// <summary>
    /// 只在本地编译的附加功能（ReplayCapture\local\，不在仓库和发布包里）用的挂钩。
    /// 公开版本里这些都是空的，不起作用。
    /// </summary>
#pragma warning disable CS0649   // 公开版本里没有人赋值，保持 null
    internal static class Addons
    {
        public static Action Frame;                    // Scheduler.Update，每帧
        public static Action Gui;                      // OnGUI，控制面板没打开时
        public static Func<Vector2, bool> BlocksMouse;  // 鼠标（像素坐标）在附加界面上 → 屏蔽游戏点击
        public static Func<bool> NeedsCards;           // 需要 CardRenderer 继续工作（卡图）
        public static Func<float, float, float> TopBar; // 采集页顶栏：(右端 x, y) → 画按钮，返回剩下的右端 x

        public static void Call(Action a, string tag)
        {
            if (a == null) return;
            try { a(); } catch (Exception e) { Plugin.L.LogError($"[{tag}] {e}"); }
        }
        public static bool Any(Func<bool> f) { try { return f != null && f(); } catch { return false; } }
        public static bool Blocks(Vector2 mp) { try { return BlocksMouse != null && BlocksMouse(mp); } catch { return false; } }
    }
}
