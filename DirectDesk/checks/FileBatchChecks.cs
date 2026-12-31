using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static void FileBatchCheck(string directory)
        {
            string root = Path.Combine(directory,"batch"), shared = Path.Combine(root,"exchange"), downloads = Path.Combine(root,"downloads");
            string left = Path.Combine(root,"first"), right = Path.Combine(root,"second");
            foreach (string folder in new[] { shared,downloads,left,right }) Directory.CreateDirectory(folder);
            var settings = new ExchangeOptions { Directory = shared };
            using (var host = new HostService(Vault.GetIdentity(root,false),IPAddress.Loopback,0,TestSource(),false,settings,true,new TrustedDevices(root),AllowOnce))
            using (var session = new ViewerConnection(Path.Combine(root,"viewer")))
            {
                var link = host.Invitation; session.OpenMode(link,0,SessionMode.Files);
                using (var receiver = new Receiver(session))
                {
                    string a = Path.Combine(left,"工程.bin"), b = Path.Combine(right,"工程.bin"), empty = Path.Combine(left,"empty.txt");
                    var original = Random(256*1024+7);
                    File.WriteAllBytes(a,original); File.WriteAllText(b,"second payload"); File.WriteAllBytes(empty,new byte[0]);
                    var up = FileBatch.Uploads(new[] { a,b,empty }); var snapshots = new List<FileTransferProgress>();
                    up.Transfer(link,session.Ticket,CancellationToken.None,snapshots.Add);
                    Require(up.Completed == 3 && up.VerifiedPercent == 100 && up.VerifiedBytes == original.Length + new FileInfo(b).Length &&
                        snapshots.Any(p => p.BytesPerSecond > 0) && snapshots.All(p => p.BatchBytes <= p.BatchSize && p.Percent >= 0 && p.Percent <= 100),"batch counters or speed");
                    Require(File.ReadAllBytes(Path.Combine(shared,"工程.bin")).SequenceEqual(original) &&
                        File.ReadAllText(Path.Combine(shared,"工程 (1).bin")) == "second payload" && new FileInfo(Path.Combine(shared,"empty.txt")).Length == 0,"batch upload or collisions");

                    string existing = Path.Combine(downloads,"工程.bin"); File.WriteAllText(existing,"keep");
                    var selected = new[] { new SharedFile("工程.bin",1),new SharedFile("empty.txt",25) };
                    var batch = FileBatch.Downloads(selected,downloads);
                    using (var cancel = new CancellationTokenSource())
                    {
                        try
                        {
                            batch.Transfer(link,session.Ticket,cancel.Token,p => { if (p.Index == 2) cancel.Cancel(); });
                            throw new Exception("second file started despite cancellation");
                        }
                        catch (OperationCanceledException) { Require(cancel.IsCancellationRequested,"unexpected cancellation"); }
                    }
                    Require(batch.Completed == 1 && batch.VerifiedBytes == original.Length && File.ReadAllText(existing) == "keep" &&
                        File.ReadAllBytes(Path.Combine(downloads,"工程 (1).bin")).SequenceEqual(original) && !File.Exists(Path.Combine(downloads,"empty.txt")),"cancel between files or collision");
                    batch.Transfer(link,session.Ticket,CancellationToken.None,null);
                    Require(batch.Completed == 2 && batch.VerifiedBytes == original.Length && batch.VerifiedPercent == 100 &&
                        Directory.GetFiles(downloads).Length == 3 && new FileInfo(Path.Combine(downloads,"empty.txt")).Length == 0,"retry repeated a committed transfer or kept a stale advertised size");
                    foreach (string bad in new[] { "..\\outside.bin","C:\\outside.bin","x.bin:stream","CON.txt" })
                        Reject(() => FileBatch.Downloads(new[] { new SharedFile(bad,1) },downloads));

                    string aborted = Path.Combine(root,"interrupted"); Directory.CreateDirectory(aborted);
                    using (var transfer = new FileClient(link,session.Ticket))
                    using (var cancel = new CancellationTokenSource())
                    using (cancel.Token.Register(transfer.Abort))
                    {
                        Reject(() => transfer.DownloadToDirectory("工程.bin",aborted,(done,total) => { if (done > 0) cancel.Cancel(); },cancel.Token));
                        Require(cancel.IsCancellationRequested && Directory.GetFiles(aborted).Length == 0,"partial download was saved");
                    }
                    string pending = Path.Combine(left,"interrupted.bin"); File.WriteAllBytes(pending,original);
                    var stopUpload = FileBatch.Uploads(new[] { pending });
                    using (var cancel = new CancellationTokenSource())
                    {
                        Reject(() => stopUpload.Transfer(link,session.Ticket,cancel.Token,p => { if (p.FileBytes > 0) cancel.Cancel(); }));
                        Require(cancel.IsCancellationRequested && stopUpload.Completed == 0,"interrupted upload was reported as complete");
                    }
                    Until(() => !Directory.GetFiles(shared,"*.part").Any(),"remote temporary file survived interrupted upload");
                    Require(!File.Exists(Path.Combine(shared,"interrupted.bin")),"remote incomplete upload was published");
                    BatchWindowCheck(root,shared,link,session.Ticket,settings);
                    string receipt = Path.Combine(left,"receipt.txt"); File.WriteAllText(receipt,"complete");
                    settings.Activity = message => { if (message.StartsWith("已收到 receipt.txt ",StringComparison.Ordinal)) host.DisconnectOnLock(); };
                    var lostReceipt = FileBatch.Uploads(new[] { receipt });
                    Reject(() => lostReceipt.Transfer(link,session.Ticket,CancellationToken.None,null));
                    Require(lostReceipt.Completed == 0 && lostReceipt.UnconfirmedUpload && File.ReadAllText(Path.Combine(shared,"receipt.txt")) == "complete","lost receipt hid an unconfirmed but complete upload");
                }
            }
        }
        private static void BatchWindowCheck(string root,string shared,Link link,byte[] ticket,ExchangeOptions settings)
        {
            var window = new ExchangeWindow(link,ticket);
            var context = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(window.Dispatcher));
            try
            {
                ShowForCheck(window);
                var list = FindControl<ListBox>(window);
                var bottom = ((DockPanel)window.Content).Children.OfType<StackPanel>().Last();
                var state = bottom.Children.OfType<TextBlock>().First();
                var actions = bottom.Children.OfType<WrapPanel>().Single().Children.OfType<Button>().ToArray();
                var retry = actions.Single(b => b.Content.ToString() == "继续剩余文件");
                PumpUntil(() => list.Items.Count == 3 && actions[0].IsEnabled,"file list did not load");
                Require(list.SelectionMode == SelectionMode.Extended && list.AllowDrop,"file selection or drop surface");
                var refresh=actions.Single(b=>Equals(b.Content,"刷新"));
                list.SelectedItems.Clear(); refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpUntil(()=>actions[0].IsEnabled,"file list refresh did not finish");
                Require(list.SelectedItems.Count==0 && !actions[1].IsEnabled,"refresh silently selected a different download");
                string u = Path.Combine(root,"from-drop-a.txt"), v = Path.Combine(root,"from-drop-b.txt");
                File.WriteAllText(u,"one"); File.WriteAllText(v,"two");
                var data = new DataObject(); data.SetData(DataFormats.FileDrop,new[] { u,v });
                window.AcceptDroppedFiles(data);
                PumpUntil(() => list.Items.Count == 5 && actions[0].IsEnabled && state.Text.Contains("已上传并校验 2"),"dropped files or list refresh");
                Require(TransferCards().Length==1 && CardText(TransferCards()[0],"Heading")=="上传完成" &&
                    CardText(TransferCards()[0],"Percent")=="100%","batch upload notification was not confirmed");
                var one = list.Items.Cast<SharedFile>().Single(f => f.Name == "from-drop-a.txt");
                var two = list.Items.Cast<SharedFile>().Single(f => f.Name == "from-drop-b.txt");
                list.SelectedItems.Clear(); list.SelectedItems.Add(one); list.SelectedItems.Add(two);
                Require(actions[1].IsEnabled && actions[1].Content.ToString().Contains("2 个文件"),"multi-selection download action");
                string output = Path.Combine(root,"window-downloads"); Directory.CreateDirectory(output);
                File.Delete(Path.Combine(shared,two.Name));
                window.DownloadFilesTo(list.SelectedItems.Cast<SharedFile>().ToArray(),output);
                PumpUntil(() => retry.IsVisible && state.Text.Contains("已确认 1 / 2"),"queue did not report confirmed count on failure");
                Require(TransferCards().Length==1 && CardText(TransferCards()[0],"Heading")=="传输未完成" &&
                    CardText(TransferCards()[0],"Percent")!="100%","failed download displayed success");
                File.WriteAllText(Path.Combine(shared,two.Name),"changed on retry");
                retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpUntil(() => !retry.IsVisible && actions[0].IsEnabled && state.Text.Contains("已下载并校验 2"),"failed file did not retry");
                Require(TransferCards().Length==1 && CardText(TransferCards()[0],"Heading")=="下载完成" &&
                    CardText(TransferCards()[0],"Index")=="2 / 2","retry did not replace the failed notification");
                Require(Directory.GetFiles(output).Length == 2 && File.ReadAllText(Path.Combine(output,one.Name)) == "one" &&
                    File.ReadAllText(Path.Combine(output,two.Name)) == "changed on retry","retry repeated a completed file");
                File.Delete(Path.Combine(shared,one.Name));
                refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpUntil(()=>actions[0].IsEnabled && !list.Items.Cast<SharedFile>().Any(f=>f.Name==one.Name),"removed file survived the refresh");
                Require(list.SelectedItems.Count==0 && !actions[1].IsEnabled,"removed or size-changed file was replaced by a fresh selection");
                using (var receiving = new ManualResetEventSlim(false))
                using (var release = new ManualResetEventSlim(false))
                {
                    settings.Activity = message => {
                        if (!message.StartsWith("正在接收 close-a.txt ",StringComparison.Ordinal)) return;
                        receiving.Set(); release.Wait(5500);
                    };
                    try
                    {
                        string first = Path.Combine(root,"close-a.txt"), second = Path.Combine(root,"close-b.txt");
                        File.WriteAllText(first,"close the window"); File.WriteAllText(second,"still queued");
                        var dropped = new DataObject(); dropped.SetData(DataFormats.FileDrop,new[] { first,second });
                        window.AcceptDroppedFiles(dropped); PumpUntil(() => receiving.IsSet && TransferCards().Length==1,"upload did not reach its first file");
                        var upload=TransferCards().Single();
                        Require(CardText(upload,"Heading")=="正在上传文件","missing upload popup");
                        ClickCard(upload,"Cancel");
                        PumpUntil(()=>retry.IsVisible && state.Text.Contains("已取消传输"),"cancel from progress window did not stop upload");
                        Require(CardText(upload,"Heading")=="已取消传输","wrong cancel feedback");
                        release.Set();
                        Until(()=>Directory.GetFiles(shared,"*.part").Length==0,"canceled upload left a partial file");
                        receiving.Reset(); release.Reset();
                        retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        PumpUntil(()=>receiving.IsSet && TransferCards().Length==1,"restarted upload did not present a new progress window");
                        window.Close(); release.Set();
                        Require(TransferCards().Length==0,"popup remained after closing file window");
                        Until(() => Directory.GetFiles(shared,"*.part").Length == 0,"closing the window left partial data");
                        Require(!File.Exists(Path.Combine(shared,"close-a.txt")) && !File.Exists(Path.Combine(shared,"close-b.txt")),"closing the window left the queue running");
                    }
                    finally { release.Set(); settings.Activity = null; }
                }
            }
            finally { if (window.IsVisible) window.Close(); SynchronizationContext.SetSynchronizationContext(context); }
        }
    }
}
