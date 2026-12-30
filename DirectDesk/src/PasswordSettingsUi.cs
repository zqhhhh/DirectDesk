using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;

namespace DirectDesk
{
    internal sealed class RevealablePasswordField : Grid
    {
        private readonly PasswordBox masked=new PasswordBox { MaxLength=128,MinHeight=34,Padding=new Thickness(8) };
        private readonly TextBox plain=new TextBox { MaxLength=128,MinHeight=34,Padding=new Thickness(8),IsUndoEnabled=false };
        private readonly Button eye;
        private string label;

        internal RevealablePasswordField(string name,string fieldLabel,int maximum=128)
        {
            label=fieldLabel;
            masked.MaxLength=plain.MaxLength=maximum;
            masked.Name=name;
            plain.Name=name+"Visible";
            AutomationProperties.SetName(masked,label);
            AutomationProperties.SetName(plain,label);
            InputMethod.SetIsInputMethodEnabled(plain,false);
            DataObject.AddCopyingHandler(plain,(s,e)=>Ui.MarkPrivate(e.DataObject));
            eye=new Button {
                Name=name+"Eye", Style=(Style)Application.Current.FindResource("Inline"),
                ContentTemplate=(DataTemplate)Application.Current.FindResource("PasswordEye"),
                Width=34,MinHeight=34,Margin=new Thickness(4,0,0,0),Padding=new Thickness(4)
            };
            ColumnDefinitions.Add(new ColumnDefinition());
            ColumnDefinitions.Add(new ColumnDefinition { Width=GridLength.Auto });
            SetColumn(eye,1);
            Children.Add(masked);
            Children.Add(plain);
            Children.Add(eye);
            SetRevealed(false);
            eye.Click+=(s,e)=>Toggle();
        }
        private bool Revealed { get { return plain.Visibility==Visibility.Visible; } }
        internal string Password { get { return Revealed ? plain.Text : masked.Password; } }
        internal void SetLabel(string value)
        {
            label=value; AutomationProperties.SetName(masked,label); AutomationProperties.SetName(plain,label);
            SetRevealed(Revealed);
        }
        internal void FocusInput() { if(Revealed) plain.Focus(); else masked.Focus(); }
        private void SetRevealed(bool show)
        {
            plain.Visibility=show ? Visibility.Visible : Visibility.Collapsed;
            masked.Visibility=show ? Visibility.Collapsed : Visibility.Visible;
            eye.Content=show;
            string action=(show ? "隐藏" : "显示")+label;
            eye.ToolTip=action;
            AutomationProperties.SetName(eye,action);
        }
        private void Toggle()
        {
            if(Revealed)
            {
                Conceal();
                masked.Focus();
                EditingCommands.MoveToDocumentEnd.Execute(null,masked);
                return;
            }
            plain.Text=masked.Password;
            masked.Clear();
            SetRevealed(true);
            plain.Focus();
            plain.CaretIndex=plain.Text.Length;
        }
        internal void Conceal()
        {
            if(!Revealed) return;
            masked.Password=plain.Text;
            SetRevealed(false);
            plain.Clear();
        }
        internal void Clear()
        {
            masked.Clear();
            plain.Clear();
            SetRevealed(false);
        }
    }

