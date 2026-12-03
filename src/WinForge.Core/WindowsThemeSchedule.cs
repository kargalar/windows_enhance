using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Win32;

namespace WinForge.Core;

public static class WindowsThemeSchedule
{
    public const string Command = "--apply-scheduled-theme";
    private const string StateKey = @"Software\WinForge\ThemeSchedule";
    private const string StateValue = "Configuration";
    private const int CreateOrUpdate = 6;
    private const int InteractiveToken = 3;
    private const int FileNotFound = unchecked((int)0x80070002);

    private sealed record Configuration(WindowsThemePlan Plan, WindowsThemeSnapshot Original);

    public static WindowsThemeSnapshot CaptureOriginal() => WithLock(_ => ReadConfiguration()?.Original ?? WindowsTheme.Read());

    public static bool Toggle(WindowsThemeTarget target) => WithLock(_ => WindowsTheme.Toggle(target));

    public static void Install(WindowsThemePlan plan, WindowsThemeSnapshot original)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, "WinForge.exe");
        if (!File.Exists(executable)) throw new FileNotFoundException("Tema görevi için WinForge.exe bulunamadı.", executable);

        WithLock(user =>
        {
            var previous = ReadConfiguration();
            var current = WindowsTheme.Read();
            var definition = CreateTaskDefinition(user, executable, DateTime.Today, plan);
            try
            {
                WindowsTheme.Apply(plan.IsLightAt(TimeOnly.FromDateTime(DateTime.Now)), plan.Target);
                WriteConfiguration(new Configuration(plan, previous?.Original ?? original));
                RegisterTask(TaskName(user), user, definition, CreateOrUpdate);
            }
            catch
            {
                WriteConfiguration(previous);
                WindowsTheme.Restore(current);
                throw;
            }
            return true;
        });
    }

    public static void Remove(WindowsThemeSnapshot? restore = null)
    {
        WithLock(user =>
        {
            var registered = ReadConfiguration();
            if (registered is not null)
            {
                WithTaskFolder(folder =>
                {
                    try { folder.DeleteTask(TaskName(user), 0); }
                    catch (COMException error) when (error.HResult == FileNotFound) { }
                });
            }
            if (restore is { } original) WindowsTheme.Restore(registered?.Original ?? original);
            if (registered is not null) WriteConfiguration(null);
            return true;
        });
    }

    public static int Run()
    {
        try
        {
            WithLock(_ =>
            {
                if (ReadConfiguration() is { Plan: var plan })
                    WindowsTheme.Apply(plan.IsLightAt(TimeOnly.FromDateTime(DateTime.Now)), plan.Target);
                return true;
            });
            SettingsChangeBroadcaster.BroadcastAsync().GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception error)
        {
            return error.HResult;
        }
    }

    internal static string CreateTaskDefinition(string user, string executable, DateTime today, WindowsThemePlan plan)
    {
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        XElement Daily(TimeOnly time) => new(ns + "CalendarTrigger",
            new XElement(ns + "StartBoundary", today.Date.Add(time.ToTimeSpan()).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)),
            new XElement(ns + "ScheduleByDay", new XElement(ns + "DaysInterval", 1)));

        var triggers = new XElement(ns + "Triggers",
            new XElement(ns + "LogonTrigger", new XElement(ns + "UserId", user)),
            new XElement(ns + "SessionStateChangeTrigger",
                new XElement(ns + "UserId", user), new XElement(ns + "StateChange", "SessionUnlock")));
        if (plan.LightStart != plan.DarkStart)
            triggers.Add(Daily(plan.LightStart), Daily(plan.DarkStart));

        return new XElement(ns + "Task", new XAttribute("version", "1.4"),
            new XElement(ns + "RegistrationInfo", new XElement(ns + "Description", "Applies the current WinForge light or dark theme schedule.")),
            triggers,
            new XElement(ns + "Principals", new XElement(ns + "Principal", new XAttribute("id", "CurrentUser"),
                new XElement(ns + "UserId", user), new XElement(ns + "LogonType", "InteractiveToken"),
                new XElement(ns + "RunLevel", "LeastPrivilege"))),
            new XElement(ns + "Settings",
                new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"),
                new XElement(ns + "DisallowStartIfOnBatteries", false),
                new XElement(ns + "StopIfGoingOnBatteries", false),
                new XElement(ns + "StartWhenAvailable", true),
                new XElement(ns + "ExecutionTimeLimit", "PT1M")),
            new XElement(ns + "Actions", new XAttribute("Context", "CurrentUser"),
                new XElement(ns + "Exec", new XElement(ns + "Command", executable), new XElement(ns + "Arguments", Command))))
            .ToString(SaveOptions.DisableFormatting);
    }

    internal static void RegisterTask(string taskName, string user, string definition, int flags) => WithTaskFolder(folder =>
    {
        object? task = folder.RegisterTask(taskName, definition, flags, user, null, InteractiveToken, null);
        if (task is not null) Marshal.ReleaseComObject(task);
    });

    private static string TaskName(string user) => $"WinForge Theme Schedule ({user})";

    private static void WithTaskFolder(Action<dynamic> action)
    {
        var type = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
        dynamic service = Activator.CreateInstance(type)!;
        object? folder = null;
        try
        {
            service.Connect();
            folder = service.GetFolder(@"\");
            action(folder!);
        }
        finally
        {
            if (folder is not null) Marshal.ReleaseComObject(folder);
            Marshal.ReleaseComObject(service);
        }
    }

    private static Configuration? ReadConfiguration()
    {
        using var key = Registry.CurrentUser.OpenSubKey(StateKey);
        return key?.GetValue(StateValue) is string value ? JsonSerializer.Deserialize<Configuration>(value) : null;
    }

    private static void WriteConfiguration(Configuration? configuration)
    {
        if (configuration is null)
        {
            using var key = Registry.CurrentUser.OpenSubKey(StateKey, writable: true);
            key?.DeleteValue(StateValue, throwOnMissingValue: false);
        }
        else
        {
            using var key = Registry.CurrentUser.CreateSubKey(StateKey);
            key.SetValue(StateValue, JsonSerializer.Serialize(configuration), RegistryValueKind.String);
        }
    }

    private static T WithLock<T>(Func<string, T> action)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User?.Value ?? throw new InvalidOperationException("Windows kullanıcı kimliği okunamadı.");
        using var mutex = new Mutex(false, $@"Global\WinForge.ThemeSchedule.{user}");
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(10))) throw new TimeoutException("Windows tema planı başka bir işlem tarafından kullanılıyor.");
        }
        catch (AbandonedMutexException) { /* The previous process exited and this thread now owns the mutex. */ }

        try { return action(user); }
        finally { mutex.ReleaseMutex(); }
    }
}
