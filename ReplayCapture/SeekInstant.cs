using System;
using Il2CppDG.Tweening;
using UnityEngine;

namespace FuruyoniReplayCapture
{
    /// <summary>
    /// 回放跳转时，在同一帧里反复把所有正在播放的 DOTween 动画直接完成：
    /// 游戏在等的动画一完成，它的后续处理（下一条记录）会同步继续、再开始新的动画，于是多条记录能挤在一帧里处理完。
    /// 无限循环的动画 Complete 不会动它。每帧最多循环 MaxRounds 次。
    ///
    /// 注意：不要用 Harmony 去挂 UniTask/DOTween 的 ToUniTask、GetAwaiter、UniTask.Delay 这些方法（试过，游戏启动后直接崩溃）。
    /// </summary>
    internal static class SeekInstant
    {
        private const int MaxRounds = 64;
        public static int Completed, Rounds;

        public static void ResetStats() { Completed = 0; Rounds = 0; }

        public static void Frame()
        {
            if (!ReplayControl.InstantActive) return;
            try
            {
                for (int i = 0; i < MaxRounds; i++)
                {
                    int n = DOTween.CompleteAll(true);
                    Rounds++;
                    if (n <= 0) break;
                    Completed += n;
                }
            }
            catch (Exception e) { Plugin.L.LogWarning($"SeekInstant: {e.Message}"); }
        }
    }
}