    internal sealed partial class MainController
    {
        private bool updatingPasswordMode;
        private PasswordSetting CurrentPasswordSetting { get { return host==null ? passwordSetting : host.PasswordConfiguration; } }
        private void BindPasswords()
        {
            passwordTimer.Interval=TimeSpan.FromSeconds(1);
            passwordTimer.Tick+=(s,e)=>CredentialsState();
            On("SetPassword",EditConnectionPassword);
            var modes=T<ComboBox>("PasswordMode");
            modes.SelectionChanged+=(s,e)=>{
                if(updatingPasswordMode || loadingShare || closing || modes.SelectedIndex<0) return;
                bool custom=modes.SelectedIndex==1;
                var current=CurrentPasswordSetting;
                if(custom==(current!=null && current.UseCustom)) return;
                modes.IsDropDownOpen=false;
                try {
                    if(custom && (current==null || current.CustomProfile==null)) EditConnectionPassword();
                    else ApplyPasswordSetting(current.WithMode(custom));
                }
                catch(Exception error) { Feedback(Ui.Error(error)); }
                finally { CredentialsState(); }
            };
            On("CopyQuick",CopyQuickInvite);
            var legacy=new MenuItem { Header="复制旧版 20 位密码" };
            legacy.Click+=(s,e)=>Safe(()=>{
                if(host==null || host.HasManualPassword) return;
                var link=host.Invitation;
                CopyLocal(Pairing.Password(link),"已复制旧版连接密码。",()=>host!=null && host.Invitation==link && !host.HasManualPassword);
            });
            var menu=new ContextMenu(); menu.Items.Add(legacy);
            menu.Opened+=(s,e)=>legacy.IsEnabled=host!=null && !host.HasManualPassword;
            T<Button>("CopyQuick").ContextMenu=menu;
        }
        private void RefreshTemporaryPassword()
        {
            if(host==null || host.HasManualPassword) return;
            bool visible=revealedQuick!=null && revealedQuick==host.Quick(false);
            host.RenewCodes();
            var next=host.Quick(true);
            revealedQuick=visible ? next : null;
            revealedInvitation=visible ? host.Invitation : null;
            if(visible) passwordTimer.Start();
            CredentialsState(); Feedback("临时口令已刷新。"+ExpiryHint(host));
        }
        private static string ExpiryHint(HostService service)
        {
            var expiry=service.QuickExpiry;
            return expiry.HasValue ? "有效至 "+expiry.Value.ToLocalTime().ToString("HH:mm:ss")+"，最多配对 4 次。" : "";
        }
        private void CopyCurrentPassword()
        {
            if(loadingShare) return;
            var setting=CurrentPasswordSetting;
            if(setting!=null && setting.UseCustom)
            {
                string value=LocalPasswordCopy.Read(userDirectory,setting.CustomProfile) ?? ConfirmPasswordForCopy(setting);
                if(value!=null) CopyLocal(value,"已复制自定义口令。",()=>CurrentPasswordSetting==setting);
                return;
            }
            var service=host;
            if(service==null) return;
            var code=service.Quick(true);
            CredentialsState();
            if(code!=null) CopyLocal(code.Code,"已复制临时口令。"+ExpiryHint(service),()=>host==service && service.Quick(false)==code);
        }
        private string ConfirmPasswordForCopy(PasswordSetting setting)
        {
            var panel=new StackPanel(); var dialog=WorkbenchDialogs.Sheet(Window,"首次复制自定义口令",panel);
            panel.Children.Add(WorkbenchDialogs.Label("请输入现有口令。核对成功后，这个 Windows 账户就能一键复制。"));
            var input=new PasswordBox { MaxLength=128,Padding=new Thickness(8) }; panel.Children.Add(input);
            System.Windows.Automation.AutomationProperties.SetName(input,"现有自定义口令");
            var notice=WorkbenchDialogs.Label(""); panel.Children.Add(notice);
            var buttons=new WrapPanel(); panel.Children.Add(buttons);
            var confirm=Ui.Button("验证并复制"); confirm.IsDefault=true; buttons.Children.Add(confirm);
            var cancel=Ui.Button("取消"); cancel.IsCancel=true; buttons.Children.Add(cancel);
            string result=null;
            confirm.Click+=async (s,e)=>{
                if(!panel.IsEnabled) return;
                try
                {
                    string value=input.Password; panel.IsEnabled=false; notice.Text="正在核对口令…";
                    bool matches=await Task.Run(()=>setting.CustomProfile.MatchesCustomPassword(value));
                    if(!dialog.IsVisible || closing || CurrentPasswordSetting!=setting) return;
                    if(!matches) { notice.Text="口令不匹配，请重新输入。"; return; }
                    LocalPasswordCopy.Save(userDirectory,setting.CustomProfile,value);
                    result=value; dialog.DialogResult=true;
                }
                catch(Exception error) { notice.Text=Ui.Error(error); }
                finally { panel.IsEnabled=true; }
            };
            dialog.Loaded+=(s,e)=>input.Focus();
            try { dialog.ShowDialog(); return result; } finally { input.Clear(); }
        }
        private void CopyQuickInvite()
        {
            if(host==null) return;
            var link=host.Invitation;
            string address=SavedDevice.AddressText(new System.Net.IPEndPoint(link.Address,link.Port));
            if(host.HasManualPassword)
            {
                CopyLocal(address,"已复制地址。对方连接时需输入自定义口令。",()=>host!=null && host.Invitation==link);
                return;
            }
            var code=host.Quick(true);
            CopyLocal(address+" / "+code.Code,"已复制连接邀请，对方可以整条粘贴。"+ExpiryHint(host),()=>host!=null && host.Invitation==link && host.Quick(false)==code);
        }
        private void EditConnectionPassword()
        {
            var panel=new StackPanel(); var dialog=WorkbenchDialogs.Sheet(Window,"自定义口令",panel);
            panel.Children.Add(WorkbenchDialogs.Label("口令将保存在本机，重新开启共享后仍可使用。"));
            panel.Children.Add(WorkbenchDialogs.Label("新口令 · 12–128 位英文字母和数字，区分大小写"));
            var first=new RevealablePasswordField("NewPassword","新口令"); panel.Children.Add(first);
            panel.Children.Add(WorkbenchDialogs.Label("再输入一次"));
            var second=new RevealablePasswordField("RepeatPassword","确认口令"); panel.Children.Add(second);
            var notice=WorkbenchDialogs.Label(""); panel.Children.Add(notice);
            var buttons=new WrapPanel(); panel.Children.Add(buttons);
            var save=Ui.Button("保存口令"); save.Name="SavePassword"; save.IsDefault=true; buttons.Children.Add(save);
            var clear=Ui.Button("删除自定义口令"); clear.Name="ClearPassword"; buttons.Children.Add(clear);
            var current=CurrentPasswordSetting;
            clear.Visibility=current!=null && current.CustomProfile!=null ? Visibility.Visible : Visibility.Collapsed;
            var cancel=Ui.Button("取消"); cancel.IsCancel=true; buttons.Children.Add(cancel);
            bool busy=false;
            save.Click+=async (s,e)=>{
                if(busy) return;
                try
                {
                    string value=first.Password;
                    if(!string.Equals(value,second.Password,StringComparison.Ordinal)) throw new FormatException("两次输入不同，请重新确认。");
                    PasswordProfile.ValidateNew(value);
                    busy=true; panel.IsEnabled=false; notice.Text="正在保存…";
                    var setting=await Task.Run(()=>new PasswordSetting(PasswordProfile.Create(value,true)));
                    if(!dialog.IsVisible || closing) return;
                    ApplyPasswordSetting(setting,value); busy=false; dialog.DialogResult=true;
                }
                catch(Exception error) { notice.Text=Ui.Error(error); }
                finally { busy=false; panel.IsEnabled=true; }
            };
            clear.Click+=(s,e)=>{
                try { ApplyPasswordSetting(new PasswordSetting(null)); dialog.DialogResult=true; }
                catch(Exception error) { notice.Text=Ui.Error(error); }
            };
            dialog.Loaded+=(s,e)=>first.FocusInput();
            dialog.Deactivated+=(s,e)=>{ first.Conceal(); second.Conceal(); };
            try { dialog.ShowDialog(); } finally { first.Clear(); second.Clear(); }
        }
        internal void ApplyPasswordSetting(PasswordSetting next,string customValue=null)
        {
            if(host==null) next.Save(userDirectory);
            else host.SetPassword(next,()=>next.Save(userDirectory));
            passwordSetting=next; HidePassword(); CredentialsState();
            try
            {
                if(customValue!=null) LocalPasswordCopy.Save(userDirectory,next.CustomProfile,customValue);
                else if(next.CustomProfile==null) LocalPasswordCopy.Clear(userDirectory);
            }
            catch(Exception error) { Feedback("口令设置已保存，本机复制数据更新失败。" + Ui.Error(error)); return; }
            Feedback(next.UseCustom ? "已启用自定义口令。" : next.CustomProfile==null ? "已使用临时口令。" : "已切换为临时口令，自定义口令已保留。");
        }
    }
}
