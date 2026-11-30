using System;
using System.IO;
using System.Net;
using System.Reflection;
using System.Windows.Controls;

namespace DirectDesk
{
    internal static partial class Checks
    {
        internal static void LiveCollaborationUiCheck(string root)
        {
            string directory = Path.Combine(root,"live-collaboration-ui");
            string profile = Path.Combine(directory,"preferences");
            var main = new MainController(profile);
            var window = main.Window;
            var advanced = (CheckBox)window.FindName("AllowCollab");
            var home = (CheckBox)window.FindName("AllowCollabHome");
            var control = (CheckBox)window.FindName("AllowControl");
            var members = (ListBox)window.FindName("HostMemberList");
            var options = new ExchangeOptions { AllowCollaboration=false };
            bool attached = false;
            using (var service = new HostService(Vault.GetIdentity(Path.Combine(directory,"host"),false),IPAddress.Loopback,0,
                TestSource(),false,options,true,new TrustedDevices(directory),request=>request.Reply(AccessDecision.AllowOnce)))
            {
                try
                {
                    ShowForCheck(window);
                    Click(window,"HostSettings");
                    ToggleCollaborationOption(control);
                    Require(control.IsChecked==false && advanced.IsEnabled && !((CheckBox)window.FindName("AllowClipboard")).IsEnabled,
                        "read-only host cannot set up additional viewers independently of clipboard control");
                    main.AttachHost(service); attached = true;
                    Click(window,"NavConnect");
                    Require(home.IsVisible && home.IsEnabled && home.IsChecked==false,"missing live homepage collaboration setting");
                    var invite = service.Invitation;
                    using (var first = new ViewerConnection(Path.Combine(directory,"desktop")))
                    using (var second = new ViewerConnection(Path.Combine(directory,"collaborator")))
                    {
                        first.OpenMode(invite,0,SessionMode.Desktop);
                        using (var firstFrames = new Receiver(first))
                        {
                            PumpUntil(()=>members.Items.Count==1 && firstFrames.Width>0,"ordinary desktop did not join");
                            ToggleCollaborationOption(home);
                            PumpUntil(()=>advanced.IsChecked==true && service.AllowCollaboration,"home toggle did not apply to current share");
                            CheckSavedCollaboration(profile,true);
                            second.OpenVideo(invite,0,SessionMode.Collaborate,30,ShareAccess.View);
                            using (var secondFrames = new Receiver(second))
                            {
                                PumpUntil(()=>members.Items.Count==2 && secondFrames.Width>0,"new member did not join the existing ordinary desktop");
                                Require(!first.CanControl && !second.CanControl && !second.CanFiles && !second.CanClipboard,
                                    "joining read-only collaboration widened active permissions");
                                Click(window,"HostSettings");
                                Require(advanced.IsEnabled && !control.IsEnabled,"live host permission controls");
                                ToggleCollaborationOption(advanced);
                                PumpUntil(()=>home.IsChecked==false && !service.AllowCollaboration,"settings toggle did not apply");
                                CheckSavedCollaboration(profile,false);
                                using (var refused = new ViewerConnection(Path.Combine(directory,"third")))
                                    Reject(()=>refused.OpenMode(invite,0,SessionMode.Watch));
                                Require(service.OnlineMembers().Length==2 && service.Invitation==invite,
                                    "closing new admission changed existing members or invitation");
                            }
                        }
                    }
                    PumpUntil(()=>members.Items.Count==0,"members did not leave");
                    using (var single = new ViewerConnection(Path.Combine(directory,"next")))
                    {
                        single.OpenMode(invite,0,SessionMode.Desktop);
                        Require(!single.CanControl,"single admission did not preserve read-only settings");
                    }
                }
                finally
                {
                    if (attached) Click(window,"Share");
                    window.Close();
                }
            }
        }

        private static void ToggleCollaborationOption(CheckBox option)
        {
            Require(option.IsVisible && option.IsEnabled,"collaboration fixture cannot operate the checkbox");
            var factory = typeof(CheckBox).GetMethod("OnCreateAutomationPeer",BindingFlags.Instance | BindingFlags.NonPublic);
            object peer = factory.Invoke(option,null);
            peer.GetType().GetInterface("System.Windows.Automation.Provider.IToggleProvider").GetMethod("Toggle").Invoke(peer,null);
        }

        private static void CheckSavedCollaboration(string directory,bool expected)
        {
            var reopened = new MainController(directory);
            try
            {
                Require(((CheckBox)reopened.Window.FindName("AllowCollab")).IsChecked==expected &&
                    ((CheckBox)reopened.Window.FindName("AllowControl")).IsChecked==false,"live admission setting was not saved independently of input");
            }
            finally { reopened.Window.Close(); }
        }
    }
}
