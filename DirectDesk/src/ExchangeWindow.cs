using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace DirectDesk
{
    internal sealed class ExchangeWindow : Window, Forms.IWin32Window
    {
        private readonly Link invite;
        private readonly byte[] ticket;
        private readonly ListBox list = new ListBox { MinHeight = 105, SelectionMode = SelectionMode.Extended, AllowDrop = true };
        private readonly Button send = Ui.Button("上传文件…"), get = Ui.Button("下载选中文件…"), refresh = Ui.Button("刷新");
        private readonly Button cancel = Ui.Button("取消"), retry = Ui.Button("继续剩余文件");
        private readonly TextBlock info = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,9,0,0) };
        private readonly TextBlock metrics = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,4,0,0) };
        private readonly ProgressBar bar = new ProgressBar { Minimum = 0, Maximum = 100, Height = 6, Margin = new Thickness(0,8,0,0) };
        private CancellationTokenSource operation;
        private FileBatch remaining;
        private TransferNotice transfer;
        private bool closing;

        IntPtr Forms.IWin32Window.Handle { get { return new WindowInteropHelper(this).Handle; } }
        internal ExchangeWindow(Link link,byte[] sessionTicket)
        {
            invite = link; ticket = sessionTicket;
            Ui.StyleWindow(this);
            Title = "文件收发 · " + link.Address; Width = 570; Height = 455; MinWidth = 440; MinHeight = 350;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            var panel = new DockPanel { Margin = new Thickness(17) }; Content = panel;
            var head = new StackPanel(); DockPanel.SetDock(head,Dock.Top); panel.Children.Add(head);
            head.Children.Add(new TextBlock { Text = "远端收发文件夹", FontSize = 21, FontWeight = FontWeights.SemiBold });
            head.Children.Add(new TextBlock { Text = "按 Ctrl 或 Shift 多选下载，也可以把本机文件拖到列表里上传。",
                TextWrapping = TextWrapping.Wrap, Foreground = Ui.Brush("MutedBrush"), Margin = new Thickness(0,5,0,10) });
            var bottom = new StackPanel(); DockPanel.SetDock(bottom,Dock.Bottom); panel.Children.Add(bottom);
            var buttons = new WrapPanel { Margin = new Thickness(0,8,0,0) }; bottom.Children.Add(buttons);
            foreach (var button in new[] { send,get,refresh,cancel,retry }) buttons.Children.Add(button);
            metrics.Foreground = Ui.Brush("MutedBrush"); bottom.Children.Add(info); bottom.Children.Add(bar); bottom.Children.Add(metrics);
            panel.Children.Add(list); AutomationProperties.SetName(list,"远端收发文件"); AutomationProperties.SetName(bar,"整个传输队列的进度");
            send.Click += (s,e) => PickUploads(); get.Click += (s,e) => PickDestination();
            retry.Click += (s,e) => { var batch = remaining; if (batch != null) RunBatch(() => batch); };
            cancel.Click += (s,e) => CancelOperation(operation);
            refresh.Click += (s,e) => LoadList(null);
            list.MouseDoubleClick += (s,e) => {
                var source=e.OriginalSource as DependencyObject;
                if(operation==null && e.ChangedButton==System.Windows.Input.MouseButton.Left && source!=null &&
                    list.SelectedItems.Count==1 && ItemsControl.ContainerFromElement(list,source) is ListBoxItem) PickDestination();
            };
            list.SelectionChanged += (s,e) => SetControls();
            list.DragOver += (s,e) => {
                e.Effects = operation == null && e.Data.GetDataPresent(DataFormats.FileDrop,false) ? DragDropEffects.Copy : DragDropEffects.None;
                e.Handled = true;
            };
            list.Drop += (s,e) => { e.Handled = true; AcceptDroppedFiles(e.Data); };
            Loaded += (s,e) => LoadList(null);
            Closed += (s,e) => { closing = true; if (transfer != null) transfer.Dismiss(); CancelOperation(operation); };
            SetControls();
        }
        internal void Interrupt(string reason)
        {
            if (closing) return;
            if (transfer != null) { transfer.Interrupt(reason); transfer = null; }
            Close();
        }
        private void CancelOperation(CancellationTokenSource work)
        {
            if (work == null || work != operation || work.IsCancellationRequested) return;
            cancel.IsEnabled = false;
            work.Cancel();
        }
        private void SetControls()
        {
            bool busy = operation != null;
            send.IsEnabled = refresh.IsEnabled = !busy;
            int selectedCount = list.SelectedItems.Count;
            get.Content = selectedCount > 1 ? "下载 " + selectedCount + " 个文件…" : "下载选中文件…";
            get.IsEnabled = !busy && selectedCount > 0;
            cancel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            cancel.IsEnabled = busy && !operation.IsCancellationRequested;
            retry.Visibility = !busy && remaining != null ? Visibility.Visible : Visibility.Collapsed;
        }
        private CancellationTokenSource Begin(string label,bool resetProgress)
        {
            operation = new CancellationTokenSource(); SetControls(); info.Text = label;
            if (resetProgress) { bar.Value = 0; metrics.Text = ""; }
            return operation;
        }
        private void End(CancellationTokenSource work)
        {
            operation = null; work.Dispose(); if (!closing) SetControls();
        }
        private async void LoadList(string transferMessage)
        {
            if (operation != null || closing) return;
            var work = Begin("正在刷新远端文件列表…",transferMessage == null);
            try
            {
                var items = await Task.Run(() => {
                    using (var channel = new FileClient(invite,ticket))
                    using (work.Token.Register(channel.Abort))
                    { work.Token.ThrowIfCancellationRequested(); return channel.List(); }
                });
                if (closing) return; work.Token.ThrowIfCancellationRequested();
                bool firstListing=list.ItemsSource==null;
                var selected=list.SelectedItems.Cast<SharedFile>().ToLookup(f=>f.Name,StringComparer.Ordinal);
                list.ItemsSource = items;
                foreach(var item in items.Where(f=>selected[f.Name].Any(old=>old.Length==f.Length))) list.SelectedItems.Add(item);
                if(firstListing && items.Count>0) list.SelectedIndex=0;
                info.Text = transferMessage ?? (items.Count == 0 ? "收发文件夹为空。" : "已列出 " + items.Count + " 个文件，最多显示最近的 200 个。");
            }
            catch (Exception ex)
            {
                if (!closing) info.Text = (transferMessage == null ? "" : transferMessage + "  ·  ") +
                    (work.IsCancellationRequested ? "已取消刷新。" : "列表刷新失败。" + Ui.Error(ex));
            }
            finally { End(work); }
        }
        private async void RunBatch(Func<FileBatch> plan)
        {
            if (operation != null || closing) return;
            remaining = null;
            if (transfer != null) { transfer.Dismiss(); transfer = null; }
            var work = Begin("正在准备文件…",true);
            FileBatch batch = null; int before = 0;
            string message;
            try
            {
                await Task.Run(() => {
                    work.Token.ThrowIfCancellationRequested();
                    batch = plan(); before = batch.Completed;
                    batch.Transfer(invite,ticket,work.Token,p => Dispatcher.BeginInvoke(new Action(() => {
                        if (closing || work != operation || work.IsCancellationRequested) return;
                        info.Text = (batch.Uploading ? "正在上传 " : "正在下载 ") + p.Index + " / " + p.Count + "  ·  " + p.Name;
                        if (transfer == null) transfer = new TransferNotice(this,batch.Uploading ? TransferKind.Upload : TransferKind.Download,
                            () => CancelOperation(work));
                        transfer.Update(p);
                        bar.Value = Math.Min(99,p.Percent);
                        string filePercent = p.FileSize == 0 ? "0 B" : (100.0*p.FileBytes/p.FileSize).ToString("0") + "%";
                        metrics.Text = "本文件 " + filePercent + "  ·  总计 " + FileExchange.Size(p.BatchBytes) + " / " +
                            FileExchange.Size(p.BatchSize) + (p.BytesPerSecond > 0 ? "  ·  均速 " + FileExchange.Size(p.BytesPerSecond) + "/秒" : "");
                    })));
                });
                message = (batch.Uploading ? "已上传并校验 " : "已下载并校验 ") + batch.Count + " 个文件。";
                if (batch.Count == 1) message += "  " + batch.LastSaved;
                if (!closing && transfer != null) transfer.Complete();
            }
            catch (Exception ex)
            {
                message = work.IsCancellationRequested ? "已取消传输。" : "传输已停止。" + Ui.Error(ex);
                if (!closing && transfer != null) transfer.Stopped(work.IsCancellationRequested,
                    work.IsCancellationRequested ? "可在文件收发窗口继续剩余文件。" : Ui.Error(ex));
                if (batch != null && batch.Completed < batch.Count)
                {
                    remaining = batch;
                    message += "  已确认 " + batch.Completed + " / " + batch.Count + "。";
                    if (batch.UnconfirmedUpload)
                        message += "「" + batch.CurrentName + "」的远端回执未收到。可先刷新核对，继续时会重传此文件。";
                    else message += "待传 " + batch.CurrentName + "。";
                }
            }
            finally { End(work); }
            if (closing) return;
            info.Text = message;
            if (batch != null)
            {
                bar.Value = batch.Completed == batch.Count ? 100 : batch.VerifiedPercent;
                metrics.Text = "已校验 " + FileExchange.Size(batch.VerifiedBytes) +
                    (batch.BytesPerSecond > 0 ? "  ·  均速 " + FileExchange.Size(batch.BytesPerSecond) + "/秒" : "");
                if (batch.Uploading && batch.Completed > before) LoadList(message);
            }
        }
        private void PickUploads()
        {
            var pick = new OpenFileDialog { Title = "选择上传文件（可多选）", Multiselect = true, CheckFileExists = true };
            if (pick.ShowDialog(this) == true) SendFiles(pick.FileNames);
        }
        internal void AcceptDroppedFiles(IDataObject data)
        {
            if (operation != null || closing || !data.GetDataPresent(DataFormats.FileDrop,false)) return;
            try { var paths = data.GetData(DataFormats.FileDrop,false) as string[]; if (paths != null && paths.Length > 0) SendFiles(paths); }
            catch (Exception ex) { info.Text = Ui.Error(ex); }
        }
        private void SendFiles(string[] paths)
        {
            string[] selection = paths.ToArray(); RunBatch(() => FileBatch.Uploads(selection));
        }
        private SharedFile[] SelectedFiles() { return list.SelectedItems.Cast<SharedFile>().ToArray(); }
        private void PickDestination()
        {
            var files = SelectedFiles(); if (files.Length == 0) return;
            if (files.Length == 1)
            {
                var dialog = new SaveFileDialog { Title = "将远端文件另存为", FileName = files[0].Name, OverwritePrompt = true, AddExtension = false };
                bool replace = false; dialog.FileOk += (s,e) => replace = File.Exists(dialog.FileName);
                if (dialog.ShowDialog(this) == true)
                { string path = dialog.FileName; RunBatch(() => FileBatch.SaveAs(files[0],path,replace)); }
                return;
            }
            using (var dialog = new Forms.FolderBrowserDialog { Description = "选择批量下载的保存位置。同名文件自动编号。", ShowNewFolderButton = true })
                if (dialog.ShowDialog(this) == Forms.DialogResult.OK) DownloadFilesTo(files,dialog.SelectedPath);
        }
        internal void DownloadFilesTo(SharedFile[] files,string folder)
        {
            var selection = files.ToArray(); RunBatch(() => FileBatch.Downloads(selection,folder));
        }
    }
}
