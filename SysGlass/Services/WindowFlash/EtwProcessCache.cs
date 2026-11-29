using System.Collections.Concurrent;
using System.IO;
using System.Security.Principal;
using System.Text;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Microsoft.Diagnostics.Tracing.Session;
using SysGlass.Utilities;

namespace SysGlass.Services.WindowFlash;

/// <summary>
/// 전용 이름의 실시간 ETW 세션으로 프로세스 시작·종료를 받아 최근 2분 치를 PID별로 보관한다.
/// - NT Kernel Logger를 쓰지 않으므로 다른 도구의 커널 세션과 충돌하지 않는다.
/// - Microsoft-Windows-Kernel-Process(전체 경로·부모 PID)와, 가능하면 같은 세션의 시스템 프로세스 이벤트(명령줄)를 함께 구독한다.
/// - 시작 전 같은 이름의 잔여 세션을 정리하고, Stop/Dispose 시 세션을 종료해 고아 세션을 남기지 않는다.
/// </summary>
public sealed class EtwProcessCache : IDisposable
{
    public const string SessionName = "SysGlass_WindowFlash_ETW";
    public static readonly TimeSpan Retention = TimeSpan.FromMinutes(2);
    internal const int MaxRecords = 8192;

    private static readonly Guid KernelProcessProvider = new("22FB2CD6-0E7B-422B-A0C7-2FAD1FD0E716");
    private const ulong KeywordProcess = 0x10; // WINEVENT_KEYWORD_PROCESS
    private const int EventProcessStart = 1, EventProcessStop = 2;

    private readonly ConcurrentDictionary<int, ProcessRecord> _records = new();
    private readonly object _gate = new();
    private TraceEventSession? _session;
    private Thread? _thread;
    private long _lastPruneTicks;

    /// <summary>프로세스 종료 이벤트(ETW 처리 스레드에서 호출). 인자: PID, 종료 시각(로컬).</summary>
    public event Action<int, DateTime>? ProcessExited;

    public bool IsRunning { get { lock (_gate) return _session is not null; } }

    /// <summary>시스템 프로세스 이벤트(명령줄 포함)도 구독 중인지.</summary>
    public bool HasCommandLine { get; private set; }

    public static bool IsElevated()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>세션을 시작한다. 실패하면 사유를 돌려준다(성공 시 null).</summary>
    public string? Start()
    {
        lock (_gate)
        {
            if (_session is not null) return null;
            if (!IsElevated()) return "관리자 권한 필요 (ETW 비활성화)";
            try
            {
                CleanupStaleSession();
                var session = new TraceEventSession(SessionName) { StopOnDispose = true };
                _session = session;

                // 시스템 로거 모드 커널 이벤트는 사용자 모드 프로바이더보다 먼저 켜야 한다. 실패해도 Kernel-Process만으로 동작한다.
                try { session.EnableKernelProvider(KernelTraceEventParser.Keywords.Process); HasCommandLine = true; }
                catch (Exception ex) { HasCommandLine = false; Logger.Error("창 깜빡임 감시: 커널 프로세스 이벤트 구독 실패(명령줄 제한)", ex); }

                session.EnableProvider(KernelProcessProvider, TraceEventLevel.Informational, KeywordProcess);

                var source = session.Source;
                if (HasCommandLine)
                {
                    source.Kernel.ProcessStart += OnKernelStart;
                    source.Kernel.ProcessStop += OnKernelStop;
                }
                source.Dynamic.All += OnDynamic;

                _thread = new Thread(() =>
                {
                    try { source.Process(); }
                    catch (Exception ex) { Logger.Error("창 깜빡임 감시: ETW 처리 중단", ex); }
                }) { IsBackground = true, Name = "SysGlass.WindowFlash.Etw" };
                _thread.Start();
                return null;
            }
            catch (Exception ex)
            {
                Logger.Error("창 깜빡임 감시: ETW 세션 시작 실패", ex);
                StopLocked();
                return ex is UnauthorizedAccessException ? "관리자 권한 필요 (ETW 비활성화)" : "ETW 시작 실패: " + ex.Message;
            }
        }
    }

    /// <summary>이전 실행이 비정상 종료돼 남은 같은 이름의 세션을 끝낸다.</summary>
    private static void CleanupStaleSession()
    {
        try
        {
            if (!TraceEventSession.GetActiveSessionNames().Contains(SessionName)) return;
            using var stale = TraceEventSession.GetActiveSession(SessionName);
            stale?.Stop(noThrow: true);
        }
        catch (Exception ex) { Logger.Error("창 깜빡임 감시: 잔여 ETW 세션 정리 실패", ex); }
    }

    public void Stop()
    {
        Thread? thread;
        lock (_gate)
        {
            thread = _thread;
            StopLocked();
        }
        // 세션이 끝나면 Process()가 반환된다. ETW 스레드 안에서 호출된 경우는 기다리지 않는다.
        if (thread is not null && thread != Thread.CurrentThread) thread.Join(TimeSpan.FromSeconds(3));
        _records.Clear();
    }

