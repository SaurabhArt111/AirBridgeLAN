using System.Globalization;
using System.Net;
using System.Text;

namespace AirBridge.Core.LocalSend;

internal sealed class HttpProblem : Exception
{
    public int Status { get; }
    public HttpProblem(int status, string message) : base(message) => Status = status;
}

internal sealed class HttpRequestHead
{
    public string Method { get; init; } = "";
    public string Path { get; init; } = "";
    public Dictionary<string, string> Query { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public bool Chunked { get; init; }
    /// <summary>-1 = not stated.</summary>
    public long Length { get; init; } = -1;
    public bool KeepAlive { get; init; }
}

/// <summary>
/// Just enough HTTP/1.1 for the LocalSend protocol, on top of an already encrypted stream. Everything is bounded: header size,
/// body size and time. (http.sys would need an extra system-wide port reservation and certificate binding made as administrator.)
/// </summary>
internal sealed class HttpConnection
{
    private const int MaxHead = 16 * 1024;
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(60);

    private readonly Stream _s;
    private readonly byte[] _buf = new byte[256 * 1024];
    private int _pos, _len;
    private Task<int>? _reading;                              // a read started by WatchForHangUp and not consumed yet

    public HttpConnection(Stream s) => _s = s;

    // ------------------------------------------------------------------------------------ reading

    private async Task<bool> FillAsync(TimeSpan timeout, CancellationToken ct)
    {
        if (_pos == _len) _pos = _len = 0;
        else if (_len == _buf.Length) { Buffer.BlockCopy(_buf, _pos, _buf, 0, _len - _pos); _len -= _pos; _pos = 0; }
        if (_len == _buf.Length) throw new HttpProblem(431, "Header too large");
        int n;
        if (_reading is { } pending) { n = await pending.WaitAsync(timeout, ct).ConfigureAwait(false); _reading = null; }
        else
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            try { n = await _s.ReadAsync(_buf.AsMemory(_len), limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("The other device stopped sending."); }
        }
        _len += n;
        return n > 0;
    }

    /// <summary>
    /// Completes when the other side closes the connection while we make it wait (somebody has to click Accept).
    /// Data that arrives meanwhile is kept for the next request.
    /// </summary>
    public async Task WatchForHangUpAsync()
    {
        if (_pos != _len || _reading != null) return;
        _pos = _len = 0;
        _reading = _s.ReadAsync(_buf.AsMemory(0)).AsTask();
        bool gone;
        try { gone = await _reading.ConfigureAwait(false) == 0; } catch { gone = true; }
        if (!gone) await Task.Delay(Timeout.Infinite).ConfigureAwait(false);
    }

