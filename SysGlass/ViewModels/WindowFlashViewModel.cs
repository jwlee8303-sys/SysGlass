using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Data;
using SysGlass.Services.WindowFlash;

namespace SysGlass.ViewModels;

/// <summary>목록 한 줄. 프로세스가 끝나거나 판정이 확정되면 같은 항목이 갱신된다.</summary>
public sealed class WindowFlashItem : ViewModelBase
{
    public WindowFlashItem(WindowFlashEntry e) => Entry = e;

    public WindowFlashEntry Entry { get; private set; }

    public void Update(WindowFlashEntry e)
    {
        Entry = e;
        Raise(string.Empty); // 모든 표시 속성 갱신
    }

    public long Id => Entry.Id;
    public string TimeText => Entry.Timestamp.ToString("HH:mm:ss.fff");
    public bool IsSuspect => Entry.IsFlashSuspect;
    public string FlashText => Entry.IsFlashSuspect ? "⚠ 의심" : "";
    public string? SuspectReason => Entry.SuspectReason.Length > 0 ? Entry.SuspectReason : null;
    public string ProcessName => Entry.ProcessName.Length > 0 ? Entry.ProcessName : "(알 수 없음)";
    public string ProcessToolTip => Entry.ImagePath.Length > 0 ? Entry.ImagePath : "실행 파일 경로를 읽지 못했습니다.";
    public int Pid => Entry.Pid;
    public string ParentText => Entry.ParentPid is int p ? (Entry.ParentName.Length > 0 ? $"{Entry.ParentName} ({p})" : $"({p})") : "";
    public string ClassName => Entry.ClassName;
    public string WindowTitle => Entry.WindowTitle;
    public string LifetimeText => Entry.LifetimeMs is { } ms ? ms.ToString("#,0") : "실행 중";
    public string CommandLine => Entry.CommandLine;
    public string RelatedText => Entry.RelatedText;
    /// <summary>연관 프로세스를 한 줄에 하나씩(우선순위 순) 보여 준다.</summary>
    public string? RelatedToolTip => Entry.RelatedProcesses.Count > 0 ? string.Join(Environment.NewLine, Entry.RelatedProcesses) : null;
}

/// <summary>창 깜빡임 감시 창의 상태. 감시 서비스는 MainViewModel이 소유하며 창을 닫아도 켜진 상태는 유지된다.</summary>
public sealed class WindowFlashViewModel : ViewModelBase, IDisposable
{
    private readonly WindowFlashMonitor _monitor;
    private readonly Dictionary<long, WindowFlashItem> _byId = [];
    private bool _suspectOnly, _busy, _disposed;
    private string _message = "";

    public WindowFlashViewModel(WindowFlashMonitor monitor)
    {
        _monitor = monitor;
        View = CollectionViewSource.GetDefaultView(Items);
        View.Filter = o => !_suspectOnly || o is WindowFlashItem { IsSuspect: true };
        // 먼저 구독해야 스냅샷과 구독 사이에 들어온 항목을 놓치지 않는다(중복은 Id로 거른다).
        _monitor.EntryAdded += OnAdded;
        _monitor.EntryUpdated += OnUpdated;
        _monitor.StateChanged += OnStateChanged;
        foreach (var e in monitor.Snapshot()) Insert(e);
    }

    public ObservableCollection<WindowFlashItem> Items { get; } = [];
    public ICollectionView View { get; }

    public bool IsOn
    {
        get => _monitor.State is WindowFlashMonitor.MonitorState.On or WindowFlashMonitor.MonitorState.Starting;
        set { if (value != IsOn) _ = ToggleAsync(value); }
    }

    public bool IsBusy { get => _busy; private set { if (Set(ref _busy, value)) Raise(nameof(CanToggle)); } }
    public bool CanToggle => !_busy;

    public bool SuspectOnly
    {
        get => _suspectOnly;
        set { if (Set(ref _suspectOnly, value)) { View.Refresh(); Raise(nameof(CountText)); } }
    }

    public string StatusText => _monitor.State switch
    {
        WindowFlashMonitor.MonitorState.Starting => "시작 중…",
        WindowFlashMonitor.MonitorState.Stopping => "중지 중…",
        WindowFlashMonitor.MonitorState.On when _monitor.EtwActive && _monitor.EtwNotice is null => "감시 중 · ETW 프로세스 추적 + 창 훅",
        WindowFlashMonitor.MonitorState.On when _monitor.EtwActive => $"감시 중 · ETW + 창 훅 ({_monitor.EtwNotice})",
        WindowFlashMonitor.MonitorState.On => $"감시 중 · 창 훅 단독 — {_monitor.EtwNotice}",
        _ => "꺼짐 · 훅·ETW 세션·백그라운드 작업이 실행되지 않습니다.",
    };

    public bool HasWarning => _monitor.IsOn && !_monitor.EtwActive;
    public string Message { get => _message; private set => Set(ref _message, value); }
    public string CountText => $"{View.Cast<object>().Count():#,0}건 표시 / 전체 {Items.Count:#,0}건";
    public string LogDirectory => _monitor.Directory;

    private async Task ToggleAsync(bool on)
    {
        if (IsBusy) return;
        IsBusy = true;
        Message = "";
        try
        {
            if (on)
            {
                string? error = await Task.Run(_monitor.Start);
                if (error is not null) Message = error;
            }
            else await Task.Run(_monitor.Stop);
        }
        finally
        {
            IsBusy = false;
            RaiseState();
        }
    }

    public void Clear()
    {
        _monitor.ClearHistory();
        Items.Clear();
        _byId.Clear();
        Raise(nameof(CountText));
    }

    /// <summary>현재 보이는(필터 적용) 항목을 CSV로 저장한다.</summary>
    public int Export(string path)
    {
        var rows = View.Cast<WindowFlashItem>().Reverse().ToList(); // 시간순
        var sb = new StringBuilder();
        sb.AppendLine(WindowFlashMonitor.CsvHeaderLine);
        foreach (var r in rows) sb.AppendLine(WindowFlashMonitor.ToCsvLine(r.Entry));
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return rows.Count;
    }

    // ───────── 서비스 이벤트 (백그라운드 → UI) ─────────

    private void OnAdded(WindowFlashEntry e) => Post(() => Insert(e));
    private void OnUpdated(WindowFlashEntry e) => Post(() =>
    {
        if (_byId.TryGetValue(e.Id, out var item))
        {
            bool suspectChanged = item.IsSuspect != e.IsFlashSuspect;
            item.Update(e);
            if (suspectChanged && _suspectOnly) { View.Refresh(); Raise(nameof(CountText)); }
        }
    });
    private void OnStateChanged() => Post(RaiseState);

    private void Post(Action a) => Application.Current?.Dispatcher.BeginInvoke(() => { if (!_disposed) a(); });

    private void Insert(WindowFlashEntry e)
    {
        if (_byId.ContainsKey(e.Id)) return;
        var item = new WindowFlashItem(e);
        Items.Insert(0, item); // 최신 항목이 위
        _byId[e.Id] = item;
        while (Items.Count > WindowFlashMonitor.MaxEntries)
        {
            var last = Items[^1];
            Items.RemoveAt(Items.Count - 1);
            _byId.Remove(last.Id);
        }
        Raise(nameof(CountText));
    }

    private void RaiseState()
    {
        Raise(nameof(IsOn));
        Raise(nameof(StatusText));
        Raise(nameof(HasWarning));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _monitor.EntryAdded -= OnAdded;
        _monitor.EntryUpdated -= OnUpdated;
        _monitor.StateChanged -= OnStateChanged;
    }
}
