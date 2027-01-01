using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AirBridge.Core.Transfer;

/// <summary>
/// Wire protocol v1 (everything runs inside mutual-TLS):
///
///  CONTROL connection (length-prefixed JSON, 4-byte big-endian length):
///    S→R hello{nonce,deviceId,name,os}        R→S hello_ack{nonce,deviceId,name,os}
///    S→R request{files[],total,chunkSize,streams}
///    R→S accept{sessionId,token,streams,chunkSize,resume[]}  |  decline{reason}
///    S→R filehash{fileId,sha256}              R→S fileresult{fileId,ok,sha256 | reason,error,retry}
///        retry=true (only when request.canRetry was set): the receiver wants that one file again, in the same session.
///    either: pause / resume / cancel / error{error}           R→S done{ok}
///
///  Since 1.4, only if both sides say "caps":1 in hello / hello_ack:
///    S→R wait{}                               still reading a big folder, please stay
///    S→R files{files[]}*, then request{}      a long list in parts instead of one huge message
///    R→S accept{skip[]}                       names this PC cannot store
///    S→R skip{fileId,error}                   the file cannot be read (in use, gone); answered by fileresult{reason:"skipped"}
///
///  Since 1.5, only if both sides say "caps":2 or more. It keeps somebody in the middle from choosing numbers until both screens happen to
///  show the same code: the receiver is bound to its number before it learns the sender's, and each side then reveals a fresh one.
///    R→S hello_ack{…,commit}                  SHA-256 of the receiver's second number
///    S→R reveal{nonce}     R→S reveal{nonce}  the code is made of all four numbers
///
///  DATA connections (N of them, opened by the sender after "accept"):
///    first message = control-framed data_hello{sessionId,token,fileId=streamIndex}; receiver answers ok.
///    then binary frames: [int32 fileId][int32 chunkIndex][int32 length][length bytes]; fileId = -1 ends the stream.
/// </summary>
internal static class Proto
{
    public const int Version = 1;
    /// <summary>Extensions this version understands; older versions send nothing (0).</summary>
    public const int Caps = 2;
    public const int FilesPerPart = 5000;
    public const int MaxControlBytes = 64 * 1024 * 1024;   // a 1M-file manifest still fits
    public const int MaxPreAuthBytes = 4096;
    public const int DataHeaderSize = 12;
    public const int MaxFiles = 2_000_000;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

/// <summary>The other PC told us (via an "error" control message) that something failed on ITS side.</summary>
internal sealed class PeerReportedException : Exception
{
    public PeerReportedException(string message) : base(message) { }
}

internal static class NetErrors
{
    /// <summary>True for faults of the network path itself (cable pulled, peer vanished) - these are resumable.</summary>
    public static bool IsConnectionLoss(Exception ex) =>
        ex is SocketException or EndOfStreamException or ObjectDisposedException or TimeoutException
        || ex is IOException { InnerException: SocketException or ObjectDisposedException or EndOfStreamException }
        || ex is System.Security.Authentication.AuthenticationException { InnerException: IOException or SocketException };
}

public sealed class FileEntry
{
    public int Id { get; set; }
    /// <summary>Relative path using '/' separators.</summary>
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public long MTimeTicks { get; set; }
}

public sealed class ResumeEntry
{
    public int Id { get; set; }
    public bool Complete { get; set; }
    /// <summary>Base64 bitmap of chunks the receiver already holds (LSB first).</summary>
    public string? Done { get; set; }
}

public sealed class SkipEntry
{
    public int Id { get; set; }
    public string Reason { get; set; } = "";
}

/// <summary>One flat message type for the control channel (unused members are omitted on the wire).</summary>
public sealed class Msg
{
    public string T { get; set; } = "";
    public int V { get; set; }
    public string? DeviceId { get; set; }
    public string? Name { get; set; }
    public string? Os { get; set; }
    public string? Nonce { get; set; }
    public string? Commit { get; set; }
    public int Caps { get; set; }

    public List<FileEntry>? Files { get; set; }
    public long Total { get; set; }
    public int ChunkSize { get; set; }
    public int Streams { get; set; }

    public bool Ok { get; set; }
    public string? Reason { get; set; }
    public string? SessionId { get; set; }
    public string? Token { get; set; }
    public List<ResumeEntry>? Resume { get; set; }
    public List<SkipEntry>? Skip { get; set; }

    public int FileId { get; set; }
    public string? Sha256 { get; set; }
    public string? Error { get; set; }

    /// <summary>request: this sender understands <see cref="Retry"/>. Older versions ignore both fields.</summary>
    public bool CanRetry { get; set; }
    /// <summary>request: the single file is a piece of text to show. Older versions just save it as a .txt file.</summary>
    public bool IsText { get; set; }
    /// <summary>fileresult with Ok = false: not final - send this file again.</summary>
    public bool Retry { get; set; }
}

internal sealed class ControlChannel
{
    private readonly Stream _s;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    public ControlChannel(Stream s) => _s = s;

