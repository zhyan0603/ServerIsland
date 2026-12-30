using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace ServerIsland.Core;

/// AI 工具的用量统计，给副屏与 AgentIsland 的"AI 用量"页面用（与 Mac 版 AIUsage.swift 对应）。
/// 优先只读读取 CC Switch 的本地数据库；未安装 CC Switch 或未经过代理的工具，自动只读回退到底层会话日志。
public static partial class AIUsage
{
    public static string DatabasePath => Path.Combine(AppPaths.Home, ".cc-switch", "cc-switch.db");

    public static bool Available => File.Exists(DatabasePath) || HasLocalAgentLogs(AppPaths.Home);

    /// 这些工具的 input_tokens 包含缓存部分，要扣掉才是"新输入"。
    static readonly string[] CacheInclusiveApps = ["codex", "gemini", "grokbuild"];
    static readonly string[] SessionSources = ["session_log", "codex_session", "gemini_session", "opencode_session"];

    static string FreshInput
    {
        get
        {
            var apps = string.Join(", ", CacheInclusiveApps.Select(a => $"'{a}'"));
            return "CASE WHEN input_token_semantics = 2 THEN input_tokens " +
                   $"WHEN app_type IN ({apps}) AND input_token_semantics = 1 AND input_tokens >= (cache_read_tokens + cache_creation_tokens) " +
                   "THEN input_tokens - cache_read_tokens - cache_creation_tokens " +
                   $"WHEN app_type IN ({apps}) AND input_token_semantics = 0 AND input_tokens >= cache_read_tokens " +
                   "THEN input_tokens - cache_read_tokens ELSE input_tokens END";
        }
    }

    static string RealTotal => $"(({FreshInput}) + output_tokens + cache_read_tokens + cache_creation_tokens)";

    public sealed record ModelPrice(double InputPerToken, double OutputPerToken, double CacheReadPerToken, double CacheWritePerToken)
    {
        public double CostFor(RemoteAgentBucket b) =>
            b.InputTokens * InputPerToken + b.OutputTokens * OutputPerToken + b.CacheReadTokens * CacheReadPerToken + b.CacheWriteTokens * CacheWritePerToken;
    }

    const string CanonicalAppSql =
        "(CASE WHEN l.app_type = 'claude-desktop' THEN 'claude' WHEN l.app_type = 'agy' THEN 'antigravity' ELSE l.app_type END)";

    /// 从本地会话日志导入的行，如果 10 分钟内有一条相同用量的代理请求，就是同一次调用，不重复计。
    static string EffectiveFilter
    {
        get
        {
            const string source = "COALESCE(l.data_source, 'proxy')";
            var sessions = string.Join(", ", SessionSources.Select(a => $"'{a}'"));
            const string sessionOnly = "'codex_session', 'gemini_session', 'opencode_session'";
            return $"""
                NOT ({source} IN ({sessions}) AND EXISTS (
                  SELECT 1 FROM proxy_request_logs p
                  WHERE COALESCE(p.data_source, 'proxy') = 'proxy' AND p.status_code >= 200 AND p.status_code < 300
                    AND p.app_type IN (l.app_type,
                      CASE WHEN l.app_type = 'claude' THEN 'claude-desktop'
                           WHEN l.app_type = 'antigravity' THEN 'agy'
                           WHEN l.app_type = 'agy' THEN 'antigravity'
                           ELSE l.app_type END)
                    AND p.input_tokens = l.input_tokens AND p.output_tokens = l.output_tokens AND p.cache_read_tokens = l.cache_read_tokens
                    AND (p.cache_creation_tokens = l.cache_creation_tokens
                         OR (l.cache_creation_tokens = 0 AND {source} IN ({sessionOnly}))
                         OR (p.cache_creation_tokens = 0 AND p.input_token_semantics = 0 AND {source} = 'codex_session'))
                    AND p.created_at BETWEEN l.created_at - 600 AND l.created_at + 600
                    AND (LOWER(p.model) = LOWER(l.model) OR p.model = 'unknown' OR l.model = 'unknown')))
                """;
        }
    }

    const string Streamed = "l.latency_ms > l.first_token_ms AND l.first_token_ms > 0 AND l.output_tokens > 0";

    static readonly object ReadLock = new();
    static (DateTime At, bool Detail, JsonObject? Value, Dictionary<string, ModelPrice>? Prices) _recent;
    public static JsonObject? SharedSnapshot(bool dashboard, bool force = false) =>
        SharedSnapshotWithPrices(dashboard, force).Snapshot;

    /// 一次获取共享快照与模型单价，避免相邻调用重复开库读取。
    public static (JsonObject? Snapshot, Dictionary<string, ModelPrice> Prices) SharedSnapshotWithPrices(bool dashboard = false, bool force = false)
    {
        lock (ReadLock)
        {
            var now = DateTime.Now;
            if (!force && (_recent.Detail || !dashboard) && now.Date == _recent.At.Date &&
                (now - _recent.At).TotalSeconds is >= 0 and < 30)
                return (_recent.Value?.DeepClone().AsObject(),
                    _recent.Prices != null ? new Dictionary<string, ModelPrice>(_recent.Prices, StringComparer.Ordinal) : []);
            var (value, prices) = SnapshotWithPrices(DatabasePath, AppPaths.Home, now, dashboard);
            _recent = (now, dashboard, value?.DeepClone().AsObject(), new Dictionary<string, ModelPrice>(prices, StringComparer.Ordinal));
            return (value, prices);
        }
    }

    public static JsonObject? Snapshot(DateTime? nowArg = null, bool dashboard = false) =>
        Snapshot(DatabasePath, AppPaths.Home, nowArg, dashboard);

    public static JsonObject? Snapshot(string dbPath, string? localHome, DateTime? nowArg = null, bool dashboard = false) =>
        SnapshotWithPrices(dbPath, localHome, nowArg, dashboard).Snapshot;

    static (JsonObject? Snapshot, Dictionary<string, ModelPrice> Prices) SnapshotWithPrices(string dbPath, string? localHome, DateTime? nowArg = null, bool dashboard = false)
    {
        var now = nowArg ?? DateTime.Now;
        var cc = CcSwitchSnapshot(dbPath, now, dashboard);
        var prices = cc?.Prices ?? (File.Exists(dbPath) ? ModelPrices(dbPath) : []);
        var excluded = new HashSet<string>(StringComparer.Ordinal);
        if (cc != null)
        {
            foreach (var p in cc.Value.ProxiedTools) excluded.Add(p);
            foreach (var (k, v) in cc.Value.Visibility)
                if (!v) excluded.Add(CanonicalTool(k));
        }
        if (localHome == null) return (cc?.Msg, prices);
        var direct = CollectLocalAgentBuckets(localHome, excluded, now, useCache: localHome == AppPaths.Home);
        if (direct.Count == 0) return (cc?.Msg, prices);
        var directSnap = RemoteSnapshot(direct, now, prices: prices);
        var merged = MergedSnapshot(cc?.Msg, [directSnap]);
        if (cc == null && merged != null) FillLocalFallbackSummary(merged, direct, now);
        return (merged, prices);
    }

