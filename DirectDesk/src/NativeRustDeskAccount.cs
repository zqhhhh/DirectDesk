using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DirectDesk
{
    internal static class NativeRustDeskAccountBrowser
    {
        internal static bool TryGetAuthorizationUri(string value,out Uri authorization)
        {
            authorization=null;
            if(string.IsNullOrEmpty(value) || value.Length>4096) return false;
            const string path="/login/oauth/authorize";
            if(!value.StartsWith("https://github.com"+path+"?",StringComparison.OrdinalIgnoreCase) &&
                !value.StartsWith("https://github.com:443"+path+"?",StringComparison.OrdinalIgnoreCase)) return false;
            Uri candidate;
            if(!Uri.TryCreate(value,UriKind.Absolute,out candidate) || !candidate.IsWellFormedOriginalString() ||
                candidate.AbsolutePath!=path || candidate.Query.Length<2 || candidate.Fragment.Length!=0) return false;
            authorization=candidate;
            return true;
        }
    }

    internal sealed partial class MainController
    {
        private sealed class AccountRequest
        {
            internal readonly string Command;
            internal string DeviceId;
            internal bool Relay, BrowserOpened;
            internal AccountRequest(string command,string deviceId,bool relay)
            { Command=command; DeviceId=deviceId; Relay=relay; }
        }

        private NativeRustDeskEngine nativeRustAccount;
        private Task nativeAccountShutdown=Task.FromResult(true);
        private AccountRequest nativeAccountRequest;
        private bool nativeAccountSignedIn;
        private string nativeAccountNotice="登录后可使用跨网数字码";
        private readonly DispatcherTimer nativeAccountTimer=new DispatcherTimer();

        private void BindNativeRustAccount()
        {
            T<WrapPanel>("NativeRustAccountRow").Visibility=Visibility.Visible;
            On("NativeRustAccountButton",()=>{
                if(nativeAccountRequest!=null)
                {
                    if(nativeAccountRequest.Command=="account-start")
                    {
                        if(nativeRustAccount!=null) nativeRustAccount.Send("account-cancel");
                        FinishNativeRustAccount("已取消 GitHub 授权。",false);
                    }
                    return;
                }
                StartNativeRustAccount(nativeAccountSignedIn ? "account-logout" : "account-start");
            });
            nativeAccountTimer.Tick+=(s,e)=>{
                if(nativeRustAccount!=null) nativeRustAccount.Send("account-cancel");
                FinishNativeRustAccount("跨网账号请求超时，请重试。",false);
            };
            if(string.Equals(userDirectory,Vault.DirectoryPath,StringComparison.OrdinalIgnoreCase))
                Window.Loaded+=(s,e)=>StartNativeRustAccount("account-status");
            RefreshNativeRustAccount();
        }

        private void MarkNativeRustAccountRequired()
        {
            nativeAccountSignedIn=false;
            nativeAccountNotice="跨网数字码需要 GitHub 登录";
            RefreshNativeRustAccount();
        }

        private async void StartNativeRustAccount(string command,string deviceId=null,bool relay=false)
        {
            if(closing || nativeAccountRequest!=null) return;
            if(nativeRustViewer!=null)
            {
                if(command!="account-status") Feedback("请先关闭当前异地连接窗口，再管理 GitHub 登录。");
                return;
            }
            var request=new AccountRequest(command,deviceId,relay);
            nativeAccountRequest=request;
            nativeAccountNotice=command=="account-start" ? "正在准备 GitHub 授权…" :
                command=="account-logout" ? "正在退出登录…" : "正在读取登录状态…";
            RefreshNativeRustAccount();
            try
            {
                await Task.WhenAll(nativeViewerShutdown,nativeAccountShutdown);
                if(closing || nativeAccountRequest!=request) return;
                var engine=NativeRustDeskEngine.Start("account");
                nativeRustAccount=engine;
                engine.Message+=(name,data)=>Post(()=>{
                    if(nativeRustAccount==engine) NativeRustAccountMessage(name,data);
                });
                engine.Closed+=reason=>Post(()=>{
                    if(nativeRustAccount==engine) FinishNativeRustAccount("跨网账号组件已退出，请重试。",false);
                });
                engine.Begin();
                engine.Send(command);
                nativeAccountTimer.Interval=command=="account-start" ? TimeSpan.FromSeconds(210) : TimeSpan.FromSeconds(20);
                nativeAccountTimer.Start();
            }
            catch(Exception)
            {
                if(!closing && nativeAccountRequest==request)
                    FinishNativeRustAccount("无法启动跨网账号组件。",false);
            }
        }

        private void NativeRustAccountMessage(string name,IDictionary<string,object> data)
        {
            var request=nativeAccountRequest;
            if(request==null) return;
            if(name=="closed")
            {
                FinishNativeRustAccount("跨网账号组件已退出，请重试。",false);
                return;
            }
            if(name!="account-state") return;
            switch(NativeText(data,"state"))
            {
                case "waiting":
                    if(request.Command!="account-start" || request.BrowserOpened) return;
                    Uri authorization;
                    if(!NativeRustDeskAccountBrowser.TryGetAuthorizationUri(NativeText(data,"url"),out authorization))
                    {
                        FinishNativeRustAccount("授权地址校验失败，请重试。",false);
                        return;
                    }
                    try
                    {
                        using(Process.Start(new ProcessStartInfo(authorization.AbsoluteUri) { UseShellExecute=true })) { }
                        request.BrowserOpened=true;
                        nativeAccountNotice="请在浏览器完成 GitHub 授权，然后回到直连桌面。";
                        RefreshNativeRustAccount();
                    }
                    catch(Exception) { FinishNativeRustAccount("无法打开默认浏览器。",false); }
                    break;
                case "signed-in":
                    nativeAccountSignedIn=true;
                    FinishNativeRustAccount("GitHub 已登录",true);
                    break;
                case "signed-out":
                    nativeAccountSignedIn=false;
                    FinishNativeRustAccount(request.Command=="account-logout" ? "已退出 GitHub 登录" :
                        "登录后可使用跨网数字码",request.Command=="account-status");
                    break;
                case "error":
                    string error=NativeText(data,"error");
                    FinishNativeRustAccount(!string.IsNullOrWhiteSpace(error) && error.Length<=180 ? error :
                        "无法完成跨网账号请求，请重试。",false);
                    break;
            }
        }

        private void FinishNativeRustAccount(string notice,bool resume)
        {
            var request=nativeAccountRequest;
            nativeAccountNotice=notice;
            StopNativeRustAccount();
            if(request!=null && request.DeviceId!=null && (resume || request.Command=="account-status"))
                ResumeNativeRustViewer(request.DeviceId,request.Relay);
        }

        private void StopNativeRustAccount()
        {
            nativeAccountTimer.Stop();
            nativeAccountRequest=null;
            var engine=nativeRustAccount;
            nativeRustAccount=null;
            if(engine!=null)
            {
                nativeAccountShutdown=engine.Completion;
                engine.CloseGracefully();
            }
            if(!closing && NativeRustDeskEngine.IsBundled) RefreshNativeRustAccount();
        }

        private void RefreshNativeRustAccount()
        {
            var button=T<Button>("NativeRustAccountButton");
            bool signingIn=nativeAccountRequest!=null && nativeAccountRequest.Command=="account-start";
            button.Content=signingIn ? "取消授权" : nativeAccountSignedIn ? "退出登录" : "GitHub 登录";
            button.IsEnabled=nativeAccountRequest==null || signingIn;
            T<TextBlock>("NativeRustAccountState").Text=nativeAccountNotice;
        }

        private bool WaitForNativeRustAccount(string id,bool relay)
        {
            if(nativeAccountRequest!=null)
            {
                nativeAccountRequest.DeviceId=id;
                nativeAccountRequest.Relay=relay;
                return true;
            }
            if(nativeAccountShutdown.IsCompleted) return false;
            ResumeNativeRustViewer(id,relay);
            return true;
        }

        private void ResumeNativeRustViewer(string id,bool relay)
        {
            nativeAccountShutdown.ContinueWith(task=>Post(()=>Safe(()=>OpenNativeRustViewer(id,SessionMode.Desktop,relay))),
                TaskScheduler.Default);
        }
    }
}