    /// <summary>Null when the connection was closed between requests.</summary>
    public async Task<HttpRequestHead?> ReadHeadAsync(CancellationToken ct)
    {
        int end, scanned = 0;
        while ((end = _buf.AsSpan(_pos + scanned, _len - _pos - scanned).IndexOf("\r\n\r\n"u8)) < 0)
        {
            if (_len - _pos > MaxHead) throw new HttpProblem(431, "Header too large");
            scanned = Math.Max(0, _len - _pos - 3);
            bool empty = _pos == _len;
            if (!await FillAsync(empty ? Idle : TimeSpan.FromSeconds(10), ct).ConfigureAwait(false))
                return empty ? null : throw new HttpProblem(400, "Incomplete request");
        }
        end += scanned;
        if (end > MaxHead) throw new HttpProblem(431, "Header too large");
        string text = Encoding.Latin1.GetString(_buf, _pos, end);
        _pos += end + 4;

        var lines = text.Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length != 3 || !first[2].StartsWith("HTTP/1.", StringComparison.Ordinal) || !first[1].StartsWith('/')) throw new HttpProblem(400, "Bad request line");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0 || line[colon - 1] is ' ' or '\t') throw new HttpProblem(400, "Bad header");
            if (!headers.TryAdd(line[..colon], line[(colon + 1)..].Trim())) headers[line[..colon]] += "," + line[(colon + 1)..].Trim();
        }

        bool chunked = false; long length = -1;
        if (headers.TryGetValue("Transfer-Encoding", out var te))
        {
            // Both framings at once is how request smuggling works: refuse.
            if (!te.Equals("chunked", StringComparison.OrdinalIgnoreCase) || headers.ContainsKey("Content-Length")) throw new HttpProblem(400, "Unsupported transfer encoding");
            chunked = true;
        }
        else if (headers.TryGetValue("Content-Length", out var cl) && (!long.TryParse(cl, NumberStyles.None, CultureInfo.InvariantCulture, out length) || length < 0))
            throw new HttpProblem(400, "Bad content length");

        int q = first[1].IndexOf('?');
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        if (q >= 0)
            foreach (var pair in first[1][(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries).Take(20))
            {
                int eq = pair.IndexOf('=');
                query[WebUtility.UrlDecode(eq < 0 ? pair : pair[..eq])] = eq < 0 ? "" : WebUtility.UrlDecode(pair[(eq + 1)..]);
            }

        headers.TryGetValue("Connection", out var conn);
        return new HttpRequestHead
        {
            Method = first[0], Path = q < 0 ? first[1] : first[1][..q], Query = query, Headers = headers, Chunked = chunked, Length = length,
            KeepAlive = first[2] == "HTTP/1.1" ? conn?.Contains("close", StringComparison.OrdinalIgnoreCase) != true : conn?.Contains("keep-alive", StringComparison.OrdinalIgnoreCase) == true,
        };
    }

    private async Task<string> ReadLineAsync(CancellationToken ct)
    {
        while (true)
        {
            int i = _buf.AsSpan(_pos, _len - _pos).IndexOf("\r\n"u8);
            if (i >= 0) { string s = Encoding.Latin1.GetString(_buf, _pos, i); _pos += i + 2; return s; }
            if (_len - _pos > 4096) throw new HttpProblem(400, "Line too long");
            if (!await FillAsync(Idle, ct).ConfigureAwait(false)) throw new EndOfStreamException("Connection closed.");
        }
    }

    /// <summary>Hands the request body to <paramref name="sink"/> piece by piece. Throws 413 as soon as it exceeds <paramref name="max"/>.</summary>
    public async Task ReadBodyAsync(HttpRequestHead head, long max, Func<ReadOnlyMemory<byte>, ValueTask> sink, CancellationToken ct)
    {
        if (head.Length > max) throw new HttpProblem(413, "Body too large");
        if (head.Headers.TryGetValue("Expect", out var expect) && expect.Equals("100-continue", StringComparison.OrdinalIgnoreCase))
        {
            await _s.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), ct).ConfigureAwait(false);
            await _s.FlushAsync(ct).ConfigureAwait(false);
        }
        if (!head.Chunked) { if (head.Length > 0) await CopyAsync(head.Length, sink, ct).ConfigureAwait(false); return; }

        long total = 0;
        while (true)
        {
            string size = await ReadLineAsync(ct).ConfigureAwait(false);
            int semi = size.IndexOf(';');
            if (!long.TryParse(semi < 0 ? size : size[..semi], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long n) || n < 0) throw new HttpProblem(400, "Bad chunk");
            if (n == 0) { while ((await ReadLineAsync(ct).ConfigureAwait(false)).Length > 0) { } return; }
            if ((total += n) > max || total < 0) throw new HttpProblem(413, "Body too large");
            await CopyAsync(n, sink, ct).ConfigureAwait(false);
            if ((await ReadLineAsync(ct).ConfigureAwait(false)).Length != 0) throw new HttpProblem(400, "Bad chunk");
        }
    }

    private async Task CopyAsync(long count, Func<ReadOnlyMemory<byte>, ValueTask> sink, CancellationToken ct)
    {
        while (count > 0)
        {
            if (_pos == _len && !await FillAsync(Idle, ct).ConfigureAwait(false)) throw new EndOfStreamException("Connection closed.");
            int n = (int)Math.Min(count, _len - _pos);
            await sink(_buf.AsMemory(_pos, n)).ConfigureAwait(false);
            _pos += n; count -= n;
        }
    }

    public async Task<byte[]> ReadSmallBodyAsync(HttpRequestHead head, int max, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await ReadBodyAsync(head, max, m => { ms.Write(m.Span); return ValueTask.CompletedTask; }, ct).ConfigureAwait(false);
        return ms.ToArray();
    }

    // ------------------------------------------------------------------------------------ writing

    /// <summary>The start of an answer whose body is written separately. A length of -1 = in chunks; the caller ends it with <see cref="ChunkedStream.FinishAsync"/>.</summary>
    public async Task<Stream> BeginAsync(string contentType, long length, string extraHeaders, CancellationToken ct)
    {
        await _s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: {contentType}\r\n{(length >= 0 ? $"Content-Length: {length}\r\n" : "Transfer-Encoding: chunked\r\n")}{extraHeaders}Connection: close\r\n\r\n"), ct).ConfigureAwait(false);
        return length >= 0 ? _s : new ChunkedStream(_s);
    }

    public async Task RespondAsync(int status, byte[]? json, bool keepAlive, CancellationToken ct)
    {
        string head = $"HTTP/1.1 {status} {Phrase(status)}\r\n" +
                      (json != null ? "Content-Type: application/json; charset=utf-8\r\n" : "") +
                      (status == 204 ? "" : $"Content-Length: {json?.Length ?? 0}\r\n") +
                      $"Connection: {(keepAlive ? "keep-alive" : "close")}\r\n\r\n";
        byte[] h = Encoding.ASCII.GetBytes(head), all = new byte[h.Length + (json?.Length ?? 0)];
        h.CopyTo(all, 0); json?.CopyTo(all, h.Length);
        await _s.WriteAsync(all, ct).ConfigureAwait(false);
        await _s.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string Phrase(int s) => s switch
    {
        200 => "OK", 204 => "No Content", 400 => "Bad Request", 401 => "Unauthorized", 403 => "Forbidden", 404 => "Not Found", 405 => "Method Not Allowed",
        409 => "Conflict", 413 => "Content Too Large", 422 => "Unprocessable Content", 429 => "Too Many Requests", 431 => "Request Header Fields Too Large", _ => "Error",
    };
}

