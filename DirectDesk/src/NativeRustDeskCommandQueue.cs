using System;
using System.Globalization;
using System.Threading;

namespace DirectDesk
{
    internal sealed class NativeRustDeskCommandQueue
    {
        private const int Capacity = 256;
        private readonly Entry[] entries = new Entry[Capacity];
        private readonly object gate = new object();
        private int first, count;
        private bool completed;

        private struct Entry
        {
            internal readonly string Json;
            internal readonly int X, Y;

            internal Entry(string json,int x = 0,int y = 0)
            {
                Json = json;
                X = x;
                Y = y;
            }
        }

        internal bool TryAdd(string json)
        {
            if (json == null) throw new ArgumentNullException("json");
            lock (gate) return Append(new Entry(json));
        }

        internal bool TryMove(int x,int y)
        {
            lock (gate)
            {
                if (completed) return false;
                var move = new Entry(null,x,y);
                if (count != 0)
                {
                    int tail = (first + count - 1) % Capacity;
                    if (entries[tail].Json == null)
                    {
                        entries[tail] = move;
                        return true;
                    }
                }
                return Append(move);
            }
        }

        private bool Append(Entry entry)
        {
            if (completed || count == Capacity) return false;
            entries[(first + count) % Capacity] = entry;
            count++;
            Monitor.Pulse(gate);
            return true;
        }

        internal string Take()
        {
            Entry entry;
            lock (gate)
            {
                while (count == 0 && !completed) Monitor.Wait(gate);
                if (count == 0) return null;
                entry = entries[first];
                entries[first] = default(Entry);
                first = (first + 1) % Capacity;
                count--;
            }
            return entry.Json ?? string.Format(CultureInfo.InvariantCulture,
                "{{\"command\":\"mouse\",\"x\":{0},\"y\":{1},\"button\":0,\"down\":false,\"delta\":0}}",
                entry.X,entry.Y);
        }

        internal void CompleteAdding()
        {
            lock (gate)
            {
                completed = true;
                Monitor.PulseAll(gate);
            }
        }
    }
}
