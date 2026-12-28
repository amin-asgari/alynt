using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Alynt.Desktop.Networking;

namespace Alynt.Desktop.Services;

public sealed class RemoteInputService
{
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;
    private const uint MouseEventMove = 0x0001;
    private const uint MouseEventLeftDown = 0x0002;
    private const uint MouseEventLeftUp = 0x0004;
    private const uint MouseEventRightDown = 0x0008;
    private const uint MouseEventRightUp = 0x0010;
    private const uint MouseEventVirtualDesk = 0x4000;
    private const uint MouseEventAbsolute = 0x8000;
    private const uint KeyEventKeyUp = 0x0002;
    private const uint KeyEventUnicode = 0x0004;
    private const ushort VirtualKeyBack = 0x08;
    private const ushort VirtualKeyReturn = 0x0D;
    private const double PointerSensitivity = 1.35;

    public bool TryInject(string payload)
    {
        var fields = LanProtocol.ParseFields(payload);
        if (!fields.TryGetValue("type", out var type)) return false;
        return type switch
        {
            "pointer" => TryInjectPointer(fields),
            "text" => TryInjectText(fields),
            "key" => TryInjectKey(fields),
            _ => false,
        };
    }

    private static bool TryInjectPointer(IReadOnlyDictionary<string, string> fields)
    {
        if (!fields.TryGetValue("action", out var action)) return false;
        return action switch
        {
            "move" => TryMovePointer(fields),
            "left_click" => SendMouseButtons(MouseEventLeftDown, MouseEventLeftUp),
            "left_double" => SendMouseButtons(
                MouseEventLeftDown,
                MouseEventLeftUp,
                MouseEventLeftDown,
                MouseEventLeftUp),
            "right_click" => SendMouseButtons(MouseEventRightDown, MouseEventRightUp),
            _ => false,
        };
    }

    private static bool TryMovePointer(IReadOnlyDictionary<string, string> fields)
    {
        if (!fields.TryGetValue("dx", out var dxValue) ||
            !fields.TryGetValue("dy", out var dyValue) ||
            !float.TryParse(dxValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var dx) ||
            !float.TryParse(dyValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var dy) ||
            !GetCursorPos(out var current))
        {
            return false;
        }

        var virtualX = GetSystemMetrics(SmXVirtualScreen);
        var virtualY = GetSystemMetrics(SmYVirtualScreen);
        var virtualWidth = GetSystemMetrics(SmCxVirtualScreen);
        var virtualHeight = GetSystemMetrics(SmCyVirtualScreen);
        if (virtualWidth <= 1 || virtualHeight <= 1) return false;

        var targetX = Math.Clamp(
            current.X + (int)Math.Round(dx * virtualWidth * PointerSensitivity),
            virtualX,
            virtualX + virtualWidth - 1);
        var targetY = Math.Clamp(
            current.Y + (int)Math.Round(dy * virtualHeight * PointerSensitivity),
            virtualY,
            virtualY + virtualHeight - 1);
        var normalizedX = (int)Math.Round((targetX - virtualX) * 65_535d / (virtualWidth - 1));
        var normalizedY = (int)Math.Round((targetY - virtualY) * 65_535d / (virtualHeight - 1));
        return SendInputs([
            MouseInputEvent(normalizedX, normalizedY,
                MouseEventMove | MouseEventAbsolute | MouseEventVirtualDesk),
        ]);
    }

    private static bool SendMouseButtons(params uint[] flags)
    {
        var inputs = new Input[flags.Length];
        for (var index = 0; index < flags.Length; index++)
        {
            inputs[index] = MouseInputEvent(0, 0, flags[index]);
        }
        return SendInputs(inputs);
    }

    private static bool TryInjectText(IReadOnlyDictionary<string, string> fields)
    {
        if (!fields.TryGetValue("data", out var encoded)) return false;
        string text;
        try
        {
            text = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
        }
        catch (FormatException)
        {
            return false;
        }
        if (text.Length == 0) return true;

        var inputs = new List<Input>(text.Length * 2);
        foreach (var character in text)
        {
            inputs.Add(UnicodeInputEvent(character, keyUp: false));
            inputs.Add(UnicodeInputEvent(character, keyUp: true));
        }
        return SendInputs([.. inputs]);
    }

    private static bool TryInjectKey(IReadOnlyDictionary<string, string> fields)
    {
        if (!fields.TryGetValue("key", out var key)) return false;
        var virtualKey = key switch
        {
            "backspace" => VirtualKeyBack,
            "enter" => VirtualKeyReturn,
            _ => (ushort)0,
        };
        if (virtualKey == 0) return false;
        return SendInputs([
            VirtualKeyInputEvent(virtualKey, keyUp: false),
            VirtualKeyInputEvent(virtualKey, keyUp: true),
        ]);
    }

    private static Input MouseInputEvent(int dx, int dy, uint flags) => new()
    {
        Type = InputMouse,
        Union = new InputUnion
        {
            Mouse = new MouseInput { Dx = dx, Dy = dy, Flags = flags },
        },
    };

    private static Input UnicodeInputEvent(char character, bool keyUp) => new()
    {
        Type = InputKeyboard,
        Union = new InputUnion
        {
            Keyboard = new KeyboardInput
            {
                ScanCode = character,
                Flags = KeyEventUnicode | (keyUp ? KeyEventKeyUp : 0),
            },
        },
    };

    private static Input VirtualKeyInputEvent(ushort virtualKey, bool keyUp) => new()
    {
        Type = InputKeyboard,
        Union = new InputUnion
        {
            Keyboard = new KeyboardInput
            {
                VirtualKey = virtualKey,
                Flags = keyUp ? KeyEventKeyUp : 0,
            },
        },
    };

    private static bool SendInputs(Input[] inputs) =>
        inputs.Length > 0 && SendInput(
            checked((uint)inputs.Length),
            inputs,
            Marshal.SizeOf<Input>()) == inputs.Length;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint inputCount, Input[] inputs, int inputSize);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
        [FieldOffset(0)] public HardwareInput Hardware;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HardwareInput
    {
        public uint Message;
        public ushort ParameterLow;
        public ushort ParameterHigh;
    }
}