/// <summary>
/// An answer of unknown length. If something goes wrong nothing more is written and the end mark is missing, so the browser reports a failed
/// download instead of keeping a damaged file.
/// </summary>
internal sealed class ChunkedStream : Stream
{
    private readonly Stream _s;
    private readonly byte[] _buf = new byte[128 * 1024 + 2];
    private int _len;
    private bool _broken;

    public ChunkedStream(Stream s) => _s = s;
    public void Break() => _broken = true;

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        if (_broken) return;
        while (data.Length > 0)
        {
            int n = Math.Min(data.Length, _buf.Length - 2 - _len);
            data[..n].CopyTo(_buf.AsMemory(_len)); _len += n; data = data[n..];
            if (_len == _buf.Length - 2) await SendAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task SendAsync(CancellationToken ct)
    {
        if (_len == 0) return;
        _buf[_len] = (byte)'\r'; _buf[_len + 1] = (byte)'\n';
        int n = _len; _len = 0;
        try
        {
            await _s.WriteAsync(Encoding.ASCII.GetBytes(n.ToString("x") + "\r\n"), ct).ConfigureAwait(false);
            await _s.WriteAsync(_buf.AsMemory(0, n + 2), ct).ConfigureAwait(false);
        }
        catch { _broken = true; throw; }
    }

    public async Task FinishAsync(CancellationToken ct)
    {
        await SendAsync(ct).ConfigureAwait(false);
        if (!_broken) await _s.WriteAsync("0\r\n\r\n"u8.ToArray(), ct).ConfigureAwait(false);
    }

    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
