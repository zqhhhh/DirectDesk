using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DirectDesk
{
    internal static partial class Checks
    {
        internal static void ClipboardMediaSamples(string directory)
        {
            Directory.CreateDirectory(directory);
            // Four changing 16x16 YUV420 frames, MPEG-4 Part 2 in an ISO MP4, generated from FFmpeg's testsrc2.
            File.WriteAllBytes(Path.Combine(directory, "远程示例.mp4"), Convert.FromBase64String(
                "AAAAHGZ0eXBpc29tAAACAGlzb21pc28ybXA0MQAAAy9tb292AAAAbG12aGQAAAAAAAAAAAAAAAAAAAPoAAAD6AABAAABAAAAAAAA" +
                "AAAAAAAAAQAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACAAACfnRy" +
                "YWsAAABcdGtoZAAAAAMAAAAAAAAAAAAAAAEAAAAAAAAD6AAAAAAAAAAAAAAAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAEAAAAAAAAA" +
                "AAAAAAAAAEAAAAAAEAAAABAAAAAAACRlZHRzAAAAHGVsc3QAAAAAAAAAAQAAA+gAAAAAAAEAAAAAAfZtZGlhAAAAIG1kaGQAAAAA" +
                "AAAAAAAAAAAAAEAAAABAAFXEAAAAAAAtaGRscgAAAAAAAAAAdmlkZQAAAAAAAAAAAAAAAFZpZGVvSGFuZGxlcgAAAAGhbWluZgAA" +
                "ABR2bWhkAAAAAQAAAAAAAAAAAAAAJGRpbmYAAAAcZHJlZgAAAAAAAAABAAAADHVybCAAAAABAAABYXN0YmwAAADZc3RzZAAAAAAA" +
                "AAABAAAAyW1wNHYAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAAAEAAQAEgAAABIAAAAAAAAAAEKTGF2YyBtcGVnNAAAAAAAAAAAAAAA" +
                "AAAAAAAAAAAAAAAY//8AAABPZXNkcwAAAAADgICAPgABAASAgIAwIBEAAAAAAw1AAAALyAWAgIAeAAABsAEAAAG1iRMAAAEAAAAB" +
                "IADEjYgAJQCEAhRjBoCAgAECAAAAEHBhc3AAAAABAAAAAQAAABRidHJ0AAAAAAADDUAAAAvIAAAAGHN0dHMAAAAAAAAAAQAAAAQA" +
                "ABAAAAAAFHN0c3MAAAAAAAAAAQAAAAEAAAAcc3RzYwAAAAAAAAABAAAAAQAAAAQAAAABAAAAJHN0c3oAAAAAAAAAAAAAAAQAAADp" +
                "AAAABwAAAIIAAAAHAAAAFHN0Y28AAAAAAAAAAQAAA1sAAAA9dWR0YQAAADVtZXRhAAAAAAAAACFoZGxyAAAAAAAAAABtZGlyYXBw" +
                "bAAAAAAAAAAAAAAAAAhpbHN0AAAACGZyZWUAAAGBbWRhdAAAAbMAEAcAAAG2EwRsFxkEhgfMJx+sW/ECcEHftt/bueaaYY79v9Dh" +
                "r1vJd5yV6oHwcCgEkdT6sDLAG6XFgOH/lYKcc+lSAawsLwNqclECtFqgPeDg6OhHz88CElUiAwwDAba+X8m4k+XwcJv/wOByIugY" +
                "l5P7ilx9O0noB9A6H6kdLDwHAGjjA+0f4IWDrS8QEQGgbqw5B4OAXUh5FZ7LgYeCEw0mvxxrLDDNEEDTXhBZTaIETYBhmxOlAvAV" +
                "v2Q4SMgkh4OhJ+OB4z5jGhy2ITKDvlA4T4P7pax3FStabxrI3nQRWtOPAAABtleCGwAAAbZbAhCvg0BBBh8CADKy4DwBolAh+WA+" +
                "P1TMoMwr9QUngx/Ff/VT4R4mRM8JBLLwb4MXgGqhK8DKwgj8SQQpaq8XgGiSAf4SlZeoBQghAoZ7J8DyrVflXqX4O/QAhr3vFxdo" +
                "KAfKfCR7FEVe+X0vA4XS/hdqv/1f5OD1X//br38AAAG2X4Ib"));
            // A two-layer RGB PSD with Base (2x2) and Accent (1x1, with transparency), plus the merged image.
            File.WriteAllBytes(Path.Combine(directory, "分层设计稿.psd"), Convert.FromBase64String(
                "OEJQUwABAAAAAAAAAAMAAAACAAAAAgAIAAMAAAAAAAAAAAAAALYAAACuAAIAAAAAAAAAAAAAAAIAAAACAAMAAAAAAAYAAQAAAAYA" +
                "AgAAAAY4QklNbm9ybf8AAAAAAAAQAAAAAAAAAAAEQmFzZQAAAAAAAAAAAAAAAAAAAQAAAAEABP//AAAAAwAAAAAAAwABAAAAAwAC" +
                "AAAAAzhCSU1ub3Jt/wAAAAAAABAAAAAAAAAAAAZBY2NlbnQAAAAiIiIiAABGRkZGAABjY2NjAAD/AAD/AAAoAAAKAAAAAAAA/yIi" +
                "IihGRkYKY2Nj"));
            WriteClipboardWave(Path.Combine(directory, "提示音.wav"), 8000, 1, 1600);
            WriteClipboardWave(Path.Combine(directory, "长音轨.wav"), 48000, 2, 32 * 1024 * 1024);
            File.WriteAllText(Path.Combine(directory, "中文说明.txt"), "远程文件复制测试\r\n分层设计稿与音视频样本 🎧\r\n", new UTF8Encoding(false));
        }
        private static void WriteClipboardWave(string path, int sampleRate, short channels, int bytes)
        {
            using (var file = File.Create(path))
            using (var writer = new BinaryWriter(file))
            {
                writer.Write(Encoding.ASCII.GetBytes("RIFF")); writer.Write(36 + bytes);
                writer.Write(Encoding.ASCII.GetBytes("WAVEfmt ")); writer.Write(16); writer.Write((short)1);
                writer.Write(channels); writer.Write(sampleRate); writer.Write(sampleRate * channels * 2);
                writer.Write((short)(channels * 2)); writer.Write((short)16);
                writer.Write(Encoding.ASCII.GetBytes("data")); writer.Write(bytes);
                var samples = new short[1024 * channels];
                for (int frame = 0; frame < 1024; frame++)
                    for (int channel = 0; channel < channels; channel++)
                        samples[frame * channels + channel] = (short)(6000 * Math.Sin(2 * Math.PI * frame / 128 + channel));
                var block = new byte[samples.Length * 2]; Buffer.BlockCopy(samples, 0, block, 0, block.Length);
                for (int position = 0; position < bytes; position += block.Length)
                    writer.Write(block, 0, Math.Min(block.Length, bytes - position));
            }
        }
        internal static byte[] ClipboardSampleDigest(string path)
        {
            using (var source = File.OpenRead(FileExchange.PathForIo(path))) using (var sha = SHA256.Create()) return sha.ComputeHash(source);
        }
    }
}
