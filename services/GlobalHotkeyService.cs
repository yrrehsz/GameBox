using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace GameBox.Services
{
    /// <summary>
    /// Registers a zero-CPU, OS-managed global keyboard hotkey (<c>Left Alt + G</c>) using a
    /// hidden message-only <see cref="HwndSource"/> so it works immediately even when GameBox
    /// starts in <c>--background</c> mode before the main window is ever shown.
    /// </summary>
    internal sealed class GlobalHotkeyService : IDisposable
    {
        private const int HotkeyId = 0x4742; // "GB"
        private const int WmHotkey = 0x0312;
        private const uint ModAlt = 0x0001;
        private const uint ModNoRepeat = 0x4000;
        private const uint VkG = 0x47;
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
        private bool _disposed;

        public GlobalHotkeyService(Action onToggleRequested)
        {
            _onToggleRequested = onToggleRequested ?? throw new ArgumentNullException(nameof(onToggleRequested));
        }

        /// <summary>
        /// Creates the hidden message-only window on the UI thread and registers <c>Left Alt + G</c>.
        /// </summary>
        public void Start()
        {
            if (_disposed || _messageWindow != null) return;

            var parameters = new HwndSourceParameters("GameBox_GlobalHotkeyHost")
            {
                Width = 0,
                Height = 0,
                WindowStyle = 0,
                ParentWindow = HwndMessage
            };

            _messageWindow = new HwndSource(parameters);
            _messageWindow.AddHook(WndProc);
            _isRegistered = RegisterHotKey(_messageWindow.Handle, HotkeyId, ModAlt | ModNoRepeat, VkG);
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
            {
                // Ensure Left Alt specifically is held (ignores Right Alt)
                if ((GetAsyncKeyState(VkLMenu) & 0x8000) != 0)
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
