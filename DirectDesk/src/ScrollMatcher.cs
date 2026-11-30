using System;
using System.Collections.Generic;
using System.Drawing;

namespace DirectDesk
{
    // A row fingerprint proposes a scroll offset. Only byte-identical pixels may be copied.
    internal sealed class ScrollMatcher
    {
        private readonly uint[] now, before;
        private readonly int[] anchors = new int[64];
        internal ScrollMatcher(int height) { now = new uint[height]; before = new uint[height]; }

        internal bool Find(Dib current, Dib previous, Rectangle area, out Rectangle destination, out int shift)
        {
            destination = Rectangle.Empty; shift = 0;
            if (area.Width < 192 || area.Height < 96 || area.Width * area.Height < 32768) return false;
            HashRows(current, area, now); HashRows(previous, area, before);
            int limit = Math.Min(320, area.Height / 2), count = 0;
            for (int bin = 0; bin < anchors.Length; bin++)
            {
                int start = Math.Max(1, bin*area.Height/anchors.Length), end = (bin+1)*area.Height/anchors.Length;
                for (int i = start; i < end; i++)
                    if (now[i] != before[i] && now[i] != now[i-1]) { anchors[count++] = i; break; }
            }
            if (count < 3) return false;
            int bestVotes = 2;
            for (int distance = 1; distance <= limit; distance++)
            {
                for (int delta = -distance; delta <= distance; delta += distance * 2)
                {
                    int votes = 0;
                    for (int a = 0; a < count; a++)
                    {
                        int i = anchors[a], old = i-delta;
                        if (old > 0 && old < area.Height && now[i] == before[old] && now[i-1] == before[old-1]) votes++;
                    }
                    if (votes > bestVotes) { bestVotes = votes; shift = delta; }
                }
            }
            if (shift == 0) return false;
            var overlap = Rectangle.Intersect(area, new Rectangle(area.X, area.Y+shift, area.Width, area.Height));
            destination = VerifiedRun(current, previous, overlap, shift, area.Height);
            if (!destination.IsEmpty) return true;
            // A stationary sidebar or scrollbar can share a damage tile with the moving document.
            int trim = Math.Min(96, area.Width / 8);
            overlap.Inflate(-trim,0);
            destination = VerifiedRun(current, previous, overlap, shift, area.Height);
            return !destination.IsEmpty;
        }
        private static unsafe void HashRows(Dib dib, Rectangle area, uint[] hashes)
        {
            for (int i = 0; i < area.Height; i++)
            {
                uint* row = (uint*)dib.Bits + (area.Y+i)*dib.Width + area.X;
                uint hash = 2166136261;
                for (int j = 0; j < 12; j++)
                    hash = unchecked((hash ^ (row[area.Width * (5+j*2) / 32] & Dib.RgbMask)) * 16777619);
                hashes[i] = hash;
            }
        }
        private static unsafe Rectangle VerifiedRun(Dib current, Dib previous, Rectangle area, int shift, int damageHeight)
        {
            int best = 0, end = 0, run = 0;
            for (int y = area.Top; y < area.Bottom; y++)
            {
                uint* a = (uint*)current.Bits + y*current.Width + area.X;
                uint* b = (uint*)previous.Bits + (y-shift)*previous.Width + area.X;
                int x = 0;
                while (x+1 < area.Width && ((*(ulong*)(a+x) ^ *(ulong*)(b+x)) & Dib.RgbPairMask) == 0) x += 2;
                bool equal = x == area.Width || (x == area.Width-1 && ((a[x] ^ b[x]) & Dib.RgbMask) == 0);
                run = equal ? run+1 : 0;
                if (run > best) { best = run; end = y+1; }
            }
            return best >= Math.Max(48,damageHeight/4) ? new Rectangle(area.X,end-best,area.Width,best) : Rectangle.Empty;
        }
        internal static List<Rectangle> Outside(Rectangle whole, Rectangle inside)
        {
            var result = new List<Rectangle>(4);
            if (whole.Top < inside.Top) result.Add(Rectangle.FromLTRB(whole.Left,whole.Top,whole.Right,inside.Top));
            if (inside.Bottom < whole.Bottom) result.Add(Rectangle.FromLTRB(whole.Left,inside.Bottom,whole.Right,whole.Bottom));
            if (whole.Left < inside.Left) result.Add(Rectangle.FromLTRB(whole.Left,inside.Top,inside.Left,inside.Bottom));
            if (inside.Right < whole.Right) result.Add(Rectangle.FromLTRB(inside.Right,inside.Top,whole.Right,inside.Bottom));
            return result;
        }
    }
}
