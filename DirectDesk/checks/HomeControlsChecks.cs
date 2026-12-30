using System;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static void UnifiedConnectionHomeCheck(Window window)
        {
            bool nativeEngine = NativeRustDeskEngine.IsBundled;
            var home = (StackPanel)window.FindName("PageConnect");
            var receiver = (Expander)window.FindName("RustReceive");
            var openReceiver = (Button)window.FindName("RustOpen");
            var receiverGuide = (Button)window.FindName("RustGuide");
            Require(window.FindName("NavRust") == null && window.FindName("PageRust") == null,
                "cross-network setup still occupies a separate navigation page");
            Require(receiver != null && openReceiver != null && receiverGuide != null &&
                Parents(receiver).Contains(home) && Parents(openReceiver).Contains(receiver) && Parents(receiverGuide).Contains(receiver),
                "incoming cross-network setup and help are missing from the connection page");
            if (nativeEngine) Require(openReceiver.Visibility == Visibility.Collapsed,
                "native cross-network setup still exposes the stock client window");
            var toggleReceiver = (Button)window.FindName("RustToggle");
            var receiverId = (TextBlock)window.FindName("RustDeviceId");
            var receiverState = (TextBlock)window.FindName("RustReceiveState");
            var copyReceiverId = (Button)window.FindName("RustCopyId");
            var revealReceiverPassword = (Button)window.FindName("RustShowPassword");
            var receiverPasswordRow = (StackPanel)window.FindName("RustPasswordRow");
            var receiverPassword = (TextBlock)window.FindName("RustPassword");
            Require(new FrameworkElement[] { toggleReceiver,receiverId,receiverState,copyReceiverId,revealReceiverPassword }
                .All(control => control != null && Parents(control).Contains(receiver)),
                "the home receiver card does not own its state, controls and ID");
            receiver.IsExpanded = true;
            Require(toggleReceiver.IsEnabled && receiverId.Text == "—" && receiverState.Text == "异地接收已关闭" &&
                !copyReceiverId.IsEnabled && !revealReceiverPassword.IsEnabled &&
                receiverPasswordRow.Visibility == Visibility.Collapsed && receiverPassword.Text.Length == 0,
                "opening the home receiver card enabled or exposed credentials before explicit opt-in");
            receiver.IsExpanded = false;

            var target = (TextBox)window.FindName("Invite");
            var password = (PasswordBox)window.FindName("RemotePassword");
            var directPair = (StackPanel)window.FindName("PairInput");
            var modeHelp = (TextBlock)window.FindName("ModeHelp");
            var relayActions = (FrameworkElement)window.FindName("RustConnectionActions");
            var retryRelay = (Button)window.FindName("RustRetryRelay");
            var troubleshoot = (Expander)window.FindName("RustTroubleshoot");
            var quality = (ComboBox)window.FindName("ConnectQuality");
            var fps = (ComboBox)window.FindName("ConnectFps");
            var desktop = (RadioButton)window.FindName("ModeDesktop");
            var files = (RadioButton)window.FindName("ModeFiles");
            var watch = (RadioButton)window.FindName("ModeWatch");

            target.Text = "AaBcd234";
            Click(window,"Connect");
            Require(directPair.Visibility == Visibility.Visible && password.Password == "AaBcd234",
                "a standalone LAN password did not wait for an address");
            var data = new DataObject(DataFormats.UnicodeText,"１２３\t４５６\u202f７８９");
            target.RaiseEvent(new DataObjectPastingEventArgs(data,false,DataFormats.UnicodeText));
            Require(target.Text == "123456789" && directPair.Visibility == Visibility.Collapsed && password.Password.Length == 0 &&
                relayActions.Visibility == Visibility.Visible && retryRelay.IsEnabled && troubleshoot.Visibility == Visibility.Visible &&
                quality.IsEnabled==nativeEngine && fps.IsEnabled==nativeEngine && modeHelp.Text.Contains(nativeEngine ? "直连桌面" : "RustDesk"),
                "numeric ID did not switch the shared input to cross-network mode");

            files.IsChecked = true;
            if (nativeEngine) Require(files.IsChecked == true && relayActions.Visibility == Visibility.Collapsed &&
                modeHelp.Text.Contains("请选择远程控制"), "native file selection could retry as remote control");
            else Require(files.IsChecked == true && retryRelay.IsEnabled && modeHelp.Text.Contains("RustDesk"),
                "the legacy cross-network route no longer supports file transfer");
            watch.IsChecked = true;
            Require(watch.IsChecked == true &&
                (!retryRelay.IsEnabled || retryRelay.Visibility == Visibility.Collapsed || relayActions.Visibility == Visibility.Collapsed),
                "view-only mode could silently retry as remote control");

            target.Text = "192.0.2.42";
            Require(directPair.Visibility == Visibility.Visible && password.Password.Length == 0 &&
                relayActions.Visibility == Visibility.Collapsed && troubleshoot.Visibility == Visibility.Collapsed &&
                quality.IsEnabled && fps.IsEnabled,
                "switching back to a LAN address did not restore direct connection controls");
            target.Clear();
            desktop.IsChecked = true;
        }

        private static System.Collections.Generic.IEnumerable<DependencyObject> Parents(DependencyObject control)
        {
            for (var parent = LogicalTreeHelper.GetParent(control); parent != null; parent = LogicalTreeHelper.GetParent(parent))
                yield return parent;
        }

        private static void HomeInputLayout(Window window)
        {
            var root = (FrameworkElement)window.Content;
            var input = (TextBox)window.FindName("Invite");
            var hint = (TextBlock)window.FindName("InviteHint");
            var star = (Button)window.FindName("ChooseFavorite");
            string invitation = new Link(IPAddress.Parse("192.0.2.42"),Link.DefaultPort,new byte[32],new byte[32]).Encode();
            foreach (int width in new[] { 706,930 })
            {
                input.Clear();
                root.Measure(new Size(width,640)); root.Arrange(new Rect(0,0,width,640)); root.UpdateLayout();
                Require(hint.Visibility == Visibility.Visible && hint.ActualHeight >= 14,"empty connection hint is clipped");
                foreach (string text in new[] { "192.0.2.42","123 456 789",invitation })
                {
                    input.Text = text; root.UpdateLayout();
                    var scroller = (ScrollViewer)input.Template.FindName("PART_ContentHost",input);
                    var viewport = (FrameworkElement)scroller.Template.FindName("PART_ScrollContentPresenter",scroller);
                    Point starStart = star.TranslatePoint(new Point(),input);
                    var recent=(Button)window.FindName("ChooseRecent");
                    Point arrowStart=recent.TranslatePoint(new Point(),input);
                    Require(recent.ActualWidth>=26 && starStart.X+star.ActualWidth<=arrowStart.X &&
                        arrowStart.X+recent.ActualWidth<=input.ActualWidth && arrowStart.Y>=0 &&
                        arrowStart.Y+recent.ActualHeight<=input.ActualHeight,"recent arrow overlaps favorite or spills out of input");
                    Require(hint.Visibility == Visibility.Collapsed && viewport.ActualHeight >= 19,"typed connection text is clipped");
                    Require(viewport.TranslatePoint(new Point(viewport.ActualWidth,0),input).X <= starStart.X,"text viewport overlaps favorite star");
                    foreach (double scale in new[] { 1.0,1.25,1.5 })
                        Require(VisibleGlyphRows(input,scale) >= 8 * scale,"typed connection text did not render at " + scale);
                    if (text == invitation)
                    {
                        input.CaretIndex = text.Length; input.ScrollToHorizontalOffset(scroller.ScrollableWidth); root.UpdateLayout();
                        Rect tail = input.GetRectFromCharacterIndex(text.Length - 1,true);
                        Require(scroller.HorizontalOffset > 0 && !tail.IsEmpty && tail.Right <= starStart.X && tail.Left > 0,"end of long invitation cannot be read");
                        input.CaretIndex = 0; input.ScrollToHorizontalOffset(0); root.UpdateLayout();
                        Require(input.GetRectFromCharacterIndex(0).Left >= 0,"start of long invitation cannot be read");
                    }
                }
            }
            input.Clear();
        }
        private static int VisibleGlyphRows(TextBox input,double scale)
        {
            int width = (int)Math.Ceiling(input.ActualWidth * scale), height = (int)Math.Ceiling(input.ActualHeight * scale);
            var bitmap = new RenderTargetBitmap(width,height,96*scale,96*scale,PixelFormats.Pbgra32);
            var visual = new DrawingVisual();
            using (var drawing = visual.RenderOpen())
                drawing.DrawRectangle(new VisualBrush(input),null,new Rect(0,0,input.ActualWidth,input.ActualHeight));
            bitmap.Render(visual); var pixels = new byte[width * height * 4]; bitmap.CopyPixels(pixels,width*4,0);
            int rows = 0;
            for (int y = 2; y < height-2; y++)
                for (int x = (int)(12*scale); x < Math.Min(width-4,(int)(112*scale)); x++)
                {
                    int at = (y*width+x)*4;
                    if (pixels[at] > 135 && pixels[at+1] > 135 && pixels[at+2] > 135) { rows++; break; }
                }
            return rows;
        }
        private static void InlinePasswordCheck(MainController controller,HostService fixture)
        {
            var window = controller.Window;
            var eye = (Button)window.FindName("ShowPassword"); var copy = (Button)window.FindName("CopyPassword");
            var visibleText = (Button)window.FindName("CopyVisiblePassword");
            var value = (TextBlock)window.FindName("PasswordValue"); var mask = (TextBlock)window.FindName("PasswordMask");
            var temporary = (CheckBox)window.FindName("Temporary");
            // Use the existing loopback fixture so the test never starts a listener on a real adapter.
            var host = typeof(MainController).GetField("host",BindingFlags.Instance | BindingFlags.NonPublic);
            host.SetValue(controller,fixture);
            try
            {
                temporary.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Require(eye.IsEnabled && copy.IsEnabled && copy.Visibility==Visibility.Visible && mask.Visibility == Visibility.Visible && value.Text == "","initial password mask or copy button");
                int windows = Application.Current.Windows.Count; Click(window,"ShowPassword");
                Require(value.Text == fixture.Quick(false).Code && copy.Visibility == Visibility.Visible && mask.Visibility == Visibility.Collapsed &&
                    AutomationProperties.GetName(eye) == "隐藏密码" && Application.Current.Windows.Count == windows,"password eye did not reveal inline");
                Click(window,"ShowPassword"); Require(value.Text == "" && visibleText.Visibility == Visibility.Collapsed && copy.IsEnabled,"password eye kept plaintext or hid the copy action");
                Click(window,"Renew"); Require(value.Text=="" && mask.Visibility==Visibility.Visible,"refresh exposed a hidden password");
                Click(window,"ShowPassword"); string previous=value.Text; Click(window,"Renew");
                Require(value.Text!=previous && value.Text==fixture.Quick(false).Code && mask.Visibility==Visibility.Collapsed,"visible refresh did not update inline");
                Click(window,"NavDevices"); Click(window,"NavConnect");
                Require(value.Text == "" && mask.Visibility == Visibility.Visible,"password remained visible on navigation");
                Click(window,"ShowPassword");
            }
            finally { host.SetValue(controller,null); temporary.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
            Require(value.Text == "" && !eye.IsEnabled && !copy.IsEnabled && visibleText.Visibility == Visibility.Collapsed,"stopped host retained an available temporary password");
        }
        private static void FavoriteStarCheck(Window window,string directory)
        {
            var input = (TextBox)window.FindName("Invite"); var star = (Button)window.FindName("ChooseFavorite");
            var icon = (System.Windows.Shapes.Path)window.FindName("FavoriteStar");
            var saved = (ListBox)window.FindName("Saved");
            Click(window,"NavDevices"); ((TextBox)window.FindName("DeviceSearch")).Text = "previous search";
            ((RadioButton)window.FindName("TrustedTab")).IsChecked = true; Click(window,"NavConnect");
            input.Text = "192.0.2.42"; Click(window,"ChooseFavorite");
            Require(AutomationProperties.GetName(star) == "移除收藏" && saved.Items.Cast<SavedDevice>().Any(d => d.Code == input.Text),"offline address was not added immediately");
            Click(window,"NavDevices");
            Require(((Border)window.FindName("FavoritePanel")).IsVisible && ((SavedDevice)saved.SelectedItem).Code == "192.0.2.42","new favorite hidden by previous tab or filter");
            Click(window,"WatchSaved");
            Require(((RadioButton)window.FindName("ModeWatch")).IsChecked == true && ((StackPanel)window.FindName("PairInput")).IsVisible &&
                ((Button)window.FindName("Connect")).IsEnabled,"opening a plain address did not wait for its password");
            input.Text = "192.0.2.43"; Require(AutomationProperties.GetName(star) == "收藏这台设备","different address was incorrectly marked");
            var sample = new Link(IPAddress.Parse("192.0.2.44"),45123,Random(32),Random(32)); input.Text = sample.Encode();
            Click(window,"ChooseFavorite");
            Require(saved.Items.Cast<SavedDevice>().Any(d => d.Code == sample.Encode() && d.Caption.Contains("192.0.2.44:45123") && !d.Caption.Contains("DD1-")),"offline invitation missing or leaked into caption");
            input.Text = "123 456 789"; Click(window,"ChooseFavorite");
            Require(AutomationProperties.GetName(star) == "移除收藏" && icon.Fill == Ui.Brush("AmberBrush"),"digital ID favorite not saved");
            var reopened = new MainController(directory).Window;
            Click(reopened,"NavDevices");
            var afterRestart = ((ListBox)reopened.FindName("Saved")).Items.Cast<SavedDevice>().ToArray();
            Require(afterRestart.Any(d => d.Code == "192.0.2.42") && afterRestart.Any(d => d.Code == sample.Encode()) &&
                afterRestart.Any(d => d.Code == "123456789"),"offline favorites did not survive reopening");
            reopened.Close();
            input.Clear(); Click(window,"ChooseFavorite"); var menu = star.ContextMenu;
            PumpUntil(() => menu.Items.OfType<MenuItem>().Any(i => i.Header.ToString().Contains("123456789")),"star did not list saved devices");
            var item = menu.Items.OfType<MenuItem>().Single(i => i.Header.ToString().Contains("123456789"));
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); menu.IsOpen = false;
            Require(input.Text == "123456789" && AutomationProperties.GetName(star) == "移除收藏","favorite selection did not fill address");
            Click(window,"ChooseFavorite"); Require(icon.Fill == Brushes.Transparent && !saved.Items.Cast<SavedDevice>().Any(d => d.Code == "123456789"),"removed favorite still shown");
            input.Text = sample.Encode(); Click(window,"ChooseFavorite");
            input.Text = "192.0.2.42"; Click(window,"ChooseFavorite");
            input.Clear();
        }
        private static void ClipboardRetryCheck()
        {
            var busy = new COMException("fixture",unchecked((int)0x800401D0));
            int attempts = 0;
            var success = Ui.WithClipboardRetry(() => { if (++attempts < 3) throw busy; return "fixture"; });
            PumpUntil(() => success.IsCompleted,"clipboard retry stalled");
            Require(success.Result == "fixture" && attempts == 3,"clipboard did not recover");
            attempts = 0;
            var exhausted = Ui.WithClipboardRetry<string>(() => { attempts++; throw busy; });
            PumpUntil(() => exhausted.IsCompleted,"clipboard retry did not terminate");
            Require(exhausted.IsFaulted && attempts == 4 && Ui.Error(exhausted.Exception).Contains("占用"),"clipboard busy feedback");
            attempts = 0;
            var other = Ui.WithClipboardRetry<string>(() => { attempts++; throw new InvalidOperationException("no text"); });
            Require(other.IsFaulted && attempts == 1 && Ui.Error(other.Exception) == "no text","retried an unrelated clipboard error");
        }
    }
}
