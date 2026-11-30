using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static void ViewerKeyboardCheck()
        {
            var packets = new List<int>(); var intents = new List<bool>();
            var keys = new ViewerKeyboard((vk,down,ext) => packets.Add(vk | (down ? 256 : 0) | (ext ? 512 : 0)), intents.Add);
            Require(!keys.Physical(0x43,true,false,ModifierKeys.Control,false), "modifier from another window reached the peer");
            keys.Physical(0xA2,true,false,ModifierKeys.Control,false);
            keys.Physical(0x43,true,false,ModifierKeys.Control,false); keys.Physical(0x43,true,false,ModifierKeys.Control,true);
            keys.Physical(0x43,false,false,ModifierKeys.Control,false); keys.Physical(0xA2,false,false,ModifierKeys.None,false);
            Require(intents.SequenceEqual(new[] { true }) && packets.SequenceEqual(new[] { 0x1A2,0x143,0x143,0x43,0xA2 }), "physical copy or repeat routing");
            keys.RemoteShortcuts = false; packets.Clear();
            Require(!keys.Physical(0xA2,true,false,ModifierKeys.Control,false) &&
                !keys.Physical(0x56,true,false,ModifierKeys.Control,false) && !keys.Physical(0x56,false,false,ModifierKeys.None,false), "local shortcuts escaped");
            keys.Physical(0x41,true,false,ModifierKeys.None,false); keys.Reset();
            Require(!keys.Physical(0x41,true,false,ModifierKeys.None,true) && !keys.Physical(0x41,false,false,ModifierKeys.None,false), "orphaned repeat or release after focus change");
            keys.Explicit(new byte[] { 0x5B,0x44 });
            Require(packets.SequenceEqual(new[] { 0x141,0x35B,0x144,0x44,0x25B }), "deliberate remote command in local mode");
        }
        private sealed class KeyboardSink : IRemoteInput
        {
            private readonly HashSet<byte> down = new HashSet<byte>();
            private readonly List<string> strokes = new List<string>();
            private int altDrag;
            public void Key(byte key,bool press,bool extended)
            {
                lock (down)
                {
                    if (press) { down.Add(key); strokes.Add(Signature(down)); } else down.Remove(key);
                }
            }
            internal bool Saw(byte[] keys) { lock (down) return strokes.Contains(Signature(keys)) && down.Count == 0; }
            internal int Count { get { lock (down) return strokes.Count; } }
            internal string Summary { get { lock (down) return string.Join(" / ",strokes) + " held " + Signature(down); } }
            internal bool Released { get { lock (down) return down.Count == 0; } }
            private static string Signature(IEnumerable<byte> keys) { return string.Join(",",keys.OrderBy(v => v)); }
            internal void Clear() { lock (down) { strokes.Clear(); altDrag = 0; } }
            internal bool SawAltDrag { get { lock (down) return altDrag == 3; } }
            public void Release() { lock (down) down.Clear(); }
            public void Text(string text) { }
            public bool Pointer(PointerAction p, ushort x, ushort y, int wheel)
            {
                lock (down)
                {
                    if (!down.Contains(0xA4)) return true;
                    if (p == PointerAction.LeftDown) altDrag = 1;
                    else if (p == PointerAction.Move && altDrag == 1) altDrag = 2;
                    else if (p == PointerAction.LeftUp && altDrag == 2) altDrag = 3;
                    return true;
                }
            }
        }
        private static void ViewerForegroundKeyboardCheck(string directory)
        {
            KeyboardDesktop.Run((name, ready, go) => {
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                Ui.InstallTheme();
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
                var sink = new KeyboardSink();
                var sources = TestSource(); sources[0].Input = () => sink;
                var home = Path.Combine(directory, "keyboard-host");
                using (var host = new HostService(Vault.GetIdentity(home,false),IPAddress.Loopback,0,sources,true,
                    new ExchangeOptions { Directory = Path.Combine(home,"shared") },true,new TrustedDevices(home),AllowOnce))
                using (var peer = new ViewerConnection(Path.Combine(directory,"keyboard-viewer")))
                {
                    peer.OpenMode(host.Invitation,0,SessionMode.Desktop);
                    var localText = new TextBox(); var password = new PasswordBox(); var localPanel = new StackPanel();
                    localPanel.Children.Add(localText); localPanel.Children.Add(password);
                    var local = new Window { Width = 330, Height = 140, Title = "DirectDesk keyboard test", Content = localPanel };
                    InputMethod.SetIsInputMethodEnabled(localPanel,false);
                    var viewer = new ViewerWindow(peer,host.Invitation,0,() => { },new LocalTextCopy(() => 0,_ => { }));
                    local.Show(); viewer.Show();
                    try
                    {
                        var canvas = (Border)((FrameworkElement)FindControl<System.Windows.Controls.Image>(viewer).Parent).Parent;
                        var toolbar = DisplayToolbar(viewer);
                        var target = toolbar.Children.OfType<Button>().Single(b => b.Content.ToString().StartsWith("快捷键"));
                        var control = toolbar.Children.OfType<CheckBox>().Single();
                        PumpUntil(() => Interlocked.Read(ref peer.Frames) > 0, "remote fixture sent no frame");
                        var hwnd = new WindowInteropHelper(viewer).Handle; var localHwnd = new WindowInteropHelper(local).Handle;
                        ready.Set(); Require(go.Wait(10000), "private input desktop was not activated");
                        KeyboardDesktop.Focus(local, localText, name);
                        KeyboardDesktop.Focus(viewer, canvas, name);
                        PumpUntil(() => viewer.SystemShortcutsActive, "foreground hook was not installed for the active remote canvas");
                        var source = HwndSource.FromHwnd(hwnd);
                        int localHotkeys = 0;
                        HwndSourceHook canary = delegate(IntPtr h,int msg,IntPtr w,IntPtr l,ref bool handled) {
                            if (msg == 0x312 && (w.ToInt32() == 0xDD1 || w.ToInt32() == 0xDD2)) { localHotkeys++; handled = true; }
                            return IntPtr.Zero;
                        };
                        source.AddHook(canary);
                        bool registeredD = KeyboardDesktop.RegisterHotKey(hwnd,0xDD1,8,0x44);
                        bool registeredE = KeyboardDesktop.RegisterHotKey(hwnd,0xDD2,8,0x45);
                        try
                        {
                            var combos = new[] {
                                new byte[]{0xA4,0x09}, new byte[]{0xA4,0xA0,0x09}, new byte[]{0x5B,0x44}, new byte[]{0x5B,0x45},
                                new byte[]{0xA2,0x43}, new byte[]{0xA2,0x56}, new byte[]{0xA2,0x5A}, new byte[]{0xA2,0x53},
                                new byte[]{0xA2,0xA4,0x5A}, new byte[]{0xA4,0x41}, new byte[]{0xA2,0xA5,0x51},
                                new byte[]{0x5B,0x52}, new byte[]{0xA4,0x73}, new byte[]{0xA2,0xA0,0x1B}, new byte[]{0x5B,0x09},
                                new byte[]{0x5B,0x25}, new byte[]{0x5B,0x26}, new byte[]{0x5B,0x27}, new byte[]{0x5B,0x28}
                            };
                            foreach (var chord in combos)
                            {
                                sink.Clear(); KeyboardDesktop.Chord(name,hwnd,chord);
                                PumpUntil(() => sink.Saw(chord), "actual key gesture failed " + string.Join(",",chord) + " seen " + sink.Summary +
                                    " installed " + viewer.SystemShortcutsActive + " foreground " + (KeyboardDesktop.Foreground == hwnd));
                                Require(KeyboardDesktop.Foreground == hwnd && localHotkeys == 0, "remote gesture operated on a local window");
                            }
                            sink.Clear();
                            KeyboardDesktop.WithAlt(name,hwnd,() => {
                                viewer.ForwardPointer(PointerAction.LeftDown,14000,12000,0);
                                viewer.ForwardPointer(PointerAction.Move,14010,12010,0);
                                viewer.ForwardPointer(PointerAction.LeftUp,14010,12010,0);
                                PumpUntil(() => sink.SawAltDrag, "Alt was missing from an editor drag");
                                KeyboardDesktop.Chord(name,hwnd,0x09); KeyboardDesktop.Chord(name,hwnd,0x09);
                            });
                            PumpUntil(() => sink.Released, "held Alt did not release after repeated task switching");
                            target.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Require(target.ContextMenu.IsOpen, "shortcut menu did not open");
                            int count = sink.Count; KeyboardDesktop.Chord(name,hwnd,0x28); KeyboardDesktop.Chord(name,hwnd,0x1B);
                            Require(sink.Count == count, "local menu keys reached the remote");
                            KeyboardDesktop.Focus(viewer, canvas, name);
                            KeyboardDesktop.Chord(name,hwnd,0xA2,0xA4,0x24);
                            Require(target.Content.ToString().Contains("本机"), "foreground escape did not release keyboard ownership");
                            KeyboardDesktop.Focus(viewer, canvas, name); sink.Clear(); KeyboardDesktop.Chord(name,hwnd,0xA2,0x53);
                            Require(sink.Count == 0, "physical local shortcut was also sent remotely");
                            if (registeredD) { KeyboardDesktop.Chord(name,hwnd,0x5B,0x44); PumpUntil(() => localHotkeys == 1,"local Win+D was not restored"); }
                            KeyboardDesktop.Chord(name,hwnd,0xA4,0x09);
                            PumpUntil(() => KeyboardDesktop.Foreground == localHwnd, "local Alt+Tab did not return to the other private window");
                            Require(sink.Count == 0, "local Alt+Tab also reached the remote");
                            KeyboardDesktop.Focus(local,localText,name); KeyboardDesktop.Chord(name,localHwnd,0x51);
                            KeyboardDesktop.Focus(local,password,name); KeyboardDesktop.Chord(name,localHwnd,0x58);
                            Require(localText.Text.Length == 1 && password.Password.Length == 1 && sink.Count == 0, "local input or password focus leaked");
                            var remote = target.ContextMenu.Items.OfType<MenuItem>().First();
                            KeyboardDesktop.Focus(viewer, target, name); remote.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                            KeyboardDesktop.Focus(viewer, canvas, name);
                            KeyboardDesktop.Chord(name,hwnd,0xA2,0x7A); Require(viewer.WindowStyle == WindowStyle.None && sink.Released, "F11 or key release failed");
                            control.IsChecked = false; sink.Clear(); KeyboardDesktop.Chord(name,hwnd,0x41); Require(sink.Count == 0, "disabled control forwarded input");
                            Console.WriteLine("PASS  physical Alt+Tab/Shift+Tab/F4, Win+D/E/R/Tab/arrows, Ctrl+Shift+Esc, Ctrl+C/V/Z/S, Ctrl+Alt+Z, Alt+A, right Alt and Alt+drag; local canaries D=" +
                                registeredD + " E=" + registeredE + "; actual local task switch, editor/password, escape, F11 and released control");
                        }
                        finally
                        {
                            if (registeredD) KeyboardDesktop.UnregisterHotKey(hwnd,0xDD1);
                            if (registeredE) KeyboardDesktop.UnregisterHotKey(hwnd,0xDD2);
                            source.RemoveHook(canary);
                        }
                    }
                    finally { viewer.Close(); local.Close(); }
                }
                app.Shutdown();
            });
        }
        private static class KeyboardDesktop
        {
            [DllImport("user32.dll", CharSet=CharSet.Unicode,SetLastError=true)] private static extern IntPtr CreateDesktopW(string name,IntPtr device,IntPtr mode,uint flags,uint rights,IntPtr security);
            [DllImport("user32.dll",SetLastError=true)] private static extern IntPtr OpenInputDesktop(uint flags,bool inherit,uint rights);
            [DllImport("user32.dll",SetLastError=true)] private static extern bool SetThreadDesktop(IntPtr desktop);
            [DllImport("user32.dll",SetLastError=true)] private static extern bool SwitchDesktop(IntPtr desktop);
            [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
            [DllImport("user32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern bool GetUserObjectInformationW(IntPtr obj,int index,StringBuilder name,int capacity,out int length);
            [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
            [DllImport("user32.dll")] internal static extern bool RegisterHotKey(IntPtr hwnd,int id,uint mods,uint key);
            [DllImport("user32.dll")] internal static extern bool UnregisterHotKey(IntPtr hwnd,int id);
            internal static IntPtr Foreground { get { return GetForegroundWindow(); } }
            private static void Check(bool pass) { if (!pass) throw new Win32Exception(Marshal.GetLastWin32Error()); }
            private static string Name(IntPtr desktop)
            {
                var name = new StringBuilder(180); int size;
                Check(GetUserObjectInformationW(desktop,2,name,name.Capacity * 2,out size)); return name.ToString();
            }
            private static bool IsInput(string name)
            {
                var input = OpenInputDesktop(0,false,1);
                if (input == IntPtr.Zero) return false;
                try { return Name(input) == name; } finally { CloseDesktop(input); }
            }
            internal static void Run(Action<string,ManualResetEventSlim,ManualResetEventSlim> test)
            {
                Require(Application.Current == null, "launch the foreground keyboard fixture in a fresh process");
                IntPtr original = OpenInputDesktop(0,false,0x101); Check(original != IntPtr.Zero);
                string name = "DirectDeskKeyTest-" + Guid.NewGuid().ToString("N"); IntPtr desktop = IntPtr.Zero; bool switched = false;
                try
                {
                    Require(Name(original).Equals("Default",StringComparison.OrdinalIgnoreCase), "an unlocked default desktop is required");
                    desktop = CreateDesktopW(name,IntPtr.Zero,IntPtr.Zero,0,0x000F01FF,IntPtr.Zero); Check(desktop != IntPtr.Zero);
                    using (var ready = new ManualResetEventSlim()) using (var go = new ManualResetEventSlim())
                    {
                        Exception error = null;
                        var worker = new Thread(() => {
                            try { Check(SetThreadDesktop(desktop)); test(name,ready,go); }
                            catch (Exception ex) { error = ex; ready.Set(); }
                        }) { IsBackground = true };
                        worker.SetApartmentState(ApartmentState.STA); worker.Start();
                        Require(ready.Wait(15000), "private desktop windows did not start");
                        if (error != null) throw new InvalidOperationException("private keyboard fixture initialization",error);
                        Check(SwitchDesktop(desktop)); switched = true;
                        Require(IsInput(name), "Windows did not switch to the isolated input desktop"); go.Set();
                        Require(worker.Join(18000), "private keyboard test exceeded its deadline");
                        if (error != null) throw new InvalidOperationException("private keyboard fixture",error);
                    }
                }
                finally
                {
                    if (switched && IsInput(name)) Check(SwitchDesktop(original));
                    if (desktop != IntPtr.Zero) CloseDesktop(desktop); CloseDesktop(original);
                }
            }
            internal static void Focus(Window window, UIElement control, string name)
            {
                Require(IsInput(name), "fixture is not the input desktop");
                window.Activate(); control.Focus();
                var hwnd = new WindowInteropHelper(window).Handle;
                PumpUntil(() => Foreground == hwnd && control.IsKeyboardFocused, "private fixture did not receive foreground focus");
            }
            internal static void Chord(string name, IntPtr expected, params byte[] keys)
            {
                var pressed = new Stack<byte>();
                try
                {
                    foreach (byte key in keys)
                    {
                        Require(IsInput(name) && Foreground == expected, "foreground changed before a fixture key-down");
                        Inject(key,true); pressed.Push(key); Pump();
                    }
                }
                finally
                {
                    while (pressed.Count > 0 && IsInput(name)) { Inject(pressed.Pop(),false); Pump(); }
                }
            }
            internal static void WithAlt(string name,IntPtr expected,Action work)
            {
                Require(IsInput(name) && Foreground == expected, "foreground changed before private Alt gesture");
                Inject(0xA4,true);
                try { Pump(); work(); }
                finally { if (IsInput(name)) { Inject(0xA4,false); Pump(); } }
            }
            private static void Inject(byte key,bool down)
            {
                var stroke = new Native.Input { Type = 1, Data = new Native.InputData { Key = new Native.KeyData {
                    Key = key, Flags = (down ? 0u : 2u) | (ViewerKeyboard.Extended(key) ? 1u : 0u), Extra = new UIntPtr(0x44447473) } } };
                Check(Native.SendInput(1,new[] { stroke },Marshal.SizeOf(typeof(Native.Input))) == 1);
            }
            private static void Pump()
            {
                var frame = new DispatcherFrame(); var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(24) };
                timer.Tick += (s,e) => frame.Continue = false; timer.Start(); Dispatcher.PushFrame(frame); timer.Stop();
            }
        }
    }
}
