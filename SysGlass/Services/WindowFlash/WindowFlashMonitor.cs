using System.IO;
using System.Text;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;
using SysGlass.Utilities;

namespace SysGlass.Services.WindowFlash;

/// <summary>
/// 순간적으로 떴다 사라지는 창(콘솔·팝업)의 정체를 추적한다. 사용자가 켤 때만 동작하며 기본은 꺼짐이다.
/// - 꺼져 있으면 훅·ETW 세션·스레드를 하나도 만들지 않는다.
/// - 켜면 ETW 프로세스 캐시(관리자 권한 필요, 없으면 창 훅 단독)와 WinEvent 훅을 시작하고, 소비 스레드가 둘을 PID로 맞춘다.
/// - 창 출현 후 3초 안에 프로세스가 끝나거나, 콘솔·셸·스크립트 호스트이면 깜빡임 의심으로 표시한다.
/// - 판정이 끝난 항목(창 출현 4초 후 또는 끄는 시점)은 일별 CSV(flash-yyyyMMdd.csv)에 기록한다.
/// </summary>
public sealed class WindowFlashMonitor : IDisposable
{
    public const int MaxEntries = 5000;
    public const int RetentionDays = 30;
    public static readonly TimeSpan FlashThreshold = TimeSpan.FromSeconds(3);
    /// <summary>ETW 실시간 전달 지연(약 1초)까지 기다린 뒤 판정을 확정하고 CSV에 쓴다.</summary>
    internal static readonly TimeSpan SettleDelay = TimeSpan.FromSeconds(4);
    /// <summary>창 출현 후 이 시간까지만 프로세스 종료를 추적한다.</summary>
    internal static readonly TimeSpan TrackLimit = TimeSpan.FromMinutes(2);
    /// <summary>같은 창의 표시·전경 이벤트를 한 건으로 합치는 간격.</summary>
    private static readonly TimeSpan DuplicateWindow = TimeSpan.FromSeconds(2);

    private static readonly HashSet<string> ConsoleClasses = new(StringComparer.OrdinalIgnoreCase)
        { "ConsoleWindowClass", "CASCADIA_HOSTING_WINDOW_CLASS" };
    private static readonly HashSet<string> ShellImages = new(StringComparer.OrdinalIgnoreCase)
        { "cmd.exe", "powershell.exe", "pwsh.exe", "conhost.exe", "wscript.exe", "cscript.exe" };

    public enum MonitorState { Off, Starting, On, Stopping }

    private sealed class Tracked
    {
        public required WindowFlashEntry Entry;
        public bool Written;
        public RegisteredWaitHandle? Wait;
        public WaitHandle? Handle;
    }

    private readonly string _dir;
    private readonly object _lifecycle = new();
    private readonly object _lock = new();
    // 판정·종료 추적 중인 항목과 PID 색인
    private readonly Dictionary<long, Tracked> _tracked = [];
    private readonly Dictionary<int, List<long>> _byPid = [];
    // 화면 목록용 최근 이력(창을 닫았다 다시 열어도 유지)
    private readonly Dictionary<long, WindowFlashEntry> _history = [];
    private readonly Queue<long> _order = new();
    private readonly Dictionary<IntPtr, DateTime> _recentHwnd = [];

    private Channel<WindowShownEvent>? _channel;
    private WindowEventHook? _hook;
    private EtwProcessCache? _etw;
    private CancellationTokenSource? _cts;
    private Task? _consumer;
    private StreamWriter? _csv;
    private DateTime _csvDate;
    private long _nextId;

    public WindowFlashMonitor(string directory) => _dir = directory;

    public string Directory => _dir;
    public MonitorState State { get; private set; }
    public bool IsOn => State == MonitorState.On;
    /// <summary>ETW를 쓰지 못한 사유(창 훅 단독 모드). ETW가 동작 중이거나 꺼져 있으면 null.</summary>
    public string? EtwNotice { get; private set; }
    public bool EtwActive { get; private set; }

