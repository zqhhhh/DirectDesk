using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static void VideoPreferencesCheck(string directory)
        {
            string folder = Path.Combine(directory,"legacy-video");
            Vault.Write(Path.Combine(folder,"preferences.bin"),Packet.Make(w => {
                w.Write((byte)1); w.Write(""); w.Write(""); w.Write(""); w.Write((byte)1);
                foreach (bool flag in new[] { true,false,false,true,false,false,false,true }) w.Write(flag);
            }));
            var main = new MainController(folder).Window;
            var profile = (ComboBox)main.FindName("ConnectQuality"); var rate = (ComboBox)main.FindName("ConnectFps");
            Require(profile.SelectedIndex == 1 && (int)rate.SelectedItem == 30,"previous balanced preference was not retained");
            Require(rate.Items.Cast<int>().SequenceEqual(new[] { 30,60 }),"visible frame rate choices");
            rate.SelectedItem = 60; profile.SelectedIndex = 2;
            Require((int)rate.SelectedItem == 60,"changing quality reset frame rate");
            profile.SelectedIndex = 1; main.Close();
            var reopened = new MainController(folder).Window;
            Require(((ComboBox)reopened.FindName("ConnectQuality")).SelectedIndex == 1 &&
                (int)((ComboBox)reopened.FindName("ConnectFps")).SelectedItem == 60,"independent video choices not persisted");
            Require(((CheckBox)reopened.FindName("RdpOnly")).IsChecked == true,"saving video changed an access rule");
            ((RadioButton)reopened.FindName("ModeFiles")).IsChecked = true;
            Require(!((ComboBox)reopened.FindName("ConnectFps")).IsEnabled,"file-only session exposed a frame rate");
            reopened.Close();
        }

        private static void SixFrameRates(string directory)
        {
            var native = new System.Drawing.Size(3840,2160); int tick = 0, encoders = 0;
            var source = new HostSource { Name = "4K test canvas", Available = () => true,
                Frames = quality => {
                    Interlocked.Increment(ref encoders);
                    return new FrameEncoder(quality.SizeFor(native),quality.Jpeg,dib => {
                        using (var tile = dib.View(new Rectangle(0,0,48,48)))
                        using (var paint = Graphics.FromImage(tile))
                            paint.Clear((++tick & 1) == 0 ? Color.SteelBlue : Color.Coral);
                    });
                }
            };
            using (var host = new HostService(Vault.GetIdentity(directory,false),IPAddress.Loopback,0,new[] { source },false,
                new ExchangeOptions(),true,new TrustedDevices(directory),AllowOnce))
            using (var connection = new ViewerConnection(directory))
            {
                connection.OpenVideo(host.Invitation,1,SessionMode.Watch,60);
                Require(connection.IndependentFrameRate && connection.TargetFps == 60 && !connection.CanControl,"initial balanced 60 fps read-only handshake");
                var viewer = new ViewerWindow(connection,host.Invitation,1,() => {});
                ShowForCheck(viewer);
                try
                {
                    var bar = DisplayToolbar(viewer);
                    var profile = bar.Children.OfType<ComboBox>().Single(b => b.ItemsSource == Quality.All);
                    var rate = bar.Children.OfType<ComboBox>().Single(b => b.ItemsSource == Quality.FrameRates);
                    var screen = FindControl<System.Windows.Controls.Image>(viewer);
                    PumpUntil(() => connection.EnhancedFrames && Interlocked.Read(ref connection.Frames) >= 8,"viewer did not warm up");
                    for (int index = 0; index < Quality.All.Length; index++)
                    {
                        int previousRate = (int)rate.SelectedItem;
                        profile.SelectedIndex = index;
                        var expected = Quality.All[index].SizeFor(native);
                        PumpUntil(() => { var bitmap = screen.Source as BitmapSource; return bitmap != null && bitmap.PixelWidth == expected.Width && bitmap.PixelHeight == expected.Height; },"resolution change");
                        Require((int)rate.SelectedItem == previousRate,"live quality switch reset frame rate");
                        int encodersBefore = Volatile.Read(ref encoders);
                        foreach (int fps in Quality.FrameRates)
                        {
                            rate.SelectedItem = fps;
                            PumpUntil(() => connection.TargetFps == fps,"host did not acknowledge live frame rate");
                            long warmup = Interlocked.Read(ref connection.Frames);
                            PumpUntil(() => Interlocked.Read(ref connection.Frames) >= warmup + 8,"frame rate switch did not deliver frames");
                            long start = Interlocked.Read(ref connection.Frames); var clock = Stopwatch.StartNew();
                            PumpUntil(() => clock.ElapsedMilliseconds >= 2000,"video cadence sampling");
                            double measured = (Interlocked.Read(ref connection.Frames) - start) / clock.Elapsed.TotalSeconds;
                            Console.WriteLine("MEASURE  {0}x{1} moving tile via TLS to WPF, target {2}, displayed {3:0.00} fps",expected.Width,expected.Height,fps,measured);
                            Require(measured >= fps * 0.83 && measured <= fps * 1.10,"selected capture cadence");
                            Require(Volatile.Read(ref encoders) == encodersBefore,"frame rate switch rebuilt the encoder");
                        }
                    }
                }
                finally { viewer.Close(); }
            }
        }
    }
}
