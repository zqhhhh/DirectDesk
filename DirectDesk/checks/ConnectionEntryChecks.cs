using System;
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
        private static void ConnectionEntryCheck(string root)
        {
            string dir=Path.Combine(root,"entry-host"); var client=new MainController(Path.Combine(root,"entry-viewer"));
            var main=client.Window; var previous=SynchronizationContext.Current;
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(main.Dispatcher)); ShowForCheck(main);
                var address=(TextBox)main.FindName("Invite"); var password=(PasswordBox)main.FindName("RemotePassword");
                var panel=(StackPanel)main.FindName("PairInput"); var feedback=(TextBlock)main.FindName("Feedback"); var connect=(Button)main.FindName("Connect");
                ((RadioButton)main.FindName("ModeFiles")).IsChecked=true;
                int approvals=0; var opts=new ExchangeOptions { Directory=Path.Combine(dir,"files") };
                using(var host=new HostService(Vault.GetIdentity(dir,false),IPAddress.Loopback,0,TestSource(),true,opts,true,new TrustedDevices(dir),r=>{Interlocked.Increment(ref approvals);r.Reply(AccessDecision.AllowOnce);}))
                {
                    for(int i=0;i<6;i++) Reject(()=>Pair(host.Invitation,"AaBcd234"));
                    var code=host.Quick(true).Code;
                    string endpoint=new IPEndPoint(IPAddress.Loopback,host.Invitation.Port).ToString();
                    address.Text=code; Click(main,"Connect");
                    Require(address.Text=="" && password.Password==code && panel.IsVisible,"standalone short code stayed in the address box");
                    foreach(char c in endpoint) address.AppendText(c.ToString());
                    Require(password.Password==code,"typing the address erased a staged password");
                    Click(main,"Connect"); FinishRecentFileSession(main,host); Require(approvals==1,"typed address and staged code failed");
                    host.RenewCodes(); var fresh=host.Quick(true).Code; address.Text=endpoint+" / "+code; Click(main,"Connect");
                    PumpUntil(()=>connect.IsEnabled && panel.IsVisible && address.Text==endpoint && feedback.Text.Contains("密码"),"stale quick invitation left a hidden password field");
                    Require(approvals==1 && password.Password=="" && ((RadioButton)main.FindName("ModeFiles")).IsChecked==true,"expired password reached approval or lost session mode");
                    password.Password=fresh.ToUpperInvariant(); Click(main,"Connect");
                    PumpUntil(()=>connect.IsEnabled && panel.IsVisible && address.Text==endpoint && feedback.Text.Contains("区分大小写"),"case error did not keep the password entry");
                    Require(approvals==1,"incorrect case reached approval");
                    password.Password=fresh.Insert(4," "); Click(main,"Connect"); FinishRecentFileSession(main,host);
                    host.RenewCodes(); fresh=host.Quick(true).Code; address.Text=endpoint;
                    var data=new DataObject(DataFormats.UnicodeText,fresh);
                    address.RaiseEvent(new DataObjectPastingEventArgs(data,false,DataFormats.UnicodeText));
                    Require(address.Text==endpoint && password.Password==fresh,"pasting only a code destroyed the address");
                    Click(main,"Connect"); FinishRecentFileSession(main,host);
                    string fullWidth=new string(fresh.Select(c=>(char)(c+0xFEE0)).ToArray());
                    IPEndPoint parsed; QuickPassword parsedCode;
                    Require(QuickPassword.SplitInvite(endpoint.Replace(':','：')+" ／ "+fullWidth,out parsed,out parsedCode) && parsedCode.Code==fresh && parsed.Port==host.Invitation.Port,"localized invite entry");
                    var invitation=new DataObject(DataFormats.UnicodeText,endpoint.Replace(':','：')+" ／ "+fullWidth);
                    address.RaiseEvent(new DataObjectPastingEventArgs(invitation,false,DataFormats.UnicodeText));
                    Require(address.Text==endpoint && password.Password==fresh && panel.IsVisible,"whole pasted invitation did not split into address and masked password");
                    var other=new DataObject(DataFormats.UnicodeText,"192.0.2.2 / "+fresh);
                    password.RaiseEvent(new DataObjectPastingEventArgs(other,false,DataFormats.UnicodeText));
                    Require(address.Text==endpoint && password.Password==fresh && feedback.Text.Contains("地址与当前设备不同"),"mismatched invitation changed the selected device");
                    password.Clear(); password.RaiseEvent(new DataObjectPastingEventArgs(invitation,false,DataFormats.UnicodeText));
                    Require(address.Text==endpoint && password.Password==fresh,"whole invitation in password box did not fill the matching target");
                    Click(main,"Connect"); FinishRecentFileSession(main,host);
                    var oldFull=host.Invitation; host.RenewCodes(); fresh=host.Quick(true).Code;
                    address.Text=oldFull.Encode(); Click(main,"Connect");
                    PumpUntil(()=>connect.IsEnabled && panel.IsVisible && address.Text==endpoint && feedback.Text.Contains("失效"),"expired pinned full invite did not offer the password field");
                    password.Password=fresh; Click(main,"Connect"); FinishRecentFileSession(main,host);
                    Require(approvals==5,"unexpected approval count after password recovery");
                    address.Text="invalid input"; Click(main,"Connect"); Require(feedback.Text.Contains("设备代码"),"invalid target did not receive a clear error");
                }
            } finally {main.Close(); SynchronizationContext.SetSynchronizationContext(previous);}
        }
    }
}
