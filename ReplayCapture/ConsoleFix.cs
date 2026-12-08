using System;
using System.Runtime.InteropServices;

namespace FuruyoniReplayCapture
{
    /// <summary>
    /// BepInEx 日志窗口默认开着 Windows 的“快速编辑模式”：在窗口里点一下就进入选择文字状态，
    /// 这时往窗口写日志会被挂起，游戏主线程跟着卡住（看起来像“未响应”），直到按 Esc/回车或右键。
    /// 启动时关掉快速编辑模式（游戏启动的头几秒窗口还在），插件加载完再把日志窗口隐藏起来。
    /// </summary>
    internal static class ConsoleFix
    {
        private const uint ENABLE_QUICK_EDIT_MODE = 0x0040, ENABLE_INSERT_MODE = 0x0020, ENABLE_EXTENDED_FLAGS = 0x0080;
        private const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000, FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);
        [DllImport("kernel32.dll")] private static extern bool GetConsoleMode(IntPtr h, out uint mode);
        [DllImport("kernel32.dll")] private static extern bool SetConsoleMode(IntPtr h, uint mode);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] private static extern IntPtr GetConsoleWindow();
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);

        public static bool HasConsole
        {
            get { try { return Environment.OSVersion.Platform == PlatformID.Win32NT && GetConsoleWindow() != IntPtr.Zero; } catch { return false; } }
        }

        /// <summary>隐藏日志窗口（普通用户用不到；日志照常写进 BepInEx\LogOutput.log）。</summary>
        public static void Hide()
        {
            try
            {
                if (HasConsole) ShowWindow(GetConsoleWindow(), 0 /*SW_HIDE*/);
            }
            catch (Exception e) { Plugin.L.LogWarning("ConsoleFix: " + e.Message); }
        }

        public static void DisableQuickEdit()
        {
            try
            {
                if (Environment.OSVersion.Platform != PlatformID.Win32NT || GetConsoleWindow() == IntPtr.Zero) return;
                IntPtr h = CreateFileW("CONIN$", GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (h == IntPtr.Zero || h == new IntPtr(-1)) return;
                if (GetConsoleMode(h, out uint mode))
                {
                    uint m = (mode | ENABLE_EXTENDED_FLAGS) & ~(ENABLE_QUICK_EDIT_MODE | ENABLE_INSERT_MODE);
                    if (SetConsoleMode(h, m)) Plugin.L.LogInfo("Console quick-edit mode disabled (clicking the log window no longer freezes the game).");
                }
                CloseHandle(h);
            }
            catch (Exception e) { Plugin.L.LogWarning("ConsoleFix: " + e.Message); }
        }
    }
}
