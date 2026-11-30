using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Rectangle=System.Drawing.Rectangle;

namespace DirectDesk
{
    internal sealed class FittedDisplayOverview : FrameworkElement
    {
        private readonly DisplayRegion[] regions;
        private readonly double[] aspects;
        private readonly Rect[] targets;
        private readonly int[] readingOrder;
        private readonly int physicalColumns;
        private int[] visible=new int[0];
        private DesktopLayout.Projection projection;
        private BitmapSource bitmap;
        private ViewerCursor cursor;
        internal bool HasPixels { get { return visible.Length!=0; } }

        internal FittedDisplayOverview(Rectangle[] screens)
        {
            IsHitTestVisible=false;
            regions=screens.Select(r=>new DisplayRegion()).ToArray();
            aspects=screens.Select(r=>(double)r.Width/r.Height).ToArray();
            targets=new Rect[screens.Length];
            // Group screens that share a horizontal scan line, even if their top edges are offset.
            var remaining=Enumerable.Range(0,screens.Length).ToList();
            var order=new List<int>();
            while(remaining.Count>0)
            {
                int bottom=remaining.Min(i=>screens[i].Bottom);
                var row=remaining.Where(i=>screens[i].Top<bottom).OrderBy(i=>screens[i].Left).ToArray();
                physicalColumns=Math.Max(physicalColumns,row.Length);
                order.AddRange(row); remaining.RemoveAll(i=>screens[i].Top<bottom);
            }
            readingOrder=order.ToArray();
        }

        internal void Set(BitmapSource source,ViewerCursor overlay,DesktopLayout.Projection layout)
        {
            cursor=overlay;
            if(bitmap!=source || projection!=layout)
            {
                bitmap=source; projection=layout;
                for(int i=0;i<regions.Length;i++)
                {
                    var area=layout.Areas[i];
                    regions[i].Set(source,area.Width>0 && area.Height>0 ? new Int32Rect(area.X,area.Y,area.Width,area.Height) : Int32Rect.Empty);
                }
                visible=readingOrder.Where(i=>!regions[i].Pixels.IsEmpty).ToArray();
                ArrangeScreens(RenderSize);
            }
            InvalidateVisual();
        }

        internal void Clear()
        {
            foreach(var region in regions) region.Set(null,Int32Rect.Empty);
            bitmap=null; cursor=null; projection=null; visible=new int[0]; InvalidateVisual();
        }

        protected override void OnRenderSizeChanged(SizeChangedInfo info)
        { base.OnRenderSizeChanged(info); ArrangeScreens(info.NewSize); InvalidateVisual(); }

        private void ArrangeScreens(Size viewport)
        {
            foreach(int i in visible) targets[i]=Rect.Empty;
            if(visible.Length==0 || viewport.Width<=0 || viewport.Height<=0) return;
            // Equal tile heights preserve each monitor's aspect. Try row lengths and use the
            // largest height that fits every row. The physical arrangement breaks exact ties.
            int bestColumns=1; double bestHeight=0;
            for(int columns=1;columns<=visible.Length;columns++)
            {
                double widest=0,rowAspect=0;
                for(int j=0;j<visible.Length;j++)
                {
                    rowAspect+=aspects[visible[j]];
                    if((j+1)%columns==0 || j+1==visible.Length) { widest=Math.Max(widest,rowAspect); rowAspect=0; }
                }
                int rows=(visible.Length+columns-1)/columns;
                double height=Math.Min(viewport.Width/widest,viewport.Height/rows);
                if(height>bestHeight+1e-7 || (Math.Abs(height-bestHeight)<=1e-7 && columns==physicalColumns))
                { bestHeight=height; bestColumns=columns; }
            }
            int rowCount=(visible.Length+bestColumns-1)/bestColumns;
            double y=(viewport.Height-rowCount*bestHeight)/2;
            for(int start=0;start<visible.Length;start+=bestColumns)
            {
                int end=Math.Min(start+bestColumns,visible.Length);
                double width=0;
                for(int j=start;j<end;j++) width+=aspects[visible[j]]*bestHeight;
                double x=(viewport.Width-width)/2;
                for(int j=start;j<end;j++)
                {
                    int index=visible[j]; double w=aspects[index]*bestHeight;
                    targets[index]=new Rect(x,y,w,bestHeight); x+=w;
                }
                y+=bestHeight;
            }
        }

        protected override void OnRender(DrawingContext drawing)
        {
            foreach(int index in visible) regions[index].Draw(drawing,targets[index],cursor);
        }

        internal bool TryMap(Point point,bool captured,out int index,out ushort x,out ushort y)
        {
            index=-1; x=y=0; double nearest=double.PositiveInfinity;
            foreach(int candidate in visible)
            {
                var rect=targets[candidate];
                if(rect.IsEmpty) continue;
                // Half-open edges assign a seam to exactly one screen in both directions.
                if(point.X>=rect.Left && point.X<rect.Right && point.Y>=rect.Top && point.Y<rect.Bottom)
                { index=candidate; break; }
                if(!captured) continue;
                double dx=Math.Max(0,Math.Max(rect.Left-point.X,point.X-rect.Right));
                double dy=Math.Max(0,Math.Max(rect.Top-point.Y,point.Y-rect.Bottom));
                double distance=dx*dx+dy*dy;
                if(distance<nearest) { nearest=distance; index=candidate; }
            }
            if(index<0) return false;
            var target=targets[index]; var pixels=regions[index].Pixels;
            return ViewerWindow.MapPoint(new Point(point.X-target.X,point.Y-target.Y),target.Width,target.Height,
                pixels.Width,pixels.Height,captured,out x,out y,true);
        }
    }
}
