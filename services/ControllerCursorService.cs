using System;
using System.Runtime.InteropServices;

namespace GameBox.Services
{
    /// <summary>
    /// Translates XInput analog sticks and triggers into native Windows mouse movement,
    /// left/right clicks (RT = Left Click, LT = Right Click, with full drag-and-drop hold support),
    /// and vertical wheel scrolling (Right Stick Y) using Win32 <c>SendInput</c>.
    /// Uses zero CPU when cursor mode is inactive.
    /// </summary>
    internal sealed class ControllerCursorService
    {
        private const uint INPUT_MOUSE = 0;

        private const uint MOUSEEVENTF_MOVE      = 0x0001;
        private const uint MOUSEEVENTF_LEFTDOWN  = 0x0002;
        private const uint MOUSEEVENTF_LEFTUP    = 0x0004;
        private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        private const uint MOUSEEVENTF_RIGHTUP   = 0x0010;
        private const uint MOUSEEVENTF_WHEEL     = 0x0800;

        private const double LeftStickDeadzone = 6200.0;
        private const double RightStickDeadzone = 8000.0;
        private const double MaxStickValue = 32767.0;

        // Tuned for 16ms (~60Hz) polling: fine precision at low tilt, fast sweep at full tilt
        private const double MaxPixelsPerTick = 19.0;
        private const double MaxWheelDeltaPerTick = 48.0; // 120 = 1 standard notch

        // Trigger hysteresis prevents accidental double-clicks around the threshold
        private const byte TriggerPressThreshold = 85;
        private const byte TriggerReleaseThreshold = 45;

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public InputUnion U;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        private static readonly int InputSize = Marshal.SizeOf<INPUT>();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        private double _accumX;
        private double _accumY;
        private double _accumWheel;
        private bool _leftButtonDown;
        private bool _rightButtonDown;

        /// <summary>Resets fractional accumulators and ensures no mouse buttons remain logically held.</summary>
        public void Reset()
        {
            ReleaseHeldButtons();
            _accumX = 0;
            _accumY = 0;
            _accumWheel = 0;
        }

        /// <summary>Releases any mouse buttons currently held down by the controller triggers.</summary>
        public void ReleaseHeldButtons()
        {
            if (_leftButtonDown)
            {
                _leftButtonDown = false;
                SendMouseFlags(MOUSEEVENTF_LEFTUP);
            }
            if (_rightButtonDown)
            {
                _rightButtonDown = false;
                SendMouseFlags(MOUSEEVENTF_RIGHTUP);
            }
        }

        /// <summary>
        /// Processes a single 16ms controller frame:
        /// Left Stick moves cursor, Right Stick Y scrolls wheel, RT = Left Click, LT = Right Click.
        /// </summary>
        public void ProcessFrame(short thumbLX, short thumbLY, short thumbRY, byte leftTrigger, byte rightTrigger)
        {
            // 1. Left Stick -> Cursor movement (radial deadzone + smooth acceleration curve)
            double lx = thumbLX;
            double ly = thumbLY;
            double mag = Math.Sqrt(lx * lx + ly * ly);
            if (mag > LeftStickDeadzone)
            {
                double norm = Math.Min(1.0, (mag - LeftStickDeadzone) / (MaxStickValue - LeftStickDeadzone));
                double speed = Math.Pow(norm, 1.75) * MaxPixelsPerTick;
                double dirX = lx / mag;
                double dirY = -ly / mag; // XInput Y+ is up, screen Y+ is down

                _accumX += dirX * speed;
                _accumY += dirY * speed;

                int dx = (int)Math.Truncate(_accumX);
                int dy = (int)Math.Truncate(_accumY);
                if (dx != 0 || dy != 0)
                {
                    _accumX -= dx;
                    _accumY -= dy;
                    SendMouseMove(dx, dy);
                }
            }
            else
            {
                _accumX = 0;
                _accumY = 0;
            }

            // 2. Right Stick Y -> Vertical scroll wheel
            double ry = thumbRY;
            double absRy = Math.Abs(ry);
            if (absRy > RightStickDeadzone)
            {
                double normScroll = Math.Min(1.0, (absRy - RightStickDeadzone) / (MaxStickValue - RightStickDeadzone));
                double wheelDelta = Math.Sign(ry) * Math.Pow(normScroll, 1.6) * MaxWheelDeltaPerTick;
                _accumWheel += wheelDelta;

                int sendWheel = (int)Math.Truncate(_accumWheel);
                if (Math.Abs(sendWheel) >= 12)
                {
                    _accumWheel -= sendWheel;
                    SendMouseWheel(sendWheel);
                }
            }
            else
            {
                _accumWheel = 0;
            }

            // 3. Right Trigger (RT) -> Left Mouse Button
            if (!_leftButtonDown && rightTrigger >= TriggerPressThreshold)
            {
                _leftButtonDown = true;
                SendMouseFlags(MOUSEEVENTF_LEFTDOWN);
            }
            else if (_leftButtonDown && rightTrigger <= TriggerReleaseThreshold)
            {
                _leftButtonDown = false;
                SendMouseFlags(MOUSEEVENTF_LEFTUP);
            }

            // 4. Left Trigger (LT) -> Right Mouse Button
            if (!_rightButtonDown && leftTrigger >= TriggerPressThreshold)
            {
                _rightButtonDown = true;
                SendMouseFlags(MOUSEEVENTF_RIGHTDOWN);
            }
            else if (_rightButtonDown && leftTrigger <= TriggerReleaseThreshold)
            {
                _rightButtonDown = false;
                SendMouseFlags(MOUSEEVENTF_RIGHTUP);
            }
        }

        private static void SendMouseMove(int dx, int dy)
        {
            var inputs = new[]
            {
                new INPUT
                {
                    type = INPUT_MOUSE,
                    U = new InputUnion
                    {
                        mi = new MOUSEINPUT
                        {
                            dx = dx,
                            dy = dy,
                            dwFlags = MOUSEEVENTF_MOVE
                        }
                    }
                }
            };
            SendInput(1, inputs, InputSize);
        }

        private static void SendMouseWheel(int wheelDelta)
        {
            var inputs = new[]
            {
                new INPUT
                {
                    type = INPUT_MOUSE,
                    U = new InputUnion
                    {
                        mi = new MOUSEINPUT
                        {
                            mouseData = unchecked((uint)wheelDelta),
                            dwFlags = MOUSEEVENTF_WHEEL
                        }
                    }
                }
            };
            SendInput(1, inputs, InputSize);
        }

        private static void SendMouseFlags(uint flags)
        {
            var inputs = new[]
            {
                new INPUT
                {
                    type = INPUT_MOUSE,
                    U = new InputUnion
                    {
                        mi = new MOUSEINPUT
                        {
                            dwFlags = flags
                        }
                    }
                }
            };
            SendInput(1, inputs, InputSize);
        }
    }
}
