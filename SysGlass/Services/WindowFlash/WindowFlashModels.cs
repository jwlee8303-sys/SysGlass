namespace SysGlass.Services.WindowFlash;

/// <summary>WinEvent 콜백이 채널에 넣는 최소 정보(콜백에서는 이 이상 수집하지 않는다).</summary>
public readonly record struct WindowShownEvent(IntPtr Hwnd, int Pid, string ClassName, string Title, DateTime Timestamp);

/// <summary>ETW로 받은 최근 프로세스 정보. 시작·종료 이벤트가 따로 도착하므로 필드를 나중에 채운다.</summary>
public sealed class ProcessRecord
{
    public required int Pid { get; init; }
    public int ParentPid { get; set; }
    public string ProcessName { get; set; } = "";
    public string ImagePath { get; set; } = "";
    public string CommandLine { get; set; } = "";
    public DateTime StartTime { get; set; }
    public DateTime? ExitTime { get; set; }
}

/// <summary>목록·CSV에 표시하는 감지 항목. 수명·의심 여부는 나중에 갱신될 수 있다.</summary>
public sealed record WindowFlashEntry
{
    public required long Id { get; init; }
    public required DateTime Timestamp { get; init; }
    public required int Pid { get; init; }
    public required string ClassName { get; init; }
    public required string WindowTitle { get; init; }
    public string ProcessName { get; init; } = "";
    public string ImagePath { get; init; } = "";
    public string CommandLine { get; init; } = "";
    public int? ParentPid { get; init; }
    public string ParentName { get; init; } = "";
    public DateTime? StartTime { get; init; }
    public DateTime? ExitTime { get; init; }
    public bool IsFlashSuspect { get; init; }
    /// <summary>의심 판정 사유(짧은 문구).</summary>
    public string SuspectReason { get; init; } = "";
    /// <summary>
    /// 콘솔 호스트(Windows Terminal·conhost) 창일 때, 창 표시 직전 2초~직후 0.5초에 시작한 프로세스 요약(추정 원인).
    /// 형식: "이름 (PID) &lt;- 부모 (부모 PID) | 명령줄". 짧게 끝났거나 콘솔·스크립트 계열이 앞에 온다.
    /// </summary>
    public IReadOnlyList<string> RelatedProcesses { get; init; } = [];

    public string RelatedText => string.Join(" / ", RelatedProcesses);

    /// <summary>프로세스 수명(ms). 시작 시각을 알면 시작→종료, 모르면 창 표시→종료. 실행 중이면 null.</summary>
    public double? LifetimeMs => ExitTime is { } exit ? (exit - (StartTime ?? Timestamp)).TotalMilliseconds : null;
}
