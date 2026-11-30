using System;
using System.IO;
using System.Runtime.InteropServices;

namespace DirectDesk
{
    internal sealed class WindowsAudioFormat
    {
        internal readonly int Rate, Channels, Bits, Block;
        internal readonly bool Float;
        internal readonly uint Mask;
        internal WindowsAudioFormat(int rate,int channels,int bits,bool floating,uint mask)
        {
            if (rate < 8000 || rate > 384000 || channels < 1 || channels > 32 ||
                (floating ? bits != 32 && bits != 64 : bits != 8 && bits != 16 && bits != 24 && bits != 32))
                throw new InvalidDataException("音频设备使用了不支持的采样格式。");
            Rate=rate; Channels=channels; Bits=bits; Float=floating; Mask=mask; Block=channels*bits/8;
        }
        internal static WindowsAudioFormat FromMix(IntPtr data)
        {
            int tag=(ushort)Marshal.ReadInt16(data), channels=(ushort)Marshal.ReadInt16(data,2);
            int rate=Marshal.ReadInt32(data,4), bits=(ushort)Marshal.ReadInt16(data,14);
            uint mask=0;
            if(tag==0xFFFE)
            {
                if((ushort)Marshal.ReadInt16(data,16)<22) throw new InvalidDataException("音频设备格式描述不完整。");
                var sub=(Guid)Marshal.PtrToStructure(IntPtr.Add(data,24),typeof(Guid));
                if(sub==new Guid("00000001-0000-0010-8000-00aa00389b71")) tag=1;
                else if(sub==new Guid("00000003-0000-0010-8000-00aa00389b71")) tag=3;
                mask=unchecked((uint)Marshal.ReadInt32(data,20));
            }
            if(tag!=1 && tag!=3) throw new InvalidDataException("音频设备没有提供 PCM 或浮点音频。");
            var format=new WindowsAudioFormat(rate,channels,bits,tag==3,mask);
            if((ushort)Marshal.ReadInt16(data,12)!=format.Block) throw new InvalidDataException("音频设备的声道布局无效。");
            return format;
        }
        internal static IntPtr WireFormat(int channels)
        {
            IntPtr fmt=Marshal.AllocCoTaskMem(18);
            Marshal.WriteInt16(fmt,0,1); Marshal.WriteInt16(fmt,2,(short)channels);
            Marshal.WriteInt32(fmt,4,WindowsAudio.SampleRate); Marshal.WriteInt32(fmt,8,WindowsAudio.SampleRate*channels*2);
            Marshal.WriteInt16(fmt,12,(short)(channels*2)); Marshal.WriteInt16(fmt,14,16); Marshal.WriteInt16(fmt,16,0);
            return fmt;
        }
    }
    internal static class WindowsAudioSamples
    {
        internal static int LevelAndVolume(byte[] data,int length,int volume)
        {
            int peak=0;
            for(int i=0;i<length;i+=2)
            {
                int sample=(short)(data[i]|data[i+1]<<8);
                if(volume!=100) { sample=sample*volume/100; data[i]=(byte)sample; data[i+1]=(byte)(sample>>8); }
                peak=Math.Max(peak,Math.Abs(sample));
            }
            return (peak*100+16384)/32768;
        }
    }
    // The mix format belongs to the endpoint. Convert each packet without resetting phase at WASAPI or network boundaries.
    internal sealed class WindowsAudioConverter
    {
        private readonly WindowsAudioFormat source;
        private readonly int channels;
        private readonly Action<byte[]> output;
        private readonly double[] left,right;
        private byte[] packet;
        private int position,phase;
        private double lastL,lastR,sumL,sumR;
        private bool first=true;
        internal WindowsAudioConverter(WindowsAudioFormat format,int destinationChannels,Action<byte[]> emit)
        {
            source=format; channels=destinationChannels; output=emit;
            if(channels!=1 && channels!=2) throw new ArgumentOutOfRangeException("destinationChannels");
            left=new double[format.Channels]; right=new double[format.Channels];
            uint mask=format.Mask;
            if(mask==0) mask=format.Channels==4?0x33u:format.Channels==8?0x63fu:uint.MaxValue;
            int bit=0; double leftSum=0,rightSum=0;
            for(int i=0;i<format.Channels;i++)
            {
                while(bit<32 && (mask&(1u<<bit))==0) bit++;
                double l=0,r=0;
                if(format.Channels==1) l=r=1;
                else switch(bit)
                {
                    case 0: l=1; break;
                    case 1: r=1; break;
                    case 2: l=r=0.707; break;
                    case 3: break; // Do not fold the separate low-frequency channel into voice or stereo.
                    case 4: case 6: case 9: l=0.707; break;
                    case 5: case 7: case 10: r=0.707; break;
                    default: l=r=0.5; break;
                }
                left[i]=l; right[i]=r; leftSum+=l; rightSum+=r; bit++;
            }
            for(int i=0;i<left.Length;i++){ left[i]/=Math.Max(1,leftSum); right[i]/=Math.Max(1,rightSum); }
            packet=new byte[WindowsAudio.PacketFrames*channels*2];
        }
        internal void Reset() { position=phase=0; first=true; sumL=sumR=0; }
        internal void Write(byte[] data,int frames,bool silence)
        {
            if(frames<0 || (!silence && (data==null || (long)frames*source.Block>data.Length))) throw new InvalidDataException("音频数据长度无效。");
            int step=source.Bits/8, at=0;
            for(int frame=0;frame<frames;frame++)
            {
                double l=0,r=0;
                if(!silence)
                {
                    for(int c=0;c<source.Channels;c++,at+=step) { double v=Read(data,at); l+=v*left[c]; r+=v*right[c]; }
                }
                if(source.Rate==WindowsAudio.SampleRate) Emit(l,r);
                else if(source.Rate>WindowsAudio.SampleRate)
                {
                    // Average source intervals when downsampling, including a fractional frame at each boundary.
                    int remain=WindowsAudio.SampleRate;
                    while(remain>0)
                    {
                        int take=Math.Min(source.Rate-phase,remain);
                        sumL+=l*take; sumR+=r*take; phase+=take; remain-=take;
                        if(phase==source.Rate){ Emit(sumL/phase,sumR/phase); phase=0; sumL=sumR=0; }
                    }
                }
                else
                {
                    if(first){lastL=l;lastR=r;first=false;}
                    while(phase<WindowsAudio.SampleRate)
                    {
                        double frac=(double)phase/WindowsAudio.SampleRate;
                        Emit(lastL+(l-lastL)*frac,lastR+(r-lastR)*frac); phase+=source.Rate;
                    }
                    phase-=WindowsAudio.SampleRate; lastL=l;lastR=r;
                }
            }
        }
        private double Read(byte[] d,int i)
        {
            if(source.Float)
            {
                double value=source.Bits==32?BitConverter.ToSingle(d,i):BitConverter.ToDouble(d,i);
                return double.IsNaN(value) || double.IsInfinity(value) ? 0 : Math.Max(-1,Math.Min(1,value));
            }
            if(source.Bits==8) return (d[i]-128)/128.0;
            if(source.Bits==16) return (short)(d[i]|d[i+1]<<8)/32768.0;
            if(source.Bits==24) return ((d[i]<<8|d[i+1]<<16|d[i+2]<<24)>>8)/8388608.0;
            return BitConverter.ToInt32(d,i)/2147483648.0;
        }
        private void Emit(double l,double r)
        {
            if(channels==1) Put((l+r)*0.5); else {Put(l);Put(r);}
            if(position!=packet.Length) return;
            var ready=packet; packet=new byte[ready.Length]; position=0; output(ready);
        }
        private void Put(double value)
        {
            int sample=(int)Math.Max(-32768,Math.Min(32767,Math.Round(value*32768)));
            packet[position++]=(byte)sample; packet[position++]=(byte)(sample>>8);
        }
    }
}
