using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static Border[] TransferCards()
        {
            return Application.Current.Windows.OfType<TransferPopup>().Where(w=>w.IsVisible)
                .SelectMany(w=>((StackPanel)((ScrollViewer)w.Content).Content).Children.OfType<Border>()).ToArray();
        }
        private static string CardText(Border card,string part) { return ((TextBlock)card.FindName(part)).Text; }
        private static void ClickCard(Border card,string part)
        {
            var button=(Button)card.FindName(part);
            Require(button.IsEnabled && button.IsVisible,"popup control unavailable "+part);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        private static void CaptureTransfer(Border card,string output,string name)
        {
            DisplayFocusWindow.RequirePrivateStation();
            card.UpdateLayout();
            double w=card.ActualWidth,h=card.ActualHeight;
            Require(w>=275 && h>30,"progress card was clipped");
            var offset=VisualTreeHelper.GetOffset(card);
            var drawing=new DrawingVisual();
            using(var g=drawing.RenderOpen())
            {
                g.DrawRectangle(Ui.Brush("CanvasBrush"),null,new Rect(0,0,w+36,h+36));
                g.DrawRectangle(new VisualBrush(card) { ViewboxUnits=BrushMappingMode.Absolute, Viewbox=new Rect(offset.X,offset.Y,w,h) },null,new Rect(18,18,w,h));
            }
            var bitmap=new RenderTargetBitmap((int)Math.Ceiling((w+36)*2),(int)Math.Ceiling((h+36)*2),192,192,PixelFormats.Pbgra32);
            bitmap.Render(drawing);
            var encoder=new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using(var file=File.Create(Path.Combine(output,name+".png"))) encoder.Save(file);
        }
        private static void ImportProgressCheck(string root)
        {
            var home=Directory.CreateDirectory(Path.Combine(root,"import-home")).FullName;
            string folder=Path.Combine(home,"收发文件");
            string file=Path.Combine(root,"本机设计素材.psd"),empty=Path.Combine(root,"空白.txt");
            File.WriteAllBytes(file,Random(4*1024*1024+11)); File.WriteAllText(empty,"");
            using(var stop=new System.Threading.CancellationTokenSource())
            {
                bool partial=false;
                try
                {
                    LocalFileImport.Copy(new[]{file,empty},folder,stop.Token,p=>{
                        if(p.BatchBytes>0) { partial=true; stop.Cancel(); }
                    });
                    throw new Exception("local copy ignored cancellation");
                }
                catch(OperationCanceledException) { }
                Require(partial && Directory.GetFiles(folder).Length==0,"local copy published incomplete files or did not report bytes");
            }
            int count=LocalFileImport.Copy(new[]{file,empty},folder,System.Threading.CancellationToken.None,p=>{
                Require(p.BatchSize==new FileInfo(file).Length && p.Percent>=0 && p.Percent<=100,"local aggregate copy counters");
            });
            string one=Path.Combine(folder,Path.GetFileName(file));
            Require(count==2 && File.ReadAllBytes(file).SequenceEqual(File.ReadAllBytes(one)) &&
                new FileInfo(Path.Combine(folder,Path.GetFileName(empty))).Length==0,"local copy files corrupt");
            var controller=new MainController(home);
            var window=controller.Window;
            var context=System.Threading.SynchronizationContext.Current;
            try
            {
                ShowForCheck(window);
                System.Threading.SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
                controller.ImportLocalFiles(new[]{file,one});
                PumpUntil(()=>((Button)window.FindName("ImportFile")).IsEnabled,"local file import stalled");
                Require(TransferCards().Length==1 && CardText(TransferCards()[0],"Heading")=="添加完成" &&
                    CardText(TransferCards()[0],"Percent")=="100%" && CardText(TransferCards()[0],"Index")=="1 / 1" &&
                    File.Exists(Path.Combine(folder,"本机设计素材 (1).psd")),"local file copy progress or collision handling");
            }
            finally { window.Close(); System.Threading.SynchronizationContext.SetSynchronizationContext(context); }
            Require(TransferCards().Length==0,"local import UI leaked after closing");
        }
        private static void TransferNoticeCheck(string output)
        {
            DisplayFocusWindow.RequirePrivateStation();
            Require(TransferCards().Length==0,"file progress leaked before a transfer");
            var input=new TextBox();
            var window=new Window {Content=input,Width=245,Height=100,Left=10,Top=10,ShowInTaskbar=false,WindowStartupLocation=WindowStartupLocation.Manual};
            int firstCancel=0,secondCancel=0;
            var first=new TransferNotice(window,TransferKind.Clipboard,()=>firstCancel++);
            var second=new TransferNotice(window,TransferKind.Upload,()=>secondCancel++);
            try
            {
                window.Show(); DisplayFocusWindow.Focus(window,input);
                const long mb=1024L*1024;
                first.Update(new FileTransferProgress("春季发布会 · 主视觉设计稿.psd",2,3,448*mb,1024*mb,1280*mb,2048*mb,32*mb));
                PumpUntil(()=>TransferCards().Length==1 && TransferCards()[0].ActualHeight>100,"progress did not appear");
                var card=TransferCards().Single();
                var tray=(TransferPopup)Window.GetWindow(card);
                var bar=(ProgressBar)card.FindName("Total");
                Require(!tray.ShowActivated && !tray.ShowInTaskbar && tray.Topmost && input.IsKeyboardFocused,"progress stole focus or hidden");
                Require(CardText(card,"Percent")=="62%" && bar.Value==62.5 && CardText(card,"Amount").Contains("GiB") &&
                    CardText(card,"Index")=="2 / 3" && CardText(card,"Speed").Contains("32 MiB") && CardText(card,"Status").Contains("24 秒"),
                    "progress math, speed or ETA");
                var fill=(FrameworkElement)bar.Template.FindName("PART_Indicator",bar);
                Require(fill.ActualWidth>0 && Math.Abs(fill.ActualWidth/bar.ActualWidth-0.625)<0.02,"progress fill is not proportional");
                CaptureTransfer(card,output,"file-progress");
                ClickCard(card,"Fold");
                PumpUntil(()=>card.ActualHeight<100,"collapse failed");
                Require(bar.IsVisible && firstCancel==0 && !((Button)card.FindName("Cancel")).IsVisible &&
                    ((Border)card.FindName("Badge")).ActualHeight==32 && ((TextBlock)card.FindName("Heading")).ActualHeight>=17,
                    "collapse canceled a transfer or squashed the header");
                first.Update(new FileTransferProgress("下一条.mp4",3,3,10,11,2000*mb,2048*mb,12*mb));
                Require(CardText(card,"Percent")=="97%","collapsed popup stopped updating");
                CaptureTransfer(card,output,"file-progress-compact");
                ClickCard(card,"Fold"); PumpUntil(()=>card.ActualHeight>100,"expand failed");
                second.Update(new FileTransferProgress(new string('长',170)+".mov",1,1,0,0,0,0,0));
                PumpUntil(()=>TransferCards().Length==2 && TransferCards()[0].ActualHeight>100,"concurrent jobs overlapped");
                var other=TransferCards().First(b=>b!=card);
                Require(CardText(other,"Percent")=="0%" && CardText(other,"Heading").Contains("上传") &&
                    ((TextBlock)other.FindName("FileName")).ActualWidth<card.ActualWidth,"zero-byte or long filename bad layout");
                ClickCard(other,"Cancel");
                Require(firstCancel==0 && secondCancel==1 && !((Button)other.FindName("Cancel")).IsEnabled,"wrong transfer canceled");
                second.Stopped(true,"已取消本次传输。");
                ClickCard(other,"Fold");
                Require(TransferCards().Single()==card,"closing one job hid another job");
                var last=new FileTransferProgress("剪辑预览.mp4",3,3,192*mb,192*mb,2048*mb,2048*mb,32*mb);
                first.Update(last);
                Require(bar.Value==99 && CardText(card,"Status").Contains("校验"),"unverified copy showed success");
                first.Stopped(false,"测试中断，请重新复制文件。");
                Require(CardText(card,"Heading")=="传输未完成" && bar.Value<100,"failure advertised success");
                CaptureTransfer(card,output,"file-progress-failed");
                first.Update(last,true);
                Require(bar.Value==100 && CardText(card,"Status").Contains("Windows") &&
                    ((Button)card.FindName("Cancel")).Visibility==Visibility.Collapsed,"file verification did not complete");
                CaptureTransfer(card,output,"file-progress-ready");
                PumpUntil(()=>!TransferCards().Any(),"progress did not dismiss on completion");
                Require(input.IsKeyboardFocused,"progress changed foreground keyboard ownership");
                Console.WriteLine("PASS  file progress, ETA, nonactivating compact view, concurrent jobs, cancellation, verification and auto-dismiss");
            }
            finally { first.Dismiss(); second.Dismiss(); window.Close(); }
        }
    }
}
