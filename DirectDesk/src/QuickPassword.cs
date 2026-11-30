using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;

namespace DirectDesk
{
    internal sealed class QuickPassword
    {
        private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789";
        private const int Length = 8;
        // Published 1.6.0 invitations are decoded only when connecting to an older host.
        private const string Heads = "青白金银红蓝绿紫黄橙黑灰粉雪霜冰春夏秋冬星月云海山林晨夜晴暖彩玉";
        private const string Tails = "猫狗兔鹿狐熊虎狮狼豹马牛羊猪猴鼠鸡鸭鹅鸥鹤燕雀鹰鹭鱼鲸鲤虾蟹蛙龟蜂蝶蝉龙凤竹松梅兰菊荷桃梨杏柳枫柏茶豆米麦瓜果叶花芽舟帆桥灯铃鼓";
        private const string LegacyAlphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        private const ulong WordCombinations = 1UL << 33;
        internal readonly string Code;
        private QuickPassword(string code) { Code=code; }
        private static bool IsCurrent(string value)
        {
            if(value.Length!=Length) return false;
            bool upper=false,lower=false,digit=false;
            foreach(char c in value)
            {
                if(Alphabet.IndexOf(c)<0) return false;
                if(c>='a' && c<='z') lower=true;
                else if(c>='A' && c<='Z') upper=true;
                else digit=true;
            }
            return upper && lower && digit;
        }
        internal static QuickPassword Generate()
        {
            using (var random=RandomNumberGenerator.Create())
            {
                var data=new byte[32]; var letters=new char[Length]; int used=0;
                int limit=256-256%Alphabet.Length;
                while(true)
                {
                    random.GetBytes(data);
                    foreach(byte b in data)
                    {
                        if(b>=limit) continue;
                        letters[used++]=Alphabet[b%Alphabet.Length];
                        if(used!=Length) continue;
                        string code=new string(letters);
                        if(IsCurrent(code)) return new QuickPassword(code);
                        used=0;
                    }
                }
            }
        }
        internal static bool TryParse(string input,out QuickPassword result)
        {
            result=null;
            if (string.IsNullOrEmpty(input) || input.Length>128) return false;
            input=input.Trim();
            if(IsCurrent(input)) { result=new QuickPassword(input); return true; }
            string text=new string(input.Where(c=>!char.IsWhiteSpace(c) && c!='-' && c!='·').ToArray());
            if (text.Length!=9) return false;
            ulong value=0;
            if (Heads.IndexOf(text[0])>=0)
            {
                for(int i=0;i<6;i+=2)
                {
                    int first=Heads.IndexOf(text[i]),last=Tails.IndexOf(text[i+1]);
                    if(first<0 || last<0) return false;
                    value=(value<<11) | (uint)(first*64+last);
                }
                if(!text.Substring(6).All(c=>c>='0' && c<='9')) return false;
                value=value*1000+uint.Parse(text.Substring(6),CultureInfo.InvariantCulture);
            }
            else
            {
                foreach(char c in text.ToUpperInvariant().Replace('O','0').Replace('I','1').Replace('L','1'))
                {
                    int digit=LegacyAlphabet.IndexOf(c); if(digit<0) return false; value=(value<<5) | (uint)digit;
                }
                if(value>=WordCombinations*1000) return false;
            }
            var symbols=new char[9];
            for(int i=symbols.Length-1;i>=0;i--) { symbols[i]=LegacyAlphabet[(int)(value & 31)]; value >>= 5; }
            string compact=new string(symbols);
            result=new QuickPassword(compact.Substring(0,3)+"-"+compact.Substring(3,3)+"-"+compact.Substring(6));
            return true;
        }
        internal static bool TryParseEntered(string input,out QuickPassword result)
        {
            if(TryParse(input,out result)) return true;
            if(string.IsNullOrEmpty(input) || input.Length>128) return false;
            string text=new string(input.Trim().Select(c=>c>='\uFF01' && c<='\uFF5E' ? (char)(c-0xFEE0) : c).ToArray());
            var groups=text.Split((char[])null,StringSplitOptions.RemoveEmptyEntries);
            if(groups.Length==2 && groups.All(g=>g.Length==4)) text=groups[0]+groups[1];
            if(!IsCurrent(text)) return false;
            result=new QuickPassword(text); return true;
        }
        internal static bool SplitInvite(string input,out IPEndPoint endpoint,out QuickPassword password)
        {
            endpoint=null; password=null; string text=(input ?? "").Trim();
            if(text.Length>256) return false;
            int split=text.IndexOfAny(new[]{'/','／'});
            if(split<0) split=Array.FindIndex(text.ToCharArray(),char.IsWhiteSpace);
            return split>0 && Pairing.Address(text.Substring(0,split),out endpoint) && TryParseEntered(text.Substring(split+1),out password);
        }
    }
}
