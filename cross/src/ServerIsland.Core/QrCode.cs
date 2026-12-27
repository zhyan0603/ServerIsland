using System.Text;

namespace ServerIsland.Core;

/// 轻量纯 C# 二维码编码器（ISO/IEC 18004，Byte 模式，纠错等级 M，版本 1–12，最多支持 287 UTF-8 字节）。
/// 用于微信龙虾 Bot 扫码绑定；零第三方依赖，在 Windows / Linux / 离屏预览下表现一致。
public static class QrCode
{
    readonly record struct VersionSpec(int Version, int DataCodewords, int EcPerBlock, int Group1Blocks, int Group1Data, int Group2Blocks, int Group2Data, int[] Align);

    static readonly VersionSpec[] Specs =
    [
        new(1,  16,  10, 1, 16, 0, 0, []),
        new(2,  28,  16, 1, 28, 0, 0, [6, 18]),
        new(3,  44,  26, 1, 44, 0, 0, [6, 22]),
        new(4,  64,  18, 2, 32, 0, 0, [6, 26]),
        new(5,  86,  24, 2, 43, 0, 0, [6, 30]),
        new(6,  108, 16, 4, 27, 0, 0, [6, 34]),
        new(7,  124, 18, 4, 31, 0, 0, [6, 22, 38]),
        new(8,  154, 22, 2, 38, 2, 39, [6, 24, 42]),
        new(9,  182, 22, 3, 36, 2, 37, [6, 26, 46]),
        new(10, 216, 26, 4, 43, 1, 44, [6, 28, 50]),
        new(11, 254, 30, 1, 50, 4, 51, [6, 30, 54]),
        new(12, 290, 22, 6, 36, 2, 37, [6, 32, 58]),
    ];

