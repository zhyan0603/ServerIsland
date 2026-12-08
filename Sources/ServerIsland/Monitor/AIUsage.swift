import Foundation
import SQLite3

/// AI 工具的用量统计，给 USB 副屏的"AI 用量"页面用。数据来自 CC Switch 的本地数据库（只读打开，不改任何东西）。
/// 统计口径（去重规则、各家 input token 的含义）移植自 wangjian124/cc-usage-display 的 companion/metrics.py（MIT），
/// 它和 CC Switch 自己的面板保持一致。
enum AIUsage {
    static var databasePath: String { NSHomeDirectory() + "/.cc-switch/cc-switch.db" }

    static var available: Bool {
        FileManager.default.isReadableFile(atPath: databasePath) || hasLocalAgentLogs(home: NSHomeDirectory())
    }

    /// 这些工具的 input_tokens 包含缓存部分，要扣掉才是"新输入"。
    private static let cacheInclusiveApps = ["codex", "gemini", "grokbuild"]
    private static let streamed = "l.latency_ms > l.first_token_ms AND l.first_token_ms > 0 AND l.output_tokens > 0"
    private static let sessionSources = ["session_log", "codex_session", "gemini_session", "opencode_session"]

    private static var freshInput: String {
        let apps = cacheInclusiveApps.map { "'\($0)'" }.joined(separator: ", ")
        return """
        CASE WHEN input_token_semantics = 2 THEN input_tokens \
        WHEN app_type IN (\(apps)) AND input_token_semantics = 1 AND input_tokens >= (cache_read_tokens + cache_creation_tokens) \
        THEN input_tokens - cache_read_tokens - cache_creation_tokens \
        WHEN app_type IN (\(apps)) AND input_token_semantics = 0 AND input_tokens >= cache_read_tokens \
        THEN input_tokens - cache_read_tokens ELSE input_tokens END
        """
    }

    private static var realTotal: String { "((\(freshInput)) + output_tokens + cache_read_tokens + cache_creation_tokens)" }

    struct ModelPrice: Equatable {
        var inputPerToken: Double
        var outputPerToken: Double
        var cacheReadPerToken: Double
        var cacheWritePerToken: Double

        func cost(for b: RemoteAgentBucket) -> Double {
            Double(b.inputTokens) * inputPerToken
                + Double(b.outputTokens) * outputPerToken
                + Double(b.cacheReadTokens) * cacheReadPerToken
                + Double(b.cacheWriteTokens) * cacheWritePerToken
        }
    }

    private static var canonicalAppSQL: String {
        "(CASE WHEN l.app_type = 'claude-desktop' THEN 'claude' WHEN l.app_type = 'agy' THEN 'antigravity' ELSE l.app_type END)"
    }

    /// 从本地会话日志导入的行，如果 10 分钟内有一条相同用量的代理请求，就是同一次调用，不重复计。
    private static var effectiveFilter: String {
        let source = "COALESCE(l.data_source, 'proxy')"
        let sessions = sessionSources.map { "'\($0)'" }.joined(separator: ", ")
        let sessionOnly = "'codex_session', 'gemini_session', 'opencode_session'"
        return """
        NOT (\(source) IN (\(sessions)) AND EXISTS (
          SELECT 1 FROM proxy_request_logs p
          WHERE COALESCE(p.data_source, 'proxy') = 'proxy' AND p.status_code >= 200 AND p.status_code < 300
            AND p.app_type IN (l.app_type,
              CASE WHEN l.app_type = 'claude' THEN 'claude-desktop'
                   WHEN l.app_type = 'antigravity' THEN 'agy'
                   WHEN l.app_type = 'agy' THEN 'antigravity'
                   ELSE l.app_type END)
            AND p.input_tokens = l.input_tokens AND p.output_tokens = l.output_tokens AND p.cache_read_tokens = l.cache_read_tokens
            AND (p.cache_creation_tokens = l.cache_creation_tokens
                 OR (l.cache_creation_tokens = 0 AND \(source) IN (\(sessionOnly)))
                 OR (p.cache_creation_tokens = 0 AND p.input_token_semantics = 0 AND \(source) = 'codex_session'))
            AND p.created_at BETWEEN l.created_at - 600 AND l.created_at + 600
            AND (LOWER(p.model) = LOWER(l.model) OR LOWER(p.model) = 'unknown' OR LOWER(l.model) = 'unknown')))
        """
    }

    /// 读一次，返回 `ai` 快照（CC Switch SQLite 优先，未经过代理的工具自动回退读本机只读会话日志）。
    static func snapshot(now: Date = Date(), dashboard: Bool = false) -> [String: Any]? {
        snapshot(databasePath: databasePath, localHome: NSHomeDirectory(), now: now, dashboard: dashboard)
    }

    static func snapshot(databasePath dbPath: String, localHome: String?, now: Date = Date(),
                         dashboard: Bool = false, calendar: Calendar = .current) -> [String: Any]? {
        let localRes = ccSwitchSnapshot(databasePath: dbPath, now: now, dashboard: dashboard, calendar: calendar)
        let excluded: Set<String>
        if let local = localRes {
            let hidden = Set(local.visibility.filter { !$0.value }.map { canonicalTool($0.key) })
            excluded = local.proxiedTools.union(hidden)
        } else {
            excluded = []
        }
        guard let localHome else { return localRes?.msg }
        let directBuckets = collectLocalAgentBuckets(home: localHome, excluding: excluded, now: now, useCache: localHome == NSHomeDirectory())
        if directBuckets.isEmpty { return localRes?.msg }
        let directSnap = remoteSnapshot(from: directBuckets, now: now, calendar: calendar, prices: localRes?.prices ?? [:])
        var base = mergedSnapshot(local: localRes?.msg, remotes: [directSnap])
        if localRes == nil, var msg = base {
            // 无 CC Switch 时补齐 hours 与 month，供副屏使用。
            fillLocalFallbackSummary(&msg, buckets: directBuckets, now: now, calendar: calendar)
            base = msg
        }
        return base
    }

    /// 读取本机 CC Switch 数据库里的模型单价表（供远端与本机直读模型估算费用）。
    static func modelPrices(databasePath dbPath: String = databasePath) -> [String: ModelPrice] {
        guard FileManager.default.isReadableFile(atPath: dbPath) else { return [:] }
        if dbPath == databasePath {
            let fp = ccSwitchFingerprint(databasePath: dbPath)
            cacheLock.lock()
            if let c = priceCache, let fp, c.key == fp, Date().timeIntervalSince(c.at) < 600 {
                let p = c.prices
                cacheLock.unlock()
                return p
            }
            cacheLock.unlock()
        }
        var db: OpaquePointer?
        guard sqlite3_open_v2(dbPath, &db, SQLITE_OPEN_READONLY, nil) == SQLITE_OK, let db else {
            sqlite3_close(db)
            return [:]
        }
        defer { sqlite3_close(db) }
        sqlite3_busy_timeout(db, 2000)
        let prices = loadModelPrices(db)
        if dbPath == databasePath, let fp = ccSwitchFingerprint(databasePath: dbPath) {
            cacheLock.lock()
            priceCache = (fp, Date(), prices)
            cacheLock.unlock()
        }
        return prices
    }

    private static func ccSwitchFingerprint(databasePath dbPath: String) -> String? {
        var db: OpaquePointer?
        guard sqlite3_open_v2(dbPath, &db, SQLITE_OPEN_READONLY, nil) == SQLITE_OK, let db else {
            sqlite3_close(db)
            return nil
        }
        defer { sqlite3_close(db) }
        sqlite3_busy_timeout(db, 1000)
        return (rows(db, "SELECT COUNT(*), COALESCE(MAX(rowid), 0) FROM proxy_request_logs").first ?? []).joined(separator: "|")
    }

    nonisolated static func canonicalTool(_ raw: String) -> String {
        switch raw.trimmingCharacters(in: .whitespaces).lowercased() {
        case "claude-desktop": return "claude"
        case "agy": return "antigravity"
        case let s: return s
        }
    }

