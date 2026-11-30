using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

// A development probe for the Windows x64 release core. The production client does not use this entry point.
internal static class NativeCoreProbe
{
    private const uint SearchDllDirectory = 0x00000100;
    private const uint SearchSystem32 = 0x00000800;
    private const long DiagnosticPort = 1;
    private const string CoreSha256 = "05B647CF443BBB2851059D0D0D19FB450FD8096AB453DF84C464BF5A9C99E563";
    private static readonly ManualResetEvent VersionComplete = new ManualResetEvent(false);
    private static readonly PostObject ReceiveVersion = OnVersion;
    private static string version;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr LoadLibraryExW(string file, IntPtr reserved, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr module);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private delegate int GetAppName([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder text, int capacity);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool PostObject(long port, IntPtr envelope);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetPostObject(PostObject callback);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void QueryVersion(long port);

    private static int Main(string[] args)
    {
        try
        {
            if (args.Length != 1 || !Environment.Is64BitProcess)
                throw new ArgumentException("Pass the extracted librustdesk.dll path to the x64 probe.");
            string file = Path.GetFullPath(args[0]);
            if (!string.Equals(Path.GetFileName(file), "librustdesk.dll", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Expected librustdesk.dll.");
            using (var input = File.OpenRead(file))
            using (var sha = SHA256.Create())
            {
                string digest = BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "");
                if (!string.Equals(digest, CoreSha256, StringComparison.Ordinal))
                    throw new InvalidDataException("Core SHA-256 does not match.");
                // Keep this file open for reading while the Windows loader maps the verified image.
                IntPtr module = LoadLibraryExW(file, IntPtr.Zero, SearchDllDirectory | SearchSystem32);
                if (module == IntPtr.Zero) throw new Win32Exception();
                bool runtimeStarted = false;
                try
                {
                    var getName = (GetAppName)Marshal.GetDelegateForFunctionPointer(
                        RequireExport(module, "get_rustdesk_app_name"), typeof(GetAppName));
                    var name = new StringBuilder(512);
                    if (getName(name, name.Capacity) != 0 || name.ToString() != "RustDesk")
                        throw new InvalidDataException("Unexpected result from RustDesk's native application-name API.");
                    foreach (string export in new[] {
                        "wire_main_get_my_id", "wire_main_get_connect_status", "wire_session_add_sync",
                        "wire_session_start", "wire_session_login", "session_get_rgba", "wire_session_next_rgba",
                        "wire_session_close", "store_dart_post_cobject"
                    }) RequireExport(module, export);
                    var setCallback = (SetPostObject)Marshal.GetDelegateForFunctionPointer(
                        RequireExport(module, "store_dart_post_cobject"), typeof(SetPostObject));
                    var queryVersion = (QueryVersion)Marshal.GetDelegateForFunctionPointer(
                        RequireExport(module, "wire_main_get_version"), typeof(QueryVersion));
                    runtimeStarted = true;
                    setCallback(ReceiveVersion);
                    queryVersion(DiagnosticPort);
                    if (!VersionComplete.WaitOne(3000) || version != "1.5.3")
                        throw new InvalidDataException("The version query did not return RustDesk 1.5.3.");
                    Console.WriteLine("PASS: {0} {1} loaded in-process, with a native callback and session exports.", name, version);
                }
                finally
                {
                    // FRB owns worker threads after the query starts. Retain the module until this probe exits.
                    if (!runtimeStarted) FreeLibrary(module);
                }
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    private static bool OnVersion(long port, IntPtr envelope)
    {
        if (port != DiagnosticPort || envelope == IntPtr.Zero) return false;
        try
        {
            // The pinned x64 Dart_CObject ABI places its union at offset eight.
            // A successful Flutter Rust Bridge envelope contains [0, version string].
            if (Marshal.ReadInt32(envelope) != 6 || Marshal.ReadInt64(envelope, 8) != 2) return false;
            IntPtr elements = Marshal.ReadIntPtr(envelope, 16);
            if (elements == IntPtr.Zero) return false;
            IntPtr status = Marshal.ReadIntPtr(elements);
            IntPtr value = Marshal.ReadIntPtr(elements, IntPtr.Size);
            if (status == IntPtr.Zero || value == IntPtr.Zero) return false;
            int statusType = Marshal.ReadInt32(status);
            if ((statusType != 2 && statusType != 3) || Marshal.ReadInt32(status, 8) != 0 ||
                Marshal.ReadInt32(value) != 5) return false;
            IntPtr stringAddress = Marshal.ReadIntPtr(value, 8);
            if (stringAddress == IntPtr.Zero) return false;
            byte[] bytes = new byte[16];
            for (int i = 0; i < bytes.Length; i++)
            {
                byte next = Marshal.ReadByte(stringAddress, i);
                if (next == 0)
                {
                    version = Encoding.ASCII.GetString(bytes, 0, i);
                    return true;
                }
                bytes[i] = next;
            }
            return false;
        }
        catch { return false; }
        finally { VersionComplete.Set(); }
    }

    private static IntPtr RequireExport(IntPtr module, string name)
    {
        IntPtr address = GetProcAddress(module, name);
        if (address == IntPtr.Zero) throw new EntryPointNotFoundException(name);
        return address;
    }
}
