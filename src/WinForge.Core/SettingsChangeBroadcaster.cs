using System.Runtime.InteropServices;

namespace WinForge.Core;

/// <summary>Sends shell notifications without waiting for other applications on the UI thread.</summary>
public static class SettingsChangeBroadcaster
{
    private const uint RecipientTimeoutMilliseconds = 1000;
    private static readonly object Gate = new();
    private static readonly HashSet<(uint Action, string? Area)> PendingChanges = [];
    private static Task _worker = Task.CompletedTask;

    public static void Broadcast(params string[] areas) => _ = BroadcastAsync(areas);

    public static void BroadcastSystemParameter(uint action)
    {
        lock (Gate)
        {
            PendingChanges.Add((action, null));
            StartWorker();
        }
    }

    public static Task BroadcastAsync(params string[] areas)
    {
        lock (Gate)
        {
            foreach (var area in areas) PendingChanges.Add((0, area));
            StartWorker();
            return _worker;
        }
    }

    private static void StartWorker()
    {
        if (_worker.IsCompleted) _worker = Task.Run(SendPending);
    }

    private static void SendPending()
    {
        while (true)
        {
            (uint Action, string? Area)[] changes;
            lock (Gate)
            {
                if (PendingChanges.Count == 0)
                {
                    _worker = Task.CompletedTask;
                    return;
                }
                changes = PendingChanges.ToArray();
                PendingChanges.Clear();
            }

            foreach (var (action, area) in changes)
                SendMessageTimeout(Native.HWND_BROADCAST, Native.WM_SETTINGCHANGE, (nint)action, area,
                    Native.SMTO_ABORTIFHUNG, RecipientTimeoutMilliseconds, out _);
        }
    }

    // Keep the marshalled string alive until the synchronous send finishes on the worker.
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr window, int message, IntPtr wParam,
        string? area, uint flags, uint timeout, out IntPtr result);
}