    private static func ccSwitchSnapshot(databasePath dbPath: String, now: Date, dashboard: Bool,
                                         calendar cal: Calendar) -> (msg: [String: Any], proxiedTools: Set<String>, visibility: [String: Bool], prices: [String: ModelPrice])? {
        guard FileManager.default.isReadableFile(atPath: dbPath) else { return nil }
        var db: OpaquePointer?
        guard sqlite3_open_v2(dbPath, &db, SQLITE_OPEN_READONLY, nil) == SQLITE_OK, let db else {
            sqlite3_close(db)
            return nil
        }
        defer { sqlite3_close(db) }
        sqlite3_busy_timeout(db, 2000)
        // CC Switch 写入新请求时，模型表和总数仍需来自同一批记录。
        guard !dashboard || sqlite3_exec(db, "BEGIN DEFERRED", nil, nil, nil) == SQLITE_OK else { return nil }
        let visibility = visibleApps(databasePath: dbPath)
        let visibilityKey = visibility.keys.sorted().map { "\($0)=\(visibility[$0] == true)" }.joined(separator: ",")
        let isDefaultDB = dbPath == databasePath
        let fingerprint = (rows(db, "SELECT COUNT(*), COALESCE(MAX(rowid), 0) FROM proxy_request_logs").first ?? []).joined(separator: "|")
            + "|" + String(Int(cal.startOfDay(for: now).timeIntervalSince1970)) + "|" + visibilityKey
        if isDefaultDB {
            cacheLock.lock()
            if let c = cache[dashboard], c.key == fingerprint, now.timeIntervalSince(c.at) < 600 {
                let p = c.proxied
                let m = c.msg
                let pr = c.prices
                cacheLock.unlock()
                return (m, p, visibility, pr)
            }
            cacheLock.unlock()
        }

        let todayDate = cal.startOfDay(for: now)
        let weekStartDate = cal.date(byAdding: .day, value: -6, to: todayDate) ?? todayDate
        let monthStartDate = cal.date(byAdding: .day, value: -29, to: todayDate) ?? todayDate
        let todayStart = Int(todayDate.timeIntervalSince1970)
        let weekStart = Int(weekStartDate.timeIntervalSince1970)
        let monthStart = Int(monthStartDate.timeIntervalSince1970)
        let end = Int(now.timeIntervalSince1970)
        let filter = effectiveFilter

        func aggregate(_ start: Int) -> [Double] {
            let sql = """
            SELECT COUNT(*),
              COALESCE(SUM(CASE WHEN l.status_code >= 200 AND l.status_code < 300 THEN 1 ELSE 0 END), 0),
              COALESCE(SUM(CASE WHEN l.status_code >= 400 THEN 1 ELSE 0 END), 0),
              COALESCE(SUM(\(realTotal)), 0), COALESCE(SUM(\(freshInput)), 0), COALESCE(SUM(l.output_tokens), 0),
              COALESCE(SUM(l.cache_read_tokens), 0), COALESCE(SUM(l.cache_creation_tokens), 0),
              COALESCE(SUM(CAST(l.total_cost_usd AS REAL)), 0),
              COALESCE(AVG(CASE WHEN l.first_token_ms > 0 THEN l.first_token_ms END), 0)
            FROM proxy_request_logs l WHERE l.created_at >= \(start) AND l.created_at <= \(end) AND \(filter)
            """
            return rows(db, sql).first.map { $0.map { Double($0) ?? 0 } } ?? Array(repeating: 0, count: 10)
        }
        let today = aggregate(todayStart)
        let month = aggregate(monthStart)
        guard today.count == 10, month.count == 10 else { return nil }
        let week = aggregate(weekStart)

        // 用本地日历日期映射（避免夏令时切换日 86400s 偏移 1 小时）。
        let dayFmt = DateFormatter()
        dayFmt.locale = Locale(identifier: "en_US_POSIX")
        dayFmt.calendar = cal
        dayFmt.timeZone = cal.timeZone
        dayFmt.dateFormat = "yyyy-MM-dd"
        var dayIndexMap: [String: Int] = [:]
        for i in 0..<7 {
            if let d = cal.date(byAdding: .day, value: i, to: weekStartDate) {
                dayIndexMap[dayFmt.string(from: d)] = i
            }
        }

        var hours = Array(repeating: 0.0, count: 24)
        for r in rows(db, "SELECT (l.created_at - \(todayStart)) / 3600, SUM(\(realTotal)) FROM proxy_request_logs l WHERE l.created_at >= \(todayStart) AND l.created_at <= \(end) AND \(filter) GROUP BY 1") {
            if let h = Int(r[0]), h >= 0, h < 24 { hours[h] = Double(r[1]) ?? 0 }
        }
        var days = Array(repeating: 0.0, count: 7)
        for r in rows(db, "SELECT date(l.created_at, 'unixepoch', 'localtime'), SUM(\(realTotal)) FROM proxy_request_logs l WHERE l.created_at >= \(weekStart) AND l.created_at <= \(end) AND \(filter) GROUP BY 1") {
            if let idx = dayIndexMap[r[0]] { days[idx] += Double(r[1]) ?? 0 }
        }
        // 今天各个工具（claude / codex / gemini …）的调用和 token。
        let apps = rows(db, "SELECT \(canonicalAppSQL), COUNT(*), SUM(\(realTotal)) FROM proxy_request_logs l WHERE l.created_at >= \(todayStart) AND l.created_at <= \(end) AND \(filter) GROUP BY 1 ORDER BY 3 DESC LIMIT 4")
            .map { ["app": $0[0], "calls": Int($0[1]) ?? 0, "tokens": Int64(Double($0[2]) ?? 0)] as [String: Any] }
        let latest = rows(db, "SELECT l.model, l.status_code, l.latency_ms, l.error_message, l.created_at FROM proxy_request_logs l WHERE \(filter) ORDER BY l.created_at DESC, l.rowid DESC LIMIT 1").first
        let top = rows(db, "SELECT l.model, COUNT(*) FROM proxy_request_logs l WHERE l.created_at >= \(monthStart) AND l.created_at <= \(end) AND l.model <> '' AND \(filter) GROUP BY l.model ORDER BY 2 DESC, 1 LIMIT 1").first
        let sessions = rows(db, "SELECT COUNT(DISTINCT CASE WHEN l.session_id <> '' THEN l.session_id END) FROM proxy_request_logs l WHERE l.created_at >= \(monthStart) AND l.created_at <= \(end) AND \(filter)").first.flatMap { Int($0[0]) } ?? 0

        func clip(_ s: String) -> String { s.count > 40 ? String(s.prefix(39)) + "…" : s }
        let cacheable = month[4] + month[6] + month[7]
        let todayCacheable = today[4] + today[6] + today[7]
        var msg: [String: Any] = [
            "t": "ai", "src": "cc-switch", "hasCost": true,
            "today": ["calls": Int(today[0]), "ok": Int(today[1]), "err": Int(today[2]), "tokens": Int64(today[3]),
                      "cost": (today[8] * 1000).rounded() / 1000, "ttft": Int(today[9]),
                      "cache": todayCacheable > 0 ? Int((today[6] * 1000 / todayCacheable).rounded()) : 0],
            "week": ["tokens": Int64(week[3]), "cost": (week[8] * 100).rounded() / 100],
            "month": ["calls": Int(month[0]), "tokens": Int64(month[3]), "in": Int64(month[4]), "out": Int64(month[5]),
                      "cr": Int64(month[6]), "cw": Int64(month[7]), "cost": (month[8] * 100).rounded() / 100, "sessions": sessions,
                      "cache": cacheable > 0 ? Int((month[6] * 1000 / cacheable).rounded()) : 0],
            "hours": hours.map { Int64($0) }, "days": days.map { Int64($0) }, "apps": apps,
        ]
        if let l = latest {
            let status = Int(l[1]) ?? 0
            msg["latest"] = ["model": clip(l[0]), "status": status, "latency": Int(l[2]) ?? 0,
                             "failed": !l[3].isEmpty || status < 200 || status >= 400, "ago": max(0, end - (Int(l[4]) ?? end))]
        }
        if let t = top { msg["top"] = ["model": clip(t[0]), "calls": Int(t[1]) ?? 0] }
        let toolList = tools(db, todayStart: todayStart, weekStart: weekStart, dayIndexMap: dayIndexMap,
                             end: end, filter: filter, visibility: visibility, dashboard: dashboard)
        msg["tools"] = toolList
        let proxiedTools = Set(toolList.compactMap { row -> String? in
            let w = (row["week"] as? [String: Any])?["tokens"] as? Int64 ?? 0
            guard w > 0, let a = row["app"] as? String else { return nil }
            return canonicalTool(a)
        })
        if dashboard {
            // 模型表和速度统计只给 AgentIsland 用，副屏消息保持原格式。
            let models = rows(db, """
                SELECT CASE WHEN LOWER(TRIM(l.model)) = 'unknown' THEN '' ELSE COALESCE(TRIM(l.model), '') END, COUNT(*), COALESCE(SUM(\(realTotal)), 0),
                  COALESCE(SUM(CASE WHEN \(streamed) THEN l.output_tokens END), 0),
                  COALESCE(SUM(CASE WHEN \(streamed) THEN l.latency_ms - l.first_token_ms END), 0),
                  COALESCE(SUM(CAST(l.total_cost_usd AS REAL)), 0)
                FROM proxy_request_logs l WHERE l.created_at >= \(todayStart) AND l.created_at <= \(end) AND \(filter)
                GROUP BY 1 ORDER BY 3 DESC, 1
                """)
            let output = models.reduce(0.0) { $0 + (Double($1[3]) ?? 0) }
            let duration = models.reduce(0.0) { $0 + (Double($1[4]) ?? 0) }
            msg["dashboard"] = [
                "mix": [today[4], today[5], today[6], today[7]].map { Int64($0) },
                "models": models.map {
                    ["model": $0[0], "calls": Int($0[1]) ?? 0, "tokens": Int64(Double($0[2]) ?? 0),
                     "cost": ((Double($0[5]) ?? 0) * 1000).rounded() / 1000] as [String: Any]
                },
                "tps": duration > 0 ? Int((output * 1000 / duration).rounded()) : 0,
            ] as [String: Any]
        }
        let prices = loadModelPrices(db)
        if isDefaultDB {
            cacheLock.lock()
            cache[dashboard] = (fingerprint, now, msg, proxiedTools, prices)
            priceCache = (fingerprint, now, prices)
            cacheLock.unlock()
        }
        return (msg, proxiedTools, visibility, prices)
    }

