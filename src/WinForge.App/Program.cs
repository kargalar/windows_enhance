using System;
using WinForge.Core;

namespace WinForge.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is [WindowsThemeSchedule.Command]) return WindowsThemeSchedule.Run();

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
