using System.Windows.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using WinForge.Core;
using ClipboardHistoryItem = WinForge.History.ClipboardHistoryItem;

namespace WinForge.FileTools.ClipboardHistory;

internal sealed record WindowsClipboardEntry(ClipboardHistoryItem Display, string? FullText, Func<bool> Copy);

internal sealed record WindowsClipboardResult(ClipboardHistoryItemsResultStatus Status, IReadOnlyList<WindowsClipboardEntry> Entries);

internal sealed class WindowsClipboardHistory(ILogger log)
{
    private long _nextId;

    internal async Task<WindowsClipboardResult> ReadAsync()
    {
        if (!Clipboard.IsHistoryEnabled()) return new(ClipboardHistoryItemsResultStatus.ClipboardHistoryDisabled, []);
        var history = await Clipboard.GetHistoryItemsAsync();
        if (history.Status != ClipboardHistoryItemsResultStatus.Success) return new(history.Status, []);

        List<WindowsClipboardEntry> entries = [];
        foreach (var item in history.Items.OrderByDescending(item => item.Timestamp))
        {
            string? text = null;
            byte[]? thumbnail = null;
            int width = 0, height = 0;
            try
            {
                if (item.Content.Contains(StandardDataFormats.Text)) text = await item.Content.GetTextAsync();
                if (item.Content.Contains(StandardDataFormats.Bitmap))
                    (thumbnail, width, height) = await ReadThumbnailAsync(item.Content);
            }
            catch (Exception error)
            {
                log.Error("Windows pano geçmişi öğesinin önizlemesi okunamadı.", error);
            }

            if (string.IsNullOrEmpty(text) && thumbnail is null) continue;
            var display = new ClipboardHistoryItem(--_nextId, item.Timestamp.ToUnixTimeMilliseconds(),
                text is { Length: > 320 } ? text[..320] : text, thumbnail, width, height);
            entries.Add(new(display, text, () => Clipboard.SetHistoryItemAsContent(item) == SetHistoryItemAsContentStatus.Success));
        }
        return new(history.Status, entries);
    }

    private static async Task<(byte[]? Thumbnail, int Width, int Height)> ReadThumbnailAsync(DataPackageView data)
    {
        const ulong maxBitmapBytes = 8 * 1024 * 1024;
        var reference = await data.GetBitmapAsync();
        using var source = await reference.OpenReadAsync();
        if (source.Size is 0 or > maxBitmapBytes) return default;
        using var input = source.AsStreamForRead();
        using var buffer = new MemoryStream((int)source.Size);
        await input.CopyToAsync(buffer);
        buffer.Position = 0;
        return await Task.Run(() =>
        {
            var decoder = BitmapDecoder.Create(buffer, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand);
            var bitmap = decoder.Frames[0];
            if ((long)bitmap.PixelWidth * bitmap.PixelHeight > 32_000_000) return default;
            return (ClipboardHistoryImage.CreateThumbnail(bitmap), bitmap.PixelWidth, bitmap.PixelHeight);
        });
    }
}
