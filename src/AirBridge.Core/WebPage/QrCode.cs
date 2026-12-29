using System.Text;

namespace AirBridge.Core.WebPage;

/// <summary>QR code (model 2, byte mode, error correction M, versions 1 to 6 = up to 106 characters). Enough for a web address.</summary>
public static class QrCode
{
    // Per version: data codewords, blocks, error correction codewords per block, position of the alignment pattern.
    private static readonly (int Data, int Blocks, int Ecc, int Align)[] Versions = { (16, 1, 10, 0), (28, 1, 16, 18), (44, 1, 26, 22), (64, 2, 18, 26), (86, 2, 24, 30), (108, 4, 16, 34) };

    /// <summary>[row, column], true = dark. Without the quiet zone (4 modules) that has to surround it.</summary>
    public static bool[,] Encode(string text)
    {
        byte[] data = Encoding.UTF8.GetBytes(text);
        int v = Array.FindIndex(Versions, x => x.Data >= data.Length + 2);
        if (v < 0) throw new ArgumentException("Text too long for a QR code.");
        var (capacity, blocks, ecc, align) = Versions[v];
        int size = 21 + 4 * v;

        // ---- data: mode 0100, length (8 bits), bytes, terminator, padding
        var code = new byte[capacity];
        int bit = 0;
        void Put(int value, int count) { for (int i = count - 1; i >= 0; i--, bit++) if ((value >> i & 1) != 0) code[bit >> 3] |= (byte)(0x80 >> (bit & 7)); }
        Put(4, 4); Put(data.Length, 8);
        foreach (byte b in data) Put(b, 8);
        for (int i = data.Length + 2, n = 0; i < capacity; i++, n++) code[i] = n % 2 == 0 ? (byte)0xEC : (byte)0x11;

        // ---- error correction, interleaved
        int per = capacity / blocks;
        // Version 5 and 6 with level M have equal blocks as well, so no special case is needed.
        var parts = Enumerable.Range(0, blocks).Select(b => code.AsSpan(b * per, per).ToArray()).ToArray();
        var checks = parts.Select(p => Remainder(p, ecc)).ToArray();
        var all = new List<byte>();
        for (int i = 0; i < per; i++) foreach (var p in parts) all.Add(p[i]);
        for (int i = 0; i < ecc; i++) foreach (var c in checks) all.Add(c[i]);

        // ---- fixed patterns
        var dark = new bool[size, size]; var fixedModule = new bool[size, size];
        void Set(int r, int c, bool on) { if (r >= 0 && c >= 0 && r < size && c < size) { dark[r, c] = on; fixedModule[r, c] = true; } }
        foreach (var (r0, c0) in new[] { (3, 3), (3, size - 4), (size - 4, 3) })
            for (int r = -4; r <= 4; r++) for (int c = -4; c <= 4; c++) { int d = Math.Max(Math.Abs(r), Math.Abs(c)); Set(r0 + r, c0 + c, d is not (2 or 4)); }
        for (int i = 8; i < size - 8; i++) { Set(6, i, i % 2 == 0); Set(i, 6, i % 2 == 0); }
        if (align > 0) for (int r = -2; r <= 2; r++) for (int c = -2; c <= 2; c++) Set(align + r, align + c, Math.Max(Math.Abs(r), Math.Abs(c)) != 1);
        void Format(int mask)
        {
            int f = 0 << 3 | mask, rem = f;                                // level M = 00
            for (int i = 0; i < 10; i++) rem = rem << 1 ^ (rem >> 9) * 0x537;
            int bits = (f << 10 | rem) ^ 0x5412;
            bool B(int i) => (bits >> i & 1) != 0;
            for (int i = 0; i <= 5; i++) Set(i, 8, B(i));
            Set(7, 8, B(6)); Set(8, 8, B(7)); Set(8, 7, B(8));
            for (int i = 9; i < 15; i++) Set(8, 14 - i, B(i));
            for (int i = 0; i < 8; i++) Set(8, size - 1 - i, B(i));
            for (int i = 8; i < 15; i++) Set(size - 15 + i, 8, B(i));
            Set(size - 8, 8, true);
        }
        Format(0);

        // ---- data in the zigzag of two columns, right to left
        int at = 0;
        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int step = 0; step < size; step++)
                for (int j = 0; j < 2; j++)
                {
                    int c = right - j, r = (right + 1 & 2) == 0 ? size - 1 - step : step;
                    if (fixedModule[r, c]) continue;
                    if (at < all.Count * 8) dark[r, c] = (all[at >> 3] >> 7 - (at & 7) & 1) != 0;
                    at++;
                }
        }

        // ---- the mask that is easiest to read
        void Mask(int m)
        {
            for (int r = 0; r < size; r++) for (int c = 0; c < size; c++)
                if (!fixedModule[r, c]) dark[r, c] ^= m switch
                {
                    0 => (r + c) % 2 == 0, 1 => r % 2 == 0, 2 => c % 3 == 0, 3 => (r + c) % 3 == 0, 4 => (r / 2 + c / 3) % 2 == 0,
                    5 => r * c % 2 + r * c % 3 == 0, 6 => (r * c % 2 + r * c % 3) % 2 == 0, _ => ((r + c) % 2 + r * c % 3) % 2 == 0,
                };
        }
        int best = 0, lowest = int.MaxValue;
        for (int m = 0; m < 8; m++) { Mask(m); Format(m); int p = Penalty(dark, size); if (p < lowest) { lowest = p; best = m; } Mask(m); }
        Mask(best); Format(best);
        return dark;
    }

    private static int Penalty(bool[,] d, int n)
    {
        int p = 0, on = 0;
        for (int i = 0; i < n; i++)
            foreach (bool byRow in new[] { true, false })
            {
                bool At(int j) => byRow ? d[i, j] : d[j, i];
                int run = 1;
                for (int j = 1; j <= n; j++) { if (j < n && At(j) == At(j - 1)) { run++; continue; } if (run >= 5) p += run - 2; run = 1; }
                // 1:1:3:1:1 with a light zone beside it looks like a corner.
                for (int j = 0; j + 7 <= n; j++)
                {
                    if (!(At(j) && !At(j + 1) && At(j + 2) && At(j + 3) && At(j + 4) && !At(j + 5) && At(j + 6))) continue;
                    if (Enumerable.Range(1, 4).All(k => j - k < 0 || !At(j - k)) || Enumerable.Range(7, 4).All(k => j + k >= n || !At(j + k))) p += 40;
                }
            }
        for (int r = 0; r < n; r++) for (int c = 0; c < n; c++)
        {
            if (d[r, c]) on++;
            if (r + 1 < n && c + 1 < n && d[r, c] == d[r, c + 1] && d[r, c] == d[r + 1, c] && d[r, c] == d[r + 1, c + 1]) p += 3;
        }
        return p + Math.Abs(on * 20 - n * n * 10) / (n * n) * 10;
    }

    // ------------------------------------------------------------------------------------ Reed-Solomon over GF(256)

    private static int Multiply(int a, int b)
    {
        int r = 0;
        for (; b > 0; b >>= 1) { if ((b & 1) != 0) r ^= a; a = a << 1 ^ (a >> 7) * 0x11D; }
        return r;
    }

    private static byte[] Remainder(byte[] data, int degree)
    {
        var gen = new byte[degree];                                         // leading coefficient 1 is implied
        gen[^1] = 1;
        for (int i = 0, root = 1; i < degree; i++, root = Multiply(root, 2))
            for (int j = 0; j < degree; j++) gen[j] = (byte)(Multiply(gen[j], root) ^ (j + 1 < degree ? gen[j + 1] : 0));
        var rem = new byte[degree];
        foreach (byte b in data)
        {
            int factor = b ^ rem[0];
            Array.Copy(rem, 1, rem, 0, degree - 1); rem[^1] = 0;
            for (int i = 0; i < degree; i++) rem[i] ^= (byte)Multiply(gen[i], factor);
        }
        return rem;
    }
}
