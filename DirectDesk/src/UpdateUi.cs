using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;

namespace DirectDesk
{
    internal sealed partial class MainController
    {
        private readonly ApplicationUpdate applicationUpdate;
        private UpdateRelease offeredUpdate;
        private Task<UpdateRelease> updateLookup;
        private CancellationTokenSource updateCancellation;

        private void BindUpdateSource()
        {
            var address=T<TextBox>("UpdateAddress");
            address.Text=applicationUpdate.HttpsFeed ?? "";
            On("SaveUpdateAddress",()=>{
                if(updateCancellation!=null) { ReportUpdate("请等本次更新完成后再修改地址。"); return; }
                applicationUpdate.HttpsFeed=UpdateFeedSettings.Save(userDirectory,address.Text);
                address.Text=applicationUpdate.HttpsFeed ?? "";
                offeredUpdate=null; updateLookup=null;
                T<Button>("AppUpdate").Content="检查更新";
                ReportUpdate("已保存更新地址，可以重新检查更新。");
            });
        }

        private void ReportUpdate(string text) { T<TextBlock>("UpdateStatus").Text=text; }

        private bool UpdateSessionOpen()
        {
            return loadingShare || importWork!=null || pending!=null || pairingSocket!=null || viewer!=null || nativeRustViewer!=null || wall.Count>0 ||
                fileWindows.Count>0 || !T<Button>("Connect").IsEnabled;
        }
        private const string BusyUpdate="当前有连接或文件会话。结束后再点「立即更新」，即可重启到新版。";
        private async void UpdateClicked()
        {
            if(closing || updateCancellation!=null) return;
            var button=T<Button>("AppUpdate");
            var cancel=new CancellationTokenSource(); updateCancellation=cancel; button.IsEnabled=false;
            ReportUpdate("");
            var token=cancel.Token;
            try
            {
                if(offeredUpdate==null)
                {
                    button.Content="正在检查…";
                    if(updateLookup==null || updateLookup.IsCompleted) updateLookup=Task.Run(()=>applicationUpdate.Check(token));
                    if(await Task.WhenAny(updateLookup,Task.Delay(12000,token))!=updateLookup)
                    {
                        cancel.Cancel();
                        if(!closing) ReportUpdate("更新地址未响应。请检查网络，或在高级设置中核对更新地址。");
                        return;
                    }
                    var latest=await updateLookup;
                    if(closing) return;
                    if(latest.Version<=ApplicationUpdate.RunningVersion) { ReportUpdate("已是最新版本"); return; }
                    offeredUpdate=latest; ReportUpdate("发现 v"+latest.Version+"，更新后会自动重新打开。");
                    return;
                }
                if(RustReceiverActive) { ReportUpdate("请先关闭异地接收，再点「立即更新」。"); return; }
                if(UpdateSessionOpen() || (host!=null && host.OnlineMembers().Length>0)) { ReportUpdate(BusyUpdate); return; }
                var release=offeredUpdate; button.Content="正在下载…";
                IProgress<int> progress=new Progress<int>(percent=>{
                    if(!closing && updateCancellation==cancel) button.Content=percent==100 ? "正在校验…" : "下载 "+percent+"%";
                });
                string executable=await Task.Run(()=>applicationUpdate.Prepare(release,ApplicationUpdate.RunningVersion,token,progress.Report));
                if(closing) return;
                if(RustReceiverActive) { ReportUpdate("请先关闭异地接收，再点「立即更新」。"); return; }
                bool share=host!=null;
                if(UpdateSessionOpen() || (share && !host.TryStopForUpdate())) { ReportUpdate(BusyUpdate); return; }
                if(share) StopHost();
                try { ApplicationUpdate.Launch(executable,share,true); }
                catch { if(share) StartHost(); throw; }
                Window.Close();
            }
            catch(OperationCanceledException) { }
            catch(Exception error)
            {
                offeredUpdate=null;
                if(!closing)
                {
                    if(error is InvalidDataException || error is CryptographicException) ReportUpdate("更新签名或文件校验失败，已保留当前版本。");
                    else if(error is UnauthorizedAccessException) ReportUpdate("更新读取或写入被拒绝。请核对更新地址和本机用户目录的权限。");
                    else if(error is IOException || error is WebException) ReportUpdate("无法完成更新。" + Ui.Error(error));
                    else ReportUpdate("更新未完成。" + Ui.Error(error));
                }
            }
            finally
            {
                updateCancellation=null; cancel.Dispose();
                if(!closing) { button.Content=offeredUpdate==null ? "检查更新" : "立即更新"; button.IsEnabled=true; }
            }
        }
    }
}