    // 上一次的结果（指纹、时间、消息、已覆盖工具、模型单价）。快照在后台线程里取，所以加锁。时间超过 10 分钟也重新算（"多久之前"会变）。
    nonisolated(unsafe) private static var cache: [Bool: (key: String, at: Date, msg: [String: Any], proxied: Set<String>, prices: [String: ModelPrice])] = [:]
    nonisolated(unsafe) private static var priceCache: (key: String, at: Date, prices: [String: ModelPrice])?
    nonisolated(unsafe) private static var localFileCache: [String: (sig: String, buckets: [RemoteAgentBucket])] = [:]
    private static let cacheLock = NSLock()

    /// 从 CC Switch 的 `model_pricing` 表或 `proxy_request_logs` 历史记录提取各模型单价（USD / token）。
    static func loadModelPrices(_ db: OpaquePointer) -> [String: ModelPrice] {
        var prices: [String: ModelPrice] = [:]

        // 1) 从 proxy_request_logs 提取（优先使用分项成本列，无分项列时按标准缓存权重比估算基准单价）。
        let logCols = Set(rows(db, "PRAGMA table_info(proxy_request_logs)").compactMap { $0.count > 1 ? $0[1].lowercased() : nil })
        let hasSplitCosts = ["input_cost_usd", "output_cost_usd"].allSatisfy { logCols.contains($0) }
        if hasSplitCosts {
            let crCostCol = logCols.contains("cache_read_cost_usd") ? "CAST(l.cache_read_cost_usd AS REAL)" : "0"
            let cwCostCol = logCols.contains("cache_creation_cost_usd") ? "CAST(l.cache_creation_cost_usd AS REAL)" : "0"
            let sql = """
                SELECT LOWER(TRIM(l.model)),
                  COALESCE(SUM(CASE WHEN CAST(l.input_cost_usd AS REAL) > 0 AND (\(freshInput)) > 0 THEN CAST(l.input_cost_usd AS REAL) ELSE 0 END), 0),
                  COALESCE(SUM(CASE WHEN CAST(l.input_cost_usd AS REAL) > 0 AND (\(freshInput)) > 0 THEN (\(freshInput)) ELSE 0 END), 0),
                  COALESCE(SUM(CASE WHEN CAST(l.output_cost_usd AS REAL) > 0 AND l.output_tokens > 0 THEN CAST(l.output_cost_usd AS REAL) ELSE 0 END), 0),
                  COALESCE(SUM(CASE WHEN CAST(l.output_cost_usd AS REAL) > 0 AND l.output_tokens > 0 THEN l.output_tokens ELSE 0 END), 0),
                  COALESCE(SUM(CASE WHEN \(crCostCol) > 0 AND l.cache_read_tokens > 0 THEN \(crCostCol) ELSE 0 END), 0),
                  COALESCE(SUM(CASE WHEN \(crCostCol) > 0 AND l.cache_read_tokens > 0 THEN l.cache_read_tokens ELSE 0 END), 0),
                  COALESCE(SUM(CASE WHEN \(cwCostCol) > 0 AND l.cache_creation_tokens > 0 THEN \(cwCostCol) ELSE 0 END), 0),
                  COALESCE(SUM(CASE WHEN \(cwCostCol) > 0 AND l.cache_creation_tokens > 0 THEN l.cache_creation_tokens ELSE 0 END), 0),
                  COALESCE(SUM(l.cache_read_tokens), 0),
                  COALESCE(SUM(l.cache_creation_tokens), 0),
                  COALESCE(SUM(CAST(l.total_cost_usd AS REAL)), 0)
                FROM proxy_request_logs l
                WHERE l.status_code >= 200 AND l.status_code < 300
                  AND CAST(l.total_cost_usd AS REAL) > 0
                  AND TRIM(COALESCE(l.model, '')) <> '' AND LOWER(TRIM(l.model)) <> 'unknown'
                GROUP BY 1
                """
            for r in rows(db, sql) where r.count >= 12 {
                let name = r[0]
                let inC = Double(r[1]) ?? 0, inT = Double(r[2]) ?? 0
                let outC = Double(r[3]) ?? 0, outT = Double(r[4]) ?? 0
                let crC = Double(r[5]) ?? 0, crT = Double(r[6]) ?? 0
                let cwC = Double(r[7]) ?? 0, cwT = Double(r[8]) ?? 0
                let anyCR = (Double(r[9]) ?? 0) > 0
                let anyCW = (Double(r[10]) ?? 0) > 0
                let inR = inT > 0 ? inC / inT : 0
                let outR = outT > 0 ? outC / outT : (inR > 0 ? inR * 5.0 : 0)
                let crR = crT > 0 ? crC / crT : (anyCR ? 0 : (inR > 0 ? inR * 0.1 : 0))
                let cwR = cwT > 0 ? cwC / cwT : (anyCW ? 0 : (inR > 0 ? inR * 1.25 : 0))
                if inR > 0 || outR > 0 || crR > 0 || cwR > 0 {
                    prices[name] = ModelPrice(inputPerToken: inR, outputPerToken: outR, cacheReadPerToken: crR, cacheWritePerToken: cwR)
                }
            }
        } else if logCols.contains("total_cost_usd") {
            let sql = """
                SELECT LOWER(TRIM(l.model)),
                  COALESCE(SUM(CAST(l.total_cost_usd AS REAL)), 0),
                  COALESCE(SUM(\(freshInput)), 0),
                  COALESCE(SUM(l.output_tokens), 0),
                  COALESCE(SUM(l.cache_read_tokens), 0),
                  COALESCE(SUM(l.cache_creation_tokens), 0)
                FROM proxy_request_logs l
                WHERE l.status_code >= 200 AND l.status_code < 300
                  AND CAST(l.total_cost_usd AS REAL) > 0
                  AND TRIM(COALESCE(l.model, '')) <> '' AND LOWER(TRIM(l.model)) <> 'unknown'
                GROUP BY 1
                """
            for r in rows(db, sql) where r.count >= 6 {
                let cost = Double(r[1]) ?? 0
                let inT = Double(r[2]) ?? 0, outT = Double(r[3]) ?? 0, crT = Double(r[4]) ?? 0, cwT = Double(r[5]) ?? 0
                let units = inT + 5.0 * outT + 0.1 * crT + 1.25 * cwT
                guard cost > 0, units > 0 else { continue }
                let base = cost / units
                prices[r[0]] = ModelPrice(inputPerToken: base, outputPerToken: base * 5.0,
                                          cacheReadPerToken: base * 0.1, cacheWritePerToken: base * 1.25)
            }
        }

        // 2) 若数据库存在 model_pricing 表，用其中的显式配置单价覆盖/补齐。
        let hasPricingTable = !(rows(db, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='model_pricing'").isEmpty)
        if hasPricingTable {
            let pCols = Set(rows(db, "PRAGMA table_info(model_pricing)").compactMap { $0.count > 1 ? $0[1].lowercased() : nil })
            if let idCol = ["model_id", "model", "id", "name"].first(where: { pCols.contains($0) }),
               let inCol = ["input_cost_per_million", "input_price_per_million", "input_price", "input_cost"].first(where: { pCols.contains($0) }),
               let outCol = ["output_cost_per_million", "output_price_per_million", "output_price", "output_cost"].first(where: { pCols.contains($0) }) {
                let crCol = ["cache_read_cost_per_million", "cache_read_price_per_million", "cache_read_price", "cache_read_cost"].first(where: { pCols.contains($0) })
                let cwCol = ["cache_creation_cost_per_million", "cache_write_cost_per_million", "cache_creation_price", "cache_write_price"].first(where: { pCols.contains($0) })
                let scale = inCol.contains("per_token") ? 1.0 : 1_000_000.0
                let crExpr = crCol.map { "COALESCE(CAST(\($0) AS REAL), 0)" } ?? "0"
                let cwExpr = cwCol.map { "COALESCE(CAST(\($0) AS REAL), 0)" } ?? "0"
                for r in rows(db, "SELECT LOWER(TRIM(\(idCol))), COALESCE(CAST(\(inCol) AS REAL), 0), COALESCE(CAST(\(outCol) AS REAL), 0), \(crExpr), \(cwExpr) FROM model_pricing WHERE TRIM(COALESCE(\(idCol), '')) <> ''") where r.count >= 5 {
                    let inR = (Double(r[1]) ?? 0) / scale
                    let outR = (Double(r[2]) ?? 0) / scale
                    let crR = (Double(r[3]) ?? 0) / scale
                    let cwR = (Double(r[4]) ?? 0) / scale
                    if inR > 0 || outR > 0 {
                        prices[r[0]] = ModelPrice(inputPerToken: inR, outputPerToken: outR, cacheReadPerToken: crR, cacheWritePerToken: cwR)
                    }
                }
            }
        }
        return prices
    }

    nonisolated static func matchModelPrice(_ rawModel: String, prices: [String: ModelPrice]) -> ModelPrice? {
        guard !prices.isEmpty else { return nil }
        let raw = rawModel.trimmingCharacters(in: .whitespaces).lowercased()
        guard !raw.isEmpty, raw != "unknown" else { return nil }
        func cleanVariants(_ s: String) -> [String] {
            var list: [String] = [s]
            let noProvider = s.split(separator: "/", maxSplits: 1).last.map(String.init) ?? s
            if noProvider != s { list.append(noProvider) }
            for base in list {
                let noTag = base.replacingOccurrences(of: #"\[[^\]]+\]$"#, with: "", options: .regularExpression)
                if noTag != base { list.append(noTag) }
                let noDate = noTag.replacingOccurrences(of: #"[-@]\d{8}$"#, with: "", options: .regularExpression)
                if noDate != noTag { list.append(noDate) }
                let dotsNormalized = noDate.replacingOccurrences(of: ".", with: "-")
                if dotsNormalized != noDate { list.append(dotsNormalized) }
            }
            return list
        }
        let candidates = cleanVariants(raw)
        for c in candidates {
            if let hit = prices[c] { return hit }
        }
        // 用去掉日期/版本号差异后的唯一前缀匹配键查一次（不模糊乱猜）。
        var strippedPrices: [String: ModelPrice] = [:]
        var ambiguous: Set<String> = []
        for (k, v) in prices {
            let short = k.split(separator: "/", maxSplits: 1).last.map(String.init) ?? k
            let noDate = short.replacingOccurrences(of: #"[-@]\d{8}$"#, with: "", options: .regularExpression)
                .replacingOccurrences(of: ".", with: "-")
            if strippedPrices[noDate] != nil { ambiguous.insert(noDate) }
            else { strippedPrices[noDate] = v }
        }
        for c in candidates where !ambiguous.contains(c) {
            if let hit = strippedPrices[c] { return hit }
        }
        return nil
    }

    private static func visibleApps(databasePath dbPath: String) -> [String: Bool] {
        let url = URL(fileURLWithPath: dbPath).deletingLastPathComponent().appendingPathComponent("settings.json")
        guard let data = try? Data(contentsOf: url),
              let settings = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return [:] }
        var apps = settings["visibleApps"] as? [String: Bool] ?? [:]
        let desktop = apps.removeValue(forKey: "claudeDesktop")
        let desktopSnake = apps.removeValue(forKey: "claude_desktop")
        apps["claude-desktop"] = apps["claude-desktop"] ?? desktop ?? desktopSnake
        return apps
    }

    /// 先显示有用量的工具，再列出 CC Switch 中已开启但近 7 天没有记录的工具。
    private static func tools(_ db: OpaquePointer, todayStart: Int, weekStart: Int, dayIndexMap: [String: Int],
                              end: Int, filter: String, visibility: [String: Bool], dashboard: Bool) -> [[String: Any]] {
        let canonicalVis = visibility.reduce(into: [String: Bool]()) { acc, kv in
            let k = canonicalTool(kv.key)
            acc[k] = (acc[k] ?? true) && kv.value
        }
        let tool = canonicalAppSQL
        // 最后四列：平均首字时间（毫秒），有首字时间的输出 token 和生成用时，以及输出 token 总数（用于构成 mix）。
        let sums = "COUNT(*), COALESCE(SUM(\(realTotal)), 0), COALESCE(SUM(CAST(l.total_cost_usd AS REAL)), 0), "
            + "COALESCE(SUM(\(freshInput)), 0), COALESCE(SUM(l.cache_read_tokens), 0), COALESCE(SUM(l.cache_creation_tokens), 0), "
            + "COALESCE(AVG(CASE WHEN l.first_token_ms > 0 THEN l.first_token_ms END), 0), "
            + "COALESCE(SUM(CASE WHEN \(streamed) THEN l.output_tokens END), 0), COALESCE(SUM(CASE WHEN \(streamed) THEN l.latency_ms - l.first_token_ms END), 0), "
            + "COALESCE(SUM(l.output_tokens), 0)"
        func byTool(_ start: Int) -> [String: [Double]] {
            var out: [String: [Double]] = [:]
            for r in rows(db, "SELECT \(tool), \(sums) FROM proxy_request_logs l WHERE l.created_at >= \(start) AND l.created_at <= \(end) AND \(filter) GROUP BY 1") {
                out[r[0]] = r.dropFirst().map { Double($0) ?? 0 }
            }
            return out
        }
        let today = byTool(todayStart), week = byTool(weekStart)
        var days: [String: [Int64]] = [:]
        for r in rows(db, "SELECT \(tool), date(l.created_at, 'unixepoch', 'localtime'), SUM(\(realTotal)) FROM proxy_request_logs l WHERE l.created_at >= \(weekStart) AND l.created_at <= \(end) AND \(filter) GROUP BY 1, 2") {
            if let d = dayIndexMap[r[1]] { days[r[0], default: Array(repeating: 0, count: 7)][d] += Int64(Double(r[2]) ?? 0) }
        }
        let active = week.filter { canonicalVis[$0.key] != false }.sorted {
            $0.value[1] == $1.value[1] ? $0.key < $1.key : $0.value[1] > $1.value[1]
        }
        let used: [[String: Any]] = active.map { name, w in
            let t = today[name] ?? Array(repeating: 0, count: 10)
            let cacheable = t[3] + t[4] + t[5]
            var todayDict: [String: Any] = [
                "calls": Int(t[0]), "tokens": Int64(t[1]), "cost": (t[2] * 100).rounded() / 100,
                "cache": cacheable > 0 ? Int((t[4] * 1000 / cacheable).rounded()) : -1,
                "ttft": Int(t[6]), "tps": t[8] > 0 ? Int((t[7] * 1000 / t[8]).rounded()) : 0,
            ]
            if dashboard {
                todayDict["mix"] = [Int64(t[3]), Int64(t[9]), Int64(t[4]), Int64(t[5])]
            }
            var o: [String: Any] = [
                "app": name, "hasCost": true,
                "today": todayDict,
                "week": ["tokens": Int64(w[1]), "cost": (w[2] * 100).rounded() / 100],
                "days": days[name] ?? Array(repeating: 0, count: 7),
            ]
            let q = name.replacingOccurrences(of: "'", with: "''")
            if dashboard {
                let toolModels = rows(db, """
                    SELECT CASE WHEN LOWER(TRIM(l.model)) = 'unknown' THEN '' ELSE COALESCE(TRIM(l.model), '') END, COUNT(*), COALESCE(SUM(\(realTotal)), 0), COALESCE(SUM(CAST(l.total_cost_usd AS REAL)), 0)
                    FROM proxy_request_logs l WHERE \(tool) = '\(q)' AND l.created_at >= \(todayStart) AND l.created_at <= \(end) AND \(filter)
                    GROUP BY 1 ORDER BY 3 DESC, 1
                    """)
                o["models"] = toolModels.map {
                    ["model": $0[0], "calls": Int($0[1]) ?? 0, "tokens": Int64(Double($0[2]) ?? 0),
                     "cost": ((Double($0[3]) ?? 0) * 1000).rounded() / 1000] as [String: Any]
                }
            }
            if let m = rows(db, "SELECT l.model, COUNT(*) FROM proxy_request_logs l WHERE \(tool) = '\(q)' AND l.created_at >= \(weekStart) AND l.created_at <= \(end) AND l.model <> '' AND \(filter) GROUP BY l.model ORDER BY 2 DESC, 1 LIMIT 1").first {
                o["model"] = m[0].count > 30 ? String(m[0].prefix(29)) + "…" : m[0]
            }
            // Claude 的 5 小时窗口（估算）：最近 10 小时的调用按时间排好，套用窗口规则。
            if name == "claude" {
                let entries = rows(db, "SELECT l.created_at, \(realTotal) FROM proxy_request_logs l WHERE \(tool) = 'claude' AND l.created_at >= \(end - 36000) AND l.created_at <= \(end) AND \(filter)")
                    .map { (at: Date(timeIntervalSince1970: Double($0[0]) ?? 0), tokens: Int(Double($0[1]) ?? 0)) }
                if let w = window(entries, now: Date(timeIntervalSince1970: Double(end))) {
                    o["window"] = ["tokens": w.tokens, "reset": Int64(w.reset.timeIntervalSince1970)]
                }
            }
            return o
        }
        let idle = canonicalVis.keys.sorted().filter { canonicalVis[$0] == true && week[$0] == nil }
        return used + idle.map { ["app": $0] }
    }

    /// Claude 订阅的 5 小时窗口（估算，和社区工具 ccusage 的算法一样）：从第一次调用所在的整点开始；
    /// 过了 5 小时、或者中间空了 5 小时以上，就开新窗口。现在已经不在窗口里时返回 nil。
    nonisolated static func window(_ entries: [(at: Date, tokens: Int)], now: Date) -> (tokens: Int, reset: Date)? {
        let block: TimeInterval = 5 * 3600
        var start: Date?, last: Date?, tokens = 0
        for e in entries.sorted(by: { $0.at < $1.at }) {
            if let s = start, let l = last, e.at < s.addingTimeInterval(block), e.at.timeIntervalSince(l) < block {
                tokens += e.tokens
            } else {
                start = Date(timeIntervalSince1970: floor(e.at.timeIntervalSince1970 / 3600) * 3600)
                tokens = e.tokens
            }
            last = e.at
        }
        guard let s = start, now < s.addingTimeInterval(block) else { return nil }
        return (tokens, s.addingTimeInterval(block))
    }

    /// 执行一条查询，每行按列转成字符串（NULL 变成空串）。
    private static func rows(_ db: OpaquePointer, _ sql: String) -> [[String]] {
        var stmt: OpaquePointer?
        guard sqlite3_prepare_v2(db, sql, -1, &stmt, nil) == SQLITE_OK else {
            DebugLog.log("AI 用量：查询失败 \(String(cString: sqlite3_errmsg(db)))")
            return []
        }
        defer { sqlite3_finalize(stmt) }
        var out: [[String]] = []
        let n = sqlite3_column_count(stmt)
        while sqlite3_step(stmt) == SQLITE_ROW {
            out.append((0..<n).map { i in sqlite3_column_text(stmt, i).map { String(cString: $0) } ?? "" })
        }
        return out
    }

    // MARK: - 远端与本机直读日志聚合与合并

    /// 把按工具、UTC 小时、模型聚合的 `RemoteAgentBucket` 转成与 `snapshot(dashboard: true)` 相同格式的字典；
    /// 传入 `prices`（来自本机 CC Switch）时按模型单价估算费用，匹配不到的模型不写费用（界面显示 —）。
    nonisolated static func remoteSnapshot(from buckets: [RemoteAgentBucket],
                                           now: Date = Date(), calendar: Calendar = .current,
                                           hasCost: Bool = false, prices: [String: ModelPrice] = [:]) -> [String: Any] {
        let todayStart = calendar.startOfDay(for: now)
        let weekStart = calendar.date(byAdding: .day, value: -6, to: todayStart) ?? todayStart
        var utcCal = Calendar(identifier: .gregorian)
        utcCal.timeZone = TimeZone(secondsFromGMT: 0)!

        var days = Array(repeating: Int64(0), count: 7)
        var weekTokens: Int64 = 0
        var weekCost = 0.0
        var weekCalls = 0
        var weekIn: Int64 = 0
        var weekOut: Int64 = 0
        var weekCR: Int64 = 0
        var weekCW: Int64 = 0
        var todayCalls = 0
        var todayCost = 0.0
        var anyTodayCost = false
        var anyTodayMissing = false
        var anyWeekCost = hasCost
        var todayIn: Int64 = 0
        var todayOut: Int64 = 0
        var todayCR: Int64 = 0
        var todayCW: Int64 = 0
        var modelStats: [String: (calls: Int, tokens: Int64, cost: Double, costKnown: Bool)] = [:]

        struct ToolAgg {
            var days = Array(repeating: Int64(0), count: 7)
            var weekTokens: Int64 = 0
            var weekCost = 0.0
            var hasCost = false
            var todayCalls = 0
            var todayCost = 0.0
            var todayIn: Int64 = 0
            var todayOut: Int64 = 0
            var todayCR: Int64 = 0
            var todayCW: Int64 = 0
            var models: [String: (calls: Int, tokens: Int64, cost: Double, costKnown: Bool)] = [:]
        }
        var perTool: [String: ToolAgg] = [:]

        for b in buckets {
            guard let date = parseUTCHour(b.hourUTC, calendar: utcCal),
                  let dayIdx = calendar.dateComponents([.day], from: weekStart, to: calendar.startOfDay(for: date)).day,
                  dayIdx >= 0, dayIdx < 7 else { continue }
            let total = b.inputTokens + b.outputTokens + b.cacheReadTokens + b.cacheWriteTokens
            let tool = b.tool.isEmpty ? "antigravity" : canonicalTool(b.tool)
            let matched = matchModelPrice(b.model, prices: prices)
            let bCost = matched?.cost(for: b) ?? 0
            days[dayIdx] += total
            weekTokens += total
            weekCalls += b.calls
            weekIn += b.inputTokens
            weekOut += b.outputTokens
            weekCR += b.cacheReadTokens
            weekCW += b.cacheWriteTokens

            var ta = perTool[tool] ?? ToolAgg()
            ta.days[dayIdx] += total
            ta.weekTokens += total
            if matched != nil {
                weekCost += bCost
                anyWeekCost = true
                ta.weekCost += bCost
                ta.hasCost = true
            }

            if dayIdx == 6 {
                todayCalls += b.calls
                todayIn += b.inputTokens
                todayOut += b.outputTokens
                todayCR += b.cacheReadTokens
                todayCW += b.cacheWriteTokens
                if matched != nil {
                    todayCost += bCost
                    anyTodayCost = true
                    ta.todayCost += bCost
                } else if total > 0 {
                    anyTodayMissing = true
                }
                let name = b.model.lowercased() == "unknown" ? "" : b.model
                let cur = modelStats[name]
                let known = (cur?.costKnown ?? (matched != nil)) && matched != nil
                modelStats[name] = ((cur?.calls ?? 0) + b.calls, (cur?.tokens ?? 0) + total, (cur?.cost ?? 0) + bCost, known)

                ta.todayCalls += b.calls
                ta.todayIn += b.inputTokens
                ta.todayOut += b.outputTokens
                ta.todayCR += b.cacheReadTokens
                ta.todayCW += b.cacheWriteTokens
                let tcur = ta.models[name]
                let tknown = (tcur?.costKnown ?? (matched != nil)) && matched != nil
                ta.models[name] = ((tcur?.calls ?? 0) + b.calls, (tcur?.tokens ?? 0) + total, (tcur?.cost ?? 0) + bCost, tknown)
            }
            perTool[tool] = ta
        }

        let todayTotal = todayIn + todayOut + todayCR + todayCW
        let cacheable = todayIn + todayCR + todayCW
        let cachePermille = cacheable > 0 ? Int((Double(todayCR) * 1000 / Double(cacheable)).rounded()) : 0
        func makeModels(_ dict: [String: (calls: Int, tokens: Int64, cost: Double, costKnown: Bool)]) -> [[String: Any]] {
            dict.sorted { $0.value.tokens == $1.value.tokens ? $0.key < $1.key : $0.value.tokens > $1.value.tokens }
                .map {
                    var row: [String: Any] = ["model": $0.key, "calls": $0.value.calls, "tokens": $0.value.tokens]
                    if $0.value.costKnown { row["cost"] = ($0.value.cost * 1000).rounded() / 1000 }
                    return row
                }
        }
        let models = makeModels(modelStats)
        let mix: [Int64] = [todayIn, todayOut, todayCR, todayCW]
        let overallHasCost = anyTodayCost || anyWeekCost || hasCost
        let isPartial = anyTodayCost && anyTodayMissing

        let toolRows: [[String: Any]] = perTool
            .filter { $0.value.weekTokens > 0 || $0.value.todayCalls > 0 }
            .sorted { $0.value.weekTokens == $1.value.weekTokens ? $0.key < $1.key : $0.value.weekTokens > $1.value.weekTokens }
            .map { tool, ta in
                let tTotal = ta.todayIn + ta.todayOut + ta.todayCR + ta.todayCW
                let tCacheable = ta.todayIn + ta.todayCR + ta.todayCW
                let tCache = tCacheable > 0 ? Int((Double(ta.todayCR) * 1000 / Double(tCacheable)).rounded()) : -1
                return [
                    "app": tool, "hasCost": ta.hasCost || hasCost,
                    "today": [
                        "calls": ta.todayCalls, "tokens": tTotal, "cost": (ta.todayCost * 1000).rounded() / 1000,
                        "cache": tCache, "ttft": 0, "tps": 0,
                        "mix": [ta.todayIn, ta.todayOut, ta.todayCR, ta.todayCW],
                    ] as [String: Any],
                    "week": ["tokens": ta.weekTokens, "cost": (ta.weekCost * 100).rounded() / 100] as [String: Any],
                    "days": ta.days,
                    "models": makeModels(ta.models),
                ] as [String: Any]
            }

        return [
            "t": "ai", "src": "remote", "hasCost": overallHasCost, "partialCost": isPartial,
            "today": [
                "calls": todayCalls, "tokens": todayTotal, "cost": (todayCost * 1000).rounded() / 1000,
                "cache": cachePermille,
            ] as [String: Any],
            "week": [
                "tokens": weekTokens, "cost": (weekCost * 100).rounded() / 100,
                "calls": weekCalls, "mix": [weekIn, weekOut, weekCR, weekCW],
            ] as [String: Any],
            "days": days,
            "dashboard": [
                "mix": mix,
                "models": models,
                "tps": 0,
            ] as [String: Any],
            "tools": toolRows,
        ]
    }

    /// 合并本机（CC Switch / 直读日志）与多个远端的用量字典；都没有数据时返回 nil。
    nonisolated static func mergedSnapshot(local: [String: Any]?, remotes: [[String: Any]]) -> [String: Any]? {
        let all = (local.map { [$0] } ?? []) + remotes
        guard !all.isEmpty else { return nil }
        if all.count == 1 { return all[0] }

        var todayCalls = 0
        var todayTokens: Int64 = 0
        var todayCost = 0.0
        var weekTokens: Int64 = 0
        var weekCost = 0.0
        var mix: [Int64] = [0, 0, 0, 0]
        var days: [Int64] = Array(repeating: 0, count: 7)
        var tpsWeighted = 0.0
        var tpsWeight = 0
        var models: [String: (calls: Int, tokens: Int64, cost: Double, costKnown: Bool)] = [:]
        var toolRows: [String: [String: Any]] = [:]
        var anyCost = false
        var anyCostless = false

        for src in all {
            let t = src["today"] as? [String: Any] ?? [:]
            let w = src["week"] as? [String: Any] ?? [:]
            let d = src["dashboard"] as? [String: Any] ?? [:]
            let srcCalls = t["calls"] as? Int ?? 0
            let srcTodayTok = t["tokens"] as? Int64 ?? 0
            let srcWeekTok = w["tokens"] as? Int64 ?? 0
            let srcCostKnown = (src["hasCost"] as? Bool) ?? ((src["src"] as? String) == "cc-switch" || (t["cost"] as? Double ?? 0) > 0 || (w["cost"] as? Double ?? 0) > 0)
            let srcPartial = src["partialCost"] as? Bool ?? false
            if srcCostKnown { anyCost = true }
            if srcPartial || (!srcCostKnown && (srcTodayTok > 0 || srcWeekTok > 0 || srcCalls > 0)) { anyCostless = true }

            todayCalls += srcCalls
            todayTokens += srcTodayTok
            todayCost += t["cost"] as? Double ?? 0
            weekTokens += srcWeekTok
            weekCost += w["cost"] as? Double ?? 0
            if let m = d["mix"] as? [Int64], m.count == 4 {
                for i in 0..<4 { mix[i] += m[i] }
            }
            if let ds = src["days"] as? [Int64], ds.count == 7 {
                for i in 0..<7 { days[i] += ds[i] }
            }
            if let speed = d["tps"] as? Int, speed > 0 {
                let wCalls = max(1, srcCalls)
                tpsWeighted += Double(speed * wCalls)
                tpsWeight += wCalls
            }
            for entry in d["models"] as? [[String: Any]] ?? [] {
                let name = entry["model"] as? String ?? ""
                let cur = models[name]
                let entryCost = entry["cost"] as? Double
                let known = (cur?.costKnown ?? false) || entryCost != nil
                models[name] = (
                    (cur?.calls ?? 0) + (entry["calls"] as? Int ?? 0),
                    (cur?.tokens ?? 0) + (entry["tokens"] as? Int64 ?? 0),
                    (cur?.cost ?? 0) + (entryCost ?? 0),
                    known
                )
            }
            for row in src["tools"] as? [[String: Any]] ?? [] {
                guard let rawApp = row["app"] as? String else { continue }
                let app = canonicalTool(rawApp)
                if let existing = toolRows[app] {
                    toolRows[app] = mergeToolRow(existing, row)
                } else {
                    var normRow = row
                    normRow["app"] = app
                    toolRows[app] = normRow
                }
            }
        }

        let cacheable = mix[0] + mix[2] + mix[3]
        let cachePermille = cacheable > 0 ? Int((Double(mix[2]) * 1000 / Double(cacheable)).rounded()) : 0
        let sortedModels: [[String: Any]] = models
            .sorted { $0.value.tokens == $1.value.tokens ? $0.key < $1.key : $0.value.tokens > $1.value.tokens }
            .map {
                var row: [String: Any] = ["model": $0.key, "calls": $0.value.calls, "tokens": $0.value.tokens]
                if $0.value.costKnown { row["cost"] = ($0.value.cost * 1000).rounded() / 1000 }
                return row
            }
        let sortedTools = toolRows.values.sorted {
            let a = ($0["week"] as? [String: Any])?["tokens"] as? Int64 ?? 0
            let b = ($1["week"] as? [String: Any])?["tokens"] as? Int64 ?? 0
            return a == b ? (($0["app"] as? String ?? "") < ($1["app"] as? String ?? "")) : a > b
        }
        let tps = tpsWeight > 0 ? Int((tpsWeighted / Double(tpsWeight)).rounded()) : 0

        var out: [String: Any] = [
            "t": "ai", "src": "merged", "hasCost": anyCost, "partialCost": (anyCost && anyCostless),
            "today": ["calls": todayCalls, "tokens": todayTokens, "cost": (todayCost * 100).rounded() / 100, "cache": cachePermille] as [String: Any],
            "week": ["tokens": weekTokens, "cost": (weekCost * 100).rounded() / 100] as [String: Any],
            "days": days,
            "dashboard": ["mix": mix, "models": sortedModels, "tps": tps] as [String: Any],
            "tools": sortedTools,
        ]
        if let local {
            for k in ["hours", "month", "apps", "latest", "top"] where local[k] != nil {
                out[k] = local[k]
            }
        }
        return out
    }

    private nonisolated static func mergeToolRow(_ a: [String: Any], _ b: [String: Any]) -> [String: Any] {
        let ta = a["today"] as? [String: Any] ?? [:], tb = b["today"] as? [String: Any] ?? [:]
        let wa = a["week"] as? [String: Any] ?? [:], wb = b["week"] as? [String: Any] ?? [:]
        var mix: [Int64] = [0, 0, 0, 0]
        for m in [ta["mix"] as? [Int64], tb["mix"] as? [Int64]].compactMap({ $0 }) where m.count == 4 {
            for i in 0..<4 { mix[i] += m[i] }
        }
        var days: [Int64] = Array(repeating: 0, count: 7)
        for ds in [a["days"] as? [Int64], b["days"] as? [Int64]].compactMap({ $0 }) where ds.count == 7 {
            for i in 0..<7 { days[i] += ds[i] }
        }
        var models: [String: (calls: Int, tokens: Int64, cost: Double)] = [:]
        for entry in (a["models"] as? [[String: Any]] ?? []) + (b["models"] as? [[String: Any]] ?? []) {
            let name = entry["model"] as? String ?? ""
            let cur = models[name] ?? (0, 0, 0)
            models[name] = (
                cur.calls + (entry["calls"] as? Int ?? 0),
                cur.tokens + (entry["tokens"] as? Int64 ?? 0),
                cur.cost + (entry["cost"] as? Double ?? 0)
            )
        }
        let cacheable = mix[0] + mix[2] + mix[3]
        let cache = cacheable > 0 ? Int((Double(mix[2]) * 1000 / Double(cacheable)).rounded()) : -1
        let tpsA = ta["tps"] as? Int ?? 0, tpsB = tb["tps"] as? Int ?? 0
        let cA = max(1, ta["calls"] as? Int ?? 0), cB = max(1, tb["calls"] as? Int ?? 0)
        let tps: Int
        if tpsA > 0 && tpsB > 0 { tps = (tpsA * cA + tpsB * cB) / (cA + cB) }
        else { tps = max(tpsA, tpsB) }
        let hasCost = (a["hasCost"] as? Bool ?? false) || (b["hasCost"] as? Bool ?? false)
        return [
            "app": a["app"] as? String ?? "", "hasCost": hasCost,
            "today": [
                "calls": (ta["calls"] as? Int ?? 0) + (tb["calls"] as? Int ?? 0),
                "tokens": (ta["tokens"] as? Int64 ?? 0) + (tb["tokens"] as? Int64 ?? 0),
                "cost": (((ta["cost"] as? Double ?? 0) + (tb["cost"] as? Double ?? 0)) * 100).rounded() / 100,
                "cache": cache, "tps": tps, "mix": mix,
            ] as [String: Any],
            "week": [
                "tokens": (wa["tokens"] as? Int64 ?? 0) + (wb["tokens"] as? Int64 ?? 0),
                "cost": (((wa["cost"] as? Double ?? 0) + (wb["cost"] as? Double ?? 0)) * 100).rounded() / 100,
            ] as [String: Any],
            "days": days,
            "models": models.sorted { $0.value.tokens == $1.value.tokens ? $0.key < $1.key : $0.value.tokens > $1.value.tokens }
                .map {
                    ["model": $0.key, "calls": $0.value.calls, "tokens": $0.value.tokens,
                     "cost": ($0.value.cost * 1000).rounded() / 1000] as [String: Any]
                },
        ]
    }

    private nonisolated static func parseUTCHour(_ raw: String, calendar: Calendar) -> Date? {
        // 格式："YYYY-MM-DDTHH"
        guard raw.count >= 13 else { return nil }
        let s = Array(raw)
        guard let y = Int(String(s[0...3])),
              let mo = Int(String(s[5...6])),
              let d = Int(String(s[8...9])),
              let h = Int(String(s[11...12])) else { return nil }
        return calendar.date(from: DateComponents(year: y, month: mo, day: d, hour: h))
    }

    // MARK: - 本机直读日志（未走 CC Switch 代理的工具的只读兜底统计）

    private static func hasLocalAgentLogs(home: String) -> Bool {
        let fm = FileManager.default
        let dirs = [
            home + "/.gemini/antigravity/brain",
            home + "/.gemini/antigravity-cli/brain",
            home + "/.gemini/antigravity-ide/brain",
            home + "/.claude/projects",
            home + "/.codex/sessions",
        ]
        if dirs.contains(where: { fm.fileExists(atPath: $0) }) { return true }
        return fm.isReadableFile(atPath: home + "/.local/share/opencode/opencode.db")
    }

    private static func collectLocalAgentBuckets(home: String, excluding: Set<String>,
                                                 now: Date, useCache: Bool) -> [RemoteAgentBucket] {
        let fm = FileManager.default
        let cutoff = now.addingTimeInterval(-8 * 86400)
        var utcCal = Calendar(identifier: .gregorian)
        utcCal.timeZone = TimeZone(secondsFromGMT: 0)!
        let hourFmt = DateFormatter()
        hourFmt.locale = Locale(identifier: "en_US_POSIX")
        hourFmt.calendar = utcCal
        hourFmt.timeZone = utcCal.timeZone
        hourFmt.dateFormat = "yyyy-MM-dd'T'HH"
        let isoWhole = ISO8601DateFormatter()
        isoWhole.formatOptions = [.withInternetDateTime]

        func parseISO(_ raw: Any?) -> Date? {
            if let d = raw as? Double { return Date(timeIntervalSince1970: d > 1e12 ? d / 1000 : d) }
            if let i = raw as? Int64 { return Date(timeIntervalSince1970: i > 1_000_000_000_000 ? Double(i) / 1000 : Double(i)) }
            guard let s = raw as? String, !s.isEmpty else { return nil }
            return ISO8601DateFormatter.fractional.date(from: s) ?? isoWhole.date(from: s)
        }

        func sig(of url: URL, wal: Bool = false) -> String? {
            guard let attrs = try? fm.attributesOfItem(atPath: url.path),
                  var mtime = attrs[.modificationDate] as? Date else { return nil }
            let size = (attrs[.size] as? NSNumber)?.int64Value ?? 0
            var s = "\(Int64(mtime.timeIntervalSince1970 * 1000)):\(size)"
            if wal, let wa = try? fm.attributesOfItem(atPath: url.path + "-wal"),
               let wm = wa[.modificationDate] as? Date {
                if wm > mtime { mtime = wm }
                let ws = (wa[.size] as? NSNumber)?.int64Value ?? 0
                s += ":\(Int64(wm.timeIntervalSince1970 * 1000)):\(ws)"
            }
            return mtime >= cutoff ? s : nil
        }

        func cachedOrParse(url: URL, wal: Bool = false, _ parse: () -> [RemoteAgentBucket]) -> [RemoteAgentBucket] {
            guard let s = sig(of: url, wal: wal) else { return [] }
            if useCache {
                cacheLock.lock()
                if let hit = localFileCache[url.path], hit.sig == s {
                    cacheLock.unlock()
                    return hit.buckets
                }
                cacheLock.unlock()
            }
            let parsed = parse()
            if useCache {
                cacheLock.lock()
                localFileCache[url.path] = (s, parsed)
                cacheLock.unlock()
            }
            return parsed
        }

        struct BKey: Hashable { var tool: String; var hour: String; var model: String }
        var out: [RemoteAgentBucket] = []

        if !excluding.contains("antigravity") {
            for root in ["antigravity-cli", "antigravity", "antigravity-ide"] {
                let brain = URL(fileURLWithPath: home + "/.gemini/\(root)/brain")
                guard let dirs = try? fm.contentsOfDirectory(at: brain, includingPropertiesForKeys: nil) else { continue }
                for dir in dirs {
                    let file = dir.appendingPathComponent(".system_generated/logs/transcript.jsonl")
                    out += cachedOrParse(url: file) {
                        guard let data = try? Data(contentsOf: file) else { return [] }
                        var steps: [String: (hour: String, model: String, inT: Int64, outT: Int64, crT: Int64, cwT: Int64)] = [:]
                        for (idxNo, line) in data.split(separator: 0x0A).enumerated() {
                            guard let o = (try? JSONSerialization.jsonObject(with: Data(line))) as? [String: Any],
                                  (o["type"] as? String) == "PLANNER_RESPONSE",
                                  let dt = parseISO(o["created_at"]), dt >= cutoff else { continue }
                            let key = (o["step_index"] as? Int).map(String.init) ?? "#\(idxNo)"
                            let model = (o["model"] as? String ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
                            steps[key] = (
                                hourFmt.string(from: dt), model,
                                (o["input_tokens"] as? NSNumber)?.int64Value ?? 0,
                                (o["output_tokens"] as? NSNumber)?.int64Value ?? 0,
                                (o["cache_read_tokens"] as? NSNumber)?.int64Value ?? 0,
                                ((o["cache_write_tokens"] ?? o["cache_creation_tokens"]) as? NSNumber)?.int64Value ?? 0
                            )
                        }
                        var map: [BKey: RemoteAgentBucket] = [:]
                        for s in steps.values {
                            let k = BKey(tool: "antigravity", hour: s.hour, model: s.model)
                            var b = map[k] ?? RemoteAgentBucket(tool: "antigravity", hourUTC: s.hour, model: s.model, calls: 0, inputTokens: 0, outputTokens: 0, cacheReadTokens: 0, cacheWriteTokens: 0)
                            b.calls += 1; b.inputTokens += s.inT; b.outputTokens += s.outT; b.cacheReadTokens += s.crT; b.cacheWriteTokens += s.cwT
                            map[k] = b
                        }
                        return Array(map.values)
                    }
                }
            }
        }

        if !excluding.contains("claude") {
            let root = URL(fileURLWithPath: home + "/.claude/projects")
            if let projDirs = try? fm.contentsOfDirectory(at: root, includingPropertiesForKeys: nil) {
                for proj in projDirs {
                    guard let files = try? fm.contentsOfDirectory(at: proj, includingPropertiesForKeys: nil) else { continue }
                    for file in files where file.pathExtension == "jsonl" && !file.lastPathComponent.hasPrefix("agent-") {
                        out += cachedOrParse(url: file) {
                            guard let data = try? Data(contentsOf: file) else { return [] }
                            var msgs: [String: (dt: Date, model: String, inT: Int64, outT: Int64, crT: Int64, cwT: Int64)] = [:]
                            for (lineNo, line) in data.split(separator: 0x0A).enumerated() {
                                guard let o = (try? JSONSerialization.jsonObject(with: Data(line))) as? [String: Any],
                                      (o["isSidechain"] as? Bool) != true,
                                      (o["type"] as? String) == "assistant",
                                      let msg = o["message"] as? [String: Any],
                                      let dt = parseISO(o["timestamp"]) else { continue }
                                let model = (msg["model"] as? String ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
                                guard model != "<synthetic>" else { continue }
                                let u = msg["usage"] as? [String: Any] ?? [:]
                                let mid = msg["id"] as? String ?? "__\(lineNo)"
                                msgs[mid] = (
                                    dt, model,
                                    (u["input_tokens"] as? NSNumber)?.int64Value ?? 0,
                                    (u["output_tokens"] as? NSNumber)?.int64Value ?? 0,
                                    (u["cache_read_input_tokens"] as? NSNumber)?.int64Value ?? 0,
                                    (u["cache_creation_input_tokens"] as? NSNumber)?.int64Value ?? 0
                                )
                            }
                            var map: [BKey: RemoteAgentBucket] = [:]
                            for m in msgs.values where m.dt >= cutoff && (m.inT + m.outT + m.crT + m.cwT) > 0 {
                                let hr = hourFmt.string(from: m.dt)
                                let k = BKey(tool: "claude", hour: hr, model: m.model)
                                var b = map[k] ?? RemoteAgentBucket(tool: "claude", hourUTC: hr, model: m.model, calls: 0, inputTokens: 0, outputTokens: 0, cacheReadTokens: 0, cacheWriteTokens: 0)
                                b.calls += 1; b.inputTokens += m.inT; b.outputTokens += m.outT; b.cacheReadTokens += m.crT; b.cacheWriteTokens += m.cwT
                                map[k] = b
                            }
                            return Array(map.values)
                        }
                    }
                }
            }
        }

        if !excluding.contains("codex") {
            let codexRoot = URL(fileURLWithPath: home + "/.codex/sessions")
            let dayFmt = DateFormatter()
            dayFmt.locale = Locale(identifier: "en_US_POSIX")
            dayFmt.calendar = Calendar(identifier: .gregorian)
            dayFmt.dateFormat = "yyyy/MM/dd"
            var seenPaths: Set<String> = []
            for back in -1...8 {
                let dir = codexRoot.appendingPathComponent(dayFmt.string(from: now.addingTimeInterval(Double(-back) * 86400)))
                guard let files = try? fm.contentsOfDirectory(at: dir, includingPropertiesForKeys: nil) else { continue }
                for file in files where file.pathExtension == "jsonl" && seenPaths.insert(file.path).inserted {
                    out += cachedOrParse(url: file) {
                        guard let data = try? Data(contentsOf: file) else { return [] }
                        var model = ""
                        var prev: (Int64, Int64, Int64) = (0, 0, 0)
                        var map: [BKey: RemoteAgentBucket] = [:]
                        for line in data.split(separator: 0x0A) {
                            guard let o = (try? JSONSerialization.jsonObject(with: Data(line))) as? [String: Any] else { continue }
                            let t = o["type"] as? String ?? ""
                            let pl = o["payload"] as? [String: Any] ?? [:]
                            if t == "turn_context", let m = pl["model"] as? String, !m.isEmpty {
                                model = m.trimmingCharacters(in: .whitespacesAndNewlines)
                            } else if t == "event_msg", (pl["type"] as? String) == "token_count",
                                      let tot = (pl["info"] as? [String: Any])?["total_token_usage"] as? [String: Any],
                                      let dt = parseISO(o["timestamp"]) {
                                let ci = (tot["input_tokens"] as? NSNumber)?.int64Value ?? 0
                                let cc = (tot["cached_input_tokens"] as? NSNumber)?.int64Value ?? 0
                                let co = (tot["output_tokens"] as? NSNumber)?.int64Value ?? 0
                                if (ci, cc, co) == prev { continue }
                                let (di, dc, doT) = (ci < prev.0 || cc < prev.1 || co < prev.2) ? (ci, cc, co) : (ci - prev.0, cc - prev.1, co - prev.2)
                                prev = (ci, cc, co)
                                let cr = min(di, dc), freshIn = max(0, di - cr), tok = freshIn + doT + cr
                                guard dt >= cutoff && tok > 0 else { continue }
                                let hr = hourFmt.string(from: dt)
                                let k = BKey(tool: "codex", hour: hr, model: model)
                                var b = map[k] ?? RemoteAgentBucket(tool: "codex", hourUTC: hr, model: model, calls: 0, inputTokens: 0, outputTokens: 0, cacheReadTokens: 0, cacheWriteTokens: 0)
                                b.calls += 1; b.inputTokens += freshIn; b.outputTokens += doT; b.cacheReadTokens += cr
                                map[k] = b
                            }
                        }
                        return Array(map.values)
                    }
                }
            }
        }

        if !excluding.contains("opencode") {
            let dbURL = URL(fileURLWithPath: home + "/.local/share/opencode/opencode.db")
            if fm.isReadableFile(atPath: dbURL.path) {
                out += cachedOrParse(url: dbURL, wal: true) {
                    var odb: OpaquePointer?
                    guard sqlite3_open_v2(dbURL.path, &odb, SQLITE_OPEN_READONLY, nil) == SQLITE_OK, let odb else {
                        sqlite3_close(odb)
                        return []
                    }
                    defer { sqlite3_close(odb) }
                    sqlite3_busy_timeout(odb, 500)
                    let cols = Set(rows(odb, "PRAGMA table_info(message)").compactMap { $0.count > 1 ? $0[1] : nil })
                    guard cols.contains("session_id"), cols.contains("time_created"), cols.contains("data") else { return [] }
                    let mx = Double(rows(odb, "SELECT MAX(time_created) FROM message").first?.first ?? "0") ?? 0
                    let cutArg = Int64(mx > 1e12 ? cutoff.timeIntervalSince1970 * 1000 : cutoff.timeIntervalSince1970)
                    var map: [BKey: RemoteAgentBucket] = [:]
                    for r in rows(odb, "SELECT time_created, data FROM message WHERE time_created >= \(cutArg)") where r.count >= 2 {
                        guard let tc = Double(r[0]), let dt = parseISO(tc), dt >= cutoff,
                              let rawData = r[1].data(using: .utf8),
                              let d = (try? JSONSerialization.jsonObject(with: rawData)) as? [String: Any],
                              (d["role"] as? String) == "assistant" else { continue }
                        let model = ((d["modelID"] as? String) ?? ((d["model"] as? [String: Any])?["modelID"] as? String) ?? "")
                            .trimmingCharacters(in: .whitespacesAndNewlines)
                        let tok = d["tokens"] as? [String: Any] ?? [:]
                        let inT = (tok["input"] as? NSNumber)?.int64Value ?? 0
                        let outT = ((tok["output"] as? NSNumber)?.int64Value ?? 0) + ((tok["reasoning"] as? NSNumber)?.int64Value ?? 0)
                        let cache = tok["cache"] as? [String: Any] ?? [:]
                        let crT = (cache["read"] as? NSNumber)?.int64Value ?? 0
                        let cwT = (cache["write"] as? NSNumber)?.int64Value ?? 0
                        guard (inT + outT + crT + cwT) > 0 else { continue }
                        let hr = hourFmt.string(from: dt)
                        let k = BKey(tool: "opencode", hour: hr, model: model)
                        var b = map[k] ?? RemoteAgentBucket(tool: "opencode", hourUTC: hr, model: model, calls: 0, inputTokens: 0, outputTokens: 0, cacheReadTokens: 0, cacheWriteTokens: 0)
                        b.calls += 1; b.inputTokens += inT; b.outputTokens += outT; b.cacheReadTokens += crT; b.cacheWriteTokens += cwT
                        map[k] = b
                    }
                    return Array(map.values)
                }
            }
        }

        // 按 (tool, hourUTC, model) 聚合。
        var merged: [BKey: RemoteAgentBucket] = [:]
        for b in out {
            let k = BKey(tool: b.tool, hour: b.hourUTC, model: b.model)
            if var cur = merged[k] {
                cur.calls += b.calls
                cur.inputTokens += b.inputTokens
                cur.outputTokens += b.outputTokens
                cur.cacheReadTokens += b.cacheReadTokens
                cur.cacheWriteTokens += b.cacheWriteTokens
                merged[k] = cur
            } else {
                merged[k] = b
            }
        }
        return Array(merged.values)
    }

    private nonisolated static func fillLocalFallbackSummary(_ msg: inout [String: Any], buckets: [RemoteAgentBucket],
                                                             now: Date, calendar: Calendar) {
        let todayStart = calendar.startOfDay(for: now)
        var utcCal = Calendar(identifier: .gregorian)
        utcCal.timeZone = TimeZone(secondsFromGMT: 0)!
        var hours = Array(repeating: Int64(0), count: 24)
        var mCalls = 0, mIn: Int64 = 0, mOut: Int64 = 0, mCR: Int64 = 0, mCW: Int64 = 0
        for b in buckets {
            guard let dt = parseUTCHour(b.hourUTC, calendar: utcCal) else { continue }
            let tok = b.inputTokens + b.outputTokens + b.cacheReadTokens + b.cacheWriteTokens
            mCalls += b.calls; mIn += b.inputTokens; mOut += b.outputTokens; mCR += b.cacheReadTokens; mCW += b.cacheWriteTokens
            if calendar.isDate(dt, inSameDayAs: todayStart) {
                let h = calendar.component(.hour, from: dt)
                if h >= 0, h < 24 { hours[h] += tok }
            }
        }
        let mTotal = mIn + mOut + mCR + mCW
        let mCacheable = mIn + mCR + mCW
        msg["hours"] = hours
        msg["month"] = [
            "calls": mCalls, "tokens": mTotal, "in": mIn, "out": mOut, "cr": mCR, "cw": mCW,
            "cost": 0.0, "sessions": 0, "cache": mCacheable > 0 ? Int((Double(mCR) * 1000 / Double(mCacheable)).rounded()) : 0,
        ] as [String: Any]
    }
}