    public event Action<WindowFlashEntry>? EntryAdded;
    public event Action<WindowFlashEntry>? EntryUpdated;
    public event Action? StateChanged;

    public IReadOnlyList<WindowFlashEntry> Snapshot()
    {
        lock (_lock) return _order.Select(id => _history[id]).ToList();
    }

    public void ClearHistory()
    {
        lock (_lock) { _history.Clear(); _order.Clear(); }
    }

    // ───────── 시작 / 중지 ─────────

    /// <summary>감시를 시작한다. 창 훅까지 실패하면 모두 정리하고 사유를 돌려준다(성공 시 null).</summary>
    public string? Start()
    {
        lock (_lifecycle)
        {
            if (State != MonitorState.Off) return null;
            SetState(MonitorState.Starting);
            try
            {
                CleanupOldLogs();
                _channel = Channel.CreateBounded<WindowShownEvent>(new BoundedChannelOptions(4096)
                {
                    FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true,
                });

                var etw = new EtwProcessCache();
                string? etwError = etw.Start();
                if (etwError is null)
                {
                    etw.ProcessExited += OnProcessExited;
                    _etw = etw;
                    EtwActive = true;
                    EtwNotice = etw.HasCommandLine ? null : "명령줄은 실행 중인 프로세스에서만 읽음";
                }
                else
                {
                    etw.Dispose();
                    EtwActive = false;
                    EtwNotice = etwError;
                }

                _hook = new WindowEventHook(_channel.Writer);
                if (_hook.Start() is { } hookError)
                {
                    StopLocked();
                    return hookError;
                }

                _cts = new CancellationTokenSource();
                var reader = _channel.Reader;
                var token = _cts.Token;
                _consumer = Task.Factory.StartNew(() => ConsumeAsync(reader, token), token,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
                SetState(MonitorState.On);
                return null;
            }
            catch (Exception ex)
            {
                Logger.Error("창 깜빡임 감시 시작 실패", ex);
                StopLocked();
                return "시작 실패: " + ex.Message;
            }
        }
    }

    /// <summary>훅 해제 → 소비 스레드 종료 → ETW 세션 종료 → 남은 항목 CSV 기록 순으로 정리한다.</summary>
    public void Stop()
    {
        lock (_lifecycle)
        {
            if (State == MonitorState.Off) return;
            StopLocked();
        }
    }

    private void StopLocked()
    {
        SetState(MonitorState.Stopping);
        try { _hook?.Dispose(); } catch (Exception ex) { Logger.Error("창 깜빡임 감시: 훅 해제 실패", ex); }
        _hook = null;
        _channel?.Writer.TryComplete();
        _cts?.Cancel();
        try { _consumer?.Wait(TimeSpan.FromSeconds(3)); } catch { /* 취소 */ }
        _consumer = null;
        _cts?.Dispose();
        _cts = null;

        if (_etw is { } etw)
        {
            etw.ProcessExited -= OnProcessExited;
            try { etw.Dispose(); } catch (Exception ex) { Logger.Error("창 깜빡임 감시: ETW 정리 실패", ex); }
        }
        _etw = null;
        EtwActive = false;
        EtwNotice = null;
        _channel = null;

        // 판정 대기 중인 항목을 기록하고 종료 대기를 해제한다.
        FinalizeDue(DateTime.MaxValue);
        lock (_lock)
        {
            foreach (var t in _tracked.Values) ReleaseWait(t);
            _tracked.Clear();
            _byPid.Clear();
            _recentHwnd.Clear();
        }
        try { _csv?.Dispose(); } catch { /* 무시 */ }
        _csv = null;
        SetState(MonitorState.Off);
    }

    private void SetState(MonitorState s)
    {
        State = s;
        StateChanged?.Invoke();
    }

    // ───────── 소비 스레드 ─────────

    private async Task ConsumeAsync(ChannelReader<WindowShownEvent> reader, CancellationToken ct)
    {
        Task<bool>? wait = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                while (reader.TryRead(out var ev)) Handle(ev);
                FinalizeDue(DateTime.Now);

                wait ??= reader.WaitToReadAsync(ct).AsTask();
                var done = await Task.WhenAny(wait, Task.Delay(500, ct)).ConfigureAwait(false);
                if (done == wait)
                {
                    if (!await wait.ConfigureAwait(false)) break; // 채널 완료
                    wait = null;
                }
            }
            catch (OperationCanceledException) { break; }
            catch (ChannelClosedException) { break; }
            catch (Exception ex) { Logger.Error("창 깜빡임 감시: 이벤트 처리 실패", ex); }
        }
    }

    private void Handle(WindowShownEvent ev)
    {
        lock (_lock)
        {
            if (_recentHwnd.TryGetValue(ev.Hwnd, out var last) && ev.Timestamp - last < DuplicateWindow) return;
            _recentHwnd[ev.Hwnd] = ev.Timestamp;
            if (_recentHwnd.Count > 1024)
            {
                var limit = ev.Timestamp - DuplicateWindow;
                foreach (var (h, t) in _recentHwnd.ToList()) if (t < limit) _recentHwnd.Remove(h);
            }
        }

        var entry = new WindowFlashEntry
        {
            Id = Interlocked.Increment(ref _nextId),
            Timestamp = ev.Timestamp,
            Pid = ev.Pid,
            ClassName = ev.ClassName,
            WindowTitle = ev.Title,
        };

        // 살아 있는 프로세스면 직접 읽고 종료를 기다린다(가장 빠르고 정확). 이미 사라졌으면 ETW 캐시에 맡긴다.
        SafeProcessHandle? handle = null;
        try
        {
            handle = ProcessQuery.Open(ev.Pid);
            if (handle is not null)
            {
                var info = ProcessQuery.Read(handle);
                entry = entry with
                {
                    ImagePath = info.ImagePath,
                    ProcessName = Path.GetFileName(info.ImagePath),
                    CommandLine = info.CommandLine,
                    ParentPid = info.ParentPid,
                    StartTime = info.StartTime,
                    ExitTime = info.ExitTime,
                };
            }
        }
        catch (Exception ex) { Logger.Error("창 깜빡임 감시: 프로세스 정보 읽기 실패", ex); }

        entry = Evaluate(FillFromCache(entry));
        var tracked = new Tracked { Entry = entry };
        lock (_lock)
        {
            _tracked[entry.Id] = tracked;
            if (!_byPid.TryGetValue(entry.Pid, out var ids)) _byPid[entry.Pid] = ids = [];
            ids.Add(entry.Id);
            AddHistory(entry);
            if (handle is not null && entry.ExitTime is null)
            {
                // 프로세스 핸들을 대기 핸들로 감싸 종료를 통지받는다(핸들은 대기 해제 시 닫힌다).
                var wh = new ProcessWaitHandle(handle);
                tracked.Handle = wh;
                long id = entry.Id;
                tracked.Wait = ThreadPool.RegisterWaitForSingleObject(wh, (_, timedOut) =>
                {
                    if (!timedOut) OnTrackedExited(id, DateTime.Now);
                }, null, TrackLimit, executeOnlyOnce: true);
                handle = null; // 소유권은 대기 핸들로 넘어감
            }
        }
        handle?.Dispose();
        EntryAdded?.Invoke(entry);
    }

    /// <summary>ETW 캐시로 빈 칸(명령줄·부모·시작/종료 시각)을 채우고 부모 이름을 찾는다.</summary>
    private WindowFlashEntry FillFromCache(WindowFlashEntry e)
    {
        if (_etw is { } etw && etw.TryGet(e.Pid, out var r) && r.StartTime <= e.Timestamp.AddSeconds(1))
        {
            e = e with
            {
                ImagePath = e.ImagePath.Length > 0 ? e.ImagePath : r.ImagePath,
                ProcessName = e.ProcessName.Length > 0 ? e.ProcessName : r.ProcessName,
                CommandLine = e.CommandLine.Length > 0 ? e.CommandLine : r.CommandLine,
                ParentPid = e.ParentPid ?? (r.ParentPid > 0 ? r.ParentPid : null),
                StartTime = e.StartTime ?? r.StartTime,
                ExitTime = e.ExitTime ?? r.ExitTime,
            };
        }
        if (e.ParentPid is int ppid && e.ParentName.Length == 0)
        {
            string name = _etw is { } c && c.TryGet(ppid, out var pr) ? pr.ProcessName : "";
            if (name.Length == 0) name = ProcessQuery.NameOf(ppid);
            if (name.Length > 0) e = e with { ParentName = name };
        }
        return e;
    }

    internal static WindowFlashEntry Evaluate(WindowFlashEntry e)
    {
        var reasons = new List<string>(2);
        if (e.ExitTime is { } exit && exit - e.Timestamp <= FlashThreshold) reasons.Add("3초 내 종료");
        if (ConsoleClasses.Contains(e.ClassName)) reasons.Add("콘솔 창");
        else if (ShellImages.Contains(e.ProcessName)) reasons.Add("셸·스크립트 호스트");
        return e with { IsFlashSuspect = reasons.Count > 0, SuspectReason = string.Join(", ", reasons) };
    }

    // ───────── 종료 갱신 ─────────

    private void OnProcessExited(int pid, DateTime exit)
    {
        List<long>? ids;
        lock (_lock)
        {
            if (!_byPid.TryGetValue(pid, out ids)) return;
            ids = [.. ids];
        }
        foreach (var id in ids) OnTrackedExited(id, exit);
    }

    private void OnTrackedExited(long id, DateTime exit)
    {
        WindowFlashEntry updated;
        lock (_lock)
        {
            if (!_tracked.TryGetValue(id, out var t) || t.Entry.ExitTime is not null) return;
            if (t.Entry.StartTime is { } start && exit < start) return; // 재사용된 PID의 이전 프로세스
            updated = Evaluate(t.Entry with { ExitTime = exit });
            t.Entry = updated;
            if (_history.ContainsKey(id)) _history[id] = updated;
        }
        EntryUpdated?.Invoke(updated);
    }

    /// <summary>판정 대기 시간이 지난 항목을 확정해 CSV에 쓰고, 추적 한도가 지난 항목을 정리한다.</summary>
    private void FinalizeDue(DateTime now)
    {
        List<Tracked> due = [];
        lock (_lock)
        {
            foreach (var t in _tracked.Values)
            {
                if (!t.Written && now - t.Entry.Timestamp >= SettleDelay) due.Add(t);
            }
        }
        foreach (var t in due)
        {
            var filled = Evaluate(FillFromCache(t.Entry));
            lock (_lock)
            {
                // 그 사이 종료 갱신이 들어왔으면 그 값을 살린다.
                if (t.Entry.ExitTime is { } ex && filled.ExitTime is null) filled = Evaluate(filled with { ExitTime = ex });
                t.Entry = filled;
                t.Written = true;
                if (_history.ContainsKey(filled.Id)) _history[filled.Id] = filled;
            }
            WriteCsv(filled);
            EntryUpdated?.Invoke(filled);
        }
        FlushCsv();

        lock (_lock)
        {
            foreach (var t in _tracked.Values.Where(t => t.Written && (t.Entry.ExitTime is not null || now - t.Entry.Timestamp > TrackLimit)).ToList())
            {
                ReleaseWait(t);
                _tracked.Remove(t.Entry.Id);
                if (_byPid.TryGetValue(t.Entry.Pid, out var ids) && ids.Remove(t.Entry.Id) && ids.Count == 0) _byPid.Remove(t.Entry.Pid);
            }
        }
    }

    private static void ReleaseWait(Tracked t)
    {
        t.Wait?.Unregister(null);
        t.Wait = null;
        t.Handle?.Dispose();
        t.Handle = null;
    }

    private void AddHistory(WindowFlashEntry e)
    {
        _history[e.Id] = e;
        _order.Enqueue(e.Id);
        while (_order.Count > MaxEntries) _history.Remove(_order.Dequeue());
    }

    // ───────── CSV ─────────

    public static readonly string[] CsvHeader =
        ["시각", "의심여부(Flash)", "의심 사유", "프로세스명", "PID", "부모 프로세스", "부모 PID", "창 클래스명", "창 제목", "수명(ms)", "실행 파일", "명령줄(CommandLine)"];

    public static string ToCsvLine(WindowFlashEntry e) => string.Join(",", new[]
    {
        e.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff"),
        e.IsFlashSuspect ? "Y" : "",
        e.SuspectReason,
        e.ProcessName,
        e.Pid.ToString(),
        e.ParentName,
        e.ParentPid?.ToString() ?? "",
        e.ClassName,
        e.WindowTitle,
        e.LifetimeMs is { } ms ? ms.ToString("0") : "",
        e.ImagePath,
        e.CommandLine,
    }.Select(Escape));

    public static string CsvHeaderLine => string.Join(",", CsvHeader.Select(Escape));

    /// <summary>쉼표·따옴표·줄바꿈을 처리하고, 스프레드시트가 수식으로 해석하지 않도록 =,+,-,@ 로 시작하면 '를 붙인다.</summary>
    internal static string Escape(string v)
    {
        if (v.Length > 0 && v[0] is '=' or '+' or '-' or '@') v = "'" + v;
        return v.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
    }

    private void WriteCsv(WindowFlashEntry e)
    {
        try
        {
            var day = e.Timestamp.Date;
            if (_csv is null || _csvDate != day)
            {
                _csv?.Dispose();
                System.IO.Directory.CreateDirectory(_dir);
                string path = Path.Combine(_dir, $"flash-{day:yyyyMMdd}.csv");
                bool isNew = !File.Exists(path) || new FileInfo(path).Length == 0;
                var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                _csv = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: isNew));
                _csvDate = day;
                if (isNew) _csv.WriteLine(CsvHeaderLine);
            }
            _csv.WriteLine(ToCsvLine(e));
        }
        catch (Exception ex)
        {
            Logger.Error("창 깜빡임 감시: CSV 기록 실패", ex);
            try { _csv?.Dispose(); } catch { /* 무시 */ }
            _csv = null;
        }
    }

    private void FlushCsv()
    {
        try { _csv?.Flush(); } catch (Exception ex) { Logger.Error("창 깜빡임 감시: CSV 저장 실패", ex); }
    }

    private void CleanupOldLogs()
    {
        try
        {
            if (!System.IO.Directory.Exists(_dir)) return;
            var limit = DateTime.Now.AddDays(-RetentionDays);
            foreach (var f in System.IO.Directory.EnumerateFiles(_dir, "flash-*.csv"))
            {
                if (File.GetLastWriteTime(f) < limit) File.Delete(f);
            }
        }
        catch (Exception ex) { Logger.Error("창 깜빡임 기록 정리 실패", ex); }
    }

    public void Dispose() => Stop();

    /// <summary>프로세스 핸들의 소유권을 넘겨받아 종료 대기에 쓰는 핸들(Dispose 시 프로세스 핸들을 닫는다).</summary>
    private sealed class ProcessWaitHandle : WaitHandle
    {
        public ProcessWaitHandle(SafeProcessHandle process)
        {
            SafeWaitHandle = new SafeWaitHandle(process.DangerousGetHandle(), ownsHandle: true);
            process.SetHandleAsInvalid();
        }
    }
}
