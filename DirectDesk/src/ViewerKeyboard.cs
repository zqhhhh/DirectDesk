using System;
using System.Collections.Generic;
using System.Windows.Input;

namespace DirectDesk
{
    // This state belongs to one viewer. A key-up only goes to the peer that received its key-down.
    internal sealed class ViewerKeyboard
    {
        private readonly Action<byte,bool,bool> transmit;
        private readonly Action<bool> copy;
        private readonly HashSet<int> held = new HashSet<int>();
        internal bool RemoteShortcuts = true;

        internal ViewerKeyboard(Action<byte,bool,bool> send, Action<bool> copyIntent)
        { transmit = send; copy = copyIntent; }
        internal static bool Extended(byte vk)
        {
            return (vk >= 0x21 && vk <= 0x28) || vk == 0x2D || vk == 0x2E || (vk >= 0x5B && vk <= 0x5D) ||
                vk == 0x6F || vk == 0xA3 || vk == 0xA5;
        }
        private static ModifierKeys Modifier(byte vk)
        {
            switch (vk)
            {
                case 0x10: case 0xA0: case 0xA1: return ModifierKeys.Shift;
                case 0x11: case 0xA2: case 0xA3: return ModifierKeys.Control;
                case 0x12: case 0xA4: case 0xA5: return ModifierKeys.Alt;
                case 0x5B: case 0x5C: return ModifierKeys.Windows;
                default: return ModifierKeys.None;
            }
        }
        private ModifierKeys HeldModifiers()
        {
            var value = ModifierKeys.None;
            foreach (int key in held) value |= Modifier((byte)key);
            return value;
        }
        private bool Send(byte key, bool down, bool extended, bool repeat)
        {
            int id = key | (extended ? 256 : 0);
            if (!down)
            {
                if (!held.Remove(id)) return false;
            }
            else if (!held.Add(id) && (!repeat || Modifier(key) != ModifierKeys.None)) return true;
            transmit(key, down, extended);
            return true;
        }
        internal bool Physical(byte vk, bool down, bool extended, ModifierKeys modifiers, bool repeat)
        {
            if (!down) return Send(vk, false, extended, false);
            var own = Modifier(vk);
            const ModifierKeys local = ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows;
            // A Windows chord goes through the narrow foreground system-key handler, or stays in Windows.
            if (own == ModifierKeys.Windows || (modifiers & ModifierKeys.Windows) != 0) return false;
            if (vk == 0x2E && (modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == (ModifierKeys.Control | ModifierKeys.Alt)) return false;
            if (!RemoteShortcuts && ((own & local) != 0 || (modifiers & local) != 0 ||
                ((modifiers & ModifierKeys.Shift) != 0 && (vk == 0x2D || vk == 0x2E)))) return false;
            if (repeat && !held.Contains(vk | (extended ? 256 : 0))) return false;
            // A modifier held before the canvas took focus belongs to the original local control.
            if ((modifiers & ~own & ~HeldModifiers()) != 0) return false;
            if (!repeat && (modifiers & (ModifierKeys.Alt | ModifierKeys.Windows)) == 0 &&
                RemoteTextCopy.CopyKey(vk, (modifiers & ModifierKeys.Control) != 0)) copy(vk == 0x43 || vk == 0x2D);
            return Send(vk, true, extended, repeat);
        }
        internal void SystemKey(byte vk, bool down, bool repeat)
        { Send(vk, down, Extended(vk), repeat); }
        internal void Explicit(byte[] keys)
        {
            for (int i = 0; i < keys.Length; i++)
            {
                if (i == 1 && keys[0] == 0xA2 && (keys[i] == 0x43 || keys[i] == 0x58)) copy(keys[i] == 0x43);
                Send(keys[i], true, Extended(keys[i]), false);
            }
            for (int i = keys.Length - 1; i >= 0; i--) Send(keys[i], false, Extended(keys[i]), false);
        }
        internal void Reset() { held.Clear(); }
    }
}
