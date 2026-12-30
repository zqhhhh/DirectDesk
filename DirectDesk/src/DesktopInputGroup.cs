using System;
using System.Collections.Generic;
using System.Linq;

namespace DirectDesk
{
    // Windows has one modifier state and one pointer per desktop. Keep one member's
    // chord or drag together, including the matching releases when they disconnect.
    internal sealed class DesktopInputGroup
    {
        internal enum Result { Applied, Busy, Restricted }
        private readonly Dictionary<int,Member> held=new Dictionary<int,Member>();
        private static bool IsGesture(int id)
        {
            if(id>=512) return true; // Mouse button
            int vk=id & 255;
            return (vk>=0x10 && vk<=0x12) || (vk>=0xa0 && vk<=0xa5) || vk==0x5b || vk==0x5c;
        }

        internal sealed class Member
        {
            private readonly DesktopInputGroup group;
            private readonly HashSet<int> ignored=new HashSet<int>();
            private readonly Dictionary<int,Func<bool>> pendingUps=new Dictionary<int,Func<bool>>();
            internal Member(DesktopInputGroup shared) { group=shared; }

            private bool RetryUps()
            {
                if (pendingUps.Count==0) return true;
                foreach(var pair in pendingUps.ToArray())
                {
                    if (!pair.Value()) continue;
                    pendingUps.Remove(pair.Key); group.held.Remove(pair.Key);
                }
                return pendingUps.Count==0;
            }
            internal void RetryPointerReleases() { lock(group.held) RetryUps(); }
            private Result Press(int id,bool down,Func<bool> send)
            {
                lock(group.held)
                {
                    Member owner;
                    bool mine=group.held.TryGetValue(id,out owner) && owner==this;
                    if(!down)
                    {
                        ignored.Remove(id);
                        if(mine)
                        {
                            if(!send()) { pendingUps[id]=send; return Result.Restricted; }
                            pendingUps.Remove(id); group.held.Remove(id);
                        }
                        return Result.Applied;
                    }
                    if(!RetryUps()) return Result.Restricted;
                    if(!mine && (ignored.Count!=0 || group.held.Any(p=>p.Value!=this && (p.Key==id || IsGesture(id) || IsGesture(p.Key)))))
                    {
                        // Do not replay the rest of a rejected chord as plain input after the other member releases.
                        ignored.Add(id); return Result.Busy;
                    }
                    if(!send()) return Result.Restricted;
                    group.held[id]=this; return Result.Applied;
                }
            }
            internal bool TryKey(byte vk,bool down,bool extended,Func<bool> send)
            { return Press(vk | (extended ? 256 : 0),down,send)==Result.Applied; }
            internal bool Key(byte vk,bool down,bool extended,Action send)
            { return TryKey(vk,down,extended,()=>{send(); return true;}); }

            internal Result Pointer(PointerAction action,Func<bool> send)
            {
                if(action!=PointerAction.Move && action!=PointerAction.Wheel)
                {
                    int button=(int)action; bool down=(button & 1)==1;
                    return Press(512+(down ? button : button-1),down,send);
                }
                lock(group.held)
                {
                    if(!RetryUps()) return Result.Restricted;
                    if(ignored.Count!=0 || group.held.Any(p=>p.Value!=this && IsGesture(p.Key))) return Result.Busy;
                    return send() ? Result.Applied : Result.Restricted;
                }
            }
            internal bool Text(Action send)
            {
                lock(group.held)
                {
                    if(!RetryUps() || ignored.Count!=0 || group.held.Any(p=>p.Value!=this)) return false;
                    send(); return true;
                }
            }
            internal void Release(Action release)
            {
                lock(group.held)
                {
                    try { release(); }
                    finally
                    {
                        foreach(var key in group.held.Where(p=>p.Value==this).Select(p=>p.Key).ToArray()) group.held.Remove(key);
                        ignored.Clear(); pendingUps.Clear();
                    }
                }
            }
        }
    }
}
