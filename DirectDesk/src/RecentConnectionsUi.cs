using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace DirectDesk
{
    internal sealed partial class MainController
    {
        private readonly RecentConnections recentConnections;
        private RecentConnection recentTarget;

        private void BindRecentConnections()
        {
            T<TextBox>("Invite").TextChanged += (s,e) => recentTarget = null;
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
        private void RecordRecent(Link link,ViewerConnection connection,SessionMode mode)
        {
            recentConnections.Record(link,connection.HostName,mode,connection.Paired);
            if (T<StackPanel>("PageDevices").Visibility == Visibility.Visible && T<RadioButton>("RecentTab").IsChecked == true)
                UpdateRecent();
        }
        private void UpdateRecent()
        {
            var list = T<ListBox>("RecentList");
            var selected = list.SelectedItem as RecentConnection;
            var rows = recentConnections.List();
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
            if (pending != null) { Feedback("正在连接设备，请稍候。"); return; }
            HomeMode(item.Mode); T<TextBox>("Invite").Text = item.AddressText;
            recentTarget = item;
            var password = T<PasswordBox>("RemotePassword"); password.Clear();
            if (item.WasPaired)
            {
                ConnectTarget(item.Bookmark.Encode(),item.Mode,item);
                return;
            }
            password.Focus(); Feedback("输入对方当前的连接密码，再点「连接」。");
        }
    }
}
