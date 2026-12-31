using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DirectDesk
{
    internal sealed partial class ViewerWindow
    {
        private readonly Button shortcutTarget = Ui.Button("快捷键 · 远端  ▾");
        private readonly ContextMenu keyboardMenu = new ContextMenu();
        private readonly List<MenuItem> remoteCommands = new List<MenuItem>();
        private ViewerKeyboard keyboard;
        private ViewerSystemKeys systemKeys;
        private MenuItem remoteChoice, localChoice;
        private volatile bool sessionLocked;
        internal bool SystemShortcutsActive { get { return systemKeys != null && systemKeys.Installed; } }

        private bool CanvasFocused()
        {
            if (closing || sessionLocked || !IsEnabled) return false;
            if (secondDisplayWindow != null && secondDisplayWindow.IsActive && secondDisplayWindow.IsEnabled)
                return secondDisplaySurface != null && secondDisplaySurface.IsKeyboardFocused && HasDisplayPixels(secondDisplaySurface);
            return IsActive && surface.IsKeyboardFocused && HasDisplayPixels(surface) && !actions.IsOpen && !keyboardMenu.IsOpen &&
                !profiles.IsDropDownOpen && !rates.IsDropDownOpen && !zoom.IsDropDownOpen && !monitors.IsDropDownOpen;
        }
        private void RefreshKeyboardCapture()
        {
            if (systemKeys == null) return;
            if (!keyboard.RemoteShortcuts || !InputAllowed || !CanvasFocused()) { systemKeys.Disable(); return; }
            var target = secondDisplayWindow != null && secondDisplayWindow.IsActive ? secondDisplayWindow : this;
            if (!systemKeys.Enable(new WindowInteropHelper(target).Handle))
                Say("Windows 未启用此窗口的系统组合键，可打开「快捷键」发送。");
        }
        private void EndCanvasInput()
        {
            systemKeys.Disable(); ReleaseAll();
        }
        private void SessionKeyboardChanged(object sender, SessionSwitchEventArgs e)
        {
            switch (e.Reason)
            {
                case SessionSwitchReason.SessionLock: case SessionSwitchReason.SessionLogoff:
                case SessionSwitchReason.ConsoleDisconnect: case SessionSwitchReason.RemoteDisconnect:
                    sessionLocked = true;
                    if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() => { if (!closing) EndCanvasInput(); }));
                    break;
                case SessionSwitchReason.SessionUnlock: case SessionSwitchReason.ConsoleConnect: case SessionSwitchReason.RemoteConnect:
                    sessionLocked = false;
                    Post(RefreshKeyboardCapture);
                    break;
            }
        }
        private void BuildKeyboardMenu(Panel bar)
        {
            keyboard = new ViewerKeyboard((k, down, ext) =>
                session.Queue(Kind.Key, new[] { k, (byte)(down ? 1 : 0), (byte)(ext ? 1 : 0) }), files=>ArmRemoteCopy(files,true), RequestPaste);
            systemKeys = new ViewerSystemKeys(() => InputAllowed && keyboard.RemoteShortcuts && CanvasFocused(), keyboard.SystemKey);
            if (!session.CanControl) return;
            AutomationProperties.SetName(surface, "远端画面");
            AutomationProperties.SetName(shortcutTarget, "快捷键作用范围和远端组合键");
            shortcutTarget.ToolTip = "点击画面后使用快捷键。允许交换剪贴板时，Ctrl+V 可粘贴本机文字。Ctrl+Alt+Home 交回本机，F11 切换全屏。";
            bar.Children.Add(shortcutTarget);
            keyboardMenu.Style = (Style)FindResource("ToolMenu");
            shortcutTarget.ContextMenu = keyboardMenu;
            shortcutTarget.Click += (s,e) => {
                keyboardMenu.PlacementTarget = shortcutTarget; keyboardMenu.Placement = PlacementMode.Bottom; keyboardMenu.IsOpen = true;
            };
            remoteChoice = KeyboardItem("交给远端", () => SetKeyboardTarget(true));
            localChoice = KeyboardItem("保留在本机", () => SetKeyboardTarget(false));
            remoteChoice.IsCheckable = localChoice.IsCheckable = true;
            remoteChoice.ToolTip = "在画面中直接按 Ctrl 编辑键、Alt+Tab、Alt+F4、Win+D/E/R、Win+方向键或 Ctrl+Shift+Esc，可操作远端。Ctrl+Alt+Home 交回本机。";
            localChoice.ToolTip = "Ctrl、Alt、Win 快捷键由本机处理，画面仍接收普通输入。Ctrl+Alt+Home 可随时切回。";
            UpdateKeyboardChoice();
            keyboardMenu.Items.Add(new Separator { Margin = new Thickness(6,3,6,3) });
            Shortcut("远端复制", "Ctrl+C", 0xA2, 0x43);
            if(session.CanClipboard)
            {
                var paste=KeyboardItem("粘贴本机文字到远端",PasteLocalText);
                paste.ToolTip="粘贴本机复制的普通文字。不会传送带私密标记的内容或连接邀请。";
                FormatShortcut(paste,"粘贴本机文字到远端","Ctrl+V");
                var remotePaste=KeyboardItem("仅粘贴远端已有内容",()=>{
                    ClosePasteMenus();
                    if(!InputAllowed) return;
                    ReleaseAll(); keyboard.Explicit(new byte[]{0xA2,0x56});
                });
                remotePaste.ToolTip="不读取本机剪贴板，只发送远端粘贴按键。";
                remoteCommands.Add(remotePaste);
            }
            else Shortcut("远端粘贴", "Ctrl+V", 0xA2, 0x56);
            Shortcut("远端撤销", "Ctrl+Z", 0xA2, 0x5A);
            Shortcut("远端保存", "Ctrl+S", 0xA2, 0x53);
            Shortcut("切换远端窗口", "Alt+Tab", 0xA4, 0x09);
            Shortcut("反向切换远端窗口", "Alt+Shift+Tab", 0xA4, 0xA0, 0x09);
            Shortcut("显示远端桌面", "Win+D", 0x5B, 0x44);
            Shortcut("远端资源管理器", "Win+E", 0x5B, 0x45);
            Shortcut("远端运行", "Win+R", 0x5B, 0x52);
            Shortcut("关闭远端窗口", "Alt+F4", 0xA4, 0x73);
            Shortcut("远端任务管理器", "Ctrl+Shift+Esc", 0xA2, 0xA0, 0x1B);
            keyboardMenu.Opened += (s,e) => {
                EndCanvasInput();
                foreach (var command in remoteCommands) command.IsEnabled = InputAllowed;
            };
            actions.Opened += (s,e) => EndCanvasInput();
            actions.Closed += (s,e) => Post(RefreshKeyboardCapture);
            keyboardMenu.Closed += (s,e) => Post(RefreshKeyboardCapture);
            foreach (var combo in new[] { profiles, rates, zoom, monitors })
            {
                combo.DropDownOpened += (s,e) => EndCanvasInput();
                combo.DropDownClosed += (s,e) => Post(RefreshKeyboardCapture);
            }
            SystemEvents.SessionSwitch += SessionKeyboardChanged;
            Closed += (s,e) => SystemEvents.SessionSwitch -= SessionKeyboardChanged;
        }
        private MenuItem KeyboardItem(string title, Action action)
        {
            var item = new MenuItem { Header = title, Style = (Style)FindResource("ToolMenuItem") };
            AutomationProperties.SetName(item, title); keyboardMenu.Items.Add(item);
            item.Click += (s,e) => { if (!closing && online) action(); };
            return item;
        }
        private void Shortcut(string label, string gesture, params byte[] keys)
        {
            var item = KeyboardItem(label, () => {
                if (!InputAllowed) return;
                ReleaseAll(); keyboard.Explicit(keys);
            });
            FormatShortcut(item,label,gesture);
        }
        private void FormatShortcut(MenuItem item,string label,string gesture)
        {
            var row = new DockPanel { MinWidth = 222 };
            var hint = new TextBlock { Text = gesture, Foreground = Ui.Brush("MutedBrush"), Margin = new Thickness(16,0,0,0) };
            DockPanel.SetDock(hint, Dock.Right); row.Children.Add(hint); row.Children.Add(new TextBlock { Text = label });
            item.Header = row; AutomationProperties.SetAcceleratorKey(item, gesture); remoteCommands.Add(item);
        }
        private void SetKeyboardTarget(bool remote)
        {
            EndCanvasInput(); keyboard.RemoteShortcuts = remote; UpdateKeyboardChoice();
            if (remote) Post(() => { if (online && !keyboardMenu.IsOpen && IsActive && (shortcutTarget.IsKeyboardFocused || surface.IsKeyboardFocused)) surface.Focus(); });
            else if (secondDisplayWindow == null || !secondDisplayWindow.IsActive) shortcutTarget.Focus();
        }
        private void UpdateKeyboardChoice()
        {
            bool remote = keyboard.RemoteShortcuts;
            shortcutTarget.Content = remote ? "快捷键 · 远端  ▾" : "快捷键 · 本机  ▾";
            remoteChoice.IsChecked = remote; localChoice.IsChecked = !remote;
            remoteChoice.Header = remote ? "✓  交给远端" : "    交给远端";
            localChoice.Header = remote ? "    保留在本机" : "✓  保留在本机";
        }
        private void CanvasKey(Border canvas, KeyEventArgs e, bool down)
        {
            if (!canvas.IsKeyboardFocused || !CanvasFocused() || e.OriginalSource != canvas) return;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key == Key.F11)
            {
                if (down && !e.IsRepeat)
                {
                    if (canvas == surface) ToggleFullscreen();
                    else ToggleSecondDisplayFullscreen();
                }
                e.Handled = true; return;
            }
            var mods = Keyboard.Modifiers;
            if (key == Key.Home && (mods & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) == (ModifierKeys.Control | ModifierKeys.Alt))
            {
                if (down && !e.IsRepeat && session.CanControl) SetKeyboardTarget(false);
                e.Handled = true; return;
            }
            int vk = KeyInterop.VirtualKeyFromKey(key);
            if (vk > 0 && vk <= 255 && vk != 0xE8) e.Handled = ForwardKey((byte)vk, down, ViewerKeyboard.Extended((byte)vk), mods, e.IsRepeat);
        }
    }
}
