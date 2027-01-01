using System.Buffers.Binary;
using System.Text;

namespace AirBridge.Core.QuickShare;

/// <summary>The small part of the Protocol Buffers wire format that Quick Share messages need.</summary>
internal sealed class PbWriter
{
    private readonly MemoryStream _s = new();

    private void Varint(ulong v)
    {
        while (v >= 0x80) { _s.WriteByte((byte)(v | 0x80)); v >>= 7; }
        _s.WriteByte((byte)v);
    }

    public PbWriter Int(int field, long value) { Varint((ulong)field << 3); Varint((ulong)value); return this; }
    public PbWriter Bytes(int field, ReadOnlySpan<byte> value) { Varint((ulong)field << 3 | 2); Varint((ulong)value.Length); _s.Write(value); return this; }
    public PbWriter Text(int field, string value) => Bytes(field, Encoding.UTF8.GetBytes(value));
    public PbWriter Message(int field, PbWriter value) => Bytes(field, value.ToArray());
    public byte[] ToArray() => _s.ToArray();
}

/// <summary>A parsed message. Throws <see cref="InvalidDataException"/> on anything malformed; the data comes from strangers.</summary>
internal sealed class PbMessage
{
    private readonly List<(int Field, ulong Number, ReadOnlyMemory<byte> Data, bool IsData)> _fields = new();

    public static PbMessage Parse(ReadOnlyMemory<byte> data)
    {
        var m = new PbMessage();
        int pos = 0;
        while (pos < data.Length)
        {
            if (m._fields.Count > 20_000) throw new InvalidDataException("Message has too many fields.");
            ulong key = Varint(data.Span, ref pos);
            int field = checked((int)(key >> 3 & 0x1FFFFFFF));
            if (field == 0) throw new InvalidDataException("Bad field.");
            switch (key & 7)
            {
                case 0: m._fields.Add((field, Varint(data.Span, ref pos), default, false)); break;
                case 1: Need(data, pos, 8); m._fields.Add((field, BinaryPrimitives.ReadUInt64LittleEndian(data.Span[pos..]), default, false)); pos += 8; break;
                case 5: Need(data, pos, 4); m._fields.Add((field, BinaryPrimitives.ReadUInt32LittleEndian(data.Span[pos..]), default, false)); pos += 4; break;
                case 2:
                    ulong n = Varint(data.Span, ref pos);
                    if (n > (ulong)(data.Length - pos)) throw new InvalidDataException("Bad length.");
                    m._fields.Add((field, 0, data.Slice(pos, (int)n), true)); pos += (int)n; break;
                default: throw new InvalidDataException("Bad wire type.");
            }
        }
        return m;
    }

    private static void Need(ReadOnlyMemory<byte> d, int pos, int n) { if (d.Length - pos < n) throw new InvalidDataException("Message is cut off."); }

    private static ulong Varint(ReadOnlySpan<byte> d, ref int pos)
    {
        ulong v = 0;
        for (int shift = 0; shift < 64; shift += 7)
        {
            if (pos >= d.Length) throw new InvalidDataException("Message is cut off.");
            byte b = d[pos++];
            v |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80) return v;
        }
        throw new InvalidDataException("Bad number.");
    }

    // Protobuf rule: the last one wins.
    public long Int(int field, long fallback = 0) { for (int i = _fields.Count - 1; i >= 0; i--) if (_fields[i].Field == field && !_fields[i].IsData) return (long)_fields[i].Number; return fallback; }
    /// <summary>A list of numbers, in either of its two spellings.</summary>
    public List<long> Ints(int field)
    {
        var r = new List<long>();
        foreach (var f in _fields.Where(f => f.Field == field))
            if (!f.IsData) r.Add((long)f.Number);
            else for (int at = 0; at < f.Data.Length;) r.Add((long)Varint(f.Data.Span, ref at));
        return r;
    }
    public ReadOnlyMemory<byte>? Data(int field) { for (int i = _fields.Count - 1; i >= 0; i--) if (_fields[i].Field == field && _fields[i].IsData) return _fields[i].Data; return null; }
    public byte[] Bytes(int field) => Data(field)?.ToArray() ?? Array.Empty<byte>();
    public string Text(int field) => Data(field) is { } d ? Encoding.UTF8.GetString(d.Span) : "";
    public PbMessage? Message(int field) => Data(field) is { } d ? Parse(d) : null;
    public IEnumerable<PbMessage> Messages(int field) => _fields.Where(f => f.Field == field && f.IsData).Select(f => Parse(f.Data));
}
