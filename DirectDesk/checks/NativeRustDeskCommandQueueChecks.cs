using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static void NativeRustDeskCommandQueueCheck()
        {
            var queue = new NativeRustDeskCommandQueue();
            const string click = "{\"command\":\"mouse\",\"x\":10,\"y\":11,\"button\":1,\"down\":true,\"delta\":0}";
            const string wheel = "{\"command\":\"mouse\",\"x\":12,\"y\":13,\"button\":4,\"down\":false,\"delta\":120}";
            const string key = "{\"command\":\"key\",\"vk\":65,\"down\":true}";
            const string close = "{\"command\":\"close\"}";
            Require(queue.TryMove(1,2) && queue.TryMove(10,11) && queue.TryAdd(click) &&
                queue.TryMove(12,13) && queue.TryAdd(wheel) &&
                queue.TryMove(14,15) && queue.TryMove(16,17) && queue.TryAdd(key) &&
                queue.TryMove(18,19) && queue.TryAdd(close),"small command queue rejected an entry");
            queue.CompleteAdding();
            Require(!queue.TryMove(20,21) && !queue.TryAdd(key),"closed command queue accepted a new entry");
            Require(queue.Take() == PureMotion(10,11) && queue.Take() == click &&
                queue.Take() == PureMotion(12,13) && queue.Take() == wheel &&
                queue.Take() == PureMotion(16,17) && queue.Take() == key &&
                queue.Take() == PureMotion(18,19) && queue.Take() == close && queue.Take() == null,
                "pointer coalescing lost ordering across click, wheel, key or control messages");

            var full = new NativeRustDeskCommandQueue();
            for (int i = 0; i < 255; i++) Require(full.TryAdd(key),"queue capacity was reduced");
            Require(full.TryMove(22,23),"final queue slot was unavailable");
            for (int i = 0; i < 1000; i++) Require(full.TryMove(i,25),"full queue could not update trailing movement");
            Require(!full.TryAdd(click) && full.Take() == key && full.TryAdd(click) && !full.TryMove(26,27),
                "a full queue crossed a non-movement barrier or miscounted its capacity");
            full.CompleteAdding();
            for (int i = 0; i < 254; i++) Require(full.Take() == key,"full queue changed the key ordering");
            Require(full.Take() == PureMotion(999,25) && full.Take() == click && full.Take() == null,
                "queue wraparound corrupted the latest movement or pending click");

            var waiting = new NativeRustDeskCommandQueue();
            Task<string> take = Task.Run(()=>waiting.Take());
            try
            {
                Require(waiting.TryAdd(key) && take.Wait(5000) && take.Result == key,"waiting writer did not receive a command");
                take = Task.Run(()=>waiting.Take());
                waiting.CompleteAdding();
                Require(take.Wait(5000) && take.Result == null,"completion did not release the waiting writer");
            }
            finally { waiting.CompleteAdding(); }

            var originalCulture = Thread.CurrentThread.CurrentCulture;
            try
            {
                var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
                culture.NumberFormat.NegativeSign = "MINUS";
                Thread.CurrentThread.CurrentCulture = culture;
                var localized = new NativeRustDeskCommandQueue();
                Require(localized.TryMove(-1,8) && localized.Take() == PureMotion(-1,8),
                    "coordinate serialization used the Windows locale");
            }
            finally { Thread.CurrentThread.CurrentCulture = originalCulture; }
        }

        private static string PureMotion(int x,int y)
        {
            return string.Format(CultureInfo.InvariantCulture,
                "{{\"command\":\"mouse\",\"x\":{0},\"y\":{1},\"button\":0,\"down\":false,\"delta\":0}}",x,y);
        }
    }
}
