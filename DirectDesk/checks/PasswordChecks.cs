using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static void QuickRulesCheck()
        {
            for(int i=0;i<512;i++)
            {
                var code=QuickPassword.Generate().Code; QuickPassword parsed;
                Require(code.Length==8 && code.Any(c=>c>='A' && c<='Z') && code.Any(c=>c>='a' && c<='z') &&
                    code.Any(c=>c>='2' && c<='9') && code.All(c=>"ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789".IndexOf(c)>=0),
                    "generated code alphabet or length");
                Require(QuickPassword.TryParse(code,out parsed) && parsed.Code==code &&
                    !QuickPassword.TryParse(code.ToLowerInvariant(),out parsed) && !QuickPassword.TryParse(code.ToUpperInvariant(),out parsed),"new password lost letter case");
                var target=SavedDevice.Parse("192.0.2.1 / "+code);
                Require(target!=null && target.NeedsPassword && target.Code=="192.0.2.1","short invite secret retained by favorite");
            }
            QuickPassword unused;
            foreach(var legacy in new[] {"青竹 白鹿 金鱼 327","04g-n30-5qf"})
                Require(QuickPassword.TryParse(legacy,out unused) && unused.Code=="04G-N30-5QF","1.6.0 invite did not reproduce the original SRP input");
            Require(!QuickPassword.TryParse("Abcd-2345",out unused) && !QuickPassword.TryParse("Ａbcd2345",out unused),"non-alphanumeric or non-ASCII password accepted");
            Require(!QuickPassword.TryParse("青猫 青猫 青猫 -ABC",out unused) && !QuickPassword.TryParse("ZZZ-ZZZ-ZZZ",out unused),"invalid short code");
            DateTime now=DateTime.UtcNow;
            var auth=new PairingAuthority(null,()=>now);
            var active=auth.Reveal(); var profile=auth.Profile;
            Require(active==auth.Reveal() && profile!=null,"viewing a live code changed it");
            byte[] ticket=auth.Issue(profile,"A");
            Require(!auth.Consume(ticket,"B") && auth.Consume(ticket,"A") && !auth.Consume(ticket,"A"),"source and single-use enforcement");
            ticket=auth.Issue(profile,"A"); now=now.AddSeconds(61);
            Require(!auth.Consume(ticket,"A"),"expired ticket accepted");
            auth.Issue(profile,"B"); auth.Issue(profile,"C");
            Require(auth.Current==null && auth.Issue(profile,"D")==null,"short code usage cap");
            auth.Reveal(); profile=auth.Profile; now=now.AddMinutes(10);
            Require(auth.Current==null && auth.Issue(profile,"A")==null,"expired word code accepted");
            auth.Reveal(); profile=auth.Profile; ticket=auth.Issue(profile,"A"); auth.Reset(null);
            Require(!auth.Consume(ticket,"A") && auth.Issue(profile,"A")==null,"rotation left pending proofs valid");
            for(int i=0;i<4;i++) for(int j=0;j<5;j++) Require(auth.BeginAttempt("peer"+i)!=null,"attempt rate too strict");
            Require(auth.BeginAttempt("peer1")==null && auth.BeginAttempt("different")==null,"per-source or global rate ignored");
            now=now.AddMinutes(1); var complete=auth.BeginAttempt("peer1"); Require(complete!=null,"rate limit did not expire");
            complete();
            for(int j=0;j<5;j++) Require(auth.BeginAttempt("peer1")!=null,"successful exchange consumed a failure");
            Require(auth.BeginAttempt("peer1")==null && auth.BeginAttempt("different")!=null,"per-source throttling isolated");
            Reject(()=>PasswordProfile.ValidateNew("123456789012")); Reject(()=>PasswordProfile.ValidateNew("abcdabcdabcd"));
            Reject(()=>PasswordProfile.ValidateNew("山间松树旁看月亮")); Reject(()=>PasswordProfile.ValidateNew("a long sample phrase"));
            PasswordProfile.ValidateNew("CloudCoffeeTime78");
        }
        private static void ManualPairCheck(string root)
        {
            string dir=Path.Combine(root,"new-password-host"), first=Path.Combine(dir,"one"),other=Path.Combine(dir,"other");
            string secret="FixtureGardenCoffee27", next="MaplesByTheRiver92";
            var store=new TrustedDevices(dir); int prompts=0; AccessDecision answer=AccessDecision.AllowOnce;
            Action<ConnectionRequest> consent=r=>{ Interlocked.Increment(ref prompts); r.Reply(answer); };
            var options=new ExchangeOptions { Directory=Path.Combine(dir,"files") };
            Link oldFixed,originalQuick,manualInvite,newFixed;
            using(var host=new HostService(Vault.GetIdentity(dir,false),IPAddress.Loopback,0,TestSource(),true,options,false,store,consent))
            {
                oldFixed=host.Invitation; var shortCode=host.Quick(true);
                Reject(()=>Pair(oldFixed,new string(shortCode.Code.Select(c=>char.IsUpper(c) ? char.ToLowerInvariant(c) : char.ToUpperInvariant(c)).ToArray())));
                originalQuick=Pair(oldFixed,shortCode.Code);
                Require(originalQuick.OneUse && !Link.Matches(originalQuick.Token,oldFixed.Token),"quick proof returned raw invitation");
                Visit(host,originalQuick,first); Reject(()=>Visit(host,originalQuick,first));
                var pendingGrant=Pair(oldFixed,shortCode.Code);
                var setting=new PasswordSetting(PasswordProfile.Create(secret,true));
                host.SetPassword(setting,()=>setting.Save(dir)); manualInvite=host.Invitation;
                Require(PasswordSetting.Read(dir).UseCustom && host.HasManualPassword && host.Quick(true)==null,"manual save or temporary fallback");
                Require(!Encoding.UTF8.GetString(Vault.Read(Path.Combine(dir,"connection-password.bin"))).Contains(secret),"stored manual plaintext");
                foreach(var raw in new[] {oldFixed,manualInvite,manualInvite.Bookmark(),pendingGrant})
                {
                    bool required=false;
                    try { Visit(host,raw,first); } catch(PasswordRequiredException) { required=true; }
                    Require(required,"invitation accepted without manual proof");
                }
                Reject(()=>Pair(manualInvite,Pairing.Password(manualInvite))); Reject(()=>Pair(manualInvite,"wrong fixture password"));
                Require(prompts==1,"failed password reached the consent dialog");
                answer=AccessDecision.TrustDevice; Visit(host,Pair(manualInvite,secret),first);
                Require(prompts==2 && store.List().Count==1,"password did not reach normal scoped consent");
                Visit(host,manualInvite.Bookmark(),first); Require(prompts==2,"trusted scope reprompted");
                var stale=Pair(manualInvite,secret); var changed=new PasswordSetting(PasswordProfile.Create(next,true));
                host.SetPassword(changed,()=>changed.Save(dir)); Reject(()=>Visit(host,stale,other)); Reject(()=>Pair(manualInvite,secret));
                Visit(host,manualInvite.Bookmark(),first); Require(prompts==2,"password rotation disrupted authorized trust");
            }
            options.PasswordSetting=PasswordSetting.Read(dir);
            using(var host=new HostService(Vault.GetIdentity(dir,false),IPAddress.Loopback,oldFixed.Port,TestSource(),true,options,false,store,consent))
            {
                Reject(()=>Visit(host,oldFixed,other));
                var correct=Pair(host.Invitation,next); answer=AccessDecision.AllowOnce; Visit(host,correct,other);
                var clear=new PasswordSetting(null); host.SetPassword(clear,()=>clear.Save(dir)); newFixed=host.Invitation;
                Require(!host.HasManualPassword && host.Quick(true)!=null && !Link.Matches(newFixed.Token,oldFixed.Token),"manual reset did not rotate invitation");
                Reject(()=>Visit(host,oldFixed,other)); Visit(host,newFixed,other);
            }
            options.PasswordSetting=PasswordSetting.Read(dir);
            using(var host=new HostService(Vault.GetIdentity(dir,false),IPAddress.Loopback,oldFixed.Port,TestSource(),true,options,false,store,consent))
            {
                Require(Link.Matches(newFixed.Token,host.Invitation.Token),"fixed invitation changed across clean restart");
                Reject(()=>Visit(host,oldFixed,other)); Visit(host,newFixed,other);
            }
            Vault.Write(Path.Combine(dir,"connection-password.bin"),new byte[] {1,2,3});
            Reject(()=>PasswordSetting.Read(dir));
        }
        private static void PasswordModesAcrossStarts(string root)
        {
            string dir=Path.Combine(root,"mode-restarts"),peer=Path.Combine(dir,"viewer");
            const string oldPass="Legacy fixture 松林 27";
            // Salt and SRP verifier created by the archived 1.6.0 binary specifically for this fixture.
            var oldSetting=Convert.FromBase64String(
                "AQECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8gAWUupea/+t2R7hicd5CAcf+PHgt0ZkzED/9Pk714RPBv92XtIZsQq0X1" +
                "OJM2LBeGpunBOtqKX5HlScw2IIHQPyfnGbr9rq882haAOEl9zd6FE24dbbdsN+UuXjRN/nKIplMSACAD2I3xa/pe5hIJMHbqJq+y" +
                "HOXijbuFsyMzCetTIYBSKTpiNXMCWwDECMGUzQko6Zh+/pAQ5D996342nBkpwb5td0qToIVY2/avWX8+xe44LorK2qaN0tFNGL2W" +
                "R7i5JwcXXLssx+2PoKZwJLglz7Jy8F1JPZeD///Mv1oAZ7VxK4OgZGvaIljPQx9Aw7A6CX1zAh/lxk/xD5yuaCnQukrYnnr5QKsw" +
                "Df/BXsdKkz8DBZfvTACS4T9fDWbz8lLkF2YilTuh5RBVIzAgZrStp7HZliJv+21XAtKJKJG1Cqbv/LBO9bwCBQgD/Xmouw7JJgwH" +
                "0Tf+ht49iLvgeBQvFUpAFZrMtUNjAPTAAgarcsyagggiqy1SVyXGv3ATnrDFRYzxkRf7xy0akpYQK74=");
            Vault.Write(Path.Combine(dir,"connection-password.bin"),oldSetting);
            Func<HostService> start=()=>new HostService(Vault.GetIdentity(dir,false),IPAddress.Loopback,0,TestSource(),true,
                new ExchangeOptions {PasswordSetting=PasswordSetting.Read(dir)},false,new TrustedDevices(dir),r=>r.Reply(AccessDecision.AllowOnce));
            string firstCode;
            using(var host=start())
            {
                Require(host.HasManualPassword && host.Quick(true)==null,"older active configuration did not migrate");
                var ticket=Pair(host.Invitation,oldPass);
                var temp=host.PasswordConfiguration.WithMode(false);
                host.SetPassword(temp,()=>temp.Save(dir));
                Reject(()=>Visit(host,ticket,peer));
                firstCode=host.Quick(true).Code; Visit(host,Pair(host.Invitation,firstCode),peer);
                Reject(()=>Pair(host.Invitation,oldPass));
            }
            using(var host=start())
            {
                Require(!host.HasManualPassword && host.PasswordConfiguration.CustomProfile!=null,"suspended verifier or mode lost on restart");
                string current=host.Quick(true).Code; Require(current!=firstCode,"two share starts reused a temporary password");
                Reject(()=>Pair(host.Invitation,firstCode));
                var ticket=Pair(host.Invitation,current);
                var custom=host.PasswordConfiguration.WithMode(true);
                host.SetPassword(custom,()=>custom.Save(dir));
                Reject(()=>Visit(host,ticket,peer)); Reject(()=>Visit(host,host.Invitation,peer));
                Reject(()=>Pair(host.Invitation,current)); Visit(host,Pair(host.Invitation,oldPass),peer);
            }
            using(var host=start())
            {
                Require(host.HasManualPassword && host.Quick(true)==null,"custom mode not restored after restart");
                Visit(host,Pair(host.Invitation,oldPass),peer);
            }
        }
        private static T PasswordControl<T>(Window dialog,string name) where T:FrameworkElement
        { return (T)LogicalTreeHelper.FindLogicalNode(dialog,name); }
        private static bool EyeSlashed(Button eye)
        {
            eye.UpdateLayout();
            var presenter=FindControl<ContentPresenter>(eye);
            return ((FrameworkElement)eye.ContentTemplate.FindName("EyeSlash",presenter)).IsVisible;
        }
        private static void ExerciseCustomPasswordEyes(Window dialog,string example)
        {
            var first=PasswordControl<PasswordBox>(dialog,"NewPassword");
            var second=PasswordControl<PasswordBox>(dialog,"RepeatPassword");
            var firstText=PasswordControl<TextBox>(dialog,"NewPasswordVisible");
            var secondText=PasswordControl<TextBox>(dialog,"RepeatPasswordVisible");
            var firstEye=PasswordControl<Button>(dialog,"NewPasswordEye");
            var secondEye=PasswordControl<Button>(dialog,"RepeatPasswordEye");
            var save=PasswordControl<Button>(dialog,"SavePassword");
            var click=new Action<Button>(b=>b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
            dialog.UpdateLayout();
            Require(first.IsVisible && second.IsVisible && !firstText.IsVisible && !secondText.IsVisible &&
                !EyeSlashed(firstEye) && !EyeSlashed(secondEye),"new password entries must start masked");
            Require(firstText.MaxLength==first.MaxLength && secondText.MaxLength==second.MaxLength &&
                !firstText.IsUndoEnabled && !secondText.IsUndoEnabled,"revealed password editor limits or history");
            Require(firstEye.TranslatePoint(new Point(),dialog).X>=first.TranslatePoint(new Point(first.ActualWidth,0),dialog).X &&
                secondEye.TranslatePoint(new Point(),dialog).X>=second.TranslatePoint(new Point(second.ActualWidth,0),dialog).X,
                "eye button overlaps the editable text");
            first.Password=example.Substring(0,example.Length-2);
            second.Password=example.ToLowerInvariant();
            click(firstEye);
            Require(firstText.IsVisible && firstText.Text==example.Substring(0,example.Length-2) && second.IsVisible &&
                !secondText.IsVisible && EyeSlashed(firstEye) && !EyeSlashed(secondEye),"showing the new password affected the confirmation row");
            firstText.AppendText(example.Substring(example.Length-2));
            click(secondEye);
            Require(firstText.IsVisible && secondText.IsVisible && secondText.Text==example.ToLowerInvariant() &&
                EyeSlashed(secondEye),"confirmation eye did not reveal the independently entered value");
            click(firstEye);
            Require(first.Password==example && firstText.Text=="" && !firstText.CanUndo && secondText.IsVisible &&
                (string)firstEye.ToolTip=="显示新口令","concealing lost an edit or left a readable copy");
            click(save);
            Require(dialog.IsVisible && ((StackPanel)dialog.Content).Children.OfType<TextBlock>().Any(t=>t.Text.Contains("两次输入不同")),
                "different letter case was accepted");
            secondText.Text=example;
            click(firstEye);
            typeof(Window).GetMethod("OnDeactivated",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)
                .Invoke(dialog,new object[]{EventArgs.Empty});
            Require(first.IsVisible && second.IsVisible && first.Password==example && second.Password==example &&
                firstText.Text=="" && secondText.Text=="","leaving the dialog retained visible text or lost an edit");
            click(secondEye);
            click(save);
        }
        private static void ManualUiCheck(string root)
        {
            string home=Path.Combine(root,"password-window"),remote=Path.Combine(root,"password-viewer");
            string copied=null;
            var hostUi=new MainController(home,value=>copied=value); var viewer=new MainController(remote);
            var before=SynchronizationContext.Current;
            const string example="FixtureMaplesAndRain24";
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(hostUi.Window.Dispatcher));
                ShowForCheck(hostUi.Window); ShowForCheck(viewer.Window);
                var modes=(ComboBox)hostUi.Window.FindName("PasswordMode"); var edit=(Button)hostUi.Window.FindName("SetPassword");
                var refresh=(Button)hostUi.Window.FindName("Renew"); var eye=(Button)hostUi.Window.FindName("ShowPassword");
                var copy=(Button)hostUi.Window.FindName("CopyPassword"); var value=(TextBlock)hostUi.Window.FindName("PasswordValue");
                Require(copy.Parent==eye.Parent && refresh.Parent==eye.Parent && edit.Parent==eye.Parent && ((FrameworkElement)eye.Parent).Parent==modes.Parent,"mode and actions are not beside password");
                TextBox canceledText=null;
                hostUi.Window.Dispatcher.BeginInvoke(DispatcherPriority.Background,new Action(()=>{
                    var dialog=Application.Current.Windows.OfType<Window>().Single(w=>w.Owner==hostUi.Window && w.Title=="自定义口令");
                    PasswordControl<Button>(dialog,"NewPasswordEye").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    canceledText=PasswordControl<TextBox>(dialog,"NewPasswordVisible"); canceledText.Text=example;
                    dialog.DialogResult=false;
                }));
                modes.SelectedIndex=1;
                Require(modes.SelectedIndex==0 && PasswordSetting.Read(home)==null && canceledText.Text=="","cancel retained a password or changed the mode");
                Exception visibilityFailure=null;
                hostUi.Window.Dispatcher.BeginInvoke(DispatcherPriority.Background,new Action(()=>{
                    var dialog=Application.Current.Windows.OfType<Window>().Single(w=>w.Owner==hostUi.Window && w.Title=="自定义口令");
                    try { ExerciseCustomPasswordEyes(dialog,example); }
                    catch(Exception error) { visibilityFailure=error; dialog.DialogResult=false; }
                }));
                modes.SelectedIndex=1;
                if(visibilityFailure!=null) throw new InvalidOperationException("Custom password visibility controls",visibilityFailure);
                Require(PasswordSetting.Read(home).UseCustom && modes.SelectedIndex==1 && edit.IsVisible && refresh.Visibility==Visibility.Collapsed,"custom mode did not save or hide the refresh action");
                Click(hostUi.Window,"CopyPassword");
                Require(copied==example && copy.IsVisible && value.Text=="" && !Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(home,"local-password-copy.bin"))).Contains(example),"custom copy storage or mask");
                var reopened=new MainController(home,text=>copied=text); copied=null; Click(reopened.Window,"CopyPassword");
                Require(copied==example,"saved custom copy did not survive reopening"); reopened.Window.Close();
                var original=PasswordSetting.Read(home); LocalPasswordCopy.Clear(home); copied=null;
                hostUi.Window.Dispatcher.BeginInvoke(DispatcherPriority.Background,new Action(()=>{
                    Application.Current.Windows.OfType<Window>().Single(w=>w.Owner==hostUi.Window && w.Title=="首次复制自定义口令").DialogResult=false;
                }));
                Click(hostUi.Window,"CopyPassword");
                Require(copied==null && LocalPasswordCopy.Read(home,original.CustomProfile)==null,"cancel copied or stored a password");
                hostUi.Window.Dispatcher.BeginInvoke(DispatcherPriority.Background,new Action(()=>{
                    var dialog=Application.Current.Windows.OfType<Window>().Single(w=>w.Owner==hostUi.Window && w.Title=="首次复制自定义口令");
                    var panel=(StackPanel)dialog.Content; panel.Children.OfType<PasswordBox>().Single().Password=example;
                    panel.Children.OfType<WrapPanel>().Single().Children.OfType<Button>().Single(b=>b.IsDefault).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }));
                Click(hostUi.Window,"CopyPassword");
                Require(copied==example && original.Epoch.SequenceEqual(PasswordSetting.Read(home).Epoch) &&
                    LocalPasswordCopy.Read(home,original.CustomProfile)==example,"first copy changed the existing configuration");
                modes.SelectedIndex=0;
                var kept=PasswordSetting.Read(home); Require(!kept.UseCustom && kept.CustomProfile!=null && edit.Visibility==Visibility.Collapsed,"temporary mode discarded saved verifier");
                var restored=new MainController(home).Window;
                Require(((ComboBox)restored.FindName("PasswordMode")).SelectedIndex==0,"temporary mode not restored after reopening"); restored.Close();
                modes.SelectedIndex=1;
                Require(PasswordSetting.Read(home).UseCustom && PasswordSetting.Read(home).CustomProfile.Verifier.Equals(kept.CustomProfile.Verifier),"return to custom mode asked for a new password");
                int prompts=0;
                var options=new ExchangeOptions { PasswordSetting=PasswordSetting.Read(home),Directory=Path.Combine(home,"files") };
                using(var host=new HostService(Vault.GetIdentity(home,false),IPAddress.Loopback,0,TestSource(),false,options,true,new TrustedDevices(home),
                    r=>{ Interlocked.Increment(ref prompts); r.Reply(AccessDecision.AllowOnce); }))
                {
                    hostUi.AttachHost(host);
                    try {
                    var main=viewer.Window; var input=(TextBox)main.FindName("Invite"); var status=(TextBlock)main.FindName("Feedback");
                    ((RadioButton)main.FindName("ModeFiles")).IsChecked=true; input.Text=host.Invitation.Encode(); Click(main,"Connect");
                    PumpUntil(()=>status.Text.Contains("自定义口令") && ((StackPanel)main.FindName("PairInput")).IsVisible,"DD1 did not prompt for custom password");
                    Require(prompts==0 && input.Text==new IPEndPoint(IPAddress.Loopback,host.Invitation.Port).ToString(),"wrong password prompt target");
                    ((PasswordBox)main.FindName("RemotePassword")).Password=example; Click(main,"Connect");
                    FinishRecentFileSession(main,host); Require(prompts==1,"manual DD1 retry did not open requested file session");
                    modes.SelectedIndex=0; Require(!host.HasManualPassword && refresh.IsVisible,"live temporary selection");
                    Click(hostUi.Window,"CopyPassword"); string hidden=copied;
                    Require(hidden==host.Quick(false).Code && value.Text=="","copying a masked password revealed or changed it");
                    Click(hostUi.Window,"Renew"); Click(hostUi.Window,"CopyPassword");
                    Require(copied==host.Quick(false).Code && copied!=hidden && value.Text=="","masked copy did not follow rotation");
                    Click(hostUi.Window,"ShowPassword"); string previous=host.Quick(false).Code; Click(hostUi.Window,"Renew");
                    var code=host.Quick(false).Code; Require(code!=previous && ((TextBlock)hostUi.Window.FindName("PasswordValue")).Text==code,"visible refresh disagrees with host");
                    Click(hostUi.Window,"CopyPassword"); Require(copied==code,"inline copy changed case or copied a stale code");
                    copied=null; Click(hostUi.Window,"CopyVisiblePassword"); Require(copied==code,"clicking the visible password regressed");
                    Click(hostUi.Window,"CopyQuick"); Require(copied==new IPEndPoint(IPAddress.Loopback,host.Invitation.Port)+" / "+code,"copied invitation disagrees with visible password");
                    Reject(()=>Pair(host.Invitation,previous)); input.Text=copied; Click(main,"Connect");
                    FinishRecentFileSession(main,host); Require(prompts==2,"pasted short invite did not connect in one field");
                    modes.SelectedIndex=1; Require(host.HasManualPassword && host.Quick(true)==null && refresh.Visibility==Visibility.Collapsed,"saved custom verifier not reactivated on the host");
                    Click(hostUi.Window,"CopyPassword"); Require(copied==example && value.Text=="","copy returned a stale temporary password in custom mode");
                    Reject(()=>Pair(host.Invitation,code)); Require(Pair(host.Invitation,example).OneUse,"saved custom password no longer authenticates");
                    } finally { Click(hostUi.Window,"Share"); }
                }
                hostUi.ApplyPasswordSetting(new PasswordSetting(null));
                Require(LocalPasswordCopy.Read(home,original.CustomProfile)==null,"removed custom password retained a local copy");
            }
            finally { hostUi.Window.Close(); viewer.Window.Close(); SynchronizationContext.SetSynchronizationContext(before); }
        }
    }
}
