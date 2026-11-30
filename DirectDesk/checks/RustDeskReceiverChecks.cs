using System;
using System.IO;
using System.Linq;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static void RustDeskReceiverFramesCheck()
        {
            byte[] first = { 0x42 };
            byte[] shortBody = Enumerable.Repeat((byte)0x31,63).ToArray();
            byte[] longBody = Enumerable.Repeat((byte)0x7F,64).ToArray();
            byte[] limit = Enumerable.Repeat((byte)0xC2,4096).ToArray();
            Require(RustDeskIpc.Frame(first).SequenceEqual(new byte[] { 0x04,0x42 }) &&
                RustDeskIpc.Frame(shortBody).Take(1).SequenceEqual(new byte[] { 0xFC }) &&
                RustDeskIpc.Frame(longBody).Take(2).SequenceEqual(new byte[] { 0x01,0x01 }) &&
                RustDeskIpc.Frame(limit).Take(2).SequenceEqual(new byte[] { 0x01,0x40 }),
                "receiver frame headers did not match the RustDesk length encoding");

            var bodies = new[] { first,shortBody,longBody,limit };
            using (var input = new RustDeskFragmentedStream(bodies.SelectMany(RustDeskIpc.Frame).ToArray()))
            {
                foreach (var body in bodies)
                    Require(RustDeskIpc.ReadFrame(input).SequenceEqual(body),"reading a short chunk did not preserve the frame");
                Require(input.Position == input.Length,"frame parser did not consume precisely one message at a time");
            }
            Reject(() => RustDeskIpc.Frame(new byte[0]));
            Reject(() => RustDeskIpc.Frame(new byte[4097]));
            foreach (var malformed in new[]
            {
                new byte[] { 0x00 },                  // Empty messages carry no status.
                new byte[] { 0x01 },                  // Incomplete two-byte header.
                new byte[] { 0x0C,0x42 },             // Three declared bytes and one present.
                new byte[] { 0x05,0x40 },             // First length exceeding the 4 KiB limit.
                new byte[] { 0xFF,0xFF,0xFF,0xFF },   // Maximum upstream length, far above the local cap.
            })
                Reject(() => { using (var input = new MemoryStream(malformed)) RustDeskIpc.ReadFrame(input); });
        }

        private sealed class RustDeskFragmentedStream : MemoryStream
        {
            internal RustDeskFragmentedStream(byte[] data) : base(data) { }
            public override int Read(byte[] buffer,int offset,int count)
            {
                return base.Read(buffer,offset,Math.Min(3,count));
            }
        }
    }
}
