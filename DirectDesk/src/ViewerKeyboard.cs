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
        private readonly Action<ModifierKeys> paste;
        private readonly HashSet<int> intercepted = new HashSet<int>();
        private readonly HashSet<int> held = new HashSet<int>();
        internal bool RemoteShortcuts = true;

        internal ViewerKeyboard(Action<byte,bool,bool> send, Action<bool> copyIntent, Action<ModifierKeys> pasteIntent=null)
        { transmit = send; copy = copyIntent; paste = pasteIntent; }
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
            int id=vk | (extended ? 256 : 0);
            if(intercepted.Contains(id))
            {
                if(!down) intercepted.Remove(id);
                return true;
            }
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
            if(!repeat && paste!=null && !held.Contains(id) &&
                ((vk==0x56 && (modifiers==ModifierKeys.Control || modifiers==(ModifierKeys.Control|ModifierKeys.Shift))) ||
                 (vk==0x2D && modifiers==ModifierKeys.Shift)))
            {
                // Consume the entire gesture. Never let an unverified V or a synthetic
                // repeat accidentally paste what was already on the other computer.
                intercepted.Add(id); paste(modifiers); return true;
            }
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
        // The local Ctrl/Shift may already have been released while Windows was busy.
        // Only synthesize missing modifiers, preserving any keys the user still holds.
        internal bool Paste(ModifierKeys chord,Action send=null)
        {
            var active=HeldModifiers();
            if((active & ~chord)!=0) return false;
            bool ctrl=(chord & ~active & ModifierKeys.Control)!=0;
            bool shift=(chord & ~active & ModifierKeys.Shift)!=0;
            byte key=(byte)(chord==ModifierKeys.Shift ? 0x2D : 0x56);
            if(ctrl) transmit(0xA2,true,false);
            if(shift) transmit(0xA0,true,false);
            if(send!=null) send();
            else { transmit(key,true,Extended(key)); transmit(key,false,Extended(key)); }
            if(shift) transmit(0xA0,false,false);
            if(ctrl) transmit(0xA2,false,false);
            return true;
        }
        internal bool PlainText(Action send)
        {
            if((HeldModifiers() & ~(ModifierKeys.Control|ModifierKeys.Shift))!=0) return false;
            foreach(int id in held) if(Modifier((byte)id)==ModifierKeys.None) return false;
            foreach(int id in held) transmit((byte)id,false,id>255);
            send();
            foreach(int id in held) transmit((byte)id,true,id>255);
            return true;
        }
        internal void Reset() { held.Clear(); intercepted.Clear(); }
    }
}