    public static Dictionary<string, ModelPrice> ModelPrices(string? dbPath = null)
    {
        dbPath ??= DatabasePath;
        if (!File.Exists(dbPath)) return [];
        bool isDefault = dbPath == DatabasePath;
        string? fp = isDefault ? CcSwitchFingerprint(dbPath) : null;
        if (isDefault && fp != null)
        {
            lock (CacheLock)
                if (_priceCache is { } c && c.Key == fp && DateTime.Now - c.At < TimeSpan.FromMinutes(10))
                    return new Dictionary<string, ModelPrice>(c.Prices, StringComparer.Ordinal);
        }
        try
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2,
            }.ToString());
            db.Open();
            var prices = LoadModelPrices(db);
            if (isDefault && fp != null)
                lock (CacheLock) _priceCache = (fp, DateTime.Now, new Dictionary<string, ModelPrice>(prices, StringComparer.Ordinal));
            return prices;
        }
        catch { return []; }
    }

    static string PricingFingerprint(SqliteConnection db)
    {
        if (Rows(db, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='model_pricing'").Count == 0) return "";
        var cols = Rows(db, "PRAGMA table_info(model_pricing)")
            .Where(r => r.Length > 1).Select(r => r[1].ToLowerInvariant()).ToHashSet();
        var inCol = new[] { "input_cost_per_million", "input_price_per_million", "input_price", "input_cost" }.FirstOrDefault(cols.Contains);
        var outCol = new[] { "output_cost_per_million", "output_price_per_million", "output_price", "output_cost" }.FirstOrDefault(cols.Contains);
        if (inCol != null && outCol != null)
            return string.Join(":", Rows(db, $"SELECT COUNT(*), COALESCE(ROUND(SUM(CAST({inCol} AS REAL) + CAST({outCol} AS REAL)), 4), 0) FROM model_pricing").FirstOrDefault() ?? []);
        return string.Join(":", Rows(db, "SELECT COUNT(*) FROM model_pricing").FirstOrDefault() ?? []);
    }

    static string? CcSwitchFingerprint(string dbPath)
    {
        try
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1,
            }.ToString());
            db.Open();
            var logFp = string.Join("|", Rows(db, "SELECT COUNT(*), COALESCE(MAX(rowid), 0) FROM proxy_request_logs").FirstOrDefault() ?? []);
            return logFp + "|" + PricingFingerprint(db);
        }
        catch { return null; }
    }

    public static string CanonicalTool(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "claude-desktop" => "claude",
        "agy" => "antigravity",
        "deepseek-harness" or "deepseek_harness" => "dsh",
        var s => s,
    };

    public static string CanonicalModelName(string raw)
    {
        var s = raw.Trim();
        if (s.Length == 0 || s.Equals("unknown", StringComparison.OrdinalIgnoreCase)) return "";
        int slash = s.LastIndexOf('/');
        if (slash >= 0 && slash + 1 < s.Length)
        {
            var tail = s[(slash + 1)..].Trim();
            if (tail.Length > 0) s = tail;
        }
        return s;
    }

    sealed class ModelStats
    {
        public int Calls;
        public int Err;
        public long Tokens;
        public double Cost;
        public long Covered;
        public bool CostKnown;
        public bool CostMismatch;
        public long InTok;
        public long OutTok;
        public long CrTok;
        public long CwTok;
        public double TtftSum;
        public int TtftCount;
        public double TpsOutSum;
        public double TpsDurSum;
        public double TpsWeighted;
        public int TpsWeight;
        public long[]? Days;
        public long[]? Hours;

        public void AddSerialized(JsonObject entry)
        {
            int ecCalls = entry["calls"]?.GetValue<int>() ?? 0;
            Calls += ecCalls;
            Err += entry["err"]?.GetValue<int>() ?? 0;
            Tokens += entry["tokens"]?.GetValue<long>() ?? 0;
            if (entry["cost"] is { } cNode)
            {
                Cost += cNode.GetValue<double>();
                Covered += entry["covered"]?.GetValue<long>() ?? entry["tokens"]?.GetValue<long>() ?? 0;
                CostKnown = true;
            }
            if (entry["mix"] is JsonArray m && m.Count == 4)
            {
                InTok += m[0]?.GetValue<long>() ?? 0;
                OutTok += m[1]?.GetValue<long>() ?? 0;
                CrTok += m[2]?.GetValue<long>() ?? 0;
                CwTok += m[3]?.GetValue<long>() ?? 0;
            }
            int wt = Math.Max(1, ecCalls);
            int tt = entry["ttft"]?.GetValue<int>() ?? 0;
            if (tt > 0) { TtftSum += tt * wt; TtftCount += wt; }
            int sp = entry["tps"]?.GetValue<int>() ?? 0;
            if (sp > 0) { TpsWeighted += sp * wt; TpsWeight += wt; }
            if (entry["days"] is JsonArray ds && ds.Count == 7)
            {
                Days ??= new long[7];
                for (int i = 0; i < 7; i++) Days[i] += ds[i]?.GetValue<long>() ?? 0;
            }
            if (entry["hours"] is JsonArray hs && hs.Count == 24)
            {
                Hours ??= new long[24];
                for (int i = 0; i < 24; i++) Hours[i] += hs[i]?.GetValue<long>() ?? 0;
            }
        }

        public void AddBucket(RemoteAgentBucket b, long total, double? matchedCost, int dayIdx, int? todayHour)
        {
            Calls += b.Calls;
            Tokens += total;
            InTok += b.InputTokens; OutTok += b.OutputTokens; CrTok += b.CacheReadTokens; CwTok += b.CacheWriteTokens;
            if (matchedCost is { } mc)
            {
                Cost += mc;
                Covered += total;
                if (!CostMismatch) CostKnown = true;
            }
            else
            {
                CostMismatch = true;
                CostKnown = false;
            }
            Days ??= new long[7];
            Days[dayIdx] += total;
            if (todayHour is { } hr)
            {
                Hours ??= new long[24];
                Hours[hr] += total;
            }
        }

        public (double Out, double Dur) AddProxyCols(string[] cols, int offset)
        {
            Calls += (int)Num(cols[offset]);
            Err += (int)Num(cols[offset + 1]);
            Tokens += (long)Num(cols[offset + 2]);
            InTok += (long)Num(cols[offset + 3]);
            OutTok += (long)Num(cols[offset + 4]);
            CrTok += (long)Num(cols[offset + 5]);
            CwTok += (long)Num(cols[offset + 6]);
            TtftSum += Num(cols[offset + 7]);
            TtftCount += (int)Num(cols[offset + 8]);
            double sout = Num(cols[offset + 9]);
            double sdur = Num(cols[offset + 10]);
            TpsOutSum += sout;
            TpsDurSum += sdur;
            Cost += Num(cols[offset + 11]);
            CostKnown = true;
            return (sout, sdur);
        }
    }

    static void AccumulateModels(Dictionary<string, ModelStats> dst, JsonArray? entries)
    {
        foreach (var entry in (entries ?? []).OfType<JsonObject>())
        {
            var name = CanonicalModelName(entry["model"]?.GetValue<string>() ?? "");
            if (!dst.TryGetValue(name, out var cur)) dst[name] = cur = new ModelStats();
            cur.AddSerialized(entry);
        }
    }

    static JsonArray SerializeModels(Dictionary<string, ModelStats> dict,
        IReadOnlyDictionary<string, long[]>? daysMap = null,
        IReadOnlyDictionary<string, long[]>? hoursMap = null,
        bool ensureHours = false) =>
        new(dict.OrderByDescending(kv => kv.Value.Tokens).ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv =>
            {
                var s = kv.Value;
                var o = new JsonObject { ["model"] = kv.Key, ["calls"] = s.Calls, ["tokens"] = s.Tokens };
                if (s.Covered > 0) o["covered"] = s.Covered;
                if (s.CostKnown) o["cost"] = Math.Round(s.Cost * 1000) / 1000;
                if (s.Err > 0) o["err"] = s.Err;
                bool hasMix = s.InTok > 0 || s.OutTok > 0 || s.CrTok > 0 || s.CwTok > 0;
                if (hasMix)
                {
                    o["mix"] = new JsonArray(s.InTok, s.OutTok, s.CrTok, s.CwTok);
                    long cacheable = s.InTok + s.CrTok + s.CwTok;
                    if (cacheable > 0) o["cache"] = (int)Math.Round(s.CrTok * 1000.0 / cacheable);
                }
                int ttft = s.TtftCount > 0 ? (int)Math.Round(s.TtftSum / s.TtftCount) : 0;
                if (ttft > 0) o["ttft"] = ttft;
                int tps = s.TpsDurSum > 0 ? (int)Math.Round(s.TpsOutSum * 1000 / s.TpsDurSum)
                    : (s.TpsWeight > 0 ? (int)Math.Round(s.TpsWeighted / s.TpsWeight) : 0);
                if (tps > 0) o["tps"] = tps;
                var d = s.Days ?? daysMap?.GetValueOrDefault(kv.Key);
                if (d != null) o["days"] = new JsonArray(d.Select(x => (JsonNode)x).ToArray());
                var h = s.Hours ?? hoursMap?.GetValueOrDefault(kv.Key) ?? (ensureHours ? new long[24] : null);
                if (h != null) o["hours"] = new JsonArray(h.Select(x => (JsonNode)x).ToArray());
                return (JsonNode)o;
            }).ToArray());

    static (JsonObject Msg, HashSet<string> ProxiedTools, Dictionary<string, bool> Visibility, Dictionary<string, ModelPrice> Prices)? CcSwitchSnapshot(
        string dbPath, DateTime now, bool dashboard)
    {
        if (!File.Exists(dbPath)) return null;
        try
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2,
            }.ToString());
            db.Open();
            // CC Switch 写入新请求时，模型表和总数仍需来自同一批记录。
            using var transaction = dashboard ? db.BeginTransaction(deferred: true) : null;
            var visibility = VisibleApps(dbPath);
            var visibilityKey = VisibilityKey(visibility);
            bool isDefault = dbPath == DatabasePath;
            var logFp = string.Join("|", Rows(db, "SELECT COUNT(*), COALESCE(MAX(rowid), 0) FROM proxy_request_logs").FirstOrDefault() ?? []);
            var pricingFp = PricingFingerprint(db);
            // _priceCache 使用与 ModelPrices() 一致的 2 段指纹，避免命中失效。
            var priceKey = logFp + "|" + pricingFp;
            var fingerprint = priceKey + "|" + now.Date.Ticks + "|" + visibilityKey;
            if (isDefault)
            {
                lock (CacheLock)
                    if (Cache.TryGetValue(dashboard, out var c) && c.Key == fingerprint && now - c.At < TimeSpan.FromMinutes(10))
                        return ((JsonObject)c.Msg.DeepClone(), [.. c.Proxied], visibility, new Dictionary<string, ModelPrice>(c.Prices, StringComparer.Ordinal));
            }
            var todayDate = now.Date;
            var weekStartDate = todayDate.AddDays(-6);
            var monthStartDate = todayDate.AddDays(-29);
            var todayStart = new DateTimeOffset(todayDate).ToUnixTimeSeconds();
            var weekStart = new DateTimeOffset(weekStartDate).ToUnixTimeSeconds();
            var monthStart = new DateTimeOffset(monthStartDate).ToUnixTimeSeconds();
            var end = new DateTimeOffset(now).ToUnixTimeSeconds();
            var filter = EffectiveFilter;
            var real = RealTotal;

            double[] Aggregate(long start)
            {
                var sql = $"""
                    SELECT COUNT(*),
                      COALESCE(SUM(CASE WHEN l.status_code >= 200 AND l.status_code < 300 THEN 1 ELSE 0 END), 0),
                      COALESCE(SUM(CASE WHEN l.status_code >= 400 THEN 1 ELSE 0 END), 0),
                      COALESCE(SUM({real}), 0), COALESCE(SUM({FreshInput}), 0), COALESCE(SUM(l.output_tokens), 0),
                      COALESCE(SUM(l.cache_read_tokens), 0), COALESCE(SUM(l.cache_creation_tokens), 0),
                      COALESCE(SUM(CAST(l.total_cost_usd AS REAL)), 0),
                      COALESCE(AVG(CASE WHEN l.first_token_ms > 0 THEN l.first_token_ms END), 0)
                    FROM proxy_request_logs l WHERE l.created_at >= {start} AND l.created_at <= {end} AND {filter}
                    """;
                return Rows(db, sql).FirstOrDefault()?.Select(Num).ToArray() ?? new double[10];
            }
            var today = Aggregate(todayStart);
            var month = Aggregate(monthStart);
            if (today.Length != 10 || month.Length != 10) return null;
            var week = Aggregate(weekStart);

            var dayIndexMap = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < 7; i++)
                dayIndexMap[weekStartDate.AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)] = i;

            const string rawModelSql = "CASE WHEN LOWER(TRIM(l.model)) = 'unknown' THEN '' ELSE COALESCE(TRIM(l.model), '') END";
            var daily = new JsonArray();
            var modelDays = new Dictionary<string, long[]>(StringComparer.Ordinal);
            var toolModelDays = new Dictionary<string, Dictionary<string, long[]>>(StringComparer.Ordinal);
            var modelHours = new Dictionary<string, long[]>(StringComparer.Ordinal);
            var toolModelHours = new Dictionary<string, Dictionary<string, long[]>>(StringComparer.Ordinal);
            if (dashboard)
            {
                foreach (var r in Rows(db, $"SELECT {CanonicalAppSql}, {rawModelSql}, date(l.created_at, 'unixepoch', 'localtime'), SUM({real}), COUNT(*), SUM(CAST(l.total_cost_usd AS REAL)) FROM proxy_request_logs l WHERE l.created_at >= {weekStart} AND l.created_at <= {end} AND {filter} GROUP BY 1, 2, 3"))
                {
                    if (r.Length < 4 || !dayIndexMap.TryGetValue(r[2], out var dIdx)) continue;
                    var m = CanonicalModelName(r[1]);
                    if (r.Length >= 6) daily.Add(new JsonObject {
                        ["day"] = dIdx, ["app"] = r[0], ["model"] = m, ["tokens"] = (long)Num(r[3]),
                        ["calls"] = (int)Num(r[4]), ["cost"] = r[5].Length > 0 ? Num(r[5]) : null
                    });
                    long val = (long)Num(r[3]);
                    if (!modelDays.TryGetValue(m, out var md)) modelDays[m] = md = new long[7];
                    md[dIdx] += val;
                    if (!toolModelDays.TryGetValue(r[0], out var tm)) toolModelDays[r[0]] = tm = new Dictionary<string, long[]>(StringComparer.Ordinal);
                    if (!tm.TryGetValue(m, out var tmd)) tm[m] = tmd = new long[7];
                    tmd[dIdx] += val;
                }
                foreach (var r in Rows(db, $"SELECT {CanonicalAppSql}, {rawModelSql}, (l.created_at - {todayStart}) / 3600, SUM({real}) FROM proxy_request_logs l WHERE l.created_at >= {todayStart} AND l.created_at <= {end} AND {filter} GROUP BY 1, 2, 3"))
                {
                    if (r.Length < 4 || !int.TryParse(r[2], out var hr) || hr is < 0 or >= 24) continue;
                    var m = CanonicalModelName(r[1]);
                    long val = (long)Num(r[3]);
                    if (!modelHours.TryGetValue(m, out var mh)) modelHours[m] = mh = new long[24];
                    mh[hr] += val;
                    if (!toolModelHours.TryGetValue(r[0], out var tm)) toolModelHours[r[0]] = tm = new Dictionary<string, long[]>(StringComparer.Ordinal);
                    if (!tm.TryGetValue(m, out var tmh)) tm[m] = tmh = new long[24];
                    tmh[hr] += val;
                }
            }

            (JsonArray Models, int Tps) ModelBreakdown(long start)
            {
                var ms = Rows(db, $"""
                    SELECT {rawModelSql},
                      COUNT(*),
                      COALESCE(SUM(CASE WHEN l.status_code >= 400 THEN 1 ELSE 0 END), 0),
                      COALESCE(SUM({real}), 0),
                      COALESCE(SUM({FreshInput}), 0),
                      COALESCE(SUM(l.output_tokens), 0),
                      COALESCE(SUM(l.cache_read_tokens), 0),
                      COALESCE(SUM(l.cache_creation_tokens), 0),
                      COALESCE(SUM(CASE WHEN l.first_token_ms > 0 THEN l.first_token_ms ELSE 0 END), 0),
                      COALESCE(SUM(CASE WHEN l.first_token_ms > 0 THEN 1 ELSE 0 END), 0),
                      COALESCE(SUM(CASE WHEN {Streamed} THEN l.output_tokens ELSE 0 END), 0),
                      COALESCE(SUM(CASE WHEN {Streamed} THEN l.latency_ms - l.first_token_ms ELSE 0 END), 0),
                      COALESCE(SUM(CAST(l.total_cost_usd AS REAL)), 0)
                    FROM proxy_request_logs l WHERE l.created_at >= {start} AND l.created_at <= {end} AND {filter}
                    GROUP BY 1 ORDER BY 4 DESC, 1
                    """);
                var stats = new Dictionary<string, ModelStats>(StringComparer.Ordinal);
                double totalOut = 0, totalDur = 0;
                foreach (var r in ms)
                {
                    if (r.Length < 13) continue;
                    var name = CanonicalModelName(r[0]);
                    if (!stats.TryGetValue(name, out var cur)) stats[name] = cur = new ModelStats();
                    var (sout, sdur) = cur.AddProxyCols(r, 1);
                    totalOut += sout;
                    totalDur += sdur;
                }
                int tps = totalDur > 0 ? (int)Math.Round(totalOut * 1000 / totalDur) : 0;
                return (SerializeModels(stats, modelDays, modelHours), tps);
            }

            var hours = new double[24];
            foreach (var r in Rows(db, $"SELECT (l.created_at - {todayStart}) / 3600, SUM({real}) FROM proxy_request_logs l WHERE l.created_at >= {todayStart} AND l.created_at <= {end} AND {filter} GROUP BY 1"))
                if (int.TryParse(r[0], out var h) && h is >= 0 and < 24) hours[h] = Num(r[1]);
            var days = new double[7];
            foreach (var r in Rows(db, $"SELECT date(l.created_at, 'unixepoch', 'localtime'), SUM({real}) FROM proxy_request_logs l WHERE l.created_at >= {weekStart} AND l.created_at <= {end} AND {filter} GROUP BY 1"))
                if (dayIndexMap.TryGetValue(r[0], out var dd)) days[dd] += Num(r[1]);
            var apps = new JsonArray(Rows(db, $"SELECT {CanonicalAppSql}, COUNT(*), SUM({real}) FROM proxy_request_logs l WHERE l.created_at >= {todayStart} AND l.created_at <= {end} AND {filter} GROUP BY 1 ORDER BY 3 DESC LIMIT 4")
                .Select(r => (JsonNode)new JsonObject { ["app"] = r[0], ["calls"] = (int)Num(r[1]), ["tokens"] = (long)Num(r[2]) }).ToArray());
            var latest = Rows(db, $"SELECT l.model, l.status_code, l.latency_ms, l.error_message, l.created_at FROM proxy_request_logs l WHERE {filter} ORDER BY l.created_at DESC, l.rowid DESC LIMIT 1").FirstOrDefault();
            var top = Rows(db, $"SELECT l.model, COUNT(*) FROM proxy_request_logs l WHERE l.created_at >= {monthStart} AND l.created_at <= {end} AND l.model <> '' AND {filter} GROUP BY l.model ORDER BY 2 DESC, 1 LIMIT 1").FirstOrDefault();
            var sessions = Rows(db, $"SELECT COUNT(DISTINCT CASE WHEN l.session_id <> '' THEN l.session_id END) FROM proxy_request_logs l WHERE l.created_at >= {monthStart} AND l.created_at <= {end} AND {filter}").FirstOrDefault() is { } sr ? (int)Num(sr[0]) : 0;

            static string Clip(string s) => s.Length > 40 ? s[..39] + "…" : s;
            static JsonObject PeriodObj(double[] v, double costScale,
                (JsonArray Models, int Tps)? brk,
                JsonObject? extra = null)
            {
                var c = v[4] + v[6] + v[7];
                var d = new JsonObject
                {
                    ["calls"] = (int)v[0], ["ok"] = (int)v[1], ["err"] = (int)v[2], ["tokens"] = (long)v[3],
                    ["cost"] = Math.Round(v[8] * costScale) / costScale, ["ttft"] = (int)v[9],
                    ["cache"] = c > 0 ? (int)Math.Round(v[6] * 1000 / c) : 0,
                };
                if (extra != null) foreach (var kv in extra) d[kv.Key] = kv.Value?.DeepClone();
                if (brk is { } b)
                {
                    d["tps"] = b.Tps;
                    d["mix"] = new JsonArray((long)v[4], (long)v[5], (long)v[6], (long)v[7]);
                    d["models"] = b.Models.DeepClone();
                }
                return d;
            }
            (JsonArray Models, int Tps)? todayBreak = dashboard ? ModelBreakdown(todayStart) : null;
            (JsonArray Models, int Tps)? weekBreak = dashboard ? ModelBreakdown(weekStart) : null;
            (JsonArray Models, int Tps)? monthBreak = dashboard ? ModelBreakdown(monthStart) : null;
            var toolsArray = Tools(db, todayStart, weekStart, monthStart, dayIndexMap, end, filter, visibility, dashboard, toolModelDays, toolModelHours);
            var proxied = toolsArray.OfType<JsonObject>()
                .Where(row => (row["week"]?["tokens"]?.GetValue<long>() ?? 0) > 0 && row["app"]?.GetValue<string>() is { Length: > 0 })
                .Select(row => CanonicalTool(row["app"]!.GetValue<string>()))
                .ToHashSet(StringComparer.Ordinal);
            var msg = new JsonObject
            {
                ["t"] = "ai", ["daily"] = daily, ["src"] = "cc-switch", ["hasCost"] = true,
                ["today"] = PeriodObj(today, 1000, null),
                ["week"] = PeriodObj(week, 100, weekBreak),
                ["month"] = PeriodObj(month, 100, monthBreak, new JsonObject
                {
                    ["in"] = (long)month[4], ["out"] = (long)month[5], ["cr"] = (long)month[6], ["cw"] = (long)month[7], ["sessions"] = sessions,
                }),
                ["hours"] = new JsonArray(hours.Select(x => (JsonNode)(long)x).ToArray()),
                ["days"] = new JsonArray(days.Select(x => (JsonNode)(long)x).ToArray()),
                ["apps"] = apps,
                ["tools"] = toolsArray,
            };
            if (latest != null)
            {
                var status = (int)Num(latest[1]);
                msg["latest"] = new JsonObject
                {
                    ["model"] = Clip(latest[0]), ["status"] = status, ["latency"] = (int)Num(latest[2]),
                    ["failed"] = latest[3].Length > 0 || status < 200 || status >= 400,
                    ["ago"] = Math.Max(0, end - (long)(latest[4].Length > 0 ? Num(latest[4]) : end)),
                };
            }
            if (top != null) msg["top"] = new JsonObject { ["model"] = Clip(top[0]), ["calls"] = (int)Num(top[1]) };
            if (todayBreak is { } tb)
            {
                msg["dashboard"] = new JsonObject
                {
                    ["mix"] = new JsonArray((long)today[4], (long)today[5], (long)today[6], (long)today[7]),
                    ["models"] = tb.Models.DeepClone(),
                    ["tps"] = tb.Tps,
                };
            }
            var prices = LoadModelPrices(db);
            if (isDefault)
                lock (CacheLock)
                {
                    Cache[dashboard] = (fingerprint, now, (JsonObject)msg.DeepClone(), proxied, prices);
                    _priceCache = (priceKey, now, new Dictionary<string, ModelPrice>(prices, StringComparer.Ordinal));
                }
            return (msg, proxied, visibility, prices);
        }
        catch (Exception e)
        {
            DebugLog.Log("AI 用量：读取失败 " + e.Message);
            return null;
        }
    }

    static string VisibilityKey(Dictionary<string, bool> visibility) =>
        string.Join(",", visibility.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"));

    static Dictionary<string, bool> VisibleApps(string dbPath)
    {
        var apps = new Dictionary<string, bool>();
        try
        {
            var path = Path.Combine(Path.GetDirectoryName(dbPath)!, "settings.json");
            if (JsonNode.Parse(File.ReadAllText(path)) is JsonObject settings && settings["visibleApps"] is JsonObject visible)
                foreach (var (name, node) in visible)
                    if (node is JsonValue value && value.TryGetValue<bool>(out var enabled)) apps[name] = enabled;
        }
        catch { }
        if (apps.Remove("claudeDesktop", out var desktop)) apps.TryAdd("claude-desktop", desktop);
        if (apps.Remove("claude_desktop", out var desktopSnake)) apps.TryAdd("claude-desktop", desktopSnake);
        return apps;
    }

    static JsonArray Tools(SqliteConnection db, long todayStart, long weekStart, long monthStart, Dictionary<string, int> dayIndexMap, long end,
                           string filter, Dictionary<string, bool> visibility, bool dashboard,
                           IReadOnlyDictionary<string, Dictionary<string, long[]>> modelDays,
                           IReadOnlyDictionary<string, Dictionary<string, long[]>> modelHours)
    {
        var canonicalVis = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var (k, v) in visibility)
        {
            var ck = CanonicalTool(k);
            canonicalVis[ck] = canonicalVis.GetValueOrDefault(ck, true) && v;
        }
        const string tool = CanonicalAppSql;
        var sums = $"COUNT(*), COALESCE(SUM({RealTotal}), 0), COALESCE(SUM(CAST(l.total_cost_usd AS REAL)), 0), "
                   + $"COALESCE(SUM({FreshInput}), 0), COALESCE(SUM(l.cache_read_tokens), 0), COALESCE(SUM(l.cache_creation_tokens), 0), "
                   + "COALESCE(AVG(CASE WHEN l.first_token_ms > 0 THEN l.first_token_ms END), 0), "
                   + $"COALESCE(SUM(CASE WHEN {Streamed} THEN l.output_tokens END), 0), COALESCE(SUM(CASE WHEN {Streamed} THEN l.latency_ms - l.first_token_ms END), 0), "
                   + "COALESCE(SUM(l.output_tokens), 0), COALESCE(SUM(CASE WHEN l.status_code >= 400 THEN 1 ELSE 0 END), 0)";
        Dictionary<string, double[]> ByTool(long start) =>
            Rows(db, $"SELECT {tool}, {sums} FROM proxy_request_logs l WHERE l.created_at >= {start} AND l.created_at <= {end} AND {filter} GROUP BY 1")
                .ToDictionary(r => r[0], r => r.Skip(1).Select(Num).ToArray());
        Dictionary<string, JsonArray> ToolModels(long start)
        {
            var perToolStats = new Dictionary<string, Dictionary<string, ModelStats>>(StringComparer.Ordinal);
            var sql = $"""
                SELECT {tool}, CASE WHEN LOWER(TRIM(l.model)) = 'unknown' THEN '' ELSE COALESCE(TRIM(l.model), '') END,
                  COUNT(*),
                  COALESCE(SUM(CASE WHEN l.status_code >= 400 THEN 1 ELSE 0 END), 0),
                  COALESCE(SUM({RealTotal}), 0),
                  COALESCE(SUM({FreshInput}), 0),
                  COALESCE(SUM(l.output_tokens), 0),
                  COALESCE(SUM(l.cache_read_tokens), 0),
                  COALESCE(SUM(l.cache_creation_tokens), 0),
                  COALESCE(SUM(CASE WHEN l.first_token_ms > 0 THEN l.first_token_ms ELSE 0 END), 0),
                  COALESCE(SUM(CASE WHEN l.first_token_ms > 0 THEN 1 ELSE 0 END), 0),
                  COALESCE(SUM(CASE WHEN {Streamed} THEN l.output_tokens ELSE 0 END), 0),
                  COALESCE(SUM(CASE WHEN {Streamed} THEN l.latency_ms - l.first_token_ms ELSE 0 END), 0),
                  COALESCE(SUM(CAST(l.total_cost_usd AS REAL)), 0)
                FROM proxy_request_logs l WHERE l.created_at >= {start} AND l.created_at <= {end} AND {filter}
                GROUP BY 1, 2 ORDER BY 5 DESC, 2
                """;
            foreach (var r in Rows(db, sql))
            {
                if (r.Length < 14) continue;
                var name = CanonicalModelName(r[1]);
                if (!perToolStats.TryGetValue(r[0], out var mDict)) perToolStats[r[0]] = mDict = new Dictionary<string, ModelStats>(StringComparer.Ordinal);
                if (!mDict.TryGetValue(name, out var cur)) mDict[name] = cur = new ModelStats();
                cur.AddProxyCols(r, 2);
            }
            var map = new Dictionary<string, JsonArray>(StringComparer.Ordinal);
            foreach (var (appName, mDict) in perToolStats)
                map[appName] = SerializeModels(mDict, modelDays.GetValueOrDefault(appName), modelHours.GetValueOrDefault(appName));
            return map;
        }
        var today = ByTool(todayStart);
        var week = ByTool(weekStart);
        var month = dashboard ? ByTool(monthStart) : new Dictionary<string, double[]>();
        var days = new Dictionary<string, long[]>();
        foreach (var r in Rows(db, $"SELECT {tool}, date(l.created_at, 'unixepoch', 'localtime'), SUM({RealTotal}) FROM proxy_request_logs l WHERE l.created_at >= {weekStart} AND l.created_at <= {end} AND {filter} GROUP BY 1, 2"))
        {
            if (!dayIndexMap.TryGetValue(r[1], out var d)) continue;
            if (!days.TryGetValue(r[0], out var arr)) days[r[0]] = arr = new long[7];
            arr[d] += (long)Num(r[2]);
        }
        var toolHours = new Dictionary<string, long[]>();
        if (dashboard)
        {
            foreach (var r in Rows(db, $"SELECT {tool}, (l.created_at - {todayStart}) / 3600, SUM({RealTotal}) FROM proxy_request_logs l WHERE l.created_at >= {todayStart} AND l.created_at <= {end} AND {filter} GROUP BY 1, 2"))
            {
                if (!int.TryParse(r[1], out var h) || h is < 0 or >= 24) continue;
                if (!toolHours.TryGetValue(r[0], out var arr)) toolHours[r[0]] = arr = new long[24];
                arr[h] += (long)Num(r[2]);
            }
        }
        var todayMods = dashboard ? ToolModels(todayStart) : [];
        var weekMods = dashboard ? ToolModels(weekStart) : [];
        var monthMods = dashboard ? ToolModels(monthStart) : [];
        var activeKeys = (dashboard ? week.Keys.Union(month.Keys, StringComparer.Ordinal) : week.Keys).ToHashSet(StringComparer.Ordinal);
        var active = activeKeys.Where(k => canonicalVis.GetValueOrDefault(k, true))
            .OrderByDescending(k => week.TryGetValue(k, out var w) ? w[1] : 0)
            .ThenByDescending(k => month.TryGetValue(k, out var m) ? m[1] : 0)
            .ThenBy(k => k, StringComparer.Ordinal);
        var zero = new double[11];
        static JsonObject PeriodRow(double[] v, bool includeDash, JsonArray? mods = null)
        {
            var cacheable = v[3] + v[4] + v[5];
            var d = new JsonObject
            {
                ["calls"] = (int)v[0], ["err"] = (int)v[10], ["tokens"] = (long)v[1], ["cost"] = Math.Round(v[2] * 100) / 100,
                ["cache"] = cacheable > 0 ? (int)Math.Round(v[4] * 1000 / cacheable) : -1,
                ["ttft"] = (int)v[6], ["tps"] = v[8] > 0 ? (int)Math.Round(v[7] * 1000 / v[8]) : 0,
            };
            if (includeDash)
            {
                d["mix"] = new JsonArray((long)v[3], (long)v[9], (long)v[4], (long)v[5]);
                if (mods != null) d["models"] = mods.DeepClone();
            }
            return d;
        }
        var list = new JsonArray();
        foreach (var name in active)
        {
            var t = today.GetValueOrDefault(name) ?? zero;
            var w = week.GetValueOrDefault(name) ?? zero;
            var m = month.GetValueOrDefault(name) ?? zero;
            var o = new JsonObject
            {
                ["app"] = name, ["hasCost"] = true,
                ["today"] = PeriodRow(t, dashboard),
                ["week"] = PeriodRow(w, dashboard, dashboard ? weekMods.GetValueOrDefault(name) ?? [] : null),
                ["days"] = new JsonArray((days.GetValueOrDefault(name) ?? new long[7]).Select(x => (JsonNode)x).ToArray()),
            };
            var q = name.Replace("'", "''");
            if (dashboard)
            {
                o["month"] = PeriodRow(m, true, monthMods.GetValueOrDefault(name) ?? []);
                o["hours"] = new JsonArray((toolHours.GetValueOrDefault(name) ?? new long[24]).Select(x => (JsonNode)x).ToArray());
                o["models"] = (todayMods.GetValueOrDefault(name) ?? new JsonArray()).DeepClone();
            }
            if (Rows(db, $"SELECT l.model, COUNT(*) FROM proxy_request_logs l WHERE {tool} = '{q}' AND l.created_at >= {weekStart} AND l.created_at <= {end} AND l.model <> '' AND {filter} GROUP BY l.model ORDER BY 2 DESC, 1 LIMIT 1").FirstOrDefault() is { } topM)
                o["model"] = topM[0].Length > 30 ? topM[0][..29] + "…" : topM[0];
            if (name == "claude")
            {
                var entries = Rows(db, $"SELECT l.created_at, {RealTotal} FROM proxy_request_logs l WHERE {tool} = 'claude' AND l.created_at >= {end - 36000} AND l.created_at <= {end} AND {filter}")
                    .Select(r => (DateTimeOffset.FromUnixTimeSeconds((long)Num(r[0])).UtcDateTime, (long)Num(r[1]))).ToList();
                if (Window(entries, DateTimeOffset.FromUnixTimeSeconds(end).UtcDateTime) is { } win)
                    o["window"] = new JsonObject { ["tokens"] = win.Tokens, ["reset"] = new DateTimeOffset(win.Reset).ToUnixTimeSeconds() };
            }
            list.Add(o);
        }
        foreach (var (name, enabled) in canonicalVis.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            if (enabled && !activeKeys.Contains(name)) list.Add(new JsonObject { ["app"] = name });
        return list;
    }

    public static Dictionary<string, ModelPrice> LoadModelPrices(SqliteConnection db)
    {
        var prices = new Dictionary<string, ModelPrice>(StringComparer.Ordinal);
        var approxModels = new HashSet<string>(StringComparer.Ordinal);

        static ModelPrice? DeriveFromTotal(double cost, double inT, double outT, double crT, double cwT)
        {
            double units = inT + 5.0 * outT + 0.1 * crT + 1.25 * cwT;
            if (cost <= 0 || units <= 0) return null;
            double b = cost / units;
            return new ModelPrice(b, b * 5.0, b * 0.1, b * 1.25);
        }

        // 0) 历史汇总表（usage_daily_rollups）：早于 proxy_request_logs 保留期的模型也能保留参考单价（优先级最低）。
        if (Rows(db, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='usage_daily_rollups'").Count > 0)
        {
            var rCols = Rows(db, "PRAGMA table_info(usage_daily_rollups)")
                .Where(r => r.Length > 1).Select(r => r[1].ToLowerInvariant()).ToHashSet();
            if (rCols.Contains("model") && rCols.Contains("total_cost_usd") && rCols.Contains("input_tokens") && rCols.Contains("output_tokens"))
            {
                var crCol = rCols.Contains("cache_read_tokens") ? "cache_read_tokens" : "0";
                var cwCol = rCols.Contains("cache_creation_tokens") ? "cache_creation_tokens" : "0";
                var inExpr = (rCols.Contains("app_type") && rCols.Contains("input_token_semantics") && rCols.Contains("cache_read_tokens") && rCols.Contains("cache_creation_tokens"))
                    ? FreshInput : "input_tokens";
                var sql = $"""
                    SELECT LOWER(TRIM(model)),
                      COALESCE(SUM(CAST(total_cost_usd AS REAL)), 0),
                      COALESCE(SUM({inExpr}), 0),
                      COALESCE(SUM(output_tokens), 0),
                      COALESCE(SUM({crCol}), 0),
                      COALESCE(SUM({cwCol}), 0)
                    FROM usage_daily_rollups
                    WHERE CAST(total_cost_usd AS REAL) > 0
                      AND TRIM(COALESCE(model, '')) <> '' AND LOWER(TRIM(model)) <> 'unknown'
                    GROUP BY 1
                    """;
                foreach (var r in Rows(db, sql))
                {
                    if (r.Length < 6) continue;
                    if (DeriveFromTotal(Num(r[1]), Num(r[2]), Num(r[3]), Num(r[4]), Num(r[5])) is { } p)
                    {
                        prices[r[0]] = p;
                        approxModels.Add(r[0]);
                    }
                }
            }
        }

        // 1) 从 proxy_request_logs 提取（优先使用分项成本列；单个模型只有 total_cost_usd、分项全为 0 时回退按总价推算）。
        var logCols = Rows(db, "PRAGMA table_info(proxy_request_logs)")
            .Where(r => r.Length > 1).Select(r => r[1].ToLowerInvariant()).ToHashSet();
        if (logCols.Contains("input_cost_usd") && logCols.Contains("output_cost_usd"))
        {
            var crCostCol = logCols.Contains("cache_read_cost_usd") ? "CAST(l.cache_read_cost_usd AS REAL)" : "0";
            var cwCostCol = logCols.Contains("cache_creation_cost_usd") ? "CAST(l.cache_creation_cost_usd AS REAL)" : "0";
            var sql = $"""
                SELECT LOWER(TRIM(l.model)),
                  COALESCE(SUM(CASE WHEN CAST(l.input_cost_usd AS REAL) > 0 AND ({FreshInput}) > 0 THEN CAST(l.input_cost_usd AS REAL) ELSE 0 END), 0),
                  COALESCE(SUM(CASE WHEN CAST(l.input_cost_usd AS REAL) > 0 AND ({FreshInput}) > 0 THEN ({FreshInput}) ELSE 0 END), 0),
                  COALESCE(SUM(CASE WHEN CAST(l.output_cost_usd AS REAL) > 0 AND l.output_tokens > 0 THEN CAST(l.output_cost_usd AS REAL) ELSE 0 END), 0),
                  COALESCE(SUM(CASE WHEN CAST(l.output_cost_usd AS REAL) > 0 AND l.output_tokens > 0 THEN l.output_tokens ELSE 0 END), 0),
                  COALESCE(SUM(CASE WHEN {crCostCol} > 0 AND l.cache_read_tokens > 0 THEN {crCostCol} ELSE 0 END), 0),
                  COALESCE(SUM(CASE WHEN {crCostCol} > 0 AND l.cache_read_tokens > 0 THEN l.cache_read_tokens ELSE 0 END), 0),
                  COALESCE(SUM(CASE WHEN {cwCostCol} > 0 AND l.cache_creation_tokens > 0 THEN {cwCostCol} ELSE 0 END), 0),
                  COALESCE(SUM(CASE WHEN {cwCostCol} > 0 AND l.cache_creation_tokens > 0 THEN l.cache_creation_tokens ELSE 0 END), 0),
                  COALESCE(SUM(l.cache_read_tokens), 0),
                  COALESCE(SUM(l.cache_creation_tokens), 0),
                  COALESCE(SUM(CAST(l.total_cost_usd AS REAL)), 0),
                  COALESCE(SUM({FreshInput}), 0),
                  COALESCE(SUM(l.output_tokens), 0)
                FROM proxy_request_logs l
                WHERE l.status_code >= 200 AND l.status_code < 300
                  AND CAST(l.total_cost_usd AS REAL) > 0
                  AND TRIM(COALESCE(l.model, '')) <> '' AND LOWER(TRIM(l.model)) <> 'unknown'
                GROUP BY 1
                """;
            foreach (var r in Rows(db, sql))
            {
                if (r.Length < 14) continue;
                double inC = Num(r[1]), inT = Num(r[2]), outC = Num(r[3]), outT = Num(r[4]);
                double crC = Num(r[5]), crT = Num(r[6]), cwC = Num(r[7]), cwT = Num(r[8]);
                double allCR = Num(r[9]), allCW = Num(r[10]), totalCost = Num(r[11]);
                double allIn = Num(r[12]), allOut = Num(r[13]);
                double inR = inT > 0 ? inC / inT : 0;
                double outR = outT > 0 ? outC / outT : (inR > 0 ? inR * 5.0 : 0);
                double crR = crT > 0 ? crC / crT : (allCR > 0 ? 0 : (inR > 0 ? inR * 0.1 : 0));
                double cwR = cwT > 0 ? cwC / cwT : (allCW > 0 ? 0 : (inR > 0 ? inR * 1.25 : 0));
                if (inR > 0 || outR > 0 || crR > 0 || cwR > 0)
                {
                    prices[r[0]] = new ModelPrice(inR, outR, crR, cwR);
                    approxModels.Remove(r[0]);
                }
                else if (DeriveFromTotal(totalCost, allIn, allOut, allCR, allCW) is { } p)
                {
                    prices[r[0]] = p;
                    approxModels.Add(r[0]);
                }
            }
        }
        else if (logCols.Contains("total_cost_usd"))
        {
            var sql = $"""
                SELECT LOWER(TRIM(l.model)),
                  COALESCE(SUM(CAST(l.total_cost_usd AS REAL)), 0),
                  COALESCE(SUM({FreshInput}), 0),
                  COALESCE(SUM(l.output_tokens), 0),
                  COALESCE(SUM(l.cache_read_tokens), 0),
                  COALESCE(SUM(l.cache_creation_tokens), 0)
                FROM proxy_request_logs l
                WHERE l.status_code >= 200 AND l.status_code < 300
                  AND CAST(l.total_cost_usd AS REAL) > 0
                  AND TRIM(COALESCE(l.model, '')) <> '' AND LOWER(TRIM(l.model)) <> 'unknown'
                GROUP BY 1
                """;
            foreach (var r in Rows(db, sql))
            {
                if (r.Length < 6) continue;
                if (DeriveFromTotal(Num(r[1]), Num(r[2]), Num(r[3]), Num(r[4]), Num(r[5])) is { } p)
                {
                    prices[r[0]] = p;
                    approxModels.Add(r[0]);
                }
            }
        }

        // 2) 若数据库存在 model_pricing 表，用其中的显式配置单价覆盖/补齐。
        var explicitPrices = new Dictionary<string, ModelPrice>(StringComparer.Ordinal);
        if (Rows(db, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='model_pricing'").Count > 0)
        {
            var pCols = Rows(db, "PRAGMA table_info(model_pricing)")
                .Where(r => r.Length > 1).Select(r => r[1].ToLowerInvariant()).ToHashSet();
            string? idCol = new[] { "model_id", "model", "id", "name" }.FirstOrDefault(pCols.Contains);
            string? inCol = new[] { "input_cost_per_million", "input_price_per_million", "input_price", "input_cost" }.FirstOrDefault(pCols.Contains);
            string? outCol = new[] { "output_cost_per_million", "output_price_per_million", "output_price", "output_cost" }.FirstOrDefault(pCols.Contains);
            if (idCol != null && inCol != null && outCol != null)
            {
                string? crCol = new[] { "cache_read_cost_per_million", "cache_read_price_per_million", "cache_read_price", "cache_read_cost" }.FirstOrDefault(pCols.Contains);
                string? cwCol = new[] { "cache_creation_cost_per_million", "cache_write_cost_per_million", "cache_creation_price", "cache_write_price" }.FirstOrDefault(pCols.Contains);
                bool hasDisplayName = pCols.Contains("display_name");
                double scale = inCol.Contains("per_token") ? 1.0 : 1_000_000.0;
                var crExpr = crCol != null ? $"COALESCE(CAST({crCol} AS REAL), 0)" : "0";
                var cwExpr = cwCol != null ? $"COALESCE(CAST({cwCol} AS REAL), 0)" : "0";
                var dnExpr = hasDisplayName ? "COALESCE(LOWER(TRIM(display_name)), '')" : "''";
                var displayAliases = new List<(string Name, ModelPrice Price)>();
                foreach (var r in Rows(db, $"SELECT LOWER(TRIM({idCol})), COALESCE(CAST({inCol} AS REAL), 0), COALESCE(CAST({outCol} AS REAL), 0), {crExpr}, {cwExpr}, {dnExpr} FROM model_pricing WHERE TRIM(COALESCE({idCol}, '')) <> ''"))
                {
                    if (r.Length < 6) continue;
                    double inR = Num(r[1]) / scale, outR = Num(r[2]) / scale, crR = Num(r[3]) / scale, cwR = Num(r[4]) / scale;
                    if (inR > 0 || outR > 0)
                    {
                        var p = new ModelPrice(inR, outR, crR, cwR);
                        prices[r[0]] = p;
                        explicitPrices[r[0]] = p;
                        approxModels.Remove(r[0]);
                        if (r[5].Length > 0) displayAliases.Add((r[5], p));
                    }
                }
                foreach (var (dn, p) in displayAliases)
                {
                    explicitPrices.TryAdd(dn, p);
                    prices.TryAdd(dn, p);
                }
            }
        }
        if (explicitPrices.Count > 0)
        {
            foreach (var name in approxModels)
                if (MatchModelPrice(name, explicitPrices) is { } exact)
                    prices[name] = exact;
        }
        return prices;
    }

    public static (long Tokens, DateTime Reset)? Window(IReadOnlyList<(DateTime At, long Tokens)> entries, DateTime now)
    {
        var block = TimeSpan.FromHours(5);
        DateTime? start = null, last = null;
        long tokens = 0;
        foreach (var e in entries.OrderBy(e => e.At))
        {
            if (start is { } s && last is { } l && e.At < s + block && e.At - l < block) tokens += e.Tokens;
            else
            {
                start = new DateTime(e.At.Year, e.At.Month, e.At.Day, e.At.Hour, 0, 0, DateTimeKind.Utc);
                tokens = e.Tokens;
            }
            last = e.At;
        }
        return start is { } st && now < st + block ? (tokens, st + block) : null;
    }

    // MARK: - 远端与本机直读日志聚合与合并

    sealed class ToolAgg
    {
        public readonly long[] Days = new long[7];
        public readonly long[] Hours = new long[24];
        public long WeekTokens, WeekIn, WeekOut, WeekCR, WeekCW;
        public int WeekCalls;
        public double WeekCost;
        public bool HasCost;
        public int TodayCalls;
        public double TodayCost;
        public long TodayIn, TodayOut, TodayCR, TodayCW;
        public readonly Dictionary<string, ModelStats> Models = new(StringComparer.Ordinal);
        public readonly Dictionary<string, ModelStats> WeekModels = new(StringComparer.Ordinal);
    }

    /// `nowArg` 按当前（或传入）DateTime 的 Kind 计算所在本地日历日；传入 `prices` 时按 CC Switch 单价估算费用。
    public static JsonObject RemoteSnapshot(IReadOnlyList<RemoteAgentBucket> buckets, DateTime? nowArg = null, bool hasCost = false,
        IReadOnlyDictionary<string, ModelPrice>? prices = null)
    {
        var now = nowArg ?? DateTime.Now;
        var todayStart = now.Date;
        var weekStart = todayStart.AddDays(-6);
        var useUtcDay = now.Kind == DateTimeKind.Utc;

        var days = new long[7];
        var hours = new long[24];
        long weekTokens = 0, weekIn = 0, weekOut = 0, weekCR = 0, weekCW = 0;
        double weekCost = 0, todayCost = 0;
        int weekCalls = 0;
        bool anyTodayCost = false, anyTodayMissing = false, anyWeekCost = hasCost;
        int todayCalls = 0;
        long todayIn = 0, todayOut = 0, todayCR = 0, todayCW = 0;
        var modelStats = new Dictionary<string, ModelStats>(StringComparer.Ordinal);
        var weekModelStats = new Dictionary<string, ModelStats>(StringComparer.Ordinal);
        var daily = new JsonArray();
        var perTool = new Dictionary<string, ToolAgg>();

        var matches = new Dictionary<string, ModelPrice?>();
        foreach (var b in buckets)
        {
            if (ParseUtcHour(b.HourUTC) is not { } utcDt) continue;
            var localDt = useUtcDay ? utcDt : utcDt.ToLocalTime();
            int dayIdx = (localDt.Date - weekStart.Date).Days;
            if (dayIdx is < 0 or >= 7) continue;
            long total = b.InputTokens + b.OutputTokens + b.CacheReadTokens + b.CacheWriteTokens;
            var tool = string.IsNullOrEmpty(b.Tool) ? "antigravity" : CanonicalTool(b.Tool);
            if (!matches.TryGetValue(b.Model, out var matched)) matches[b.Model] = matched = MatchModelPrice(b.Model, prices);
            double? matchedCost = matched?.CostFor(b);
            double bCost = matchedCost ?? 0;
            var name = CanonicalModelName(b.Model);
            int? todayHr = dayIdx == 6 && localDt.Hour is >= 0 and < 24 ? localDt.Hour : null;
            daily.Add(new JsonObject { ["day"] = dayIdx, ["app"] = tool, ["model"] = name,
                ["tokens"] = total, ["calls"] = b.Calls, ["cost"] = matchedCost });
            days[dayIdx] += total;
            weekTokens += total;
            weekCalls += b.Calls;
            weekIn += b.InputTokens;
            weekOut += b.OutputTokens;
            weekCR += b.CacheReadTokens;
            weekCW += b.CacheWriteTokens;
            if (!weekModelStats.TryGetValue(name, out var wm)) weekModelStats[name] = wm = new ModelStats();
            wm.AddBucket(b, total, matchedCost, dayIdx, todayHr);

            if (!perTool.TryGetValue(tool, out var ta)) perTool[tool] = ta = new ToolAgg();
            ta.Days[dayIdx] += total;
            ta.WeekTokens += total;
            ta.WeekCalls += b.Calls;
            ta.WeekIn += b.InputTokens; ta.WeekOut += b.OutputTokens; ta.WeekCR += b.CacheReadTokens; ta.WeekCW += b.CacheWriteTokens;
            if (!ta.WeekModels.TryGetValue(name, out var twm)) ta.WeekModels[name] = twm = new ModelStats();
            twm.AddBucket(b, total, matchedCost, dayIdx, todayHr);
            if (matched != null)
            {
                weekCost += bCost;
                anyWeekCost = true;
                ta.WeekCost += bCost;
                ta.HasCost = true;
            }

            if (dayIdx == 6)
            {
                if (todayHr is { } hr)
                {
                    hours[hr] += total;
                    ta.Hours[hr] += total;
                }
                todayCalls += b.Calls;
                todayIn += b.InputTokens; todayOut += b.OutputTokens; todayCR += b.CacheReadTokens; todayCW += b.CacheWriteTokens;
                if (matched != null) { todayCost += bCost; anyTodayCost = true; ta.TodayCost += bCost; }
                else if (total > 0) anyTodayMissing = true;
                if (!modelStats.TryGetValue(name, out var tm)) modelStats[name] = tm = new ModelStats();
                tm.AddBucket(b, total, matchedCost, dayIdx, todayHr);

                ta.TodayCalls += b.Calls;
                ta.TodayIn += b.InputTokens; ta.TodayOut += b.OutputTokens; ta.TodayCR += b.CacheReadTokens; ta.TodayCW += b.CacheWriteTokens;
                if (!ta.Models.TryGetValue(name, out var ttm)) ta.Models[name] = ttm = new ModelStats();
                ttm.AddBucket(b, total, matchedCost, dayIdx, todayHr);
            }
        }

        long todayTotal = todayIn + todayOut + todayCR + todayCW;
        long cacheable = todayIn + todayCR + todayCW;
        int cachePermille = cacheable > 0 ? (int)Math.Round(todayCR * 1000.0 / cacheable) : 0;
        long weekCacheable = weekIn + weekCR + weekCW;
        int weekCachePermille = weekCacheable > 0 ? (int)Math.Round(weekCR * 1000.0 / weekCacheable) : 0;
        bool overallHasCost = anyTodayCost || anyWeekCost || hasCost;
        bool isPartial = anyTodayCost && anyTodayMissing;

        var tools = new JsonArray(perTool
            .Where(kv => kv.Value.WeekTokens > 0 || kv.Value.TodayCalls > 0)
            .OrderByDescending(kv => kv.Value.WeekTokens).ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv =>
            {
                var ta = kv.Value;
                long tt = ta.TodayIn + ta.TodayOut + ta.TodayCR + ta.TodayCW;
                long tc = ta.TodayIn + ta.TodayCR + ta.TodayCW;
                int tCache = tc > 0 ? (int)Math.Round(ta.TodayCR * 1000.0 / tc) : -1;
                long wc = ta.WeekIn + ta.WeekCR + ta.WeekCW;
                int wCache = wc > 0 ? (int)Math.Round(ta.WeekCR * 1000.0 / wc) : -1;
                return (JsonNode)new JsonObject
                {
                    ["app"] = kv.Key, ["hasCost"] = ta.HasCost || hasCost,
                    ["today"] = new JsonObject
                    {
                        ["calls"] = ta.TodayCalls, ["err"] = 0, ["tokens"] = tt, ["cost"] = Math.Round(ta.TodayCost * 1000) / 1000,
                        ["cache"] = tCache, ["ttft"] = 0, ["tps"] = 0,
                        ["mix"] = new JsonArray(ta.TodayIn, ta.TodayOut, ta.TodayCR, ta.TodayCW),
                    },
                    ["week"] = new JsonObject
                    {
                        ["calls"] = ta.WeekCalls, ["err"] = 0, ["tokens"] = ta.WeekTokens, ["cost"] = Math.Round(ta.WeekCost * 100) / 100,
                        ["cache"] = wCache, ["ttft"] = 0, ["tps"] = 0,
                        ["mix"] = new JsonArray(ta.WeekIn, ta.WeekOut, ta.WeekCR, ta.WeekCW),
                        ["models"] = SerializeModels(ta.WeekModels, ensureHours: true),
                    },
                    ["hours"] = new JsonArray(ta.Hours.Select(x => (JsonNode)x).ToArray()),
                    ["days"] = new JsonArray(ta.Days.Select(x => (JsonNode)x).ToArray()),
                    ["models"] = SerializeModels(ta.Models, ensureHours: true),
                };
            }).ToArray());

        return new JsonObject
        {
            ["t"] = "ai", ["daily"] = daily, ["src"] = "remote", ["hasCost"] = overallHasCost, ["partialCost"] = isPartial,
            ["today"] = new JsonObject { ["calls"] = todayCalls, ["err"] = 0, ["tokens"] = todayTotal, ["cost"] = Math.Round(todayCost * 1000) / 1000, ["cache"] = cachePermille, ["ttft"] = 0 },
            ["week"] = new JsonObject
            {
                ["tokens"] = weekTokens, ["cost"] = Math.Round(weekCost * 100) / 100,
                ["calls"] = weekCalls, ["err"] = 0, ["cache"] = weekCachePermille, ["ttft"] = 0, ["tps"] = 0,
                ["mix"] = new JsonArray(weekIn, weekOut, weekCR, weekCW),
                ["models"] = SerializeModels(weekModelStats, ensureHours: true),
            },
            ["hours"] = new JsonArray(hours.Select(x => (JsonNode)x).ToArray()),
            ["days"] = new JsonArray(days.Select(x => (JsonNode)x).ToArray()),
            ["dashboard"] = new JsonObject
            {
                ["mix"] = new JsonArray(todayIn, todayOut, todayCR, todayCW),
                ["models"] = SerializeModels(modelStats, ensureHours: true),
                ["tps"] = 0,
            },
            ["tools"] = tools,
        };
    }

    public static JsonObject? MergedSnapshot(JsonObject? local, IReadOnlyList<JsonObject> remotes)
    {
        var all = new List<JsonObject>();
        if (local != null) all.Add(local);
        all.AddRange(remotes);
        if (all.Count == 0) return null;
        if (all.Count == 1) return (JsonObject)all[0].DeepClone();

        int todayCalls = 0, todayErr = 0, weekCalls = 0, weekErr = 0;
        long todayTokens = 0, weekTokens = 0;
        double todayCost = 0, weekCost = 0, tpsWeighted = 0, ttftWeighted = 0, weekTpsW = 0, weekTtftW = 0;
        int tpsWeight = 0, ttftWeight = 0, weekTpsC = 0, weekTtftC = 0;
        var mix = new long[4];
        var weekMix = new long[4];
        var days = new long[7];
        var hours = new long[24];
        bool hasHours = false;
        var models = new Dictionary<string, ModelStats>(StringComparer.Ordinal);
        var weekModels = new Dictionary<string, ModelStats>(StringComparer.Ordinal);
        var toolRows = new Dictionary<string, JsonObject>();
        bool anyCost = false, anyCostless = false;

        foreach (var src in all)
        {
            var t = src["today"] as JsonObject;
            var w = src["week"] as JsonObject;
            var d = src["dashboard"] as JsonObject;
            int srcCalls = t?["calls"]?.GetValue<int>() ?? 0;
            long srcTodayTok = t?["tokens"]?.GetValue<long>() ?? 0;
            long srcWeekTok = w?["tokens"]?.GetValue<long>() ?? 0;
            double tc = t?["cost"]?.GetValue<double>() ?? 0;
            double wc = w?["cost"]?.GetValue<double>() ?? 0;
            bool srcCost = src["hasCost"]?.GetValue<bool>() ?? (src["src"]?.GetValue<string>() == "cc-switch" || tc > 0 || wc > 0);
            bool srcPartial = src["partialCost"]?.GetValue<bool>() ?? false;
            if (srcCost) anyCost = true;
            if (srcPartial || (!srcCost && (srcTodayTok > 0 || srcWeekTok > 0 || srcCalls > 0))) anyCostless = true;

            todayCalls += srcCalls; todayErr += t?["err"]?.GetValue<int>() ?? 0; todayTokens += srcTodayTok; todayCost += tc;
            int tTtft = t?["ttft"]?.GetValue<int>() ?? 0;
            if (tTtft > 0) { int wt = Math.Max(1, srcCalls); ttftWeighted += tTtft * wt; ttftWeight += wt; }

            int srcWCalls = w?["calls"]?.GetValue<int>() ?? 0;
            weekCalls += srcWCalls; weekErr += w?["err"]?.GetValue<int>() ?? 0;
            weekTokens += srcWeekTok; weekCost += wc;
            int wTtft = w?["ttft"]?.GetValue<int>() ?? 0;
            if (wTtft > 0) { int wt = Math.Max(1, srcWCalls); weekTtftW += wTtft * wt; weekTtftC += wt; }
            int wTps = w?["tps"]?.GetValue<int>() ?? 0;
            if (wTps > 0) { int wt = Math.Max(1, srcWCalls); weekTpsW += wTps * wt; weekTpsC += wt; }
            if (w?["mix"] is JsonArray wma && wma.Count == 4)
                for (int i = 0; i < 4; i++) weekMix[i] += wma[i]?.GetValue<long>() ?? 0;
            AccumulateModels(weekModels, w?["models"] as JsonArray);

            if (d?["mix"] is JsonArray ma && ma.Count == 4)
                for (int i = 0; i < 4; i++) mix[i] += ma[i]?.GetValue<long>() ?? 0;
            if (src["days"] is JsonArray da && da.Count == 7)
                for (int i = 0; i < 7; i++) days[i] += da[i]?.GetValue<long>() ?? 0;
            if (src["hours"] is JsonArray ha && ha.Count == 24)
            {
                hasHours = true;
                for (int i = 0; i < 24; i++) hours[i] += ha[i]?.GetValue<long>() ?? 0;
            }
            int speed = d?["tps"]?.GetValue<int>() ?? 0;
            if (speed > 0) { int wc0 = Math.Max(1, srcCalls); tpsWeighted += speed * wc0; tpsWeight += wc0; }
            AccumulateModels(models, d?["models"] as JsonArray);
            foreach (var row in (src["tools"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var rawApp = row["app"]?.GetValue<string>();
                if (string.IsNullOrEmpty(rawApp)) continue;
                var app = CanonicalTool(rawApp);
                if (toolRows.TryGetValue(app, out var ex)) toolRows[app] = MergeToolRow(ex, row);
                else
                {
                    var clone = (JsonObject)row.DeepClone();
                    clone["app"] = app;
                    toolRows[app] = clone;
                }
            }
        }

        long cacheable = mix[0] + mix[2] + mix[3];
        int cachePermille = cacheable > 0 ? (int)Math.Round(mix[2] * 1000.0 / cacheable) : 0;
        long wCacheable = weekMix[0] + weekMix[2] + weekMix[3];
        int wCachePermille = wCacheable > 0 ? (int)Math.Round(weekMix[2] * 1000.0 / wCacheable) : 0;
        var sortedTools = toolRows.Values
            .OrderByDescending(r => r["week"]?["tokens"]?.GetValue<long>() ?? 0)
            .ThenBy(r => r["app"]?.GetValue<string>() ?? "", StringComparer.Ordinal)
            .Select(r => (JsonNode)r).ToArray();
        var merged = new JsonObject
        {
            ["t"] = "ai", ["daily"] = new JsonArray(all.SelectMany(s => s["daily"] as JsonArray ?? []).Select(x => x?.DeepClone()).ToArray()), ["src"] = "merged", ["hasCost"] = anyCost, ["partialCost"] = anyCost && anyCostless,
            ["today"] = new JsonObject
            {
                ["calls"] = todayCalls, ["err"] = todayErr, ["tokens"] = todayTokens,
                ["cost"] = Math.Round(todayCost * 100) / 100, ["cache"] = cachePermille,
                ["ttft"] = ttftWeight > 0 ? (int)Math.Round(ttftWeighted / ttftWeight) : 0,
            },
            ["week"] = new JsonObject
            {
                ["calls"] = weekCalls, ["err"] = weekErr, ["tokens"] = weekTokens,
                ["cost"] = Math.Round(weekCost * 100) / 100, ["cache"] = wCachePermille,
                ["ttft"] = weekTtftC > 0 ? (int)Math.Round(weekTtftW / weekTtftC) : 0,
                ["tps"] = weekTpsC > 0 ? (int)Math.Round(weekTpsW / weekTpsC) : 0,
                ["mix"] = new JsonArray(weekMix.Select(x => (JsonNode)x).ToArray()),
                ["models"] = SerializeModels(weekModels),
            },
            ["days"] = new JsonArray(days.Select(x => (JsonNode)x).ToArray()),
            ["dashboard"] = new JsonObject
            {
                ["mix"] = new JsonArray(mix.Select(x => (JsonNode)x).ToArray()),
                ["models"] = SerializeModels(models),
                ["tps"] = tpsWeight > 0 ? (int)Math.Round(tpsWeighted / tpsWeight) : 0,
            },
            ["tools"] = new JsonArray(sortedTools),
        };
        if (hasHours) merged["hours"] = new JsonArray(hours.Select(x => (JsonNode)x).ToArray());
        if (local != null)
        {
            foreach (var k in new[] { "apps", "latest", "top" })
                if (local[k] is { } n) merged[k] = n.DeepClone();
            if (local["month"] is JsonObject localMonth && remotes.Count > 0)
            {
                merged["month"] = MergePeriodObj(localMonth, remotes.Select(r => r["week"] as JsonObject).Where(x => x != null)!, weekTokens);
                if (local["monthScope"] is { } ms) merged["monthScope"] = ms.DeepClone();
            }
            else if (local["month"] is { } lm)
            {
                merged["month"] = lm.DeepClone();
                if (local["monthScope"] is { } ms) merged["monthScope"] = ms.DeepClone();
            }
        }
        return merged;
    }

    static JsonObject MergePeriodObj(JsonObject b, IEnumerable<JsonObject> remotes, long minTokens = 0)
    {
        int calls = b["calls"]?.GetValue<int>() ?? 0, err = b["err"]?.GetValue<int>() ?? 0;
        long tokens = b["tokens"]?.GetValue<long>() ?? 0;
        double cost = b["cost"]?.GetValue<double>() ?? 0;
        var bm = b["mix"] as JsonArray;
        long mIn = b["in"]?.GetValue<long>() ?? (bm is { Count: 4 } ? bm[0]?.GetValue<long>() ?? 0 : 0);
        long mOut = b["out"]?.GetValue<long>() ?? (bm is { Count: 4 } ? bm[1]?.GetValue<long>() ?? 0 : 0);
        long mCR = b["cr"]?.GetValue<long>() ?? (bm is { Count: 4 } ? bm[2]?.GetValue<long>() ?? 0 : 0);
        long mCW = b["cw"]?.GetValue<long>() ?? (bm is { Count: 4 } ? bm[3]?.GetValue<long>() ?? 0 : 0);
        int bTtft = b["ttft"]?.GetValue<int>() ?? 0, bTps = b["tps"]?.GetValue<int>() ?? 0;
        double ttftW = bTtft > 0 ? bTtft * Math.Max(1, calls) : 0, tpsW = bTps > 0 ? bTps * Math.Max(1, calls) : 0;
        int ttftC = bTtft > 0 ? Math.Max(1, calls) : 0, tpsC = bTps > 0 ? Math.Max(1, calls) : 0;
        var models = new Dictionary<string, ModelStats>(StringComparer.Ordinal);
        AccumulateModels(models, b["models"] as JsonArray);
        foreach (var r in remotes)
        {
            int rc = r["calls"]?.GetValue<int>() ?? 0;
            calls += rc; err += r["err"]?.GetValue<int>() ?? 0;
            tokens += r["tokens"]?.GetValue<long>() ?? 0; cost += r["cost"]?.GetValue<double>() ?? 0;
            if (r["mix"] is JsonArray m && m.Count == 4)
            {
                mIn += m[0]?.GetValue<long>() ?? 0; mOut += m[1]?.GetValue<long>() ?? 0;
                mCR += m[2]?.GetValue<long>() ?? 0; mCW += m[3]?.GetValue<long>() ?? 0;
            }
            else
            {
                mIn += r["in"]?.GetValue<long>() ?? 0; mOut += r["out"]?.GetValue<long>() ?? 0;
                mCR += r["cr"]?.GetValue<long>() ?? 0; mCW += r["cw"]?.GetValue<long>() ?? 0;
            }
            int rt = r["ttft"]?.GetValue<int>() ?? 0; if (rt > 0) { int w = Math.Max(1, rc); ttftW += rt * w; ttftC += w; }
            int rs = r["tps"]?.GetValue<int>() ?? 0; if (rs > 0) { int w = Math.Max(1, rc); tpsW += rs * w; tpsC += w; }
            AccumulateModels(models, r["models"] as JsonArray);
        }
        long cacheable = mIn + mCR + mCW;
        int cache = cacheable > 0 ? (int)Math.Round(mCR * 1000.0 / cacheable) : (b["cache"]?.GetValue<int>() ?? 0);
        var outObj = new JsonObject
        {
            ["calls"] = calls, ["err"] = err, ["tokens"] = Math.Max(tokens, minTokens),
            ["in"] = mIn, ["out"] = mOut, ["cr"] = mCR, ["cw"] = mCW,
            ["cost"] = Math.Round(cost * 100) / 100,
            ["sessions"] = b["sessions"]?.GetValue<int>() ?? 0,
            ["cache"] = cache,
            ["ttft"] = ttftC > 0 ? (int)Math.Round(ttftW / ttftC) : 0,
            ["tps"] = tpsC > 0 ? (int)Math.Round(tpsW / tpsC) : 0,
            ["mix"] = new JsonArray(mIn, mOut, mCR, mCW),
        };
        if (models.Count > 0 || b["models"] != null) outObj["models"] = SerializeModels(models);
        return outObj;
    }

    static JsonObject MergeToolRow(JsonObject a, JsonObject b)
    {
        static JsonObject MergePeriod(JsonObject? pa, JsonObject? pb, bool includeModels)
        {
            var mix = new long[4];
            foreach (var m in new[] { pa?["mix"] as JsonArray, pb?["mix"] as JsonArray })
                if (m != null && m.Count == 4) for (int i = 0; i < 4; i++) mix[i] += m[i]?.GetValue<long>() ?? 0;
            long cacheable = mix[0] + mix[2] + mix[3];
            int cache = cacheable > 0 ? (int)Math.Round(mix[2] * 1000.0 / cacheable) : -1;
            int cA = Math.Max(1, pa?["calls"]?.GetValue<int>() ?? 0), cB = Math.Max(1, pb?["calls"]?.GetValue<int>() ?? 0);
            int tpsA = pa?["tps"]?.GetValue<int>() ?? 0, tpsB = pb?["tps"]?.GetValue<int>() ?? 0;
            int tps = tpsA > 0 && tpsB > 0 ? (tpsA * cA + tpsB * cB) / (cA + cB) : Math.Max(tpsA, tpsB);
            int ttftA = pa?["ttft"]?.GetValue<int>() ?? 0, ttftB = pb?["ttft"]?.GetValue<int>() ?? 0;
            int ttft = ttftA > 0 && ttftB > 0 ? (ttftA * cA + ttftB * cB) / (cA + cB) : Math.Max(ttftA, ttftB);
            var outObj = new JsonObject
            {
                ["calls"] = (pa?["calls"]?.GetValue<int>() ?? 0) + (pb?["calls"]?.GetValue<int>() ?? 0),
                ["err"] = (pa?["err"]?.GetValue<int>() ?? 0) + (pb?["err"]?.GetValue<int>() ?? 0),
                ["tokens"] = (pa?["tokens"]?.GetValue<long>() ?? 0) + (pb?["tokens"]?.GetValue<long>() ?? 0),
                ["cost"] = Math.Round(((pa?["cost"]?.GetValue<double>() ?? 0) + (pb?["cost"]?.GetValue<double>() ?? 0)) * 100) / 100,
                ["cache"] = cache, ["ttft"] = ttft, ["tps"] = tps,
                ["mix"] = new JsonArray(mix.Select(x => (JsonNode)x).ToArray()),
            };
            if (includeModels)
            {
                var mods = new Dictionary<string, ModelStats>(StringComparer.Ordinal);
                AccumulateModels(mods, pa?["models"] as JsonArray);
                AccumulateModels(mods, pb?["models"] as JsonArray);
                outObj["models"] = SerializeModels(mods);
            }
            return outObj;
        }
        var ta = a["today"] as JsonObject; var tb = b["today"] as JsonObject;
        var wa = a["week"] as JsonObject; var wb = b["week"] as JsonObject;
        var days = new long[7];
        foreach (var ds in new[] { a["days"] as JsonArray, b["days"] as JsonArray })
            if (ds != null && ds.Count == 7) for (int i = 0; i < 7; i++) days[i] += ds[i]?.GetValue<long>() ?? 0;
        var hours = new long[24];
        bool hasHours = false;
        foreach (var hs in new[] { a["hours"] as JsonArray, b["hours"] as JsonArray })
            if (hs != null && hs.Count == 24) { hasHours = true; for (int i = 0; i < 24; i++) hours[i] += hs[i]?.GetValue<long>() ?? 0; }
        var models = new Dictionary<string, ModelStats>(StringComparer.Ordinal);
        AccumulateModels(models, a["models"] as JsonArray);
        AccumulateModels(models, b["models"] as JsonArray);
        bool hasCost = (a["hasCost"]?.GetValue<bool>() ?? false) || (b["hasCost"]?.GetValue<bool>() ?? false);
        var res = new JsonObject
        {
            ["app"] = a["app"]?.GetValue<string>() ?? "", ["hasCost"] = hasCost,
            ["today"] = MergePeriod(ta, tb, false),
            ["week"] = MergePeriod(wa, wb, true),
            ["days"] = new JsonArray(days.Select(x => (JsonNode)x).ToArray()),
            ["models"] = SerializeModels(models),
        };
        if (a["month"] != null || b["month"] != null)
            res["month"] = MergePeriod(a["month"] as JsonObject ?? wa, b["month"] as JsonObject ?? wb, true);
        if (hasHours) res["hours"] = new JsonArray(hours.Select(x => (JsonNode)x).ToArray());
        if ((a["window"] ?? b["window"]) is JsonObject win) res["window"] = win.DeepClone();
        if ((a["model"] ?? b["model"]) is { } modNode) res["model"] = modNode.DeepClone();
        return res;
    }

    static DateTime? ParseUtcHour(string raw) =>
        raw.Length >= 13 && DateTime.TryParseExact(raw[..13], "yyyy-MM-dd'T'HH", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt)
            ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : null;

    // MARK: - 本机直读日志（未走 CC Switch 代理的工具的只读兜底统计）

    static string? OpenCodeDbPath(string home)
    {
        if (home == AppPaths.Home && Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } xdgEnv)
        {
            var custom = Path.Combine(xdgEnv, "opencode", "opencode.db");
            if (File.Exists(custom)) return custom;
        }
        var xdg = Path.Combine(home, ".local", "share", "opencode", "opencode.db");
        if (File.Exists(xdg)) return xdg;
        var legacy = Path.Combine(home, ".opencode", "opencode.db");
        if (File.Exists(legacy)) return legacy;
        if (home == AppPaths.Home && OperatingSystem.IsWindows())
        {
            var win = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "opencode", "opencode.db");
            if (File.Exists(win)) return win;
        }
        return null;
    }

    static List<string> DshHomes(string home)
    {
        var candidates = new List<string>();
        if (home == AppPaths.Home && Environment.GetEnvironmentVariable("DSH_HOME") is { Length: > 0 } env)
            candidates.Add(env);
        candidates.Add(Path.Combine(home, ".dsh"));
        var cmp = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(cmp);
        var result = new List<string>();
        foreach (var path in candidates)
        {
            if (!Directory.Exists(path)) continue;
            var resolved = Path.GetFullPath(path);
            if (seen.Add(resolved)) result.Add(path);
        }
        return result;
    }

    static string? FindZstdExecutable()
    {
        if (OperatingSystem.IsWindows())
        {
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var lad = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            foreach (var p in new[]
            {
                Path.Combine(lad, "Microsoft", "WinGet", "Links", "zstd.exe"),
                Path.Combine(pf, "zstd", "zstd.exe"),
            })
                if (File.Exists(p)) return p;
        }
        else
        {
            foreach (var p in new[] { "/opt/homebrew/bin/zstd", "/usr/local/bin/zstd", "/usr/bin/zstd", "/opt/local/bin/zstd" })
                if (File.Exists(p)) return p;
        }
        var names = OperatingSystem.IsWindows() ? new[] { "zstd.exe", "zstd" } : new[] { "zstd" };
        if (Environment.GetEnvironmentVariable("PATH") is { Length: > 0 } envPath)
        {
            foreach (var dir in envPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                foreach (var n in names)
                {
                    var candidate = Path.Combine(dir, n);
                    if (File.Exists(candidate)) return candidate;
                }
        }
        return null;
    }

    /// 流式解压 `.jsonl.zst/.zstd`，逐行回调；超时或解压异常返回 false，调用方丢弃半成品。
    static bool StreamZstdLines(string path, string zstdPath, Action<string> onLine)
    {
        try
        {
            var psi = new ProcessStartInfo(zstdPath)
            {
                RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            };
            psi.ArgumentList.Add("-dc");
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add(path);
            using var proc = Process.Start(psi);
            if (proc == null) return false;
            var errTask = proc.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(10_000);
            int timedOut = 0;
            using var reg = cts.Token.Register(() =>
            {
                Interlocked.Exchange(ref timedOut, 1);
                try { proc.Kill(entireProcessTree: true); } catch { }
            });
            try
            {
                while (proc.StandardOutput.ReadLine() is string line)
                {
                    if (Volatile.Read(ref timedOut) != 0) break;
                    onLine(line);
                }
            }
            catch
            {
                if (Volatile.Read(ref timedOut) == 0) return false;
            }
            bool exited = proc.WaitForExit(1000);
            try { errTask.Wait(500); } catch { }
            return Volatile.Read(ref timedOut) == 0 && exited && proc.ExitCode == 0;
        }
        catch { return false; }
    }

    static long Int64Any(JsonElement obj, params string[] keys)
    {
        foreach (var k in keys)
            if (obj.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number)
                return v.TryGetInt64(out var i) ? i : (long)v.GetDouble();
        return 0;
    }

    static bool HasLocalAgentLogs(string home)
    {
        string[] dirs =
        [
            Path.Combine(home, ".gemini", "antigravity", "brain"),
            Path.Combine(home, ".gemini", "antigravity-cli", "brain"),
            Path.Combine(home, ".gemini", "antigravity-ide", "brain"),
            Path.Combine(home, ".claude", "projects"),
            Path.Combine(home, ".codex", "sessions"),
        ];
        if (dirs.Any(Directory.Exists) || OpenCodeDbPath(home) != null) return true;
        return DshHomes(home).Any(root =>
            Directory.Exists(Path.Combine(root, "sessions")) ||
            Directory.Exists(Path.Combine(root, "storages", "session_projcache", "sessions")));
    }

    sealed record CodexCursor(long Offset, int Edge, string Model, long Input, long Cached, long Output);
    static readonly Dictionary<string, CodexCursor> CodexCursors = [];

    internal static List<RemoteAgentBucket> CollectLocalAgentBuckets(string home, HashSet<string> excluding, DateTime now, bool useCache)
    {
        var nowUtc = now.Kind == DateTimeKind.Utc ? now : now.ToUniversalTime();
        var cutoffUtc = nowUtc.AddDays(-8);

        static DateTime? ParseTs(JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var n))
                return DateTimeOffset.FromUnixTimeMilliseconds((long)(n > 1e12 ? n : n * 1000)).UtcDateTime;
            if (el.ValueKind == JsonValueKind.String && el.GetString() is { Length: > 0 } s &&
                DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
                return dto.UtcDateTime;
            return null;
        }
        static DateTime? ParseObjTs(JsonElement obj, string key) => obj.TryGetProperty(key, out var v) ? ParseTs(v) : null;
        static long Int64Prop(JsonElement obj, string key) =>
            obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? (v.TryGetInt64(out var i) ? i : (long)v.GetDouble()) : 0;

        string? FileSig(string path, bool wal = false)
        {
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists) return null;
                var m = fi.LastWriteTimeUtc;
                var sig = $"{m.Ticks}:{fi.Length}";
                if (wal)
                {
                    var wfi = new FileInfo(path + "-wal");
                    if (wfi.Exists)
                    {
                        if (wfi.LastWriteTimeUtc > m) m = wfi.LastWriteTimeUtc;
                        sig += $":{wfi.LastWriteTimeUtc.Ticks}:{wfi.Length}";
                    }
                }
                return m >= cutoffUtc ? sig : null;
            }
            catch { return null; }
        }

        var visited = new HashSet<string>();
        // 读取出错时沿用上次完整结果，不更新签名，下次仍会重试。
        List<RemoteAgentBucket>? PreviousBuckets(string path)
        {
            if (!useCache) return null;
            lock (CacheLock) return LocalFileCache.GetValueOrDefault(path).Buckets;
        }

        List<RemoteAgentBucket> CachedOrParse(string path, bool wal, Func<List<RemoteAgentBucket>> parse)
        {
            if (FileSig(path, wal) is not { } s) return [];
            if (useCache)
            {
                visited.Add(path);
                lock (CacheLock)
                    if (LocalFileCache.TryGetValue(path, out var hit) && hit.Sig == s) return hit.Buckets;
            }
            List<RemoteAgentBucket> parsed;
            try { parsed = parse(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return PreviousBuckets(path) ?? [];
            }
            if (useCache) lock (CacheLock) LocalFileCache[path] = (s, parsed);
            return parsed;
        }

        var collected = new List<RemoteAgentBucket>();
        static void AddB(Dictionary<(string Hour, string Model), RemoteAgentBucket> map, string tool, string hr, string model,
            int calls, long inT, long outT, long crT, long cwT)
        {
            var k = (hr, model);
            map[k] = map.TryGetValue(k, out var b)
                ? b with { Calls = b.Calls + calls, InputTokens = b.InputTokens + inT, OutputTokens = b.OutputTokens + outT, CacheReadTokens = b.CacheReadTokens + crT, CacheWriteTokens = b.CacheWriteTokens + cwT }
                : new RemoteAgentBucket(tool, hr, model, calls, inT, outT, crT, cwT);
        }

        if (!excluding.Contains("antigravity"))
        {
            foreach (var root in new[] { "antigravity-cli", "antigravity", "antigravity-ide" })
            {
                var brain = Path.Combine(home, ".gemini", root, "brain");
                if (!Directory.Exists(brain)) continue;
                foreach (var dir in SafeEnumDirs(brain))
                {
                    var file = Path.Combine(dir, ".system_generated", "logs", "transcript.jsonl");
                    collected.AddRange(CachedOrParse(file, false, () =>
                    {
                        var steps = new Dictionary<string, (string Hour, string Model, long InT, long OutT, long CrT, long CwT)>();
                        int idxNo = 0;
                        foreach (var raw in ReadLinesSafe(file))
                        {
                            idxNo++;
                            try
                            {
                                using var doc = JsonDocument.Parse(raw);
                                var o = doc.RootElement;
                                if (!o.TryGetProperty("type", out var tv) || tv.GetString() != "PLANNER_RESPONSE") continue;
                                if (ParseObjTs(o, "created_at") is not { } dt || dt < cutoffUtc) continue;
                                var key = o.TryGetProperty("step_index", out var si) && si.ValueKind == JsonValueKind.Number
                                    ? si.GetInt64().ToString(CultureInfo.InvariantCulture) : $"#{idxNo}";
                                var model = o.TryGetProperty("model", out var mv) ? (mv.GetString() ?? "").Trim() : "";
                                long cw = Int64Prop(o, "cache_write_tokens");
                                if (cw == 0) cw = Int64Prop(o, "cache_creation_tokens");
                                steps[key] = (dt.ToString("yyyy-MM-dd'T'HH", CultureInfo.InvariantCulture), model,
                                    Int64Prop(o, "input_tokens"), Int64Prop(o, "output_tokens"), Int64Prop(o, "cache_read_tokens"), cw);
                            }
                            catch { }
                        }
                        var map = new Dictionary<(string, string), RemoteAgentBucket>();
                        foreach (var st in steps.Values) AddB(map, "antigravity", st.Hour, st.Model, 1, st.InT, st.OutT, st.CrT, st.CwT);
                        return [.. map.Values];
                    }));
                }
            }
        }

        if (!excluding.Contains("claude"))
        {
            var claudeRoot = Path.Combine(home, ".claude", "projects");
            if (Directory.Exists(claudeRoot))
            {
                foreach (var proj in SafeEnumDirs(claudeRoot))
                {
                    foreach (var file in SafeEnumFiles(proj, "*.jsonl"))
                    {
                        if (Path.GetFileName(file).StartsWith("agent-", StringComparison.Ordinal)) continue;
                        collected.AddRange(CachedOrParse(file, false, () =>
                        {
                            var msgs = new Dictionary<string, (DateTime Dt, string Model, long InT, long OutT, long CrT, long CwT)>();
                            int lineNo = 0;
                            foreach (var raw in ReadLinesSafe(file))
                            {
                                lineNo++;
                                try
                                {
                                    using var doc = JsonDocument.Parse(raw);
                                    var o = doc.RootElement;
                                    if (o.TryGetProperty("isSidechain", out var sc) && sc.ValueKind == JsonValueKind.True) continue;
                                    if (!o.TryGetProperty("type", out var tv) || tv.GetString() != "assistant") continue;
                                    if (!o.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object) continue;
                                    if (ParseObjTs(o, "timestamp") is not { } dt) continue;
                                    var model = msg.TryGetProperty("model", out var mv) ? (mv.GetString() ?? "").Trim() : "";
                                    if (model == "<synthetic>") continue;
                                    var mid = msg.TryGetProperty("id", out var iv) && iv.ValueKind == JsonValueKind.String ? iv.GetString()! : $"__{lineNo}";
                                    msg.TryGetProperty("usage", out var u);
                                    bool hasU = u.ValueKind == JsonValueKind.Object;
                                    msgs[mid] = (dt, model,
                                        hasU ? Int64Prop(u, "input_tokens") : 0, hasU ? Int64Prop(u, "output_tokens") : 0,
                                        hasU ? Int64Prop(u, "cache_read_input_tokens") : 0, hasU ? Int64Prop(u, "cache_creation_input_tokens") : 0);
                                }
                                catch { }
                            }
                            var map = new Dictionary<(string, string), RemoteAgentBucket>();
                            foreach (var m in msgs.Values)
                            {
                                if (m.Dt < cutoffUtc || (m.InT + m.OutT + m.CrT + m.CwT) <= 0) continue;
                                AddB(map, "claude", m.Dt.ToString("yyyy-MM-dd'T'HH", CultureInfo.InvariantCulture), m.Model, 1, m.InT, m.OutT, m.CrT, m.CwT);
                            }
                            return [.. map.Values];
                        }));
                    }
                }
            }
        }

        if (!excluding.Contains("codex"))
        {
            var codexRoot = Path.Combine(home, ".codex", "sessions");
            if (Directory.Exists(codexRoot))
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (int back = -1; back <= 8; back++)
                {
                    var d = now.Date.AddDays(-back);
                    var dir = Path.Combine(codexRoot, d.ToString("yyyy", CultureInfo.InvariantCulture),
                        d.ToString("MM", CultureInfo.InvariantCulture), d.ToString("dd", CultureInfo.InvariantCulture));
                    if (!Directory.Exists(dir)) continue;
                    foreach (var file in SafeEnumFiles(dir, "*.jsonl"))
                    {
                        if (!seen.Add(file)) continue;
                        collected.AddRange(CachedOrParse(file, false, () =>
                        {
                            string model = "";
                            long prevI = 0, prevC = 0, prevO = 0;
                            var map = new Dictionary<(string, string), RemoteAgentBucket>();
                            // 只从完整行边界续读，文件截断、轮转时重新累计。
                            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                            {
                                int Edge(long offset)
                                {
                                    int count = (int)Math.Min(offset, 256);
                                    stream.Position = offset - count;
                                    Span<byte> bytes = stackalloc byte[count];
                                    stream.ReadExactly(bytes);
                                    var hash = new HashCode();
                                    hash.AddBytes(bytes);
                                    return hash.ToHashCode();
                                }
                                long start = 0;
                                if (useCache)
                                {
                                    CodexCursor? cursor;
                                    List<RemoteAgentBucket>? old;
                                    lock (CacheLock) {
                                        CodexCursors.Remove(file, out cursor);
                                        old = LocalFileCache.GetValueOrDefault(file).Buckets;
                                    }
                                    if (cursor != null && old != null && stream.Length > cursor.Offset && Edge(cursor.Offset) == cursor.Edge)
                                    {
                                        start = cursor.Offset;
                                        (model, prevI, prevC, prevO) = (cursor.Model, cursor.Input, cursor.Cached, cursor.Output);
                                        foreach (var bucket in old) map[(bucket.HourUTC, bucket.Model)] = bucket;
                                    }
                                }
                                stream.Position = start;
                                using var reader = new StreamReader(stream, leaveOpen: true);
                                while (reader.ReadLine() is string raw)
                                {
                                    try
                                    {
                                        using var doc = JsonDocument.Parse(raw);
                                        var o = doc.RootElement;
                                        var t = o.TryGetProperty("type", out var tv) ? tv.GetString() : "";
                                        if (!o.TryGetProperty("payload", out var pl) || pl.ValueKind != JsonValueKind.Object) continue;
                                        if (t == "turn_context" && pl.TryGetProperty("model", out var mv) && mv.GetString() is { Length: > 0 } mod)
                                            model = mod.Trim();
                                        else if (t == "event_msg" && pl.TryGetProperty("type", out var ptv) && ptv.GetString() == "token_count"
                                                 && pl.TryGetProperty("info", out var info) && info.TryGetProperty("total_token_usage", out var tot)
                                                 && tot.ValueKind == JsonValueKind.Object && ParseObjTs(o, "timestamp") is { } dt)
                                        {
                                            long ci = Int64Prop(tot, "input_tokens"), cc = Int64Prop(tot, "cached_input_tokens"), co = Int64Prop(tot, "output_tokens");
                                            if (ci == prevI && cc == prevC && co == prevO) continue;
                                            bool reset = ci < prevI || cc < prevC || co < prevO;
                                            long di = reset ? ci : ci - prevI, dc = reset ? cc : cc - prevC, doT = reset ? co : co - prevO;
                                            prevI = ci; prevC = cc; prevO = co;
                                            long cr = Math.Min(di, dc), freshIn = Math.Max(0, di - cr), tok = freshIn + doT + cr;
                                            if (dt < cutoffUtc || tok <= 0) continue;
                                            AddB(map, "codex", dt.ToString("yyyy-MM-dd'T'HH", CultureInfo.InvariantCulture), model, 1, freshIn, doT, cr, 0);
                                        }
                                    }
                                    catch { }
                                }
                                long end = stream.Position;
                                if (useCache && end > 0)
                                {
                                    stream.Position = end - 1;
                                    if (stream.ReadByte() == 10) {
                                        var cursor = new CodexCursor(end, Edge(end), model, prevI, prevC, prevO);
                                        lock (CacheLock) CodexCursors[file] = cursor;
                                    }
                                }
                                return [.. map.Values];
                            }
                        }));
                    }
                }
            }
        }

        if (!excluding.Contains("opencode") && OpenCodeDbPath(home) is { } dbPath)
        {
            collected.AddRange(CachedOrParse(dbPath, true, () =>
            {
                var map = new Dictionary<(string, string), RemoteAgentBucket>();
                try
                {
                    using var odb = new SqliteConnection(new SqliteConnectionStringBuilder
                    { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1 }.ToString());
                    odb.Open();
                    var tables = Rows(odb, "SELECT name FROM sqlite_master WHERE type='table'").Where(r => r.Length > 0).Select(r => r[0]).ToHashSet();
                    var smCols = tables.Contains("session_message") ? Rows(odb, "PRAGMA table_info(session_message)").Where(r => r.Length > 1).Select(r => r[1]).ToHashSet() : [];
                    var mCols = tables.Contains("message") ? Rows(odb, "PRAGMA table_info(message)").Where(r => r.Length > 1).Select(r => r[1]).ToHashSet() : [];
                    bool smOk = smCols.Contains("session_id") && smCols.Contains("time_created") && smCols.Contains("data");
                    bool mOk = mCols.Contains("session_id") && mCols.Contains("time_created") && mCols.Contains("data");
                    if (!smOk && !mOk) return [];
                    double smMx = smOk ? Num(Rows(odb, "SELECT MAX(time_created) FROM session_message").FirstOrDefault()?.FirstOrDefault() ?? "0") : 0;
                    double mMx = mOk ? Num(Rows(odb, "SELECT MAX(time_created) FROM message").FirstOrDefault()?.FirstOrDefault() ?? "0") : 0;
                    bool useSm = smOk && (!mOk || smMx >= mMx);
                    var msgTable = useSm ? "session_message" : "message";
                    var cols = useSm ? smCols : mCols;
                    double mx = useSm ? smMx : mMx;
                    long cutUnix = new DateTimeOffset(cutoffUtc).ToUnixTimeSeconds();
                    long cutArg = mx > 1e12 ? cutUnix * 1000 : cutUnix;
                    var sel = cols.Contains("type") ? "type, time_created, data" : "'', time_created, data";
                    foreach (var r in Rows(odb, $"SELECT {sel} FROM {msgTable} WHERE time_created >= {cutArg}"))
                    {
                        if (r.Length < 3) continue;
                        double tc = Num(r[1]);
                        var dt = DateTimeOffset.FromUnixTimeMilliseconds((long)(tc > 1e12 ? tc : tc * 1000)).UtcDateTime;
                        if (dt < cutoffUtc) continue;
                        try
                        {
                            using var doc = JsonDocument.Parse(r[2]);
                            var d = doc.RootElement;
                            var role = r[0].Length > 0 ? r[0] : (d.TryGetProperty("role", out var rv) ? rv.GetString() ?? "" : "");
                            if (role != "assistant") continue;
                            var model = d.TryGetProperty("modelID", out var m1) ? (m1.GetString() ?? "").Trim() : "";
                            if (model.Length == 0 && d.TryGetProperty("model", out var mObj))
                            {
                                if (mObj.ValueKind == JsonValueKind.Object)
                                {
                                    if (mObj.TryGetProperty("modelID", out var m2)) model = (m2.GetString() ?? "").Trim();
                                    if (model.Length == 0 && mObj.TryGetProperty("id", out var m3)) model = (m3.GetString() ?? "").Trim();
                                }
                                else if (mObj.ValueKind == JsonValueKind.String) model = (mObj.GetString() ?? "").Trim();
                            }
                            if (!d.TryGetProperty("tokens", out var tok) || tok.ValueKind != JsonValueKind.Object) continue;
                            long inT = Int64Prop(tok, "input");
                            long outT = Int64Prop(tok, "output") + Int64Prop(tok, "reasoning");
                            long crT = 0, cwT = 0;
                            if (tok.TryGetProperty("cache", out var c) && c.ValueKind == JsonValueKind.Object)
                            {
                                crT = Int64Prop(c, "read"); cwT = Int64Prop(c, "write");
                            }
                            if (inT + outT + crT + cwT <= 0) continue;
                            AddB(map, "opencode", dt.ToString("yyyy-MM-dd'T'HH", CultureInfo.InvariantCulture), model, 1, inT, outT, crT, cwT);
                        }
                        catch { }
                    }
                }
                catch { }
                return [.. map.Values];
            }));
        }

        if (!excluding.Contains("dsh"))
        {
            var roots = DshHomes(home);
            if (roots.Count > 0)
            {
                var zstdExe = FindZstdExecutable();
                foreach (var dshRoot in roots)
                {
                    var sidCmp = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                    var parsedSessions = new HashSet<string>(sidCmp);
                    var sessionsRoot = Path.Combine(dshRoot, "sessions");
                    if (Directory.Exists(sessionsRoot))
                    {
                        foreach (var ws in SafeEnumDirs(sessionsRoot))
                        {
                            foreach (var sessDir in SafeEnumDirs(ws))
                            {
                                var sid = Path.GetFileName(sessDir);
                                var candidates = SafeEnumFiles(sessDir)
                                    .Where(f =>
                                    {
                                        var n = Path.GetFileName(f);
                                        return n.StartsWith("session", StringComparison.Ordinal)
                                            && (n.EndsWith(".jsonl", StringComparison.Ordinal) || n.EndsWith(".jsonl.zstd", StringComparison.Ordinal) || n.EndsWith(".jsonl.zst", StringComparison.Ordinal));
                                    })
                                    .OrderByDescending(f => { try { return File.GetLastWriteTimeUtc(f); } catch { return DateTime.MinValue; } })
                                    .ThenByDescending(Path.GetFileName, StringComparer.Ordinal);
                                bool sawOldFile = false;
                                foreach (var file in candidates)
                                {
                                    var name = Path.GetFileName(file);
                                    bool compressed = name.EndsWith(".jsonl.zstd", StringComparison.Ordinal) || name.EndsWith(".jsonl.zst", StringComparison.Ordinal);
                                    if (compressed && zstdExe == null) continue;
                                    if (FileSig(file) is not { } s)
                                    {
                                        if (File.Exists(file)) sawOldFile = true;
                                        continue;
                                    }
                                    if (useCache)
                                    {
                                        visited.Add(file);
                                        lock (CacheLock)
                                            if (LocalFileCache.TryGetValue(file, out var hit) && hit.Sig == s)
                                            {
                                                collected.AddRange(hit.Buckets);
                                                parsedSessions.Add(sid);
                                                break;
                                            }
                                    }
                                    string curModel = "";
                                    var map = new Dictionary<(string, string), RemoteAgentBucket>();
                                    void ParseLine(string raw)
                                    {
                                        if (string.IsNullOrWhiteSpace(raw)) return;
                                        try
                                        {
                                            using var doc = JsonDocument.Parse(raw);
                                            var o = doc.RootElement;
                                            var t = o.TryGetProperty("type", out var tv) ? tv.GetString() ?? "" : "";
                                            bool hasD = o.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object;
                                            if (t == "request/header" && hasD
                                                && d.TryGetProperty("header", out var hdr) && hdr.ValueKind == JsonValueKind.Object
                                                && hdr.TryGetProperty("config", out var cfg) && cfg.ValueKind == JsonValueKind.Object
                                                && cfg.TryGetProperty("model", out var hm) && hm.GetString() is { Length: > 0 } hms)
                                            {
                                                curModel = hms.Trim();
                                            }
                                            else if (t == "request/context" && hasD
                                                && d.TryGetProperty("model", out var cm) && cm.GetString() is { Length: > 0 } cms)
                                            {
                                                curModel = cms.Trim();
                                            }
                                            else if (t == "assistant/message" && hasD
                                                && d.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object
                                                && (ParseObjTs(o, "time") ?? ParseObjTs(o, "timestamp")) is { } dt
                                                && dt >= cutoffUtc)
                                            {
                                                long inT = Int64Any(u, "inputTokens", "uncachedInputTokens", "input_tokens");
                                                long outT = Int64Any(u, "outputTokens", "output_tokens");
                                                long crT = Int64Any(u, "cacheReadTokens", "cache_read_tokens", "cache_read_input_tokens");
                                                long cwT = Int64Any(u, "cacheWriteTokens", "cache_write_tokens", "cache_creation_tokens", "cache_creation_input_tokens");
                                                if (inT + outT + crT + cwT <= 0) return;
                                                string model = "";
                                                if (d.TryGetProperty("message", out var msgObj) && msgObj.ValueKind == JsonValueKind.Object
                                                    && msgObj.TryGetProperty("source", out var srcObj) && srcObj.ValueKind == JsonValueKind.Object
                                                    && srcObj.TryGetProperty("model", out var sm) && sm.GetString() is { Length: > 0 } sms)
                                                    model = sms.Trim();
                                                else if (d.TryGetProperty("model", out var dm) && dm.GetString() is { Length: > 0 } dms)
                                                    model = dms.Trim();
                                                else
                                                    model = curModel;
                                                AddB(map, "dsh", dt.ToString("yyyy-MM-dd'T'HH", CultureInfo.InvariantCulture), model, 1, inT, outT, crT, cwT);
                                            }
                                        }
                                        catch { }
                                    }
                                    bool complete;
                                    if (compressed) complete = StreamZstdLines(file, zstdExe!, ParseLine);
                                    else
                                    {
                                        try
                                        {
                                            foreach (var raw in ReadLinesSafe(file)) ParseLine(raw);
                                            complete = true;
                                        }
                                        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                                        {
                                            complete = false;
                                        }
                                    }
                                    if (!complete)
                                    {
                                        if (PreviousBuckets(file) is not { } old) continue;
                                        collected.AddRange(old);
                                        parsedSessions.Add(sid);
                                        break;
                                    }
                                    var parsed = map.Values.ToList();
                                    if (useCache) lock (CacheLock) LocalFileCache[file] = (s, parsed);
                                    collected.AddRange(parsed);
                                    parsedSessions.Add(sid);
                                    break;
                                }
                                if (!parsedSessions.Contains(sid) && sawOldFile) parsedSessions.Add(sid);
                            }
                        }
                    }

                    // 当机器未安装 zstd 或没有 jsonl 日志时，回退读明文 session_projcache 汇总缓存。
                    var projDir = Path.Combine(dshRoot, "storages", "session_projcache", "sessions");
                    if (Directory.Exists(projDir))
                    {
                        foreach (var file in SafeEnumFiles(projDir, "*.json"))
                        {
                            var sid = Path.GetFileNameWithoutExtension(file);
                            if (parsedSessions.Contains(sid)) continue;
                            collected.AddRange(CachedOrParse(file, false, () =>
                            {
                                try
                                {
                                    using var doc = JsonDocument.Parse(File.ReadAllText(file));
                                    var o = doc.RootElement;
                                    if (!o.TryGetProperty("record", out var rec) || rec.ValueKind != JsonValueKind.Object) return [];
                                    if (!rec.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Object) return [];
                                    if (!rows.TryGetProperty("tokenUsage", out var tu) || tu.ValueKind != JsonValueKind.Object
                                        || !tu.TryGetProperty("val", out var tuVal) || tuVal.ValueKind != JsonValueKind.Object
                                        || !tuVal.TryGetProperty("totals", out var totals) || totals.ValueKind != JsonValueKind.Object)
                                        return [];
                                    long inT = Int64Any(totals, "uncachedInputTokens", "inputTokens", "input_tokens");
                                    long outT = Int64Any(totals, "outputTokens", "output_tokens");
                                    long crT = Int64Any(totals, "cacheReadTokens", "cache_read_tokens", "cache_read_input_tokens");
                                    long cwT = Int64Any(totals, "cacheWriteTokens", "cache_write_tokens", "cache_creation_tokens", "cache_creation_input_tokens");
                                    if (inT + outT + crT + cwT <= 0) return [];
                                    DateTime? dt = null;
                                    if (rows.TryGetProperty("sessionListMetadata", out var meta) && meta.ValueKind == JsonValueKind.Object
                                        && meta.TryGetProperty("val", out var metaVal) && metaVal.ValueKind == JsonValueKind.Object)
                                        dt = ParseObjTs(metaVal, "lastPromptAt");
                                    if (dt == null && rec.TryGetProperty("identity", out var ident) && ident.ValueKind == JsonValueKind.Object)
                                        dt = ParseObjTs(ident, "createdAt");
                                    dt ??= new FileInfo(file).LastWriteTimeUtc;
                                    if (dt < cutoffUtc) return [];
                                    int calls = 1;
                                    if (rows.TryGetProperty("sessionStats", out var st) && st.ValueKind == JsonValueKind.Object
                                        && st.TryGetProperty("val", out var stVal) && stVal.ValueKind == JsonValueKind.Object)
                                    {
                                        int steps = (int)Int64Prop(stVal, "steps");
                                        int turns = (int)Int64Prop(stVal, "turns");
                                        calls = Math.Max(1, steps > 0 ? steps : turns);
                                    }
                                    string model = "";
                                    if (rows.TryGetProperty("modelSelection", out var ms) && ms.ValueKind == JsonValueKind.Object
                                        && ms.TryGetProperty("val", out var msVal) && msVal.ValueKind == JsonValueKind.Object
                                        && msVal.TryGetProperty("lastUsed", out var lu) && lu.ValueKind == JsonValueKind.Object
                                        && lu.TryGetProperty("model", out var lm) && lm.GetString() is { Length: > 0 } lms)
                                        model = lms.Trim();
                                    return [new RemoteAgentBucket("dsh", dt.Value.ToString("yyyy-MM-dd'T'HH", CultureInfo.InvariantCulture), model, calls, inT, outT, crT, cwT)];
                                }
                                catch { return []; }
                            }));
                        }
                    }
                }
            }
        }

        if (useCache) lock (CacheLock)
            foreach (var path in LocalFileCache.Keys.Where(k => !visited.Contains(k)).ToArray())
            {
                LocalFileCache.Remove(path);
                CodexCursors.Remove(path);
            }
        var merged = new Dictionary<(string Tool, string Hour, string Model), RemoteAgentBucket>();
        foreach (var b in collected)
        {
            var k = (b.Tool, b.HourUTC, b.Model);
            merged[k] = merged.TryGetValue(k, out var cur)
                ? cur with
                {
                    Calls = cur.Calls + b.Calls, InputTokens = cur.InputTokens + b.InputTokens,
                    OutputTokens = cur.OutputTokens + b.OutputTokens, CacheReadTokens = cur.CacheReadTokens + b.CacheReadTokens,
                    CacheWriteTokens = cur.CacheWriteTokens + b.CacheWriteTokens,
                }
                : b;
        }
        return [.. merged.Values];
    }

    static IEnumerable<string> SafeEnumDirs(string path)
    {
        IEnumerator<string> en;
        try { en = Directory.EnumerateDirectories(path).GetEnumerator(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DirectoryNotFoundException or System.Security.SecurityException)
        { yield break; }
        using (en)
        {
            while (true)
            {
                string current;
                try
                {
                    if (!en.MoveNext()) yield break;
                    current = en.Current;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or DirectoryNotFoundException or System.Security.SecurityException)
                { yield break; }
                yield return current;
            }
        }
    }

    static IEnumerable<string> SafeEnumFiles(string path, string pattern = "*")
    {
        IEnumerator<string> en;
        try { en = Directory.EnumerateFiles(path, pattern).GetEnumerator(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DirectoryNotFoundException or System.Security.SecurityException)
        { yield break; }
        using (en)
        {
            while (true)
            {
                string current;
                try
                {
                    if (!en.MoveNext()) yield break;
                    current = en.Current;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or DirectoryNotFoundException or System.Security.SecurityException)
                { yield break; }
                yield return current;
            }
        }
    }

    // 保留共享读写，I/O 失败由调用方处理，避免把半份日志当成正常 EOF。
    static IEnumerable<string> ReadLinesSafe(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        while (sr.ReadLine() is string line) yield return line;
    }

    static void FillLocalFallbackSummary(JsonObject msg, List<RemoteAgentBucket> buckets, DateTime now)
    {
        var todayDate = now.Date;
        var hours = new long[24];
        int mCalls = 0;
        long mIn = 0, mOut = 0, mCR = 0, mCW = 0;
        foreach (var b in buckets)
        {
            if (ParseUtcHour(b.HourUTC) is not { } utcDt) continue;
            var localDt = now.Kind == DateTimeKind.Utc ? utcDt : utcDt.ToLocalTime();
            long tok = b.InputTokens + b.OutputTokens + b.CacheReadTokens + b.CacheWriteTokens;
            mCalls += b.Calls; mIn += b.InputTokens; mOut += b.OutputTokens; mCR += b.CacheReadTokens; mCW += b.CacheWriteTokens;
            if (localDt.Date == todayDate && localDt.Hour is >= 0 and < 24) hours[localDt.Hour] += tok;
        }
        long mTotal = mIn + mOut + mCR + mCW;
        long mCacheable = mIn + mCR + mCW;
        msg["hours"] = new JsonArray(hours.Select(x => (JsonNode)x).ToArray());
        msg["month"] = new JsonObject
        {
            ["calls"] = mCalls, ["tokens"] = mTotal, ["in"] = mIn, ["out"] = mOut, ["cr"] = mCR, ["cw"] = mCW,
            ["cost"] = 0.0, ["sessions"] = 0, ["cache"] = mCacheable > 0 ? (int)Math.Round(mCR * 1000.0 / mCacheable) : 0,
        };
    }

    static readonly object CacheLock = new();
    static readonly Dictionary<bool, (string Key, DateTime At, JsonObject Msg, HashSet<string> Proxied, Dictionary<string, ModelPrice> Prices)> Cache = [];
    static (string Key, DateTime At, Dictionary<string, ModelPrice> Prices)? _priceCache;
    static readonly Dictionary<string, (string Sig, List<RemoteAgentBucket> Buckets)> LocalFileCache = [];

    static double Num(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;

    static List<string[]> Rows(SqliteConnection db, string sql)
    {
        var out_ = new List<string[]>();
        try
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var row = new string[r.FieldCount];
                for (var i = 0; i < r.FieldCount; i++)
                    row[i] = r.IsDBNull(i) ? "" : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture) ?? "";
                out_.Add(row);
            }
        }
        catch (Exception e) { DebugLog.Log("AI 用量：查询失败 " + e.Message); }
        return out_;
    }
}
