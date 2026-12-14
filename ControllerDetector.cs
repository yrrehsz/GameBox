using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace GameBox
{
    public enum ControllerType
    {
        None,
        Xbox,
        PlayStation,
        Nintendo,
        Steam,
        Generic
    }

    public enum ControllerButton
    {
        DPadUp,
        DPadDown,
        DPadLeft,
        DPadRight,
        A,
        B,
        X,
        Y,
        LB,
        RB
    }

    public class ControllerInfo
    {
        public string UniqueId { get; set; } = "";
        public int PlayerIndex { get; set; }
        public uint XInputSlot { get; set; } = 0;
        public ControllerType Type { get; set; } = ControllerType.None;
        public string Name { get; set; } = "";
        public string DeviceId { get; set; } = "";
        public string IconImageSource { get; set; } = "";
        public string BadgeColor { get; set; } = "#22FFFFFF";
    }

    public class ControllerDetector
    {
        private const int DPadInitialRepeatDelayMs = 360;
        private const int DPadRepeatIntervalMs = 105;
        private const int ThumbstickThreshold = 15000;
        private const int NormalInputPollMs = 45;
        private const int CursorInputPollMs = 16;

        private const ushort XINPUT_GAMEPAD_DPAD_UP    = 0x0001;
        private const ushort XINPUT_GAMEPAD_DPAD_DOWN  = 0x0002;
        private const ushort XINPUT_GAMEPAD_DPAD_LEFT  = 0x0004;
        private const ushort XINPUT_GAMEPAD_DPAD_RIGHT = 0x0008;
        private const ushort XINPUT_GAMEPAD_START          = 0x0010;
        private const ushort XINPUT_GAMEPAD_BACK           = 0x0020;
        private const ushort XINPUT_GAMEPAD_LEFT_THUMB     = 0x0040;
        private const ushort XINPUT_GAMEPAD_RIGHT_THUMB    = 0x0080;
        private const ushort XINPUT_GAMEPAD_LEFT_SHOULDER  = 0x0100;
        private const ushort XINPUT_GAMEPAD_RIGHT_SHOULDER = 0x0200;
        private const ushort XINPUT_GAMEPAD_GUIDE          = 0x0400;
        private const ushort XINPUT_GAMEPAD_A          = 0x1000;
        private const ushort XINPUT_GAMEPAD_B          = 0x2000;
        private const ushort XINPUT_GAMEPAD_X          = 0x4000;
        private const ushort XINPUT_GAMEPAD_Y          = 0x8000;

        private static readonly (ushort Mask, ControllerButton Button, bool Repeatable)[] MappedButtons =
        {
            (XINPUT_GAMEPAD_DPAD_UP,    ControllerButton.DPadUp,    true),
            (XINPUT_GAMEPAD_DPAD_DOWN,  ControllerButton.DPadDown,  true),
            (XINPUT_GAMEPAD_DPAD_LEFT,  ControllerButton.DPadLeft,  true),
            (XINPUT_GAMEPAD_DPAD_RIGHT, ControllerButton.DPadRight, true),
            (XINPUT_GAMEPAD_A,          ControllerButton.A,         false),
            (XINPUT_GAMEPAD_B,          ControllerButton.B,         false),
            (XINPUT_GAMEPAD_X,              ControllerButton.X,         false),
            (XINPUT_GAMEPAD_Y,              ControllerButton.Y,         false),
            (XINPUT_GAMEPAD_LEFT_SHOULDER,  ControllerButton.LB,        false),
            (XINPUT_GAMEPAD_RIGHT_SHOULDER, ControllerButton.RB,        false),
        };

        private static readonly Regex StripSubInterfaceRegex = new(@"&(IG|MI|COL)_[0-9A-F]{2}", RegexOptions.Compiled);
        private static readonly Regex ExplicitSlotRegex = new(@"IG_0([0-3])", RegexOptions.Compiled);

        private const uint RIM_TYPEHID = 2;
        private const uint RIDI_DEVICENAME = 0x20000007;
        private const uint RIDI_DEVICEINFO = 0x2000000b;
        private static readonly uint RawInputDeviceListSize = (uint)Marshal.SizeOf<RAWINPUTDEVICELIST>();

        private readonly Timer _pollTimer;
        private readonly Timer _inputTimer;
        private readonly Dictionary<string, string> _customIcons;
        private readonly Dictionary<ControllerButton, DateTime> _dpadNextRepeatUtc = new();
        private readonly object _controllersLock = new();
        private readonly Services.ControllerCursorService _cursorService = new();

        private RAWINPUTDEVICELIST[] _rawDeviceBuffer = new RAWINPUTDEVICELIST[64];
        private char[] _deviceNameBuffer = new char[512];
        private ulong _lastHidHash = 0;
        private int _lastXInputMask = -1;
        private int _isPollingDevices = 0;

        private bool _wasComboPressed = false;
        private bool _wasExitCursorComboPressed = false;
        private bool _anyXInputActive = false;
        private volatile bool _isCursorModeActive = false;
        private ushort _previousButtons = 0;
        private int _isPollingInput = 0;
        private string _lastStateSignature = "INIT";
        private volatile int _shortcutMask1 = XINPUT_GAMEPAD_START;
        private volatile int _shortcutMask2 = XINPUT_GAMEPAD_BACK;

        public bool IsCursorModeActive => _isCursorModeActive;

        /// <summary>
        /// Enables or disables controller cursor mode (L-Stick moves mouse, R-Stick scrolls,
        /// RT = Left Click, LT = Right Click, L3 + R3 exits). Switches polling to 60Hz only while active.
        /// </summary>
        public void SetCursorMode(bool enabled)
        {
            if (_isCursorModeActive == enabled) return;

            _isCursorModeActive = enabled;
            if (enabled)
            {
                _cursorService.Reset();
                _wasExitCursorComboPressed = false;
                _dpadNextRepeatUtc.Clear();
                if (_lastXInputMask != 0 || _anyXInputActive)
                {
                    _inputTimer.Change(CursorInputPollMs, CursorInputPollMs);
                }
            }
            else
            {
                _cursorService.ReleaseHeldButtons();
                _previousButtons = 0;
                _dpadNextRepeatUtc.Clear();
                if (_lastXInputMask != 0 || _anyXInputActive)
                {
                    _inputTimer.Change(NormalInputPollMs, NormalInputPollMs);
                }
            }

            OnCursorModeChanged?.Invoke(enabled);
        }

        /// <summary>
        /// Configures the controller button combination used to toggle GameBox (default: Start + Back).
        /// Pass "Disabled" as <paramref name="button1"/> to disable controller toggling, or "None" as
        /// <paramref name="button2"/> for a single-button shortcut (e.g. Guide).
        /// </summary>
        public void UpdateToggleShortcut(string? button1, string? button2)
        {
            string b1 = (button1 ?? "Start").Trim();
            if (string.Equals(b1, "Disabled", StringComparison.OrdinalIgnoreCase))
            {
                _shortcutMask1 = 0;
                _shortcutMask2 = 0;
                return;
            }

            ushort m1 = ParseControllerButtonMask(b1);
            if (m1 == 0) m1 = XINPUT_GAMEPAD_START;

            string b2 = (button2 ?? "Back").Trim();
            ushort m2 = string.Equals(b2, "None", StringComparison.OrdinalIgnoreCase)
                ? (ushort)0
                : ParseControllerButtonMask(b2);

            if (m2 == m1)
                m2 = 0;

            _shortcutMask1 = m1;
            _shortcutMask2 = m2;
        }

        private static ushort ParseControllerButtonMask(string name) => name.ToLowerInvariant() switch
        {
            "start" => XINPUT_GAMEPAD_START,
            "back"  => XINPUT_GAMEPAD_BACK,
            "guide" => XINPUT_GAMEPAD_GUIDE,
            "lb"    => XINPUT_GAMEPAD_LEFT_SHOULDER,
            "rb"    => XINPUT_GAMEPAD_RIGHT_SHOULDER,
            "l3"    => XINPUT_GAMEPAD_LEFT_THUMB,
            "r3"    => XINPUT_GAMEPAD_RIGHT_THUMB,
            "a"     => XINPUT_GAMEPAD_A,
            "b"     => XINPUT_GAMEPAD_B,
            "x"     => XINPUT_GAMEPAD_X,
            "y"     => XINPUT_GAMEPAD_Y,
            _       => 0
        };

        public event Action? OnToggleMenuShortcutPressed;
        public event Action<ControllerButton>? OnButtonPressed;
        public event Action<ControllerButton>? OnButtonReleased;
        public event Action<List<ControllerInfo>>? OnControllersChanged;
        public event Action<bool>? OnCursorModeChanged;

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTDEVICELIST
        {
            public IntPtr hDevice;
            public uint dwType;
        }

        [StructLayout(LayoutKind.Explicit, Size = 32)]
        private struct RID_DEVICE_INFO
        {
            [FieldOffset(0)] public uint cbSize;
            [FieldOffset(4)] public uint dwType;
            [FieldOffset(8)] public uint dwVendorId;
            [FieldOffset(12)] public uint dwProductId;
            [FieldOffset(16)] public uint dwVersionNumber;
            [FieldOffset(20)] public ushort usUsagePage;
            [FieldOffset(22)] public ushort usUsage;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetRawInputDeviceList(
            [Out] RAWINPUTDEVICELIST[]? pRawInputDeviceList,
            ref uint puiNumDevices,
            uint cbSize);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetRawInputDeviceInfo(
            IntPtr hDevice,
            uint uiCommand,
            [Out] char[]? pData,
            ref uint pcbSize);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetRawInputDeviceInfo(
            IntPtr hDevice,
            uint uiCommand,
            ref RID_DEVICE_INFO pData,
            ref uint pcbSize);

        [StructLayout(LayoutKind.Sequential)]
        private struct XINPUT_GAMEPAD
        {
            public ushort wButtons;
            public byte bLeftTrigger;
            public byte bRightTrigger;
            public short sThumbLX;
            public short sThumbLY;
            public short sThumbRX;
            public short sThumbRY;
        }

        [DllImport("xinput1_4.dll", EntryPoint = "#100")]
        private static extern uint XInputGetStateEx(uint dwUserIndex, out XINPUT_STATE pState);

        [StructLayout(LayoutKind.Sequential)]
        private struct XINPUT_STATE
        {
            public uint dwPacketNumber;
            public XINPUT_GAMEPAD Gamepad;
        }

        [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
        private static extern uint XInputGetState(uint dwUserIndex, out XINPUT_STATE pState);

        public ControllerDetector(Dictionary<string, string>? customIcons = null)
        {
            _customIcons = customIcons ?? new Dictionary<string, string>();
            // System.Threading.Timer allocates zero ElapsedEventArgs per tick
            _pollTimer = new Timer(_ => CheckControllers(), null, Timeout.Infinite, Timeout.Infinite);
            _inputTimer = new Timer(_ => CheckControllerShortcuts(), null, Timeout.Infinite, Timeout.Infinite);
        }

        public void Start()
        {
            CheckControllers();
            _pollTimer.Change(2000, 2000);
            if (_lastXInputMask != 0)
            {
                _inputTimer.Change(45, 45);
            }
        }

        private void CheckControllers()
        {
            if (Interlocked.Exchange(ref _isPollingDevices, 1) == 1) return;

            try
            {
                // Zero-allocation fast path: hash connected HID handles + 4-bit XInput slot mask.
                // If no HID device was added/removed and XInput slots didn't change, skip all parsing & allocations.
                int xinputMask = 0;
                for (uint slot = 0; slot < 4; slot++)
                {
                    if (XInputGetState(slot, out _) == 0)
                        xinputMask |= (1 << (int)slot);
                }

                uint deviceCount = 0;
                GetRawInputDeviceList(null, ref deviceCount, RawInputDeviceListSize);
                if (deviceCount > _rawDeviceBuffer.Length)
                {
                    _rawDeviceBuffer = new RAWINPUTDEVICELIST[deviceCount + 16];
                }

                uint filledCount = (uint)_rawDeviceBuffer.Length;
                if (deviceCount > 0)
                {
                    uint res = GetRawInputDeviceList(_rawDeviceBuffer, ref filledCount, RawInputDeviceListSize);
                    if (res == uint.MaxValue) filledCount = 0;
                    else filledCount = res;
                }
                else
                {
                    filledCount = 0;
                }

                ulong hidHash = 14695981039346656037UL;
                for (int i = 0; i < filledCount; i++)
                {
                    if (_rawDeviceBuffer[i].dwType == RIM_TYPEHID)
                    {
                        hidHash ^= (ulong)_rawDeviceBuffer[i].hDevice.ToInt64();
                        hidHash *= 1099511628211UL;
                    }
                }

                if (_lastXInputMask == xinputMask && _lastHidHash == hidHash)
                {
                    return;
                }

                _lastXInputMask = xinputMask;
                _lastHidHash = hidHash;

                // Pause the input polling timer completely when no XInput controller is connected
                _anyXInputActive = xinputMask != 0;
                if (!_anyXInputActive && _isCursorModeActive)
                {
                    SetCursorMode(false);
                }
                int pollMs = _isCursorModeActive ? CursorInputPollMs : NormalInputPollMs;
                _inputTimer.Change(_anyXInputActive ? pollMs : Timeout.Infinite, _anyXInputActive ? pollMs : Timeout.Infinite);

                var controllers = DetectConnectedControllersFromBuffer(filledCount, xinputMask);

                bool changed = false;
                lock (_controllersLock)
                {
                    string signature = string.Join("|", controllers.Select(c => $"{c.UniqueId}:{c.XInputSlot}"));
                    if (signature != _lastStateSignature)
                    {
                        _lastStateSignature = signature;
                        changed = true;
                    }
                }

                if (changed)
                {
                    OnControllersChanged?.Invoke(controllers);
                }
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _isPollingDevices, 0);
            }
        }

        public List<ControllerInfo> DetectConnectedControllers()
        {
            int xinputMask = 0;
            for (uint slot = 0; slot < 4; slot++)
            {
                if (XInputGetState(slot, out _) == 0)
                    xinputMask |= (1 << (int)slot);
            }

            uint deviceCount = 0;
            GetRawInputDeviceList(null, ref deviceCount, RawInputDeviceListSize);
            if (deviceCount > _rawDeviceBuffer.Length)
            {
                _rawDeviceBuffer = new RAWINPUTDEVICELIST[deviceCount + 16];
            }

            uint filledCount = (uint)_rawDeviceBuffer.Length;
            if (deviceCount > 0)
            {
                uint res = GetRawInputDeviceList(_rawDeviceBuffer, ref filledCount, RawInputDeviceListSize);
                filledCount = res == uint.MaxValue ? 0 : res;
            }
            else
            {
                filledCount = 0;
            }

            return DetectConnectedControllersFromBuffer(filledCount, xinputMask);
        }

        private const int MaxDetectedControllers = 4;

        private static readonly (uint Pid, string Hex)[] DualSenseProductIds =
        {
            (0x0CE6, "0CE6"), // DualSense (USB & Bluetooth)
            (0x0DF2, "0DF2")  // DualSense Edge (USB & Bluetooth)
        };

        private static readonly (uint Pid, string Hex)[] ProControllerProductIds =
        {
            (0x2009, "2009")  // Nintendo Switch Pro Controller (USB & Bluetooth)
        };

        private static readonly (uint Pid, string Hex)[] SteamControllerProductIds =
        {
            (0x1102, "1102"), // Steam Controller (Wired USB)
            (0x1142, "1142"), // Steam Controller (Wireless Dongle)
            (0x1106, "1106")  // Steam Controller (BLE / Bluetooth)
        };

        private static readonly (uint Pid, string Hex)[] Xbox360ProductIds =
        {
            (0x028E, "028E"), // Xbox 360 Wired Controller
            (0x028F, "028F"), // Xbox 360 Wireless Controller (Play & Charge)
            (0x0291, "0291"), // Xbox 360 Wireless Receiver
            (0x02A1, "02A1"), // Xbox 360 Wireless Controller via Receiver
            (0x0719, "0719")  // Xbox 360 Wireless Receiver for Windows
        };

        private static readonly (uint Pid, string Hex)[] XboxSeriesProductIds =
        {
            (0x0B12, "0B12"), // Xbox Series X|S Controller (USB / Wireless Adapter)
            (0x0B13, "0B13"), // Xbox Series X|S Controller (Bluetooth)
            (0x0B20, "0B20"), // Xbox Series X|S Controller (Bluetooth LE)
            (0x0B21, "0B21"), // Xbox Series X|S Controller (BLE variant)
            (0x0B22, "0B22")  // Xbox Series X|S Controller (BLE variant)
        };

        private static bool MatchesVendor(bool hasInfo, uint vendorId, string devId, uint expectedVid, string expectedHex)
        {
            return (hasInfo && vendorId == expectedVid)
                || devId.Contains("VID_" + expectedHex, StringComparison.Ordinal)
                || devId.Contains("VID&0002" + expectedHex, StringComparison.Ordinal)
                || devId.Contains("VID&0001" + expectedHex, StringComparison.Ordinal);
        }

        private static bool MatchesAnyProduct(bool hasInfo, uint productId, string devId, (uint Pid, string Hex)[] allowed)
        {
            foreach (var (pid, hex) in allowed)
            {
                if ((hasInfo && productId == pid)
                    || devId.Contains("PID_" + hex, StringComparison.Ordinal)
                    || devId.Contains("PID&" + hex, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        private List<ControllerInfo> DetectConnectedControllersFromBuffer(uint filledCount, int xinputMask)
        {
            var rawList = new List<ControllerInfo>();
            var seenHardwareIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                for (int i = 0; i < filledCount; i++)
                {
                    if (_rawDeviceBuffer[i].dwType != RIM_TYPEHID)
                        continue;

                    IntPtr hDevice = _rawDeviceBuffer[i].hDevice;

                    // Query HID vendor/product/usage info directly from Win32 (no WMI)
                    var devInfo = new RID_DEVICE_INFO { cbSize = 32 };
                    uint infoSize = 32;
                    bool hasInfo = GetRawInputDeviceInfo(hDevice, RIDI_DEVICEINFO, ref devInfo, ref infoSize) != uint.MaxValue;

                    // Only consider Gamepad (0x05) or Joystick (0x04) HID usages on Generic Desktop (0x01)
                    bool isGamepadUsage = hasInfo && devInfo.usUsagePage == 1 && (devInfo.usUsage == 4 || devInfo.usUsage == 5);

                    uint nameLen = 0;
                    GetRawInputDeviceInfo(hDevice, RIDI_DEVICENAME, null, ref nameLen);
                    if (nameLen == 0) continue;

                    if (nameLen > _deviceNameBuffer.Length)
                        _deviceNameBuffer = new char[nameLen + 64];

                    uint charsRead = (uint)_deviceNameBuffer.Length;
                    if (GetRawInputDeviceInfo(hDevice, RIDI_DEVICENAME, _deviceNameBuffer, ref charsRead) == uint.MaxValue || charsRead == 0)
                        continue;

                    int strLen = (int)charsRead;
                    while (strLen > 0 && _deviceNameBuffer[strLen - 1] == '\0') strLen--;
                    if (strLen == 0) continue;

                    string rawPath = new string(_deviceNameBuffer, 0, strLen);
                    // Normalize RawInput path (\\?\HID#VID_...#...#{guid}) to match PnP format (HID\VID_...\...)
                    string normalized = rawPath.StartsWith(@"\\?\", StringComparison.Ordinal) ? rawPath.Substring(4) : rawPath;
                    string rawDevId = normalized.Replace('#', '\\');
                    string devId = rawDevId.ToUpperInvariant();

                    if (!devId.StartsWith("HID\\", StringComparison.Ordinal))
                        continue;

                    if (devId.Contains("&COL", StringComparison.Ordinal) && !devId.Contains("&COL01", StringComparison.Ordinal))
                        continue;

                    bool isSony = MatchesVendor(hasInfo, devInfo.dwVendorId, devId, 0x054C, "054C");
                    bool isNintendo = MatchesVendor(hasInfo, devInfo.dwVendorId, devId, 0x057E, "057E");
                    bool isValve = MatchesVendor(hasInfo, devInfo.dwVendorId, devId, 0x28DE, "28DE");
                    bool isMicrosoft = MatchesVendor(hasInfo, devInfo.dwVendorId, devId, 0x045E, "045E");
                    bool isXInput = devId.Contains("IG_", StringComparison.Ordinal);

                    if (!isSony && !isNintendo && !isValve && !isMicrosoft)
                        continue;

                    // Exclude Microsoft non-controller HID devices (mice/keyboards)
                    if (isMicrosoft && !isXInput && !isGamepadUsage)
                        continue;

                    // Match strictly against the 5 supported controller families:
                    // DualSense, Switch Pro Controller, Steam Controller, Xbox 360 Controller, Xbox Series Controller.
                    bool isDualSense = isSony && MatchesAnyProduct(hasInfo, devInfo.dwProductId, devId, DualSenseProductIds);
                    bool isProController = isNintendo && MatchesAnyProduct(hasInfo, devInfo.dwProductId, devId, ProControllerProductIds);
                    bool isSteamController = isValve && MatchesAnyProduct(hasInfo, devInfo.dwProductId, devId, SteamControllerProductIds);
                    bool isXbox360 = isMicrosoft && MatchesAnyProduct(hasInfo, devInfo.dwProductId, devId, Xbox360ProductIds);
                    bool isXboxSeries = isMicrosoft && MatchesAnyProduct(hasInfo, devInfo.dwProductId, devId, XboxSeriesProductIds);

                    if (!isDualSense && !isProController && !isSteamController && !isXbox360 && !isXboxSeries)
                        continue;

                    // Deduplicate USB/BT/XInput sub-interfaces for the same physical controller
                    string cleanDevId = StripSubInterfaceRegex.Replace(devId, "");
                    // Strip trailing interface GUID segment (e.g. \{4D1E55B2-...}) before extracting hardware tail
                    int guidIdx = cleanDevId.LastIndexOf("\\{", StringComparison.Ordinal);
                    if (guidIdx > 0) cleanDevId = cleanDevId.Substring(0, guidIdx);
                    string tailKey = cleanDevId.Split('\\').LastOrDefault() ?? cleanDevId;

                    if (seenHardwareIds.Contains(tailKey))
                        continue;

                    uint? explicitSlot = null;
                    var igMatch = ExplicitSlotRegex.Match(devId);
                    if (igMatch.Success && uint.TryParse(igMatch.Groups[1].Value, out uint s))
                        explicitSlot = s;

                    ControllerInfo? info = null;

                    if (isDualSense)
                    {
                        info = new ControllerInfo
                        {
                            UniqueId = "PS5_" + tailKey,
                            Type = ControllerType.PlayStation,
                            Name = "DualSense",
                            DeviceId = rawDevId,
                            XInputSlot = explicitSlot ?? 99,
                            BadgeColor = "#440070D1",
                            IconImageSource = "pack://application:,,,/assets/icons/controllers/ps5.png"
                        };
                    }
                    else if (isProController)
                    {
                        info = new ControllerInfo
                        {
                            UniqueId = "PRO_" + tailKey,
                            Type = ControllerType.Nintendo,
                            Name = "Pro Controller",
                            DeviceId = rawDevId,
                            XInputSlot = explicitSlot ?? 99,
                            BadgeColor = "#44E60012",
                            IconImageSource = "pack://application:,,,/assets/icons/controllers/procontroller.png"
                        };
                    }
                    else if (isSteamController)
                    {
                        info = new ControllerInfo
                        {
                            UniqueId = "STEAM_" + tailKey,
                            Type = ControllerType.Steam,
                            Name = "Steam Controller",
                            DeviceId = rawDevId,
                            XInputSlot = explicitSlot ?? 99,
                            BadgeColor = "#441B2838",
                            IconImageSource = "pack://application:,,,/assets/icons/controllers/steam.png"
                        };
                    }
                    else if (isXbox360)
                    {
                        info = new ControllerInfo
                        {
                            UniqueId = "X360_" + tailKey,
                            Type = ControllerType.Xbox,
                            Name = "Xbox 360 Controller",
                            DeviceId = rawDevId,
                            XInputSlot = explicitSlot ?? 99,
                            BadgeColor = "#44107C10",
                            IconImageSource = "pack://application:,,,/assets/icons/controllers/360.png"
                        };
                    }
                    else if (isXboxSeries)
                    {
                        info = new ControllerInfo
                        {
                            UniqueId = "XBOX_" + tailKey,
                            Type = ControllerType.Xbox,
                            Name = "Xbox Series Controller",
                            DeviceId = rawDevId,
                            XInputSlot = explicitSlot ?? 99,
                            BadgeColor = "#44107C10",
                            IconImageSource = "pack://application:,,,/assets/icons/controllers/xbox.png"
                        };
                    }

                    if (info != null)
                    {
                        seenHardwareIds.Add(tailKey);
                        rawList.Add(info);
                        if (rawList.Count == MaxDetectedControllers) break;
                    }
                }
            }
            catch { }

            var sortedList = rawList.OrderBy(c => c.UniqueId).ToList();

            var activeSlots = new List<uint>();
            for (uint slot = 0; slot < 4; slot++)
            {
                if ((xinputMask & (1 << (int)slot)) != 0)
                    activeSlots.Add(slot);
            }

            var usedSlots = new HashSet<uint>();
            foreach (var ctrl in sortedList.Where(c => c.XInputSlot < 4))
            {
                usedSlots.Add(ctrl.XInputSlot);
            }

            for (int i = 0; i < sortedList.Count; i++)
            {
                sortedList[i].PlayerIndex = i + 1;

                if (sortedList[i].XInputSlot >= 4)
                {
                    uint freeSlot = activeSlots.FirstOrDefault(s => !usedSlots.Contains(s));
                    sortedList[i].XInputSlot = freeSlot;
                    usedSlots.Add(freeSlot);
                }
            }

            return sortedList;
        }

        private void CheckControllerShortcuts()
        {
            if (Interlocked.Exchange(ref _isPollingInput, 1) == 1) return;

            try
            {
                bool isShortcutActiveNow = false;
                bool isExitCursorComboNow = false;
                bool anySlotConnected = false;
                ushort combinedButtons = 0;

                short cursorLX = 0, cursorLY = 0, cursorRY = 0;
                byte cursorLT = 0, cursorRT = 0;
                bool cursorMode = _isCursorModeActive;

                for (uint slot = 0; slot < 4; slot++)
                {
                    if (XInputGetStateEx(slot, out XINPUT_STATE state) == 0)
                    {
                        anySlotConnected = true;
                        ushort buttons = state.Gamepad.wButtons;

                        if (cursorMode)
                        {
                            // Check L3 + R3 exit combo
                            if ((buttons & XINPUT_GAMEPAD_LEFT_THUMB) != 0 &&
                                (buttons & XINPUT_GAMEPAD_RIGHT_THUMB) != 0)
                            {
                                isExitCursorComboNow = true;
                            }

                            // Combine analog & trigger inputs across connected slots (strongest deflection wins)
                            if (Math.Abs((int)state.Gamepad.sThumbLX) > Math.Abs((int)cursorLX))
                                cursorLX = state.Gamepad.sThumbLX;
                            if (Math.Abs((int)state.Gamepad.sThumbLY) > Math.Abs((int)cursorLY))
                                cursorLY = state.Gamepad.sThumbLY;
                            if (Math.Abs((int)state.Gamepad.sThumbRY) > Math.Abs((int)cursorRY))
                                cursorRY = state.Gamepad.sThumbRY;
                            if (state.Gamepad.bLeftTrigger > cursorLT)
                                cursorLT = state.Gamepad.bLeftTrigger;
                            if (state.Gamepad.bRightTrigger > cursorRT)
                                cursorRT = state.Gamepad.bRightTrigger;
                        }
                        else
                        {
                            // Synthesize directional navigation from analog thumbsticks (left stick, falling back to right stick)
                            int thumbX = state.Gamepad.sThumbLX;
                            int thumbY = state.Gamepad.sThumbLY;
                            if (Math.Abs(thumbX) < ThumbstickThreshold && Math.Abs(thumbY) < ThumbstickThreshold)
                            {
                                thumbX = state.Gamepad.sThumbRX;
                                thumbY = state.Gamepad.sThumbRY;
                            }

                            int absX = Math.Abs(thumbX);
                            int absY = Math.Abs(thumbY);
                            if (absX >= ThumbstickThreshold || absY >= ThumbstickThreshold)
                            {
                                if (absX >= absY)
                                {
                                    buttons |= (ushort)(thumbX > 0 ? XINPUT_GAMEPAD_DPAD_RIGHT : XINPUT_GAMEPAD_DPAD_LEFT);
                                }
                                else
                                {
                                    buttons |= (ushort)(thumbY > 0 ? XINPUT_GAMEPAD_DPAD_UP : XINPUT_GAMEPAD_DPAD_DOWN);
                                }
                            }
                        }

                        combinedButtons |= buttons;

                        ushort m1 = (ushort)_shortcutMask1;
                        ushort m2 = (ushort)_shortcutMask2;
                        if (m1 != 0 &&
                            (buttons & m1) != 0 &&
                            (m2 == 0 || (buttons & m2) != 0))
                        {
                            isShortcutActiveNow = true;
                        }
                    }
                }

                if (anySlotConnected != _anyXInputActive)
                {
                    _anyXInputActive = anySlotConnected;
                    _ = Task.Run(CheckControllers);
                }

                if (cursorMode)
                {
                    if (!anySlotConnected)
                    {
                        SetCursorMode(false);
                        return;
                    }

                    if (isExitCursorComboNow && !_wasExitCursorComboPressed)
                    {
                        _wasExitCursorComboPressed = true;
                        _wasComboPressed = true;
                        SetCursorMode(false);
                        return;
                    }
                    else if (!isExitCursorComboNow)
                    {
                        _wasExitCursorComboPressed = false;
                    }

                    // Allow opening/closing GameBox with toggle shortcut while in cursor mode (unless it's L3+R3)
                    bool toggleIsL3R3 =
                        (_shortcutMask1 == XINPUT_GAMEPAD_LEFT_THUMB && _shortcutMask2 == XINPUT_GAMEPAD_RIGHT_THUMB) ||
                        (_shortcutMask1 == XINPUT_GAMEPAD_RIGHT_THUMB && _shortcutMask2 == XINPUT_GAMEPAD_LEFT_THUMB);
                    if (!toggleIsL3R3)
                    {
                        if (isShortcutActiveNow && !_wasComboPressed)
                        {
                            _wasComboPressed = true;
                            OnToggleMenuShortcutPressed?.Invoke();
                        }
                        else if (!isShortcutActiveNow)
                        {
                            _wasComboPressed = false;
                        }
                    }

                    _cursorService.ProcessFrame(cursorLX, cursorLY, cursorRY, cursorLT, cursorRT);
                    return;
                }

                // Trigger menu toggle only once on the rising edge of the shortcut combo.
                if (isShortcutActiveNow && !_wasComboPressed)
                {
                    _wasComboPressed = true;
                    _previousButtons = combinedButtons;
                    _dpadNextRepeatUtc.Clear();
                    OnToggleMenuShortcutPressed?.Invoke();
                    return;
                }
                else if (!isShortcutActiveNow)
                {
                    _wasComboPressed = false;
                }

                if (!isShortcutActiveNow)
                {
                    ProcessButtonTransitions(combinedButtons);
                }

                _previousButtons = combinedButtons;
            }
            finally
            {
                Interlocked.Exchange(ref _isPollingInput, 0);
            }
        }

        private void ProcessButtonTransitions(ushort currentButtons)
        {
            DateTime now = DateTime.UtcNow;

            foreach (var (mask, button, repeatable) in MappedButtons)
            {
                bool isPressed = (currentButtons & mask) != 0;
                bool wasPressed = (_previousButtons & mask) != 0;

                if (!isPressed)
                {
                    if (repeatable)
                    {
                        _dpadNextRepeatUtc.Remove(button);
                    }
                    if (wasPressed)
                    {
                        OnButtonReleased?.Invoke(button);
                    }
                    continue;
                }

                if (!wasPressed)
                {
                    if (repeatable)
                    {
                        _dpadNextRepeatUtc[button] = now.AddMilliseconds(DPadInitialRepeatDelayMs);
                    }
                    OnButtonPressed?.Invoke(button);
                }
                else if (repeatable &&
                         _dpadNextRepeatUtc.TryGetValue(button, out DateTime nextRepeatAt) &&
                         now >= nextRepeatAt)
                {
                    _dpadNextRepeatUtc[button] = now.AddMilliseconds(DPadRepeatIntervalMs);
                    OnButtonPressed?.Invoke(button);
                }
            }
        }
    }
}
