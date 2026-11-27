using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SysGlass.Services.WindowFlash;

/// <summary>실행 중인 프로세스에서 경로·부모·명령줄·시작/종료 시각을 직접 읽는다(ETW 정보가 없거나 늦을 때의 보완).</summary>
internal static class ProcessQuery
{
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, SYNCHRONIZE = 0x00100000;
    private const int ProcessBasicInformation = 0, ProcessCommandLineInformation = 60;
    private const int STATUS_INFO_LENGTH_MISMATCH = unchecked((int)0xC0000004);
    private const int STATUS_BUFFER_TOO_SMALL = unchecked((int)0xC0000023);
    private const int STATUS_BUFFER_OVERFLOW = unchecked((int)0x80000005);

    public sealed record Info(string ImagePath, int? ParentPid, string CommandLine, DateTime? StartTime, DateTime? ExitTime);

    /// <summary>대기 가능한(SYNCHRONIZE) 핸들을 연다. 실패하면 null.</summary>
    public static SafeProcessHandle? Open(int pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, false, pid);
        if (h.IsInvalid) { h.Dispose(); return null; }
        return h;
    }

    public static Info Read(SafeProcessHandle h) =>
        new(ImagePath(h), ParentPid(h), CommandLine(h), Times(h, out var exit), exit);

    /// <summary>PID로 실행 파일 이름만 읽는다(부모 프로세스 표시용). 실패하면 빈 문자열.</summary>
    public static string NameOf(int pid)
    {
        using var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        return h.IsInvalid ? "" : Path.GetFileName(ImagePath(h));
    }

    public static string ImagePath(SafeProcessHandle h)
    {
        var buf = new char[1024];
        uint size = (uint)buf.Length;
        return QueryFullProcessImageNameW(h, 0, buf, ref size) ? new string(buf, 0, (int)size) : "";
    }

    private static DateTime? Times(SafeProcessHandle h, out DateTime? exit)
    {
        exit = null;
        if (!GetProcessTimes(h, out long create, out long exitFt, out _, out _)) return null;
        // 종료된 프로세스만 종료 시각이 채워진다(대기 상태로 확인).
        if (exitFt != 0 && WaitForSingleObject(h, 0) == 0) exit = DateTime.FromFileTime(exitFt);
        return create != 0 ? DateTime.FromFileTime(create) : null;
    }

    private static int? ParentPid(SafeProcessHandle h)
    {
        var pbi = new PROCESS_BASIC_INFORMATION();
        int status = NtQueryInformationProcess(h, ProcessBasicInformation, ref pbi, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _);
        return status >= 0 ? (int)(long)pbi.InheritedFromUniqueProcessId : null;
    }

    /// <summary>ProcessCommandLineInformation(Windows 8.1 이상)은 제한된 조회 권한만으로 명령줄을 돌려준다.</summary>
    private static string CommandLine(SafeProcessHandle h)
    {
        int size = 1024;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                int status = NtQueryInformationProcess(h, ProcessCommandLineInformation, buf, size, out int needed);
                if (status is STATUS_INFO_LENGTH_MISMATCH or STATUS_BUFFER_TOO_SMALL or STATUS_BUFFER_OVERFLOW)
                {
                    size = Math.Max(needed, size * 2);
                    if (size > 1 << 20) return "";
                    continue;
                }
                if (status < 0) return "";
                var us = Marshal.PtrToStructure<UNICODE_STRING>(buf);
                return us.Buffer == IntPtr.Zero || us.Length == 0 ? "" : Marshal.PtrToStringUni(us.Buffer, us.Length / 2);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        return "";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_BASIC_INFORMATION
    {
        public IntPtr ExitStatus;
        public IntPtr PebBaseAddress;
        public IntPtr AffinityMask;
        public IntPtr BasePriority;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UNICODE_STRING
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, [Out] char[] buffer, ref uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long create, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(SafeProcessHandle process, int infoClass, ref PROCESS_BASIC_INFORMATION info, int length, out int returnLength);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(SafeProcessHandle process, int infoClass, IntPtr info, int length, out int returnLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern uint QueryDosDeviceW(string deviceName, StringBuilder targetPath, int max);
}
