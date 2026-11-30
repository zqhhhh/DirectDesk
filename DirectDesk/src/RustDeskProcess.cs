using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DirectDesk
{
    internal sealed class RustDeskProcess : IDisposable
    {
        private const uint CreateSuspended = 0x00000004;
        private const uint CreateNoWindow = 0x08000000;
        private const uint KillOnJobClose = 0x00002000;
        private const int BasicAccounting = 1;
        private const int ExtendedLimits = 9;
        private const uint QueryProcess = 0x00001000;
        private const uint Synchronize = 0x00100000;
        private const uint WaitTimeout = 0x00000102;
        private readonly object gate = new object();
        private readonly SafeFileHandle job;

        private RustDeskProcess(SafeFileHandle handle) { job = handle; }

        internal static RustDeskProcess OwnRunning(Process process)
        {
            var handle=CreateJobObjectW(IntPtr.Zero,null);
            try
            {
                if(handle.IsInvalid) throw StartError("无法创建跨网引擎的进程容器。");
                var limits=new ExtendedLimitInformation();
                limits.Basic.LimitFlags=KillOnJobClose;
                if(!SetInformationJobObject(handle,ExtendedLimits,ref limits,SizeOf<ExtendedLimitInformation>()))
                    throw StartError("无法设置跨网引擎的退出规则。");
                using(var child=new SafeFileHandle(process.Handle,false))
                    if(!AssignProcessToJobObject(handle,child)) throw StartError("无法管理跨网引擎的进程。");
                return new RustDeskProcess(handle);
            }
            catch { handle.Dispose(); throw; }
        }

        internal static RustDeskProcess Start(string executable, string arguments)
        {
            if (string.IsNullOrEmpty(executable) || !Path.IsPathRooted(executable) ||
                !string.Equals(executable, Path.GetFullPath(executable), StringComparison.OrdinalIgnoreCase) ||
                executable.IndexOf('"') >= 0)
                throw new ArgumentException("请提供跨网连接组件的完整程序路径。", "executable");
            if (arguments != null && arguments.IndexOf('\0') >= 0)
                throw new ArgumentException("跨网连接组件的启动参数无效。", "arguments");

            var commandLine = new StringBuilder("\"" + executable + "\"");
            if (!string.IsNullOrEmpty(arguments)) commandLine.Append(' ').Append(arguments);
            var handle = CreateJobObjectW(IntPtr.Zero, null);
            bool transferOwnership = false;
            try
            {
                if (handle.IsInvalid) throw StartError("无法创建跨网连接组件的进程容器。");
                var limits = new ExtendedLimitInformation();
                limits.Basic.LimitFlags = KillOnJobClose;
                if (!SetInformationJobObject(handle, ExtendedLimits, ref limits, SizeOf<ExtendedLimitInformation>()))
                    throw StartError("无法设置跨网连接组件的进程退出规则。");

                var startup = new StartupInfo { Size = SizeOf<StartupInfo>() };
                ProcessInformation info;
                if (!CreateProcessW(executable, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                    CreateSuspended | CreateNoWindow, IntPtr.Zero, Path.GetDirectoryName(executable), ref startup, out info))
                    throw StartError("无法启动跨网连接组件。");

                using (var process = new SafeFileHandle(info.Process, true))
                using (var thread = new SafeFileHandle(info.Thread, true))
                {
                    // The wrapper can spawn a child immediately, so it must enter the job before any code runs.
                    if (!AssignProcessToJobObject(handle, process))
                    {
                        var error = StartError("无法安全管理跨网连接组件的进程。");
                        TerminateProcess(process, 1);
                        throw error;
                    }
                    if (ResumeThread(thread) == uint.MaxValue) throw StartError("无法运行跨网连接组件。");
                }
                var owner = new RustDeskProcess(handle);
                transferOwnership = true;
                return owner;
            }
            finally
            {
                if (!transferOwnership) handle.Dispose();
            }
        }

        internal bool Owns(uint pid)
        {
            if (pid == 0) return false;
            lock (gate)
            {
                if (job.IsClosed) return false;
                using (var process = OpenProcess(QueryProcess | Synchronize, false, pid))
                {
                    bool member;
                    return !process.IsInvalid && IsProcessInJob(process, job, out member) && member &&
                        WaitForSingleObject(process, 0) == WaitTimeout;
                }
            }
        }

        internal bool IsRunning
        {
            get
            {
                lock (gate)
                {
                    AccountingInformation information;
                    return !job.IsClosed && QueryInformationJobObject(job, BasicAccounting, out information,
                        SizeOf<AccountingInformation>(), IntPtr.Zero) && information.ActiveProcesses != 0;
                }
            }
        }

        public void Dispose()
        {
            lock (gate) job.Dispose();
        }

        private static uint SizeOf<T>() { return (uint)Marshal.SizeOf(typeof(T)); }

        private static Win32Exception StartError(string message)
        {
            int error = Marshal.GetLastWin32Error();
            return new Win32Exception(error, message + " Windows 错误 " + error + "。");
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfo
        {
            public uint Size;
            public IntPtr Reserved, Desktop, Title;
            public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
            public ushort ShowWindow, ReservedBytes;
            public IntPtr ReservedBuffer, StandardInput, StandardOutput, StandardError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr Process, Thread;
            public uint ProcessId, ThreadId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimitInformation
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass, SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimitInformation
        {
            public BasicLimitInformation Basic;
            public IoCounters Io;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AccountingInformation
        {
            public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
            public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass,
            ref ExtendedLimitInformation information, uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool QueryInformationJobObject(SafeFileHandle job, int informationClass,
            out AccountingInformation information, uint length, IntPtr returnLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool CreateProcessW(string application, StringBuilder commandLine,
            IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles, uint flags, IntPtr environment,
            string currentDirectory, ref StartupInfo startup, out ProcessInformation information);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeFileHandle process);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint ResumeThread(SafeFileHandle thread);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(SafeFileHandle process, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeFileHandle OpenProcess(uint access, bool inherit, uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool IsProcessInJob(SafeFileHandle process, SafeFileHandle job,
            [MarshalAs(UnmanagedType.Bool)] out bool result);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(SafeFileHandle handle, uint milliseconds);
    }
}
