using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace DirectDesk
{
    // Desktop-wide hooks are only installed while this exact foreground canvas owns input.
    // Only designated shell and task-switching gestures are relayed here. Ordinary text remains in WPF.
    internal sealed class ViewerSystemKeys : IDisposable
    {
        private const int LlKeyboard = 13, KeyDown = 0x100, SysKeyDown = 0x104;
        private const byte Tab = 0x09, D = 0x44, E = 0x45, LWin = 0x5B, RWin = 0x5C, LAlt = 0xA4, RAlt = 0xA5;
        private static readonly UIntPtr MaskTag = new UIntPtr(0x44444b4du);
        private readonly Func<bool> eligible;
        private readonly Action<byte,bool,bool> send;
        private readonly HookProc callback;
        private IntPtr hook, owner;
        private int alts, wins, usedAlts, usedWins;
        private enum Chord { Alt, Windows, TaskManager }
        private readonly Dictionary<byte,Chord> captured = new Dictionary<byte,Chord>();
        internal ViewerSystemKeys(Func<bool> ownsForegroundCanvas, Action<byte,bool,bool> relay)
        { eligible = ownsForegroundCanvas; send = relay; callback = Process; }
        internal bool Installed { get { return hook != IntPtr.Zero; } }
        internal bool Enable(IntPtr window)
        {
            if (Installed && owner == window) return true;
            if (Installed) Disable();
            if (window == IntPtr.Zero || GetForegroundWindow() != window || !eligible()) return false;
            owner = window; hook = SetWindowsHookExW(LlKeyboard, callback, GetModuleHandleW(null), 0);
            return Installed;
        }
        internal void Disable()
        {
            var previous = hook; hook = owner = IntPtr.Zero;
            alts = wins = usedAlts = usedWins = 0; captured.Clear();
            if (previous != IntPtr.Zero) UnhookWindowsHookEx(previous);
        }
        public void Dispose() { Disable(); }
        private delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);
        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookExW(int kind, HookProc proc, IntPtr module, uint thread);
        [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr value);
        [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr value, int code, IntPtr message, IntPtr data);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string name);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
        private static bool IsDown(byte vk) { return GetAsyncKeyState(vk) < 0; }
        private IntPtr Process(int code, IntPtr message, IntPtr data)
        {
            try
            {
                if (code == 0 && Installed && GetForegroundWindow() == owner && eligible())
                {
                    int key = Marshal.ReadInt32(data);
                    if (key == Tab || key == D || key == E || key == 0x52 || key == 0x73 || key == 0x1B ||
                        (key >= 0x25 && key <= 0x28) || key == LAlt || key == RAlt || key == LWin || key == RWin)
                    {
                        var keyData = (HookKey)Marshal.PtrToStructure(data, typeof(HookKey));
                        int m = message.ToInt32();
                        if (keyData.Extra != MaskTag && (keyData.Flags & 2) == 0 &&
                            Handle((byte)key, m == KeyDown || m == SysKeyDown)) return new IntPtr(1);
                    }
                }
            }
            catch (Exception) { /* Windows must keep the local keyboard usable if the session ends. */ }
            return CallNextHookEx(IntPtr.Zero,code,message,data);
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct HookKey { internal uint Vk, Scan, Flags, Time; internal UIntPtr Extra; }
        private bool Handle(byte key, bool down)
        {
            if (key == LAlt || key == RAlt || key == LWin || key == RWin)
            {
                bool alt = key == LAlt || key == RAlt;
                int side = key == LAlt || key == LWin ? 1 : 2;
                if (down)
                {
                    if (alt) alts |= side;
                    else wins |= side; // Let Windows see Win first so Win+L and other system chords work normally.
                    return false;
                }
                bool used = ((alt ? usedAlts : usedWins) & side) != 0;
                if (alt) { alts &= ~side; usedAlts &= ~side; if (used) send(key, false, false); }
                else { wins &= ~side; usedWins &= ~side; if (used) send(key, false, false); }
                // Windows saw the modifier down. Release it along with a neutral menu-mask key so a
                // completed remote chord cannot also open the local Start menu or activate its menu bar.
                return used && MaskModifierRelease(key);
            }
            if (!down)
            {
                if (!captured.Remove(key)) return false;
                send(key, false, false); return true;
            }
            Chord chord;
            bool repeat = captured.TryGetValue(key, out chord);
            if (!repeat)
            {
                bool ctrl = IsDown(0x11), shift = IsDown(0x10);
                if (alts != 0 && wins == 0 && !ctrl && (key == Tab || (key == 0x73 && !shift))) chord = Chord.Alt;
                else if (wins != 0 && alts == 0 && !ctrl && !shift && (key == D || key == E || key == 0x52 ||
                    key == Tab || (key >= 0x25 && key <= 0x28))) chord = Chord.Windows;
                else if (key == 0x1B && ctrl && shift && alts == 0 && wins == 0) chord = Chord.TaskManager;
                else return false;
                captured.Add(key, chord);
            }
            if (chord == Chord.Alt)
            {
                usedAlts |= alts;
                if ((alts & 1) != 0) send(LAlt, true, false);
                if ((alts & 2) != 0) send(RAlt, true, false);
            }
            if (chord == Chord.Windows)
            {
                usedWins |= wins;
                if ((wins & 1) != 0) send(LWin, true, false);
                if ((wins & 2) != 0) send(RWin, true, false);
            }
            if (chord == Chord.TaskManager)
            {
                if (IsDown(0xA2)) send(0xA2, true, false);
                if (IsDown(0xA3)) send(0xA3, true, false);
            }
            // The physical chord can reach the hook before WPF dequeues the preceding Shift.
            if (chord != Chord.Windows)
            {
                if (IsDown(0xA0)) send(0xA0, true, false);
                if (IsDown(0xA1)) send(0xA1, true, false);
            }
            if (!repeat || (key == Tab && chord == Chord.Alt)) send(key, true, repeat);
            return true;
        }
        private static bool MaskModifierRelease(byte vk)
        {
            var input = new Native.Input[3];
            // VK_E8 is unassigned. Its only purpose is to mark the modifier as part of a chord.
            for (int i = 0; i < input.Length; i++)
            {
                byte key = i == 2 ? vk : (byte)0xE8;
                uint flags = (i == 0 ? 0u : 2u) | (ViewerKeyboard.Extended(key) ? 1u : 0u);
                input[i] = new Native.Input { Type = 1, Data = new Native.InputData {
                    Key = new Native.KeyData { Key = key, Flags = flags, Extra = MaskTag } } };
            }
            return Native.SendInput(3, input, Marshal.SizeOf(typeof(Native.Input))) == 3;
        }
    }
}
