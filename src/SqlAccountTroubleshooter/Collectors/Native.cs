using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SqlAccountTroubleshooter.Core;

namespace SqlAccountTroubleshooter.Collectors;

[SupportedOSPlatform("windows")]
internal static class Native
{
    private const int AF_INET = 2, AF_INET6 = 23, TCP_TABLE_OWNER_PID_ALL = 5;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int dwOutBufLen, bool sort, int ipVersion, int tblClass, uint reserved);

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW_OWNER_PID { public uint state, localAddr; public uint localPort; public uint remoteAddr; public uint remotePort; public uint owningPid; }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct MIB_TCP6ROW_OWNER_PID
    {
        public fixed byte localAddr[16]; public uint localScopeId; public uint localPort;
        public fixed byte remoteAddr[16]; public uint remoteScopeId; public uint remotePort;
        public uint state; public uint owningPid;
    }

    private static readonly string[] States = { "?", "CLOSED", "LISTEN", "SYN_SENT", "SYN_RCVD", "ESTABLISHED", "FIN_WAIT1", "FIN_WAIT2", "CLOSE_WAIT", "CLOSING", "LAST_ACK", "TIME_WAIT", "DELETE_TCB" };

    private static int Port(uint p) => (int)(((p & 0xFF) << 8) | ((p >> 8) & 0xFF));
    private static string State(uint s) => s < States.Length ? States[s] : "?";

    /// <summary>All TCP connections (IPv4 and IPv6) with their owning process id.</summary>
    public static unsafe List<TcpConnection> GetTcpTable()
    {
        var list = new List<TcpConnection>();
        foreach (var family in new[] { AF_INET, AF_INET6 })
        {
            const uint ERROR_INSUFFICIENT_BUFFER = 122;
            var size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, TCP_TABLE_OWNER_PID_ALL, 0);
            var buf = IntPtr.Zero;
            try
            {
                // The table can grow between the size query and the read: retry with margin, a bounded number of times.
                uint rc = ERROR_INSUFFICIENT_BUFFER;
                for (var attempt = 0; attempt < 5 && rc == ERROR_INSUFFICIENT_BUFFER; attempt++)
                {
                    if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
                    size += 16 * 1024;
                    buf = Marshal.AllocHGlobal(size);
                    rc = GetExtendedTcpTable(buf, ref size, false, family, TCP_TABLE_OWNER_PID_ALL, 0);
                }
                if (rc != 0) throw new System.ComponentModel.Win32Exception((int)rc);
                var count = Marshal.ReadInt32(buf);
                var rowPtr = buf + 4;
                if (family == AF_INET)
                {
                    for (var i = 0; i < count; i++)
                    {
                        var r = Marshal.PtrToStructure<MIB_TCPROW_OWNER_PID>(rowPtr + i * sizeof(MIB_TCPROW_OWNER_PID));
                        list.Add(new TcpConnection((int)r.owningPid, new IPAddress(r.localAddr).ToString(), Port(r.localPort),
                            new IPAddress(r.remoteAddr).ToString(), Port(r.remotePort), State(r.state)));
                    }
                }
                else
                {
                    for (var i = 0; i < count; i++)
                    {
                        var r = Marshal.PtrToStructure<MIB_TCP6ROW_OWNER_PID>(rowPtr + i * sizeof(MIB_TCP6ROW_OWNER_PID));
                        var la = new IPAddress(new ReadOnlySpan<byte>(r.localAddr, 16));
                        var ra = new IPAddress(new ReadOnlySpan<byte>(r.remoteAddr, 16));
                        list.Add(new TcpConnection((int)r.owningPid, la.ToString(), Port(r.localPort), ra.ToString(), Port(r.remotePort), State(r.state)));
                    }
                }
            }
            finally { if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf); }
        }
        return list;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad; public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    public static double MemoryAvailablePercent()
    {
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref m)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return m.ullTotalPhys == 0 ? 0 : 100.0 * m.ullAvailPhys / m.ullTotalPhys;
    }

    private sealed class SafeServiceHandle : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeServiceHandle() : base(true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeServiceHandle OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeServiceHandle OpenServiceW(SafeServiceHandle scm, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr h);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(SafeServiceHandle hService, int infoLevel, IntPtr lpBuffer, int cbBufSize, out int pcbBytesNeeded);

    /// <summary>
    /// State and PID with the least rights (SC_MANAGER_CONNECT + SERVICE_QUERY_STATUS), so a normal user sees a
    /// running service as running. Not installed is reported only on ERROR_SERVICE_DOES_NOT_EXIST.
    /// </summary>
    public static (ServiceRunState State, int? Pid) QueryService(string name)
    {
        const uint SC_MANAGER_CONNECT = 0x1, SERVICE_QUERY_STATUS = 0x4;
        const int ERROR_ACCESS_DENIED = 5, ERROR_SERVICE_DOES_NOT_EXIST = 1060, SERVICE_RUNNING = 4;
        using var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        using var svc = OpenServiceW(scm, name, SERVICE_QUERY_STATUS);
        if (svc.IsInvalid)
        {
            var err = Marshal.GetLastWin32Error();
            if (err == ERROR_SERVICE_DOES_NOT_EXIST) return (ServiceRunState.NotInstalled, null);
            if (err == ERROR_ACCESS_DENIED) throw new UnauthorizedAccessException();
            throw new System.ComponentModel.Win32Exception(err);
        }
        const int size = 36; // SERVICE_STATUS_PROCESS
        var buf = Marshal.AllocHGlobal(size);
        try
        {
            if (!QueryServiceStatusEx(svc, 0, buf, size, out _)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            var state = Marshal.ReadInt32(buf, 4) == SERVICE_RUNNING ? ServiceRunState.Running : ServiceRunState.Stopped;
            var pid = Marshal.ReadInt32(buf, 28);
            return (state, state == ServiceRunState.Running && pid != 0 ? pid : null);
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    // ---------- process image path and loaded modules (round 4) ----------

    private sealed class SafeProcessHandle2 : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeProcessHandle2() : base(true) { }
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle2 OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr h);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle2 h, int flags, char[] name, ref int size);

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EnumProcessModulesEx(SafeProcessHandle2 h, IntPtr[]? modules, int cb, out int needed, uint filter);

    [DllImport("psapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int GetModuleFileNameExW(SafeProcessHandle2 h, IntPtr module, char[] name, int size);

    /// <summary>Executable path of a process with the least right (PROCESS_QUERY_LIMITED_INFORMATION). Never reported.</summary>
    public static string? ProcessImagePath(int pid)
    {
        const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        using var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h.IsInvalid) return null;
        var buf = new char[32768];
        var size = buf.Length;
        return QueryFullProcessImageNameW(h, 0, buf, ref size) ? new string(buf, 0, size) : null;
    }

    /// <summary>
    /// Paths of all modules loaded in a process, 32- or 64-bit (LIST_MODULES_ALL). Needs PROCESS_QUERY_INFORMATION |
    /// PROCESS_VM_READ; access denied or any failure returns null (= unknown). Paths stay in memory only.
    /// </summary>
    public static List<string>? LoadedModules(int pid)
    {
        const uint PROCESS_QUERY_INFORMATION = 0x400, PROCESS_VM_READ = 0x10, LIST_MODULES_ALL = 0x3;
        using var h = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, false, pid);
        if (h.IsInvalid) return null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (!EnumProcessModulesEx(h, null, 0, out var needed, LIST_MODULES_ALL) || needed <= 0) return null;
            var count = needed / IntPtr.Size + 16; // margin: modules can load between the calls
            var mods = new IntPtr[count];
            if (!EnumProcessModulesEx(h, mods, count * IntPtr.Size, out var needed2, LIST_MODULES_ALL)) return null;
            if (needed2 > count * IntPtr.Size) continue;
            var list = new List<string>();
            var name = new char[1024];
            for (var i = 0; i < needed2 / IntPtr.Size; i++)
            {
                var len = GetModuleFileNameExW(h, mods[i], name, name.Length);
                if (len > 0) list.Add(new string(name, 0, len));
            }
            return list;
        }
        return null;
    }
}
