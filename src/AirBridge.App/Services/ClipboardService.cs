using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;

namespace AirBridge.App.Services;

/// <summary>Ctrl+V to send, "Copy" for received text.</summary>
public static class ClipboardService
{
    /// <summary>Queues what is on the clipboard: files, a picture (screenshot) or text. Returns a message if there is nothing to send.</summary>
    public static async Task<string> PasteAsync()
    {
        try
        {
            var view = Clipboard.GetContent();
            if (view.Contains(StandardDataFormats.StorageItems))
            {
                var items = await view.GetStorageItemsAsync();
                AppServices.Hub.SetPending(items.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToList(), autoSend: false);
                return AppServices.Hub.HasPending ? "" : "The clipboard holds nothing that can be sent.";
            }
            if (view.Contains(StandardDataFormats.Bitmap))
            {
                string file = Outbox.NewPicture();
                var reference = await view.GetBitmapAsync();
                using (var source = await reference.OpenReadAsync())
                using (var target = File.Open(file, FileMode.CreateNew, FileAccess.ReadWrite))
                using (var stream = target.AsRandomAccessStream())
                {
                    var decoder = await BitmapDecoder.CreateAsync(source);
                    using var picture = await decoder.GetSoftwareBitmapAsync();
                    var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
                    encoder.SetSoftwareBitmap(picture);
                    await encoder.FlushAsync();
                }
                AppServices.Hub.SetPending(new[] { file }, autoSend: false);
                return "";
            }
            if (view.Contains(StandardDataFormats.Text))
            {
                string text = await view.GetTextAsync();
                if (text.Trim().Length == 0) return "The clipboard is empty.";
                if (text.Length > 1_000_000) return "That text is too long. Save it as a file and send the file.";
                AppServices.Hub.SetPendingText(text);
                return "";
            }
            return "The clipboard holds nothing that can be sent.";
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or IOException or UnauthorizedAccessException)
        {
            return "The clipboard is in use by another program. Try again.";
        }
    }

    public static void Copy(string text)
    {
        var data = new DataPackage();
        data.SetText(text);
        try { Clipboard.SetContent(data); Clipboard.Flush(); }          // Flush: stays available after AirBridge is closed
        catch (System.Runtime.InteropServices.COMException) { }
    }
}
