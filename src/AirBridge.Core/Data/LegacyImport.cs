using System.Text.Json;

namespace AirBridge.Core.Data;

/// <summary>Takes over settings, device identity and activity log from AirBridge 1.0/1.1, which kept them in an administrators-only folder.</summary>
public static class LegacyImport
{
    public static bool IsAvailable => Directory.Exists(AppPaths.LegacyDir);

    public static async Task<string> RunAsync(HelperClient helper, SettingsStore store, AuditDatabase audit)
    {
        var old = await helper.ReadLegacyAsync().ConfigureAwait(false);
        if (old.Settings == null && old.Database == null && old.DevicePfx == null) { await helper.ReleaseAsync().ConfigureAwait(false); return "No data of an older version was found."; }

        int rows = 0;
        if (old.Database != null && old.DatabaseKey != null)
        {
            string temp = Path.Combine(AppPaths.UserDir, "import.db");
            try
            {
                await File.WriteAllBytesAsync(temp, old.Database).ConfigureAwait(false);
                rows = await Task.Run(() => audit.ImportLegacy(temp, old.DatabaseKey)).ConfigureAwait(false);
            }
            catch { await helper.ReleaseAsync().ConfigureAwait(false); throw; }              // the old folder stays untouched
            finally { foreach (var f in new[] { temp, temp + "-wal", temp + "-shm" }) File.Delete(f); }
        }
        if (old.Settings != null && JsonSerializer.Deserialize<AppSettings>(old.Settings) is { } s)
        {
            var c = store.Current;
            c.DeviceId = s.DeviceId; c.Theme = s.Theme; c.DownloadFolder = s.DownloadFolder; c.AutoRevertMinutes = s.AutoRevertMinutes;
            c.TransferPort = s.TransferPort; c.DiscoveryPort = s.DiscoveryPort; c.ParallelStreams = s.ParallelStreams; c.AutoTuneStreams = s.AutoTuneStreams;
            c.ChunkSizeMiB = s.ChunkSizeMiB; c.CloseToTray = s.CloseToTray; c.AutoStartOnShellSend = s.AutoStartOnShellSend;
            c.AutoAcceptTrusted = s.AutoAcceptTrusted; c.ForceTransferSubnet = s.ForceTransferSubnet;
            store.Save();
        }
        // Same identity as before, so PCs that remembered this one still do.
        if (old.DevicePfx != null) await File.WriteAllBytesAsync(AppPaths.CertificateFile, Dpapi.Protect(old.DevicePfx)).ConfigureAwait(false);

        await helper.DeleteLegacyAsync().ConfigureAwait(false);
        audit.Log(AuditCategory.App, "Imported", $"Imported settings and {rows:N0} log entries from the previous version.");
        return $"Imported your settings and {rows:N0} log entries. Quit and start AirBridge once more to finish.";
    }
}
