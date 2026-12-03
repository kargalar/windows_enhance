using Microsoft.Win32;
using System.Net.NetworkInformation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WinForge.Core;
using WinForge.History;

namespace WinForge.Modules.Capture;

public sealed partial class RecallModule : CaptureModuleBase, ISettingChangePreparation, IModulePanel, IAsyncTweakModule
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly object recordingGate = new();
    private HistoryStore? store;
    private UsageTracker? usage;
    private NetworkUsageTracker? networkUsage;
    private long lastNetworkRead;
    private UsageTracker? idleUsage;
    private ContextUsageTracker? contextUsage;
    private WindowEventObserver? foregroundObserver;
    private IDisposable? pauseHotkey;
    private CancellationTokenSource? lifetime;
    private Task? ocr;
    private volatile bool locked, suspended, paused;
    private bool busy;
    private string previous = "";
    private long lastCapture;
    private long lastContextRead;
    private long lastUsageFlush;
    private nint contextWindow, contextReadWindow;
    private ActivityContext? currentContext;
    private Task<ActivityContext?>? contextRead;
    public override string Id => "screen-history";
    public override string Name => "PC Geçmişi";
    public override string Description => "Uygulama, web sitesi ve klasör süreleri, internet kullanımı, ekran geçmişi ve OCR araması.";
    protected override string Kind => "recall";
    protected override IEnumerable<SettingDescriptor> ModuleSettings =>
    [
        new() { Key = PortableHistoryMigration.DirectorySettingKey, Label = "Görseller ve geçmiş klasörü", Kind = SettingKind.Text, Default = "",
            Description = "Görseller seçilen klasörün media alt klasörüne kaydedilir. Boş: varsayılan konum. Eski kayıtlar önceki klasörde korunur." },
        new() { Key = "choose-storage", Label = "Görseller ve geçmiş için klasör seç", Kind = SettingKind.Action, Execute = () =>
        {
            var picker = new OpenFolderDialog { Title = "PC geçmişi klasörünü seç", InitialDirectory = Store.DirectoryPath };
            if (picker.ShowDialog() != true) return;
            try
            {
                var key = PortableHistoryMigration.DirectorySettingKey;
                PrepareSettingChange(key, Context.Settings.GetString(key), picker.FolderName);
                Context.Settings.Set(key, picker.FolderName);
                Apply();
            }
            catch (Exception error) { Report(error); }
        } },
        new() { Key = "capture-screens", Label = "Ekran görüntülerini kaydet", Default = true, Description = "Tam ekran uygulama öndeyken otomatik ekran kaydı ve OCR kuyruğu duraklar. Kullanım takibi devam eder." },
        new() { Key = "track-network", Label = "İnternet kullanım miktarını kaydet", Default = true, Description = "Bilgisayar genelinde günlük indirme/yükleme miktarını ölçer. Yerel ağ ve VPN trafiği dahil olabilir; uygulama veya site başına veri miktarı ölçülmez. Boştayken devam eder; duraklatma, kilit ve uykuda durur." },
        new() { Key = "interval", Label = "Kayıt aralığı (saniye)", Kind = SettingKind.Number, Min = 1, Max = 3600, Default = 60 },
        new() { Key = "idle-seconds", Label = "Boşta kalınca dur (saniye)", Kind = SettingKind.Number, Min = 10, Max = 3600, Default = 60 },
        new() { Key = "image-format", Label = "Görsel biçimi", Kind = SettingKind.Choice, Default = "webp", Options = ["webp", "png"] },
        new() { Key = "image-quality", Label = "WebP kalitesi", Kind = SettingKind.Number, Min = 50, Max = 100, Default = 80 },
        new() { Key = "monitor", Label = "Monitör", Kind = SettingKind.Choice, Default = "cursor", Options = new[] { "cursor" }.Concat(DesktopDisplays.Enumerate().Select(d => d.DeviceName)).ToArray(), OptionLabels = new Dictionary<string,string> { ["cursor"] = "İmlecin bulunduğu ekran" } },
        new() { Key = "exclude", Label = "Dışlanan uygulama/pencere kalıpları", Kind = SettingKind.Text, Default = "", Description = "Noktalı virgülle ayırın; * ve ? desteklenir. Örnek: *KeePass*;*özel pencere*" },
        new() { Key = "track-context", Label = "Web sitesi ve klasör konumlarını kaydet", Default = true, Description = "Yalnız ön plandaki tarayıcının adres çubuğu veya Dosya Gezgini yolu okunur; arama sorgusu ve URL sorgu parametreleri saklanmaz." },
        new() { Key = "retention-days", Label = "Saklama süresi (gün; 0 = silme yok)", Kind = SettingKind.Number, Min = 0, Max = 3650, Default = 0 },
        new() { Key = "limit-gb", Label = "Depolama sınırı (GB; 0 = sınırsız)", Kind = SettingKind.Number, Min = 0, Max = 2000, Default = 0 },
        new() { Key = "pause-hotkey", Label = "Duraklatma kısayolu (isteğe bağlı)", Kind = SettingKind.Text, Default = "",
            Description = "Dolu olduğunda bu kısayol PC geçmişi kaydını duraklatır veya sürdürür. Boş bırakarak devre dışı bırakın." },
        new() { Key = "pause", Label = "Kaydı duraklat / sürdür", Kind = SettingKind.Action, Execute = TogglePause }
    ];
    public void PrepareSettingChange(string key, object previous, object next)
    {
        if (key != PortableHistoryMigration.DirectorySettingKey) return;
        var destination = next?.ToString()?.Trim() ?? "";
        if (destination.Length == 0)
            destination = PortableHistoryMigration.DirectoryFor(AppData.DirectoryPath, Context.Settings.GetString(PortableHistoryMigration.StorageIdKey, ""));
        lock (recordingGate) CaptureStorageMigration.History(Store, destination);
    }
    public override void Activate()
    {
        if (IsActive) return;
        StartRecording(Store);
    }
    public async Task ActivateAsync()
    {
        if (IsActive) return;
        var directory = HistoryDirectory;
        var history = await Task.Run(() => new HistoryStore(directory));
        StartRecording(history);
    }
    private void StartRecording(HistoryStore history)
    {
        store = history; lifetime = new(); usage = new(history.AddUsage); idleUsage = new(history.AddUsage);
        networkUsage = new(history.AddNetworkUsage); lastNetworkRead = 0;
        contextUsage = new(history.AddContextUsage); previous = ""; lastCapture = lastUsageFlush = 0;
        contextWindow = contextReadWindow = 0; lastContextRead = 0; currentContext = null; contextRead = null;
        paused = Context.Settings.GetBool("paused");
        IsActive = true;
        RegisterPauseHotkey();
        SystemEvents.SessionSwitch += SessionChanged; SystemEvents.PowerModeChanged += PowerChanged;
        timer.Tick += Tick; timer.Start();
        var dispatcher = Dispatcher.CurrentDispatcher;
        foregroundObserver = new(WindowEventObserver.Foreground, WindowEventObserver.Foreground, changed =>
        {
            if (!IsActive || changed.Window == IntPtr.Zero ||
                Native.IsShellSwitcherClass(Native.ClassNameOf(changed.Window))) return;
            var info = CaptureServices.Foreground();
            if (info.Window == IntPtr.Zero) return;
            usage?.Observe(ActiveApplication(info), DateTimeOffset.UtcNow, Environment.TickCount64);
            dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (IsActive) Tick(this, EventArgs.Empty);
            }));
        }, error => Context.Log.Error("Etkin pencere takibi", error));
        var token = lifetime.Token; ocr = Task.Run(() => OcrLoopAsync(history, token));
    }
    public override void Deactivate()
    {
        ObserveNetwork(force: true); networkUsage?.Reset(); networkUsage = null;
        IsActive = false;
        pauseHotkey?.Dispose(); pauseHotkey = null;
        timer.Stop(); timer.Tick -= Tick; SystemEvents.SessionSwitch -= SessionChanged; SystemEvents.PowerModeChanged -= PowerChanged;
        foregroundObserver?.Dispose(); foregroundObserver = null;
        var now = DateTimeOffset.UtcNow; var tick = Environment.TickCount64;
        usage?.Observe(null, now, tick); idleUsage?.Observe(null, now, tick); lifetime?.Cancel();
        contextUsage?.Observe(null, null, null, now, tick);
        var stoppedOcr = ocr; var stoppedLifetime = lifetime;
        ocr = null; lifetime = null; store = null; usage = null; idleUsage = null; contextUsage = null; contextRead = null; base.Deactivate();
        _ = FinishOcrAsync(stoppedOcr, stoppedLifetime);
    }
    public override void Apply()
    {
        if (IsActive && store is not null && !string.Equals(store.DirectoryPath, HistoryDirectory, StringComparison.OrdinalIgnoreCase))
        {
            Deactivate(); Activate(); return;
        }
        if (IsActive)
        {
            RegisterPauseHotkey();
            if (!Context.Settings.GetBool("track-network", true)) networkUsage?.Reset();
        }
    }
    public async Task ApplyAsync()
    {
        if (IsActive && store is not null && !string.Equals(store.DirectoryPath, HistoryDirectory, StringComparison.OrdinalIgnoreCase))
        {
            await DeactivateAsync();
            await ActivateAsync();
        }
        else Apply();
    }
    public Task DeactivateAsync()
    {
        Deactivate();
        return Task.CompletedTask;
    }
    private void RegisterPauseHotkey()
    {
        pauseHotkey?.Dispose(); pauseHotkey = null;
        var configured = Context.Settings.GetString("pause-hotkey").Trim();
        if (configured.Length == 0) return;
        try
        {
            var (modifiers, key) = ModuleShortcut.Parse(configured);
            pauseHotkey = Context.Hotkeys.Register(modifiers, key, TogglePause);
        }
        catch (Exception error) { Report(new InvalidOperationException("PC geçmişi duraklatma kısayolu kaydedilemedi.", error)); }
    }
    private async Task FinishOcrAsync(Task? stoppedOcr, CancellationTokenSource? stoppedLifetime)
    {
        try { if (stoppedOcr is not null) await stoppedOcr.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception error) { Context.Log.Error("OCR kuyruğu durdurulurken hata", error); }
        finally { stoppedLifetime?.Dispose(); }
    }
    private void TogglePause()
    {
        ObserveNetwork(force: true); networkUsage?.Reset();
        paused = !paused; Context.Settings.Set("paused", paused);
        if (paused)
        {
            var now = DateTimeOffset.UtcNow; var tick = Environment.TickCount64;
            usage?.Observe(null, now, tick); idleUsage?.Observe(null, now, tick); contextUsage?.Observe(null, null, null, now, tick);
        }
        Context.Notify(paused ? "PC geçmişi duraklatıldı." : "PC geçmişi sürdürülüyor.");
    }
    private string? ActiveApplication(ForegroundInfo foreground) =>
        paused || locked || suspended || !CaptureServices.IsDefaultInputDesktop ||
        CaptureServices.IdleSeconds >= Context.Settings.GetInt("idle-seconds", 60) ||
        CaptureServices.Excluded(foreground, Context.Settings.GetString("exclude")) || foreground.Process == Environment.ProcessId ? null : foreground.App;
    private void SessionChanged(object sender, SessionSwitchEventArgs e)
    {
        _ = timer.Dispatcher.InvokeAsync(() =>
        {
            if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionLogoff or SessionSwitchReason.RemoteDisconnect or SessionSwitchReason.ConsoleDisconnect) locked = true;
            else if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.SessionLogon or SessionSwitchReason.RemoteConnect or SessionSwitchReason.ConsoleConnect) locked = false;
            if (locked)
            {
                networkUsage?.Reset();
                var now = DateTimeOffset.UtcNow; var tick = Environment.TickCount64;
                usage?.Observe(null, now, tick); idleUsage?.Observe(null, now, tick); contextUsage?.Observe(null, null, null, now, tick);
            }
        });
    }
    private void PowerChanged(object sender, PowerModeChangedEventArgs e)
    {
        _ = timer.Dispatcher.InvokeAsync(() =>
        {
            if (e.Mode == PowerModes.Suspend) suspended = true;
            else if (e.Mode == PowerModes.Resume) suspended = false;
            if (suspended)
            {
                networkUsage?.Reset();
                var now = DateTimeOffset.UtcNow; var tick = Environment.TickCount64;
                usage?.Observe(null, now, tick); idleUsage?.Observe(null, now, tick); contextUsage?.Observe(null, null, null, now, tick);
            }
        });
    }
    private async void Tick(object? sender, EventArgs e)
    {
        ObserveNetwork();
        if (busy || store is null || lifetime is null) return;
        var currentStore = store; var token = lifetime.Token; var now = DateTimeOffset.UtcNow; var tick = Environment.TickCount64;
        try
        {
            var foreground = CaptureServices.Foreground();
            var activeApp = ActiveApplication(foreground);
            usage?.Observe(activeApp, now, tick);
            var idleThreshold = Math.Clamp(Context.Settings.GetInt("idle-seconds", 60), 10, 3600);
            var eligibleForIdle = !paused && !locked && !suspended && CaptureServices.IsDefaultInputDesktop &&
                foreground.Process != Environment.ProcessId && !CaptureServices.Excluded(foreground, Context.Settings.GetString("exclude"));
            var idleSeconds = CaptureServices.IdleSeconds;
            if (eligibleForIdle && idleSeconds >= idleThreshold)
            {
                var idleStartOffset = Math.Max(0, idleSeconds - idleThreshold);
                idleUsage?.Observe("System Idle", now.AddSeconds(-idleStartOffset), tick - (long)(idleStartOffset * 1000));
            }
            else idleUsage?.Observe(null, now, tick);
            if (activeApp is null)
            {
                contextUsage?.Observe(null, null, null, now, tick); currentContext = null; contextWindow = contextReadWindow = 0;
                return;
            }
            UpdateContext(foreground, activeApp, now, tick);
            if (tick - lastUsageFlush >= 10_000)
            {
                // Transitions still flush immediately; periodic writes keep ongoing sessions current.
                lastUsageFlush = tick;
                usage?.Flush(now, tick);
                contextUsage?.Flush(now, tick);
            }
            if (!Context.Settings.GetBool("capture-screens", true)) return;
            var identity = foreground.Window + "|" + foreground.Title;
            var elapsed = tick - lastCapture;
            var interval = Math.Clamp(Context.Settings.GetInt("interval", 60), 1, 3600) * 1000L;
            if (elapsed < Math.Min(2000, interval) || (identity == previous && elapsed < interval) ||
                FullscreenActivity.IsFullscreen(foreground.Window)) return;
            busy = true;
            var monitor = Context.Settings.GetString("monitor", "cursor");
            var webp = Context.Settings.GetString("image-format", "webp") == "webp";
            var quality = Context.Settings.GetInt("image-quality", 80);
            var retentionDays = Context.Settings.GetInt("retention-days");
            var limitGb = Context.Settings.GetInt("limit-gb");
            var result = await Task.Run(() =>
            {
                if (!CaptureServices.HasSpace(currentStore.DirectoryPath)) return CaptureResult.LowDiskSpace;
                token.ThrowIfCancellationRequested();
                if (paused || locked || suspended || !CaptureServices.IsDefaultInputDesktop ||
                    Native.GetForegroundWindow() != foreground.Window || FullscreenActivity.IsFullscreen(foreground.Window))
                    return CaptureResult.Skipped;
                var area = CaptureServices.Monitor(monitor);
                Native.GetCursorPos(out var cursor);
                var cursorMetadata = cursor.X >= area.X && cursor.X < area.X + area.Width && cursor.Y >= area.Y && cursor.Y < area.Y + area.Height
                    ? System.Text.Json.JsonSerializer.Serialize(new { cursorX = cursor.X - area.X, cursorY = cursor.Y - area.Y }) : "";
                BitmapSource image;
                using (PerformanceTrace.Measure("history.capture.desktop"))
                    image = CaptureServices.Capture(area);
                lock (recordingGate)
                {
                    token.ThrowIfCancellationRequested();
                    if (paused || locked || suspended || FullscreenActivity.IsForegroundFullscreen()) return CaptureResult.Skipped;
                    string media;
                    using (PerformanceTrace.Measure("history.capture.encode"))
                        media = CaptureServices.Save(currentStore, image, webp, quality);
                    var icon = "";
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        icon = CaptureServices.SaveProcessIcon(currentStore, foreground.Process);
                        currentStore.Add("recall", now, foreground.App, foreground.Title, media: media, ocrState: "pending", icon: icon, metadata: cursorMetadata);
                    }
                    catch
                    {
                        currentStore.ReleasePendingMedia(media);
                        currentStore.ReleasePendingMedia(icon);
                        throw;
                    }
                    token.ThrowIfCancellationRequested();
                    if (retentionDays > 0) currentStore.PruneRecall(now.AddDays(-retentionDays));
                }
                if (limitGb > 0 && currentStore.EnumerateMediaFiles().Sum(file => file.Length) > limitGb * 1024L * 1024 * 1024)
                    return CaptureResult.StorageLimit;
                return CaptureResult.Saved;
            }, token);
            if (token.IsCancellationRequested || result == CaptureResult.Skipped) return;
            if (result is CaptureResult.Saved or CaptureResult.StorageLimit)
            {
                previous = identity;
                lastCapture = tick;
            }
            if (result is CaptureResult.LowDiskSpace or CaptureResult.StorageLimit)
            {
                paused = true;
                Context.Notify(result == CaptureResult.LowDiskSpace
                    ? "Disk alanı az; PC geçmişi durduruldu. Eski kayıtlar korunuyor."
                    : "Depolama sınırına ulaşıldı. Eski kayıtları temizleyin veya sınırı artırın.");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (token.IsCancellationRequested) { Context.Log.Error("PC geçmişi kapatılırken yakalama hatası", error); }
        catch (Exception error) { paused = true; Report(error); }
        finally { busy = false; }
    }
    private enum CaptureResult { Saved, Skipped, LowDiskSpace, StorageLimit }
    private void ObserveNetwork(bool force = false)
    {
        if (networkUsage is null) return;
        if (!IsActive || paused || locked || suspended || !Context.Settings.GetBool("track-network", true) || !CaptureServices.IsDefaultInputDesktop)
        {
            networkUsage.Reset(); return;
        }
        var tick = Environment.TickCount64;
        if (!force && tick - lastNetworkRead < 5000) return;
        lastNetworkRead = tick;
        try
        {
            var counters = new List<NetworkCounters>();
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up ||
                    adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                try
                {
                    var stats = adapter.GetIPStatistics();
                    counters.Add(new(adapter.Id, stats.BytesReceived, stats.BytesSent));
                }
                catch (NetworkInformationException) { } // Disconnected during enumeration; rebaseline on reconnect.
            }
            networkUsage.Observe(counters, DateTimeOffset.UtcNow, tick);
        }
        catch (Exception error)
        {
            networkUsage.Reset(); Context.Log.Error("İnternet kullanımı okunamadı", error);
        }
    }
    private void UpdateContext(ForegroundInfo foreground, string activeApp, DateTimeOffset now, long tick)
    {
        if (!Context.Settings.GetBool("track-context", true))
        {
            currentContext = null; contextWindow = contextReadWindow = 0;
            contextUsage?.Observe(null, null, null, now, tick); return;
        }
        if (contextWindow != foreground.Window)
        {
            currentContext = null; contextWindow = foreground.Window; contextReadWindow = 0; lastContextRead = 0;
        }
        if (contextRead is { IsCompleted: true } completed)
        {
            try
            {
                var result = completed.GetAwaiter().GetResult();
                if (contextReadWindow == foreground.Window) currentContext = result;
            }
            catch (Exception error) { Context.Log.Error("Web sitesi veya klasör okunamadı", error); }
            contextRead = null;
        }
        if (contextRead is null && tick - lastContextRead >= 3000)
        {
            lastContextRead = tick; contextReadWindow = foreground.Window;
            var token = lifetime?.Token ?? CancellationToken.None;
            contextRead = Task.Run(() => ActivityContextReader.Read(foreground, token), token);
        }
        contextUsage?.Observe(activeApp, currentContext?.Type, currentContext?.Value, now, tick);
    }
    private async Task OcrLoopAsync(HistoryStore currentStore, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (!FullscreenActivity.IsForegroundFullscreen())
                    await ProcessOcrBatchAsync(currentStore, token);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) { Context.Log.Error("OCR kuyruğu yeniden denenecek", error); }
            await Task.Delay(1000, token);
        }
    }

    private async Task ProcessOcrBatchAsync(HistoryStore currentStore, CancellationToken token)
    {
        foreach (var row in currentStore.PendingOcr())
        {
            token.ThrowIfCancellationRequested();
            if (FullscreenActivity.IsForegroundFullscreen()) return;
            try
            {
                string text;
                using (PerformanceTrace.Measure("history.ocr"))
                {
                    var image = CaptureServices.Load(currentStore.ResolveMedia(row.Media));
                    text = await OcrRecognitionService.RecognizeAsync(image, token);
                }
                token.ThrowIfCancellationRequested();
                currentStore.CompleteOcr(row.Id, text);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) { currentStore.CompleteOcr(row.Id, "", true); Context.Log.Error("PC geçmişi OCR", error); }
            await Task.Delay(250, token);
        }
    }
    public override IEnumerable<QuickAction> GetQuickActions(string query) => base.GetQuickActions(query).Append(new(Id + ".pause", "PC geçmişini duraklat / sürdür", "recall kayıt", TogglePause));
}
