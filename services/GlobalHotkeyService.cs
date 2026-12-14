using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace GameBox.Services
{
    /// <summary>
    /// Registers a zero-CPU, OS-managed global keyboard hotkey (default <c>Left Alt + G</c>) using a
    /// hidden message-only <see cref="HwndSource"/> so it works immediately even when GameBox
    /// starts in <c>--background</c> mode before the main window is ever shown.
    /// </summary>
    internal sealed class GlobalHotkeyService : IDisposable
    {
        private const int HotkeyId = 0x4742; // "GB"
        private const int WmHotkey = 0x0312;

        private const uint ModAlt = 0x0001;
        private const uint ModControl = 0x0002;
        private const uint ModShift = 0x0004;
        private const uint ModWin = 0x0008;
        private const uint ModNoRepeat = 0x4000;
        private const int VkLMenu = 0xA4; // Left Alt

        private static readonly IntPtr HwndMessage = new(-3);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        private readonly Action _onToggleRequested;
        private HwndSource? _messageWindow;
        private bool _isRegistered;
        private bool _requireLeftAltOnly = true;
        private bool _disposed;

        public GlobalHotkeyService(Action onToggleRequested)
        {
            _onToggleRequested = onToggleRequested ?? throw new ArgumentNullException(nameof(onToggleRequested));
        }

        /// <summary>
        /// Creates the hidden message-only window on the UI thread and registers the configured global hotkey.
        /// </summary>
        public bool Start(string modifier = "LeftAlt", string key = "G")
        {
            if (_disposed) return false;

            if (_messageWindow == null)
            {
                var parameters = new HwndSourceParameters("GameBox_GlobalHotkeyHost")
                {
                    Width = 0,
                    Height = 0,
                    WindowStyle = 0,
                    ParentWindow = HwndMessage
                };

                _messageWindow = new HwndSource(parameters);
                _messageWindow.AddHook(WndProc);
            }

            return UpdateShortcut(modifier, key);
        }

        /// <summary>
        /// Unregisters any previous hotkey and registers the newly selected modifier + key combination.
        /// Returns <c>true</c> if registered cleanly or disabled, <c>false</c> if another application owns the hotkey.
        /// </summary>
        public bool UpdateShortcut(string? modifier, string? key)
        {
            if (_disposed || _messageWindow == null || _messageWindow.Handle == IntPtr.Zero)
                return false;

            if (_isRegistered)
            {
                UnregisterHotKey(_messageWindow.Handle, HotkeyId);
                _isRegistered = false;
            }

            string modNorm = (modifier ?? "LeftAlt").Trim();
            if (string.Equals(modNorm, "Disabled", StringComparison.OrdinalIgnoreCase))
            {
                _requireLeftAltOnly = false;
                return true;
            }

            uint fsModifiers = ParseModifiers(modNorm, out bool requireLeftAlt);
            uint vk = ParseVirtualKey(key);
            if (fsModifiers == 0 || vk == 0)
                return false;

            _requireLeftAltOnly = requireLeftAlt;
            _isRegistered = RegisterHotKey(_messageWindow.Handle, HotkeyId, fsModifiers | ModNoRepeat, vk);
            return _isRegistered;
        }

        private static uint ParseModifiers(string modifier, out bool requireLeftAlt)
        {
            requireLeftAlt = false;
            switch (modifier.ToLowerInvariant())
            {
                case "leftalt":
                    requireLeftAlt = true;
                    return ModAlt;
                case "alt":
                    return ModAlt;
                case "ctrl":
                    return ModControl;
                case "ctrlalt":
                    return ModControl | ModAlt;
                case "ctrlshift":
                    return ModControl | ModShift;
                case "altshift":
                    return ModAlt | ModShift;
                case "winalt":
                    return ModWin | ModAlt;
                default:
                    requireLeftAlt = true;
                    return ModAlt;
            }
        }

        private static uint ParseVirtualKey(string? key)
        {
            string k = (key ?? "G").Trim().ToUpperInvariant();
            if (k.Length == 1 && k[0] >= 'A' && k[0] <= 'Z')
                return k[0];

            return k switch
            {
                "SPACE" => 0x20,
                "TAB"   => 0x09,
                "F1"    => 0x70,
                "F2"    => 0x71,
                "F3"    => 0x72,
                "F4"    => 0x73,
                "F5"    => 0x74,
                "F6"    => 0x75,
                "F7"    => 0x76,
                "F8"    => 0x77,
                "F9"    => 0x78,
                "F10"   => 0x79,
                "F11"   => 0x7A,
                "F12"   => 0x7B,
                _       => 0x47 // Default 'G'
            };
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
            {
                if (!_requireLeftAltOnly || (GetAsyncKeyState(VkLMenu) & 0x8000) != 0)
                {
                    _onToggleRequested();
                }
                handled = true;
            }

            return IntPtr.Zero;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            if (_messageWindow != null)
            {
                if (_isRegistered && _messageWindow.Handle != IntPtr.Zero)
                {
                    UnregisterHotKey(_messageWindow.Handle, HotkeyId);
                    _isRegistered = false;
                }

                _messageWindow.RemoveHook(WndProc);
                _messageWindow.Dispose();
                _messageWindow = null;
            }
        }
    }
}
