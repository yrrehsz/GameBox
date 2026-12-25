using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace GameBox.Services
{
    /// <summary>Screen edge where the Windows taskbar is docked on the active monitor.</summary>
    internal enum TaskbarEdge
    {
        Bottom,
        Top,
        Left,
        Right
    }

    /// <summary>Snapshot of a monitor's physical bounds, work area, DPI, and taskbar edge.</summary>
    internal readonly struct MonitorPlacementInfo
    {
        public IntPtr Handle { get; init; }
        public Rect MonitorPx { get; init; }
        public Rect WorkPx { get; init; }
        public double DpiX { get; init; }
        public double DpiY { get; init; }
        public TaskbarEdge TaskbarEdge { get; init; }

        public Size WorkAreaDipSize => new(
            WorkPx.Width * 96.0 / Math.Max(96.0, DpiX),
            WorkPx.Height * 96.0 / Math.Max(96.0, DpiY));
    }

    /// <summary>
    /// Provides Win32 interop helpers for DWM acrylic blur, rounded corners, foreground focus unlocking,
    /// multi-monitor &amp; mixed-DPI queries, 4-edge taskbar placement, and physical-pixel hit testing.
    /// </summary>
    internal static class Win32WindowHelper
    {
        private const byte VkMenu = 0x12;
        private const uint KeyEventExtendedKey = 0x0001;
        private const uint KeyEventKeyUp = 0x0002;
        private const int VkLeftButton = 0x01;
        private const int VkRightButton = 0x02;

        private const int DwmwaWindowCornerPreference = 33;
        private const int DwmwcpRound = 2;
        private const int WcaAccentPolicy = 19;
        private const int AccentEnableAcrylicBlurBehind = 4;
        private const int GwlExStyle = -20;
        private const long WsExToolWindow = 0x00000080L;
        private const long WsExAppWindow = 0x00040000L;
        private const double TaskbarCursorZoneDip = 56.0;

        private const uint MonitorDefaultToNearest = 2;
        private const int MdtEffectiveDpi = 0;
        private const int DpiAwarenessPerMonitorAware = 2;

        private const uint SwpNoSize = 0x0001;
        private const uint SwpNoZOrder = 0x0004;
        private const uint SwpNoActivate = 0x0010;

        private const uint AbmGetState = 0x00000004;
        private const uint AbmGetTaskbarPos = 0x00000005;
        private const uint AbsAutoHide = 0x00000001;
        private const uint AbeLeft = 0;
        private const uint AbeTop = 1;
        private const uint AbeRight = 2;
        private const uint AbeBottom = 3;
        private const double DefaultTaskbarThicknessDip = 48.0;

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string? lpszClass, string? lpszWindow);

        [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
        private static extern IntPtr GetWindowLong32(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
        private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
        private static extern IntPtr SetWindowLong32(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
        private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex) =>
            IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : GetWindowLong32(hWnd, nIndex);

        private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong) =>
            IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : SetWindowLong32(hWnd, nIndex, dwNewLong);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForSystem();

        [DllImport("user32.dll")]
        private static extern IntPtr GetThreadDpiAwarenessContext();

        [DllImport("user32.dll")]
        private static extern int GetAwarenessFromDpiAwarenessContext(IntPtr dpiContext);

        [DllImport("shell32.dll")]
        private static extern UIntPtr SHAppBarMessage(uint dwMessage, ref APPBARDATA pData);

        [DllImport("user32.dll")]
        private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct APPBARDATA
        {
            public uint cbSize;
            public IntPtr hWnd;
            public uint uCallbackMessage;
            public uint uEdge;
            public RECT rc;
            public IntPtr lParam;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowCompositionAttributeData
        {
            public int Attribute;
            public IntPtr Data;
            public int SizeOfData;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AccentPolicy
        {
            public int AccentState;
            public int AccentFlags;
            public uint GradientColor;
            public int AnimationId;
        }

        /// <summary>
        /// Enables Windows 11 hardware rounded corners and translucent acrylic blur on the specified window,
        /// and hides the popup window from Alt+Tab / Task View via <c>WS_EX_TOOLWINDOW</c>.
        /// </summary>
        public static void EnableAcrylicBlur(Window window)
        {
            IntPtr handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return;

            HideFromAltTab(handle);

            int cornerPreference = DwmwcpRound;
            DwmSetWindowAttribute(handle, DwmwaWindowCornerPreference, ref cornerPreference, sizeof(int));

            // Acrylic tint color is centralized in the active theme dictionary (Theme_AcrylicTintColor).
            var accent = new AccentPolicy
            {
                AccentState = AccentEnableAcrylicBlurBehind,
                AccentFlags = 2,
                GradientColor = ThemeService.GetAcrylicGradientColor()
            };

            int size = Marshal.SizeOf(accent);
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(accent, ptr, false);

                var data = new WindowCompositionAttributeData
                {
                    Attribute = WcaAccentPolicy,
                    SizeOfData = size,
                    Data = ptr
                };

                SetWindowCompositionAttribute(handle, ref data);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }

        private static void HideFromAltTab(IntPtr handle)
        {
            long exStyle = GetWindowLongPtr(handle, GwlExStyle).ToInt64();
            long updatedStyle = (exStyle | WsExToolWindow) & ~WsExAppWindow;
            if (updatedStyle != exStyle)
            {
                SetWindowLongPtr(handle, GwlExStyle, new IntPtr(updatedStyle));
            }
        }

        /// <summary>
        /// Forces the window into the foreground, bypassing Windows foreground lock
        /// when activated from non-window input such as a gamepad shortcut.
        /// </summary>
        public static void ForceForegroundFocus(Window window)
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            // Send an invisible ALT key impulse so Windows unlocks SetForegroundWindow.
            keybd_event(VkMenu, 0, KeyEventExtendedKey, UIntPtr.Zero);
            keybd_event(VkMenu, 0, KeyEventExtendedKey | KeyEventKeyUp, UIntPtr.Zero);

            SetForegroundWindow(hwnd);
            BringWindowToTop(hwnd);

            window.Topmost = true;
            window.Activate();
            window.Focus();
        }

        /// <summary>
        /// Returns monitor bounds, work area, DPI, and taskbar edge for the monitor currently under the cursor.
        /// </summary>
        public static MonitorPlacementInfo GetMonitorUnderCursor()
        {
            POINT pt = default;
            if (!GetCursorPos(out pt))
            {
                pt = new POINT { X = 0, Y = 0 };
            }

            IntPtr hMonitor = MonitorFromPoint(pt, MonitorDefaultToNearest);
            return BuildMonitorPlacementInfo(hMonitor, pt);
        }

        /// <summary>
        /// Refreshes monitor placement info for an existing monitor handle (falls back to cursor monitor if invalid).
        /// </summary>
        public static MonitorPlacementInfo GetMonitorInfoByHandle(IntPtr hMonitor)
        {
            if (hMonitor == IntPtr.Zero)
                return GetMonitorUnderCursor();

            GetCursorPos(out POINT pt);
            return BuildMonitorPlacementInfo(hMonitor, pt);
        }

        /// <summary>
        /// Returns the DIP work-area size of the monitor currently under the cursor.
        /// </summary>
        public static Size GetCursorMonitorWorkAreaDipSize()
        {
            var info = GetMonitorUnderCursor();
            return info.WorkAreaDipSize;
        }

        private static MonitorPlacementInfo BuildMonitorPlacementInfo(IntPtr hMonitor, POINT cursorPx)
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (hMonitor == IntPtr.Zero || !GetMonitorInfo(hMonitor, ref mi))
            {
                Rect fallback = SystemParameters.WorkArea;
                double sysDpi = GetSystemDpi();
                return new MonitorPlacementInfo
                {
                    Handle = hMonitor,
                    MonitorPx = new Rect(0, 0, SystemParameters.PrimaryScreenWidth * sysDpi / 96.0, SystemParameters.PrimaryScreenHeight * sysDpi / 96.0),
                    WorkPx = new Rect(fallback.Left * sysDpi / 96.0, fallback.Top * sysDpi / 96.0, fallback.Width * sysDpi / 96.0, fallback.Height * sysDpi / 96.0),
                    DpiX = sysDpi,
                    DpiY = sysDpi,
                    TaskbarEdge = TaskbarEdge.Bottom
                };
            }

            double dpiX = GetSystemDpi();
            double dpiY = dpiX;
            // Only query per-monitor DPI when the thread is actually Per-Monitor DPI aware;
            // in System-DPI-Aware mode, GetMonitorInfo/SetWindowPos/GetWindowRect all use System DPI.
            if (IsPerMonitorDpiAware())
            {
                try
                {
                    if (GetDpiForMonitor(hMonitor, MdtEffectiveDpi, out uint mx, out uint my) == 0 && mx >= 96 && my >= 96)
                    {
                        dpiX = mx;
                        dpiY = my;
                    }
                }
                catch { }
            }

            var monRect = new Rect(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right - mi.rcMonitor.Left, mi.rcMonitor.Bottom - mi.rcMonitor.Top);
            var workRect = new Rect(mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right - mi.rcWork.Left, mi.rcWork.Bottom - mi.rcWork.Top);
            TaskbarEdge edge = DetectTaskbarEdge(monRect, workRect, cursorPx);

            // When Windows taskbar auto-hide is enabled, rcWork equals rcMonitor (no taskbar inset).
            // Reserve the taskbar's actual thickness on this monitor so GameBox, Shelves, and GameInfoWindow
            // always sit cleanly above the taskbar and never overlap it when it slides into view.
            workRect = ApplyAutoHideTaskbarInsetIfNeeded(hMonitor, monRect, workRect, edge, dpiX, dpiY);

            return new MonitorPlacementInfo
            {
                Handle = hMonitor,
                MonitorPx = monRect,
                WorkPx = workRect,
                DpiX = dpiX,
                DpiY = dpiY,
                TaskbarEdge = edge
            };
        }

        /// <summary>
        /// Returns true when the Windows taskbar is configured to auto-hide (<c>ABS_AUTOHIDE</c>).
        /// </summary>
        public static bool IsTaskbarAutoHideEnabled()
        {
            try
            {
                var abd = new APPBARDATA { cbSize = (uint)Marshal.SizeOf<APPBARDATA>() };
                uint state = (uint)SHAppBarMessage(AbmGetState, ref abd);
                return (state & AbsAutoHide) != 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// When taskbar auto-hide is enabled, nudges the taskbar on <paramref name="monitor"/> to slide
        /// into view (similar to opening the Start menu) before GameBox takes foreground focus.
        /// </summary>
        public static void TryRevealAutoHideTaskbar(MonitorPlacementInfo monitor)
        {
            if (!IsTaskbarAutoHideEnabled()) return;

            try
            {
                IntPtr taskbarHwnd = FindTaskbarWindowForMonitor(monitor.Handle);
                if (taskbarHwnd != IntPtr.Zero)
                {
                    SetForegroundWindow(taskbarHwnd);
                }
            }
            catch { }
        }

        private static Rect ApplyAutoHideTaskbarInsetIfNeeded(
            IntPtr hMonitor,
            Rect monitorPx,
            Rect workPx,
            TaskbarEdge edge,
            double dpiX,
            double dpiY)
        {
            // Check whether rcWork already reserves space on the taskbar edge
            double existingInset = edge switch
            {
                TaskbarEdge.Top    => workPx.Top - monitorPx.Top,
                TaskbarEdge.Left   => workPx.Left - monitorPx.Left,
                TaskbarEdge.Right  => monitorPx.Right - workPx.Right,
                _                  => monitorPx.Bottom - workPx.Bottom
            };

            if (existingInset >= 4 || !IsTaskbarAutoHideEnabled())
                return workPx;

            IntPtr taskbarHwnd = FindTaskbarWindowForMonitor(hMonitor);
            if (taskbarHwnd == IntPtr.Zero)
                return workPx;

            bool isHorizontal = edge == TaskbarEdge.Bottom || edge == TaskbarEdge.Top;
            double scale = (isHorizontal ? dpiY : dpiX) / 96.0;
            double thicknessPx = DefaultTaskbarThicknessDip * scale;

            if (GetWindowRect(taskbarHwnd, out RECT tbRect))
            {
                int measured = isHorizontal
                    ? (tbRect.Bottom - tbRect.Top)
                    : (tbRect.Right - tbRect.Left);

                if (measured >= 24 && measured <= (int)(200 * scale))
                {
                    thicknessPx = measured;
                }
            }

            return edge switch
            {
                TaskbarEdge.Top    => new Rect(workPx.Left, workPx.Top + thicknessPx, workPx.Width, Math.Max(0, workPx.Height - thicknessPx)),
                TaskbarEdge.Left   => new Rect(workPx.Left + thicknessPx, workPx.Top, Math.Max(0, workPx.Width - thicknessPx), workPx.Height),
                TaskbarEdge.Right  => new Rect(workPx.Left, workPx.Top, Math.Max(0, workPx.Width - thicknessPx), workPx.Height),
                _                  => new Rect(workPx.Left, workPx.Top, workPx.Width, Math.Max(0, workPx.Height - thicknessPx))
            };
        }

        /// <summary>
        /// Queries Windows UI Automation for the exact live bounding rectangle of the GameBox icon
        /// on the taskbar belonging to <paramref name="hMonitor"/> (works even if the user dragged
        /// the pinned icon to a new position before invoking GameBox via keyboard/controller shortcut).
        /// </summary>
        private static bool TryGetTaskbarIconCenterPx(IntPtr hMonitor, out Point centerPx)
        {
            centerPx = default;
            try
            {
                IntPtr taskbarHwnd = FindTaskbarWindowForMonitor(hMonitor);
                if (taskbarHwnd == IntPtr.Zero)
                    return false;

                var root = AutomationElement.FromHandle(taskbarHwnd);
                if (root == null)
                    return false;

                var cacheRequest = new CacheRequest
                {
                    TreeScope = TreeScope.Element,
                    AutomationElementMode = AutomationElementMode.None
                };
                cacheRequest.Add(AutomationElement.NameProperty);
                cacheRequest.Add(AutomationElement.AutomationIdProperty);
                cacheRequest.Add(AutomationElement.BoundingRectangleProperty);

                using (cacheRequest.Activate())
                {
                    var btnCondition = new PropertyCondition(
                        AutomationElement.ControlTypeProperty,
                        ControlType.Button);

                    var buttons = root.FindAll(TreeScope.Descendants, btnCondition);
                    if (buttons == null) return false;

                    foreach (AutomationElement btn in buttons)
                    {
                        string aid = btn.Cached.AutomationId ?? "";
                        string name = btn.Cached.Name ?? "";

                        if (aid.Contains("GameBox", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("GameBox", StringComparison.OrdinalIgnoreCase))
                        {
                            Rect rect = btn.Cached.BoundingRectangle;
                            if (!rect.IsEmpty && rect.Width > 0 && rect.Height > 0)
                            {
                                centerPx = new Point(rect.Left + rect.Width / 2.0, rect.Top + rect.Height / 2.0);
                                return true;
                            }
                        }
                    }
                }
            }
            catch { }

            return false;
        }

        /// <summary>
        /// Pre-loads UI Automation assemblies and caches so the first taskbar icon lookup is fast.
        /// </summary>
        public static void WarmUpTaskbarLookup(IntPtr hMonitor)
        {
            try { TryGetTaskbarIconCenterPx(hMonitor, out _); } catch { }
        }

        private static IntPtr FindTaskbarWindowForMonitor(IntPtr hMonitor)
        {
            if (hMonitor == IntPtr.Zero) return IntPtr.Zero;

            IntPtr primary = FindWindow("Shell_TrayWnd", null);
            if (primary != IntPtr.Zero && MonitorFromWindow(primary, MonitorDefaultToNearest) == hMonitor)
                return primary;

            IntPtr secondary = IntPtr.Zero;
            while ((secondary = FindWindowEx(IntPtr.Zero, secondary, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
            {
                if (MonitorFromWindow(secondary, MonitorDefaultToNearest) == hMonitor)
                    return secondary;
            }

            return IntPtr.Zero;
        }

        private static TaskbarEdge DetectTaskbarEdge(Rect monitorPx, Rect workPx, POINT cursorPx)
        {
            // 1. Primary check: compare full monitor rect vs work area on THIS monitor
            //    (works reliably across primary & secondary monitors and custom top/left/right taskbars).
            double bottomInset = monitorPx.Bottom - workPx.Bottom;
            double topInset = workPx.Top - monitorPx.Top;
            double leftInset = workPx.Left - monitorPx.Left;
            double rightInset = monitorPx.Right - workPx.Right;

            double maxInset = Math.Max(Math.Max(bottomInset, topInset), Math.Max(leftInset, rightInset));
            if (maxInset >= 4)
            {
                if (bottomInset >= maxInset) return TaskbarEdge.Bottom;
                if (topInset >= maxInset) return TaskbarEdge.Top;
                if (leftInset >= maxInset) return TaskbarEdge.Left;
                return TaskbarEdge.Right;
            }

            // 2. Auto-hide taskbar fallback: query Shell AppBar edge directly.
            try
            {
                var abd = new APPBARDATA { cbSize = (uint)Marshal.SizeOf<APPBARDATA>() };
                if (SHAppBarMessage(AbmGetTaskbarPos, ref abd) != UIntPtr.Zero)
                {
                    return abd.uEdge switch
                    {
                        AbeTop => TaskbarEdge.Top,
                        AbeLeft => TaskbarEdge.Left,
                        AbeRight => TaskbarEdge.Right,
                        _ => TaskbarEdge.Bottom
                    };
                }
            }
            catch { }

            // 3. Final fallback: if cursor is right against an edge on an auto-hide monitor, infer from cursor.
            if (monitorPx.Contains(new Point(cursorPx.X, cursorPx.Y)))
            {
                double distBottom = monitorPx.Bottom - cursorPx.Y;
                double distTop = cursorPx.Y - monitorPx.Top;
                double distLeft = cursorPx.X - monitorPx.Left;
                double distRight = monitorPx.Right - cursorPx.X;
                double minDist = Math.Min(Math.Min(distBottom, distTop), Math.Min(distLeft, distRight));
                if (minDist <= 64)
                {
                    if (distTop <= minDist) return TaskbarEdge.Top;
                    if (distLeft <= minDist) return TaskbarEdge.Left;
                    if (distRight <= minDist) return TaskbarEdge.Right;
                }
            }

            return TaskbarEdge.Bottom;
        }

        private static bool IsPerMonitorDpiAware()
        {
            try
            {
                return GetAwarenessFromDpiAwarenessContext(GetThreadDpiAwarenessContext()) == DpiAwarenessPerMonitorAware;
            }
            catch
            {
                return false;
            }
        }

        private static double GetSystemDpi()
        {
            try
            {
                uint dpi = GetDpiForSystem();
                if (dpi >= 96) return dpi;
            }
            catch { }
            return 96.0;
        }

        /// <summary>
        /// Positions <paramref name="window"/> on <paramref name="monitor"/> anchored next to whichever edge
        /// hosts the taskbar (Bottom, Top, Left, or Right), centered on the cursor when invoked from the taskbar
        /// and clamped cleanly inside the monitor's work area while reserving room for companion panels.
        /// Uses physical pixels via Win32 <c>SetWindowPos</c> so multi-monitor mixed-DPI setups stay exact.
        /// </summary>
        public static void PositionNearTaskbar(
            Window window,
            MonitorPlacementInfo monitor,
            ref double anchorXPx,
            ref double anchorYPx,
            ref IntPtr lastMonitorHandle,
            double extraRightWidthDip = 0,
            bool allowCursorAnchorUpdate = false,
            bool allowTaskbarIconLookup = false,
            double extraLeftWidthDip = 0)
        {
            double scaleX = monitor.DpiX / 96.0;
            double scaleY = monitor.DpiY / 96.0;

            double edgeMarginPx = DisplayScaleService.TaskbarEdgeMargin * scaleX;
            double edgeMarginYPx = DisplayScaleService.TaskbarEdgeMargin * scaleY;
            double cursorZonePx = TaskbarCursorZoneDip * scaleX;

            double winWPx = window.Width * scaleX;
            double winHPx = window.Height * scaleY;
            double extraLeftPx = Math.Max(0, extraLeftWidthDip) * scaleX;
            double extraRightPx = Math.Max(0, extraRightWidthDip) * scaleX;
            double totalGroupWPx = winWPx + extraRightPx;

            // Reset saved anchors when switching to a different monitor
            if (lastMonitorHandle != monitor.Handle)
            {
                anchorXPx = double.NaN;
                anchorYPx = double.NaN;
                lastMonitorHandle = monitor.Handle;
            }

            POINT cursorPx = default;
            bool hasCursor = allowCursorAnchorUpdate && GetCursorPos(out cursorPx);
            bool cursorOnMonitor = hasCursor && monitor.MonitorPx.Contains(new Point(cursorPx.X, cursorPx.Y));

            Rect work = monitor.WorkPx;
            bool cursorInTaskbarZone = cursorOnMonitor && monitor.TaskbarEdge switch
            {
                TaskbarEdge.Top   => cursorPx.Y <= work.Top + cursorZonePx,
                TaskbarEdge.Left  => cursorPx.X <= work.Left + cursorZonePx,
                TaskbarEdge.Right => cursorPx.X >= work.Right - cursorZonePx,
                _                 => cursorPx.Y >= work.Bottom - cursorZonePx
            };

            bool hasIconCenter = false;
            Point iconCenterPx = default;
            if (allowTaskbarIconLookup && !cursorInTaskbarZone)
            {
                hasIconCenter = TryGetTaskbarIconCenterPx(monitor.Handle, out iconCenterPx);
            }
            double targetLeftPx;
            double targetTopPx;

            switch (monitor.TaskbarEdge)
            {
                case TaskbarEdge.Top:
                    if (cursorOnMonitor && cursorPx.Y <= work.Top + cursorZonePx)
                    {
                        anchorXPx = cursorPx.X - (winWPx / 2.0);
                    }
                    else if (hasIconCenter)
                    {
                        anchorXPx = iconCenterPx.X - (winWPx / 2.0);
                    }
                    else if (double.IsNaN(anchorXPx))
                    {
                        anchorXPx = work.Left + edgeMarginPx;
                    }

                    targetLeftPx = ClampRange(anchorXPx, work.Left + edgeMarginPx + extraLeftPx, work.Right - totalGroupWPx - edgeMarginPx);
                    targetTopPx = work.Top + edgeMarginYPx;
                    break;

                case TaskbarEdge.Left:
                    if (cursorOnMonitor && cursorPx.X <= work.Left + cursorZonePx)
                    {
                        anchorYPx = cursorPx.Y - (winHPx / 2.0);
                    }
                    else if (hasIconCenter)
                    {
                        anchorYPx = iconCenterPx.Y - (winHPx / 2.0);
                    }
                    else if (double.IsNaN(anchorYPx))
                    {
                        anchorYPx = work.Top + edgeMarginYPx;
                    }

                    targetLeftPx = work.Left + edgeMarginPx + extraLeftPx;
                    targetTopPx = ClampRange(anchorYPx, work.Top + edgeMarginYPx, work.Bottom - winHPx - edgeMarginYPx);
                    break;

                case TaskbarEdge.Right:
                    if (cursorOnMonitor && cursorPx.X >= work.Right - cursorZonePx)
                    {
                        anchorYPx = cursorPx.Y - (winHPx / 2.0);
                    }
                    else if (hasIconCenter)
                    {
                        anchorYPx = iconCenterPx.Y - (winHPx / 2.0);
                    }
                    else if (double.IsNaN(anchorYPx))
                    {
                        anchorYPx = work.Top + edgeMarginYPx;
                    }

                    targetLeftPx = Math.Max(work.Left + edgeMarginPx + extraLeftPx, work.Right - totalGroupWPx - edgeMarginPx);
                    targetTopPx = ClampRange(anchorYPx, work.Top + edgeMarginYPx, work.Bottom - winHPx - edgeMarginYPx);
                    break;

                default: // TaskbarEdge.Bottom
                    if (cursorOnMonitor && cursorPx.Y >= work.Bottom - cursorZonePx)
                    {
                        anchorXPx = cursorPx.X - (winWPx / 2.0);
                    }
                    else if (hasIconCenter)
                    {
                        anchorXPx = iconCenterPx.X - (winWPx / 2.0);
                    }
                    else if (double.IsNaN(anchorXPx))
                    {
                        anchorXPx = work.Left + edgeMarginPx + extraLeftPx;
                    }

                    targetLeftPx = ClampRange(anchorXPx, work.Left + edgeMarginPx + extraLeftPx, work.Right - totalGroupWPx - edgeMarginPx);
                    targetTopPx = work.Bottom - winHPx - edgeMarginYPx;
                    break;
            }

            MoveWindowPhysical(window, targetLeftPx, targetTopPx, monitor);
        }

        /// <summary>
        /// Places a companion panel (<see cref="Views.GameInfoWindow"/> or <see cref="Views.ShelfWindow"/>)
        /// immediately to the right of the previous window on the same monitor in physical pixels,
        /// returning the updated right edge X coordinate in physical pixels.
        /// </summary>
        public static double PositionCompanionRightOf(Window companion, double currentLeftPx, double topPx, MonitorPlacementInfo monitor, double gapDip)
        {
            MoveWindowPhysical(companion, currentLeftPx, topPx, monitor);

            double scaleX = monitor.DpiX / 96.0;
            IntPtr hwnd = new WindowInteropHelper(companion).Handle;
            if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out RECT rect) && rect.Right > rect.Left)
            {
                return rect.Right + (gapDip * scaleX);
            }

            return currentLeftPx + ((companion.Width + gapDip) * scaleX);
        }

        /// <summary>
        /// Gets the physical pixel rectangle of a shown window (or falls back to DIP * monitor DPI).
        /// </summary>
        public static Rect GetWindowPhysicalRect(Window window, MonitorPlacementInfo monitor)
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out RECT rect) && rect.Right > rect.Left && rect.Bottom > rect.Top)
            {
                return new Rect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
            }

            double scaleX = monitor.DpiX / 96.0;
            double scaleY = monitor.DpiY / 96.0;
            return new Rect(window.Left * scaleX, window.Top * scaleY, window.Width * scaleX, window.Height * scaleY);
        }

        private static void MoveWindowPhysical(Window window, double physLeft, double physTop, MonitorPlacementInfo monitor)
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero)
            {
                // Move via Win32 physical pixels (handles cross-monitor & mixed-DPI transitions cleanly).
                // If moving between monitors with different DPI, WPF's WM_DPICHANGED may resize the window;
                // a second SetWindowPos ensures the exact final pixel position after DPI settles.
                IntPtr prevMon = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
                SetWindowPos(hwnd, IntPtr.Zero, (int)Math.Round(physLeft), (int)Math.Round(physTop), 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);

                if (prevMon != monitor.Handle)
                {
                    SetWindowPos(hwnd, IntPtr.Zero, (int)Math.Round(physLeft), (int)Math.Round(physTop), 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
                }
                return;
            }

            // Fallback before HWND is created
            window.Left = physLeft * 96.0 / monitor.DpiX;
            window.Top = physTop * 96.0 / monitor.DpiY;
        }

        private static double ClampRange(double value, double min, double max)
        {
            if (max < min) return min;
            return Math.Max(min, Math.Min(value, max));
        }

        /// <summary>
        /// Checks whether the left or right physical mouse button is currently pressed.
        /// </summary>
        public static bool IsMouseButtonDown()
        {
            return (GetAsyncKeyState(VkLeftButton) & 0x8000) != 0 ||
                   (GetAsyncKeyState(VkRightButton) & 0x8000) != 0;
        }

        /// <summary>
        /// Returns true if the physical cursor position falls outside the main window AND all visible companion windows.
        /// Using physical pixel rectangles avoids any coordinate drift on mixed-DPI multi-monitor setups.
        /// </summary>
        public static bool IsCursorOutsideAllWindows(Window primaryWindow, IEnumerable<Window> companionWindows)
        {
            if (!GetCursorPos(out POINT cursorPx)) return false;

            if (IsPhysicalPointInsideWindow(cursorPx, primaryWindow))
                return false;

            foreach (Window w in companionWindows)
            {
                if (w.IsVisible && IsPhysicalPointInsideWindow(cursorPx, w))
                    return false;
            }

            return true;
        }

        private static bool IsPhysicalPointInsideWindow(POINT pt, Window window)
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out RECT rect))
            {
                return pt.X >= rect.Left && pt.X <= rect.Right &&
                       pt.Y >= rect.Top && pt.Y <= rect.Bottom;
            }

            return false;
        }

        /// <summary>
        /// Runs a smooth slide + fade transition moving away from (when opening) or back toward (when closing)
        /// the monitor edge where the taskbar is docked (Bottom, Top, Left, or Right).
        /// </summary>
        public static void BeginTaskbarSlideAnimation(
            TranslateTransform slideTransform,
            UIElement contentElement,
            TaskbarEdge edge,
            bool isOpening,
            double slideOffset,
            int slideDurationMs,
            int fadeDurationMs,
            Action? onCompleted = null)
        {
            bool horizontal = edge == TaskbarEdge.Left || edge == TaskbarEdge.Right;
            double signedOffset = edge switch
            {
                TaskbarEdge.Top => -slideOffset,
                TaskbarEdge.Left => -slideOffset,
                _ => slideOffset // Bottom (+Y) and Right (+X)
            };

            // Reset the orthogonal axis so switching taskbar edges never leaves a stale offset
            if (horizontal)
            {
                slideTransform.BeginAnimation(TranslateTransform.YProperty, null);
                slideTransform.Y = 0;
            }
            else
            {
                slideTransform.BeginAnimation(TranslateTransform.XProperty, null);
                slideTransform.X = 0;
            }

            var slideAnimation = new DoubleAnimation
            {
                From = isOpening ? signedOffset : 0,
                To = isOpening ? 0 : signedOffset,
                Duration = TimeSpan.FromMilliseconds(slideDurationMs),
                EasingFunction = new CubicEase { EasingMode = isOpening ? EasingMode.EaseOut : EasingMode.EaseIn }
            };

            var fadeAnimation = new DoubleAnimation
            {
                From = isOpening ? 0 : 1,
                To = isOpening ? 1 : 0,
                Duration = TimeSpan.FromMilliseconds(fadeDurationMs)
            };

            if (onCompleted != null)
            {
                fadeAnimation.Completed += (_, _) => onCompleted();
            }

            DependencyProperty axisProp = horizontal ? TranslateTransform.XProperty : TranslateTransform.YProperty;
            slideTransform.BeginAnimation(axisProp, slideAnimation);
            contentElement.BeginAnimation(UIElement.OpacityProperty, fadeAnimation);
        }

        /// <summary>
        /// Compacts the managed heap (including LOH) and asks Windows to trim unused pages
        /// from the process working set while GameBox sits hidden in the background.
        /// </summary>
        public static void TrimWorkingSet()
        {
            try
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

                using var proc = Process.GetCurrentProcess();
                SetProcessWorkingSetSize(proc.Handle, (IntPtr)(-1), (IntPtr)(-1));
            }
            catch { }
        }
    }
}
