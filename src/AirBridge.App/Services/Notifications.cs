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
        long shown = 0;
        job.Updated += j =>
        {
            if (!j.IsFinished)
            {
                Interlocked.Exchange(ref told, 0);                                          // a failed send can be tried again
                long now = Environment.TickCount64, last = Interlocked.Read(ref shown);
                if (j.Status == TransferStatus.Transferring && j.Elapsed.TotalSeconds > 1.5 && now - last > 1000 && Interlocked.CompareExchange(ref shown, now, last) == last)
                    AppServices.Ui.Post(() => ShowProgress(j));
                return;
            }
            if (Interlocked.Exchange(ref told, 1) == 1 || !AppServices.Settings.Current.Notifications) return;
            if (j.Status == TransferStatus.Cancelled && j.Error == null) { AppServices.Ui.Post(() => EndProgress(j.Id.ToString("N"))); return; }      // the person just did that
            AppServices.Ui.Post(() => Tell(j));
        };
    }

    // ---- progress, for transfers that run while the person works in another program

    private static readonly Dictionary<string, uint> _progress = new();
    private static string ProgressTag(string job) => "run" + job[..Math.Min(12, job.Length)];

    private static void ShowProgress(TransferJob j)
    {
        string id = j.Id.ToString("N");
        if (!_ready || j.IsFinished || !AppServices.Settings.Current.Notifications) return;
        bool known = _progress.TryGetValue(id, out uint number);
        // Whoever looks at AirBridge sees the progress there.
        if (App.IsFlyoutOpen || App.MainWindow is { IsShown: true } w && Win32.IsInFront(w)) { if (known) EndProgress(id); return; }
        double part = j.TotalBytes > 0 ? Math.Clamp((double)j.TransferredBytes / j.TotalBytes, 0, 1) : 0;
        bool send = j.Direction == TransferDirection.Send;
        var data = new AppNotificationProgressData(number + 1)
        {
            Title = j.Title, Value = part, ValueStringOverride = $"{part * 100:0} %",
            Status = $"{Fmt.Rate(j.SpeedBytesPerSec)}{(j.Eta is { } eta ? $", {Fmt.Duration(eta)} left" : "")}",
        };
        _progress[id] = number + 1;
        try
        {
            if (known) { _ = AppNotificationManager.Default.UpdateAsync(data, ProgressTag(id)); return; }
            var n = new AppNotificationBuilder().SetTag(ProgressTag(id)).AddArgument("do", "transfers").AddArgument("job", id)
                .AddText($"{(send ? "Sending to" : "Receiving from")} {j.PeerName}")
                .AddProgressBar(new AppNotificationProgressBar().BindTitle().BindValue().BindValueStringOverride().BindStatus()).BuildNotification();
            n.Progress = data;
            AppNotificationManager.Default.Show(n);
        }
        catch (Exception) { /* the message at the end still comes */ }
    }

    private static void EndProgress(string id)
    {
        if (!_progress.Remove(id) || !_ready) return;
        try { _ = AppNotificationManager.Default.RemoveByTagAsync(ProgressTag(id)); } catch (Exception) { }
    }

    private static void Tell(TransferJob j)
    {
        EndProgress(j.Id.ToString("N"));
        bool send = j.Direction == TransferDirection.Send, ok = j.Status == TransferStatus.Completed;
        string title = (ok, send) switch
        {
            (true, true) => $"Sent to {j.PeerName}",
            (true, false) => $"Received from {j.PeerName}",
            (false, true) => j.Status == TransferStatus.Declined ? $"{j.PeerName} did not accept" : $"Not sent to {j.PeerName}",
            _ => $"Not received from {j.PeerName}",
        };
        if (!ok && !send && j.Status == TransferStatus.Declined) return;                    // declined here
        if (ok && j.Note is { } note) { Show(title, j.Title, note, j.Id.ToString("N"), !send ? ("Open folder", "folder") : null, "transfers"); return; }
        string size = Fmt.Bytes(j.TotalBytes), time = j.Elapsed.TotalSeconds >= 1 ? $" in {Fmt.Duration(j.Elapsed)}" : "";
        string detail = ok ? $"{size}{time}{(j.AcceptedAlways ? ". Accepted without asking, as you chose for this device (Settings)" : "")}" : j.Error ?? "The transfer stopped.";
        Show(title, j.Title, detail, j.Id.ToString("N"), ok && !send ? ("Open folder", "folder") : !ok && send && j.CanResume ? ("Try again", "retry") : null, ok ? "transfers" : "details");
    }

    private static readonly Dictionary<string, Action<bool>> _questions = new();

    /// <summary>"Somebody wants to send you files", with the code to compare and both answers.</summary>
    public static void Ask(IncomingTransferRequest r, string job, Action<bool> answer)
    {
        string what = $"{(r.Items.Count == 1 ? r.Items[0].Name : $"{r.FileCount:N0} files")}, {Fmt.Bytes(r.TotalBytes)}";
        string code = r.PairingCode.Length > 0 ? $"Accept only if {r.PeerName} shows the code {r.PairingCode}." : "Accept only if you know who is sending.";
        if (!_ready || job.Length == 0) { App.Tray?.Notify($"{r.PeerName} wants to send you files", what); return; }
        _questions[job] = answer;
        try
        {
            AppNotificationManager.Default.Show(new AppNotificationBuilder().SetTag(Tag(job)).AddArgument("do", "show").AddArgument("job", job)
                .AddText($"{r.PeerName} wants to send you files").AddText(what).AddText(code)
                .AddButton(new AppNotificationButton("Accept").AddArgument("do", "accept").AddArgument("job", job))
                .AddButton(new AppNotificationButton("Decline").AddArgument("do", "decline").AddArgument("job", job))
                .BuildNotification());
        }
        catch (Exception) { App.Tray?.Notify($"{r.PeerName} wants to send you files", what); }
    }

    private static string Tag(string job) => "ask" + job[..Math.Min(12, job.Length)];

    /// <summary>The question is over: take the notification away.</summary>
    public static void Answered(string job)
    {
        if (!_questions.Remove(job) || !_ready) return;
        try { _ = AppNotificationManager.Default.RemoveByTagAsync(Tag(job)); } catch (Exception) { }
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
            case "accept" or "decline": if (id != null && _questions.TryGetValue(id, out var answer)) answer(what == "accept"); break;
            case "folder": ShellActions.ShowReceived(job); break;
            case "retry" when job != null: _ = job.ResumeAsync(); App.Flyout.Show(); break;
            case "transfers" or "details": App.MainWindow!.ShowFromTray("transfers"); break;
            default: App.MainWindow!.ShowFromTray(); break;
        }
    }
}
