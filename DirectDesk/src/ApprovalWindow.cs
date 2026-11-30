using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DirectDesk
{
    internal sealed class ApprovalWindow : Window
    {
        internal ApprovalWindow(ConnectionRequest request)
        {
            Ui.StyleWindow(this);
            Title = "连接请求 · 直连桌面"; Width = 450; SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize; WindowStartupLocation = WindowStartupLocation.CenterOwner;
            var panel = new StackPanel { Margin = new Thickness(23) }; Content = panel;
            panel.Children.Add(new TextBlock { Text = "允许连接这台电脑？", FontSize = 21, FontWeight = FontWeights.SemiBold });
            var device = request.Device;
            AddDetail(panel, (device == null ? "旧版控制端" : device.Name) + "   ·   " + request.Address);
            if (device != null) AddDetail(panel, "设备指纹   " + device.ShortId);
            AddDetail(panel, "本次权限   " + request.Permissions);
            AddDetail(panel, device == null ? "30 秒未选择将拒绝。升级控制端后可按设备信任。" :
                "信任后，这台设备可以使用上述权限重新连接。30 秒未选择将拒绝。");
            var actions = new WrapPanel { Margin = new Thickness(0,13,0,0) }; panel.Children.Add(actions);
            var deny = Ui.Button("拒绝"); actions.Children.Add(deny); deny.IsDefault = true;
            deny.Click += (s,e) => request.Reply(AccessDecision.Deny);
            var once = Ui.Button("仅允许这一次"); actions.Children.Add(once);
            once.Click += (s,e) => request.Reply(Native.InteractiveDesktop() ? AccessDecision.AllowOnce : AccessDecision.Deny);
            if (device != null)
            {
                var trust = Ui.Button("信任这台设备"); actions.Children.Add(trust);
                trust.Click += (s,e) => request.Reply(Native.InteractiveDesktop() ? AccessDecision.TrustDevice : AccessDecision.Deny);
            }
            PreviewKeyDown += (s,e) => { if (e.Key == Key.Escape) { e.Handled = true; request.Reply(AccessDecision.Deny); } };
            Loaded += (s,e) => deny.Focus();
            Closed += (s,e) => request.Reply(AccessDecision.Deny);
            request.Decision.ContinueWith(_ => {
                if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(() => { if (IsVisible) Close(); }));
            });
        }
        private static void AddDetail(StackPanel panel, string text)
        {
            panel.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Ui.Brush("MutedBrush"),
                Margin = new Thickness(0,7,0,0) });
        }
    }
}
