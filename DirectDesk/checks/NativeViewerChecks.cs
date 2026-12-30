using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private sealed class ViewerChannelFixture : INativeViewerChannel
        {
            public event Action<string,IDictionary<string,object>> Message;
            public event Action<NativeRustDeskFrame> Frame;
            public event Action<string> Closed;
            internal string Command;
            internal readonly Dictionary<string,object> Options=new Dictionary<string,object>();
            internal readonly NativeRustDeskFramePool Pool=new NativeRustDeskFramePool();
            public void Send(string command,params object[] fields)
            {
                Command=command; Options.Clear();
                for(int i=0;i<fields.Length;i+=2) Options.Add((string)fields[i],fields[i+1]);
            }
            public bool SendPointerMove(int x,int y) { Send("move","x",x,"y",y); return true; }
            public void CloseGracefully() { Dispose(); }
            public void Dispose() { if(Closed!=null) Closed("closed"); }
            internal void Route(bool direct)
            { Message("connection-metrics",new Dictionary<string,object>{{"direct",direct},{"fpsLimit",direct ? 60 : 30 }}); }
            internal void Prompt() { Message("password-required",new Dictionary<string,object>()); }
            internal void ShowFrame() { Frame(Pool.Rent(120,60,480)); }
        }
        private static void NativeViewerSettingsCheck(string directory)
        {
            string profile=Path.Combine(directory,"native-picker");
            var history=new RecentConnections(profile);
            foreach(int index in new[]{0,1,2})
            foreach(int fps in new[]{30,60})
            {
                string id="123456"+index+fps;
                var channel=new ViewerChannelFixture();
                int recorded=0,storedRate=fps,storedQuality=index;
                var window=new NativeRustDeskViewer(channel,id,false,null,null,index,fps);
                window.FirstFrame+=()=>{ recorded++; history.RecordNumeric(id); };
                window.FrameRateSelected+=n=>storedRate=n;
                window.QualitySelected+=n=>storedQuality=n;
                try
                {
                    ShowForCheck(window);
                    PumpUntil(()=>channel.Command=="connect","native session did not start");
                    var q=AudioControl<ComboBox>(window,"异地会话画质");
                    var rate=AudioControl<ComboBox>(window,"异地会话帧率");
                    Require(q.SelectedIndex==index && (int)rate.SelectedItem==fps && (int)channel.Options["quality"]==index &&
                        (int)channel.Options["fps"]==fps,"connection ignored initial native quality or fps");
                    channel.Prompt();
                    var password=FindControl<RevealablePasswordField>(window);
                    PumpUntil(()=>password.IsVisible,"native password prompt did not open");
                    var hidden=password.Children.OfType<PasswordBox>().Single();
                    var visible=password.Children.OfType<TextBox>().Single();
                    var eye=password.Children.OfType<Button>().Single();
                    hidden.Password=new string('x',172);
                    eye.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Require(visible.IsVisible && visible.Text.Length==172 && hidden.Password.Length==0 &&
                        AutomationProperties.GetName(eye).Contains("隐藏"),"native eye clipped a long password");
                    eye.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Require(hidden.IsVisible && hidden.Password.Length==172 && visible.Text.Length==0 && recorded==0,
                        "unverified native ID recorded or password visible after concealing");
                    channel.ShowFrame();
                    PumpUntil(()=>recorded==1 && q.IsEnabled && !password.IsVisible,"authenticated first native frame");
                    Require(password.Password.Length==0 && history.List()[0].NumericId==id,"credential retained or recent ID missing");
                    channel.Route(false);
                    PumpUntil(()=>!rate.IsEnabled && (int)rate.SelectedItem==30,"negotiated public relay cap ignored");
                    q.SelectedIndex=(index+1)%3;
                    Require(channel.Command=="video-settings" && storedRate==fps && storedQuality==q.SelectedIndex &&
                        (int)channel.Options["fps"]==fps,"forced 30 fps overwrote preference");
                    channel.Route(true);
                    PumpUntil(()=>rate.IsEnabled && (int)rate.SelectedItem==fps,"switch to direct did not restore preference");
                    rate.SelectedItem=fps==30 ? 60 : 30;
                    Require(storedRate!=fps && storedRate==(int)channel.Options["fps"],"live frame rate was not saved");
                    channel.Prompt(); PumpUntil(()=>password.IsVisible,"second authentication challenge");
                    channel.ShowFrame(); PumpUntil(()=>!password.IsVisible,"second authentication");
                    Require(recorded==1,"a second frame duplicated connection history");
                }
                finally { window.Close(); }
            }
            Require(history.List().Count==6,"cross-network connection history did not match successful windows");
        }
    }
}
