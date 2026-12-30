using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace DirectDesk
{
    internal sealed partial class MainController
    {
        private readonly RecentConnections recentConnections;
        private RecentConnection recentTarget;

        private void BindRecentConnections()
        {
            var input=T<TextBox>("Invite");
            input.TextChanged += (s,e) => recentTarget = null;
            var button=T<Button>("ChooseRecent");
            var menu=new ContextMenu { PlacementTarget=input, Placement=PlacementMode.Bottom, VerticalOffset=3,
                Style=(Style)Application.Current.FindResource("NetworkMenu") };
            AutomationProperties.SetName(menu,"最近连接");
            button.ContextMenu=menu;
            Action open=()=>{
                if(menu.IsOpen) { menu.IsOpen=false; return; }
                if(pending!=null) { Feedback("正在连接设备，请稍候。"); return; }
                menu.Width=Math.Max(265,input.ActualWidth);
                FillRecentMenu(menu);
                menu.IsOpen=true;
            };
            On("ChooseRecent",open);
            button.ContextMenuOpening+=(s,e)=>{ e.Handled=true; Safe(open); };
            input.PreviewKeyDown+=(s,e)=>{
                if((e.Key==Key.System ? e.SystemKey : e.Key)!=Key.Down || Keyboard.Modifiers!=ModifierKeys.Alt) return;
                e.Handled=true; Safe(open);
            };
            T<RadioButton>("RecentTab").Checked += (s,e) => Safe(RefreshDevicePage);
            var list = T<ListBox>("RecentList");
            list.MouseDoubleClick += (s,e) => Safe(OpenRecent);
            On("OpenRecent",OpenRecent);
            On("ForgetRecent",() => {
                var item = list.SelectedItem as RecentConnection;
                if (item == null) return;
                recentConnections.Forget(item); UpdateRecent(); Feedback("已移除这条连接记录。");
            });
            On("ClearRecent",() => {
                recentConnections.Clear(); UpdateRecent(); Feedback("最近连接已清空。");
            });
        }
        private List<RecentConnection> RecentRows()
        {
            var rows=recentConnections.List();
            foreach(var row in rows)
            {
                var saved=devices.Find(row.Bookmark==null ? SavedDevice.Parse(row.NumericId) : SavedDevice.FromLink(row.Bookmark));
                if(saved!=null) row.Alias=saved.Alias;
            }
            return rows;
        }
        private void FillRecentMenu(ContextMenu menu)
        {
            menu.Items.Clear();
            var style=(Style)Application.Current.FindResource("ToolMenuItem");
            var template=(DataTemplate)Application.Current.FindResource("RecentConnectionRow");
            var rows=RecentRows();
            foreach(var row in rows)
            {
                var option=new MenuItem { Header=row, HeaderTemplate=template, Style=style };
                string caption=row.DisplayName+" · "+row.AddressText+" · "+row.ModeText+" · "+row.LastSeenText;
                option.ToolTip=caption;
                AutomationProperties.SetName(option,caption);
                option.Click+=(s,e)=>{ menu.IsOpen=false; Safe(()=>SelectRecent(row,false)); };
                menu.Items.Add(option);
            }
            if(rows.Count==0)
                menu.Items.Add(new MenuItem { Header="暂无最近连接", Foreground=Ui.Brush("MutedBrush"), Style=style, IsEnabled=false });
            var manage=new MenuItem { Header="管理最近连接  ›", Foreground=Ui.Brush("SilverBrush"), Style=style };
            manage.Click+=(s,e)=>Safe(()=>{ menu.IsOpen=false; T<RadioButton>("RecentTab").IsChecked=true; Page(4); });
            menu.Items.Add(manage);
        }
        private void RecordRecent(Link link,ViewerConnection connection,SessionMode mode)
        {
            recentConnections.Record(link,connection.HostName,mode,connection.Paired);
            RefreshRecentIfVisible();
        }
        private void RefreshRecentIfVisible()
        {
            if (T<StackPanel>("PageDevices").Visibility == Visibility.Visible && T<RadioButton>("RecentTab").IsChecked == true)
                UpdateRecent();
        }
        private void UpdateRecent()
        {
            var list = T<ListBox>("RecentList");
            var selected = list.SelectedItem as RecentConnection;
            var rows = RecentRows();
            list.ItemsSource = rows;
            list.SelectedItem = (selected == null ? null : rows.Find(selected.SameDevice)) ?? rows.FirstOrDefault();
            bool any = rows.Count != 0;
            list.Visibility = T<WrapPanel>("RecentActions").Visibility = any ? Visibility.Visible : Visibility.Collapsed;
            T<TextBlock>("RecentEmpty").Visibility = any ? Visibility.Collapsed : Visibility.Visible;
            T<Button>("ClearRecent").IsEnabled = any;
        }
        private void OpenRecent()
        {
            var item = T<ListBox>("RecentList").SelectedItem as RecentConnection;
            if (item == null) return;
            SelectRecent(item,true);
        }
        private void SelectRecent(RecentConnection item,bool fromList)
        {
            if (pending != null) { Feedback("正在连接设备，请稍候。"); return; }
            if(fromList) Page(0);
            SelectHomeMode(item.Mode);
            // Picking the same address again does not fire TextChanged. Never reuse a prior attempt's credentials.
            passwordBeforeAddress=pastedShortInvite=false; retryPin=null; retryMode=null;
            var input=T<TextBox>("Invite"); input.Text=item.AddressText; input.CaretIndex=0;
            recentTarget = item;
            var password = T<PasswordBox>("RemotePassword"); password.Clear();
            if (item.NumericId!=null || item.WasPaired)
            {
                if(fromList) ConnectTarget(item.NumericId ?? item.Bookmark.Encode(),item.Mode,item);
                else { T<Button>("Connect").Focus(); Feedback("已选择 "+item.DisplayName+"，点击「连接」继续。"); }
                return;
            }
            password.Focus(); Feedback("请输入对方当前的连接口令，再点「连接」。");
        }
    }
}
