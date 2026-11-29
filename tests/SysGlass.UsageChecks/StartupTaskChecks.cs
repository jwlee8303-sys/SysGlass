using System.Xml.Linq;
using SysGlass.Services;

/// <summary>자동 실행 작업 정의(XML) 검사. 실제 작업 스케줄러에는 등록하지 않는다.</summary>
static class StartupTaskChecks
{
    public static void Run(Action<bool, string> check)
    {
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        const string exe = @"D:\도구 & 앱\SysGlass\SysGlass.exe";
        var doc = XDocument.Parse(StartupTaskService.BuildTaskXml(exe, @"PC\사용자<1>"));
        string? Get(string name) => doc.Descendants(ns + name).FirstOrDefault()?.Value;

        check(Get("Command") == $"\"{exe}\"", "실행 파일 경로를 따옴표로 감싸고 특수 문자를 이스케이프");
        check(Get("WorkingDirectory") == @"D:\도구 & 앱\SysGlass", "작업 폴더는 실행 파일 폴더");
        check(doc.Descendants(ns + "UserId").All(u => u.Value == @"PC\사용자<1>"), "트리거·주체 모두 현재 사용자");
        check(Get("RunLevel") == "HighestAvailable", "가장 높은 권한으로 실행");
        check(Get("LogonType") == "InteractiveToken", "로그온한 사용자 세션에서 실행");
        check(Get("ExecutionTimeLimit") == "PT0S", "실행 시간 제한 없음(기본 72시간 강제 종료 방지)");
        check(Get("Delay") == $"PT{StartupTaskService.DelaySeconds}S", "로그온 후 지연 실행");
        check(Get("DisallowStartIfOnBatteries") == "false" && Get("StopIfGoingOnBatteries") == "false", "배터리 사용 중에도 실행 유지");
        check(Get("MultipleInstancesPolicy") == "IgnoreNew", "이미 실행 중이면 새로 시작하지 않음");
        check(doc.Descendants(ns + "LogonTrigger").Count() == 1, "트리거는 로그온 하나");
    }
}
