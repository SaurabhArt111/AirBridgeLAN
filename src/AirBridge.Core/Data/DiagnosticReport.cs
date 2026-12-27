using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace AirBridge.Core.Data;

/// <summary>A text file for asking for help. Leaves out names, addresses, file names and folders.</summary>
public static class DiagnosticReport
{
    public static string Build(string version, SettingsStore settings, AuditDatabase audit, TransferModeController controller)
    {
        var s = settings.Current;
        var b = new StringBuilder();
        b.AppendLine($"AirBridge LAN {version}").AppendLine($"{RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture}, {RuntimeInformation.FrameworkDescription}");
        b.AppendLine($"State: {controller.State}{(controller.LastError is { } e ? " - " + Redact(e) : "")}").AppendLine();
        b.AppendLine("Adapters (connected):");
        foreach (var a in controller.DetectAdapters()) b.AppendLine($"  {a.LinkText}; {a.Description}; virtual={a.LooksVirtual}; gateway={a.HasGateway}");
        b.AppendLine().AppendLine($"Settings: ports {s.TransferPort}/{s.DiscoveryPort}, phones {(s.PhonesEnabled ? s.PhonesPort : "off")}, PIN {(s.PhonesPin.Length > 0 ? "set" : "none")}, " +
            $"receive from {s.ReceiveFrom}, streams {(s.AutoTuneStreams ? "auto" : s.ParallelStreams)}, chunk {s.ChunkSizeMiB} MiB, dedicated address {s.ForceTransferSubnet}");
        b.AppendLine().AppendLine("Last log entries (UTC):");
        foreach (var x in audit.Query(limit: 200))
            b.AppendLine($"  {x.TimestampUtc:yyyy-MM-dd HH:mm:ss} {x.Category}/{x.Action} {x.Status}" +
                (x.Category == AuditCategory.System ? " " + Redact(x.Summary) : "") + (x.SizeBytes is { } n ? $" {n} bytes" : "") + (x.SpeedMBps is { } v ? $" {v:0.0} MB/s" : ""));
        return b.ToString();
    }

    /// <summary>Quoted names, IP and MAC addresses, and paths become placeholders.</summary>
    public static string Redact(string text)
    {
        text = Regex.Replace(text, @"'[^']*'", "'…'");
        text = Regex.Replace(text, @"\b\d{1,3}(\.\d{1,3}){3}\b", "x.x.x.x");
        text = Regex.Replace(text, @"\b([0-9A-Fa-f]{2}[-:]){5}[0-9A-Fa-f]{2}\b", "xx-xx-xx-xx-xx-xx");
        return Regex.Replace(text, @"[A-Za-z]:\\[^\s""]*", "<path>");
    }
}
