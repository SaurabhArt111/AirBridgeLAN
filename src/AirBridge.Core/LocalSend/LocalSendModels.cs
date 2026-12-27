using System.Text.Json;
using System.Text.Json.Serialization;

namespace AirBridge.Core.LocalSend;

/// <summary>Device description, used in announcements and in every request (LocalSend protocol v2).</summary>
internal sealed class LsInfo
{
    public string? Alias { get; set; }
    public string? Version { get; set; }
    public string? DeviceModel { get; set; }
    public string? DeviceType { get; set; }
    public string? Fingerprint { get; set; }
    public int Port { get; set; }
    public string? Protocol { get; set; }
    public bool Download { get; set; }
    public bool? Announce { get; set; }
}

internal sealed class LsMetadata { public string? Modified { get; set; } public string? Accessed { get; set; } }

internal sealed class LsFile
{
    public string? Id { get; set; }
    public string? FileName { get; set; }
    public long Size { get; set; }
    public string? FileType { get; set; }
    public string? Sha256 { get; set; }
    /// <summary>For a message: the text itself.</summary>
    public string? Preview { get; set; }
    public LsMetadata? Metadata { get; set; }
}

internal sealed class LsPrepareRequest { public LsInfo? Info { get; set; } public Dictionary<string, LsFile>? Files { get; set; } }
internal sealed class LsPrepareResponse { public string? SessionId { get; set; } public Dictionary<string, string>? Files { get; set; } }

internal static class Ls
{
    public const string Base = "/api/localsend/v2/";
    public const string ProtocolVersion = "2.1";
    public const int MaxFiles = 50_000;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static T Parse<T>(ReadOnlySpan<byte> data) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(data, Json) ?? throw new HttpProblem(400, "Invalid body"); }
        catch (JsonException) { throw new HttpProblem(400, "Invalid body"); }
    }

    public static string Clean(string? s, int max, string fallback)
    {
        s = new string((s ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return s.Length == 0 ? fallback : s.Length <= max ? s : s[..max];
    }

    /// <summary>iPhones put pictures and videos into Photos when the type is right.</summary>
    public static string MimeOf(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg", ".png" => "image/png", ".gif" => "image/gif", ".webp" => "image/webp", ".heic" => "image/heic", ".bmp" => "image/bmp", ".svg" => "image/svg+xml",
        ".mp4" or ".m4v" => "video/mp4", ".mov" => "video/quicktime", ".mkv" => "video/x-matroska", ".webm" => "video/webm", ".avi" => "video/x-msvideo",
        ".mp3" => "audio/mpeg", ".m4a" => "audio/mp4", ".wav" => "audio/wav", ".flac" => "audio/flac", ".ogg" => "audio/ogg",
        ".pdf" => "application/pdf", ".txt" => "text/plain", ".zip" => "application/zip", ".apk" => "application/vnd.android.package-archive", ".json" => "application/json",
        _ => "application/octet-stream",
    };
}
