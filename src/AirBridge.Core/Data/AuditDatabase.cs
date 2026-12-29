using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;

namespace AirBridge.Core.Data;

/// <summary>
/// Encrypted (SQLite3 Multiple Ciphers) audit + state database. Writes are queued and batched into transactions on a
/// single background thread so that logging 100k small files never slows a transfer down.
/// </summary>
public sealed class AuditDatabase : IAuditSink, IAsyncDisposable
{
    private sealed record FlushRequest(TaskCompletionSource Done);

    private readonly object _dbLock = new();
    private readonly Channel<object> _queue = Channel.CreateUnbounded<object>(new UnboundedChannelOptions { SingleReader = true });
    private SqliteConnection? _db;
    private Task? _writer;

    public void Initialize()
    {
        AppPaths.EnsureUserDir();
        SQLitePCL.Batteries_V2.Init();

        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = AppPaths.DatabaseFile,
            Password = LoadOrCreateKey(),
            Mode = SqliteOpenMode.ReadWriteCreate,
        };
        _db = new SqliteConnection(csb.ToString());
        _db.Open();

        Exec("PRAGMA journal_mode=WAL;");
        Exec("PRAGMA busy_timeout=5000;");
        Exec("PRAGMA synchronous=NORMAL;");
        Exec(@"
CREATE TABLE IF NOT EXISTS activity (
    id            INTEGER PRIMARY KEY AUTOINCREMENT,
    ts_utc        TEXT NOT NULL,
    category      TEXT NOT NULL,
    action        TEXT NOT NULL,
    status        TEXT NOT NULL,
    summary       TEXT NOT NULL,
    before_value  TEXT, after_value TEXT,
    peer_name     TEXT, peer_ip TEXT, peer_mac TEXT, peer_device_id TEXT,
    direction     TEXT, file_name TEXT, size_bytes INTEGER, speed_mbps REAL, duration_ms INTEGER,
    sha256        TEXT, hash_status TEXT
);
CREATE INDEX IF NOT EXISTS ix_activity_ts ON activity(ts_utc);
CREATE INDEX IF NOT EXISTS ix_activity_cat ON activity(category);
CREATE TABLE IF NOT EXISTS peers (
    device_id TEXT PRIMARY KEY, hostname TEXT NOT NULL, ip TEXT, mac TEXT, os TEXT,
    fingerprint TEXT, trusted INTEGER NOT NULL DEFAULT 0, first_seen TEXT NOT NULL, last_seen TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_peers_fp ON peers(fingerprint);");

        _writer = Task.Run(WriterLoop);
    }

    private static string LoadOrCreateKey()
    {
        // The DB key is random, never typed by a person, and wrapped with DPAPI for this Windows user.
        if (File.Exists(AppPaths.DatabaseKeyFile))
            return Encoding.UTF8.GetString(Dpapi.Unprotect(File.ReadAllBytes(AppPaths.DatabaseKeyFile)));

        string key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        File.WriteAllBytes(AppPaths.DatabaseKeyFile, Dpapi.Protect(Encoding.UTF8.GetBytes(key)));
        return key;
    }

    // ---------------------------------------------------------------- writing

    public void Log(AuditEntry entry) => _queue.Writer.TryWrite(entry);

    public void Log(string category, string action, string summary, string status = "OK",
        string? before = null, string? after = null) =>
        Log(new AuditEntry { Category = category, Action = action, Summary = summary, Status = status, Before = before, After = after });

    /// <summary>Completes once everything queued so far is committed (call before process exit).</summary>
    public Task FlushAsync()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_queue.Writer.TryWrite(new FlushRequest(tcs))) tcs.SetResult();
        return tcs.Task.WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => { }, TaskScheduler.Default);
    }

    private async Task WriterLoop()
    {
        var reader = _queue.Reader;
        var batch = new List<object>();
        try
        {
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                batch.Clear();
                while (batch.Count < 500 && reader.TryRead(out var item)) batch.Add(item);
                try { WriteBatch(batch); }
                catch { /* logging must never crash the app */ }
                foreach (var f in batch.OfType<FlushRequest>()) f.Done.TrySetResult();
            }
        }
        catch { }
    }

    private void WriteBatch(List<object> batch)
    {
        var entries = batch.OfType<AuditEntry>().ToList();
        if (entries.Count == 0 || _db == null) return;
        lock (_dbLock)
        {
            using var tx = _db.BeginTransaction();
            using var cmd = _db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"INSERT INTO activity
(ts_utc,category,action,status,summary,before_value,after_value,peer_name,peer_ip,peer_mac,peer_device_id,direction,file_name,size_bytes,speed_mbps,duration_ms,sha256,hash_status)
VALUES ($ts,$cat,$act,$st,$sum,$bef,$aft,$pn,$pi,$pm,$pd,$dir,$fn,$sz,$sp,$du,$sha,$hs)";
            foreach (var e in entries)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("$ts", e.TimestampUtc.ToString("o", CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("$cat", e.Category);
                cmd.Parameters.AddWithValue("$act", e.Action);
                cmd.Parameters.AddWithValue("$st", e.Status);
                cmd.Parameters.AddWithValue("$sum", e.Summary);
                cmd.Parameters.AddWithValue("$bef", Db(e.Before));
                cmd.Parameters.AddWithValue("$aft", Db(e.After));
                cmd.Parameters.AddWithValue("$pn", Db(e.PeerName));
                cmd.Parameters.AddWithValue("$pi", Db(e.PeerIp));
                cmd.Parameters.AddWithValue("$pm", Db(e.PeerMac));
                cmd.Parameters.AddWithValue("$pd", Db(e.PeerDeviceId));
                cmd.Parameters.AddWithValue("$dir", Db(e.Direction));
                cmd.Parameters.AddWithValue("$fn", Db(e.FileName));
                cmd.Parameters.AddWithValue("$sz", Db(e.SizeBytes));
                cmd.Parameters.AddWithValue("$sp", Db(e.SpeedMBps));
                cmd.Parameters.AddWithValue("$du", Db(e.DurationMs));
                cmd.Parameters.AddWithValue("$sha", Db(e.Sha256));
                cmd.Parameters.AddWithValue("$hs", Db(e.HashStatus));
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    private static object Db(object? v) => v ?? DBNull.Value;

    private void Exec(string sql)
    {
        lock (_dbLock)
        {
            using var c = _db!.CreateCommand();
            c.CommandText = sql;
            c.ExecuteNonQuery();
        }
    }

    // ---------------------------------------------------------------- peers / trust

    /// <summary>
    /// Notes a device that was seen. Announcements are not authenticated, so a remembered device is never changed by somebody
    /// who only claims its ID; <see cref="Trust"/> does that after the person has agreed.
    /// </summary>
    public void UpsertPeer(PeerRecord p) => Upsert(p, force: false);

    /// <summary>"Remember this device": from now on the holder of this certificate is not asked about again.</summary>
    public void Trust(PeerRecord p) { p.Trusted = true; Upsert(p, force: true); }

    private void Upsert(PeerRecord p, bool force)
    {
        if (_db == null) return;
        lock (_dbLock)
        {
            using var c = _db.CreateCommand();
            c.CommandText = @"INSERT INTO peers(device_id,hostname,ip,mac,os,fingerprint,trusted,first_seen,last_seen)
VALUES($id,$h,$ip,$mac,$os,$fp,$tr,$now,$now)
ON CONFLICT(device_id) DO UPDATE SET hostname=$h, ip=$ip, mac=COALESCE($mac,mac), os=$os, fingerprint=$fp, trusted=MAX(peers.trusted,$tr), last_seen=$now" +
                (force ? "" : " WHERE peers.trusted=0 OR peers.fingerprint=$fp");
            c.Parameters.AddWithValue("$id", p.DeviceId);
            c.Parameters.AddWithValue("$h", p.Hostname);
            c.Parameters.AddWithValue("$ip", Db(p.Ip));
            c.Parameters.AddWithValue("$mac", Db(p.Mac));
            c.Parameters.AddWithValue("$os", Db(p.Os));
            c.Parameters.AddWithValue("$fp", Db(p.Fingerprint));
            c.Parameters.AddWithValue("$tr", p.Trusted ? 1 : 0);
            c.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
            c.ExecuteNonQuery();
        }
    }

    public bool IsTrusted(string fingerprint)
    {
        if (_db == null || string.IsNullOrEmpty(fingerprint)) return false;
        lock (_dbLock)
        {
            using var c = _db.CreateCommand();
            c.CommandText = "SELECT 1 FROM peers WHERE fingerprint=$fp AND trusted=1 LIMIT 1";
            c.Parameters.AddWithValue("$fp", fingerprint);
            return c.ExecuteScalar() != null;
        }
    }

    /// <summary>Devices that may send without asking, newest first.</summary>
    public List<PeerRecord> TrustedDevices()
    {
        var list = new List<PeerRecord>();
        if (_db == null) return list;
        lock (_dbLock)
        {
            using var c = _db.CreateCommand();
            c.CommandText = "SELECT device_id,hostname,os,fingerprint,last_seen FROM peers WHERE trusted=1 AND fingerprint IS NOT NULL ORDER BY last_seen DESC LIMIT 200";
            using var r = c.ExecuteReader();
            while (r.Read())
                list.Add(new PeerRecord
                {
                    DeviceId = r.GetString(0), Hostname = r.IsDBNull(1) ? "" : r.GetString(1), Os = r.IsDBNull(2) ? null : r.GetString(2), Fingerprint = r.GetString(3), Trusted = true,
                    LastSeenUtc = DateTime.TryParse(r.IsDBNull(4) ? "" : r.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : default,
                });
        }
        return list;
    }

    public void SetTrusted(string fingerprint, bool trusted)
    {
        if (_db == null) return;
        lock (_dbLock)
        {
            using var c = _db.CreateCommand();
            c.CommandText = "UPDATE peers SET trusted=$t WHERE fingerprint=$fp";
            c.Parameters.AddWithValue("$t", trusted ? 1 : 0);
            c.Parameters.AddWithValue("$fp", fingerprint);
            c.ExecuteNonQuery();
        }
    }

    /// <summary>Copies the log and the remembered devices of AirBridge 1.0/1.1. Returns the number of log lines.</summary>
    public int ImportLegacy(string file, string key)
    {
        if (_db == null) return 0;
        // The old file was written by SQLCipher 4; this tells SQLite3 Multiple Ciphers to read that format.
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = new Uri(Path.GetFullPath(file)).AbsoluteUri + "?cipher=sqlcipher&legacy=4",
            Password = key, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
        };
        using var old = new SqliteConnection(csb.ToString());
        old.Open();
        lock (_dbLock)
        {
            using var tx = _db.BeginTransaction();
            int rows = Copy(old, tx, "INSERT INTO", "activity",
                "ts_utc,category,action,status,summary,before_value,after_value,peer_name,peer_ip,peer_mac,peer_device_id,direction,file_name,size_bytes,speed_mbps,duration_ms,sha256,hash_status");
            Copy(old, tx, "INSERT OR IGNORE INTO", "peers", "device_id,hostname,ip,mac,os,fingerprint,trusted,first_seen,last_seen");
            tx.Commit();
            return rows;
        }
    }

    private int Copy(SqliteConnection from, SqliteTransaction tx, string verb, string table, string columns)
    {
        int n = columns.Split(',').Length, rows = 0;
        using var read = from.CreateCommand();
        read.CommandText = $"SELECT {columns} FROM {table} ORDER BY rowid";
        using var write = _db!.CreateCommand();
        write.Transaction = tx;
        write.CommandText = $"{verb} {table}({columns}) VALUES({string.Join(",", Enumerable.Range(0, n).Select(i => "$p" + i))})";
        for (int i = 0; i < n; i++) write.Parameters.AddWithValue("$p" + i, DBNull.Value);
        using var r = read.ExecuteReader();
        while (r.Read())
        {
            for (int i = 0; i < n; i++) write.Parameters[i].Value = r.GetValue(i);
            rows += write.ExecuteNonQuery();
        }
        return rows;
    }

    // ---------------------------------------------------------------- reading / export

    public IReadOnlyList<AuditEntry> Query(string? search = null, string? category = null, int limit = 500, int offset = 0)
    {
        var result = new List<AuditEntry>();
        if (_db == null) return result;
        lock (_dbLock)
        {
            using var c = _db.CreateCommand();
            c.CommandText = @"SELECT id,ts_utc,category,action,status,summary,before_value,after_value,peer_name,peer_ip,peer_mac,
peer_device_id,direction,file_name,size_bytes,speed_mbps,duration_ms,sha256,hash_status
FROM activity
WHERE ($cat IS NULL OR category=$cat)
  AND ($q IS NULL OR summary LIKE $like ESCAPE '\' OR action LIKE $like ESCAPE '\' OR file_name LIKE $like ESCAPE '\'
       OR peer_name LIKE $like ESCAPE '\' OR peer_ip LIKE $like ESCAPE '\' OR peer_mac LIKE $like ESCAPE '\'
       OR before_value LIKE $like ESCAPE '\' OR after_value LIKE $like ESCAPE '\' OR sha256 LIKE $like ESCAPE '\'
       OR status LIKE $like ESCAPE '\')
ORDER BY ts_utc DESC, id DESC LIMIT $lim OFFSET $off";
            bool hasQ = !string.IsNullOrWhiteSpace(search);
            c.Parameters.AddWithValue("$cat", string.IsNullOrEmpty(category) ? DBNull.Value : category);
            c.Parameters.AddWithValue("$q", hasQ ? search!.Trim() : DBNull.Value);
            c.Parameters.AddWithValue("$like", hasQ ? "%" + EscapeLike(search!.Trim()) + "%" : DBNull.Value);
            c.Parameters.AddWithValue("$lim", limit);
            c.Parameters.AddWithValue("$off", offset);

            using var r = c.ExecuteReader();
            while (r.Read())
            {
                result.Add(new AuditEntry
                {
                    Id = r.GetInt64(0),
                    TimestampUtc = DateTime.Parse(r.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    Category = r.GetString(2),
                    Action = r.GetString(3),
                    Status = r.GetString(4),
                    Summary = r.GetString(5),
                    Before = Str(r, 6), After = Str(r, 7),
                    PeerName = Str(r, 8), PeerIp = Str(r, 9), PeerMac = Str(r, 10), PeerDeviceId = Str(r, 11),
                    Direction = Str(r, 12), FileName = Str(r, 13),
                    SizeBytes = r.IsDBNull(14) ? null : r.GetInt64(14),
                    SpeedMBps = r.IsDBNull(15) ? null : r.GetDouble(15),
                    DurationMs = r.IsDBNull(16) ? null : r.GetInt64(16),
                    Sha256 = Str(r, 17), HashStatus = Str(r, 18),
                });
            }
        }
        return result;
    }

    private static string? Str(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    private static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    public static void ExportJson(string path, IEnumerable<AuditEntry> entries) =>
        File.WriteAllText(path, JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(true));

    public static void ExportCsv(string path, IEnumerable<AuditEntry> entries)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Id,TimestampUtc,Category,Action,Status,Summary,Before,After,PeerName,PeerIp,PeerMac,Direction,FileName,SizeBytes,SpeedMBps,DurationMs,Sha256,HashStatus");
        foreach (var e in entries)
        {
            sb.AppendLine(string.Join(",", new[]
            {
                e.Id.ToString(CultureInfo.InvariantCulture), e.TimestampUtc.ToString("o", CultureInfo.InvariantCulture),
                Csv(e.Category), Csv(e.Action), Csv(e.Status), Csv(e.Summary), Csv(e.Before), Csv(e.After),
                Csv(e.PeerName), Csv(e.PeerIp), Csv(e.PeerMac), Csv(e.Direction), Csv(e.FileName),
                e.SizeBytes?.ToString(CultureInfo.InvariantCulture) ?? "", e.SpeedMBps?.ToString("0.00", CultureInfo.InvariantCulture) ?? "",
                e.DurationMs?.ToString(CultureInfo.InvariantCulture) ?? "", Csv(e.Sha256), Csv(e.HashStatus),
            }));
        }
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));   // BOM so Excel opens UTF-8 correctly
    }

    private static string Csv(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        // Neutralise spreadsheet formula injection (a peer chooses file/host names!).
        if (s[0] is '=' or '+' or '-' or '@' or '\t' or '\r') s = "'" + s;
        return "\"" + s.Replace("\"", "\"\"") + "\"";
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        if (_writer != null) await _writer.WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => { }, TaskScheduler.Default);
        lock (_dbLock) { _db?.Dispose(); _db = null; }
    }
}
