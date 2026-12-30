using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AirBridge.Core.Network;

/// <summary>
/// App and elevated helper talk in single-line JSON over a private named pipe. The app can only ask for the few things listed here;
/// there is no "run this command" or "write this file" request, so taking over the unelevated app does not hand out admin rights.
/// </summary>
public sealed class HelperRequest
{
    /// <summary>activate | revert | recover | menu | firewall | legacy | legacy-delete | exit</summary>
    public string Cmd { get; set; } = "";
    public NetworkActivationOptions? Options { get; set; }
    public string? Reason { get; set; }
    /// <summary>menu, firewall: add (true) or remove (false) the right-click entry, or the lasting firewall rules.</summary>
    public bool Add { get; set; }
}

public sealed class HelperEvent
{
    /// <summary>state | audit | result</summary>
    public string Ev { get; set; } = "";
    public TransferModeState State { get; set; }
    public RecoveryState? Recovery { get; set; }
    public AuditEntry? Entry { get; set; }
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public ActivationResult? Activation { get; set; }
    public string? Text { get; set; }
    public LegacyData? Legacy { get; set; }
}

/// <summary>What AirBridge 1.0/1.1 kept in its administrators-only folder.</summary>
public sealed class LegacyData
{
    public string? Settings { get; set; }
    public byte[]? DevicePfx { get; set; }
    public byte[]? Database { get; set; }
    public string? DatabaseKey { get; set; }
}

/// <summary>Written by the helper when it had to clean up without the app.</summary>
public sealed class HelperReport
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public List<AuditEntry> Entries { get; set; } = new();
}

/// <summary>One JSON object per line, both ways, with a hard size limit.</summary>
internal sealed class HelperPipe
{
    private const int MaxLine = 200 * 1024 * 1024;      // only "legacy" (an old database) comes near this
    public static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly Stream _s;
    private readonly int _maxRead;
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly byte[] _buf = new byte[16384];
    private int _pos, _len;

    public HelperPipe(Stream s, bool fromApp) { _s = s; _maxRead = fromApp ? 64 * 1024 : MaxLine; }

    public async Task SendAsync<T>(T message, CancellationToken ct = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        var line = new byte[json.Length + 1];
        json.CopyTo(line, 0);
        line[^1] = (byte)'\n';                           // the serializer escapes line breaks inside strings
        await _write.WaitAsync(ct).ConfigureAwait(false);
        try { await _s.WriteAsync(line, ct).ConfigureAwait(false); await _s.FlushAsync(ct).ConfigureAwait(false); }
        finally { _write.Release(); }
    }

    /// <summary>Null when the other side closed the pipe.</summary>
    public async Task<T?> ReceiveAsync<T>(CancellationToken ct) where T : class
    {
        using var line = new MemoryStream();
        while (true)
        {
            if (_pos == _len)
            {
                _pos = 0;
                try { _len = await _s.ReadAsync(_buf, ct).ConfigureAwait(false); }
                catch (IOException) { _len = 0; }
                if (_len == 0) return null;
            }
            int nl = Array.IndexOf(_buf, (byte)'\n', _pos, _len - _pos);
            int end = nl < 0 ? _len : nl;
            line.Write(_buf, _pos, end - _pos);
            _pos = nl < 0 ? _len : nl + 1;
            if (line.Length > _maxRead) throw new InvalidDataException("Message too long.");
            if (nl >= 0) return JsonSerializer.Deserialize<T>(Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length), Json);
        }
    }
}