    public async Task SendAsync(Msg m, CancellationToken ct)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(m, Proto.Json);
        if (json.Length > Proto.MaxControlBytes) throw new InvalidOperationException("Too many files in one go for the AirBridge version on the other PC. Install AirBridge 1.5 there, or send the folder in parts.");
        var frame = new byte[4 + json.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, json.Length);
        json.CopyTo(frame, 4);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _s.WriteAsync(frame, ct).ConfigureAwait(false);
            await _s.FlushAsync(ct).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    public async Task<Msg> ReceiveAsync(CancellationToken ct, int maxBytes = Proto.MaxControlBytes)
    {
        var hdr = new byte[4];
        await _s.ReadExactlyAsync(hdr, ct).ConfigureAwait(false);
        int len = BinaryPrimitives.ReadInt32BigEndian(hdr);
        if (len <= 0 || len > maxBytes) throw new InvalidDataException("Control message has an invalid size.");
        var body = new byte[len];
        await _s.ReadExactlyAsync(body, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<Msg>(body, Proto.Json) ?? throw new InvalidDataException("Empty control message.");
    }

    /// <summary>Receive with a deadline; a timeout surfaces as TimeoutException, user cancellation stays cancellation.</summary>
    public async Task<Msg> ReceiveAsync(TimeSpan timeout, CancellationToken ct, int maxBytes = Proto.MaxControlBytes)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        try { return await ReceiveAsync(linked.Token, maxBytes).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("The other PC did not answer in time."); }
    }
}

/// <summary>Everything a remote peer sends as a path is hostile until proven otherwise.</summary>
internal static class SafePath
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };
    private static readonly char[] Invalid = Path.GetInvalidFileNameChars().Concat(new[] { '<', '>', ':', '"', '|', '?', '*', '\\' }).Distinct().ToArray();

    /// <summary>Returns the absolute path under <paramref name="root"/>, or null when the relative path is unsafe.</summary>
    public static string? Resolve(string root, string rel)
    {
        if (string.IsNullOrWhiteSpace(rel) || rel.Length > 1000 || rel[0] == '/') return null;
        var parts = rel.Split('/');
        foreach (var p in parts)
        {
            if (p.Length == 0 || p.Length > 240 || p is "." or "..") return null;
            if (p.EndsWith(' ') || p.EndsWith('.')) return null;
            if (p.IndexOfAny(Invalid) >= 0 || p.Any(char.IsControl)) return null;
            if (Reserved.Contains(Path.GetFileNameWithoutExtension(p))) return null;
        }
        string last = parts[^1];
        if (last.EndsWith(".abpart", StringComparison.OrdinalIgnoreCase) || last.EndsWith(".abstate", StringComparison.OrdinalIgnoreCase)) return null;

        string rootFull = Path.GetFullPath(root);
        string full = Path.GetFullPath(Path.Combine(new[] { rootFull }.Concat(parts).ToArray()));
        string prefix = rootFull.EndsWith(Path.DirectorySeparatorChar) ? rootFull : rootFull + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || full.Length > 1200) return null;
        return full;
    }

    /// <summary>
    /// For names from phones, which may contain characters Windows does not allow: repairs what can be repaired.
    /// The result still goes through <see cref="Resolve"/>.
    /// </summary>
    public static string Clean(string name)
    {
        var parts = name.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).Where(p => p is not ("." or "..")).Select(p =>
        {
            p = new string(p.Select(c => char.IsControl(c) || Invalid.Contains(c) ? '_' : c).ToArray()).TrimEnd(' ', '.');
            string stem = Path.GetFileNameWithoutExtension(p), ext = Path.GetExtension(p);
            if (Reserved.Contains(stem)) stem = "_" + stem;
            if (ext.Length > 20 || ext.StartsWith(".ab", StringComparison.OrdinalIgnoreCase)) (stem, ext) = (stem + ext.Replace('.', '_'), "");   // .abpart/.abstate are ours
            if (stem.Length > 100 - ext.Length) stem = stem[..(100 - ext.Length)].TrimEnd(' ', '.');
            return stem + ext is { Length: > 0 } ok ? ok : "file";
        }).TakeLast(8).ToList();
        return parts.Count == 0 ? "file" : string.Join('/', parts);
    }

    public static string UniqueName(string path)
    {
        if (!Taken(path)) return path;
        string dir = Path.GetDirectoryName(path)!, name = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
        for (int i = 1; i < 10_000; i++)
        {
            string candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!Taken(candidate)) return candidate;
        }
        return Path.Combine(dir, $"{name} ({Guid.NewGuid():N}){ext}");
    }

    private static bool Taken(string p) => File.Exists(p) || File.Exists(p + ".abpart") || Directory.Exists(p);
}

internal static class Bits
{
    public static string Encode(bool[] flags)
    {
        var bytes = new byte[(flags.Length + 7) / 8];
        for (int i = 0; i < flags.Length; i++) if (flags[i]) bytes[i >> 3] |= (byte)(1 << (i & 7));
        return Convert.ToBase64String(bytes);
    }

    public static bool[] Decode(string? b64, int count)
    {
        var flags = new bool[count];
        if (string.IsNullOrEmpty(b64)) return flags;
        try
        {
            var bytes = Convert.FromBase64String(b64);
            for (int i = 0; i < count && (i >> 3) < bytes.Length; i++) flags[i] = (bytes[i >> 3] & (1 << (i & 7))) != 0;
        }
        catch (FormatException) { }
        return flags;
    }

    public static long ChunkLength(long fileSize, int chunkSize, int index) =>
        Math.Min(chunkSize, fileSize - (long)index * chunkSize);

    public static int ChunkCount(long fileSize, int chunkSize) => (int)((fileSize + chunkSize - 1) / chunkSize);
}

/// <summary>Async pause switch shared by the reader and all sender workers.</summary>
internal sealed class PauseGate
{
    private TaskCompletionSource? _tcs;
    public bool IsPaused => Volatile.Read(ref _tcs) != null;
    public void Pause() => Interlocked.CompareExchange(ref _tcs, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), null);
    public void Resume() => Interlocked.Exchange(ref _tcs, null)?.TrySetResult();
    public Task WaitAsync(CancellationToken ct) => Volatile.Read(ref _tcs) is { } t ? t.Task.WaitAsync(ct) : Task.CompletedTask;
}
