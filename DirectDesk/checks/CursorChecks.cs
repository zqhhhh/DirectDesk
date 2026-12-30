using System;
using System.Drawing;
using System.IO;
using System.Net;
using System.Threading;
using System.Windows;
using System.Windows.Media.Imaging;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private sealed class PointerFixture : IRemoteInput
        {
            private readonly object gate=new object();
            private CursorState state=new CursorState { Role=1,Width=320,Height=160,X=8000,Y=28000 };
            internal int Edges;
            internal CursorState Sample() { lock(gate) return state; }
            internal void Shape(byte role) { lock(gate) state.Role=role; }
            public bool Pointer(PointerAction action,ushort x,ushort y,int wheel)
            { lock(gate) { state.X=x; state.Y=y; if(action!=PointerAction.Move) Edges++; return true; } }
            public void Key(byte key,bool down,bool extended) {}
            public void Text(string t) {}
            public void Release() {}
        }
        private static void DrawCursorFixture(Dib dib,int x,bool cursor,int windowX)
        {
            using(var bmp=dib.View(new Rectangle(0,0,dib.Width,dib.Height)))
            using(var graphics=Graphics.FromImage(bmp))
            {
                graphics.Clear(Color.FromArgb(22,38,46));
                graphics.FillRectangle(Brushes.SlateGray,windowX,65,60,28);
                if(cursor) graphics.FillRectangle(Brushes.White,x,30,5,12);
            }
        }
        private static void CursorFramesCheck()
        {
            int x=2,windowX=5,updates=0,cleanUpdates=0; long originalBytes=0;
            var dims=new System.Drawing.Size(320,160);
            using(var baked=new FrameEncoder(dims,78,d=>DrawCursorFixture(d,x,true,windowX)))
            using(var clean=new FrameEncoder(dims,78,d=>DrawCursorFixture(d,x,false,windowX)))
            {
                var cleanScreen=new FramePresenter(); cleanScreen.Apply(clean.Next(1,true),true);
                var oldScreen=new FramePresenter(); oldScreen.Apply(baked.Next(1,true),true);
                for(int i=0;i<120;i++)
                {
                    int last=x; x=20+(i*17)%272;
                    var previous=baked.Next(i+2,true); var current=clean.Next(2,true);
                    if(previous!=null) { updates++; originalBytes+=previous.Length; oldScreen.Apply(previous,true); }
                    if(current!=null) cleanUpdates++;
                    Require(Pixel(oldScreen,last+2,34)[0]<90 && Pixel(oldScreen,x+2,34)[0]>200 &&
                        Pixel(cleanScreen,x+2,34)[0]<90,"cursor trail in composed image");
                }
                Require(updates==120 && cleanUpdates==0,"idle desktop resent cursor damage");
                Console.WriteLine("MEASURE  120 synthetic pointer moves on a static desktop: {0} baked video updates ({1} payload bytes), {2} clean video updates; cursor metadata 17 bytes/update",updates,originalBytes,cleanUpdates);
                for(int i=0;i<24;i++)
                {
                    int prior=windowX; windowX+=7;
                    cleanScreen.Apply(clean.Next(2+i,true),true);
                    Require(Pixel(cleanScreen,prior+2,76)[0]<85 && Pixel(cleanScreen,windowX+55,76)[0]>100,"dragged window left old pixels");
                }
                foreach(byte role in new byte[]{CursorState.Hidden,CursorState.InFrame,1,2,12})
                {
                    var sample=new CursorState { Role=role };
                    Require(ViewerCursor.HoverPointer(sample,true,false)==System.Windows.Input.Cursors.Arrow &&
                        ViewerCursor.HoverPointer(sample,false,false)==System.Windows.Input.Cursors.Arrow,
                        "hover over another member or initial frame lost the local pointer");
                    Require(ViewerCursor.HoverPointer(sample,true,true)!=System.Windows.Input.Cursors.None,"hidden pointer after hover");
                }
                Require(ViewerCursor.HoverPointer(new CursorState { Role=2 },true,true)==System.Windows.Input.Cursors.IBeam,"text cursor missing");
                Require(StockCursor.Get(1)!=null && StockCursor.Role(StockCursor.Get(1).Handle)==1,"Windows stock cursor detection");
                using(var overlay=new ViewerCursor(cleanScreen))
                {
                    foreach(byte shape in new byte[] {1,2,7})
                    {
                        var state=new CursorState { Role=shape,X=65535,Y=65535,Width=320,Height=160,Applied=1 };
                        overlay.Set(state,true,false);
                        overlay.Measure(new System.Windows.Size(320,200)); overlay.Arrange(new Rect(0,0,320,200));
                        var render=new RenderTargetBitmap(320,200,96,96,System.Windows.Media.PixelFormats.Pbgra32); render.Render(overlay);
                        var bg=Pixel(cleanScreen,319,159); Require(bg[0]<90,"overlay altered capture pixels");
                        Require(ViewerCursor.PreferLocal(state,2,5,5) && !ViewerCursor.PreferLocal(state,1,5,5),"stale acknowledgment or peer move");
                    }
                }
            }
        }
        private static void CursorSessionCheck(string root)
        {
            string dir=Path.Combine(root,"cursor-session"); var input=new PointerFixture(); int clean=0,baked=0;
            var source=new HostSource { Name="Pointer fixture",Available=()=>true,Input=()=>input,Cursor=input.Sample };
            source.CleanFrames=q=>{ Interlocked.Increment(ref clean); return new FrameEncoder(new System.Drawing.Size(320,160),q.Jpeg,d=>DrawCursorFixture(d,0,false,4)); };
            source.Frames=q=>{ Interlocked.Increment(ref baked); return new FrameEncoder(new System.Drawing.Size(320,160),q.Jpeg,
                d=>DrawCursorFixture(d,(int)(input.Sample().X*312L/65535),true,4)); };
            using(var host=new HostService(Vault.GetIdentity(dir,false),IPAddress.Loopback,0,new[] {source},true,new ExchangeOptions(),true,new TrustedDevices(dir),
                r=>r.Reply(AccessDecision.AllowOnce)))
            {
                using(var viewer=new ViewerConnection(Path.Combine(dir,"viewer")))
                {
                    int x=-1,role=-1,ack=-1;
                    viewer.CursorChanged=s=>{ Volatile.Write(ref x,s.X); Volatile.Write(ref role,s.Role); Volatile.Write(ref ack,s.Applied); };
                    viewer.Open(host.Invitation,0);
                    using(var rx=new Receiver(viewer))
                    {
                        Until(()=>viewer.SeparateCursor && rx.Width==320 && Volatile.Read(ref role)==1,"negotiated clean cursor");
                        long baseline=Interlocked.Read(ref viewer.Frames); int last=0;
                        viewer.SendPointer(PointerAction.LeftDown,1000,1200,0);
                        for(int i=0;i<120;i++) last=viewer.SendPointer(PointerAction.Move,(ushort)(2000+i*90),1200,0);
                        last=viewer.SendPointer(PointerAction.LeftUp,13000,1200,0);
                        Until(()=>Volatile.Read(ref ack)==last && Volatile.Read(ref x)==13000,"latest move was not acknowledged");
                        Require(input.Edges==2 && Interlocked.Read(ref viewer.Frames)==baseline,"movement recreated video or coalesced button edges");
                        input.Pointer(PointerAction.Move,47000,30000,0); input.Shape(2);
                        Until(()=>Volatile.Read(ref x)==47000 && Volatile.Read(ref role)==2,"peer cursor and I-beam");
                        input.Shape(CursorState.Hidden); Until(()=>Volatile.Read(ref role)==0,"hidden cursor");
                        input.Shape(CursorState.InFrame); Until(()=>!viewer.SeparateCursor && Interlocked.Read(ref viewer.Frames)>baseline,"custom cursor fallback full frame");
                        input.Shape(1); Until(()=>viewer.SeparateCursor && Volatile.Read(ref role)==1 && Volatile.Read(ref clean)>=2,"clean baseline after fallback");
                    }
                }
                Until(()=>host.Peer==null,"cursor session remained open"); int before=clean,prior=baked;
                using(var older=new ViewerConnection(dir))
                {
                    older.Open(host.Invitation,0);
                    using(var rx=new Receiver(older)) {
                        Until(()=>rx.Width==320,"legacy baked image"); Require(clean==before && baked>prior && !older.SeparateCursor,"older viewer negotiated unsupported pointer");
                    }
                }
            }
        }
    }
}
