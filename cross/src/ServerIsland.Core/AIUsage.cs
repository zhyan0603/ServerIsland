using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace ServerIsland.Core;

/// AI 工具的用量统计，给副屏与 AgentIsland 的"AI 用量"页面用（与 Mac 版 AIUsage.swift 对应）。
/// 优先只读读取 CC Switch 的本地数据库；未安装 CC Switch 或未经过代理的工具，自动只读回退到底层会话日志。
public static class AIUsage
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

    public static JsonObject? Snapshot(DateTime? nowArg = null, bool dashboard = false) =>
        Snapshot(DatabasePath, AppPaths.Home, nowArg, dashboard);

    public static JsonObject? Snapshot(string dbPath, string? localHome, DateTime? nowArg = null, bool dashboard = false)
    {
        var now = nowArg ?? DateTime.Now;
        var cc = CcSwitchSnapshot(dbPath, now, dashboard);
        var excluded = new HashSet<string>(StringComparer.Ordinal);
        if (cc != null)
        {
            foreach (var p in cc.Value.ProxiedTools) excluded.Add(p);
            foreach (var (k, v) in cc.Value.Visibility)
                if (!v) excluded.Add(CanonicalTool(k));
        }
        if (localHome == null) return cc?.Msg;
        var direct = CollectLocalAgentBuckets(localHome, excluded, now, useCache: localHome == AppPaths.Home);
        if (direct.Count == 0) return cc?.Msg;
        var directSnap = RemoteSnapshot(direct, now, prices: cc?.Prices);
        var merged = MergedSnapshot(cc?.Msg, [directSnap]);
        if (cc == null && merged != null) FillLocalFallbackSummary(merged, direct, now);
        return merged;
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

    static string? CcSwitchFingerprint(string dbPath)
    {
        try
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1,
            }.ToString());
            db.Open();
            return string.Join("|", Rows(db, "SELECT COUNT(*), COALESCE(MAX(rowid), 0) FROM proxy_request_logs").FirstOrDefault() ?? []);
        }
        catch { return null; }
    }

    public static string CanonicalTool(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "claude-desktop" => "claude",
        "agy" => "antigravity",
        var s => s,
    };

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
            var visibilityKey = string.Join(",", visibility.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"));
            bool isDefault = dbPath == DatabasePath;
            var fingerprint = string.Join("|", Rows(db, "SELECT COUNT(*), COALESCE(MAX(rowid), 0) FROM proxy_request_logs").FirstOrDefault() ?? []) + "|" + now.Date.Ticks + "|" + visibilityKey;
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
            var cacheable = month[4] + month[6] + month[7];
            var todayCacheable = today[4] + today[6] + today[7];
            var toolsArray = Tools(db, todayStart, weekStart, dayIndexMap, end, filter, visibility, dashboard);
            var proxied = toolsArray.OfType<JsonObject>()
                .Where(row => (row["week"]?["tokens"]?.GetValue<long>() ?? 0) > 0 && row["app"]?.GetValue<string>() is { Length: > 0 })
                .Select(row => CanonicalTool(row["app"]!.GetValue<string>()))
                .ToHashSet(StringComparer.Ordinal);
            var msg = new JsonObject
            {
                ["t"] = "ai", ["src"] = "cc-switch", ["hasCost"] = true,
                ["today"] = new JsonObject
                {
                    ["calls"] = (int)today[0], ["ok"] = (int)today[1], ["err"] = (int)today[2], ["tokens"] = (long)today[3],
                    ["cost"] = Math.Round(today[8] * 1000) / 1000, ["ttft"] = (int)today[9],
                    ["cache"] = todayCacheable > 0 ? (int)Math.Round(today[6] * 1000 / todayCacheable) : 0,
                },
                ["week"] = new JsonObject { ["tokens"] = (long)week[3], ["cost"] = Math.Round(week[8] * 100) / 100 },
                ["month"] = new JsonObject
                {
                    ["calls"] = (int)month[0], ["tokens"] = (long)month[3], ["in"] = (long)month[4], ["out"] = (long)month[5],
                    ["cr"] = (long)month[6], ["cw"] = (long)month[7], ["cost"] = Math.Round(month[8] * 100) / 100, ["sessions"] = sessions,
                    ["cache"] = cacheable > 0 ? (int)Math.Round(month[6] * 1000 / cacheable) : 0,
                },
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
            if (dashboard)
            {
                var models = Rows(db, $"""
                    SELECT CASE WHEN LOWER(TRIM(l.model)) = 'unknown' THEN '' ELSE COALESCE(TRIM(l.model), '') END,
                      COUNT(*), COALESCE(SUM({real}), 0),
                      COALESCE(SUM(CASE WHEN {Streamed} THEN l.output_tokens END), 0),
                      COALESCE(SUM(CASE WHEN {Streamed} THEN l.latency_ms - l.first_token_ms END), 0),
                      COALESCE(SUM(CAST(l.total_cost_usd AS REAL)), 0)
                    FROM proxy_request_logs l WHERE l.created_at >= {todayStart} AND l.created_at <= {end} AND {filter}
                    GROUP BY 1 ORDER BY 3 DESC, 1
                    """);
                var duration = models.Sum(row => Num(row[4]));
                msg["dashboard"] = new JsonObject
                {
                    ["mix"] = new JsonArray((long)today[4], (long)today[5], (long)today[6], (long)today[7]),
                    ["models"] = new JsonArray(models.Select(row => (JsonNode)new JsonObject
                    {
                        ["model"] = row[0], ["calls"] = (int)Num(row[1]), ["tokens"] = (long)Num(row[2]),
                        ["cost"] = Math.Round(Num(row[5]) * 1000) / 1000,
                    }).ToArray()),
                    ["tps"] = duration > 0 ? (int)Math.Round(models.Sum(row => Num(row[3])) * 1000 / duration) : 0,
                };
            }
            var prices = LoadModelPrices(db);
            if (isDefault)
                lock (CacheLock)
                {
                    Cache[dashboard] = (fingerprint, now, (JsonObject)msg.DeepClone(), proxied, prices);
                    _priceCache = (fingerprint, now, prices);
                }
            return (msg, proxied, visibility, prices);
        }
        catch (Exception e)
        {
            DebugLog.Log("AI 用量：读取失败 " + e.Message);
            return null;
        }
    }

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

    static JsonArray Tools(SqliteConnection db, long todayStart, long weekStart, Dictionary<string, int> dayIndexMap, long end,
                           string filter, Dictionary<string, bool> visibility, bool dashboard)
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
                   + "COALESCE(SUM(l.output_tokens), 0)";
        Dictionary<string, double[]> ByTool(long start) =>
            Rows(db, $"SELECT {tool}, {sums} FROM proxy_request_logs l WHERE l.created_at >= {start} AND l.created_at <= {end} AND {filter} GROUP BY 1")
                .ToDictionary(r => r[0], r => r.Skip(1).Select(Num).ToArray());
        var today = ByTool(todayStart);
        var week = ByTool(weekStart);
        var days = new Dictionary<string, long[]>();
        foreach (var r in Rows(db, $"SELECT {tool}, date(l.created_at, 'unixepoch', 'localtime'), SUM({RealTotal}) FROM proxy_request_logs l WHERE l.created_at >= {weekStart} AND l.created_at <= {end} AND {filter} GROUP BY 1, 2"))
        {
            if (!dayIndexMap.TryGetValue(r[1], out var d)) continue;
            if (!days.TryGetValue(r[0], out var arr)) days[r[0]] = arr = new long[7];
            arr[d] += (long)Num(r[2]);
        }
        var list = new JsonArray();
        var active = week.Where(kv => canonicalVis.GetValueOrDefault(kv.Key, true))
            .OrderByDescending(kv => kv.Value[1]).ThenBy(kv => kv.Key, StringComparer.Ordinal);
        foreach (var (name, w) in active)
        {
            var t = today.GetValueOrDefault(name) ?? new double[10];
            var cacheable = t[3] + t[4] + t[5];
            var todayObj = new JsonObject
            {
                ["calls"] = (int)t[0], ["tokens"] = (long)t[1], ["cost"] = Math.Round(t[2] * 100) / 100,
                ["cache"] = cacheable > 0 ? (int)Math.Round(t[4] * 1000 / cacheable) : -1,
                ["ttft"] = (int)t[6], ["tps"] = t[8] > 0 ? (int)Math.Round(t[7] * 1000 / t[8]) : 0,
            };
            if (dashboard)
                todayObj["mix"] = new JsonArray((long)t[3], (long)t[9], (long)t[4], (long)t[5]);
            var o = new JsonObject
            {
                ["app"] = name, ["hasCost"] = true,
                ["today"] = todayObj,
                ["week"] = new JsonObject { ["tokens"] = (long)w[1], ["cost"] = Math.Round(w[2] * 100) / 100 },
                ["days"] = new JsonArray((days.GetValueOrDefault(name) ?? new long[7]).Select(x => (JsonNode)x).ToArray()),
            };
            var q = name.Replace("'", "''");
            if (dashboard)
            {
                var toolModels = Rows(db, $"""
                    SELECT CASE WHEN LOWER(TRIM(l.model)) = 'unknown' THEN '' ELSE COALESCE(TRIM(l.model), '') END,
                      COUNT(*), COALESCE(SUM({RealTotal}), 0), COALESCE(SUM(CAST(l.total_cost_usd AS REAL)), 0)
                    FROM proxy_request_logs l WHERE {tool} = '{q}' AND l.created_at >= {todayStart} AND l.created_at <= {end} AND {filter}
                    GROUP BY 1 ORDER BY 3 DESC, 1
                    """);
                o["models"] = new JsonArray(toolModels.Select(row => (JsonNode)new JsonObject
                {
                    ["model"] = row[0], ["calls"] = (int)Num(row[1]), ["tokens"] = (long)Num(row[2]),
                    ["cost"] = Math.Round(Num(row[3]) * 1000) / 1000,
                }).ToArray());
            }
            if (Rows(db, $"SELECT l.model, COUNT(*) FROM proxy_request_logs l WHERE {tool} = '{q}' AND l.created_at >= {weekStart} AND l.created_at <= {end} AND l.model <> '' AND {filter} GROUP BY l.model ORDER BY 2 DESC, 1 LIMIT 1").FirstOrDefault() is { } m)
                o["model"] = m[0].Length > 30 ? m[0][..29] + "…" : m[0];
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
            if (enabled && !week.ContainsKey(name)) list.Add(new JsonObject { ["app"] = name });
        return list;
    }

    public static Dictionary<string, ModelPrice> LoadModelPrices(SqliteConnection db)
    {
        var prices = new Dictionary<string, ModelPrice>(StringComparer.Ordinal);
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
                  COALESCE(SUM(CAST(l.total_cost_usd AS REAL)), 0)
                FROM proxy_request_logs l
                WHERE l.status_code >= 200 AND l.status_code < 300
                  AND CAST(l.total_cost_usd AS REAL) > 0
                  AND TRIM(COALESCE(l.model, '')) <> '' AND LOWER(TRIM(l.model)) <> 'unknown'
                GROUP BY 1
                """;
            foreach (var r in Rows(db, sql))
            {
                if (r.Length < 12) continue;
                double inC = Num(r[1]), inT = Num(r[2]), outC = Num(r[3]), outT = Num(r[4]);
                double crC = Num(r[5]), crT = Num(r[6]), cwC = Num(r[7]), cwT = Num(r[8]);
                bool anyCR = Num(r[9]) > 0, anyCW = Num(r[10]) > 0;
                double inR = inT > 0 ? inC / inT : 0;
                double outR = outT > 0 ? outC / outT : (inR > 0 ? inR * 5.0 : 0);
                double crR = crT > 0 ? crC / crT : (anyCR ? 0 : (inR > 0 ? inR * 0.1 : 0));
                double cwR = cwT > 0 ? cwC / cwT : (anyCW ? 0 : (inR > 0 ? inR * 1.25 : 0));
                if (inR > 0 || outR > 0 || crR > 0 || cwR > 0)
                    prices[r[0]] = new ModelPrice(inR, outR, crR, cwR);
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
                double cost = Num(r[1]), inT = Num(r[2]), outT = Num(r[3]), crT = Num(r[4]), cwT = Num(r[5]);
                double units = inT + 5.0 * outT + 0.1 * crT + 1.25 * cwT;
                if (cost <= 0 || units <= 0) continue;
                double b = cost / units;
                prices[r[0]] = new ModelPrice(b, b * 5.0, b * 0.1, b * 1.25);
            }
        }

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
                double scale = inCol.Contains("per_token") ? 1.0 : 1_000_000.0;
                var crExpr = crCol != null ? $"COALESCE(CAST({crCol} AS REAL), 0)" : "0";
                var cwExpr = cwCol != null ? $"COALESCE(CAST({cwCol} AS REAL), 0)" : "0";
                foreach (var r in Rows(db, $"SELECT LOWER(TRIM({idCol})), COALESCE(CAST({inCol} AS REAL), 0), COALESCE(CAST({outCol} AS REAL), 0), {crExpr}, {cwExpr} FROM model_pricing WHERE TRIM(COALESCE({idCol}, '')) <> ''"))
                {
                    if (r.Length < 5) continue;
                    double inR = Num(r[1]) / scale, outR = Num(r[2]) / scale, crR = Num(r[3]) / scale, cwR = Num(r[4]) / scale;
                    if (inR > 0 || outR > 0) prices[r[0]] = new ModelPrice(inR, outR, crR, cwR);
                }
            }
        }
        return prices;
    }

    public static ModelPrice? MatchModelPrice(string rawModel, IReadOnlyDictionary<string, ModelPrice>? prices)
    {
        if (prices == null || prices.Count == 0) return null;
        var raw = rawModel.Trim().ToLowerInvariant();
        if (raw.Length == 0 || raw == "unknown") return null;
        static List<string> CleanVariants(string s)
        {
            var list = new List<string> { s };
            var slash = s.IndexOf('/');
            if (slash >= 0 && slash + 1 < s.Length) list.Add(s[(slash + 1)..]);
            for (int i = 0, len = list.Count; i < len; i++)
            {
                var b = list[i];
                var noTag = Regex.Replace(b, @"\[[^\]]+\]$", "");
                if (noTag != b) list.Add(noTag);
                var noDate = Regex.Replace(noTag, @"[-@]\d{8}$", "");
                if (noDate != noTag) list.Add(noDate);
                var dots = noDate.Replace('.', '-');
                if (dots != noDate) list.Add(dots);
            }
            return list;
        }
        var candidates = CleanVariants(raw);
        foreach (var c in candidates)
            if (prices.TryGetValue(c, out var hit)) return hit;

        var strippedPrices = new Dictionary<string, ModelPrice>(StringComparer.Ordinal);
        var ambiguous = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (k, v) in prices)
        {
            var slash = k.IndexOf('/');
            var sk = slash >= 0 && slash + 1 < k.Length ? k[(slash + 1)..] : k;
            var noDate = Regex.Replace(sk, @"[-@]\d{8}$", "").Replace('.', '-');
            if (strippedPrices.ContainsKey(noDate)) ambiguous.Add(noDate);
            else strippedPrices[noDate] = v;
        }
        foreach (var c in candidates)
            if (!ambiguous.Contains(c) && strippedPrices.TryGetValue(c, out var hit)) return hit;
        return null;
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
        public long WeekTokens;
        public double WeekCost;
        public bool HasCost;
        public int TodayCalls;
        public double TodayCost;
        public long TodayIn, TodayOut, TodayCR, TodayCW;
        public readonly Dictionary<string, (int Calls, long Tokens, double Cost, bool CostKnown)> Models = [];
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
        long weekTokens = 0, weekIn = 0, weekOut = 0, weekCR = 0, weekCW = 0;
        double weekCost = 0, todayCost = 0;
        int weekCalls = 0;
        bool anyTodayCost = false, anyTodayMissing = false, anyWeekCost = hasCost;
        int todayCalls = 0;
        long todayIn = 0, todayOut = 0, todayCR = 0, todayCW = 0;
        var modelStats = new Dictionary<string, (int Calls, long Tokens, double Cost, bool CostKnown)>();
        var perTool = new Dictionary<string, ToolAgg>();

        foreach (var b in buckets)
        {
            if (ParseUtcHour(b.HourUTC) is not { } utcDt) continue;
            var localDt = useUtcDay ? utcDt : utcDt.ToLocalTime();
            int dayIdx = (localDt.Date - weekStart.Date).Days;
            if (dayIdx is < 0 or >= 7) continue;
            long total = b.InputTokens + b.OutputTokens + b.CacheReadTokens + b.CacheWriteTokens;
            var tool = string.IsNullOrEmpty(b.Tool) ? "antigravity" : CanonicalTool(b.Tool);
            var matched = MatchModelPrice(b.Model, prices);
            double bCost = matched?.CostFor(b) ?? 0;
            days[dayIdx] += total;
            weekTokens += total;
            weekCalls += b.Calls;
            weekIn += b.InputTokens;
            weekOut += b.OutputTokens;
            weekCR += b.CacheReadTokens;
            weekCW += b.CacheWriteTokens;

            if (!perTool.TryGetValue(tool, out var ta)) perTool[tool] = ta = new ToolAgg();
            ta.Days[dayIdx] += total;
            ta.WeekTokens += total;
            if (matched != null)
            {
                weekCost += bCost;
                anyWeekCost = true;
                ta.WeekCost += bCost;
                ta.HasCost = true;
            }

            if (dayIdx == 6)
            {
                todayCalls += b.Calls;
                todayIn += b.InputTokens; todayOut += b.OutputTokens; todayCR += b.CacheReadTokens; todayCW += b.CacheWriteTokens;
                if (matched != null) { todayCost += bCost; anyTodayCost = true; ta.TodayCost += bCost; }
                else if (total > 0) anyTodayMissing = true;
                var name = b.Model.Equals("unknown", StringComparison.OrdinalIgnoreCase) ? "" : b.Model;
                bool hasCur = modelStats.TryGetValue(name, out var cur);
                bool known = (!hasCur || cur.CostKnown) && matched != null;
                modelStats[name] = (cur.Calls + b.Calls, cur.Tokens + total, cur.Cost + bCost, known);

                ta.TodayCalls += b.Calls;
                ta.TodayIn += b.InputTokens; ta.TodayOut += b.OutputTokens; ta.TodayCR += b.CacheReadTokens; ta.TodayCW += b.CacheWriteTokens;
                bool hasTCur = ta.Models.TryGetValue(name, out var tcur);
                bool tknown = (!hasTCur || tcur.CostKnown) && matched != null;
                ta.Models[name] = (tcur.Calls + b.Calls, tcur.Tokens + total, tcur.Cost + bCost, tknown);
            }
        }

        long todayTotal = todayIn + todayOut + todayCR + todayCW;
        long cacheable = todayIn + todayCR + todayCW;
        int cachePermille = cacheable > 0 ? (int)Math.Round(todayCR * 1000.0 / cacheable) : 0;
        static JsonArray MakeModels(Dictionary<string, (int Calls, long Tokens, double Cost, bool CostKnown)> dict) =>
            new(dict.OrderByDescending(kv => kv.Value.Tokens).ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv =>
                {
                    var obj = new JsonObject { ["model"] = kv.Key, ["calls"] = kv.Value.Calls, ["tokens"] = kv.Value.Tokens };
                    if (kv.Value.CostKnown) obj["cost"] = Math.Round(kv.Value.Cost * 1000) / 1000;
                    return (JsonNode)obj;
                }).ToArray());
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
                return (JsonNode)new JsonObject
                {
                    ["app"] = kv.Key, ["hasCost"] = ta.HasCost || hasCost,
                    ["today"] = new JsonObject
                    {
                        ["calls"] = ta.TodayCalls, ["tokens"] = tt, ["cost"] = Math.Round(ta.TodayCost * 1000) / 1000,
                        ["cache"] = tCache, ["ttft"] = 0, ["tps"] = 0,
                        ["mix"] = new JsonArray(ta.TodayIn, ta.TodayOut, ta.TodayCR, ta.TodayCW),
                    },
                    ["week"] = new JsonObject { ["tokens"] = ta.WeekTokens, ["cost"] = Math.Round(ta.WeekCost * 100) / 100 },
                    ["days"] = new JsonArray(ta.Days.Select(x => (JsonNode)x).ToArray()),
                    ["models"] = MakeModels(ta.Models),
                };
            }).ToArray());

        return new JsonObject
        {
            ["t"] = "ai", ["src"] = "remote", ["hasCost"] = overallHasCost, ["partialCost"] = isPartial,
            ["today"] = new JsonObject { ["calls"] = todayCalls, ["tokens"] = todayTotal, ["cost"] = Math.Round(todayCost * 1000) / 1000, ["cache"] = cachePermille },
            ["week"] = new JsonObject
            {
                ["tokens"] = weekTokens, ["cost"] = Math.Round(weekCost * 100) / 100,
                ["calls"] = weekCalls, ["mix"] = new JsonArray(weekIn, weekOut, weekCR, weekCW),
            },
            ["days"] = new JsonArray(days.Select(x => (JsonNode)x).ToArray()),
            ["dashboard"] = new JsonObject
            {
                ["mix"] = new JsonArray(todayIn, todayOut, todayCR, todayCW),
                ["models"] = MakeModels(modelStats),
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

        int todayCalls = 0;
        long todayTokens = 0, weekTokens = 0;
        double todayCost = 0, weekCost = 0, tpsWeighted = 0;
        int tpsWeight = 0;
        var mix = new long[4];
        var days = new long[7];
        var models = new Dictionary<string, (int Calls, long Tokens, double Cost, bool CostKnown)>();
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

            todayCalls += srcCalls; todayTokens += srcTodayTok; todayCost += tc;
            weekTokens += srcWeekTok; weekCost += wc;
            if (d?["mix"] is JsonArray ma && ma.Count == 4)
                for (int i = 0; i < 4; i++) mix[i] += ma[i]?.GetValue<long>() ?? 0;
            if (src["days"] is JsonArray da && da.Count == 7)
                for (int i = 0; i < 7; i++) days[i] += da[i]?.GetValue<long>() ?? 0;
            int speed = d?["tps"]?.GetValue<int>() ?? 0;
            if (speed > 0) { int wc0 = Math.Max(1, srcCalls); tpsWeighted += speed * wc0; tpsWeight += wc0; }
            foreach (var entry in (d?["models"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var name = entry["model"]?.GetValue<string>() ?? "";
                var cur = models.GetValueOrDefault(name);
                double? ec = entry["cost"] != null ? entry["cost"]!.GetValue<double>() : null;
                bool known = cur.CostKnown || ec != null;
                models[name] = (cur.Calls + (entry["calls"]?.GetValue<int>() ?? 0),
                    cur.Tokens + (entry["tokens"]?.GetValue<long>() ?? 0),
                    cur.Cost + (ec ?? 0), known);
            }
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
        var sortedTools = toolRows.Values
            .OrderByDescending(r => r["week"]?["tokens"]?.GetValue<long>() ?? 0)
            .ThenBy(r => r["app"]?.GetValue<string>() ?? "", StringComparer.Ordinal)
            .Select(r => (JsonNode)r).ToArray();
        var merged = new JsonObject
        {
            ["t"] = "ai", ["src"] = "merged", ["hasCost"] = anyCost, ["partialCost"] = anyCost && anyCostless,
            ["today"] = new JsonObject { ["calls"] = todayCalls, ["tokens"] = todayTokens, ["cost"] = Math.Round(todayCost * 100) / 100, ["cache"] = cachePermille },
            ["week"] = new JsonObject { ["tokens"] = weekTokens, ["cost"] = Math.Round(weekCost * 100) / 100 },
            ["days"] = new JsonArray(days.Select(x => (JsonNode)x).ToArray()),
            ["dashboard"] = new JsonObject
            {
                ["mix"] = new JsonArray(mix.Select(x => (JsonNode)x).ToArray()),
                ["models"] = new JsonArray(models.OrderByDescending(kv => kv.Value.Tokens).ThenBy(kv => kv.Key, StringComparer.Ordinal)
                    .Select(kv =>
                    {
                        var o = new JsonObject { ["model"] = kv.Key, ["calls"] = kv.Value.Calls, ["tokens"] = kv.Value.Tokens };
                        if (kv.Value.CostKnown) o["cost"] = Math.Round(kv.Value.Cost * 1000) / 1000;
                        return (JsonNode)o;
                    }).ToArray()),
                ["tps"] = tpsWeight > 0 ? (int)Math.Round(tpsWeighted / tpsWeight) : 0,
            },
            ["tools"] = new JsonArray(sortedTools),
        };
        if (local != null)
            foreach (var k in new[] { "hours", "month", "apps", "latest", "top" })
                if (local[k] is { } n) merged[k] = n.DeepClone();
        return merged;
    }

    static JsonObject MergeToolRow(JsonObject a, JsonObject b)
    {
        var ta = a["today"] as JsonObject; var tb = b["today"] as JsonObject;
        var wa = a["week"] as JsonObject; var wb = b["week"] as JsonObject;
        var mix = new long[4];
        foreach (var m in new[] { ta?["mix"] as JsonArray, tb?["mix"] as JsonArray })
            if (m != null && m.Count == 4) for (int i = 0; i < 4; i++) mix[i] += m[i]?.GetValue<long>() ?? 0;
        var days = new long[7];
        foreach (var ds in new[] { a["days"] as JsonArray, b["days"] as JsonArray })
            if (ds != null && ds.Count == 7) for (int i = 0; i < 7; i++) days[i] += ds[i]?.GetValue<long>() ?? 0;
        var models = new Dictionary<string, (int Calls, long Tokens, double Cost)>();
        foreach (var entry in (a["models"] as JsonArray ?? []).Concat(b["models"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var name = entry["model"]?.GetValue<string>() ?? "";
            var cur = models.GetValueOrDefault(name);
            models[name] = (cur.Calls + (entry["calls"]?.GetValue<int>() ?? 0),
                cur.Tokens + (entry["tokens"]?.GetValue<long>() ?? 0),
                cur.Cost + (entry["cost"]?.GetValue<double>() ?? 0));
        }
        long cacheable = mix[0] + mix[2] + mix[3];
        int cache = cacheable > 0 ? (int)Math.Round(mix[2] * 1000.0 / cacheable) : -1;
        int tpsA = ta?["tps"]?.GetValue<int>() ?? 0, tpsB = tb?["tps"]?.GetValue<int>() ?? 0;
        int cA = Math.Max(1, ta?["calls"]?.GetValue<int>() ?? 0), cB = Math.Max(1, tb?["calls"]?.GetValue<int>() ?? 0);
        int tps = tpsA > 0 && tpsB > 0 ? (tpsA * cA + tpsB * cB) / (cA + cB) : Math.Max(tpsA, tpsB);
        bool hasCost = (a["hasCost"]?.GetValue<bool>() ?? false) || (b["hasCost"]?.GetValue<bool>() ?? false);
        return new JsonObject
        {
            ["app"] = a["app"]?.GetValue<string>() ?? "", ["hasCost"] = hasCost,
            ["today"] = new JsonObject
            {
                ["calls"] = (ta?["calls"]?.GetValue<int>() ?? 0) + (tb?["calls"]?.GetValue<int>() ?? 0),
                ["tokens"] = (ta?["tokens"]?.GetValue<long>() ?? 0) + (tb?["tokens"]?.GetValue<long>() ?? 0),
                ["cost"] = Math.Round(((ta?["cost"]?.GetValue<double>() ?? 0) + (tb?["cost"]?.GetValue<double>() ?? 0)) * 100) / 100,
                ["cache"] = cache, ["tps"] = tps,
                ["mix"] = new JsonArray(mix.Select(x => (JsonNode)x).ToArray()),
            },
            ["week"] = new JsonObject
            {
                ["tokens"] = (wa?["tokens"]?.GetValue<long>() ?? 0) + (wb?["tokens"]?.GetValue<long>() ?? 0),
                ["cost"] = Math.Round(((wa?["cost"]?.GetValue<double>() ?? 0) + (wb?["cost"]?.GetValue<double>() ?? 0)) * 100) / 100,
            },
            ["days"] = new JsonArray(days.Select(x => (JsonNode)x).ToArray()),
            ["models"] = new JsonArray(models.OrderByDescending(kv => kv.Value.Tokens).ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => (JsonNode)new JsonObject
                {
                    ["model"] = kv.Key, ["calls"] = kv.Value.Calls, ["tokens"] = kv.Value.Tokens,
                    ["cost"] = Math.Round(kv.Value.Cost * 1000) / 1000,
                }).ToArray()),
        };
    }

    static DateTime? ParseUtcHour(string raw) =>
        raw.Length >= 13 && DateTime.TryParseExact(raw[..13], "yyyy-MM-dd'T'HH", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt)
            ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : null;

    // MARK: - 本机直读日志（未走 CC Switch 代理的工具的只读兜底统计）

    static string? OpenCodeDbPath(string home)
    {
        var xdg = Path.Combine(home, ".local", "share", "opencode", "opencode.db");
        if (File.Exists(xdg)) return xdg;
        if (home == AppPaths.Home && OperatingSystem.IsWindows())
        {
            var win = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "opencode", "opencode.db");
            if (File.Exists(win)) return win;
        }
        return null;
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
        return dirs.Any(Directory.Exists) || OpenCodeDbPath(home) != null;
    }

    static List<RemoteAgentBucket> CollectLocalAgentBuckets(string home, HashSet<string> excluding, DateTime now, bool useCache)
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

        List<RemoteAgentBucket> CachedOrParse(string path, bool wal, Func<List<RemoteAgentBucket>> parse)
        {
            if (FileSig(path, wal) is not { } s) return [];
            if (useCache)
            {
                lock (CacheLock)
                    if (LocalFileCache.TryGetValue(path, out var hit) && hit.Sig == s) return hit.Buckets;
            }
            var parsed = parse();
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
                foreach (var dir in Directory.EnumerateDirectories(brain))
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
                foreach (var proj in Directory.EnumerateDirectories(claudeRoot))
                {
                    foreach (var file in Directory.EnumerateFiles(proj, "*.jsonl"))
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
                    foreach (var file in Directory.EnumerateFiles(dir, "*.jsonl"))
                    {
                        if (!seen.Add(file)) continue;
                        collected.AddRange(CachedOrParse(file, false, () =>
                        {
                            string model = "";
                            long prevI = 0, prevC = 0, prevO = 0;
                            var map = new Dictionary<(string, string), RemoteAgentBucket>();
                            foreach (var raw in ReadLinesSafe(file))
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
                            return [.. map.Values];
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
                    var cols = Rows(odb, "PRAGMA table_info(message)").Where(r => r.Length > 1).Select(r => r[1]).ToHashSet();
                    if (!cols.Contains("session_id") || !cols.Contains("time_created") || !cols.Contains("data")) return [];
                    double mx = Num(Rows(odb, "SELECT MAX(time_created) FROM message").FirstOrDefault()?.FirstOrDefault() ?? "0");
                    long cutUnix = new DateTimeOffset(cutoffUtc).ToUnixTimeSeconds();
                    long cutArg = mx > 1e12 ? cutUnix * 1000 : cutUnix;
                    foreach (var r in Rows(odb, $"SELECT time_created, data FROM message WHERE time_created >= {cutArg}"))
                    {
                        if (r.Length < 2) continue;
                        double tc = Num(r[0]);
                        var dt = DateTimeOffset.FromUnixTimeMilliseconds((long)(tc > 1e12 ? tc : tc * 1000)).UtcDateTime;
                        if (dt < cutoffUtc) continue;
                        try
                        {
                            using var doc = JsonDocument.Parse(r[1]);
                            var d = doc.RootElement;
                            if (!d.TryGetProperty("role", out var rv) || rv.GetString() != "assistant") continue;
                            var model = d.TryGetProperty("modelID", out var m1) ? (m1.GetString() ?? "").Trim() : "";
                            if (model.Length == 0 && d.TryGetProperty("model", out var mObj) && mObj.ValueKind == JsonValueKind.Object
                                && mObj.TryGetProperty("modelID", out var m2)) model = (m2.GetString() ?? "").Trim();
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

    static IEnumerable<string> ReadLinesSafe(string path)
    {
        try { return File.ReadLines(path); } catch { return []; }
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
