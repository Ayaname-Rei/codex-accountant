using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;

namespace CodexUsageMonitor
{
    internal static class WindowAnchor
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct Rect { public int Left, Top, Right, Bottom; }
        private delegate bool EnumerateWindow(IntPtr window, IntPtr state);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumerateWindow process, IntPtr state);
        [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] internal static extern bool IsWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] internal static extern bool GetWindowRect(IntPtr window, out Rect rect);
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr window, int index);
        [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr window, int index, int updated);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int kind, out Rect bounds, int size);
        [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] private static extern int DwmGetInt(IntPtr window, int kind, out int value, int size);
        [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint id);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int GetPackageFamilyName(IntPtr process, ref uint length, StringBuilder result);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorInfo { public int Size; public Rect Bounds, Work; public uint Flags; }
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

        internal static void DpiAware()
        {
            try { SetProcessDpiAwarenessContext(new IntPtr(-4)); }
            catch (EntryPointNotFoundException) { }
        }

        internal static bool IsCodexWindow(IntPtr window)
        {
            uint id;
            if (window == IntPtr.Zero || GetWindowThreadProcessId(window, out id) == 0) return false;
            IntPtr process = OpenProcess(0x1000, false, id);
            if (process == IntPtr.Zero) return false;
            try
            {
                uint length = 256;
                var family = new StringBuilder((int)length);
                return GetPackageFamilyName(process, ref length, family) == 0 &&
                    family.ToString().Equals("OpenAI.Codex_2p2nqsd0c76g0", StringComparison.OrdinalIgnoreCase);
            }
            finally { CloseHandle(process); }
        }

        internal static IntPtr Find()
        {
            IntPtr foreground = GetForegroundWindow();
            if (IsCodexWindow(foreground)) return foreground;
            IntPtr best = IntPtr.Zero;
            long maxArea = 0;
            EnumWindows(delegate(IntPtr window, IntPtr unused) {
                Rect rect;
                if (Bounds(window, out rect) && IsCodexWindow(window))
                {
                    long area = (long)(rect.Right - rect.Left) * (rect.Bottom - rect.Top);
                    if (area > maxArea) { best = window; maxArea = area; }
                }
                return true;
            }, IntPtr.Zero);
            return best;
        }

        internal static bool DesktopProcessExists()
        {
            foreach (var process in Process.GetProcessesByName("ChatGPT"))
            using (process)
            {
                var handle = OpenProcess(0x1000, false, (uint)process.Id);
                if (handle == IntPtr.Zero) continue;
                try
                {
                    uint length = 256;
                    var family = new StringBuilder((int)length);
                    if (GetPackageFamilyName(handle, ref length, family) == 0 &&
                        family.ToString().Equals("OpenAI.Codex_2p2nqsd0c76g0", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                finally { CloseHandle(handle); }
            }
            return false;
        }

        private static bool Bounds(IntPtr window, out Rect rect)
        {
            rect = new Rect();
            int cloaked;
            if (!IsWindowVisible(window) || IsIconic(window) ||
                (DwmGetInt(window, 14, out cloaked, sizeof(int)) == 0 && cloaked != 0)) return false;
            return DwmGetWindowAttribute(window, 9, out rect, Marshal.SizeOf(typeof(Rect))) == 0 ||
                GetWindowRect(window, out rect);
        }

        internal static bool Place(Window capsule, IntPtr target, bool topmost,int extraLeft=0,Func<double,double> fit=null)
        {
            Rect frame;
            if (!Bounds(target, out frame)) return false;
            var monitor = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
            if (!GetMonitorInfo(MonitorFromWindow(target, 2), ref monitor)) return false;
            double scale = Math.Max(96, (int)GetDpiForWindow(target)) / 96.0;
            int right=Math.Min(frame.Right,monitor.Work.Right)-(int)Math.Ceiling((212+extraLeft)*scale);
            int left=Math.Max(frame.Left,monitor.Work.Left)+(int)Math.Ceiling(305*scale);
            if(fit!=null)
            {
                double wanted=fit(Math.Floor((right-left)/scale));
                if(wanted<=0)return false;
                if(capsule.Width!=wanted)capsule.Width=wanted;
            }
            int width = (int)Math.Ceiling(capsule.Width * scale);
            int height = (int)Math.Ceiling(capsule.Height * scale);
            int x=right-width;
            int y = Math.Max(frame.Top, monitor.Work.Top) + (int)(5 * scale);
            // Keep rendered controls and window chrome clear. Narrow windows use the tray.
            if(x<left)return false;
            if (y + height > Math.Min(frame.Bottom, monitor.Work.Bottom)) return false;
            IntPtr handle = new WindowInteropHelper(capsule).EnsureHandle();
            return SetWindowPos(handle, new IntPtr(topmost ? -1 : -2), x, y, width, height, 0x0010 | 0x0200);
        }

        internal static void Configure(Window capsule)
        {
            var handle = new WindowInteropHelper(capsule).EnsureHandle();
            SetWindowLong(handle, -20, GetWindowLong(handle, -20) | 0x08000080);
            HwndSource.FromHwnd(handle).AddHook((IntPtr hwnd, int msg, IntPtr wp, IntPtr lp, ref bool handled) => {
                if (msg == 0x0021) { handled = true; return new IntPtr(3); }
                return IntPtr.Zero;
            });
        }

        internal static void PlacePanel(Window panel, Window capsule)
        {
            var anchor = new WindowInteropHelper(capsule).Handle;
            Rect bounds;
            var monitor = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
            if (!GetWindowRect(anchor, out bounds) || !GetMonitorInfo(MonitorFromWindow(anchor, 2), ref monitor)) return;
            double scale = Math.Max(96, (int)GetDpiForWindow(anchor)) / 96.0;
            int w = Math.Min(monitor.Work.Right - monitor.Work.Left, (int)(panel.Width * scale));
            int h = Math.Min(monitor.Work.Bottom - monitor.Work.Top, (int)(panel.Height * scale));
            int x = Math.Max(monitor.Work.Left, Math.Min(monitor.Work.Right - w, bounds.Right - w));
            int y = Math.Max(monitor.Work.Top, Math.Min(monitor.Work.Bottom - h, bounds.Bottom + 5));
            SetWindowPos(new WindowInteropHelper(panel).Handle, IntPtr.Zero, x, y, w, h, 0x0010 | 0x0004);
        }
    }
}
