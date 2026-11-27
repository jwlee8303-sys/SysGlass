using System.Runtime.InteropServices;
using System.Threading.Channels;
using SysGlass.Utilities;

namespace SysGlass.Services.WindowFlash;

/// <summary>
/// SetWinEventHook으로 최상위 창의 표시(EVENT_OBJECT_SHOW)·전경 전환(EVENT_SYSTEM_FOREGROUND)을 감지한다.
/// 훅은 메시지 루프가 있는 전용 스레드에서 걸고 같은 스레드에서 해제한다.
/// 콜백은 시스템 UI를 막지 않도록 필터링과 최소 정보 추출만 하고 채널에 넣는다(창 제목도 메시지를 보내지 않는 API로 읽는다).
/// </summary>
public sealed class WindowEventHook : IDisposable
{
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003, EVENT_OBJECT_SHOW = 0x8002;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000, WINEVENT_SKIPOWNPROCESS = 0x0002;
    private const int OBJID_WINDOW = 0, CHILDID_SELF = 0;
    private const uint GA_ROOT = 2, WM_QUIT = 0x0012;
    private const int MinSize = 10;

    private delegate void WinEventDelegate(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    /// <summary>네이티브 쪽이 들고 있는 콜백이 GC로 수집되지 않도록 필드에 강하게 참조한다.</summary>
    private readonly WinEventDelegate _proc;
    private readonly ChannelWriter<WindowShownEvent> _writer;
    private readonly object _gate = new();
    private readonly char[] _classBuf = new char[256];
    private readonly char[] _titleBuf = new char[512];
    private Thread? _thread;
    private uint _threadId;

    public WindowEventHook(ChannelWriter<WindowShownEvent> writer)
    {
        _writer = writer;
        _proc = OnWinEvent;
    }

    /// <summary>훅 스레드를 시작하고 훅 설치 결과를 기다린다. 실패하면 사유(성공 시 null).</summary>
    public string? Start()
    {
        lock (_gate)
        {
            if (_thread is not null) return null;
            string? error = null;
            using var ready = new ManualResetEventSlim();
            var thread = new Thread(() => Run(ready, e => error = e)) { IsBackground = true, Name = "SysGlass.WindowFlash.Hook" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            if (!ready.Wait(TimeSpan.FromSeconds(5))) error ??= "창 이벤트 훅 시작 시간 초과";
            if (error is not null)
            {
                StopThread(thread);
                return error;
            }
            _thread = thread;
            return null;
        }
    }

    private void Run(ManualResetEventSlim ready, Action<string> fail)
    {
        IntPtr show = IntPtr.Zero, fg = IntPtr.Zero;
        try
        {
            _threadId = GetCurrentThreadId();
            const uint flags = WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS;
            show = SetWinEventHook(EVENT_OBJECT_SHOW, EVENT_OBJECT_SHOW, IntPtr.Zero, _proc, 0, 0, flags);
            fg = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _proc, 0, 0, flags);
            if (show == IntPtr.Zero || fg == IntPtr.Zero)
            {
                fail($"창 이벤트 훅 설치 실패 (오류 {Marshal.GetLastWin32Error()})");
                return;
            }
            try { ready.Set(); } catch (ObjectDisposedException) { /* 시작 대기가 이미 끝남 */ }
            while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("창 깜빡임 감시: 훅 스레드 오류", ex);
            fail("창 이벤트 훅 오류: " + ex.Message);
        }
        finally
        {
            if (show != IntPtr.Zero) UnhookWinEvent(show);
            if (fg != IntPtr.Zero) UnhookWinEvent(fg);
            try { ready.Set(); } catch (ObjectDisposedException) { /* 시작 대기가 이미 끝남 */ }
        }
    }

    public void Stop()
    {
        Thread? thread;
        lock (_gate)
        {
            thread = _thread;
            _thread = null;
        }
        if (thread is not null) StopThread(thread);
    }

    /// <summary>훅 스레드에 WM_QUIT을 보내 메시지 루프를 끝낸다(해제는 그 스레드의 finally에서 수행).</summary>
    private void StopThread(Thread thread)
    {
        for (int i = 0; i < 50 && thread.IsAlive; i++)
        {
            if (_threadId != 0 && PostThreadMessageW(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero)) break;
            Thread.Sleep(20); // 메시지 큐가 아직 만들어지지 않은 경우
        }
        if (!thread.Join(TimeSpan.FromSeconds(3))) Logger.Error("창 깜빡임 감시: 훅 스레드가 제때 끝나지 않음");
        _threadId = 0;
    }

    private void OnWinEvent(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        try
        {
            if (idObject != OBJID_WINDOW || idChild != CHILDID_SELF || hwnd == IntPtr.Zero) return;
            if (!IsWindowVisible(hwnd) || GetAncestor(hwnd, GA_ROOT) != hwnd) return;
            if (!GetWindowRect(hwnd, out var r) || r.Right - r.Left < MinSize || r.Bottom - r.Top < MinSize) return;
            if (GetWindowThreadProcessId(hwnd, out uint pid) == 0 || pid == 0) return;

            int n = GetClassNameW(hwnd, _classBuf, _classBuf.Length);
            string cls = n > 0 ? new string(_classBuf, 0, n) : "";
            // GetWindowText는 응답 없는 창에 메시지를 보내 멈출 수 있으므로 InternalGetWindowText를 쓴다.
            n = InternalGetWindowText(hwnd, _titleBuf, _titleBuf.Length);
            string title = n > 0 ? new string(_titleBuf, 0, n) : "";
            _writer.TryWrite(new WindowShownEvent(hwnd, (int)pid, cls, title, DateTime.Now));
        }
        catch
        {
            // 콜백에서 예외를 밖으로 내보내지 않는다.
        }
    }

    public void Dispose() => Stop();

    // ───────── Win32 ─────────

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam, lParam;
        public uint time;
        public int ptX, ptY;
        public uint lPrivate;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmod, WinEventDelegate proc, uint pid, uint thread, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr hook);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hwnd, [Out] char[] buffer, int max);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int InternalGetWindowText(IntPtr hwnd, [Out] char[] buffer, int max);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG msg, IntPtr hwnd, uint min, uint max);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG msg);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessageW(uint thread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
