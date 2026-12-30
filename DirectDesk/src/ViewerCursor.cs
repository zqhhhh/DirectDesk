using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DirectDesk
{
    internal sealed class ViewerCursor : FrameworkElement, IDisposable
    {
        private readonly FramePresenter frames;
        private CursorState state;
        private Dib patch;
        private WriteableBitmap image;
        private bool draw,fill;

        internal ViewerCursor(FramePresenter presenter) { frames=presenter; IsHitTestVisible=false; }
        internal static Rect ContentRect(double width,double height,int pixelsWide,int pixelsHigh,bool fill)
        {
            if(width<=0 || height<=0 || pixelsWide<=0 || pixelsHigh<=0) return Rect.Empty;
            if(fill) return new Rect(0,0,width,height);
            double scale=Math.Min(width/pixelsWide,height/pixelsHigh);
            double w=pixelsWide*scale,h=pixelsHigh*scale;
            return new Rect((width-w)/2,(height-h)/2,w,h);
        }
        internal static bool PreferLocal(CursorState cursor,int lastInput,ushort x,ushort y)
        {
            if(lastInput==0) return false;
            // The encoder and input work on physical pixels. One capture pixel of rounding is expected after scaling.
            return cursor.Applied<lastInput || (Math.Abs((int)cursor.X-x)<=1+65535/Math.Max(1,cursor.Width-1) &&
                Math.Abs((int)cursor.Y-y)<=1+65535/Math.Max(1,cursor.Height-1));
        }
        // Hover must never activate a window, capture a local drag or transfer keyboard focus.
        internal static bool CanHover(Border canvas, MouseEventArgs e)
        {
            if (!canvas.IsEnabled || !canvas.IsVisible) return false;
            if (canvas.IsMouseCaptured) return true;
            return canvas.IsMouseOver && Mouse.Captured == null && e.LeftButton == MouseButtonState.Released &&
                e.RightButton == MouseButtonState.Released && e.MiddleButton == MouseButtonState.Released &&
                e.XButton1 == MouseButtonState.Released && e.XButton2 == MouseButtonState.Released;
        }
        internal static Cursor HoverPointer(CursorState state,bool controlling,bool ownPosition)
        {
            // The remote pointer may still be on another monitor or belong to a different member.
            // Always give this viewer a usable pointer, even before the first round trip.
            if (!controlling || !ownPosition) return Cursors.Arrow;
            var stock=StockCursor.Get(state.Role);
            return stock==null ? Cursors.Arrow : stock.Pointer;
        }
        internal bool Set(CursorState current,bool show,bool stretch)
        {
            // With local prediction there is no overlay to repaint on every pointer delta.
            if(!draw && !show) return false;
            state=current; fill=stretch; draw=show; InvalidateVisual(); return true;
        }
        protected override void OnRender(DrawingContext drawing)
        {
            var desktop=frames.Bitmap;
            if(desktop!=null) DrawOverlay(drawing,ContentRect(ActualWidth,ActualHeight,desktop.PixelWidth,desktop.PixelHeight,fill));
        }

        internal void DrawOverlay(DrawingContext drawing,Rect rect,Int32Rect visiblePixels=default(Int32Rect))
        {
            var desktop=frames.Bitmap;
            if(!draw || desktop==null || rect.IsEmpty) return;
            var stock=StockCursor.Get(state.Role) ?? StockCursor.Get(1);
            if(stock==null) return;
            int fw=desktop.PixelWidth,fh=desktop.PixelHeight;
            double sx=(double)fw/state.Width,sy=(double)fh/state.Height;
            int w=Math.Max(1,Math.Min(512,(int)Math.Round(stock.Width*sx))),h=Math.Max(1,Math.Min(512,(int)Math.Round(stock.Height*sy)));
            int left=(int)Math.Round(state.X*(fw-1)/65535.0-stock.HotX*sx),top=(int)Math.Round(state.Y*(fh-1)/65535.0-stock.HotY*sy);
            int x=Math.Max(0,left),y=Math.Max(0,top),right=Math.Min(fw,left+w),bottom=Math.Min(fh,top+h);
            if(right<=x || bottom<=y) return;
            if(!visiblePixels.IsEmpty && (right<=visiblePixels.X || bottom<=visiblePixels.Y ||
                x>=visiblePixels.X+visiblePixels.Width || y>=visiblePixels.Y+visiblePixels.Height)) return;
            if(patch==null || patch.Width!=w || patch.Height!=h)
            {
                if(patch!=null) patch.Dispose();
                patch=new Dib(new System.Drawing.Size(w,h)); image=new WriteableBitmap(w,h,96,96,PixelFormats.Bgr32,null);
            }
            // Draw onto a small disposable copy of the current background. Windows also renders inverted I-beams correctly.
            int offset=((y-top)*w+x-left)*4;
            desktop.CopyPixels(new Int32Rect(x,y,right-x,bottom-y),IntPtr.Add(patch.Bits,offset),w*h*4-offset,w*4);
            if(!Native.DrawIconEx(patch.DC,0,0,stock.Handle,w,h,0,IntPtr.Zero,3)) return;
            Native.GdiFlush(); image.WritePixels(new Int32Rect(0,0,w,h),patch.Bits,w*h*4,w*4);
            drawing.PushClip(new RectangleGeometry(rect));
            drawing.DrawImage(image,new Rect(rect.X+left*rect.Width/fw,rect.Y+top*rect.Height/fh,w*rect.Width/fw,h*rect.Height/fh));
            drawing.Pop();
        }
        public void Dispose() { draw=false; if(patch!=null) { patch.Dispose(); patch=null; } }
    }
}
