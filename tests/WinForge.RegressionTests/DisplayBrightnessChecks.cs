using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;

namespace WinForge.RegressionTests;

internal static class DisplayBrightnessChecks
{
    internal static void Run(Assembly extras, Action<bool, string> check)
    {
        var schedule = extras.GetType("WinForge.Modules.Extras.DisplayBrightnessSchedule")!
            .GetMethod("TryGetPlan", BindingFlags.Static | BindingFlags.NonPublic)!;
        (bool Valid, int Percent, DateTime? Next) Plan(int hour, string day, string night, int nightBrightness = 35)
        {
            object?[] arguments = [new DateTime(2026, 12, 1, hour, 0, 0), day, 75, night, nightBrightness, null, null];
            return ((bool)schedule.Invoke(null, arguments)!, (int)arguments[5]!, (DateTime?)arguments[6]);
        }
        check(Plan(7, "07:00", "20:00") == (true, 75, new DateTime(2026, 12, 1, 20, 0, 0)) &&
              Plan(20, "07:00", "20:00") == (true, 35, new DateTime(2026, 12, 2, 7, 0, 0)),
            "Brightness plans wake at the next scheduled boundary, including the following morning");
        check(Plan(23, "20:00", "06:00") == (true, 75, new DateTime(2026, 12, 2, 6, 0, 0)) &&
              Plan(6, "20:00", "06:00") == (true, 35, new DateTime(2026, 12, 1, 20, 0, 0)),
            "Overnight brightness plans switch at the configured local hour");
        check(Plan(23, "07:00", "07:00") == (true, 75, null) &&
              Plan(23, "07:00", "20:00", 75) == (true, 75, null) && !Plan(23, "25:00", "20:00").Valid,
            "Constant brightness plans need no timer and invalid plans remain disabled");

        var sessionType = extras.GetType("WinForge.Modules.Extras.DisplayBrightnessSession")!;
        var monitorType = extras.GetType("WinForge.Modules.Extras.DisplayBrightnessMonitor")!;

        var displayDevices = extras.GetType("WinForge.Modules.Extras.DisplayDevices")!;
        var isActive = displayDevices.GetMethod("IsActive", BindingFlags.Static | BindingFlags.NonPublic)!;
        bool IsActive(uint flags) => (bool)isActive.Invoke(null, [flags])!;
        check(IsActive(5) && !IsActive(0) && !IsActive(9),
            "Brightness discovery excludes detached display devices and mirroring drivers");
        var getInstanceId = displayDevices.GetMethod("GetMonitorInstanceId", BindingFlags.Static | BindingFlags.NonPublic)!;
        var activeId = (string)getInstanceId.Invoke(null,
            [@"\\?\DISPLAY#PNL1234#5&active&0&UID512#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}"])!;
        var activeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { activeId };
        var panelService = extras.GetType("WinForge.Modules.Extras.InternalPanelBrightnessService")!;
        var isActiveInstance = panelService.GetMethod("IsActiveMonitorInstance", BindingFlags.Static | BindingFlags.NonPublic)!;
        bool IsActiveInstance(string name) => (bool)isActiveInstance.Invoke(null, [name, activeIds])!;
        check(IsActiveInstance(@"DISPLAY\pnl1234\5&active&0&UID512_0") &&
              !IsActiveInstance(@"DISPLAY\PNL1234\5&inactive&0&UID512_0"),
            "WMI panels must match a specific active device instance even when two panels share a model");

        var physicalType = sessionType.GetNestedType("PhysicalMonitor", BindingFlags.NonPublic)!;
        var panelType = extras.GetType("WinForge.Modules.Extras.InternalPanelBrightness")!;
        object Monitor(string id, uint current) => monitorType.GetConstructors().Single().Invoke(
            [id, id, 0u, 100u, current, true, null, null, null, null, null, false]);
        object Physical(object info, uint current) => physicalType.GetConstructors().Single().Invoke(
            [info, IntPtr.Zero, 0u, 100u, current, null, null, null, null, null]);
        var second = Physical(Monitor(@"\\.\DISPLAY8:0", 63), 63);
        var first = Physical(Monitor(@"\\.\DISPLAY2:0", 41), 41);
        var physicalList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(physicalType))!;
        physicalList.Add(second);
        physicalList.Add(first);
        var panels = Array.CreateInstance(panelType, 1);
        panels.SetValue(panelType.GetConstructors().Single().Invoke(["internal:fixture", "Internal fixture", (byte)40, new byte[] { 20, 40, 100 }]), 0);
        var sessionConstructor = sessionType.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
        var session = sessionConstructor.Invoke([physicalList, panels, 3]);
        var monitors = sessionType.GetProperty("Monitors")!.GetValue(session)!;
        var snapshots = ((IEnumerable)monitors).Cast<object>().ToArray();
        string Id(object monitor) => (string)monitorType.GetProperty("Id")!.GetValue(monitor)!;
        check(Id(snapshots[0]) == @"\\.\DISPLAY8:0" && Id(snapshots[1]) == @"\\.\DISPLAY2:0",
            "Live monitor snapshots preserve device-scoped physical IDs instead of replacing them with enumeration indices");
        var lookup = sessionType.GetMethod("FindPhysicalMonitor", BindingFlags.Instance | BindingFlags.NonPublic)!;
        check(ReferenceEquals(lookup.Invoke(session, [@"\\.\DISPLAY2:0"]), first) &&
              lookup.Invoke(session, ["1"]) is null && lookup.Invoke(session, [@"\\.\DISPLAY9:0"]) is null,
            "Hardware setters resolve stable device IDs after enumeration order changes and reject unrelated or obsolete numeric IDs");
        var internalPanel = snapshots.Single(monitor => Id(monitor).StartsWith("internal:", StringComparison.Ordinal));
        check((uint)monitorType.GetProperty("Minimum")!.GetValue(internalPanel)! == 20 &&
              (uint)monitorType.GetProperty("Maximum")!.GetValue(internalPanel)! == 100 &&
              (int)monitorType.GetProperty("Percent")!.GetValue(internalPanel)! == 25,
            "Internal-panel readback uses its actual supported brightness-level range consistently with percentage writes");
        var read = sessionType.GetMethod("GetVCPFeatureAndVCPFeatureReply", BindingFlags.Static | BindingFlags.NonPublic)!;
        check(read.GetParameters()[2].ParameterType == typeof(uint).MakeByRefType(),
            "Native DDC/CI code-type output reserves the full 32-bit MC_VCP_CODE_TYPE enum storage");
        var apply = sessionType.GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Single(method => method.Name == "ApplyBrightnessToMonitors");
        var requests = new List<(string Id, int Percent)>();
        Func<string, int, int?> setter = (id, percent) => { requests.Add((id, percent)); return percent; };
        object?[] InvokeArgs(int? percent, int delta, Func<string, int, int?> write) => [monitors, percent, delta, write];
        var outcome = ((int Supported, int Applied, int Failed, int? Brightness))apply.Invoke(null, InvokeArgs(null, -5, setter))!;
        check(outcome == (3, 3, 0, 38) && requests.Select(item => item.Percent).SequenceEqual([58, 36, 20]) &&
              requests.Select(item => item.Id).Distinct().Count() == 3,
            "Relative brightness changes preserve each display's starting level");
        requests.Clear();
        outcome = ((int, int, int, int?))apply.Invoke(null, InvokeArgs(null, 40, setter))!;
        check(requests.Select(item => item.Percent).SequenceEqual([100, 81, 65]),
            "Relative brightness increases clamp each display independently");
        requests.Clear();
        outcome = ((int, int, int, int?))apply.Invoke(null, InvokeArgs(null, -40, setter))!;
        check(requests.Select(item => item.Percent).SequenceEqual([23, 1, 0]),
            "Relative brightness decreases clamp each display independently");
        requests.Clear();
        outcome = ((int, int, int, int?))apply.Invoke(null, InvokeArgs(120, 0, setter))!;
        check(outcome == (3, 3, 0, 100) && requests.All(item => item.Percent == 100),
            "Overlay brightness clamps and applies the absolute value to every monitor");
        outcome = ((int, int, int, int?))apply.Invoke(null, InvokeArgs(45, 0,
            (id, percent) => id == @"\\.\DISPLAY8:0" ? throw new InvalidOperationException("fixture") : percent))!;
        check(outcome == (3, 2, 1, 45),
            "A failed monitor does not stop siblings and the displayed success count excludes failures");
        outcome = ((int, int, int, int?))apply.Invoke(null, InvokeArgs(45, 0, (_, _) => null))!;
        check(outcome == (3, 0, 3, null), "All failed writes report zero applied monitors and no successful brightness");

