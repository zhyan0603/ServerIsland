using System.Globalization;
using System.Text.RegularExpressions;

namespace ServerIsland.Core;

public static partial class AIUsage
{
    static readonly string[] PricingQualifiers =
    [
        "-preview", "-latest", "-beta", "-alpha", "-exp", "-experimental",
        "-xhigh", "-high", "-medium", "-low", "-minimal",
        "-tiered", "-thinking", "-reasoning", "-default",
    ];

    static string NormalizePricingKey(string raw)
    {
        var s = raw.Trim().ToLowerInvariant();
        int slash = s.LastIndexOf('/');
        if (slash >= 0 && slash + 1 < s.Length)
        {
            var tail = s[(slash + 1)..].Trim();
            if (tail.Length > 0) s = tail;
        }
        s = Regex.Replace(s, @"\[[^\]]+\]$", "");
        int colon = s.IndexOf(':');
        if (colon > 0)
        {
            var head = s[..colon].Trim();
            if (head.Length > 0) s = head;
        }
        s = Regex.Replace(s, @"[\s_().]+", "-");
        return Regex.Replace(s, @"-+", "-").Trim('-');
    }

    static string CompactLetterDigit(string s) => Regex.Replace(s, @"([a-z])-([0-9])", "$1$2");

    static (string Base, string? Date) StripDateSuffix(string s)
    {
        foreach (var pat in new[] { @"[-@](\d{8})$", @"[-@](20\d{2}(?:0[1-9]|1[0-2]))$", @"[-@]((?:2[0-9]|3[0-9])(?:0[1-9]|1[0-2]))$" })
        {
            var m = Regex.Match(s, pat);
            if (m.Success && m.Index > 0) return (s[..m.Index], m.Groups[1].Value);
        }
        return (s, null);
    }

    static (string Base, int Stripped) StripPricingQualifiers(string s)
    {
        var cur = s;
        int count = 0;
        while (true)
        {
            bool changed = false;
            foreach (var suffix in PricingQualifiers)
            {
                if (cur.EndsWith(suffix, StringComparison.Ordinal) && cur.Length > suffix.Length)
                {
                    cur = cur[..^suffix.Length];
                    count++;
                    changed = true;
                    break;
                }
            }
            if (!changed)
            {
                var d = StripDateSuffix(cur);
                if (d.Date != null && d.Base.Length > 0)
                {
                    cur = d.Base;
                    count++;
                    changed = true;
                }
            }
            if (!changed) break;
        }
        return (cur, count);
    }

    static bool PricesClose(ModelPrice a, ModelPrice b)
    {
        static bool Close(double x, double y) => Math.Abs(x - y) <= Math.Max(1e-9, Math.Max(Math.Abs(x), Math.Abs(y)) * 0.02);
        return Close(a.InputPerToken, b.InputPerToken) && Close(a.OutputPerToken, b.OutputPerToken);
    }

    public static ModelPrice? MatchModelPrice(string rawModel, IReadOnlyDictionary<string, ModelPrice>? prices)
    {
        if (prices == null || prices.Count == 0) return null;
        var raw = rawModel.Trim().ToLowerInvariant();
        if (raw.Length == 0 || raw == "unknown") return null;
        if (prices.TryGetValue(raw, out var exactRaw)) return exactRaw;
        int lastSlash = raw.LastIndexOf('/');
        if (lastSlash >= 0 && lastSlash + 1 < raw.Length && prices.TryGetValue(raw[(lastSlash + 1)..], out var exactTail))
            return exactTail;

        var qNorm = NormalizePricingKey(raw);
        if (qNorm.Length == 0) return null;

        // Tier 1: 规范化后精确匹配。
        var normMap = new Dictionary<string, ModelPrice>(StringComparer.Ordinal);
        foreach (var (k, v) in prices)
        {
            var nk = NormalizePricingKey(k);
            if (nk.Length > 0 && (!normMap.ContainsKey(nk) || k == nk)) normMap[nk] = v;
        }
        if (normMap.TryGetValue(qNorm, out var hit1)) return hit1;

        // Tier 2: 去日期后缀匹配（YYYYMMDD / YYYYMM / YYMM）；同模型多日期时取最新日期。
        var qNoDate = StripDateSuffix(qNorm).Base;
        if (normMap.TryGetValue(qNoDate, out var hit2a)) return hit2a;
        var dateMap = new Dictionary<string, (string Date, ModelPrice Price)>(StringComparer.Ordinal);
        foreach (var (k, v) in prices)
        {
            var nk = NormalizePricingKey(k);
            var d = StripDateSuffix(nk);
            if (d.Date == null || d.Base.Length == 0) continue;
            var padded = d.Date.Length == 4 ? "20" + d.Date + "00" : (d.Date.Length == 6 ? d.Date + "00" : d.Date);
            if (!dateMap.TryGetValue(d.Base, out var prev) || string.CompareOrdinal(padded, prev.Date) > 0)
                dateMap[d.Base] = (padded, v);
        }
        if (dateMap.TryGetValue(qNoDate, out var hit2b)) return hit2b.Price;

        // Tier 3: 去推理档位与发布阶段修饰后缀（绝不剥离 mini / nano / flash / pro / turbo / lite 等规格后缀）。
        var qBase = StripPricingQualifiers(qNoDate).Base;
        if (qBase.Length == 0) return null;
        if (normMap.TryGetValue(qBase, out var hit3a)) return hit3a;
        if (dateMap.TryGetValue(qBase, out var hit3b)) return hit3b.Price;

        var qualMap = new Dictionary<string, (int Stripped, string Date, ModelPrice Price, bool Conflict)>(StringComparer.Ordinal);
        var compactMap = new Dictionary<string, (int Stripped, string Date, ModelPrice Price, bool Conflict)>(StringComparer.Ordinal);
        static void InsertQual(Dictionary<string, (int Stripped, string Date, ModelPrice Price, bool Conflict)> map,
                               string key, int stripped, string date, ModelPrice price)
        {
            if (map.TryGetValue(key, out var prev))
            {
                if (stripped < prev.Stripped || (stripped == prev.Stripped && string.CompareOrdinal(date, prev.Date) > 0))
                    map[key] = (stripped, date, price, false);
                else if (stripped == prev.Stripped && date == prev.Date && !PricesClose(prev.Price, price))
                    map[key] = (prev.Stripped, prev.Date, prev.Price, true);
            }
            else map[key] = (stripped, date, price, false);
        }
        foreach (var (k, v) in prices)
        {
            var nk = NormalizePricingKey(k);
            var d = StripDateSuffix(nk);
            var paddedDate = d.Date == null ? "" : (d.Date.Length == 4 ? "20" + d.Date + "00" : (d.Date.Length == 6 ? d.Date + "00" : d.Date));
            var q = StripPricingQualifiers(d.Base);
            if (q.Base.Length == 0) continue;
            int totalStripped = q.Stripped + (d.Date == null ? 0 : 1);
            InsertQual(qualMap, q.Base, totalStripped, paddedDate, v);
            InsertQual(compactMap, CompactLetterDigit(q.Base), totalStripped, paddedDate, v);
        }
        if (qualMap.TryGetValue(qBase, out var hit3c) && !hit3c.Conflict) return hit3c.Price;
        var qCompact = CompactLetterDigit(qBase);
        if (compactMap.TryGetValue(qCompact, out var hit3d) && !hit3d.Conflict) return hit3d.Price;
        return null;
    }
}
