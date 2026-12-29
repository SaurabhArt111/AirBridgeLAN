using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace AirBridge.App.Services;

/// <summary>
/// Windows notifications at the end of a transfer. If the notification platform is not available (some server and LTSC editions, or switched
/// off by policy) the older balloon of the tray icon is used.
/// </summary>
public static class Notifications
{
    private static bool _ready;

    public static void Start()
    {
        try
        {
            AppNotificationManager.Default.NotificationInvoked += (_, e) => AppServices.Ui.Post(() => Clicked(e.Arguments));
            AppNotificationManager.Default.Register();
            _ready = true;
        }
        catch (Exception) { /* fall back to the tray icon */ }

        AppServices.Transfer.JobAdded += Watch;
    }

    public static void Stop()
    {
        if (!_ready) return;
        _ready = false;
        try { AppNotificationManager.Default.Unregister(); } catch (Exception) { }
    }

    /// <summary>One message when a transfer has ended, whether AirBridge is on screen or not.</summary>
    private static void Watch(TransferJob job)
    {
        int told = 0;
        job.Updated += j =>
        {
            if (!j.IsFinished) { Interlocked.Exchange(ref told, 0); return; }                // a failed send can be tried again
            if (Interlocked.Exchange(ref told, 1) == 1 || !AppServices.Settings.Current.Notifications) return;
            if (j.Status == TransferStatus.Cancelled && j.Error == null) return;            // the person just did that
            AppServices.Ui.Post(() => Tell(j));
        };
    }

    private static void Tell(TransferJob j)
    {
        bool send = j.Direction == TransferDirection.Send, ok = j.Status == TransferStatus.Completed;
        string title = (ok, send) switch
        {
            (true, true) => $"Sent to {j.PeerName}",
            (true, false) => $"Received from {j.PeerName}",
            (false, true) => j.Status == TransferStatus.Declined ? $"{j.PeerName} did not accept" : $"Not sent to {j.PeerName}",
            _ => $"Not received from {j.PeerName}",
        };
        if (!ok && !send && j.Status == TransferStatus.Declined) return;                    // declined here
        string size = Fmt.Bytes(j.TotalBytes), time = j.Elapsed.TotalSeconds >= 1 ? $" in {Fmt.Duration(j.Elapsed)}" : "";
        string detail = ok ? $"{size}{time}" : j.Error ?? "The transfer stopped.";
        Show(title, j.Title, detail, j.Id.ToString("N"), ok && !send ? ("Open folder", "folder") : !ok && send && j.CanResume ? ("Try again", "retry") : null, ok ? "transfers" : "details");
    }

    public static void Show(string title, string line1, string line2 = "", string job = "", (string Text, string Action)? button = null, string action = "show")
    {
        if (_ready)
            try
            {
                var b = new AppNotificationBuilder().AddArgument("do", action).AddArgument("job", job).AddText(title).AddText(line1);
                if (line2.Length > 0) b.AddText(line2);
                if (button is { } x) b.AddButton(new AppNotificationButton(x.Text).AddArgument("do", x.Action).AddArgument("job", job));
                AppNotificationManager.Default.Show(b.BuildNotification());
                return;
            }
            catch (Exception) { }
        App.Tray?.Notify(title, line2.Length > 0 ? line1 + "\n" + line2 : line1);
    }

    /// <summary>The arguments only name one of these actions and a transfer of this session, never a path.</summary>
    private static void Clicked(IDictionary<string, string> args)
    {
        args.TryGetValue("do", out var what);
        args.TryGetValue("job", out var id);
        var job = AppServices.Transfer.Jobs.FirstOrDefault(j => j.Id.ToString("N") == id);
        switch (what)
        {
            case "folder": ShellActions.ShowReceived(job); break;
            case "retry" when job != null: _ = job.ResumeAsync(); App.Flyout.Show(); break;
            case "transfers" or "details": App.MainWindow!.ShowFromTray("transfers"); break;
            default: App.MainWindow!.ShowFromTray(); break;
        }
    }
}
