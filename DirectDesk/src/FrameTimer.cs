using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace DirectDesk
{
    internal sealed class FrameTimer : WaitHandle
    {
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern SafeWaitHandle CreateWaitableTimerExW(IntPtr attributes, IntPtr name, uint flags, uint access);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period, IntPtr callback, IntPtr argument, bool resume);

        private readonly WaitHandle[] waits;
        private long deadline;
        private int previousRate;
        internal FrameTimer(WaitHandle finished)
        {
            const uint synchronizeAndModify = 0x100002;
            var handle = CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, 2, synchronizeAndModify);
            if (handle.IsInvalid)
            {
                handle.Dispose();
                handle = CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, 0, synchronizeAndModify);
            }
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(error);
            }
            SafeWaitHandle = handle; waits = new WaitHandle[] { finished, this };
        }
        internal void WaitForNext(long started, int rate)
        {
            long period = (Stopwatch.Frequency + rate / 2) / rate;
            // Accumulate deadlines to avoid drift. After a stall, resume with the current frame.
            if (rate != previousRate || started - deadline >= period) deadline = started;
            previousRate = rate; deadline += period;
            long remaining = deadline - Stopwatch.GetTimestamp();
            if (remaining <= 0) return;
            long due = -Math.Max(1, remaining * TimeSpan.TicksPerSecond / Stopwatch.Frequency);
            if (!SetWaitableTimer(SafeWaitHandle, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            WaitAny(waits);
        }
    }
}
