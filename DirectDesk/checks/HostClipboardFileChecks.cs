using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static void HostClipboardFileCheck(string directory)
        {
            string root = Path.Combine(directory, "clipboard-file-host");
            string a = Path.Combine(root, "source-a"), b = Path.Combine(root, "source-b"), downloads = Path.Combine(root, "downloads");
            foreach (string folder in new[] { a, b, downloads }) Directory.CreateDirectory(folder);
            string aFile = Path.Combine(a, "设计稿.psd"), bFile = Path.Combine(b, "设计稿.psd");
            string numbered = Path.Combine(b, "设计稿 (1).psd");
            byte[] payload = Random(512 * 1024 + 17);
            File.WriteAllBytes(aFile, payload); File.WriteAllText(bFile, "different contents"); File.WriteAllBytes(numbered, new byte[0]);
            var host = new HostClipboardFiles();
            var offer = host.Offer(1, new[] { aFile, bFile, numbered });
            var received = ClipboardFileOffer.Decode(offer.Encode());
            Require(received.RequestId == 1 && received.Id == offer.Id &&
                received.Files.Select(f => f.Name).SequenceEqual(new[] { "设计稿.psd", "设计稿 (2).psd", "设计稿 (1).psd" }) &&
                received.Files[0].Length == payload.Length && !Encoding.UTF8.GetString(offer.Encode()).Contains("source-a"), "clipboard leaf descriptors");
            Reject(() => ClipboardFileOffer.Decode(offer.Encode().Concat(new byte[1]).ToArray()));
            Reject(() => new ClipboardFileOffer(1, offer.Id, new[] { new SharedFile("a.bin", 1), new SharedFile("A.bin", 2) }));
            Reject(() => new ClipboardFileOffer(1, offer.Id, new[] { new SharedFile("..\\other.bin", 0) }));
            Reject(() => new ClipboardFileOffer(1, offer.Id, new[] { new SharedFile("NUL .txt", 0) }));
            Reject(() => ClipboardFileOffer.Decode(Packet.Make(w => {
                w.Write(1); w.Write(offer.Id.ToByteArray()); w.Write((ushort)1); w.Write(new byte[] { 0xff, 0xff, 0xff, 0xff, 7 });
            })));
            Reject(() => new ClipboardFileOffer(1, offer.Id, new[] { new SharedFile("broken", -1) }));
            Require(ClipboardFileOffer.Decode(new ClipboardFileOffer(1, offer.Id,
                new[] { new SharedFile("large.psb", long.MaxValue) }).Encode()).Files[0].Length == long.MaxValue, "clipboard 64-bit lengths");
            string name;
            using (var readable = host.Open(offer.Id, 0, out name))
                Require(name == received.Files[0].Name && readable.Length == payload.Length && readable.ReadByte() == payload[0] && !readable.CanWrite, "read-only clipboard capability");
            Reject(() => new HostClipboardFiles().Open(offer.Id, 0, out name));
            Reject(() => host.Open(offer.Id, -1, out name));
            Reject(() => host.Open(offer.Id, received.Files.Length, out name));
            using (var firstRead = host.Open(offer.Id, 0, out name))
            {
                var next = host.Offer(2, new[] { bFile });
                Reject(() => host.Open(offer.Id, 0, out name));
                Require(firstRead.ReadByte() == payload[0], "new file selection interrupted an already-pasted file");
                using (var secondRead = host.Open(next.Id, 0, out name))
                {
                    host.ForgetSelection();
                    Reject(() => host.Open(next.Id, 0, out name));
                    Require(firstRead.ReadByte() == payload[1] && secondRead.ReadByte() >= 0, "new text selection interrupted active streams");
                }
                host.Clear();
                Reject(() => firstRead.ReadByte());
            }
            Reject(() => host.Open(offer.Id, 0, out name));

            // Advertising a local file never holds the editor's working file open.
            offer = host.Offer(2, new[] { bFile });
            DateTime written = File.GetLastWriteTimeUtc(bFile);
            byte[] changed = File.ReadAllBytes(bFile); changed[0] ^= 127;
            using (var editor = new FileStream(bFile, FileMode.Open, FileAccess.Write, FileShare.None)) editor.Write(changed, 0, changed.Length);
            File.SetLastWriteTimeUtc(bFile, written);
            Reject(() => host.Open(offer.Id, 0, out name));
            offer = host.Offer(3, new[] { bFile });
            string replacement = Path.Combine(b, "replacement.tmp");
            File.WriteAllBytes(replacement, changed); File.SetLastWriteTimeUtc(replacement, written);
            File.Replace(replacement, bFile, null);
            Reject(() => host.Open(offer.Id, 0, out name));
            offer = host.Offer(4, new[] { aFile });
            Reject(() => host.Offer(5, new string[0])); Reject(() => host.Open(offer.Id, 0, out name));
            foreach (string invalid in new[] { @"\\server\share\sample.psd", @"\\?\C:\sample.psd", @"\\.\PhysicalDrive0",
                @"C:relative.psd", aFile + ":stream", Path.Combine(a, "..", "source-b", "设计稿.psd"), a })
                Reject(() => host.Offer(6, new[] { invalid }));
            ClipboardJunctionCheck(host, root, a, Path.GetFileName(aFile));
            ClipboardLargeFileCheck(host, b);

            offer = host.Offer(7, new[] { aFile, bFile, numbered });
            received = ClipboardFileOffer.Decode(offer.Encode());
            using (var identity = Identity.Generate())
            {
                var setup = new ExchangeOptions { Directory = Path.Combine(root, "normally-shared") };
                Action<Wire> serve = wire => FileExchange.Serve(wire, setup, _ => { }, FileExchangeCommit, host);
                File.WriteAllText(Path.Combine(downloads, offer.Files[0].Name), "keep");
                ClipboardChannelCheck(identity, serve, client => {
                    string file = client.DownloadClipboardFile(received, 0, downloads, null, CancellationToken.None);
                    Require(Path.GetFileName(file) == "设计稿 (1).psd" && File.ReadAllBytes(file).SequenceEqual(payload), "clipboard download and safe collision");
                });
                ClipboardChannelCheck(identity, serve, client => {
                    string file = client.DownloadClipboardFile(received, 2, downloads, null, CancellationToken.None);
                    Require(new FileInfo(file).Length == 0, "empty clipboard file with colliding output name");
                });
                string[] before = Directory.GetFiles(downloads);
                ClipboardChannelCheck(identity, serve, client => {
                    var stale = new ClipboardFileOffer(received.RequestId, received.Id, new[] { new SharedFile(received.Files[0].Name, 1) });
                    Reject(() => client.DownloadClipboardFile(stale, 0, downloads, null, CancellationToken.None));
                });
                ClipboardChannelCheck(identity, serve, client => {
                    using (var stop = new CancellationTokenSource())
                    {
                        try
                        {
                            client.DownloadClipboardFile(received, 0, downloads, (done, total) => { if (done > 0) stop.Cancel(); }, stop.Token);
                            throw new Exception("cancelled clipboard transfer succeeded");
                        }
                        catch (OperationCanceledException) { Require(stop.IsCancellationRequested, "clipboard cancellation"); }
                    }
                });
                host.Clear();
                ClipboardChannelCheck(identity, serve, client => Reject(() => client.DownloadClipboardFile(received, 0, downloads, null, CancellationToken.None)));
                Require(before.OrderBy(s => s).SequenceEqual(Directory.GetFiles(downloads).OrderBy(s => s)) &&
                    File.ReadAllText(Path.Combine(downloads, "设计稿.psd")) == "keep", "failed transfer affected existing files or left partial content");
                string media = Path.Combine(root, "media"); ClipboardMediaSamples(media);
                string longFile = Path.Combine(media, new string('稿', 249) + "🎧.txt");
                File.WriteAllText(FileExchange.PathForIo(longFile), "long Unicode basename");
                string[] source = Directory.GetFiles(media).OrderBy(s => s, StringComparer.Ordinal).ToArray();
                var selection = host.Offer(11, source);
                for (int index = 0; index < source.Length; index++)
                {
                    int i = index;
                    ClipboardChannelCheck(identity, serve, client => {
                        string copy = client.DownloadClipboardFile(selection, i, downloads, null, CancellationToken.None);
                        Require(Path.GetFileName(copy) == Path.GetFileName(source[i]) &&
                            ClipboardSampleDigest(source[i]).SequenceEqual(ClipboardSampleDigest(copy)), "clipboard media hash: " + Path.GetFileName(copy));
                    });
                }
                host.Clear();
                File.Delete(FileExchange.PathForIo(longFile));
                File.Delete(FileExchange.PathForIo(Path.Combine(downloads, Path.GetFileName(longFile))));
            }
        }
        private static string FileExchangeCommit(string temp, string directory, string name)
        {
            throw new InvalidOperationException("Clipboard download attempted an upload.");
        }
        private static void ClipboardChannelCheck(Identity identity, Action<Wire> serve, Action<FileClient> receive)
        {
            byte[] ticket = Random(32);
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            try
            {
                var link = identity.Invite(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
                var server = Task.Run(() => {
                    using (var tcp = listener.AcceptTcpClient())
                    using (var ssl = new SslStream(tcp.GetStream(), false))
                    {
                        tcp.NoDelay = true; tcp.ReceiveTimeout = tcp.SendTimeout = 4000;
                        ssl.AuthenticateAsServer(identity.Certificate, false, SslProtocols.Tls12, false);
                        var wire = new Wire(ssl);
                        Require(Link.Matches(ticket, Transport.Expect(wire, Kind.FileHello, 64).Data), "clipboard transfer session ticket");
                        serve(wire);
                    }
                });
                using (var client = new FileClient(link, ticket)) receive(client);
                Require(server.Wait(6000), "clipboard TLS fixture did not finish");
            }
            finally { listener.Stop(); }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, IntPtr security,
            uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(SafeFileHandle file, uint code, byte[] input, int size, IntPtr output,
            int outputSize, out int returned, IntPtr overlapped);

        private static void ClipboardJunctionCheck(HostClipboardFiles host, string root, string destination, string leaf)
        {
            string junction = Path.Combine(root, "local-junction");
            Directory.CreateDirectory(junction);
            try
            {
                byte[] target = Encoding.Unicode.GetBytes(@"\??\" + destination);
                byte[] display = Encoding.Unicode.GetBytes(destination);
                byte[] mount = Packet.Make(w => {
                    w.Write(0xa0000003u); w.Write((ushort)(8 + target.Length + 2 + display.Length + 2)); w.Write((ushort)0);
                    w.Write((ushort)0); w.Write((ushort)target.Length); w.Write((ushort)(target.Length + 2)); w.Write((ushort)display.Length);
                    w.Write(target); w.Write((ushort)0); w.Write(display); w.Write((ushort)0);
                });
                using (var guard = CreateFileW(junction, 0x40000000, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero))
                {
                    int count;
                    Require(!guard.IsInvalid && DeviceIoControl(guard, 0x000900a4, mount, mount.Length, IntPtr.Zero, 0, out count, IntPtr.Zero),
                        "could not create isolated directory junction");
                }
                Reject(() => host.Offer(9, new[] { Path.Combine(junction, leaf) }));
            }
            finally { Directory.Delete(junction, false); }
        }
        private static void ClipboardLargeFileCheck(HostClipboardFiles host, string directory)
        {
            const long length = (1L << 32) + 17; string path = Path.Combine(directory, "large-sparse.psb");
            using (var file = File.Create(path))
            {
                int returned;
                Require(DeviceIoControl(file.SafeFileHandle, 0x000900c4, null, 0, IntPtr.Zero, 0, out returned, IntPtr.Zero),
                    "could not create isolated sparse file");
                file.SetLength(length);
            }
            var offer = host.Offer(10, new[] { path }); string name;
            using (var file = host.Open(offer.Id, 0, out name))
                Require(offer.Files[0].Length == length && file.Length == length && file.Seek(length - 1, SeekOrigin.Begin) == length - 1 &&
                    file.ReadByte() == 0, "sparse PSB metadata or read above 4 GiB");
        }
    }
}
