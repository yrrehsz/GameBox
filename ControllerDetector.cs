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
        private static readonly Regex BtMacRegex = new(@"(?:^|[&_\\])([0-9A-F]{12})(?:$|[&_\\])", RegexOptions.Compiled);

        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;
        private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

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
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("hid.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool HidD_GetSerialNumberString(IntPtr hidDeviceObject, char[] buffer, uint bufferLengthBytes);

        [DllImport("hid.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool HidD_GetProductString(IntPtr hidDeviceObject, char[] buffer, uint bufferLengthBytes);

        [StructLayout(LayoutKind.Sequential)]
        private struct HIDP_CAPS
        {
            public ushort Usage;
            public ushort UsagePage;
            public ushort InputReportByteLength;
            public ushort OutputReportByteLength;
            public ushort FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
            public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes;
            public ushort NumberInputButtonCaps;
            public ushort NumberInputValueCaps;
            public ushort NumberInputDataIndices;
            public ushort NumberOutputButtonCaps;
            public ushort NumberOutputValueCaps;
            public ushort NumberOutputDataIndices;
            public ushort NumberFeatureButtonCaps;
            public ushort NumberFeatureValueCaps;
            public ushort NumberFeatureDataIndices;
        }

        private const int HIDP_STATUS_SUCCESS = 0x00110000;

        [DllImport("hid.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool HidD_GetPreparsedData(IntPtr hidDeviceObject, out IntPtr preparsedData);

        [DllImport("hid.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

        [DllImport("hid.dll", SetLastError = true)]
        private static extern int HidP_GetCaps(IntPtr preparsedData, out HIDP_CAPS capabilities);

        [DllImport("hid.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool HidD_GetFeature(IntPtr hidDeviceObject, byte[] reportBuffer, uint reportBufferLength);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

        [DllImport("cfgmgr32.dll")]
        private static extern uint CM_Get_Parent(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_Device_IDW(uint dnDevInst, char[] buffer, uint bufferLen, uint ulFlags);

        private static readonly Guid GUID_GATT_DEVICE_INFO_SERVICE = new("0000180a-0000-1000-8000-00805f9b34fb");
        private const uint DIGCF_DEVICEINTERFACE = 0x00000010;
        private const uint GENERIC_READ = 0x80000000;
        private const uint BLUETOOTH_GATT_FLAG_FORCE_READ_FROM_CACHE = 0x00000008;
        private const ushort GATT_CHAR_SERIAL_NUMBER_STRING = 0x2A25;

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVICE_INTERFACE_DATA
        {
            public uint cbSize;
            public Guid InterfaceClassGuid;
            public uint Flags;
            public IntPtr Reserved;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData, IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [StructLayout(LayoutKind.Explicit)]
        private struct BTH_LE_UUID
        {
            [FieldOffset(0)] public byte IsShortUuid;
            [FieldOffset(4)] public ushort ShortUuid;
            [FieldOffset(4)] public Guid LongUuid;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BTH_LE_GATT_SERVICE
        {
            public BTH_LE_UUID ServiceUuid;
            public ushort AttributeHandle;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BTH_LE_GATT_CHARACTERISTIC
        {
            public ushort ServiceHandle;
            public BTH_LE_UUID CharacteristicUuid;
            public ushort AttributeHandle;
            public ushort CharacteristicValueHandle;
            public byte IsBroadcastable;
            public byte IsReadable;
            public byte IsWritable;
            public byte IsWritableWithoutResponse;
            public byte IsSignedWritable;
            public byte IsNotifiable;
            public byte IsIndicatable;
            public byte HasExtendedProperties;
        }

        [DllImport("bluetoothapis.dll", SetLastError = true)]
        private static extern int BluetoothGATTGetServices(IntPtr hDevice, ushort servicesBufferCount, [Out] BTH_LE_GATT_SERVICE[]? servicesBuffer, out ushort servicesBufferActual, uint flags);

        [DllImport("bluetoothapis.dll", SetLastError = true)]
        private static extern int BluetoothGATTGetCharacteristics(IntPtr hDevice, ref BTH_LE_GATT_SERVICE service, ushort characteristicsBufferCount, [Out] BTH_LE_GATT_CHARACTERISTIC[]? characteristicsBuffer, out ushort characteristicsBufferActual, uint flags);

        [DllImport("bluetoothapis.dll", SetLastError = true)]
        private static extern int BluetoothGATTGetCharacteristicValue(IntPtr hDevice, ref BTH_LE_GATT_CHARACTERISTIC characteristic, uint characteristicValueDataSize, IntPtr characteristicValue, out ushort characteristicValueSizeRequired, uint flags);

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
        private readonly Services.HidGamepadInputService _hidInputService = new();
        private readonly List<(string UniqueId, Services.NormalizedGamepadState State)> _hidStateScratch = new();

        private RAWINPUTDEVICELIST[] _rawDeviceBuffer = new RAWINPUTDEVICELIST[64];
        private char[] _deviceNameBuffer = new char[512];
        private ulong _lastHidHash = 0;
        private int _lastXInputMask = -1;
        private int _isPollingDevices = 0;

        private bool _wasComboPressed = false;
        private bool _wasExitCursorComboPressed = false;
        private bool _anyXInputActive = false;
        private volatile bool _anyHidControllerActive = false;
        private volatile bool _isCursorModeActive = false;
        private ushort _previousButtons = 0;
        private int _isPollingInput = 0;
        private string _lastStateSignature = "INIT";
        private volatile int _shortcutMask1 = XINPUT_GAMEPAD_START;
        private volatile int _shortcutMask2 = XINPUT_GAMEPAD_BACK;

        private bool _onlyPrimaryController = false;
        private string _primaryControllerId = "";
        private volatile int _allowedXInputSlotMask = 0x0F;
        // null = allow all native HID controllers; "" = block all HID controllers; non-empty = allow ONLY that UniqueId
        private volatile string? _allowedHidControllerId = null;
        private readonly ControllerType[] _slotControllerTypes = new ControllerType[4];
        private readonly Dictionary<string, ControllerType> _hidControllerTypes = new(StringComparer.OrdinalIgnoreCase);
        private volatile int _lastReportedGlyphFamily = (int)ControllerType.None;
        private List<ControllerInfo> _lastDetectedControllers = new();
        private readonly Dictionary<string, (string Serial, string Product, bool CapsKnown, bool HasGamepadCaps, string UsbParentSerial, bool IsVirtualBus)> _hidMetadataCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _bleSerialCache = new(StringComparer.OrdinalIgnoreCase);

        public const string DefaultDualSenseIconUri = "pack://application:,,,/assets/icons/controllers/dualsense/white.png";
        public const string DefaultXboxIconUri = "pack://application:,,,/assets/icons/controllers/xbox/black.png";
        public const string DefaultProControllerIconUri = "pack://application:,,,/assets/icons/controllers/procontroller/black.png";
        public const string DefaultGenericIconUri = "pack://application:,,,/assets/icons/controllers/360.png";

        public static string GetDefaultIconUri(ControllerType type) => type switch
        {
            ControllerType.PlayStation => DefaultDualSenseIconUri,
            ControllerType.Xbox        => DefaultXboxIconUri,
            ControllerType.Nintendo    => DefaultProControllerIconUri,
            _                          => DefaultGenericIconUri
        };

        public static string GetDefaultIconUri(string? typeName)
        {
            if (Enum.TryParse<ControllerType>(typeName, ignoreCase: true, out var parsed))
                return GetDefaultIconUri(parsed);
            return DefaultGenericIconUri;
        }

        private string ResolveEffectiveIconUri(string uniqueId, ControllerType type)
        {
            lock (_controllersLock)
            {
                if (!string.IsNullOrWhiteSpace(uniqueId) &&
                    _customIcons.TryGetValue(uniqueId, out string? custom) &&
                    !string.IsNullOrWhiteSpace(custom))
                {
                    if (string.Equals(custom, "pack://application:,,,/assets/icons/controllers/procontroller.png", StringComparison.OrdinalIgnoreCase))
                        return DefaultProControllerIconUri;
                    if (string.Equals(custom, "pack://application:,,,/assets/icons/controllers/xbox.png", StringComparison.OrdinalIgnoreCase))
                        return DefaultXboxIconUri;
                    return custom;
                }
            }
            return GetDefaultIconUri(type);
        }

        /// <summary>
        /// Updates the custom icon URI for a specific controller hardware ID and immediately refreshes
        /// connected controller state so the footer updates live.
        /// </summary>
        public void UpdateControllerIcon(string controllerId, string? iconUri)
        {
            if (string.IsNullOrWhiteSpace(controllerId)) return;

            List<ControllerInfo>? updatedSnapshot = null;
            lock (_controllersLock)
            {
                if (string.IsNullOrWhiteSpace(iconUri))
                    _customIcons.Remove(controllerId);
                else
                    _customIcons[controllerId] = iconUri.Trim();

                bool affected = false;
                for (int i = 0; i < _lastDetectedControllers.Count; i++)
                {
                    var c = _lastDetectedControllers[i];
                    if (string.Equals(c.UniqueId, controllerId, StringComparison.OrdinalIgnoreCase))
                    {
                        string resolved = !string.IsNullOrWhiteSpace(iconUri)
                            ? iconUri.Trim()
                            : GetDefaultIconUri(c.Type);
                        c.IconImageSource = resolved;
                        affected = true;
                    }
                }

                if (affected)
                {
                    // Return fresh instances so WPF ItemsControl rebinds IconImageSource cleanly
                    updatedSnapshot = _lastDetectedControllers.Select(c => new ControllerInfo
                    {
                        UniqueId = c.UniqueId,
                        PlayerIndex = c.PlayerIndex,
                        XInputSlot = c.XInputSlot,
                        Type = c.Type,
                        Name = c.Name,
                        DeviceId = c.DeviceId,
                        IconImageSource = c.IconImageSource,
                        BadgeColor = c.BadgeColor
                    }).ToList();
                    _lastDetectedControllers = updatedSnapshot;
                }
            }

            if (updatedSnapshot != null)
            {
                OnControllersChanged?.Invoke(updatedSnapshot);
            }
        }

        /// <summary>
        /// Configures whether secondary controllers are completely ignored by GameBox and which
        /// controller hardware ID is treated as the primary controller (empty = automatic / first connected).
        /// </summary>
        public void UpdatePrimaryControllerFilter(bool onlyPrimary, string? primaryControllerId)
        {
            lock (_controllersLock)
            {
                _onlyPrimaryController = onlyPrimary;
                _primaryControllerId = (primaryControllerId ?? "").Trim();
                RecomputeAllowedXInputSlotMaskLocked(_lastXInputMask > 0 ? _lastXInputMask : 0);
            }
        }

        private void RecomputeAllowedXInputSlotMaskLocked(int xinputMask)
        {
            if (!_onlyPrimaryController)
            {
                _allowedXInputSlotMask = 0x0F;
                _allowedHidControllerId = null;
                return;
            }

            // Count total connected controllers (XInput + native HID).
            // When 0 or 1 controller is connected, always allow it regardless of the primary controller setting.
            int activeXInputCount = 0;
            for (int slot = 0; slot < 4; slot++)
            {
                if ((xinputMask & (1 << slot)) != 0)
                    activeXInputCount++;
            }

            int totalActiveCount = Math.Max(activeXInputCount, _lastDetectedControllers.Count);
            if (totalActiveCount <= 1)
            {
                _allowedXInputSlotMask = 0x0F;
                _allowedHidControllerId = null;
                return;
            }

            // 2+ controllers connected:
            if (string.IsNullOrEmpty(_primaryControllerId))
            {
                // Automatic (First connected): allow only the first detected controller
                var first = _lastDetectedControllers.FirstOrDefault();
                if (first != null)
                {
                    if (first.XInputSlot < 4)
                    {
                        _allowedXInputSlotMask = 1 << (int)first.XInputSlot;
                        _allowedHidControllerId = "";
                    }
                    else
                    {
                        _allowedXInputSlotMask = 0;
                        _allowedHidControllerId = first.UniqueId;
                    }
                    return;
                }

                for (int slot = 0; slot < 4; slot++)
                {
                    if ((xinputMask & (1 << slot)) != 0)
                    {
                        _allowedXInputSlotMask = 1 << slot;
                        _allowedHidControllerId = "";
                        return;
                    }
                }

                _allowedXInputSlotMask = 0x0F;
                _allowedHidControllerId = null;
                return;
            }

            // Specific primary controller selected:
            // - If it is among the currently connected controllers, allow ONLY it (whether XInput or native HID).
            // - If none of the connected controllers is the configured primary, allow ALL connected controllers.
            var primary = _lastDetectedControllers.FirstOrDefault(
                c => string.Equals(c.UniqueId, _primaryControllerId, StringComparison.OrdinalIgnoreCase));

            if (primary != null)
            {
                if (primary.XInputSlot < 4)
                {
                    _allowedXInputSlotMask = 1 << (int)primary.XInputSlot;
                    _allowedHidControllerId = "";
                }
                else
                {
                    _allowedXInputSlotMask = 0;
                    _allowedHidControllerId = primary.UniqueId;
                }
            }
            else
            {
                _allowedXInputSlotMask = 0x0F;
                _allowedHidControllerId = null;
            }
        }

        public bool IsCursorModeActive => _isCursorModeActive;

        /// <summary>
        /// Enables or disables controller cursor mode (L-Stick moves mouse, R-Stick scrolls,
        /// RT = Left Click, LT = Right Click, L3 + R3 exits). Switches polling to 60Hz only while active.
        /// </summary>
        public void SetCursorMode(bool enabled)
        {
            if (_isCursorModeActive == enabled) return;

            _isCursorModeActive = enabled;
            bool anyInputActive = _lastXInputMask > 0 || _anyXInputActive || _anyHidControllerActive;
            if (enabled)
            {
                _cursorService.Reset();
                _wasExitCursorComboPressed = false;
                _dpadNextRepeatUtc.Clear();
                if (anyInputActive)
                {
                    _inputTimer.Change(CursorInputPollMs, CursorInputPollMs);
                }
            }
            else
            {
                _cursorService.ReleaseHeldButtons();
                _previousButtons = 0;
                _dpadNextRepeatUtc.Clear();
                if (anyInputActive)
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
        public event Action<ControllerType>? OnActiveControllerTypeChanged;

        private void NotifyActiveControllerType(ControllerType rawType)
        {
            ControllerType family = Services.ControllerButtonGlyphService.NormalizeFamily(rawType);
            int prev = Interlocked.Exchange(ref _lastReportedGlyphFamily, (int)family);
            if (prev != (int)family)
            {
                OnActiveControllerTypeChanged?.Invoke(family);
            }
        }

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

        [StructLayout(LayoutKind.Sequential)]
        private struct XINPUT_VIBRATION
        {
            public ushort wLeftMotorSpeed;
            public ushort wRightMotorSpeed;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct XINPUT_CAPABILITIES
        {
            public byte Type;
            public byte SubType;
            public ushort Flags;
            public XINPUT_GAMEPAD Gamepad;
            public XINPUT_VIBRATION Vibration;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct XINPUT_CAPABILITIES_EX
        {
            public XINPUT_CAPABILITIES Capabilities;
            public ushort VendorId;
            public ushort ProductId;
            public ushort ProductVersion;
            public ushort Unk1;
            public uint Unk2;
        }

        [DllImport("xinput1_4.dll", EntryPoint = "#108")]
        private static extern uint XInputGetCapabilitiesEx(uint reserved, uint dwUserIndex, uint dwFlags, out XINPUT_CAPABILITIES_EX pCapabilities);

        public ControllerDetector(Dictionary<string, string>? customIcons = null)
        {
            _customIcons = customIcons != null
                ? new Dictionary<string, string>(customIcons, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            // System.Threading.Timer allocates zero ElapsedEventArgs per tick
            _pollTimer = new Timer(_ => CheckControllers(), null, Timeout.Infinite, Timeout.Infinite);
            _inputTimer = new Timer(_ => CheckControllerShortcuts(), null, Timeout.Infinite, Timeout.Infinite);
        }

        public void Start()
        {
            _hidInputService.Start();
            CheckControllers();
            _pollTimer.Change(2000, 2000);
            if (_lastXInputMask > 0 || _anyHidControllerActive)
            {
                _inputTimer.Change(NormalInputPollMs, NormalInputPollMs);
            }
        }

        public void Dispose()
        {
            try { _pollTimer.Dispose(); } catch { }
            try { _inputTimer.Dispose(); } catch { }
            try { _hidInputService.Dispose(); } catch { }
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

                var controllers = DetectConnectedControllersFromBuffer(filledCount, xinputMask);

                // Pause the input polling timer completely only when neither XInput nor native HID controllers are active
                _anyXInputActive = xinputMask != 0;
                bool anyControllerInputActive = _anyXInputActive || _anyHidControllerActive;
                if (!anyControllerInputActive && _isCursorModeActive)
                {
                    SetCursorMode(false);
                }
                int pollMs = _isCursorModeActive ? CursorInputPollMs : NormalInputPollMs;
                _inputTimer.Change(anyControllerInputActive ? pollMs : Timeout.Infinite, anyControllerInputActive ? pollMs : Timeout.Infinite);

                bool changed = false;
                ControllerType? fallbackFamilyToNotify = null;
                lock (_controllersLock)
                {
                    _lastDetectedControllers = controllers;
                    RecomputeAllowedXInputSlotMaskLocked(xinputMask);

                    Array.Fill(_slotControllerTypes, ControllerType.Xbox);
                    _hidControllerTypes.Clear();
                    foreach (var c in controllers)
                    {
                        if (c.XInputSlot < 4)
                            _slotControllerTypes[c.XInputSlot] = c.Type;
                        else if (!string.IsNullOrWhiteSpace(c.UniqueId))
                            _hidControllerTypes[c.UniqueId] = c.Type;
                    }

                    if (controllers.Count > 0)
                    {
                        ControllerType currentFamily = (ControllerType)_lastReportedGlyphFamily;
                        bool currentStillConnected = currentFamily != ControllerType.None &&
                            controllers.Any(c => Services.ControllerButtonGlyphService.NormalizeFamily(c.Type) == currentFamily);

                        if (!currentStillConnected)
                        {
                            var preferred = !string.IsNullOrEmpty(_primaryControllerId)
                                ? controllers.FirstOrDefault(c => string.Equals(c.UniqueId, _primaryControllerId, StringComparison.OrdinalIgnoreCase))
                                : null;
                            fallbackFamilyToNotify = (preferred ?? controllers[0]).Type;
                        }
                    }

                    string signature = string.Join("|", controllers.Select(c => $"{c.UniqueId}:{c.XInputSlot}"));
                    if (signature != _lastStateSignature)
                    {
                        _lastStateSignature = signature;
                        changed = true;
                    }
                }

                if (fallbackFamilyToNotify.HasValue)
                {
                    NotifyActiveControllerType(fallbackFamilyToNotify.Value);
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

        // Xbox One / One S / Elite / Elite Series 2 / Series X|S (USB, Wireless Adapter, Bluetooth & BLE)
        private static readonly (uint Pid, string Hex)[] XboxProductIds =
        {
            (0x02D1, "02D1"), // Xbox One Controller (USB)
            (0x02DD, "02DD"), // Xbox One Controller (2015 Firmware)
            (0x02E0, "02E0"), // Xbox One S Controller (Bluetooth)
            (0x02E3, "02E3"), // Xbox One Elite Controller
            (0x02EA, "02EA"), // Xbox One S Controller (USB)
            (0x02FD, "02FD"), // Xbox One S Controller (Bluetooth)
            (0x02FF, "02FF"), // Xbox One Wireless Controller (Adapter)
            (0x0B00, "0B00"), // Xbox Elite Series 2 (USB)
            (0x0B05, "0B05"), // Xbox Elite Series 2 (Bluetooth)
            (0x0B0A, "0B0A"), // Xbox Adaptive Controller (USB)
            (0x0B12, "0B12"), // Xbox Series X|S Controller (USB / Wireless Adapter)
            (0x0B13, "0B13"), // Xbox Series X|S Controller (Bluetooth)
            (0x0B16, "0B16"), // Xbox Elite Series 2 (BLE)
            (0x0B20, "0B20"), // Xbox Series X|S Controller (Bluetooth LE)
            (0x0B21, "0B21"), // Xbox Series X|S Controller (BLE variant)
            (0x0B22, "0B22"), // Xbox Series X|S Controller (BLE variant)
            (0x0B24, "0B24"), // Xbox Series X|S Controller (BLE variant)
            (0x0B25, "0B25"), // Xbox Series X|S Controller (BLE variant)
            (0x0B27, "0B27"), // Xbox Series X|S Controller (BLE variant)
            (0x0B28, "0B28")  // Xbox Series X|S Controller (BLE variant)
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

        private sealed class DetectedControllerCandidate
        {
            public required ControllerInfo Info { get; init; }
            public uint VendorId { get; init; }
            public uint ProductId { get; init; }
            public uint? IgHint { get; init; }
            public bool IsXInput { get; init; }
            public bool IsVirtualWrapper { get; init; }
        }

        private List<ControllerInfo> DetectConnectedControllersFromBuffer(uint filledCount, int xinputMask)
        {
            var candidates = new List<DetectedControllerCandidate>();
            var allNonXInputHidHandles = new List<Services.HidDeviceDescriptor>();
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
                    bool hasInfo = GetRawInputDeviceInfo(hDevice, RIDI_DEVICEINFO, ref devInfo, ref infoSize) != uint.MaxValue
                        && devInfo.dwType == RIM_TYPEHID;

                    // Generic Desktop (0x01): Gamepad (0x05) or Joystick (0x04)
                    bool isGamepadUsage = hasInfo && devInfo.usUsagePage == 1 && devInfo.usUsage == 5;
                    bool isJoystickUsage = hasInfo && devInfo.usUsagePage == 1 && devInfo.usUsage == 4;

                    uint nameLen = 0;
                    GetRawInputDeviceInfo(hDevice, RIDI_DEVICENAME, null, ref nameLen);
                    if (nameLen == 0) continue;

                    if (nameLen > _deviceNameBuffer.Length)
                        _deviceNameBuffer = new char[nameLen + 64];

                    // IMPORTANT: On success GetRawInputDeviceInfo returns the number of chars copied
                    // and leaves bufCap unchanged; always use the return value and stop at the first '\0'
                    // so stale tail characters from longer previous device paths never leak into rawPath.
                    uint bufCap = (uint)_deviceNameBuffer.Length;
                    uint charsCopied = GetRawInputDeviceInfo(hDevice, RIDI_DEVICENAME, _deviceNameBuffer, ref bufCap);
                    if (charsCopied == uint.MaxValue || charsCopied == 0)
                        continue;

                    int maxLen = (int)Math.Min(charsCopied, (uint)_deviceNameBuffer.Length);
                    int nullIdx = Array.IndexOf(_deviceNameBuffer, '\0', 0, maxLen);
                    int strLen = nullIdx >= 0 ? nullIdx : maxLen;
                    if (strLen == 0) continue;

                    string rawPath = new string(_deviceNameBuffer, 0, strLen);
                    // Normalize RawInput path (\\?\HID#VID_...#...#{guid}) to match PnP format (HID\VID_...\...)
                    string normalized = rawPath.StartsWith(@"\\?\", StringComparison.Ordinal) ? rawPath.Substring(4) : rawPath;
                    string rawDevId = normalized.Replace('#', '\\');
                    string devId = rawDevId.ToUpperInvariant();

                    if (!devId.StartsWith("HID\\", StringComparison.Ordinal))
                        continue;

                    bool isXInput = devId.Contains("&IG_", StringComparison.Ordinal);

                    // Must be a real Gamepad HID usage or XInput interface (known vendors also accept Joystick usage)
                    bool isSony = MatchesVendor(hasInfo, devInfo.dwVendorId, devId, 0x054C, "054C");
                    bool isNintendo = MatchesVendor(hasInfo, devInfo.dwVendorId, devId, 0x057E, "057E");
                    bool isMicrosoft = MatchesVendor(hasInfo, devInfo.dwVendorId, devId, 0x045E, "045E");

                    bool isDualSense = isSony && MatchesAnyProduct(hasInfo, devInfo.dwProductId, devId, DualSenseProductIds);
                    bool isProController = isNintendo && MatchesAnyProduct(hasInfo, devInfo.dwProductId, devId, ProControllerProductIds);
                    bool isXbox = isMicrosoft && MatchesAnyProduct(hasInfo, devInfo.dwProductId, devId, XboxProductIds);

                    bool isKnownController = isDualSense || isProController || isXbox;

                    if (isKnownController)
                    {
                        if (!isXInput && !isGamepadUsage && !isJoystickUsage)
                            continue;
                    }
                    else
                    {
                        // Any other controller (Xbox 360, DualShock 4, 8BitDo, Logitech, etc.):
                        // accept XInput devices or explicit HID Gamepad (0x05) usages; ignore non-gamepad HID peripherals.
                        if (!isXInput && !isGamepadUsage)
                            continue;
                    }

                    // Deduplicate USB/BT/XInput sub-interfaces for the same physical controller
                    string cleanDevId = StripSubInterfaceRegex.Replace(devId, "");
                    // Strip trailing interface GUID segment (e.g. \{4D1E55B2-...}) before extracting hardware tail
                    int guidIdx = cleanDevId.LastIndexOf("\\{", StringComparison.Ordinal);
                    if (guidIdx > 0) cleanDevId = cleanDevId.Substring(0, guidIdx);
                    string tailKey = cleanDevId.Split('\\').LastOrDefault() ?? cleanDevId;

                    // Query non-locking HID metadata + PnP USB parent serial to build a persistent
                    // hardware ID that stays identical across USB cable and Bluetooth connections.
                    uint devVid = hasInfo ? devInfo.dwVendorId : 0;
                    uint devPid = hasInfo ? devInfo.dwProductId : 0;
                    var (hidSerial, hidProduct, capsKnown, hasGamepadCaps, usbParentSerial, isVirtualBus) = ReadHidMetadataCached(rawPath, devVid, devPid);

                    // Extra defense for generic non-XInput HID devices: must actually expose gamepad buttons & axes
                    if (!isKnownController && !isXInput && capsKnown && !hasGamepadCaps)
                        continue;

                    string? persistentHwId = ResolvePersistentHardwareId(devId, hidSerial, usbParentSerial);

                    string dedupeKey = persistentHwId ?? tailKey;
                    string resolvedUniqueId = isDualSense
                        ? (persistentHwId != null ? "HW_" + persistentHwId : "PS5_" + tailKey)
                        : isProController
                            ? (persistentHwId != null ? "HW_" + persistentHwId : "PRO_" + tailKey)
                            : isXbox
                                ? (persistentHwId != null ? "HW_" + persistentHwId : "XBOX_" + tailKey)
                                : (persistentHwId != null
                                    ? "HW_" + persistentHwId
                                    : $"GEN_{devVid:X4}_{devPid:X4}_{tailKey}");

                    // Track EVERY non-XInput HID handle (including both USB and BT handles of a dual-connected DualSense)
                    // so RawInput WM_INPUT always receives input packets regardless of which transport Windows streams on.
                    if (!isXInput && (isDualSense || isProController || (isSony && (devPid == 0x05C4 || devPid == 0x09CC))))
                    {
                        bool isBt = devId.Contains("BTH", StringComparison.Ordinal) ||
                                    devId.Contains("00001124", StringComparison.Ordinal) ||
                                    devId.Contains("00001812", StringComparison.Ordinal);

                        allNonXInputHidHandles.Add(new Services.HidDeviceDescriptor
                        {
                            RawInputHandle = hDevice,
                            UniqueId = resolvedUniqueId,
                            RawPath = rawPath,
                            Type = isDualSense ? ControllerType.PlayStation : isProController ? ControllerType.Nintendo : ControllerType.Generic,
                            VendorId = devVid,
                            ProductId = devPid,
                            IsBluetooth = isBt
                        });
                    }

                    if (seenHardwareIds.Contains(dedupeKey))
                        continue;

                    uint? igHint = null;
                    var igMatch = ExplicitSlotRegex.Match(devId);
                    if (igMatch.Success && uint.TryParse(igMatch.Groups[1].Value, out uint s))
                        igHint = s;

                    bool isVirtualWrapperCandidate =
                        !isKnownController &&
                        (isVirtualBus ||
                         devId.Contains("VIGEM", StringComparison.Ordinal) ||
                         devId.Contains("NEFARIUS", StringComparison.Ordinal) ||
                         devId.Contains("VIRTUAL", StringComparison.Ordinal)) &&
                        string.IsNullOrEmpty(persistentHwId);

                    ControllerInfo info;

                    if (isDualSense)
                    {
                        info = new ControllerInfo
                        {
                            UniqueId = persistentHwId != null ? "HW_" + persistentHwId : "PS5_" + tailKey,
                            Type = ControllerType.PlayStation,
                            Name = "DualSense",
                            DeviceId = rawDevId,
                            XInputSlot = 99,
                            BadgeColor = "#440070D1",
                            IconImageSource = DefaultDualSenseIconUri
                        };
                    }
                    else if (isProController)
                    {
                        info = new ControllerInfo
                        {
                            UniqueId = persistentHwId != null ? "HW_" + persistentHwId : "PRO_" + tailKey,
                            Type = ControllerType.Nintendo,
                            Name = "Pro Controller",
                            DeviceId = rawDevId,
                            XInputSlot = 99,
                            BadgeColor = "#44E60012",
                            IconImageSource = DefaultProControllerIconUri
                        };
                    }
                    else if (isXbox)
                    {
                        info = new ControllerInfo
                        {
                            UniqueId = persistentHwId != null ? "HW_" + persistentHwId : "XBOX_" + tailKey,
                            Type = ControllerType.Xbox,
                            Name = "Xbox Controller",
                            DeviceId = rawDevId,
                            XInputSlot = 99,
                            BadgeColor = "#44107C10",
                            IconImageSource = DefaultXboxIconUri
                        };
                    }
                    else
                    {
                        string genericName = !string.IsNullOrWhiteSpace(hidProduct)
                            ? hidProduct.Trim()
                            : "Generic Controller";

                        info = new ControllerInfo
                        {
                            UniqueId = persistentHwId != null
                                ? "HW_" + persistentHwId
                                : $"GEN_{(hasInfo ? devInfo.dwVendorId : 0):X4}_{(hasInfo ? devInfo.dwProductId : 0):X4}_{tailKey}",
                            Type = ControllerType.Generic,
                            Name = genericName,
                            DeviceId = rawDevId,
                            XInputSlot = 99,
                            BadgeColor = "#44888888",
                            IconImageSource = DefaultGenericIconUri
                        };
                    }

                    info.IconImageSource = ResolveEffectiveIconUri(info.UniqueId, info.Type);

                    seenHardwareIds.Add(dedupeKey);
                    candidates.Add(new DetectedControllerCandidate
                    {
                        Info = info,
                        VendorId = hasInfo ? devInfo.dwVendorId : 0,
                        ProductId = hasInfo ? devInfo.dwProductId : 0,
                        IgHint = igHint,
                        IsXInput = isXInput,
                        IsVirtualWrapper = isVirtualWrapperCandidate
                    });
                }
            }
            catch { }

            // Query real (VID, PID) for every active XInput slot via XInputGetCapabilitiesEx (#108).
            // This avoids the Windows USB &IG_00 collision where multiple standalone controllers all report IG_00.
            var activeSlots = new List<(uint Slot, uint Vid, uint Pid)>();
            for (uint slot = 0; slot < 4; slot++)
            {
                if ((xinputMask & (1 << (int)slot)) == 0)
                    continue;

                uint capVid = 0, capPid = 0;
                try
                {
                    if (XInputGetCapabilitiesEx(1, slot, 0, out XINPUT_CAPABILITIES_EX capsEx) == 0)
                    {
                        capVid = capsEx.VendorId;
                        capPid = capsEx.ProductId;
                    }
                }
                catch { }

                activeSlots.Add((slot, capVid, capPid));
            }

            // Collapse Steam Input / ViGEm / BetterJoy virtual Xbox 360 wrappers into physical DualSense / Pro Controllers
            // so a wired Switch Pro or DualSense does not appear twice and inherits the wrapper's XInput capability.
            var virtualWrappers = candidates.Where(c => c.IsVirtualWrapper).ToList();
            var physicalNonXInput = candidates
                .Where(c => (c.Info.Type == ControllerType.Nintendo || c.Info.Type == ControllerType.PlayStation) && !c.IsXInput)
                .ToList();

            foreach (var phys in physicalNonXInput)
            {
                if (virtualWrappers.Count == 0) break;
                var wrapper = virtualWrappers[0];
                virtualWrappers.RemoveAt(0);
                candidates.Remove(wrapper);
            }

            // Prioritize known first-party controllers (Xbox, DualSense, Pro Controller) before generic gamepads
            var orderedCandidates = candidates
                .OrderBy(c => c.Info.Type == ControllerType.Generic ? 1 : 0)
                .ThenBy(c => c.Info.UniqueId, StringComparer.OrdinalIgnoreCase)
                .Take(MaxDetectedControllers)
                .ToList();

            var usedSlots = new HashSet<uint>();

            // Pass 1: Exact (VID, PID) match against XInputGetCapabilitiesEx (handles multiple IG_00 USB controllers cleanly)
            foreach (var slotInfo in activeSlots)
            {
                if (slotInfo.Vid == 0 && slotInfo.Pid == 0) continue;

                var match = orderedCandidates.FirstOrDefault(c =>
                    c.Info.XInputSlot >= 4 &&
                    c.VendorId == slotInfo.Vid &&
                    c.ProductId == slotInfo.Pid &&
                    c.IgHint == slotInfo.Slot)
                    ?? orderedCandidates.FirstOrDefault(c =>
                        c.Info.XInputSlot >= 4 &&
                        c.VendorId == slotInfo.Vid &&
                        c.ProductId == slotInfo.Pid);

                if (match != null)
                {
                    match.Info.XInputSlot = slotInfo.Slot;
                    usedSlots.Add(slotInfo.Slot);
                }
            }

            // Pass 2: Assign remaining unclaimed active slots to XInput-flagged controllers first, then other unassigned controllers
            foreach (var candidate in orderedCandidates.Where(c => c.Info.XInputSlot >= 4).OrderByDescending(c => c.IsXInput))
            {
                if (candidate.IgHint.HasValue &&
                    activeSlots.Any(s => s.Slot == candidate.IgHint.Value) &&
                    !usedSlots.Contains(candidate.IgHint.Value))
                {
                    candidate.Info.XInputSlot = candidate.IgHint.Value;
                    usedSlots.Add(candidate.IgHint.Value);
                    continue;
                }

                int freeIdx = activeSlots.FindIndex(s => !usedSlots.Contains(s.Slot));
                if (freeIdx >= 0)
                {
                    uint freeSlot = activeSlots[freeIdx].Slot;
                    candidate.Info.XInputSlot = freeSlot;
                    usedSlots.Add(freeSlot);
                }
                else
                {
                    candidate.Info.XInputSlot = 99;
                }
            }

            var sortedList = orderedCandidates.Select(c => c.Info).ToList();
            for (int i = 0; i < sortedList.Count; i++)
            {
                sortedList[i].PlayerIndex = i + 1;
            }

            // Pass 3 (Safety net): if an active XInput slot STILL has no matching RawInput HID entry at all,
            // surface it as a generic controller so it is never invisible to the user.
            foreach (var slotInfo in activeSlots)
            {
                if (usedSlots.Contains(slotInfo.Slot) || sortedList.Count >= MaxDetectedControllers)
                    continue;

                string fallbackId = $"XINPUT_SLOT_{slotInfo.Slot}";
                sortedList.Add(new ControllerInfo
                {
                    UniqueId = fallbackId,
                    PlayerIndex = sortedList.Count + 1,
                    XInputSlot = slotInfo.Slot,
                    Type = ControllerType.Generic,
                    Name = "Generic Controller",
                    DeviceId = $"XINPUT\\SLOT_{slotInfo.Slot}",
                    BadgeColor = "#44888888",
                    IconImageSource = ResolveEffectiveIconUri(fallbackId, ControllerType.Generic)
                });
                usedSlots.Add(slotInfo.Slot);
            }

            // Sync native HID RawInput tracking for controllers that do NOT have an active XInput slot
            // (so DualSense / Switch Pro work natively via WM_INPUT without double-reading if wrapped in XInput).
            var xinputBackedIds = new HashSet<string>(
                sortedList.Where(c => c.XInputSlot < 4).Select(c => c.UniqueId),
                StringComparer.OrdinalIgnoreCase);

            var nativeHidDescriptors = allNonXInputHidHandles
                .Where(d => !xinputBackedIds.Contains(d.UniqueId))
                .ToList();

            _anyHidControllerActive = nativeHidDescriptors.Count > 0;
            _hidInputService.UpdateTrackedDevices(nativeHidDescriptors);

            return sortedList;
        }

        private (string Serial, string Product, bool CapsKnown, bool HasGamepadCaps, string UsbParentSerial, bool IsVirtualBus) ReadHidMetadataCached(string rawPath, uint expectedVendorId, uint expectedProductId)
        {
            if (_hidMetadataCache.TryGetValue(rawPath, out var cached))
                return cached;

            string serial = "";
            string product = "";
            bool capsKnown = false;
            bool hasGamepadCaps = false;
            ushort featureReportLen = 0;
            IntPtr hFile = INVALID_HANDLE_VALUE;
            try
            {
                hFile = CreateFileW(rawPath, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (hFile != INVALID_HANDLE_VALUE && hFile != IntPtr.Zero)
                {
                    var buf = new char[128];
                    if (HidD_GetSerialNumberString(hFile, buf, (uint)(buf.Length * 2)))
                    {
                        int nullIdx = Array.IndexOf(buf, '\0');
                        serial = (nullIdx >= 0 ? new string(buf, 0, nullIdx) : new string(buf)).Trim();
                    }

                    Array.Clear(buf, 0, buf.Length);
                    if (HidD_GetProductString(hFile, buf, (uint)(buf.Length * 2)))
                    {
                        int nullIdx = Array.IndexOf(buf, '\0');
                        product = (nullIdx >= 0 ? new string(buf, 0, nullIdx) : new string(buf)).Trim();
                    }

                    if (HidD_GetPreparsedData(hFile, out IntPtr ppd) && ppd != IntPtr.Zero)
                    {
                        try
                        {
                            if (HidP_GetCaps(ppd, out HIDP_CAPS caps) == HIDP_STATUS_SUCCESS)
                            {
                                capsKnown = true;
                                hasGamepadCaps = caps.NumberInputButtonCaps > 0 && caps.NumberInputValueCaps > 0;
                                featureReportLen = caps.FeatureReportByteLength;
                            }
                        }
                        finally
                        {
                            HidD_FreePreparsedData(ppd);
                        }
                    }

                    // Sony DualSense (0CE6 / 0DF2) and DualShock 4 (05C4 / 09CC) do not expose a USB string serial,
                    // so read their hardware Bluetooth MAC directly from the non-destructive HID Feature Report
                    // (0x09 on DualSense, 0x12 on DualShock 4) — matching their Bluetooth HID serial identically!
                    if (string.IsNullOrEmpty(serial) && expectedVendorId == 0x054C && featureReportLen >= 20)
                    {
                        byte reportId = expectedProductId switch
                        {
                            0x0CE6 or 0x0DF2 => 0x09, // DualSense / DualSense Edge USB pairing info
                            0x05C4 or 0x09CC => 0x12, // DualShock 4 v1 / v2 USB pairing info
                            _ => 0x00
                        };

                        if (reportId != 0)
                        {
                            byte[] feat = new byte[featureReportLen];
                            feat[0] = reportId;
                            if (HidD_GetFeature(hFile, feat, (uint)feat.Length))
                            {
                                string mac = $"{feat[6]:X2}{feat[5]:X2}{feat[4]:X2}{feat[3]:X2}{feat[2]:X2}{feat[1]:X2}";
                                if (mac != "000000000000" && mac != "FFFFFFFFFFFF")
                                {
                                    serial = mac;
                                }
                            }
                        }
                    }
                }
            }
            catch { }
            finally
            {
                if (hFile != INVALID_HANDLE_VALUE && hFile != IntPtr.Zero)
                    CloseHandle(hFile);
            }

            var (usbParentSerial, isVirtualBus) = QueryPnpParentMetadata(rawPath, expectedVendorId);

            var entry = (serial, product, capsKnown, hasGamepadCaps, usbParentSerial, isVirtualBus);
            if (_hidMetadataCache.Count > 128)
                _hidMetadataCache.Clear();
            _hidMetadataCache[rawPath] = entry;
            return entry;
        }

        private static (string UsbSerial, bool IsVirtualBus) QueryPnpParentMetadata(string rawPath, uint expectedVendorId)
        {
            string usbSerial = "";
            bool isVirtualBus = false;
            try
            {
                string norm = rawPath.StartsWith(@"\\?\", StringComparison.Ordinal) ? rawPath.Substring(4) : rawPath;
                int guidIdx = norm.LastIndexOf("#{", StringComparison.Ordinal);
                if (guidIdx > 0) norm = norm.Substring(0, guidIdx);
                string pnpId = norm.Replace('#', '\\');

                if (CM_Locate_DevNodeW(out uint devInst, pnpId, 0) != 0)
                    return (usbSerial, isVirtualBus);

                string expectedVidPrefix = expectedVendorId != 0 ? $"USB\\VID_{expectedVendorId:X4}&" : "USB\\VID_";
                bool crossedBluetoothBus = false;

                var buf = new char[512];
                for (int depth = 0; depth < 4; depth++)
                {
                    if (CM_Get_Parent(out uint parent, devInst, 0) != 0)
                        break;

                    Array.Clear(buf, 0, buf.Length);
                    if (CM_Get_Device_IDW(parent, buf, (uint)buf.Length, 0) == 0)
                    {
                        int z = Array.IndexOf(buf, '\0');
                        string parentId = (z >= 0 ? new string(buf, 0, z) : new string(buf)).ToUpperInvariant();

                        if (parentId.StartsWith("BTH", StringComparison.Ordinal))
                        {
                            // Never read the PC's USB Bluetooth adapter serial as the controller's serial!
                            crossedBluetoothBus = true;
                        }

                        if (parentId.Contains("VIGEM", StringComparison.Ordinal) ||
                            parentId.Contains("NEFARIUS", StringComparison.Ordinal) ||
                            parentId.Contains("VIRTUAL", StringComparison.Ordinal) ||
                            parentId.StartsWith("ROOT\\", StringComparison.Ordinal) ||
                            parentId.StartsWith("SWD\\", StringComparison.Ordinal))
                        {
                            isVirtualBus = true;
                        }

                        // Real USB hardware serial sits on USB\VID_xxxx&PID_xxxx\<SERIAL> (same VID, no '&' in instance token).
                        // On Xbox Series X|S over USB-C, Microsoft encodes the 14-char ASCII serial as 28 hex chars
                        // (e.g. 30324B4D... -> 02KM...), matching the BLE GATT 0x2A25 Serial Number String identically!
                        if (!crossedBluetoothBus &&
                            string.IsNullOrEmpty(usbSerial) &&
                            parentId.StartsWith(expectedVidPrefix, StringComparison.Ordinal) &&
                            !parentId.Contains("&IG_", StringComparison.Ordinal) &&
                            !parentId.Contains("&MI_", StringComparison.Ordinal))
                        {
                            int lastSlash = parentId.LastIndexOf('\\');
                            if (lastSlash > 0 && lastSlash < parentId.Length - 1)
                            {
                                string instanceToken = parentId.Substring(lastSlash + 1);
                                if (!instanceToken.Contains('&') && instanceToken.Length >= 6)
                                {
                                    usbSerial = TryDecodeHexEncodedAsciiSerial(instanceToken) ?? instanceToken;
                                }
                            }
                        }
                    }

                    devInst = parent;
                }
            }
            catch { }

            return (usbSerial, isVirtualBus);
        }

        private static string? TryDecodeHexEncodedAsciiSerial(string token)
        {
            // Xbox One / Series USB composite serials are ASCII strings encoded as uppercase hex pairs (e.g. 28 hex chars -> 14 ASCII chars)
            if (token.Length < 12 || (token.Length & 1) != 0)
                return null;

            var chars = new char[token.Length / 2];
            for (int i = 0; i < token.Length; i += 2)
            {
                int hi = HexVal(token[i]);
                int lo = HexVal(token[i + 1]);
                if (hi < 0 || lo < 0) return null;

                int b = (hi << 4) | lo;
                if (!((b >= '0' && b <= '9') || (b >= 'A' && b <= 'Z') || (b >= 'a' && b <= 'z') || b == '-' || b == '_'))
                    return null;

                chars[i / 2] = char.ToUpperInvariant((char)b);
            }

            string decoded = new string(chars);
            return decoded.Length >= 6 && decoded.Any(c => c != '0') ? decoded : null;
        }

        private static int HexVal(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            return -1;
        }

        private string? ResolvePersistentHardwareId(string upperDevId, string hidSerial, string usbParentSerial)
        {
            // 1. Hardware serial from HID (on Switch Pro & DualSense over USB this is their exact 12-hex BT MAC!)
            if (!string.IsNullOrWhiteSpace(hidSerial))
            {
                string cleaned = CleanHardwareSerial(hidSerial);
                if (!string.IsNullOrEmpty(cleaned))
                    return cleaned;
            }

            // 2. USB parent device hardware serial (e.g. Xbox Series X|S wired USB-C -> 14-char serial like 02KM0328867134)
            if (!string.IsNullOrWhiteSpace(usbParentSerial))
            {
                string cleaned = CleanHardwareSerial(usbParentSerial);
                if (!string.IsNullOrEmpty(cleaned))
                    return cleaned;
            }

            // 3. Bluetooth / BLE path: try cached GATT Device Information Service serial (0x2A25) first so
            //    Xbox Series X|S over BLE resolves to the EXACT SAME 14-char serial as USB-C!
            if (upperDevId.Contains("BTH", StringComparison.Ordinal) ||
                upperDevId.Contains("00001124", StringComparison.Ordinal) ||
                upperDevId.Contains("00001812", StringComparison.Ordinal))
            {
                foreach (Match m in BtMacRegex.Matches(upperDevId))
                {
                    string mac = m.Groups[1].Value;
                    if (mac == "000000000000" || mac.StartsWith("00001", StringComparison.Ordinal))
                        continue;

                    if (upperDevId.Contains("00001812", StringComparison.Ordinal) || upperDevId.Contains("BTHLE", StringComparison.Ordinal))
                    {
                        string? bleSerial = ReadBleCachedSerialNumber(mac);
                        if (!string.IsNullOrEmpty(bleSerial))
                            return bleSerial;
                    }

                    return mac;
                }
            }

            return null;
        }

        private static string CleanHardwareSerial(string raw)
        {
            string cleaned = new string(raw
                .Where(char.IsLetterOrDigit)
                .Select(char.ToUpperInvariant)
                .ToArray());
            return cleaned.Length >= 6 && cleaned.Any(c => c != '0') ? cleaned : "";
        }

        private string? ReadBleCachedSerialNumber(string btMacUpper)
        {
            if (_bleSerialCache.TryGetValue(btMacUpper, out string? cached))
                return string.IsNullOrEmpty(cached) ? null : cached;

            string found = "";
            Guid g = GUID_GATT_DEVICE_INFO_SERVICE;
            IntPtr hDevInfo = SetupDiGetClassDevsW(ref g, null, IntPtr.Zero, DIGCF_DEVICEINTERFACE);
            if (hDevInfo != INVALID_HANDLE_VALUE && hDevInfo != IntPtr.Zero)
            {
                try
                {
                    for (uint idx = 0; ; idx++)
                    {
                        var did = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
                        if (!SetupDiEnumDeviceInterfaces(hDevInfo, IntPtr.Zero, ref g, idx, ref did))
                            break;

                        SetupDiGetDeviceInterfaceDetailW(hDevInfo, ref did, IntPtr.Zero, 0, out uint reqSize, IntPtr.Zero);
                        if (reqSize <= 4) continue;

                        IntPtr pDetail = Marshal.AllocHGlobal((int)reqSize);
                        try
                        {
                            Marshal.WriteInt32(pDetail, IntPtr.Size == 8 ? 8 : 6);
                            if (!SetupDiGetDeviceInterfaceDetailW(hDevInfo, ref did, pDetail, reqSize, out _, IntPtr.Zero))
                                continue;

                            string? path = Marshal.PtrToStringUni(IntPtr.Add(pDetail, 4));
                            if (string.IsNullOrEmpty(path) || !path.ToUpperInvariant().Contains(btMacUpper, StringComparison.Ordinal))
                                continue;

                            IntPtr hf = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                            if (hf == INVALID_HANDLE_VALUE || hf == IntPtr.Zero)
                                continue;

                            try
                            {
                                BluetoothGATTGetServices(hf, 0, null, out ushort svcCount, 0);
                                if (svcCount == 0) continue;

                                var svcs = new BTH_LE_GATT_SERVICE[svcCount];
                                if (BluetoothGATTGetServices(hf, svcCount, svcs, out svcCount, 0) != 0)
                                    continue;

                                for (int s = 0; s < svcCount && string.IsNullOrEmpty(found); s++)
                                {
                                    BluetoothGATTGetCharacteristics(hf, ref svcs[s], 0, null, out ushort chCount, 0);
                                    if (chCount == 0) continue;

                                    var chs = new BTH_LE_GATT_CHARACTERISTIC[chCount];
                                    if (BluetoothGATTGetCharacteristics(hf, ref svcs[s], chCount, chs, out chCount, 0) != 0)
                                        continue;

                                    for (int c = 0; c < chCount; c++)
                                    {
                                        if (chs[c].CharacteristicUuid.IsShortUuid == 0 ||
                                            chs[c].CharacteristicUuid.ShortUuid != GATT_CHAR_SERIAL_NUMBER_STRING)
                                            continue;

                                        // Prefer instant cache read (0x08); fall back to live GATT read (0) since this BLE controller is currently connected
                                        uint gattFlags = BLUETOOTH_GATT_FLAG_FORCE_READ_FROM_CACHE;
                                        BluetoothGATTGetCharacteristicValue(hf, ref chs[c], 0, IntPtr.Zero, out ushort valReq, gattFlags);
                                        if (valReq <= 4)
                                        {
                                            gattFlags = 0;
                                            BluetoothGATTGetCharacteristicValue(hf, ref chs[c], 0, IntPtr.Zero, out valReq, gattFlags);
                                        }
                                        if (valReq <= 4) break;

                                        IntPtr pVal = Marshal.AllocHGlobal(valReq);
                                        try
                                        {
                                            if (BluetoothGATTGetCharacteristicValue(hf, ref chs[c], valReq, pVal, out _, gattFlags) == 0)
                                            {
                                                int dataLen = Marshal.ReadInt32(pVal);
                                                if (dataLen > 0 && dataLen <= valReq - 4)
                                                {
                                                    byte[] bytes = new byte[dataLen];
                                                    Marshal.Copy(IntPtr.Add(pVal, 4), bytes, 0, dataLen);
                                                    string rawSerial = System.Text.Encoding.UTF8.GetString(bytes).TrimEnd('\0').Trim();
                                                    found = CleanHardwareSerial(rawSerial);
                                                }
                                            }
                                        }
                                        finally
                                        {
                                            Marshal.FreeHGlobal(pVal);
                                        }
                                        break;
                                    }
                                }
                            }
                            finally
                            {
                                CloseHandle(hf);
                            }

                            if (!string.IsNullOrEmpty(found))
                                break;
                        }
                        finally
                        {
                            Marshal.FreeHGlobal(pDetail);
                        }
                    }
                }
                catch { }
                finally
                {
                    SetupDiDestroyDeviceInfoList(hDevInfo);
                }
            }

            if (_bleSerialCache.Count > 64)
                _bleSerialCache.Clear();
            _bleSerialCache[btMacUpper] = found;
            return string.IsNullOrEmpty(found) ? null : found;
        }

        private void CheckControllerShortcuts()
        {
            if (Interlocked.Exchange(ref _isPollingInput, 1) == 1) return;

            try
            {
                bool isShortcutActiveNow = false;
                bool isExitCursorComboNow = false;
                bool anyXInputSlotConnected = false;
                int liveXInputMask = 0;
                ushort combinedButtons = 0;

                short cursorLX = 0, cursorLY = 0, cursorRY = 0;
                byte cursorLT = 0, cursorRT = 0;
                bool cursorMode = _isCursorModeActive;
                int allowedMask = _allowedXInputSlotMask;
                string? allowedHidId = _allowedHidControllerId;
                bool anyAllowedControllerConnected = false;

                ushort m1 = (ushort)_shortcutMask1;
                ushort m2 = (ushort)_shortcutMask2;

                void AccumulateGamepadInput(ushort buttons, byte lt, byte rt, short lx, short ly, short rx, short ry)
                {
                    if (cursorMode)
                    {
                        // Check L3 + R3 exit combo
                        if ((buttons & XINPUT_GAMEPAD_LEFT_THUMB) != 0 &&
                            (buttons & XINPUT_GAMEPAD_RIGHT_THUMB) != 0)
                        {
                            isExitCursorComboNow = true;
                        }

                        // Combine analog & trigger inputs across connected controllers (strongest deflection wins)
                        if (Math.Abs((int)lx) > Math.Abs((int)cursorLX)) cursorLX = lx;
                        if (Math.Abs((int)ly) > Math.Abs((int)cursorLY)) cursorLY = ly;
                        if (Math.Abs((int)ry) > Math.Abs((int)cursorRY)) cursorRY = ry;
                        if (lt > cursorLT) cursorLT = lt;
                        if (rt > cursorRT) cursorRT = rt;
                    }
                    else
                    {
                        // Synthesize directional navigation from analog thumbsticks (left stick, falling back to right stick)
                        int thumbX = lx;
                        int thumbY = ly;
                        if (Math.Abs(thumbX) < ThumbstickThreshold && Math.Abs(thumbY) < ThumbstickThreshold)
                        {
                            thumbX = rx;
                            thumbY = ry;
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

                    if (m1 != 0 &&
                        (buttons & m1) != 0 &&
                        (m2 == 0 || (buttons & m2) != 0))
                    {
                        isShortcutActiveNow = true;
                    }
                }

                static bool HasMeaningfulInput(ushort buttons, byte lt, byte rt, short lx, short ly, short rx, short ry) =>
                    buttons != 0 ||
                    lt > 40 || rt > 40 ||
                    Math.Abs((int)lx) >= ThumbstickThreshold || Math.Abs((int)ly) >= ThumbstickThreshold ||
                    Math.Abs((int)rx) >= ThumbstickThreshold || Math.Abs((int)ry) >= ThumbstickThreshold;

                // 1. Read XInput controllers (Xbox, Mamba One, XInput wrappers)
                for (uint slot = 0; slot < 4; slot++)
                {
                    if (XInputGetStateEx(slot, out XINPUT_STATE state) == 0)
                    {
                        anyXInputSlotConnected = true;
                        liveXInputMask |= (1 << (int)slot);

                        // Ignore secondary controllers completely when Primary-Controller-Only mode is enabled
                        if ((allowedMask & (1 << (int)slot)) == 0)
                            continue;

                        anyAllowedControllerConnected = true;
                        var gp = state.Gamepad;
                        if (HasMeaningfulInput(gp.wButtons, gp.bLeftTrigger, gp.bRightTrigger, gp.sThumbLX, gp.sThumbLY, gp.sThumbRX, gp.sThumbRY))
                        {
                            NotifyActiveControllerType(_slotControllerTypes[slot]);
                        }

                        AccumulateGamepadInput(
                            gp.wButtons,
                            gp.bLeftTrigger,
                            gp.bRightTrigger,
                            gp.sThumbLX,
                            gp.sThumbLY,
                            gp.sThumbRX,
                            gp.sThumbRY);
                    }
                }

                // 2. Read native HID controllers (DualSense, Switch Pro Controller, DualShock 4)
                bool anyHidConnected = _anyHidControllerActive;
                if (anyHidConnected)
                {
                    if (allowedHidId == null || allowedHidId.Length > 0)
                        anyAllowedControllerConnected = true;

                    _hidInputService.CopyLatestStates(_hidStateScratch);
                    for (int i = 0; i < _hidStateScratch.Count; i++)
                    {
                        var (uniqueId, hidState) = _hidStateScratch[i];

                        // allowedHidId == null => all HID allowed; "" => all HID blocked; non-empty => only that ID
                        if (allowedHidId != null &&
                            (allowedHidId.Length == 0 || !string.Equals(uniqueId, allowedHidId, StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }

                        if (HasMeaningfulInput(hidState.Buttons, hidState.LeftTrigger, hidState.RightTrigger, hidState.ThumbLX, hidState.ThumbLY, hidState.ThumbRX, hidState.ThumbRY))
                        {
                            ControllerType hidType = ControllerType.Xbox;
                            lock (_controllersLock)
                            {
                                _hidControllerTypes.TryGetValue(uniqueId, out hidType);
                            }
                            NotifyActiveControllerType(hidType);
                        }

                        AccumulateGamepadInput(
                            hidState.Buttons,
                            hidState.LeftTrigger,
                            hidState.RightTrigger,
                            hidState.ThumbLX,
                            hidState.ThumbLY,
                            hidState.ThumbRX,
                            hidState.ThumbRY);
                    }
                }

                if (anyXInputSlotConnected != _anyXInputActive || liveXInputMask != _lastXInputMask)
                {
                    _anyXInputActive = anyXInputSlotConnected;
                    _ = Task.Run(CheckControllers);
                }

                if (cursorMode)
                {
                    if ((!anyXInputSlotConnected && !anyHidConnected) || !anyAllowedControllerConnected)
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
