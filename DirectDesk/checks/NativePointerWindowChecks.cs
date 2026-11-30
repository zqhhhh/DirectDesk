using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using Forms=System.Windows.Forms;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private sealed class PointerTestArea
        {
            internal readonly Rectangle Bounds;
            internal readonly IntPtr Window;
            internal PointerTestArea(Forms.Form window)
            { Window=window.Handle; Bounds=window.RectangleToScreen(window.ClientRectangle); }
            internal bool Owns(Point point)
            { return Bounds.Contains(point) && WindowFromPoint(point)==Window; }
        }
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();

        // The frame source is synthetic. Only mouse packets addressed to this blank test window
        // reach the installed application's input code. Keyboard and text are outside this test.
        private sealed class InstalledPointer : IRemoteInput
        {
            private readonly Display screen;
            private readonly Func<PointerTestArea> allowed;
            private readonly object target;
            private readonly MethodInfo apply,release;
            private readonly Type actionType;
            private const BindingFlags members=BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public;
            internal InstalledPointer(Assembly installed, Forms.Screen output, Display physical, Func<PointerTestArea> area)
            {
                screen=physical; allowed=area;
                var display=installed.GetType("DirectDesk.Display",true);
                var input=installed.GetType("DirectDesk.DesktopInput",true);
                var source=display.GetConstructor(members,null,new[]{typeof(Forms.Screen)},null).Invoke(new object[]{output});
                target=input.GetConstructor(members,null,new[]{display},null).Invoke(new[]{source});
                apply=input.GetMethod("Pointer",members); release=input.GetMethod("Release",members);
                actionType=installed.GetType("DirectDesk.PointerAction",true);
            }
            public bool Pointer(PointerAction action,ushort x,ushort y,int wheel)
            {
                var area=allowed(); Point point;
                if (area==null || !screen.TryMapPointer(x,y,out point) || !area.Owns(point))
                    throw new InvalidOperationException("Test area is no longer underneath the pointer target.");
                if (action==PointerAction.LeftDown && HeldDuringPointerTest())
                    throw new InvalidOperationException("Another mouse button or modifier is held.");
                return (bool)apply.Invoke(target,new object[]{Enum.ToObject(actionType,(byte)action),x,y,wheel});
            }
            public void Key(byte key,bool down,bool ext) { throw new InvalidOperationException("Unexpected test keyboard input."); }
            public void Text(string value) { throw new InvalidOperationException("Unexpected test text input."); }
            public void Release() { release.Invoke(target,null); }
        }
        private static bool HeldDuringPointerTest()
        { return new[]{1,2,4,5,6,0x10,0x11,0x12,0x5b,0x5c}.Any(key=>(GetAsyncKeyState(key)&0x8000)!=0); }
        private static bool ExistingRemoteDesktop()
        {
            return Forms.SystemInformation.TerminalServerSession ||
                IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections().Any(c=>c.State==TcpState.Established &&
                    (c.LocalEndPoint.Port==Link.DefaultPort || c.RemoteEndPoint.Port==Link.DefaultPort));
        }
        private static void WaitForPointerWindow(Func<bool> condition,string message)
        {
            var clock=Stopwatch.StartNew();
            do { Forms.Application.DoEvents(); if(condition()) return; Thread.Sleep(5); } while(clock.ElapsedMilliseconds<3000);
            throw new InvalidOperationException(message);
        }
        private static void NativePointerWindowCheck(string directory,string installedPath)
        {
            var installed=Assembly.LoadFrom(Path.GetFullPath(installedPath));
            Require(installed.GetName().Name=="DirectDesk" && installed.GetName().Version==typeof(Checks).Assembly.GetName().Version,
                "test backend must be the matching released DirectDesk.exe");
            Require(Native.InteractiveDesktop() && !HeldDuringPointerTest() && !ExistingRemoteDesktop(),"desktop is locked or already in use");
            var outputs=Forms.Screen.AllScreens.OrderByDescending(s=>s.Primary).Take(2).ToArray();
            var physical=outputs.Select(s=>new Display(s)).ToArray();
            Require(outputs.Length>0 && physical.All(d=>d.Available()),"no stable physical display");
            PointerTestArea active=null;
            var sources=Enumerable.Range(0,outputs.Length).Select(i=>new HostSource {
                Name=physical[i].ToString(), Available=physical[i].Available,
                Input=()=>new InstalledPointer(installed,outputs[i],physical[i],()=>Volatile.Read(ref active)),
                Frames=q=>new FrameEncoder(new Size(160+i,96),q.Jpeg,d=>Paint(d,1))
            }).ToArray();
            using(var host=new HostService(Vault.GetIdentity(directory,false),IPAddress.Loopback,0,sources,true,
                new ExchangeOptions(),true,new TrustedDevices(directory),AllowOnce))
            using(var client=new ViewerConnection(Path.Combine(directory,"pointer-window-client")))
            using(var form=new Forms.Form { Text="DirectDesk · 鼠标测试", ClientSize=new Size(320,155), TopMost=true,
                ShowInTaskbar=false, StartPosition=Forms.FormStartPosition.Manual, FormBorderStyle=Forms.FormBorderStyle.FixedToolWindow,
                BackColor=Color.FromArgb(36,46,52) })
            {
                client.OpenMode(host.Invitation,0,SessionMode.Desktop);
                var events=new List<Tuple<PointerAction,Point,Forms.MouseButtons>>();
                Action<PointerAction,Forms.MouseEventArgs> record=(a,e)=>events.Add(Tuple.Create(a,form.PointToScreen(e.Location),e.Button));
                form.MouseMove+=(s,e)=>record(PointerAction.Move,e);
                form.MouseDown+=(s,e)=>record(PointerAction.LeftDown,e);
                form.MouseUp+=(s,e)=>record(PointerAction.LeftUp,e);
                Point original; Require(Native.GetCursorPos(out original),"cannot read the original pointer for restoration");
                using(var rx=new Receiver(client))
                {
                    try
                    {
                        for(int i=0;i<outputs.Length;i++)
                        {
                            if(i>0) client.SelectMonitor(i);
                            WaitForPointerWindow(()=>rx.Width==160+i,"selected test stream was not decoded");
                            var monitor=physical[i]; var work=outputs[i].WorkingArea;
                            form.Location=new Point(work.X+(work.Width-form.Width)/2,work.Y+(work.Height-form.Height)/2);
                            if(!form.Visible) form.Show();
                            form.Activate(); Forms.Application.DoEvents();
                            var area=new PointerTestArea(form); Volatile.Write(ref active,area);
                            Action<PointerAction,int,int,bool> gesture=(action,dx,dy,drag)=>{
                                Require(!ExistingRemoteDesktop(),"another remote connection opened during the test");
                                var pixel=form.PointToScreen(new Point(dx,dy));
                                Require(area.Owns(pixel) && monitor.Bounds.Contains(pixel),"mouse target outside the blank form");
                                int first=events.Count;
                                client.SendPointer(action,CursorState.Normalize(pixel.X-monitor.Bounds.X,monitor.Bounds.Width),
                                    CursorState.Normalize(pixel.Y-monitor.Bounds.Y,monitor.Bounds.Height),0);
                                WaitForPointerWindow(()=>rx.Error!=null || events.Skip(first).Any(e=>e.Item1==action && e.Item2==pixel &&
                                    (!drag || e.Item3==Forms.MouseButtons.Left)),"Windows did not deliver "+action+" at the requested pixel");
                                Require(rx.Error==null,rx.Error==null ? "" : rx.Error.Message);
                            };
                            gesture(PointerAction.Move,47,44,false);
                            if(i==0)
                            {
                                gesture(PointerAction.LeftDown,47,44,false); gesture(PointerAction.LeftUp,47,44,false);
                                gesture(PointerAction.LeftDown,96,81,false); gesture(PointerAction.Move,146,82,true);
                                gesture(PointerAction.Move,203,91,true); gesture(PointerAction.LeftUp,203,91,false);
                            }
                            else gesture(PointerAction.Move,183,97,false);
                            Require(rx.Thread.IsAlive && host.OnlineMembers().Length==1,"live test session was lost");
                            Console.WriteLine("PASS  installed {0} / {1} / {2} over TLS",installed.GetName().Version,monitor,
                                i==0 ? "physical mouse move, click and drag" : "physical mouse move after monitor switch");
                        }
                    }
                    finally
                    {
                        var area=Volatile.Read(ref active); Volatile.Write(ref active,null);
                        // Release our own gesture while its receiving window still exists.
                        client.Dispose(); rx.Thread.Join(3000);
                        Until(()=>host.OnlineMembers().Length==0,"test session did not finish cleanup");
                        Forms.Application.DoEvents();
                        Point current;
                        if(area!=null && GetForegroundWindow()==form.Handle && Native.GetCursorPos(out current) && area.Owns(current))
                            Native.SetCursorPos(original.X,original.Y);
                        form.Close();
                    }
                }
            }
        }
    }
}
