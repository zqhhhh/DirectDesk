using System;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DirectDesk
{
    internal static class DeviceCode
    {
        private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        private const int DataLength = 7;
        private const int CompactLength = 1 + DataLength + 1;

        internal static string Encode(IPAddress address)
        {
            if (address == null || address.AddressFamily != AddressFamily.InterNetwork) return null;
            byte[] bytes = address.GetAddressBytes();
            if (bytes[0] == 0 || bytes[0] >= 224) return null;
            uint value = 0;
            foreach (byte part in bytes) value = (value << 8) | part;
            var symbols = new char[CompactLength];
            symbols[0] = 'L';
            for (int i = DataLength; i > 0; i--)
            {
                symbols[i] = Alphabet[(int)(value & 31)];
                value >>= 5;
            }
            symbols[CompactLength-1] = Alphabet[Checksum(new string(symbols))];
            return new string(symbols).Insert(4,"-");
        }

        internal static bool TryParse(string input,out IPEndPoint endpoint)
        {
            endpoint = null;
            string code = Compact(input);
            if (code.Length != CompactLength || code[0] != 'L') return false;
            uint address = 0;
            for (int i = 1; i <= DataLength; i++)
            {
                int digit = Alphabet.IndexOf(code[i]);
                if (digit < 0 || (i == 1 && digit > 3)) return false;
                address = (address << 5) | (uint)digit;
            }
            if (code[CompactLength-1] != Alphabet[Checksum(code)] || (address >> 24) == 0 || (address >> 24) >= 224)
                return false;
            byte[] bytes = { (byte)(address >> 24), (byte)(address >> 16), (byte)(address >> 8), (byte)address };
            endpoint = new IPEndPoint(new IPAddress(bytes),Link.DefaultPort);
            return true;
        }

        internal static bool IsCompleteCandidate(string input)
        {
            string code = Compact(input);
            return code.Length == CompactLength && code[0] == 'L';
        }

        internal static bool IsEntering(string input)
        {
            string code = Compact(input);
            if (code.Length == 0 || code.Length > CompactLength || code[0] != 'L') return false;
            for (int i = 1; i < code.Length; i++)
                if (Alphabet.IndexOf(code[i]) < 0) return false;
            return true;
        }

        private static int Checksum(string code)
        {
            // Rotate the five-bit state before each symbol so a single substituted symbol always changes the checksum.
            int value = 0;
            for (int i = 1; i <= DataLength; i++)
                value = (((value << 1) | (value >> 4)) & 31) ^ Alphabet.IndexOf(code[i]);
            return value;
        }

        private static string Compact(string input)
        {
            if (input == null || input.Length > 32) return "";
            var code = new StringBuilder(CompactLength);
            foreach (char entered in input.Trim())
            {
                char c = entered >= '！' && entered <= '～' ? (char)(entered - 0xFEE0) : entered;
                if (c == '-' || c == ' ' || c == '\t' || c == '\u00A0' || c == '\u202F' || c == '\u3000') continue;
                code.Append(char.ToUpperInvariant(c));
            }
            return code.ToString();
        }
    }
}
