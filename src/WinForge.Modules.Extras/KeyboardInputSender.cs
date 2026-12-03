using System.Runtime.InteropServices;
using WinForge.Core;

namespace WinForge.Modules.Extras;

/// <summary>Own Win32 keyboard input interop shared by keyboard features.</summary>
internal static class KeyboardInputSender
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct INPUT
    {
        public uint Type;
        public InputUnion Union;
    }

    // The native union reserves MOUSEINPUT (32 bytes on x64), even for keyboard events.
    [StructLayout(LayoutKind.Explicit, Size = 32)]
    internal struct InputUnion
    {
        [FieldOffset(0)] public KEYBDINPUT Keyboard;
        [FieldOffset(0)] public MOUSEINPUT Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MOUSEINPUT
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KEYBDINPUT
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    internal static uint SendInput(uint count, INPUT[] inputs, int size)
    {
        for (var index = 0; index < count; index++)
        {
            ref var input = ref inputs[index];
            if (input.Type == 1 && HotkeyService.IsVolumeKey(input.Union.Keyboard.VirtualKey))
                input.Union.Keyboard.ExtraInfo = (IntPtr)HotkeyService.GeneratedVolumeKeyMarker;
        }
        return SendNativeInput(count, inputs, size);
    }

    [DllImport("user32.dll", EntryPoint = "SendInput", SetLastError = true)]
    private static extern uint SendNativeInput(uint count, INPUT[] inputs, int size);
}
