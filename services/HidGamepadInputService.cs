using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace GameBox.Services
{
    /// <summary>
    /// Normalized gamepad snapshot matching XInput ranges:
    /// buttons use XINPUT_GAMEPAD_* bitmasks, triggers 0..255, thumbsticks -32768..32767 (Y positive = UP).
    /// </summary>
    public struct NormalizedGamepadState
    {
        public ushort Buttons;
        public byte LeftTrigger;
        public byte RightTrigger;
        public short ThumbLX;
        public short ThumbLY;
        public short ThumbRX;
        public short ThumbRY;
    }

    public sealed class HidDeviceDescriptor
    {
        public required IntPtr RawInputHandle { get; init; }
        public required string UniqueId { get; init; }
        public required string RawPath { get; init; }
        public required ControllerType Type { get; init; }
        public required uint VendorId { get; init; }
        public required uint ProductId { get; init; }
        public required bool IsBluetooth { get; init; }
    }

    /// <summary>
    /// Zero-dependency, event-driven Win32 RawInput (WM_INPUT + RIDEV_INPUTSINK) reader for native HID
    /// gamepads that do not expose XInput (DualSense, DualSense Edge, Nintendo Switch Pro Controller, DualShock 4).
    /// Works even while GameBox is hidden in the background so controller toggle shortcuts always respond.
    /// </summary>
    public sealed class HidGamepadInputService : IDisposable
    {
        // XInput-compatible button masks (identical to ControllerDetector)
        private const ushort BTN_DPAD_UP        = 0x0001;
        private const ushort BTN_DPAD_DOWN      = 0x0002;
        private const ushort BTN_DPAD_LEFT      = 0x0004;
        private const ushort BTN_DPAD_RIGHT     = 0x0008;
        private const ushort BTN_START          = 0x0010;
        private const ushort BTN_BACK           = 0x0020;
        private const ushort BTN_LEFT_THUMB     = 0x0040;
        private const ushort BTN_RIGHT_THUMB    = 0x0080;
        private const ushort BTN_LEFT_SHOULDER  = 0x0100;
        private const ushort BTN_RIGHT_SHOULDER = 0x0200;
        private const ushort BTN_GUIDE          = 0x0400;
        private const ushort BTN_A              = 0x1000;
        private const ushort BTN_B              = 0x2000;
        private const ushort BTN_X              = 0x4000;
        private const ushort BTN_Y              = 0x8000;

        private const int WM_INPUT = 0x00FF;
        private const uint RID_INPUT = 0x10000003;
        private const uint RIM_TYPEHID = 2;
        private const uint RIDEV_INPUTSINK = 0x00000100;
        private const uint RIDEV_REMOVE = 0x00000001;
        private static readonly IntPtr HWND_MESSAGE = new(-3);

        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;
        private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTDEVICE
        {
            public ushort usUsagePage;
            public ushort usUsage;
            public uint dwFlags;
            public IntPtr hwndTarget;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTHEADER
        {
            public uint dwType;
            public uint dwSize;
            public IntPtr hDevice;
            public IntPtr wParam;
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RegisterRawInputDevices(
            [In] RAWINPUTDEVICE[] pRawInputDevices,
            uint uiNumDevices,
            uint cbSize);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetRawInputData(
            IntPtr hRawInput,
            uint uiCommand,
            [Out] byte[]? pData,
            ref uint pcbSize,
            uint cbSizeHeader);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WriteFile(
            IntPtr hFile,
            byte[] lpBuffer,
            uint nNumberOfBytesToWrite,
            out uint lpNumberOfBytesWritten,
            IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        private static readonly uint RawInputHeaderSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
        private static readonly uint RawInputDeviceSize = (uint)Marshal.SizeOf<RAWINPUTDEVICE>();

        private readonly object _stateLock = new();
        private readonly Dictionary<IntPtr, HidDeviceDescriptor> _devicesByHandle = new();
        private readonly Dictionary<string, NormalizedGamepadState> _statesByUniqueId = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _initializedProUsbPaths = new(StringComparer.OrdinalIgnoreCase);

        private HwndSource? _hwndSource;
        private byte[] _rawInputBuffer = new byte[256];
        private bool _started;
        private bool _disposed;

        /// <summary>
        /// Creates the hidden message-only window on the WPF UI thread and registers background RawInput
        /// listeners for HID Gamepads (0x01:0x05) and Joysticks (0x01:0x04).
        /// </summary>
        public void Start()
        {
            if (_disposed || _started) return;

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted) return;

            if (dispatcher.CheckAccess())
                InitializeMessageSinkOnUiThread();
            else
                dispatcher.BeginInvoke(InitializeMessageSinkOnUiThread);
        }

        private void InitializeMessageSinkOnUiThread()
        {
            if (_disposed || _started) return;

            try
            {
                var parameters = new HwndSourceParameters("GameBoxHidInputSink")
                {
                    Width = 0,
                    Height = 0,
                    PositionX = 0,
                    PositionY = 0,
                    WindowStyle = 0,
                    ParentWindow = HWND_MESSAGE
                };

                _hwndSource = new HwndSource(parameters);
                _hwndSource.AddHook(WndProc);

                var devices = new[]
                {
                    new RAWINPUTDEVICE
                    {
                        usUsagePage = 0x01,
                        usUsage = 0x05, // Gamepad
                        dwFlags = RIDEV_INPUTSINK,
                        hwndTarget = _hwndSource.Handle
                    },
                    new RAWINPUTDEVICE
                    {
                        usUsagePage = 0x01,
                        usUsage = 0x04, // Joystick
                        dwFlags = RIDEV_INPUTSINK,
                        hwndTarget = _hwndSource.Handle
                    }
                };

                RegisterRawInputDevices(devices, (uint)devices.Length, RawInputDeviceSize);
                _started = true;
            }
            catch
            {
                // Non-fatal: XInput controllers continue working even if RawInput registration fails
            }
        }

        /// <summary>
        /// Updates the active table of non-XInput HID controllers tracked by RawInput.
        /// Also sends the standard USB HID wake-up handshake once to wired Nintendo Switch Pro Controllers.
        /// </summary>
        public void UpdateTrackedDevices(List<HidDeviceDescriptor> descriptors)
        {
            List<string>? proUsbToInit = null;

            lock (_stateLock)
            {
                _devicesByHandle.Clear();
                var activeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var desc in descriptors)
                {
                    if (desc.RawInputHandle == IntPtr.Zero || string.IsNullOrWhiteSpace(desc.UniqueId))
                        continue;

                    _devicesByHandle[desc.RawInputHandle] = desc;
                    activeIds.Add(desc.UniqueId);

                    // Wired Switch Pro Controller needs a 2-byte USB HID handshake before it streams input reports
                    if (desc.VendorId == 0x057E && desc.ProductId == 0x2009 && !desc.IsBluetooth &&
                        !string.IsNullOrWhiteSpace(desc.RawPath) &&
                        _initializedProUsbPaths.Add(desc.RawPath))
                    {
                        proUsbToInit ??= new List<string>();
                        proUsbToInit.Add(desc.RawPath);
                    }
                }

                // Prune disconnected controller states
                var staleIds = new List<string>();
                foreach (var id in _statesByUniqueId.Keys)
                {
                    if (!activeIds.Contains(id))
                        staleIds.Add(id);
                }
                foreach (var id in staleIds)
                {
                    _statesByUniqueId.Remove(id);
                }

                // Prune disconnected USB Pro Controller init paths so re-plugging re-sends handshake
                if (_initializedProUsbPaths.Count > 0)
                {
                    var currentPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var d in descriptors)
                    {
                        if (!string.IsNullOrWhiteSpace(d.RawPath))
                            currentPaths.Add(d.RawPath);
                    }
                    _initializedProUsbPaths.RemoveWhere(p => !currentPaths.Contains(p));
                }
            }

            if (proUsbToInit != null)
            {
                foreach (string path in proUsbToInit)
                {
                    TryInitializeSwitchProUsb(path);
                }
            }
        }

        /// <summary>
        /// Copies the latest normalized input state for all tracked native HID controllers.
        /// </summary>
        public void CopyLatestStates(List<(string UniqueId, NormalizedGamepadState State)> destination)
        {
            destination.Clear();
            lock (_stateLock)
            {
                foreach (var kv in _statesByUniqueId)
                {
                    destination.Add((kv.Key, kv.Value));
                }
            }
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_INPUT)
            {
                ProcessRawInputMessage(lParam);
            }
            return IntPtr.Zero;
        }

        private void ProcessRawInputMessage(IntPtr hRawInput)
        {
            uint size = 0;
            if (GetRawInputData(hRawInput, RID_INPUT, null, ref size, RawInputHeaderSize) != 0 || size == 0)
                return;

            if (size > _rawInputBuffer.Length)
                _rawInputBuffer = new byte[Math.Max(size + 64, 512)];

            uint bytesRead = GetRawInputData(hRawInput, RID_INPUT, _rawInputBuffer, ref size, RawInputHeaderSize);
            if (bytesRead == uint.MaxValue || bytesRead < RawInputHeaderSize + 8)
                return;

            // Parse RAWINPUTHEADER manually from buffer (x64: dwType@0, dwSize@4, hDevice@8; x86: hDevice@8)
            uint dwType = BitConverter.ToUInt32(_rawInputBuffer, 0);
            if (dwType != RIM_TYPEHID)
                return;

            IntPtr hDevice = IntPtr.Size == 8
                ? new IntPtr(BitConverter.ToInt64(_rawInputBuffer, 8))
                : new IntPtr(BitConverter.ToInt32(_rawInputBuffer, 8));

            HidDeviceDescriptor? desc;
            lock (_stateLock)
            {
                if (!_devicesByHandle.TryGetValue(hDevice, out desc))
                    return;
            }

            int hidOffset = (int)RawInputHeaderSize;
            uint dwSizeHid = BitConverter.ToUInt32(_rawInputBuffer, hidOffset);
            uint dwCount = BitConverter.ToUInt32(_rawInputBuffer, hidOffset + 4);
            int reportOffset = hidOffset + 8;

            if (dwSizeHid == 0 || dwCount == 0 || reportOffset + dwSizeHid > bytesRead)
                return;

            // Parse the last report in the batch (most recent state)
            int lastReportStart = reportOffset + (int)((dwCount - 1) * dwSizeHid);
            if (lastReportStart + dwSizeHid > bytesRead)
                return;

            var report = new ReadOnlySpan<byte>(_rawInputBuffer, lastReportStart, (int)dwSizeHid);
            if (TryParseHidReport(desc, report, out NormalizedGamepadState parsed))
            {
                lock (_stateLock)
                {
                    _statesByUniqueId[desc.UniqueId] = parsed;
                }
            }
        }

        private static bool TryParseHidReport(HidDeviceDescriptor desc, ReadOnlySpan<byte> report, out NormalizedGamepadState state)
        {
            state = default;
            if (report.Length < 8) return false;

            // Sony DualSense (0x0CE6) & DualSense Edge (0x0DF2)
            if (desc.VendorId == 0x054C && (desc.ProductId == 0x0CE6 || desc.ProductId == 0x0DF2))
            {
                return TryParseDualSense(report, out state);
            }

            // Nintendo Switch Pro Controller (0x2009)
            if (desc.VendorId == 0x057E && desc.ProductId == 0x2009)
            {
                return TryParseSwitchPro(report, out state);
            }

            // Sony DualShock 4 v1/v2 (0x05C4 / 0x09CC)
            if (desc.VendorId == 0x054C && (desc.ProductId == 0x05C4 || desc.ProductId == 0x09CC))
            {
                return TryParseDualShock4(report, out state);
            }

            return false;
        }

        private static bool TryParseDualSense(ReadOnlySpan<byte> r, out NormalizedGamepadState s)
        {
            s = default;
            byte reportId = r[0];

            if (reportId == 0x01 && r.Length >= 64)
            {
                // USB full report (64 bytes)
                s.ThumbLX = ByteAxisToShort(r[1], invert: false);
                s.ThumbLY = ByteAxisToShort(r[2], invert: true);
                s.ThumbRX = ByteAxisToShort(r[3], invert: false);
                s.ThumbRY = ByteAxisToShort(r[4], invert: true);
                s.LeftTrigger = r[5];
                s.RightTrigger = r[6];
                s.Buttons = ParsePlayStationButtons(r[8], r[9], r[10]);
                return true;
            }

            if (reportId == 0x31 && r.Length >= 12)
            {
                // Bluetooth full report (78 bytes): same layout as USB shifted by +1 byte
                s.ThumbLX = ByteAxisToShort(r[2], invert: false);
                s.ThumbLY = ByteAxisToShort(r[3], invert: true);
                s.ThumbRX = ByteAxisToShort(r[4], invert: false);
                s.ThumbRY = ByteAxisToShort(r[5], invert: true);
                s.LeftTrigger = r[6];
                s.RightTrigger = r[7];
                s.Buttons = ParsePlayStationButtons(r[9], r[10], r[11]);
                return true;
            }

            if (reportId == 0x01 && r.Length >= 10)
            {
                // Bluetooth short/simple report (10 bytes): triggers sit after buttons
                s.ThumbLX = ByteAxisToShort(r[1], invert: false);
                s.ThumbLY = ByteAxisToShort(r[2], invert: true);
                s.ThumbRX = ByteAxisToShort(r[3], invert: false);
                s.ThumbRY = ByteAxisToShort(r[4], invert: true);
                s.Buttons = ParsePlayStationButtons(r[5], r[6], r[7]);
                s.LeftTrigger = r[8];
                s.RightTrigger = r[9];
                return true;
            }

            return false;
        }

        private static bool TryParseDualShock4(ReadOnlySpan<byte> r, out NormalizedGamepadState s)
        {
            s = default;
            byte reportId = r[0];

            if (reportId == 0x01 && r.Length >= 10)
            {
                s.ThumbLX = ByteAxisToShort(r[1], invert: false);
                s.ThumbLY = ByteAxisToShort(r[2], invert: true);
                s.ThumbRX = ByteAxisToShort(r[3], invert: false);
                s.ThumbRY = ByteAxisToShort(r[4], invert: true);
                s.Buttons = ParsePlayStationButtons(r[5], r[6], r[7]);
                s.LeftTrigger = r[8];
                s.RightTrigger = r[9];
                return true;
            }

            if (reportId == 0x11 && r.Length >= 12)
            {
                s.ThumbLX = ByteAxisToShort(r[3], invert: false);
                s.ThumbLY = ByteAxisToShort(r[4], invert: true);
                s.ThumbRX = ByteAxisToShort(r[5], invert: false);
                s.ThumbRY = ByteAxisToShort(r[6], invert: true);
                s.Buttons = ParsePlayStationButtons(r[7], r[8], r[9]);
                s.LeftTrigger = r[10];
                s.RightTrigger = r[11];
                return true;
            }

            return false;
        }

        private static ushort ParsePlayStationButtons(byte b0, byte b1, byte b2)
        {
            ushort buttons = ParseHatSwitch(b0 & 0x0F);

            if ((b0 & 0x10) != 0) buttons |= BTN_X; // Square
            if ((b0 & 0x20) != 0) buttons |= BTN_A; // Cross
            if ((b0 & 0x40) != 0) buttons |= BTN_B; // Circle
            if ((b0 & 0x80) != 0) buttons |= BTN_Y; // Triangle

            if ((b1 & 0x01) != 0) buttons |= BTN_LEFT_SHOULDER;  // L1
            if ((b1 & 0x02) != 0) buttons |= BTN_RIGHT_SHOULDER; // R1
            if ((b1 & 0x10) != 0) buttons |= BTN_BACK;           // Create / Share
            if ((b1 & 0x20) != 0) buttons |= BTN_START;          // Options
            if ((b1 & 0x40) != 0) buttons |= BTN_LEFT_THUMB;     // L3
            if ((b1 & 0x80) != 0) buttons |= BTN_RIGHT_THUMB;    // R3

            if ((b2 & 0x01) != 0) buttons |= BTN_GUIDE;          // PS button

            return buttons;
        }

        private static bool TryParseSwitchPro(ReadOnlySpan<byte> r, out NormalizedGamepadState s)
        {
            s = default;
            byte reportId = r[0];

            if (reportId == 0x3F && r.Length >= 12)
            {
                // Standard Bluetooth HID simple report
                ushort buttons = ParseHatSwitch(r[3] & 0x0F);
                byte b1 = r[1];
                byte b2 = r[2];

                // Positional mapping matching Xbox/DualSense on-screen prompts (bottom=A, right=B, left=X, top=Y)
                if ((b1 & 0x01) != 0) buttons |= BTN_A;              // Nintendo B (bottom)
                if ((b1 & 0x02) != 0) buttons |= BTN_B;              // Nintendo A (right)
                if ((b1 & 0x04) != 0) buttons |= BTN_X;              // Nintendo Y (left)
                if ((b1 & 0x08) != 0) buttons |= BTN_Y;              // Nintendo X (top)
                if ((b1 & 0x10) != 0) buttons |= BTN_LEFT_SHOULDER;  // L
                if ((b1 & 0x20) != 0) buttons |= BTN_RIGHT_SHOULDER; // R
                s.LeftTrigger  = (b1 & 0x40) != 0 ? (byte)255 : (byte)0; // ZL
                s.RightTrigger = (b1 & 0x80) != 0 ? (byte)255 : (byte)0; // ZR

                if ((b2 & 0x01) != 0) buttons |= BTN_BACK;        // Minus
                if ((b2 & 0x02) != 0) buttons |= BTN_START;       // Plus
                if ((b2 & 0x04) != 0) buttons |= BTN_LEFT_THUMB;  // L3
                if ((b2 & 0x08) != 0) buttons |= BTN_RIGHT_THUMB; // R3
                if ((b2 & 0x10) != 0) buttons |= BTN_GUIDE;       // Home

                s.Buttons = buttons;
                s.ThumbLX = UShortAxisToShort((ushort)(r[4] | (r[5] << 8)), invert: false);
                s.ThumbLY = UShortAxisToShort((ushort)(r[6] | (r[7] << 8)), invert: true);
                s.ThumbRX = UShortAxisToShort((ushort)(r[8] | (r[9] << 8)), invert: false);
                s.ThumbRY = UShortAxisToShort((ushort)(r[10] | (r[11] << 8)), invert: true);
                return true;
            }

            if ((reportId == 0x30 || reportId == 0x21) && r.Length >= 12)
            {
                // Full standard input report (USB or BT full mode)
                ushort buttons = 0;
                byte right = r[3];
                byte shared = r[4];
                byte left = r[5];

                if ((right & 0x01) != 0) buttons |= BTN_X;              // Y (left)
                if ((right & 0x02) != 0) buttons |= BTN_Y;              // X (top)
                if ((right & 0x04) != 0) buttons |= BTN_A;              // B (bottom)
                if ((right & 0x08) != 0) buttons |= BTN_B;              // A (right)
                if ((right & 0x40) != 0) buttons |= BTN_RIGHT_SHOULDER; // R
                s.RightTrigger = (right & 0x80) != 0 ? (byte)255 : (byte)0; // ZR

                if ((shared & 0x01) != 0) buttons |= BTN_BACK;        // Minus
                if ((shared & 0x02) != 0) buttons |= BTN_START;       // Plus
                if ((shared & 0x04) != 0) buttons |= BTN_RIGHT_THUMB; // R3
                if ((shared & 0x08) != 0) buttons |= BTN_LEFT_THUMB;  // L3
                if ((shared & 0x10) != 0) buttons |= BTN_GUIDE;       // Home

                if ((left & 0x01) != 0) buttons |= BTN_DPAD_DOWN;
                if ((left & 0x02) != 0) buttons |= BTN_DPAD_UP;
                if ((left & 0x04) != 0) buttons |= BTN_DPAD_RIGHT;
                if ((left & 0x08) != 0) buttons |= BTN_DPAD_LEFT;
                if ((left & 0x40) != 0) buttons |= BTN_LEFT_SHOULDER; // L
                s.LeftTrigger = (left & 0x80) != 0 ? (byte)255 : (byte)0; // ZL

                int lx = r[6] | ((r[7] & 0x0F) << 8);
                int ly = (r[7] >> 4) | (r[8] << 4);
                int rx = r[9] | ((r[10] & 0x0F) << 8);
                int ry = (r[10] >> 4) | (r[11] << 4);

                s.Buttons = buttons;
                s.ThumbLX = TwelveBitAxisToShort(lx);
                s.ThumbLY = TwelveBitAxisToShort(ly);
                s.ThumbRX = TwelveBitAxisToShort(rx);
                s.ThumbRY = TwelveBitAxisToShort(ry);
                return true;
            }

            return false;
        }

        private static ushort ParseHatSwitch(int hat) => hat switch
        {
            0 => BTN_DPAD_UP,
            1 => (ushort)(BTN_DPAD_UP | BTN_DPAD_RIGHT),
            2 => BTN_DPAD_RIGHT,
            3 => (ushort)(BTN_DPAD_DOWN | BTN_DPAD_RIGHT),
            4 => BTN_DPAD_DOWN,
            5 => (ushort)(BTN_DPAD_DOWN | BTN_DPAD_LEFT),
            6 => BTN_DPAD_LEFT,
            7 => (ushort)(BTN_DPAD_UP | BTN_DPAD_LEFT),
            _ => 0
        };

        private static short ByteAxisToShort(byte v, bool invert)
        {
            int centered = (v - 128) * 257;
            if (invert) centered = -centered;
            return (short)Math.Clamp(centered, short.MinValue, short.MaxValue);
        }

        private static short UShortAxisToShort(ushort v, bool invert)
        {
            int centered = v - 32768;
            if (invert) centered = -centered;
            return (short)Math.Clamp(centered, short.MinValue, short.MaxValue);
        }

        private static short TwelveBitAxisToShort(int v)
        {
            // Switch Pro 12-bit sticks typically span ~700..3400 around ~2048; scale cleanly to full signed 16-bit
            int centered = (v - 2048) * 24;
            return (short)Math.Clamp(centered, short.MinValue, short.MaxValue);
        }

        private static void TryInitializeSwitchProUsb(string rawPath)
        {
            IntPtr hFile = INVALID_HANDLE_VALUE;
            try
            {
                hFile = CreateFileW(rawPath, GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (hFile == INVALID_HANDLE_VALUE || hFile == IntPtr.Zero)
                    return;

                // Standard Switch Pro USB HID wake-up: 0x80 0x02 (handshake) + 0x80 0x04 (enable continuous HID reports)
                byte[] handshake = new byte[64];
                handshake[0] = 0x80;
                handshake[1] = 0x02;
                WriteFile(hFile, handshake, (uint)handshake.Length, out _, IntPtr.Zero);

                byte[] enableHid = new byte[64];
                enableHid[0] = 0x80;
                enableHid[1] = 0x04;
                WriteFile(hFile, enableHid, (uint)enableHid.Length, out _, IntPtr.Zero);
            }
            catch
            {
                // Ignore if exclusively opened by another app or already initialized
            }
            finally
            {
                if (hFile != INVALID_HANDLE_VALUE && hFile != IntPtr.Zero)
                    CloseHandle(hFile);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            void Cleanup()
            {
                if (_hwndSource != null)
                {
                    try
                    {
                        var remove = new[]
                        {
                            new RAWINPUTDEVICE { usUsagePage = 0x01, usUsage = 0x05, dwFlags = RIDEV_REMOVE, hwndTarget = IntPtr.Zero },
                            new RAWINPUTDEVICE { usUsagePage = 0x01, usUsage = 0x04, dwFlags = RIDEV_REMOVE, hwndTarget = IntPtr.Zero }
                        };
                        RegisterRawInputDevices(remove, (uint)remove.Length, RawInputDeviceSize);
                    }
                    catch { }

                    try
                    {
                        _hwndSource.RemoveHook(WndProc);
                        _hwndSource.Dispose();
                    }
                    catch { }
                    _hwndSource = null;
                }
            }

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted) return;
            if (dispatcher.CheckAccess()) Cleanup();
            else dispatcher.BeginInvoke(Cleanup);
        }
    }
}
