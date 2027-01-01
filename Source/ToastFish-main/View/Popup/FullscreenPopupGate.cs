using System;
using System.Runtime.InteropServices;
using System.Text;

namespace ToastFish.View
{
    /// <summary>
    /// #161：弹出通知前的全屏门卫。这里只回答「现在适不适合显示」，绝不激活窗口、
    /// 不改前台程序、不停止游戏，也不依赖进程名。
    ///
    /// 两个互补信号：
    /// 1. Shell 的 SHQueryUserNotificationState 能识别独占 D3D、F11、演示模式、UWP 全屏，
    ///    以及锁屏/屏保（此时也不应该让真实通知在背后偷偷开始倒计时）。
    /// 2. 部分无边框全屏游戏未必让 Shell 进入 BUSY，再看前台窗口是否无标题框地铺满其显示器。
    ///    普通最大化窗口虽然有透明边框，但具有 WS_THICKFRAME/WS_CAPTION，不能误判；
    ///    桌面/任务栏类窗口也明确排除。
    /// 查询失败一律放行（fail-open），绝不因为探测异常把弹窗永久卡住。
    /// </summary>
    internal static class FullscreenPopupGate
    {
        // 仅供隔离探针替换「当前是否全屏」。生产进程始终为 null，走下面的真实 Win32 查询。
        internal static Func<bool> DetectionOverrideForTests { get; set; }

        private const uint MONITOR_DEFAULTTONEAREST = 2;
        private const int GWL_STYLE = -16;
        private const int WS_CAPTION = 0x00C00000;
        private const int WS_THICKFRAME = 0x00040000;
        private const int DWMWA_CLOAKED = 14;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [DllImport("shell32.dll")]
        private static extern int SHQueryUserNotificationState(out int state);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO info);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder name, int count);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int index);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int GetWindowLong32(IntPtr hWnd, int index);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hWnd, int attribute, out int value, int size);

        /// <summary>当前是否应把真实 Show 延到全屏退出之后。任何未知都按「可显示」处理。</summary>
        internal static bool ShouldDefer()
        {
            var probe = DetectionOverrideForTests;
            if (probe != null)
            {
                try { return probe(); }
                catch { return false; }
            }
            try
            {
                int state;
                if (SHQueryUserNotificationState(out state) == 0 && ShouldDeferForShellState(state))
                    return true;
            }
            catch { }
            try { return IsForegroundBorderlessFullscreen(); }
            catch { return false; }
        }

        /// <summary>
        /// QUNS_BUSY / D3D 全屏 / 演示模式 / UWP 全屏 / 用户不在（锁屏、屏保）不放行；
        /// QUIET_TIME 只是专注助手，不在此列。数值见 QUERY_USER_NOTIFICATION_STATE。
        /// </summary>
        internal static bool ShouldDeferForShellState(int state)
        {
            return state == 1 || state == 2 || state == 3 || state == 4 || state == 7;
        }

        /// <summary>无边框/无厚框前台窗口恰好盖住所在显示器：覆盖最大化普通窗和桌面壳窗。</summary>
        private static bool IsForegroundBorderlessFullscreen()
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero || IsIconic(hwnd)) return false;

            int cloaked;
            if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out cloaked, sizeof(int)) == 0 && cloaked != 0)
                return false;

            var cls = new StringBuilder(64);
            if (GetClassName(hwnd, cls, cls.Capacity) > 0)
            {
                string name = cls.ToString();
                if (name == "Progman" || name == "WorkerW" ||
                    name == "Shell_TrayWnd" || name == "Shell_SecondaryTrayWnd")
                    return false;
            }

            long style = IntPtr.Size == 8
                ? GetWindowLongPtr64(hwnd, GWL_STYLE).ToInt64()
                : GetWindowLong32(hwnd, GWL_STYLE);
            if ((style & (WS_CAPTION | WS_THICKFRAME)) != 0) return false;

            RECT wr;
            if (!GetWindowRect(hwnd, out wr)) return false;
            IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (monitor == IntPtr.Zero) return false;
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
            if (!GetMonitorInfo(monitor, ref mi)) return false;
            RECT mr = mi.rcMonitor;
            return wr.Left <= mr.Left && wr.Top <= mr.Top && wr.Right >= mr.Right && wr.Bottom >= mr.Bottom;
        }
    }
}
