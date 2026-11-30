using System;
using System.Drawing;
using System.IO;
using System.Net;
using System.Threading;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static void PointerRecoveryCheck(string directory)
        {
            var desktop=new Rectangle(-1920,-240,4480,1680);
            for(int i=0;i<desktop.Width;i++)
            {
                var point=new Point(desktop.Left+i,desktop.Top+i%desktop.Height);
                Native.Input packet;
                Require(WindowsPointer.AbsolutePacket(desktop,point,PointerAction.Wheel,-120,out packet),"valid pixel has no mouse packet");
                var mouse=packet.Data.Mouse;
                Require(mouse.Flags==0xc801 && mouse.Data==-120 && desktop.Left+((long)mouse.X*desktop.Width>>16)==point.X &&
                    desktop.Top+((long)mouse.Y*desktop.Height>>16)==point.Y,"absolute mouse flags, wheel or physical pixel changed");
            }
            Native.Input invalid;
            Require(!WindowsPointer.AbsolutePacket(desktop,new Point(desktop.Right,0),PointerAction.LeftDown,0,out invalid),"unmapped pointer target accepted");

            int restricted=1,failUp=0,attempted=0,actions=0,bareUps=0,picture=0,available=1;
            var physical=new Display("fixture",new Rectangle(0,0,2560,1440),true,()=>Volatile.Read(ref available)==1,null);
            Func<IRemoteInput> create=()=>new DesktopInput(physical,()=>true,(action,point,wheel)=>{
                Interlocked.Increment(ref attempted);
                if(Volatile.Read(ref restricted)!=0) return false;
                Interlocked.Increment(ref actions); return true;
            },batch=>{
                if(batch.Length==1 && batch[0].Data.Mouse.Flags==4)
                {
                    if(Volatile.Read(ref failUp)!=0) throw new InvalidOperationException("simulated protected mouse input");
                    Interlocked.Increment(ref bareUps);
                }
            });
            var source=new HostSource { Name="screen 5", Physical=physical, Available=()=>true,Input=create,
                Cursor=()=>new CursorState { Role=1, Width=2560, Height=1440, X=4100, Y=9200 } };
            source.Frames=source.CleanFrames=q=>new FrameEncoder(new Size(127,71),q.Jpeg,d=>Paint(d,Volatile.Read(ref picture)));
            var dir=Path.Combine(directory,"pointer-recovery");
            using(var host=new HostService(Vault.GetIdentity(dir,false),IPAddress.Loopback,0,new[]{source},true,
                new ExchangeOptions { AllowCollaboration=true },true,new TrustedDevices(dir),AllowOnce))
            using(var a=new ViewerConnection(Path.Combine(dir,"a")))
            using(var b=new ViewerConnection(Path.Combine(dir,"b")))
            {
                int ackA=0,ackB=0,notices=0;
                a.CursorChanged=s=>Volatile.Write(ref ackA,s.Applied); b.CursorChanged=s=>Volatile.Write(ref ackB,s.Applied);
                a.Notice=t=>{if(t.Contains("限制了鼠标")) Interlocked.Increment(ref notices);};
                a.Open(host.Invitation,0); b.Open(host.Invitation,0);
                using(var rx=new Receiver(a)) using(var other=new Receiver(b))
                {
                    Until(()=>a.SeparateCursor && b.SeparateCursor && rx.Width==127 && other.Width==127,"pointer fixture negotiation");
                    Action<ViewerConnection,PointerAction> send=(peer,action)=>{
                        int id=peer.SendPointer(action,12500,34000,action==PointerAction.Wheel ? 120 : 0);
                        Until(()=>rx.Error!=null || other.Error!=null || (peer==a ? Volatile.Read(ref ackA) : Volatile.Read(ref ackB))==id,
                            "a live pointer packet was not acknowledged");
                        Require(rx.Error==null && other.Error==null,"a mouse rejection closed the video connection");
                    };
                    send(a,PointerAction.Move); send(a,PointerAction.LeftDown); send(a,PointerAction.Wheel);
                    Require(notices==1 && actions==0 && attempted==3,"refused mouse movement or presses were sent or flooded notices");
                    long first=Interlocked.Read(ref a.Frames); Volatile.Write(ref picture,1);
                    Until(()=>Interlocked.Read(ref a.Frames)>first,"video stopped after the first restricted move");
                    Volatile.Write(ref restricted,0);
                    send(b,PointerAction.LeftDown); send(b,PointerAction.LeftUp);
                    send(a,PointerAction.LeftUp);
                    Require(actions==2 && bareUps==0,"a failed press blocked a colleague or produced an orphaned release");
                    send(a,PointerAction.Move); send(a,PointerAction.LeftDown); send(a,PointerAction.Move);
                    Volatile.Write(ref restricted,1); Volatile.Write(ref failUp,1);
                    send(a,PointerAction.LeftUp);
                    Volatile.Write(ref restricted,0); send(b,PointerAction.LeftDown); send(b,PointerAction.LeftUp);
                    Require(actions==5,"a second member acquired a drag before Windows released the button");
                    Volatile.Write(ref failUp,0);
                    Until(()=>Volatile.Read(ref bareUps)==1,"pending button release was not retried without replaying the click");
                    send(b,PointerAction.LeftDown); send(b,PointerAction.LeftUp); send(a,PointerAction.Wheel);
                    Require(actions==8 && bareUps==1 && host.OnlineMembers().Length==2,"mouse, wheel or member state did not recover");
                    Volatile.Write(ref available,0); a.SendPointer(PointerAction.Move,1,1,0);
                    Require(rx.Thread.Join(5000) && rx.Error!=null,"a revoked display still accepted input");
                }
            }
        }
    }
}