    private void StopLocked()
    {
        var session = _session;
        _session = null;
        _thread = null;
        HasCommandLine = false;
        if (session is null) return;
        try
        {
            session.Source.Kernel.ProcessStart -= OnKernelStart;
            session.Source.Kernel.ProcessStop -= OnKernelStop;
            session.Source.Dynamic.All -= OnDynamic;
        }
        catch { /* 소스가 이미 정리됨 */ }
        try { session.Stop(noThrow: true); } catch { /* 이미 중지됨 */ }
        try { session.Dispose(); } catch (Exception ex) { Logger.Error("창 깜빡임 감시: ETW 세션 정리 실패", ex); }
    }

    public bool TryGet(int pid, out ProcessRecord record) => _records.TryGetValue(pid, out record!);

    /// <summary>지정 구간(양 끝 포함)에 시작한 프로세스 기록을 돌려준다.</summary>
    public List<ProcessRecord> StartedBetween(DateTime from, DateTime to) =>
        _records.Values.Where(r => r.StartTime >= from && r.StartTime <= to).ToList();

    // ───────── 이벤트 처리 (ETW 스레드) ─────────

    private void OnKernelStart(ProcessTraceData d)
    {
        var r = Upsert(d.ProcessID, d.TimeStamp);
        if (d.ParentID > 0 && r.ParentPid == 0) r.ParentPid = d.ParentID;
        if (r.ProcessName.Length == 0) r.ProcessName = d.ImageFileName ?? "";
        if (!string.IsNullOrEmpty(d.CommandLine)) r.CommandLine = d.CommandLine;
        Prune();
    }

    private void OnKernelStop(ProcessTraceData d) => MarkExited(d.ProcessID, d.TimeStamp);

    private void OnDynamic(TraceEvent e)
    {
        if (e.ProviderGuid != KernelProcessProvider) return;
        try
        {
            int pid = ToInt(e.PayloadByName("ProcessID"));
            if (pid <= 0) return;
            if ((int)e.ID == EventProcessStart)
            {
                var r = Upsert(pid, e.TimeStamp);
                int parent = ToInt(e.PayloadByName("ParentProcessID"));
                if (parent > 0) r.ParentPid = parent;
                if (e.PayloadByName("ImageName") is string image && image.Length > 0)
                {
                    r.ImagePath = DevicePath.ToDosPath(image);
                    r.ProcessName = Path.GetFileName(r.ImagePath);
                }
                Prune();
            }
            else if ((int)e.ID == EventProcessStop) MarkExited(pid, e.TimeStamp);
        }
        catch (Exception ex) { Logger.Error("창 깜빡임 감시: Kernel-Process 이벤트 해석 실패", ex); }
    }

    private static int ToInt(object? v) => v switch
    {
        int i => i,
        uint u => unchecked((int)u),
        long l => (int)l,
        ulong ul => (int)ul,
        _ => 0,
    };

    /// <summary>같은 PID의 새 시작이면 기록을 새로 만든다(PID 재사용 대비). 두 프로바이더가 같은 시작을 알리면 합친다.</summary>
    private ProcessRecord Upsert(int pid, DateTime start) =>
        _records.AddOrUpdate(pid,
            p => new ProcessRecord { Pid = p, StartTime = start },
            (p, old) => old.ExitTime is not null || (start - old.StartTime).Duration() > TimeSpan.FromSeconds(1)
                ? new ProcessRecord { Pid = p, StartTime = start }
                : old);

    private void MarkExited(int pid, DateTime exit)
    {
        if (_records.TryGetValue(pid, out var r))
        {
            if (r.ExitTime is not null) return; // 두 프로바이더의 중복 종료 이벤트
            r.ExitTime = exit;
        }
        ProcessExited?.Invoke(pid, exit); // 캐시 이전에 시작한 프로세스도 종료는 알린다.
    }

    /// <summary>2분이 지난 기록과 상한을 넘는 오래된 기록을 지운다(최대 초당 1회).</summary>
    private void Prune()
    {
        long now = Environment.TickCount64;
        if (now - _lastPruneTicks < 1000) return;
        _lastPruneTicks = now;
        var limit = DateTime.Now - Retention;
        foreach (var (pid, r) in _records)
        {
            if ((r.ExitTime ?? r.StartTime) < limit) _records.TryRemove(pid, out _);
        }
        int excess = _records.Count - MaxRecords;
        if (excess > 0)
        {
            foreach (var r in _records.Values.OrderBy(r => r.StartTime).Take(excess).ToList())
                _records.TryRemove(r.Pid, out _);
        }
    }

    public void Dispose() => Stop();
}

/// <summary>\Device\HarddiskVolumeN\... 형식 경로를 C:\... 형식으로 바꾼다.</summary>
internal static class DevicePath
{
    private static IReadOnlyList<(string Device, string Drive)>? _map;

    public static string ToDosPath(string path)
    {
        if (!path.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase)) return path;
        _map ??= BuildMap();
        foreach (var (device, drive) in _map)
        {
            if (path.StartsWith(device + @"\", StringComparison.OrdinalIgnoreCase))
                return drive + path[device.Length..];
        }
        return path;
    }

    private static List<(string, string)> BuildMap()
    {
        var list = new List<(string, string)>();
        var buffer = new StringBuilder(1024);
        foreach (var drive in Environment.GetLogicalDrives())
        {
            string name = drive.TrimEnd('\\');
            buffer.Clear();
            if (ProcessQuery.QueryDosDeviceW(name, buffer, buffer.Capacity) > 0)
                list.Add((buffer.ToString(), name));
        }
        return list;
    }
}
