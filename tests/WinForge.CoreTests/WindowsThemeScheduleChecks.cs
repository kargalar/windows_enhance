using System.Security.Principal;
using System.Xml.Linq;
using WinForge.Core;

internal static class WindowsThemeScheduleChecks
{
    private static readonly XNamespace TaskNamespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private static readonly WindowsThemePlan Overnight = new(new TimeOnly(20, 0), new TimeOnly(6, 0), WindowsThemeTarget.System);

    internal static void Run(Action<bool, string> check)
    {
        const string user = "S-1-5-21-1-2-3-1001";
        const string executable = @"C:\Tools & Apps\WinForge.exe";
        var root = XElement.Parse(Definition(user, executable, Overnight));
        XName Name(string localName) => TaskNamespace + localName;

        check(root.Descendants(Name("StartBoundary")).Select(element => element.Value)
                .SequenceEqual(["2026-12-01T20:00:00", "2026-12-01T06:00:00"]),
            "Overnight themes have two daily boundaries in local time");
        check(root.Descendants(Name("UserId")).Count() == 3 && root.Descendants(Name("UserId")).All(element => element.Value == user) &&
              root.Descendants(Name("LogonType")).Single().Value == "InteractiveToken" &&
              root.Descendants(Name("RunLevel")).Single().Value == "LeastPrivilege" &&
              root.Descendants(Name("StateChange")).Single().Value == "SessionUnlock",
            "Windows starts the theme task in the current user's interactive session, including logon and unlock");
        check(root.Descendants(Name("Command")).Single().Value == executable &&
              root.Descendants(Name("Arguments")).Single().Value == WindowsThemeSchedule.Command,
            "The task preserves executable paths with spaces and XML metacharacters and runs the lightweight command");
        check(!XElement.Parse(Definition(user, executable, Overnight with { DarkStart = Overnight.LightStart }))
                 .Descendants(Name("CalendarTrigger")).Any() &&
              (Overnight with { DarkStart = Overnight.LightStart }).IsLightAt(new TimeOnly(3, 0)),
            "Equal times keep light mode without a redundant daily trigger");
        check(Overnight.IsLightAt(new TimeOnly(20, 0)) && Overnight.IsLightAt(new TimeOnly(0, 0)) &&
              !Overnight.IsLightAt(new TimeOnly(6, 0)),
            "The task calculates the current overnight period when a trigger runs late");
    }

    internal static void ValidateWithTaskScheduler(Action<bool, string> check)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User!.Value;
        const int validateOnly = 1;
        WindowsThemeSchedule.RegisterTask($"WinForge Theme Fixture {Guid.NewGuid():N}", user,
            Definition(user, Environment.ProcessPath!, Overnight), validateOnly);
        check(true, "Windows Task Scheduler accepts the production task definition");
    }

    private static string Definition(string user, string executable, WindowsThemePlan plan) =>
        WindowsThemeSchedule.CreateTaskDefinition(user, executable, new DateTime(2026, 12, 1), plan);
}
