using System.Diagnostics;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace DirectDesk
{
    internal enum AccessDecision { Deny, AllowOnce, TrustDevice }

    internal sealed class ConnectionRequest
    {
        internal const int TimeoutSeconds = 30;
        internal readonly string Address;
        internal readonly TrustedDevice Device;
        internal readonly string Permissions;
        internal readonly ShareAccess Access;
        private readonly Stopwatch age = Stopwatch.StartNew();
        private readonly TaskCompletionSource<AccessDecision> decision =
            new TaskCompletionSource<AccessDecision>(TaskCreationOptions.RunContinuationsAsynchronously);

        internal ConnectionRequest(string address, TrustedDevice device, string permissions, ShareAccess access=ShareAccess.View)
        {
            Address = address; Device = device; Permissions = permissions; Access = access;
        }
        internal Task<AccessDecision> Decision { get { return decision.Task; } }
        internal void Reply(AccessDecision value)
        {
            if (age.ElapsedMilliseconds >= TimeoutSeconds * 1000 || (value == AccessDecision.TrustDevice && Device == null))
                value = AccessDecision.Deny;
            decision.TrySetResult(value);
        }
        internal AccessDecision WaitForReply(TcpClient client)
        {
            while (!Decision.Wait(200))
            {
                if (age.ElapsedMilliseconds >= TimeoutSeconds * 1000 ||
                    (client.Client.Poll(0, SelectMode.SelectRead) && client.Available == 0))
                    Reply(AccessDecision.Deny);
            }
            return Decision.Result;
        }
    }
}