    /// 把文本编码为布尔矩阵（true = 黑格），不含静区（绘制时四周留 4 格白边）。超长或空串返回 null。
    public static bool[,]? Encode(string content)
    {
        if (string.IsNullOrEmpty(content)) return null;
        var bytes = Encoding.UTF8.GetBytes(content);
        VersionSpec? chosen = null;
        foreach (var sp in Specs)
        {
            int ccBits = sp.Version <= 9 ? 8 : 16;
            if (4 + ccBits + bytes.Length * 8 <= sp.DataCodewords * 8) { chosen = sp; break; }
        }
        if (chosen is not { } spec) return null;

        // 1. 组装数据位流：模式(0100) + 字节数 + 数据 + 终止符 + 字节对齐 + 填充字节(0xEC, 0x11)
        var bits = new List<int>(spec.DataCodewords * 8);
        void AppendBits(int value, int count)
        {
            for (int i = count - 1; i >= 0; i--) bits.Add((value >> i) & 1);
        }
        AppendBits(0b0100, 4);
        AppendBits(bytes.Length, spec.Version <= 9 ? 8 : 16);
        foreach (var b in bytes) AppendBits(b, 8);
        int capBits = spec.DataCodewords * 8;
        AppendBits(0, Math.Min(4, capBits - bits.Count));
        while (bits.Count % 8 != 0) bits.Add(0);
        byte[] pad = [0xEC, 0x11];
        for (int p = 0; bits.Count < capBits; p++) AppendBits(pad[p & 1], 8);

        var dataBytes = new byte[spec.DataCodewords];
        for (int i = 0; i < dataBytes.Length; i++)
        {
            int v = 0;
            for (int b = 0; b < 8; b++) v = (v << 1) | bits[i * 8 + b];
            dataBytes[i] = (byte)v;
        }

        // 2. 分块生成 Reed-Solomon 纠错码并交错排布
        var dataBlocks = new List<byte[]>();
        var ecBlocks = new List<byte[]>();
        var gen = RsGenerator(spec.EcPerBlock);
        int offset = 0;
        void AddGroup(int count, int len)
        {
            for (int i = 0; i < count; i++)
            {
                var blk = new byte[len];
                Array.Copy(dataBytes, offset, blk, 0, len);
                offset += len;
                dataBlocks.Add(blk);
                ecBlocks.Add(RsRemainder(blk, gen));
            }
        }
        AddGroup(spec.Group1Blocks, spec.Group1Data);
        AddGroup(spec.Group2Blocks, spec.Group2Data);

        var codewords = new List<byte>(spec.DataCodewords + (spec.Group1Blocks + spec.Group2Blocks) * spec.EcPerBlock);
        int maxData = Math.Max(spec.Group1Data, spec.Group2Data);
        for (int i = 0; i < maxData; i++)
            foreach (var blk in dataBlocks) if (i < blk.Length) codewords.Add(blk[i]);
        for (int i = 0; i < spec.EcPerBlock; i++)
            foreach (var blk in ecBlocks) codewords.Add(blk[i]);

        // 3. 绘制功能图形
        int size = 17 + 4 * spec.Version;
        var modules = new bool[size, size];
        var isFunction = new bool[size, size];
        void SetFn(int r, int c, bool dark)
        {
            if (r < 0 || c < 0 || r >= size || c >= size) return;
            modules[r, c] = dark;
            isFunction[r, c] = true;
        }

        void DrawFinder(int tr, int tc)
        {
            for (int dr = -1; dr <= 7; dr++)
                for (int dc = -1; dc <= 7; dc++)
                {
                    int dist = Math.Max(Math.Abs(dr - 3), Math.Abs(dc - 3));
                    bool dark = dr >= 0 && dr <= 6 && dc >= 0 && dc <= 6 && dist != 2;
                    SetFn(tr + dr, tc + dc, dark);
                }
        }
        DrawFinder(0, 0);
        DrawFinder(0, size - 7);
        DrawFinder(size - 7, 0);

        // 对齐图形（跳过与定位图形重叠的三个角）
        foreach (var ar in spec.Align)
            foreach (var ac in spec.Align)
            {
                if ((ar <= 8 && ac <= 8) || (ar <= 8 && ac >= size - 9) || (ar >= size - 9 && ac <= 8)) continue;
                for (int dr = -2; dr <= 2; dr++)
                    for (int dc = -2; dc <= 2; dc++)
                        SetFn(ar + dr, ac + dc, Math.Max(Math.Abs(dr), Math.Abs(dc)) != 1);
            }

        // 定时图形
        for (int i = 8; i < size - 8; i++)
        {
            if (!isFunction[6, i]) SetFn(6, i, (i & 1) == 0);
            if (!isFunction[i, 6]) SetFn(i, 6, (i & 1) == 0);
        }

        // 预留格式信息区域与固定黑点
        for (int i = 0; i < 9; i++)
        {
            if (!isFunction[8, i]) SetFn(8, i, false);
            if (!isFunction[i, 8]) SetFn(i, 8, false);
        }
        for (int i = 0; i < 8; i++)
        {
            SetFn(8, size - 1 - i, false);
            SetFn(size - 1 - i, 8, false);
        }
        SetFn(size - 8, 8, true);

        // 版本信息（Version 7 及以上）
        if (spec.Version >= 7)
        {
            int rem = spec.Version;
            for (int i = 0; i < 12; i++) rem = (rem << 1) ^ (((rem >> 11) & 1) * 0x1F25);
            int verBits = (spec.Version << 12) | rem;
            for (int i = 0; i < 18; i++)
            {
                bool dark = ((verBits >> i) & 1) != 0;
                int a = size - 11 + (i % 3);
                int b = i / 3;
                SetFn(a, b, dark);
                SetFn(b, a, dark);
            }
        }

        // 4. 之字形写入数据位
        int bitIdx = 0;
        int totalBits = codewords.Count * 8;
        bool up = true;
        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int step = 0; step < size; step++)
            {
                int r = up ? size - 1 - step : step;
                for (int dx = 0; dx < 2; dx++)
                {
                    int c = right - dx;
                    if (isFunction[r, c]) continue;
                    bool dark = bitIdx < totalBits && ((codewords[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                    modules[r, c] = dark;
                    bitIdx++;
                }
            }
            up = !up;
        }

        // 5. 选择惩罚分最低的掩码并写入格式信息
        bool[,]? best = null;
        int bestPenalty = int.MaxValue;
        for (int mask = 0; mask < 8; mask++)
        {
            var cand = (bool[,])modules.Clone();
            for (int r = 0; r < size; r++)
                for (int c = 0; c < size; c++)
                    if (!isFunction[r, c] && MaskBit(mask, r, c)) cand[r, c] = !cand[r, c];
            WriteFormat(cand, size, mask);
            int p = Penalty(cand, size);
            if (p < bestPenalty) { bestPenalty = p; best = cand; }
        }
        return best;
    }

    static bool MaskBit(int mask, int r, int c) => mask switch
    {
        0 => ((r + c) & 1) == 0,
        1 => (r & 1) == 0,
        2 => c % 3 == 0,
        3 => (r + c) % 3 == 0,
        4 => ((r / 2 + c / 3) & 1) == 0,
        5 => (r * c) % 2 + (r * c) % 3 == 0,
        6 => (((r * c) % 2 + (r * c) % 3) & 1) == 0,
        _ => (((r + c) % 2 + (r * c) % 3) & 1) == 0,
    };

    static void WriteFormat(bool[,] m, int size, int mask)
    {
        // EC Level M = 0b00
        int data = mask & 7;
        int rem = data;
        for (int i = 0; i < 10; i++) rem = (rem << 1) ^ (((rem >> 9) & 1) * 0x537);
        int bits = ((data << 10) | rem) ^ 0x5412;
        bool Bit(int idx) => ((bits >> idx) & 1) != 0;

        // 左上定位图形周围（bit 14 → bit 0）
        for (int i = 0; i <= 5; i++) m[8, i] = Bit(14 - i);
        m[8, 7] = Bit(8);
        m[8, 8] = Bit(7);
        m[7, 8] = Bit(6);
        for (int i = 0; i <= 5; i++) m[5 - i, 8] = Bit(5 - i);

        // 左下与右上副本
        for (int i = 0; i < 7; i++) m[size - 1 - i, 8] = Bit(14 - i);
        for (int i = 0; i < 8; i++) m[8, size - 8 + i] = Bit(7 - i);
    }

    static int Penalty(bool[,] m, int size)
    {
        int score = 0;
        // 规则 1：同色连续 ≥5 格
        for (int r = 0; r < size; r++)
        {
            int runR = 1, runC = 1;
            for (int c = 1; c < size; c++)
            {
                if (m[r, c] == m[r, c - 1]) runR++;
                else { if (runR >= 5) score += runR - 2; runR = 1; }
                if (m[c, r] == m[c - 1, r]) runC++;
                else { if (runC >= 5) score += runC - 2; runC = 1; }
            }
            if (runR >= 5) score += runR - 2;
            if (runC >= 5) score += runC - 2;
        }
        // 规则 2：2×2 同色块
        for (int r = 0; r < size - 1; r++)
            for (int c = 0; c < size - 1; c++)
                if (m[r, c] == m[r, c + 1] && m[r, c] == m[r + 1, c] && m[r, c] == m[r + 1, c + 1]) score += 3;
        // 规则 3：类似定位图的 1:1:3:1:1 模式
        static bool MatchFinderLike(bool[,] g, int r, int c, int dr, int dc)
        {
            bool b0 = g[r, c], b1 = g[r + dr, c + dc], b2 = g[r + 2 * dr, c + 2 * dc],
                 b3 = g[r + 3 * dr, c + 3 * dc], b4 = g[r + 4 * dr, c + 4 * dc],
                 b5 = g[r + 5 * dr, c + 5 * dc], b6 = g[r + 6 * dr, c + 6 * dc],
                 b7 = g[r + 7 * dr, c + 7 * dc], b8 = g[r + 8 * dr, c + 8 * dc],
                 b9 = g[r + 9 * dr, c + 9 * dc], b10 = g[r + 10 * dr, c + 10 * dc];
            return (b0 && !b1 && b2 && b3 && b4 && !b5 && b6 && !b7 && !b8 && !b9 && !b10)
                || (!b0 && !b1 && !b2 && !b3 && b4 && !b5 && b6 && b7 && b8 && !b9 && b10);
        }
        for (int r = 0; r < size; r++)
            for (int c = 0; c <= size - 11; c++)
            {
                if (MatchFinderLike(m, r, c, 0, 1)) score += 40;
                if (MatchFinderLike(m, c, r, 1, 0)) score += 40;
            }
        // 规则 4：黑格占比偏离 50%
        int dark = 0;
        for (int r = 0; r < size; r++)
            for (int c = 0; c < size; c++) if (m[r, c]) dark++;
        int k = Math.Abs(dark * 20 - size * size * 10) / (size * size);
        score += k * 10;
        return score;
    }

    static byte GfMul(byte x, byte y)
    {
        int z = 0;
        for (int i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return (byte)z;
    }

    static byte[] RsGenerator(int degree)
    {
        var result = new byte[degree];
        result[degree - 1] = 1;
        byte root = 1;
        for (int i = 0; i < degree; i++)
        {
            for (int j = 0; j < degree; j++)
            {
                result[j] = GfMul(result[j], root);
                if (j + 1 < degree) result[j] ^= result[j + 1];
            }
            root = GfMul(root, 0x02);
        }
        return result;
    }

    static byte[] RsRemainder(byte[] data, byte[] gen)
    {
        var rem = new byte[gen.Length];
        foreach (var b in data)
        {
            byte factor = (byte)(b ^ rem[0]);
            Array.Copy(rem, 1, rem, 0, rem.Length - 1);
            rem[^1] = 0;
            for (int i = 0; i < gen.Length; i++) rem[i] ^= GfMul(gen[i], factor);
        }
        return rem;
    }
}
