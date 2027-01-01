using Microsoft.Win32;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace YogaITS.Tray.Services.Touch;

internal static class PrecisionTouchpad
{
    internal const string StatusKey = @"Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad\Status";

    internal static TouchState Read()
    {
        // TOUCHPAD_PARAMETERS_V1. The user preference and current activity are separate bits.
        uint[] parameters = new uint[11];
        parameters[0] = 1;
        if (SystemParametersInfoW(0xAE, 44, parameters, 0))
            return Decode(parameters[3], parameters[4]);

        // Before SPI_GETTOUCHPADPARAMETERS, Windows exposes the preference in Status.
        using var key = Registry.CurrentUser.OpenSubKey(StatusKey);
        return key?.GetValue("Enabled") switch
        {
            0 => new(true, false),
            1 => new(true, true),
            _ => TouchState.Unavailable("无法读取 Windows 触摸板开关。")
        };
    }

    internal static TouchState Decode(uint status, uint settings)
    {
        if ((status & 3) != 1) return TouchState.Unavailable("无法确认 Windows 精密触摸板。");
        bool enabled = (status & 8) != 0;
        if (!enabled || (status & 16) != 0) return new(true, enabled);
        return new(true, true, (status & 4) != 0 && (settings & 1) == 0
            ? "已连接鼠标，Windows 暂停触摸板输入。" : "Windows 已暂停触摸板输入。");
    }

    internal static void Set(bool enable)
    {
        // Windows' precision touchpad shortcut is a toggle. Never retry or send it blindly.
        var current = Read();
        if (current.Enabled is null) throw new InvalidOperationException(current.Detail);
        if (current.Enabled == enable) return;
        ushort[] keys = [0x11, 0x5B, 0x87]; // Ctrl + Win + F24
        foreach (int key in new[] { 0x10, 0x11, 0x12, 0x5B, 0x5C, 0x87 })
            if (GetAsyncKeyState(key) < 0) throw new InvalidOperationException("请松开组合键后重试。");
        Input[] input = [.. keys.Select(key => new Input(key, 0)), .. keys.Reverse().Select(key => new Input(key, 2))];
        uint sent = SendInput((uint)input.Length, input, Marshal.SizeOf<Input>());
        int error = Marshal.GetLastWin32Error();
        Trace.WriteLine($"SendInput(Ctrl+Win+F24)={sent}/{input.Length}");
        if (sent == input.Length) return;
        if (sent > 0)
        {
            // Release only keys whose down events were accepted without matching key-up events.
            int held = Math.Min((int)sent, input.Length - (int)sent);
            SendInput((uint)held, input[^held..], Marshal.SizeOf<Input>());
        }
        throw new InvalidOperationException($"Windows 未接受触摸板组合键（错误 {error}）。");
    }

    // x64 INPUT union starts at offset 8, including padding for MOUSEINPUT.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input(ushort key, uint flags)
    {
        [FieldOffset(0)] public uint Type = 1;
        [FieldOffset(8)] public ushort Key = key;
        [FieldOffset(12)] public uint Flags = flags;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfoW(uint action, uint size, [In, Out] uint[] data, uint flags);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
}
