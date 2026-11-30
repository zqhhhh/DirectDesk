using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static void MixedCollaborationCheck(string root)
        {
            string home=Path.Combine(root,"mixed-collaboration");
            var source=TestSource()[0]; var inputs=new ProbeInput(); source.Input=()=>inputs;
            var grants=new TrustedDevices(home); int prompts=0;
            using(var host=new HostService(Vault.GetIdentity(home,false),IPAddress.Loopback,0,new[]{source},true,
                new ExchangeOptions(),true,grants,r=>{ Interlocked.Increment(ref prompts); r.Reply(AccessDecision.TrustDevice); }))
            using(var first=new ViewerConnection(Path.Combine(home,"first")))
            using(var second=new ViewerConnection(Path.Combine(home,"second")))
            using(var third=new ViewerConnection(Path.Combine(home,"third")))
            using(var watcher=new ViewerConnection(Path.Combine(home,"watcher")))
            {
                var link=host.Invitation;
                first.Open(link,0);
                using(var a=new Receiver(first))
                {
                    Until(()=>a.Width>0,"ordinary desktop frame missing");
                    using(var single=new ViewerConnection(Path.Combine(home,"extra"))) Reject(()=>single.Open(link,0));
                    Require(prompts==1,"exclusive host approved a second member");
                    host.SetCollaboration(true);
                    second.Open(link,0); third.OpenVideo(link,0,SessionMode.Collaborate,30,ShareAccess.View);
                    watcher.OpenMode(link,0,SessionMode.Watch);
                    using(var b=new Receiver(second)) using(var c=new Receiver(third)) using(var w=new Receiver(watcher))
                    {
                        Until(()=>a.Width>0 && b.Width>0 && c.Width>0 && w.Width>0 && first.Participants!=null &&
                            first.Participants.Length==4 && third.Participants!=null && third.Participants.Length==4,"mixed-mode membership or frames");
                        Require(host.OnlineMembers().Count(p=>p.CanControl)==3 && !watcher.CanControl && !watcher.CanFiles,"watcher was granted control");
                        using(var fifth=new ViewerConnection(Path.Combine(home,"fifth"))) Reject(()=>fifth.Open(link,0));
                        int keys=inputs.Calls; var busy=new ManualResetEventSlim();
                        second.Notice=m=>{ if(m.Contains("另一位成员")) busy.Set(); };
                        first.Queue(Kind.Key,new byte[]{0xa2,1,0});
                        Until(()=>inputs.Calls==keys+1,"first ordinary member could not control");
                        second.Queue(Kind.Key,new byte[]{0x53,1,0});
                        Require(busy.Wait(4000) && inputs.Calls==keys+1,"another member's S combined with the first member's Ctrl");
                        var member=host.OnlineMembers().First(); Require(host.DisconnectMember(member.SessionId),"targeted leave failed");
                        Until(()=>host.OnlineMembers().Length==3 && Volatile.Read(ref inputs.Released)>0,"departing member retained its Ctrl");
                        second.Queue(Kind.Key,new byte[]{0x53,0,0});
                        second.Queue(Kind.Text,Encoding.UTF8.GetBytes("second desktop"));
                        Until(()=>inputs.Typed=="second desktop","second ordinary member did not regain input");
                        third.Queue(Kind.Text,Encoding.UTF8.GetBytes("explicit collaboration"));
                        Until(()=>inputs.Typed=="explicit collaboration","collaboration member could not control");
                        host.SetCollaboration(false);
                        using(var extra=new ViewerConnection(Path.Combine(home,"new"))) Reject(()=>extra.Open(link,0));
                        watcher.Queue(Kind.Text,Encoding.UTF8.GetBytes("read-only"));
                        second.Queue(Kind.Text,Encoding.UTF8.GetBytes("still connected"));
                        Until(()=>inputs.Typed=="still connected","closing new admissions interrupted a member");
                        Require(!watcher.CanControl && host.OnlineMembers().Length==3,"turning off multi-user mode discarded existing sessions");
                        busy.Dispose();
                    }
                }
            }
        }

        private static void PendingSeatsCheck(string root)
        {
            string home=Path.Combine(root,"simultaneous-approvals");
            var requests=new List<ConnectionRequest>(); var settings=new ExchangeOptions {AllowCollaboration=true};
            using(var host=new HostService(Vault.GetIdentity(home,false),IPAddress.Loopback,0,TestSource(),true,settings,true,
                new TrustedDevices(home),r=>{ lock(requests) requests.Add(r); }))
            {
                var clients=Enumerable.Range(0,4).Select(i=>new ViewerConnection(Path.Combine(home,"client"+i))).ToArray();
                var attempts=clients.Select(c=>Task.Run(()=>{ try { c.Open(host.Invitation,0); return true; } catch(InvalidOperationException) { return false; } })).ToArray();
                try
                {
                    Until(()=>{ lock(requests) return requests.Count==4; },"simultaneous arrivals did not receive independent approvals");
                    using(var fifth=new ViewerConnection(Path.Combine(home,"overflow"))) Reject(()=>fifth.Open(host.Invitation,0));
                    requests[0].Reply(AccessDecision.AllowOnce); requests[1].Reply(AccessDecision.Deny);
                    Until(()=>host.OnlineMembers().Length==1,"independent approval or refusal failed");
                    host.SetCollaboration(false);
                    Require(Task.WaitAll(attempts,5000) && attempts.Count(t=>t.Result)==1,"disabling joins allowed a pending participant to enter");
                    Require(host.OnlineMembers().Length==1 && new TrustedDevices(home).List().Count==0,"pending decisions changed trust or removed the active member");
                }
                finally { foreach(var c in clients) c.Dispose(); }
            }
        }
    }
}
