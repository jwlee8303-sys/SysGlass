using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Xml.Linq;
using SysGlass.Utilities;

namespace SysGlass.Services;

/// <summary>작업 스케줄러 자동 실행 등록 상태.</summary>
public enum StartupTaskState
{
    /// <summary>등록되어 있지 않음.</summary>
    None,
    /// <summary>현재 실행 파일 경로로 등록됨.</summary>
    Registered,
    /// <summary>등록되어 있지만 다른 경로(폴더를 옮기기 전 위치 등)를 가리킴.</summary>
    PathMismatch,
    /// <summary>조회에 실패함.</summary>
    Unknown,
}

/// <summary>
/// Windows 로그온 시 SysGlass를 자동 실행하는 작업 스케줄러 작업을 등록·취소·조회한다.
/// 앱이 관리자 권한(requireAdministrator)으로 실행되므로 Run 레지스트리 대신
/// "가장 높은 권한으로 실행" 작업을 써야 로그온 때 UAC 창 없이 시작된다.
/// Windows 기본 제공 작업 스케줄러 COM을 쓰며 새 의존성은 없다.
/// </summary>
public static class StartupTaskService
{
    public const string TaskName = "SysGlass";
    /// <summary>로그온 직후 탐색기(트레이)·센서 드라이버가 준비되도록 기다리는 시간.</summary>
    public const int DelaySeconds = 15;

    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    private const int TaskCreateOrUpdate = 6, TaskLogonInteractiveToken = 3;
    private const int ErrorFileNotFound = unchecked((int)0x80070002);

    /// <summary>작업 스케줄러 COM(Windows 기본 제공). schtasks.exe 출력은 콘솔 코드 페이지라 한글 경로가 깨질 수 있어 COM을 쓴다.</summary>
    private static dynamic RootFolder()
    {
        var type = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
        dynamic service = Activator.CreateInstance(type)!;
        service.Connect();
        return service.GetFolder("\\");
    }

    /// <summary>등록 상태와 등록된 실행 파일 경로(없으면 null)를 돌려준다.</summary>
    public static (StartupTaskState State, string? RegisteredPath) Query()
    {
        try
        {
            string xml;
            try { xml = (string)RootFolder().GetTask(TaskName).Xml; }
            catch (COMException ex) when (ex.HResult == ErrorFileNotFound) { return (StartupTaskState.None, null); }
            string? command = XDocument.Parse(xml).Descendants(Ns + "Command").FirstOrDefault()?.Value.Trim().Trim('"');
            if (string.IsNullOrEmpty(command)) return (StartupTaskState.PathMismatch, null);
            return (IsCurrentExe(command) ? StartupTaskState.Registered : StartupTaskState.PathMismatch, command);
        }
        catch (Exception ex)
        {
            Logger.Error("자동 실행 작업 조회 실패", ex);
            return (StartupTaskState.Unknown, null);
        }
    }

    /// <summary>현재 실행 파일로 작업을 등록한다. 같은 이름의 작업이 있으면 덮어쓴다. 실패하면 예외.</summary>
    public static void Register()
    {
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("실행 파일 경로를 알 수 없습니다.");
        string xml = BuildTaskXml(exe, WindowsIdentity.GetCurrent().Name);
        RootFolder().RegisterTask(TaskName, xml, TaskCreateOrUpdate, null, null, TaskLogonInteractiveToken, null);
    }

    /// <summary>작업을 삭제한다. 이미 없으면 아무것도 하지 않는다. 실패하면 예외.</summary>
    public static void Unregister()
    {
        try { RootFolder().DeleteTask(TaskName, 0); }
        catch (COMException ex) when (ex.HResult == ErrorFileNotFound) { /* 이미 없음 */ }
    }

    private static bool IsCurrentExe(string path)
    {
        try
        {
            return Environment.ProcessPath is { } current &&
                   string.Equals(Path.GetFullPath(path), Path.GetFullPath(current), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// 작업 정의. 현재 사용자 로그온 트리거(지연 포함), 가장 높은 권한, 실행 시간 제한 없음(기본 72시간이면 앱이 강제 종료됨),
    /// 배터리 사용 중에도 실행, 이미 실행 중이면 새로 시작하지 않음.
    /// </summary>
    internal static string BuildTaskXml(string exePath, string userId)
    {
        string exe = SecurityElement.Escape(exePath);
        string dir = SecurityElement.Escape(Path.GetDirectoryName(exePath) ?? "");
        string user = SecurityElement.Escape(userId);
        return $"""
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>Windows 로그온 시 SysGlass를 실행합니다. SysGlass 설정 창에서 등록을 취소할 수 있습니다.</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{user}</UserId>
                  <Delay>PT{DelaySeconds}S</Delay>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{user}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>false</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>"{exe}"</Command>
                  <WorkingDirectory>{dir}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }
}
