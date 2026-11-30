using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Controls;
using Microsoft.Win32;
using Forms=System.Windows.Forms;

namespace DirectDesk
{
    internal sealed partial class MainController
    {
        private bool syncingDisplayControls;

        private void BindHostDisplays()
        {
            foreach(string name in new[]{"SwitchDisplay","HomeDisplaySharing"})
            {
                var option=T<CheckBox>(name);
                option.Checked+=(s,e)=>Safe(()=>ChangeDisplaySharing(true));
                option.Unchecked+=(s,e)=>Safe(()=>ChangeDisplaySharing(false));
            }
            T<ComboBox>("Displays").SelectionChanged+=(s,e)=>RefreshHostDisplays();
            SystemEvents.DisplaySettingsChanged+=HostDisplaySettingsChanged;
            Window.Closed+=(s,e)=>SystemEvents.DisplaySettingsChanged-=HostDisplaySettingsChanged;
            RefreshHostDisplays();
        }

        private void HostDisplaySettingsChanged(object sender,EventArgs args)
        { Post(()=>{ RefreshDisplayChoices(); RefreshHostDisplays(); }); }

        private void RefreshDisplayChoices()
        {
            var list=T<ComboBox>("Displays");
            var selected=host==null ? list.SelectedItem as Display : host.SharedSourcesSnapshot[0].Physical;
            var screens=Forms.Screen.AllScreens.OrderByDescending(s=>s.Primary).Select(s=>new Display(s)).ToArray();
            list.ItemsSource=screens;
            var match=screens.FirstOrDefault(s=>selected!=null && s.Device==selected.Device);
            list.SelectedItem=match ?? (host==null ? screens.FirstOrDefault() : null);
        }

        private HostSource[] BuildSharedDisplays(HostSource first,bool includeOthers)
        {
            var approved=new List<HostSource> { first };
            if(includeOthers && first.Physical!=null)
            {
                var other=T<ComboBox>("Displays").Items.Cast<Display>()
                    .Where(d=>!string.Equals(d.Device,first.Physical.Device,StringComparison.OrdinalIgnoreCase) && d.Available()).Take(31);
                approved.AddRange(other.Select(HostSource.From));
            }
            return approved.ToArray();
        }

        private void ChangeDisplaySharing(bool allow)
        {
            if(syncingDisplayControls) return;
            syncingDisplayControls=true;
            var advanced=T<CheckBox>("SwitchDisplay");
            try
            {
                if(loadingShare) return;
                if(host!=null && allow!=(host.SharedDisplayCount>1))
                {
                    var first=host.SharedSourcesSnapshot[0];
                    var approved=BuildSharedDisplays(first,allow);
                    if(allow && (approved.Length<2 || !first.Available()))
                    {
                        Feedback("当前未检测到两块可共享的独立屏幕。请检查被控端的 Windows 显示设置。");
                        return;
                    }
                    host.SetSharedDisplays(approved);
                }
                advanced.IsChecked=allow;
                string status;
                if(host==null) status=allow ? "已开启多屏共享，下次连接可申请使用多块屏幕。" : "已关闭多屏共享，下次只共享选中的屏幕。";
                else status=allow ? "多屏共享已开启。已连接的成员可重新连接，申请使用其他屏幕。" :
                    "多屏共享已关闭。曾获准多屏的会话已断开，可重新连接当前共享屏幕。";
                try { SavePreferences(); Feedback(status); }
                catch(Exception ex) { Feedback(status+" 下次共享的偏好保存失败。"+Ui.Error(ex)); }
            }
            finally { syncingDisplayControls=false; RefreshHostDisplays(); }
        }

        private void RefreshHostDisplays()
        {
            var screens=T<ComboBox>("Displays");
            var shareOthers=T<CheckBox>("SwitchDisplay");
            var home=T<CheckBox>("HomeDisplaySharing");
            int count=screens.Items.Count;
            bool sharing=host!=null;
            bool allow=sharing ? host.SharedDisplayCount>1 : shareOthers.IsChecked==true;
            bool wasSyncing=syncingDisplayControls;
            syncingDisplayControls=true;
            try { home.IsChecked=allow; if(sharing) shareOthers.IsChecked=allow; }
            finally { syncingDisplayControls=wasSyncing; }
            home.Content=count==2 ? "双屏共享" : "多屏共享";
            shareOthers.IsEnabled=home.IsEnabled=!loadingShare && (count>1 || allow);
            string hint;
            if(count==0)
                hint="Windows 尚未提供可共享的屏幕。连接显示器后点「刷新」。";
            else if(count==1)
                hint="Windows 当前提供 1 个独立画面。接入第二块屏幕后，可在 Windows 显示设置中选择「扩展」。复制模式会把两块屏显示为同一画面。";
            else if(allow)
                hint=(sharing ? "当前共享 " : "将共享 ") + (sharing ? host.SharedDisplayCount : Math.Min(32,count)) + " 块屏幕。关闭后仅共享上方选中的屏幕。";
            else
                hint="Windows 检测到 " + count + " 块独立屏幕。对方只能看到上方选中的这一块。";
            if(sharing && (allow || count>1))
                hint+=allow ? " 关闭会断开已获准多屏的会话。" : " 开启后，已连接的成员需重新连接以申请多屏。";
            T<TextBlock>("DisplayScopeHint").Text=hint;
            home.ToolTip=shareOthers.ToolTip=hint;
        }
    }
}
