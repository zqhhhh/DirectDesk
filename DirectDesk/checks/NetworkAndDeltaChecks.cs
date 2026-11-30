using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static unsafe void SmallDamageCheck()
        {
            const int width = 415, height = 239;
            foreach (bool enhanced in new[] { false,true })
            {
                int state = 0; bool noise = false;
                using (var encoder = new FrameEncoder(new System.Drawing.Size(width,height),81,dib => {
                    uint* pixels = (uint*)dib.Bits;
                    for (int y=0; y<height; y++) for (int x=0; x<width; x++)
                    {
                        uint color = 0x00172d3cu;
                        if (state >= 1 && x >= 95 && x <= 96 && y >= 32 && y < 52) color = 0x00fd5040u;
                        if (state == 2 && x == width-1 && y == height-1) color = 0x005acb8au;
                        pixels[y*width+x] = color | (noise ? 0xd3000000u : 0u);
                    }
                }))
                {
                    var viewer = new FramePresenter(); viewer.Apply(encoder.Next(1,enhanced),enhanced);
                    noise = true; Require(encoder.Next(2,enhanced) == null,"BGRX padding produced a frame");
                    byte[] neighbor = Pixel(viewer,94,34); state = 1;
                    var caret = encoder.Next(2,enhanced);
                    VerifySingleRectangle(caret,new Rectangle(95,32,2,20),enhanced);
                    viewer.Apply(caret,enhanced);
                    Require(Pixel(viewer,95,32)[2] > 195 && neighbor.SequenceEqual(Pixel(viewer,94,34)),"caret or its neighbor was rendered incorrectly");
                    state = 2; noise = false; var corner = encoder.Next(3,enhanced);
                    VerifySingleRectangle(corner,new Rectangle(width-1,height-1,1,1),enhanced); viewer.Apply(corner,enhanced);
                    Require(Pixel(viewer,width-1,height-1)[1] > 155,"last pixel missing from delta");
                    state = 0; var separated = encoder.Next(4,enhanced);
                    Require(BitConverter.ToUInt16(separated,8) == 2,"separate far-apart changes were merged");
                    viewer.Apply(separated,enhanced);
                    Require(Pixel(viewer,95,34)[2] < 55 && Pixel(viewer,width-1,height-1)[1] < 75 && encoder.Next(5,enhanced) == null,
                        "caret or last pixel left a stale image");
                }
            }
        }
        private static void VerifySingleRectangle(byte[] frame,Rectangle expected,bool enhanced)
        {
            using (var reader = Packet.Reader(frame))
            {
                reader.BaseStream.Position = 8; Require(reader.ReadUInt16() == 1,"expected one compact update");
                var patch = new Rectangle(reader.ReadUInt16(),reader.ReadUInt16(),reader.ReadUInt16(),reader.ReadUInt16());
                int format = reader.ReadInt32();
                Require(patch == expected && (enhanced ? format == DesktopFormat.Lossless : format > 0),"unexpected sparse rectangle or encoding");
            }
        }
        private static void NetworkPreferenceCheck(string directory)
        {
            var physical = new Adapter { Id="lan-fixture",Name="Ethernet",Type=NetworkInterfaceType.Ethernet,HasGateway=true,Address=IPAddress.Parse("10.10.0.4") };
            var vpn = new Adapter { Id="vpn-fixture",Name="VPN",Type=NetworkInterfaceType.Tunnel,Address=IPAddress.Parse("100.64.1.4") };
            var proxy = new Adapter { Id="test-fixture",Name="Proxy",Type=NetworkInterfaceType.Ethernet,HasGateway=true,Address=IPAddress.Parse("198.19.8.1") };
            var linkLocal = new Adapter { Id="link-fixture",Name="LAN",Type=NetworkInterfaceType.Ethernet,Address=IPAddress.Parse("169.254.7.1") };
            var choices = Adapter.Ordered(new[] { proxy,linkLocal,vpn,physical });
            Require(choices.SequenceEqual(new[] { physical,vpn,proxy,linkLocal }) && proxy.AddressHint.Length > 0,"test network selected before a usable LAN");
            Require(Adapter.Preferred(choices,"",proxy.Address.ToString()) == proxy,"legacy explicit address lost");
            Require(Adapter.Preferred(choices,"different-adapter",physical.Address.ToString()) == null,"missing adapter silently rebound to another interface");
            string fixture = Path.Combine(directory,"network-preferences");
            var main = new MainController(fixture);
            var setChoices = typeof(MainController).GetMethod("SetNetworkChoices",BindingFlags.Instance | BindingFlags.NonPublic);
            setChoices.Invoke(main,new object[] { choices });
            var box = (ComboBox)main.Window.FindName("Adapters");
            Require(box.SelectedItem == physical,"automatic adapter selection");
            box.SelectedItem = vpn; Click(main.Window,"SaveSettings"); main.Window.Close();
            var reopened = new MainController(fixture); box = (ComboBox)reopened.Window.FindName("Adapters");
            Require(box.SelectedItem == null,"missing saved interface selected a different network");
            var moved = new Adapter { Id=vpn.Id,Name="Renamed VPN",Type=NetworkInterfaceType.Tunnel,Address=IPAddress.Parse("100.64.1.67") };
            choices = Adapter.Ordered(new[] { proxy,moved,physical });
            setChoices.Invoke(reopened,new object[] { choices });
            Require(box.SelectedItem == moved && ((TextBlock)reopened.Window.FindName("LocalAddress")).Text == moved.Address.ToString(),
                "saved interface failed to follow DHCP or rename");
            Click(reopened.Window,"AutoNetwork"); setChoices.Invoke(reopened,new object[] { choices });
            Require(box.SelectedItem == physical,"automatic choice did not release the manual selection");
            reopened.Window.Close();
        }

        private static void HomeNetworkPickerCheck(string directory)
        {
            string fixture = Path.Combine(directory,"home-network-picker");
            var ethernet = new Adapter { Id="test-lan",Name="以太网",Type=NetworkInterfaceType.Ethernet,
                HasGateway=true,Address=IPAddress.Parse("192.0.2.20") };
            var vpn = new Adapter { Id="test-vpn",Name="VPN",Type=NetworkInterfaceType.Tunnel,
                Address=IPAddress.Parse("100.64.1.20") };
            var movedVpn = new Adapter { Id=vpn.Id,Name="VPN · 新地址",Type=vpn.Type,
                Address=IPAddress.Parse("100.64.1.21") };
            var choices = Adapter.Ordered(new[] { vpn,ethernet });
            int reads = 0;
            var controller = new MainController(fixture,listAdapters: () => { reads++; return choices; });
            var window = controller.Window;
            var picker = (Button)window.FindName("ChooseNetwork");
            var adapters = (ComboBox)window.FindName("Adapters");
            var address = (TextBlock)window.FindName("LocalAddress");
            var label = (TextBlock)window.FindName("LocalNetworkName");
            try
            {
                ShowForCheck(window);
                Require(address.Text == ethernet.Address.ToString() && label.Text == "自动选网",
                    "the homepage did not show the automatically chosen address");
                int firstReads = reads;
                Click(window,"ChooseNetwork");
                var menu = picker.ContextMenu;
                Require(menu != null,"the address picker has no menu");
                int closed = 0;
                menu.Closed += (s,e) => closed++;
                PumpUntil(() => menu.IsOpen && reads > firstReads && menu.Items.Count == 3,"the address picker did not open");
                Require(((StackPanel)window.FindName("PageConnect")).IsVisible,"the address picker left the connection homepage");
                var items = menu.Items.OfType<MenuItem>().ToArray();
                Require(items.Length == 3 && Equals(items[0].Tag,"auto") && items[0].IsChecked &&
                    items[0].IsEnabled && !items[1].IsChecked && !items[2].IsChecked,
                    "the address picker did not mark its automatic setting");
                var manual = items.Single(item => ReferenceEquals(item.Tag,vpn));
                Require(manual.Header.ToString().Contains(vpn.Address.ToString()),
                    "manual options do not expose their addresses");
                manual.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                menu.IsOpen = false;
                PumpUntil(() => closed == 1,"the address picker did not finish closing after manual selection");
                Require(adapters.SelectedItem == vpn && address.Text == vpn.Address.ToString() && label.Text == vpn.Name,
                    "a manual selection did not update the homepage address");

                choices = Adapter.Ordered(new[] { ethernet,movedVpn });
                var reopened = new MainController(fixture,listAdapters: () => choices).Window;
                try
                {
                    Require(((TextBlock)reopened.FindName("LocalAddress")).Text == movedVpn.Address.ToString(),
                        "manual selection was not saved immediately or failed to follow an address change: " +
                        ((TextBlock)window.FindName("Feedback")).Text);
                }
                finally { reopened.Close(); }
                Click(window,"ChooseNetwork");
                PumpUntil(() => menu.IsOpen && menu.Items.OfType<MenuItem>().Any(item => ReferenceEquals(item.Tag,movedVpn)),
                    "the address picker did not refresh the available addresses");
                items = menu.Items.OfType<MenuItem>().ToArray();
                Require(!items[0].IsChecked && items.Single(item => ReferenceEquals(item.Tag,movedVpn)).IsChecked,
                    "refreshed menu did not mark the saved interface or show its changed address");
                items[0].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                menu.IsOpen = false;
                PumpUntil(() => closed == 2,"the address picker did not finish closing after automatic selection");
                Require(adapters.SelectedItem == ethernet && address.Text == ethernet.Address.ToString() && label.Text == "自动选网",
                    "restoring automatic mode did not restore the recommended address");

                using (var host = new HostService(Vault.GetIdentity(fixture,false),IPAddress.Loopback,0,
                    TestSource(),false,new ExchangeOptions(),true,new TrustedDevices(fixture),AllowOnce))
                {
                    controller.AttachHost(host);
                    try
                    {
                        var invitation = host.Invitation;
                        int sharedReads = reads;
                        Click(window,"ChooseNetwork");
                        PumpUntil(() => menu.IsOpen && menu.Items.OfType<MenuItem>().Any(item => item.Tag == null),
                            "the address picker did not explain the sharing restriction");
                        Require(menu.Items.OfType<MenuItem>().All(item => !item.IsEnabled),
                            "the picker let the receiver change addresses during sharing");
                        menu.IsOpen = false;
                        Require(host.Invitation == invitation && address.Text == invitation.Address.ToString() &&
                            reads == sharedReads && ((Button)window.FindName("Copy")).IsEnabled,
                            "opening the picker during sharing changed the active invite");
                    }
                    finally { Click(window,"Share"); }
                }
            }
            finally
            {
                if (picker.ContextMenu != null) picker.ContextMenu.IsOpen = false;
                window.Close();
            }
        }
    }
}
