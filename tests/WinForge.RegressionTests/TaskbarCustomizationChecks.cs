using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows.Threading;
using WinForge.Core;

namespace WinForge.RegressionTests;

internal static class TaskbarCustomizationChecks
{
    private static Assembly ModuleAssembly => Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "modules", "WinForge.Modules.Taskbar.dll"));

    internal static void Run(string directory, Action<bool, string> check)
    {
        TestMigration(directory, check);
        var module = (ITweakModule)Activator.CreateInstance(ModuleAssembly.GetType("WinForge.Modules.Taskbar.TaskbarModule")!)!;
        module.Initialize(new Context());
        check(module.Settings.Select(setting => setting.Key).Distinct().Count() == module.Settings.Count,
            "Unified taskbar settings have no collisions between registry icon size, visual icon size and tray entries");
        var discovered = ModuleAssembly.GetTypes().Where(type => typeof(ITweakModule).IsAssignableFrom(type) &&
            !type.IsAbstract && type.GetConstructor(Type.EmptyTypes) is not null).ToArray();
        var preferences = (ITweakModule)Activator.CreateInstance(ModuleAssembly.GetType("WinForge.Modules.Taskbar.WindowsTaskbarSettingsModule")!)!;
        check(discovered.ToHashSet().SetEquals([module.GetType(), preferences.GetType()]),
            "The host discovers the Windows taskbar preferences and the custom taskbar module");
        check(preferences.IsPersistent && !preferences.Settings.Select(setting => setting.Key).Intersect(module.Settings.Select(setting => setting.Key)).Any(),
            "Persistent Windows preferences own distinct keys from the custom taskbar controls");
        check(new[] { "hide-start", "hide-volume", "hide-network", "hide-battery", "hide-microphone", "hide-location", "hide-studio-effects", "hide-recall", "hide-language", "hide-bell", "hide-show-desktop", "show-desktop-width", "dock-animation" }
            .All(key => module.Settings.Any(setting => setting.Key == key)), "The unified panel exposes every requested visibility and dock control");
        TestRules(check);
        TestBackground(check);
        TestClock(module, check);
        TestTraySpacing(check);
        TestOverflowLayout(module, check);
    }

    private static void TestOverflowLayout(ITweakModule module, Action<bool, string> check)
    {
        var settings = new Context().Settings;
        var catalog = ModuleAssembly.GetType("WinForge.Modules.Taskbar.TaskbarStyleCatalog")!.GetMethod("Build", BindingFlags.Static | BindingFlags.NonPublic)!;
        IReadOnlyList<ShellStyleRule> Build() => (IReadOnlyList<ShellStyleRule>)catalog.Invoke(null, [settings, DateTime.Now, null])!;
        const string overflow = "SystemTray.NotificationAreaOverflow";
        var keys = new[] { "overflow-columns", "overflow-icon-size", "overflow-icon-padding", "overflow-icon-padding-x", "overflow-icon-padding-y", "overflow-icon-gap-x", "overflow-icon-gap-y", "overflow-panel-padding", "overflow-panel-radius", "tray-icon-padding-x", "tray-icon-padding-y" };
        check(keys.All(key => module.Settings.Count(setting => setting.Key == key && setting.Kind == SettingKind.Number) == 1),
            "The unified module exposes independent visible and hidden icon layout controls");
        settings.Set("tray-icon-padding", 2);
        settings.Set("tray-icon-padding-x", 5);
        settings.Set("overflow-icon-padding", 4);
        settings.Set("overflow-icon-padding-y", 7);
        settings.Set("overflow-icon-size", 32);
        settings.Set("overflow-icon-gap-x", 5);
        settings.Set("overflow-icon-gap-y", 8);
        var rules = Build();
        check(rules.Single(rule => rule.Selector == "SystemTray.NotificationAreaIcons SystemTray.NotifyIconView").Properties["Padding"] == "5,2,5,2" &&
              rules.Single(rule => rule.Selector == overflow + " SystemTray.NotifyIconView").Properties["Padding"] == "4,7,4,7",
            "Visible and hidden icons have independent padding with per-axis overrides and common fallback");
        var icon = rules.Single(rule => rule.Selector == overflow + " SystemTray.NotifyIconView");
        check(icon.Properties["Width"] == "32" && icon.Properties["Height"] == "32" && icon.Properties["Margin"] == "2.5,4,2.5,4",
            "Hidden icons apply cell size and independently split horizontal and vertical gaps");
        settings.Set("overflow-columns", 3);
        settings.Set("overflow-panel-padding", 10);
        settings.Set("overflow-panel-radius", 12);
        rules = Build();
        check(rules.Single(rule => rule.Properties.ContainsKey("MaximumRowsOrColumns")).Properties["MaximumRowsOrColumns"] == "3" &&
              rules.Single(rule => rule.Properties.ContainsKey("Orientation")).Properties["Orientation"] == "Horizontal" &&
              rules.Any(rule => rule.Selector == overflow && rule.Properties.GetValueOrDefault("Width") == "Auto"),
            "Custom columns fill rows horizontally and release the native fixed panel width");
        check(rules.Any(rule => rule.Selector == overflow + " ItemsControl" && rule.Properties.GetValueOrDefault("Padding") == "10") &&
              rules.Any(rule => rule.Selector == overflow + " Border#OverflowFlyoutBackgroundBorder" && rule.Properties.GetValueOrDefault("CornerRadius") == "12"),
            "Overflow panel edge padding and corner radius are scoped to the hidden panel");
        settings.Set("overflow-columns", 999);
        settings.Set("overflow-icon-size", 999);
        settings.Set("overflow-icon-padding-y", 999);
        rules = Build();
        check(rules.Single(rule => rule.Properties.ContainsKey("MaximumRowsOrColumns")).Properties["MaximumRowsOrColumns"] == "20" &&
              rules.Single(rule => rule.Selector == overflow + " SystemTray.NotifyIconView").Properties["Width"] == "64" &&
              rules.Single(rule => rule.Selector == overflow + " SystemTray.NotifyIconView").Properties["Padding"] == "4,24,4,24",
            "Persisted overflow values are bounded before reaching native properties");
        foreach (var key in keys.Append("tray-icon-padding"))
            settings.Set(key, key is "overflow-columns" or "overflow-icon-size" ? 0 : -1);
        check(Build().Count == 0, "Resetting visible and hidden tray controls releases every style for native restoration");
    }

    private static void TestTraySpacing(Action<bool, string> check)
    {
        var settings = new Context().Settings;
        var catalog = ModuleAssembly.GetType("WinForge.Modules.Taskbar.TaskbarStyleCatalog")!.GetMethod("Build", BindingFlags.Static | BindingFlags.NonPublic)!;
        IReadOnlyList<ShellStyleRule> Build() => (IReadOnlyList<ShellStyleRule>)catalog.Invoke(null, [settings, DateTime.Now, null])!;
        check(Build().Count == 0, "Default tray spacing preserves native layout");
        settings.Set("tray-icon-gap", 5);
        var appRule = Build().Single();
        check(appRule.Selector == "SystemTray.NotificationAreaIcons SystemTray.NotifyIconView" && appRule.Properties["Margin"] == "2.5,0,2.5,0",
            "Application spacing is shared between both sides and excludes overflow icons");
        settings.Set("tray-icon-size", 24);
        settings.Set("tray-icon-padding", 3);
        var sizeRule = Build().Single(rule => rule.Properties.ContainsKey("Width"));
        check(sizeRule.Properties["Width"] == "24" && sizeRule.Properties["Height"] == "24" && sizeRule.Properties["Padding"] == "3" &&
              Build().Single(rule => rule.Properties.ContainsKey("Margin")).Properties["Margin"] == "2.5,0,2.5,0",
            "Tray size, padding and spacing apply independently");
        settings.Set("tray-two-rows", true);
        check(Build().Single(rule => rule.Selector == "SystemTray.NotificationAreaIcons").Properties["Height"] == "48",
            "Two tray rows accommodate the selected icon size");
        settings.Set("tray-two-rows", false);
        settings.Set("tray-icon-size", 0);
        settings.Set("tray-icon-padding", -1);
        settings.Set("system-icon-gap", 0);
        check(Build().Where(rule => rule.Selector.EndsWith(" SystemTray.IconView")).Count(rule => rule.Properties["Margin"] == "0,0,0,0") == 3 &&
              Build().All(rule => !rule.Selector.Contains("NotificationCenterButton")),
            "Zero system spacing removes outer gaps without changing clock or desktop controls");
        settings.Set("tray-group-gap", 200);
        settings.Set("clock-gap", 200);
        check(Build().Single(rule => rule.Selector == "SystemTray.NotificationAreaIcons").Properties["Margin"] == "12,0,12,0" &&
              Build().All(rule => !rule.Selector.Contains("NotificationCenterButton")),
            "Group spacing is bounded and obsolete clock spacing cannot reserve a gap");
        foreach (var key in new[] { "tray-icon-gap", "system-icon-gap", "tray-group-gap", "clock-gap" }) settings.Set(key, -1);
        check(Build().Count == 0, "Resetting spacing removes all overrides for native restoration");
    }

    private static void TestClock(ITweakModule module, Action<bool, string> check)
    {
        var settings = new Context().Settings;
        var now = new DateTime(2026, 11, 1, 14, 5, 9);
        var catalog = ModuleAssembly.GetType("WinForge.Modules.Taskbar.TaskbarStyleCatalog")!.GetMethod("Build", BindingFlags.Static | BindingFlags.NonPublic)!;
        IReadOnlyList<ShellStyleRule> Build() => (IReadOnlyList<ShellStyleRule>)catalog.Invoke(null, [settings, now, null])!;
        ShellStyleRule? Rule(string name) => Build().SingleOrDefault(rule => rule.Selector == $"TextBlock#{name}InnerTextBlock");

        check(Rule("Time") is null && Rule("Date") is null, "Default clock leaves the Windows date and time unchanged");
        foreach (var (key, name, minimum) in new[] { ("time-format", "Time", 10), ("date-format", "Date", 15) })
        {
            var descriptor = module.Settings.Single(setting => setting.Key == key);
            check(descriptor.Kind == SettingKind.Text && descriptor.Options.Length >= minimum && descriptor.Options.Contains("") &&
                  descriptor.Options.All(descriptor.OptionLabels.ContainsKey), $"{key} offers labeled presets while preserving manual editing and Windows default");
            foreach (var format in descriptor.Options.Where(format => format.Length > 0))
            {
                settings.Set(key, format);
                check(Rule(name)?.Properties["Text"] == now.ToString(format, CultureInfo.CurrentCulture), $"Clock preset {format} formats correctly");
            }
            settings.Set(key, "");
        }

        check(module.Settings.All(setting => setting.Key is not ("clock-width" or "clock-gap")),
            "Clock sizing is automatic without manual width or gap controls");
        settings.Set("time-format", "HH:mm");
        check(Build().Count(rule => rule.Properties.GetValueOrDefault("Width") == "Auto" && rule.Properties.GetValueOrDefault("MinWidth") == "0") == 5,
            "Custom clock formatting releases cached widths throughout the clock container");
        settings.Set("clock-width", 180);
        settings.Set("clock-gap", 32);
        check(Build().Single(rule => rule.Selector == "SystemTray.OmniButton#NotificationCenterButton").Properties["Margin"] == "0" &&
              Build().All(rule => !rule.Properties.Values.Contains("180")),
            "Previously saved clock width and gap cannot override automatic sizing");
        settings.Set("clock-width", 0);

        settings.Set("time-format", "HH:mm 'özel'");
        settings.Set("date-format", "yyyy 'yılı' MMMM");
        check(Rule("Time")?.Properties["Text"] == "14:05 özel" && Rule("Date")?.Properties["Text"] == now.ToString("yyyy 'yılı' MMMM"),
            "Custom clock formats remain supported");
        settings.Set("clock-display", "Yalnızca tarih");
        check(Rule("Time")?.Properties["Visibility"] == "Collapsed" && Rule("Date")?.Properties.ContainsKey("Text") == true,
            "Date-only mode collapses the time while preserving the chosen date format");
        settings.Set("clock-display", "Yalnızca saat");
        check(Rule("Date")?.Properties["Visibility"] == "Collapsed" && Rule("Time")?.Properties["Text"] == "14:05 özel",
            "Time-only mode collapses the date while preserving the chosen time format");
        settings.Set("clock-display", "Tarih ve saat");
        check(Build().All(rule => !rule.Properties.ContainsKey("Visibility")) && Rule("Date")?.Properties.ContainsKey("Text") == true,
            "Returning to both removes collapse rules and restores the saved formats");
        settings.Set("time-format", "");
        settings.Set("date-format", "");
        settings.Set("clock-display", "Yalnızca saat");
        check(Rule("Time") is null && Rule("Date")?.Properties["Visibility"] == "Collapsed",
            "Time-only mode also works with the native Windows time format");
        settings.Set("clock-display", "Yalnızca tarih");
        check(Rule("Date") is null && Rule("Time")?.Properties["Visibility"] == "Collapsed",
            "Date-only mode also works with the native Windows date format");
        check(Build().Any(rule => rule.Selector.EndsWith(" SystemTray.DateTimeIconContent") && rule.Properties["Width"] == "Auto"),
            "Single-line clock display also keeps automatic content sizing");
    }

    private static void TestBackground(Action<bool, string> check)
    {
        var settings = new Context().Settings;
        var catalog = ModuleAssembly.GetType("WinForge.Modules.Taskbar.TaskbarStyleCatalog")!.GetMethod("Build", BindingFlags.Static | BindingFlags.NonPublic)!;
        IReadOnlyList<ShellStyleRule> Build() => (IReadOnlyList<ShellStyleRule>)catalog.Invoke(null, [settings, DateTime.Now, null])!;
        string? Fill() => Build().SingleOrDefault(rule => rule.Selector == "Rectangle#BackgroundFill")?.Properties["Fill"];

        settings.Set("background-color", "#abcdef");
        settings.Set("background-opacity", 50);
        check(Fill() is null, "Stored custom background values leave the Windows background untouched until enabled");
        settings.Set("custom-background", true);
        check(Fill() == "#80ABCDEF" && Build().All(rule => !rule.Properties.ContainsKey("Opacity")),
            "Custom color and 50 percent opacity affect only the background brush, preserving icon opacity");
        settings.Set("background-opacity", -10);
        check(Fill() == "#00ABCDEF", "Background opacity clamps below zero to full transparency");
        settings.Set("background-opacity", 200);
        check(Fill() == "#FFABCDEF", "Background opacity clamps above 100 to fully opaque");
        settings.Set("theme", "Dock");
        check(Fill() == "#FFABCDEF" && Build().Any(rule => rule.Selector == "Taskbar.TaskbarFrame" && rule.Properties.ContainsKey("Margin")),
            "Custom background overrides theme color while preserving Dock layout");
        settings.Set("custom-background", false);
        check(Fill() == "#E6222936", "Disabling custom background restores the selected theme color and alpha");
        settings.Set("theme", "Varsayılan");
        check(Fill() is null, "Disabling custom background with the default theme releases the background override");
        settings.Set("custom-background", true);
        foreach (var invalid in new[] { "", "#123", "#FF123456", "#GG0000", "# 12345" })
        {
            settings.Set("background-color", invalid);
            var rejected = false;
            try { Build(); }
            catch (TargetInvocationException exception) when (exception.InnerException is ArgumentException) { rejected = true; }
            check(rejected, $"Invalid stored background color '{invalid}' is rejected before reaching the native bridge");
        }
    }

    private static void TestMigration(string directory, Action<bool, string> check)
    {
        var path = Path.Combine(directory, "taskbar-migration.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            Enabled = new[] { "shell-customization", "tray-icons", "unrelated" },
            Values = new Dictionary<string, Dictionary<string, string>>
            {
                ["taskbar"] = new() { ["icon-size"] = "Orta", ["theme"] = "Cam" },
                ["shell-customization"] = new() { ["icon-size"] = "32", ["theme"] = "Gece", ["hide-start"] = "true" },
                ["tray-icons"] = new() { ["tray-example"] = "false" }
            }
        }));
        var store = new SettingsStore(path);
        check(store.Enabled.SetEquals(["taskbar", "unrelated"]) && !store.Values.ContainsKey("shell-customization") && !store.Values.ContainsKey("tray-icons"),
            "Legacy enabled modules migrate to one taskbar module while preserving unrelated modules");
        var values = store.For("taskbar");
        check(store.For("windows-taskbar-settings")["icon-size"] == "Orta" && !store.Enabled.Contains("windows-taskbar-settings") &&
              values["app-icon-size"] == "32" && values["theme"] == "Cam" && values["hide-start"] == "true" && values["tray-example"] == "false",
            "Taskbar migration preserves both icon sizes, current-setting precedence and individual tray choices");
        check(values["behavior-enabled"] == "false" && values["design-enabled"] == "true" && values["tray-enabled"] == "true",
            "Migration preserves the independent activation state of each legacy taskbar component");
        store.Save();
        check(new SettingsStore(path).For("taskbar").OrderBy(pair => pair.Key).SequenceEqual(values.OrderBy(pair => pair.Key)), "Taskbar migration is idempotent after save and reload");
    }

    private static ShellVisualNode Node(ulong handle, ulong parent, string type, string name = "", string text = "") =>
        new(handle, parent, type, name, "", "", 20, 20, 1, "Visible", text, "", 0, 0, 20, 20);

    private static IReadOnlyList<ShellStyleRule> Rules(IModuleSettings settings, IReadOnlyList<ShellVisualNode> tree) =>
        (IReadOnlyList<ShellStyleRule>)ModuleAssembly.GetType("WinForge.Modules.Taskbar.TaskbarSystemIcons")!
            .GetMethod("Build", BindingFlags.Static | BindingFlags.NonPublic, [typeof(IModuleSettings), typeof(IReadOnlyList<ShellVisualNode>)])!.Invoke(null, [settings, tree])!;

    private static void TestRules(Action<bool, string> check)
    {
        ShellVisualNode[] tree =
        [
            Node(1, 0, "SystemTray.OmniButton", "ControlCenterButton"),
            Node(2, 1, "SystemTray.IconView"), Node(3, 2, "Windows.UI.Xaml.Controls.TextBlock", text: "\uE993"),
            Node(4, 1, "SystemTray.IconView"), Node(5, 4, "Windows.UI.Xaml.Controls.TextBlock", text: "\uE839"),
            Node(6, 1, "SystemTray.IconView"), Node(7, 6, "SystemTray.BatteryIconContent"),
            Node(10, 0, "SystemTray.OmniButton", "NotificationCenterButton"),
            Node(11, 10, "SystemTray.IconView"), Node(12, 11, "Windows.UI.Xaml.Controls.TextBlock", text: "\uF2A3"),
            Node(13, 10, "SystemTray.IconView"), Node(14, 13, "SystemTray.DateTimeIconContent"),
            Node(20, 0, "SystemTray.Stack", "ShowDesktopStack"), Node(21, 20, "SystemTray.IconView"),
            Node(30, 0, "SystemTray.IconView"), Node(31, 30, "Windows.UI.Xaml.Controls.TextBlock", text: "\uF47F"),
            Node(40, 0, "SystemTray.IconView"), Node(41, 40, "SystemTray.LanguageTextIconContent"),
            Node(50, 0, "SystemTray.NotifyIconView"), Node(51, 50, "Windows.UI.Xaml.Controls.TextBlock", text: "\uE993")
        ];
        var settings = new Context().Settings;
        check(Rules(settings, tree).Count == 0, "Default system icon settings leave every shell property untouched");
        foreach (var key in new[] { "volume", "network", "battery", "language" }) settings.Set("hide-" + key, true);
        settings.Set("hide-bell", "when-empty");
        settings.Set("show-desktop-width", 999);
        var rules = Rules(settings, tree);
        check(rules.Any(rule => rule.Selector == "@1" && rule.Properties["Visibility"] == "Collapsed"),
            "Hiding every quick-settings icon also removes its empty clickable container");
        settings.Set("hide-volume", false);
        check(Rules(settings, tree).All(rule => rule.Selector != "@1"), "Restoring one system icon also restores access to quick settings");
        settings.Set("hide-volume", true);
        var unknownTree = tree.Append(Node(60, 1, "SystemTray.IconView")).ToArray();
        check(Rules(settings, unknownTree).All(rule => rule.Selector != "@1"), "Unknown quick-settings icons keep their container visible");
        check(new[] { "@2", "@4", "@6", "@11", "@40" }.All(selector => rules.Any(rule => rule.Selector == selector && rule.Properties["Visibility"] == "Collapsed")) &&
              rules.All(rule => rule.Selector is not "@13" and not "@50"), "System icons hide without hiding the clock or an application's similarly shaped tray icon");
        check(rules.Single(rule => rule.Selector == "@21").Properties["Width"] == "100", "Desktop width is bounded independently of untrusted stored settings");
        settings.Set("hide-show-desktop", true);
        check(Rules(settings, tree).Single(rule => rule.Selector == "@21").Properties.Count == 1, "Desktop hiding takes precedence over its width override");
        tree[9] = tree[9] with { Text = "\uF2A5" };
        check(Rules(settings, tree).All(rule => rule.Selector != "@11"), "New notifications reveal a bell hidden by the empty-notifications mode");
        settings.Set("hide-bell", "always");
        check(Rules(settings, tree).Any(rule => rule.Selector == "@11"), "Always-hide bell mode also hides a full bell");
        settings.Set("hide-microphone", true);
        check(Rules(settings, tree).All(rule => rule.Selector != "@30"), "A shared microphone/location indicator remains when location is still requested");
        settings.Set("hide-location", true);
        check(Rules(settings, tree).Any(rule => rule.Selector == "@30"), "A combined privacy indicator hides only when both settings request hiding");
        settings.Set("dock-animation", true);
        settings.Set("dock-scale", 999);
        settings.Set("dock-duration", 1);
        var catalog = ModuleAssembly.GetType("WinForge.Modules.Taskbar.TaskbarStyleCatalog")!.GetMethod("Build", BindingFlags.Static | BindingFlags.NonPublic)!;
        var styles = (IReadOnlyList<ShellStyleRule>)catalog.Invoke(null, [settings, DateTime.Now, tree])!;
        check(styles.Single(rule => rule.Properties.ContainsKey("DockAnimation")).Properties["DockAnimation"] == "160,50", "Dock animation scale and duration are clamped before crossing the native bridge");
        settings.Set("taskbar-height", 32);
        styles = (IReadOnlyList<ShellStyleRule>)catalog.Invoke(null, [settings, DateTime.Now, tree])!;
        check(styles.Single(rule => rule.Selector == "Taskbar.TaskbarFrame").Properties["Height"] == "32" &&
            styles.Single(rule => rule.Selector == "Taskbar.TaskListButton" && rule.Properties.ContainsKey("MinHeight")).Properties["MinHeight"] == "0" &&
            styles.Single(rule => rule.Selector == "Image#Icon").Properties["Height"] == "24",
            "Compact taskbar height shrinks the frame and button minimums with fitting default icons");
        check(new[] { "SystemTray.IconView", "SystemTray.TextIconContent", "SystemTray.BatteryIconContent", "SystemTray.DateTimeIconContent" }
            .All(selector => styles.Any(rule => rule.Selector == selector && rule.Properties.GetValueOrDefault("MinHeight") == "0" &&
                rule.Properties.GetValueOrDefault("Height") == "32" && rule.Properties.GetValueOrDefault("VerticalContentAlignment") == "Center")),
            "Compact taskbars resize and center tray glyphs and clock content instead of retaining native 48-DIP areas");
        check(styles.Any(rule => rule.Selector == "Taskbar.TaskListButton Image#Icon" && rule.Properties.GetValueOrDefault("Margin") == "0" &&
                rule.Properties.GetValueOrDefault("VerticalAlignment") == "Center"),
            "Custom taskbar height removes the icon template's asymmetric vertical margin");
        settings.Set("taskbar-height", 0);
        styles = (IReadOnlyList<ShellStyleRule>)catalog.Invoke(null, [settings, DateTime.Now, tree])!;
        check(styles.All(rule => !rule.Properties.ContainsKey("VerticalContentAlignment") && !rule.Properties.ContainsKey("VerticalAlignment")),
            "Default taskbar height releases the alignment overrides for native restoration");
        settings.Set("button-width", 28);
        styles = (IReadOnlyList<ShellStyleRule>)catalog.Invoke(null, [settings, DateTime.Now, tree])!;
        check(styles.Any(rule => rule.Selector == "Taskbar.TaskListButton Grid#IconPanel" && rule.Properties.GetValueOrDefault("Width") == "28" &&
                rule.Properties.GetValueOrDefault("MinWidth") == "0") &&
            styles.Any(rule => rule.Selector == "Taskbar.TaskListButton Image#Icon" && rule.Properties.GetValueOrDefault("HorizontalAlignment") == "Center"),
            "Narrow buttons resize their inner icon panel and center the icon instead of clipping a native-width panel");
        settings.Set("button-width", 0);
        styles = (IReadOnlyList<ShellStyleRule>)catalog.Invoke(null, [settings, DateTime.Now, tree])!;
        check(styles.All(rule => !rule.Properties.ContainsKey("HorizontalContentAlignment") && !rule.Properties.ContainsKey("HorizontalAlignment")),
            "Default button width releases horizontal alignment overrides");
    }

    internal static void RunClockLive(Action<bool, string> check)
    {
        Native.GetWindowThreadProcessId(Native.FindWindow("Shell_TrayWnd", null), out var processId);
        using var session = ShellDiagnosticsSession.ConnectAsync(processId, Path.Combine(AppContext.BaseDirectory, "native")).GetAwaiter().GetResult();
        WaitUntil(() => session.ReadVisualTree().Any(node => node.Name == "TimeInnerTextBlock"), "Clock enumeration");
        var settings = new Context().Settings;
        var catalog = ModuleAssembly.GetType("WinForge.Modules.Taskbar.TaskbarStyleCatalog")!.GetMethod("Build", BindingFlags.Static | BindingFlags.NonPublic)!;
        var now = new DateTime(2026, 11, 3, 14, 5, 9);
        foreach (var (time, date, display) in new[] {
            ("HH:mm", "dd.MM.yy", "Tarih ve saat"),
            ("HH:mm:ss", "dddd, d MMMM yyyy", "Tarih ve saat"),
            ("HH:mm", "dd.MM.yy", "Tarih ve saat"),
            ("HH:mm", "dd.MM.yy", "Yalnızca saat"),
            ("HH:mm", "dd.MM.yy", "Yalnızca tarih") })
        {
            settings.Set("time-format", time);
            settings.Set("date-format", date);
            settings.Set("clock-display", display);
            session.Apply(true, (IReadOnlyList<ShellStyleRule>)catalog.Invoke(null, [settings, now, null])!);
            try { WaitUntil(() =>
            {
                var tree = session.ReadVisualTree();
                var texts = tree.Where(node => node.Name is "TimeInnerTextBlock" or "DateInnerTextBlock" && node.Visibility == "Visible").ToArray();
                var clocks = tree.Where(node => node.Type == "SystemTray.DateTimeIconContent").ToArray();
                return clocks.Length > 0 && texts.Length > 0 &&
                    texts.All(node => node.Text == now.ToString(node.Name == "TimeInnerTextBlock" ? time : date, CultureInfo.CurrentCulture)) &&
                    clocks.All(clock => clock.Width >= texts.Max(node => node.Width) && clock.Width <= texts.Max(node => node.Width) + 20);
            }, "Automatic live clock width: " + display + " / " + date); }
            catch
            {
                Console.WriteLine(JsonSerializer.Serialize(new { session.Status, Tree = session.ReadVisualTree().Where(node => node.Type == "SystemTray.DateTimeIconContent" || node.Name.Contains("InnerTextBlock") || node.Name == "DateTimeStackPanel") }));
                throw;
            }
            check(session.Status.Errors == 0, "Live clock fits the visible formatted text: " + display + " / " + date);
        }
    }

    internal static void RunBackgroundLive(Action<bool, string> check)
    {
        var taskbars = new List<IntPtr>();
        Native.EnumWindows((window, _) =>
        {
            if (Native.ClassNameOf(window) is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
                taskbars.Add(window);
            return true;
        }, IntPtr.Zero);
        check(taskbars.Count > 0, "Windows exposes at least one live taskbar");

        var module = (ITweakModule)Activator.CreateInstance(ModuleAssembly.GetType("WinForge.Modules.Taskbar.TaskbarModule")!)!;
        var context = new Context();
        context.Settings.Set("behavior-enabled", false);
        context.Settings.Set("tray-enabled", false);
        context.Settings.Set("custom-background", true);
        context.Settings.Set("background-color", "#336699");
        module.Initialize(context);
        try
        {
            module.Activate();
            var design = module.GetType().GetField("_design", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(module)!;
            var session = (ShellDiagnosticsSession)design.GetType().GetField("_session", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(design)!;
            foreach (var (opacity, fill) in new[] { (100, "#FF336699"), (50, "#80336699"), (0, "#00336699") })
            {
                context.Settings.Set("background-opacity", opacity);
                module.Apply();
                try { WaitUntil(() => HasBackgroundOnEveryTaskbar(session.ReadVisualTree(), fill), "Live background brush " + fill); }
                catch
                {
                    Console.WriteLine(JsonSerializer.Serialize(new { session.Status, Backgrounds = session.ReadVisualTree().Where(node => node.Name.Contains("Background")) }));
                    throw;
                }
                check(session.Status.Errors == 0, $"All {taskbars.Count} live taskbars apply custom color at {opacity} percent background opacity");
            }
            context.Settings.Set("custom-background", false);
            context.Settings.Set("theme", "Gece");
            module.Apply();
            WaitUntil(() => HasBackgroundOnEveryTaskbar(session.ReadVisualTree(), "#F0171B24"), "Theme restoration after custom background");
            check(session.Status.Errors == 0, "Disabling the live custom background restores the selected theme on every taskbar");
        }
        finally { module.Deactivate(); }

        bool HasBackgroundOnEveryTaskbar(IReadOnlyList<ShellVisualNode> tree, string fill) =>
            taskbars.Count > 0 && taskbars.All(window => Native.GetWindowRect(window, out var bounds) &&
                tree.Any(node => node.Name == "BackgroundFill" && node.Fill == fill &&
                    node.ScreenWidth > 0 && node.ScreenHeight > 0 &&
                    node.ScreenLeft < bounds.Right && node.ScreenLeft + node.ScreenWidth > bounds.Left &&
                    node.ScreenTop < bounds.Bottom && node.ScreenTop + node.ScreenHeight > bounds.Top));
    }

    internal static void RunWidthLive(Action<bool, string> check)
    {
        var taskbar = Native.FindWindow("Shell_TrayWnd", null);
        Native.GetWindowThreadProcessId(taskbar, out var processId);
        using var session = ShellDiagnosticsSession.ConnectAsync(processId, Path.Combine(AppContext.BaseDirectory, "native")).GetAwaiter().GetResult();
        WaitUntil(() => session.ReadVisualTree().Any(node => node.Type == "Taskbar.TaskbarFrame"), "Taskbar width enumeration");
        var settings = new Context().Settings;
        settings.Set("app-icon-size", 20);
        var catalog = ModuleAssembly.GetType("WinForge.Modules.Taskbar.TaskbarStyleCatalog")!.GetMethod("Build", BindingFlags.Static | BindingFlags.NonPublic)!;
        foreach (var height in new[] { 0, 32 })
        foreach (var width in new[] { 28, 32, 44, 60, 100, 28 })
        {
            settings.Set("taskbar-height", height);
            settings.Set("button-width", width);
            session.Apply(true, (IReadOnlyList<ShellStyleRule>)catalog.Invoke(null, [settings, DateTime.Now, null])!);
            try { WaitUntil(() =>
            {
                var tree = session.ReadVisualTree();
                var frame = tree.FirstOrDefault(node => node.Type == "Taskbar.TaskbarFrame");
                if (frame is null) return false;
                var buttons = tree.Where(node => node.Type == "Taskbar.TaskListButton" && node.Visibility == "Visible" &&
                    node.ScreenWidth > 0 && node.ScreenLeft >= frame.ScreenLeft && node.ScreenLeft < frame.ScreenLeft + frame.ScreenWidth).ToArray();
                return buttons.Length > 0 && buttons.All(button =>
                {
                    var panels = tree.Where(node => node.Parent == button.Handle && node.Name == "IconPanel").Select(node => node.Handle).ToHashSet();
                    var icon = tree.FirstOrDefault(node => panels.Contains(node.Parent) && node.Name == "Icon" && node.Type.EndsWith(".Image") && node.Visibility == "Visible");
                    var background = tree.FirstOrDefault(node => panels.Contains(node.Parent) && node.Name == "BackgroundElement" && node.Visibility == "Visible");
                    return Math.Abs(button.Width - width) < 0.1 && icon is not null && Math.Abs(icon.Width - 20) < 0.1 &&
                        Math.Abs(icon.ScreenLeft + icon.ScreenWidth / 2 - button.ScreenLeft - button.ScreenWidth / 2) <= 1 &&
                        background is not null && background.ScreenWidth <= button.ScreenWidth &&
                        Math.Abs(background.ScreenLeft + background.ScreenWidth / 2 - button.ScreenLeft - button.ScreenWidth / 2) <= 1;
                });
            }, $"Centered application icon geometry at width {width}, height {height}"); }
            catch
            {
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { session.Status, Tree = session.ReadVisualTree() }));
                throw;
            }
            check(session.Status.Errors == 0, $"Button width {width} keeps icons centered at taskbar height {height}");
        }
    }

    internal static void RunHeightLive(Action<bool, string> check)
    {
        var taskbar = Native.FindWindow("Shell_TrayWnd", null);
        Native.GetWindowThreadProcessId(taskbar, out var processId);
        using var session = ShellDiagnosticsSession.ConnectAsync(processId, Path.Combine(AppContext.BaseDirectory, "native")).GetAwaiter().GetResult();
        WaitUntil(() => session.ReadVisualTree().Any(node => node.Type == "Taskbar.TaskbarFrame"), "Taskbar height enumeration");
        var settings = new Context().Settings;
        settings.Set("app-icon-size", 20);
        var catalog = ModuleAssembly.GetType("WinForge.Modules.Taskbar.TaskbarStyleCatalog")!.GetMethod("Build", BindingFlags.Static | BindingFlags.NonPublic)!;
        foreach (var height in new[] { 24, 32, 35, 48, 64, 32 })
        {
            settings.Set("taskbar-height", height);
            var styles = (IReadOnlyList<ShellStyleRule>)catalog.Invoke(null, [settings, DateTime.Now, null])!;
            session.Apply(true, styles);
            WaitUntil(() =>
            {
                var tree = session.ReadVisualTree();
                var frame = tree.FirstOrDefault(node => node.Type == "Taskbar.TaskbarFrame");
                if (frame is null) return false;
                var icons = tree.Where(node => node.Name == "Icon" && node.Type.EndsWith(".Image") && node.Visibility == "Visible" &&
                    node.ScreenWidth > 0 && node.ScreenLeft >= frame.ScreenLeft && node.HostHeight == frame.HostHeight).ToArray();
                return Math.Abs(frame.Height - height) < 0.1 && icons.Length > 0 && icons.All(icon => Math.Abs(icon.Height - 20) < 0.1 &&
                    Math.Abs(icon.ScreenTop + icon.ScreenHeight / 2 - frame.ScreenTop - frame.ScreenHeight / 2) <= 1);
            }, "Centered application icon geometry at height " + height);
            check(session.Status.Errors == 0,
                $"Application icons remain centered within one physical pixel at taskbar height {height}");
        }
    }

    internal static void RunLive(Action<bool, string> check)
    {
        var type = ModuleAssembly.GetType("WinForge.Modules.Taskbar.TaskbarModule")!;
        var module = (ITweakModule)Activator.CreateInstance(type)!;
        var context = new Context();
        context.Settings.Set("behavior-enabled", false);
        context.Settings.Set("tray-enabled", false);
        context.Settings.Set("hide-start", true);
        module.Initialize(context);
        try
        {
            module.Activate();
            var design = type.GetField("_design", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(module)!;
            var session = (ShellDiagnosticsSession)design.GetType().GetField("_session", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(design)!;
            WaitUntil(() => session.ReadVisualTree().Any(node => node.AutomationId == "StartButton" && node.Visibility == "Collapsed"), "Start visibility");
            check(true, "The taskbar engine hides the live Start button");
            foreach (var setting in new[] { "hide-volume", "hide-network", "hide-battery", "hide-language" })
            {
                var original = ReadTree(session);
                context.Settings.Set(setting, true);
                var targets = Rules(context.Settings, original).Where(rule => rule.Properties.ContainsKey("Visibility")).Select(rule => ulong.Parse(rule.Selector.AsSpan(1), CultureInfo.InvariantCulture)).ToHashSet();
                module.Apply();
                if (targets.Count > 0)
                {
                    WaitUntil(() => targets.All(handle => session.ReadVisualTree().Any(node => node.Handle == handle && node.Visibility == "Collapsed")), setting);
                    check(true, $"Live taskbar applies {setting} to the identified system icon");
                }
                else Console.WriteLine($"SKIP: {setting} is not present on this machine.");
                context.Settings.Set(setting, false);
                module.Apply();
                WaitUntil(() => targets.All(handle => session.ReadVisualTree().Any(node => node.Handle == handle && node.Visibility == original.Single(before => before.Handle == handle).Visibility)), setting + " restoration");
            }
            context.Settings.Set("show-desktop-width", 24);
            var desktopRules = Rules(context.Settings, ReadTree(session));
            var desktopHandles = desktopRules.Where(rule => rule.Properties.ContainsKey("Width")).Select(rule => ulong.Parse(rule.Selector.AsSpan(1), CultureInfo.InvariantCulture)).ToArray();
            module.Apply();
            if (desktopHandles.Length > 0)
            {
                WaitUntil(() => desktopHandles.All(handle => session.ReadVisualTree().Any(node => node.Handle == handle && Math.Abs(node.Width - 24) < 0.1)), "Desktop width");
                check(true, "The live Show desktop button accepts a width of 24 logical pixels");
            }
            context.Settings.Set("hide-show-desktop", true);
            module.Apply();
            WaitUntil(() => desktopHandles.All(handle => session.ReadVisualTree().Any(node => node.Handle == handle && node.Visibility == "Collapsed")), "Desktop hide");
            check(desktopHandles.Length > 0, "The live Show desktop button can be hidden");
            context.Settings.Set("dock-animation", true);
            module.Apply();
            WaitUntil(() => session.ReadVisualTree().Any(node => node.Type == "Taskbar.TaskListButton" && node.DockAnimation), "Dock attachment");
            check(true, "Live taskbar buttons attach the native dock animation controller");
            if (!Native.GetCursorPos(out var cursor)) throw new InvalidOperationException("Cursor position unavailable.");
            try
            {
                var taskbar = Native.FindWindow("Shell_TrayWnd", null);
                var screen = DesktopDisplays.ForWindow(taskbar).Bounds;
                Native.SetCursorPos((screen.Left + screen.Right) / 2, screen.Bottom - 1);
                WaitUntil(() => Native.GetWindowRect(taskbar, out var bounds) && ShellTaskbar.IsTaskbarRevealed(bounds, screen), "Reveal auto-hidden taskbar");
                ShellVisualNode? button = null;
                WaitUntil(() =>
                {
                    button = session.ReadVisualTree().FirstOrDefault(node => node.Type == "Taskbar.TaskListButton" && node.DockAnimation &&
                        node.ScreenWidth > 0 && node.ScreenTop >= screen.Top && node.ScreenTop + node.ScreenHeight <= screen.Bottom + 1);
                    return button is not null;
                }, "Revealed taskbar button geometry");
                if (button is null) throw new InvalidOperationException("No revealed application button was found.");
                Native.SetCursorPos((int)(button.ScreenLeft + button.ScreenWidth / 2), (int)(button.ScreenTop + button.ScreenHeight / 2));
                WaitUntil(() => session.ReadVisualTree().Any(node => node.Handle == button.Handle && node.DockScale > 1.1), "Dock hover magnification");
                check(true, "Moving over a real taskbar button magnifies its icon");
                Native.SetCursorPos((int)button.ScreenLeft, (int)button.ScreenTop - 50);
                WaitUntil(() => session.ReadVisualTree().Any(node => node.Handle == button.Handle && Math.Abs(node.DockScale - 1) < 0.01), "Dock pointer exit");
                check(true, "Leaving the taskbar button restores the icon scale");
            }
            finally { Native.SetCursorPos(cursor.X, cursor.Y); }
            context.Settings.Set("dock-animation", false);
            module.Apply();
            WaitUntil(() => session.ReadVisualTree().All(node => !node.DockAnimation), "Dock cleanup");
            check(session.Status.Errors == 0, "Disabling dock animation releases all live controllers without native errors");
        }
        finally { module.Deactivate(); }
    }

    private static IReadOnlyList<ShellVisualNode> ReadTree(ShellDiagnosticsSession session)
    {
        IReadOnlyList<ShellVisualNode> tree = [];
        WaitUntil(() => { tree = session.ReadVisualTree(); return tree.Count > 0; }, "Consistent native visual snapshot");
        return tree;
    }

    private static void WaitUntil(Func<bool> predicate, string operation)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(8))
        {
            if (predicate()) return;
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
            Thread.Sleep(40);
        }
        throw new TimeoutException(operation);
    }

    private sealed class Context : IModuleContext
    {
        public IModuleSettings Settings { get; } = new ModuleSettings(new Dictionary<string, string>(), () => { });
        public ILogger Log { get; } = new FileLogger(Path.Combine(Path.GetTempPath(), "WinForge-taskbar-tests.log"));
        public IHotkeyService Hotkeys { get; } = new FakeHotkeys();
        public void Notify(string message) { }
    }
}