        var stepsType = extras.GetType("WinForge.Modules.Extras.BrightnessSteps")!;
        var empty = stepsType.GetProperty("Empty", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var append = stepsType.GetMethod("Append", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var stepTarget = stepsType.GetMethod("Apply", BindingFlags.Instance | BindingFlags.NonPublic)!;
        int[] burst = [20, 20, 20, -17, 4, -20, -20, -20, -20, -20, -20, 8, -3, 20];
        var batch = burst.Aggregate(empty, (steps, delta) => append.Invoke(steps, [delta])!);
        check(Enumerable.Range(0, 101).All(initial =>
                (int)stepTarget.Invoke(batch, [initial])! ==
                burst.Aggregate(initial, (percent, delta) => Math.Clamp(percent + delta, 0, 100))),
            "Combining rapid shortcut events preserves ordered clamping and direction changes at both limits");
        check((int)stepTarget.Invoke(append.Invoke(append.Invoke(empty, [10]), [-5]), [97])! == 95 &&
              (int)stepTarget.Invoke(append.Invoke(append.Invoke(empty, [-10]), [5]), [3])! == 5,
            "Opposing steps cannot net out a step that was clipped at a brightness limit");

        var workerType = extras.GetType("WinForge.Modules.Extras.DisplayBrightnessWorker")!;
        var resultType = workerType.GetNestedType("Result", BindingFlags.NonPublic)!;
        var runWorker = typeof(DisplayBrightnessChecks).GetMethod(nameof(RunWorker), BindingFlags.Static | BindingFlags.NonPublic)!;
        var noPhysicalMonitors = Activator.CreateInstance(physicalList.GetType());
        runWorker.MakeGenericMethod(workerType, resultType, sessionType).Invoke(null,
            [(Func<object>)(() => sessionConstructor.Invoke([noPhysicalMonitors, panels, 1])), check]);
        // Fixture handles are zero and were never acquired from Windows; no physical resources need disposal.
    }

    private static void RunWorker<TWorker, TResult, TSession>(Func<object> createFixture, Action<bool, string> check)
        where TWorker : IDisposable
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var firstResult = new ManualResetEventSlim();
        using var secondResult = new ManualResetEventSlim();
        var discoveries = 0;
        var results = 0;
        var successfulWrites = 0;
        var session = createFixture();
        Action<TWorker, TResult> completed = (_, result) =>
        {
            if (typeof(TResult).GetProperty("Applied")!.GetValue(result) is 1)
                Interlocked.Increment(ref successfulWrites);
            var resultNumber = Interlocked.Increment(ref results);
            if (resultNumber == 1) firstResult.Set();
            else if (resultNumber == 2) secondResult.Set();
        };
        Func<TSession> discover = () =>
        {
            Interlocked.Increment(ref discoveries);
            started.Set();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Fixture discovery was not released.");
            return (TSession)session;
        };
        using var worker = (TWorker)Activator.CreateInstance(typeof(TWorker),
            [completed, (Action<Exception>)(_ => { }), discover])!;
        var invalidate = typeof(TWorker).GetMethod("Invalidate", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var adjust = typeof(TWorker).GetMethod("Adjust", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var targets = (IDictionary)typeof(TSession).GetField("_shortcutTargets", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;

        invalidate.Invoke(worker, [true, false]);
        try
        {
            check(started.Wait(TimeSpan.FromSeconds(5)), "Enabling shortcuts warms the brightness session before any input");
            adjust.Invoke(worker, [5]);
            adjust.Invoke(worker, [5]);
            adjust.Invoke(worker, [-5]);
        }
        finally { release.Set(); }

        check(firstResult.Wait(TimeSpan.FromSeconds(5)) && results == 1 && (int?)targets["internal:fixture"] == 30,
            "Events received during discovery complete as one batch without losing a step");
        adjust.Invoke(worker, [5]);
        check(secondResult.Wait(TimeSpan.FromSeconds(5)) && discoveries == 1 && successfulWrites == 2 &&
              (int?)targets["internal:fixture"] == 35,
            "Successive shortcuts reuse discovery and accumulate small steps across discrete hardware levels");
    }

    internal static void ReadConnected(Action<bool, string> check)
    {
        var extras = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "modules", "WinForge.Modules.Extras.dll"));
        var type = extras.GetType("WinForge.Modules.Extras.DisplayBrightnessSession")!;
        var timer = Stopwatch.StartNew();
        using var session = (IDisposable)type.GetMethod("Discover")!.Invoke(null, null)!;
        var fullDiscovery = timer.ElapsedMilliseconds;
        timer.Restart();
        using var fast = (IDisposable)type.GetMethod("DiscoverBrightnessOnly", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, null)!;
        Console.WriteLine($"Read-only discovery timing: full panel {fullDiscovery} ms, brightness only {timer.ElapsedMilliseconds} ms.");
        var monitors = ((IEnumerable)type.GetProperty("Monitors")!.GetValue(session)!).Cast<object>().ToArray();
        Console.WriteLine("Read-only connected display data (no hardware controls were written):");
        Console.WriteLine(JsonSerializer.Serialize(monitors, new JsonSerializerOptions { WriteIndented = true }));
        check(monitors.Length > 0, "Own Windows APIs return at least one connected monitor with successful native control readback");
        foreach (var monitor in monitors)
        {
            var model = monitor.GetType();
            var id = (string)model.GetProperty("Id")!.GetValue(monitor)!;
            if ((bool)model.GetProperty("SupportsBrightness")!.GetValue(monitor)!)
            {
                var minimum = (uint)model.GetProperty("Minimum")!.GetValue(monitor)!;
                var maximum = (uint)model.GetProperty("Maximum")!.GetValue(monitor)!;
                var current = (uint)model.GetProperty("Current")!.GetValue(monitor)!;
                check(maximum > minimum && current >= minimum && current <= maximum,
                    $"Connected display {id} returns a real brightness value inside its native supported range");
            }
        }
        var brightnessMonitors = ((IEnumerable)type.GetProperty("Monitors")!.GetValue(fast)!).Cast<object>().ToArray();
        check(brightnessMonitors.Any(monitor => (bool)monitor.GetType().GetProperty("SupportsBrightness")!.GetValue(monitor)! ||
              monitor.GetType().GetProperty("VcpBrightness")!.GetValue(monitor) is not null),
            "Shortcut discovery reads a supported native brightness control without fetching unrelated controls");
    }
}
