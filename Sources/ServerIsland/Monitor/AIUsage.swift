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

    // 面板、副屏和后台摘要共享短时快照。独立锁只在后台使用，显式刷新绕过缓存。
    private static let readLock = NSLock()
    private static var recent: (at: Date, detail: Bool, value: [String: Any]?, prices: [String: ModelPrice])?
    static func sharedSnapshot(dashboard: Bool, force: Bool = false) -> [String: Any]? {
        sharedSnapshotWithPrices(dashboard: dashboard, force: force).snapshot
    }

    /// 一次获取共享快照与模型单价，避免相邻调用重复开库读取。
    static func sharedSnapshotWithPrices(dashboard: Bool = false, force: Bool = false) -> (snapshot: [String: Any]?, prices: [String: ModelPrice]) {
        readLock.lock()
        defer { readLock.unlock() }
        let now = Date()
        if !force, let hit = recent, hit.detail || !dashboard,
           Calendar.current.isDate(hit.at, inSameDayAs: now), (0..<30).contains(now.timeIntervalSince(hit.at)) {
            return (hit.value, hit.prices)
        }
        let result = snapshotWithPrices(databasePath: databasePath, localHome: NSHomeDirectory(), now: now, dashboard: dashboard)
        recent = (now, dashboard, result.snapshot, result.prices)
        return result
    }

    /// 读一次，返回 `ai` 快照（CC Switch SQLite 优先，未经过代理的工具自动回退读本机只读会话日志）。
    static func snapshot(now: Date = Date(), dashboard: Bool = false) -> [String: Any]? {
        snapshot(databasePath: databasePath, localHome: NSHomeDirectory(), now: now, dashboard: dashboard)
    }

    static func snapshot(databasePath dbPath: String, localHome: String?, now: Date = Date(),
                         dashboard: Bool = false, calendar: Calendar = .current) -> [String: Any]? {
        snapshotWithPrices(databasePath: dbPath, localHome: localHome, now: now, dashboard: dashboard, calendar: calendar).snapshot
    }

    private static func snapshotWithPrices(databasePath dbPath: String, localHome: String?, now: Date = Date(),
                                           dashboard: Bool = false, calendar: Calendar = .current) -> (snapshot: [String: Any]?, prices: [String: ModelPrice]) {
        let localRes = ccSwitchSnapshot(databasePath: dbPath, now: now, dashboard: dashboard, calendar: calendar)
        let prices = localRes?.prices ?? (FileManager.default.isReadableFile(atPath: dbPath) ? modelPrices(databasePath: dbPath) : [:])
        let excluded: Set<String>
        if let local = localRes {
            let hidden = Set(local.visibility.filter { !$0.value }.map { canonicalTool($0.key) })
            excluded = local.proxiedTools.union(hidden)
        } else {
            excluded = []
        }
        guard let localHome else { return (localRes?.msg, prices) }
        let directBuckets = collectLocalAgentBuckets(home: localHome, excluding: excluded, now: now, useCache: localHome == NSHomeDirectory())
        if directBuckets.isEmpty { return (localRes?.msg, prices) }
        let directSnap = remoteSnapshot(from: directBuckets, now: now, calendar: calendar, prices: prices)
        var base = mergedSnapshot(local: localRes?.msg, remotes: [directSnap])
        if localRes == nil, var msg = base {
            // 无 CC Switch 时补齐 hours 与 month，供副屏使用。
            fillLocalFallbackSummary(&msg, buckets: directBuckets, now: now, calendar: calendar)
            base = msg
        }
        return (base, prices)
    }

    /// 读取本机 CC Switch 数据库里的模型单价表（供远端与本机直读模型估算费用）。
    static func modelPrices(databasePath dbPath: String = databasePath) -> [String: ModelPrice] {
        guard FileManager.default.isReadableFile(atPath: dbPath) else { return [:] }
        let isDefault = dbPath == databasePath
        let fp = isDefault ? ccSwitchFingerprint(databasePath: dbPath) : nil
        if isDefault, let fp {
            cacheLock.lock()
            if let c = priceCache, c.key == fp, Date().timeIntervalSince(c.at) < 600 {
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
        if isDefault, let fp {
            cacheLock.lock()
            priceCache = (fp, Date(), prices)
            cacheLock.unlock()
        }
        return prices
    }

    private static func pricingFingerprint(_ db: OpaquePointer) -> String {
        guard !rows(db, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='model_pricing'").isEmpty else { return "" }
        let cols = Set(rows(db, "PRAGMA table_info(model_pricing)").compactMap { $0.count > 1 ? $0[1].lowercased() : nil })
        let inCol = ["input_cost_per_million", "input_price_per_million", "input_price", "input_cost"].first(where: { cols.contains($0) })
        let outCol = ["output_cost_per_million", "output_price_per_million", "output_price", "output_cost"].first(where: { cols.contains($0) })
        if let inCol, let outCol {
            return (rows(db, "SELECT COUNT(*), COALESCE(ROUND(SUM(CAST(\(inCol) AS REAL) + CAST(\(outCol) AS REAL)), 4), 0) FROM model_pricing").first ?? []).joined(separator: ":")
        }
        return (rows(db, "SELECT COUNT(*) FROM model_pricing").first ?? []).joined(separator: ":")
    }

    private static func ccSwitchFingerprint(databasePath dbPath: String) -> String? {
        var db: OpaquePointer?
        guard sqlite3_open_v2(dbPath, &db, SQLITE_OPEN_READONLY, nil) == SQLITE_OK, let db else {
            sqlite3_close(db)
            return nil
        }
        defer { sqlite3_close(db) }
        sqlite3_busy_timeout(db, 1000)
        let logFp = (rows(db, "SELECT COUNT(*), COALESCE(MAX(rowid), 0) FROM proxy_request_logs").first ?? []).joined(separator: "|")
        return logFp + "|" + pricingFingerprint(db)
    }

    nonisolated static func canonicalTool(_ raw: String) -> String {
        switch raw.trimmingCharacters(in: .whitespaces).lowercased() {
        case "claude-desktop": return "claude"
        case "agy": return "antigravity"
        case "deepseek-harness", "deepseek_harness": return "dsh"
        case let s: return s
        }
    }

    nonisolated static func canonicalModelName(_ raw: String) -> String {
        var s = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !s.isEmpty, s.lowercased() != "unknown" else { return "" }
        if let slash = s.lastIndex(of: "/"), slash < s.index(before: s.endIndex) {
            let tail = String(s[s.index(after: slash)...]).trimmingCharacters(in: .whitespacesAndNewlines)
            if !tail.isEmpty { s = tail }
        }
        return s
    }

    struct DayUsage {
        var json: [String: Any] {
            var row: [String: Any] = ["day": day, "app": tool, "model": model, "tokens": tokens, "calls": calls]
            if let cost { row["cost"] = cost }
            return row
        }
        var day: Int
        var tool: String
        var model: String
        var tokens: Int64
        var calls: Int
        var cost: Double?
    }

    private struct ModelStats {
        var calls = 0
        var err = 0
        var tokens: Int64 = 0
        var cost = 0.0
        var covered: Int64 = 0
        var costKnown = false
        var inTok: Int64 = 0
        var outTok: Int64 = 0
        var crTok: Int64 = 0
        var cwTok: Int64 = 0
        var ttftSum = 0.0
        var ttftCount = 0
        var tpsOutSum = 0.0
        var tpsDurSum = 0.0
        var tpsWeighted = 0.0
        var tpsWeight = 0
        var costMismatch = false
        var days: [Int64]? = nil
        var hours: [Int64]? = nil

        mutating func addSerialized(_ entry: [String: Any]) {
            let ecCalls = entry["calls"] as? Int ?? 0
            calls += ecCalls
            err += entry["err"] as? Int ?? 0
            tokens += entry["tokens"] as? Int64 ?? 0
            if let ec = entry["cost"] as? Double {
                cost += ec
                covered += (entry["covered"] as? Int64) ?? (entry["tokens"] as? Int64 ?? 0)
                costKnown = true
            }
            if let m = entry["mix"] as? [Int64], m.count == 4 {
                inTok += m[0]; outTok += m[1]; crTok += m[2]; cwTok += m[3]
            }
            let wt = max(1, ecCalls)
            if let tt = entry["ttft"] as? Int, tt > 0 {
                ttftSum += Double(tt * wt)
                ttftCount += wt
            }
            if let sp = entry["tps"] as? Int, sp > 0 {
                tpsWeighted += Double(sp * wt)
                tpsWeight += wt
            }
            if let ds = entry["days"] as? [Int64], ds.count == 7 {
                var acc = days ?? Array(repeating: Int64(0), count: 7)
                for i in 0..<7 { acc[i] += ds[i] }
                days = acc
            }
            if let hs = entry["hours"] as? [Int64], hs.count == 24 {
                var acc = hours ?? Array(repeating: Int64(0), count: 24)
                for i in 0..<24 { acc[i] += hs[i] }
                hours = acc
            }
        }

        mutating func addBucket(_ b: RemoteAgentBucket, total: Int64, matchedCost: Double?,
                                dayIdx: Int, todayHour: Int?) {
            calls += b.calls
            tokens += total
            inTok += b.inputTokens; outTok += b.outputTokens; crTok += b.cacheReadTokens; cwTok += b.cacheWriteTokens
            if let c = matchedCost {
                cost += c
                covered += total
                if !costMismatch { costKnown = true }
            } else {
                costMismatch = true
                costKnown = false
            }
            var d = days ?? Array(repeating: Int64(0), count: 7)
            d[dayIdx] += total
            days = d
            if let hr = todayHour {
                var h = hours ?? Array(repeating: Int64(0), count: 24)
                h[hr] += total
                hours = h
            }
        }

        mutating func addProxyCols(_ cols: [String], offset: Int) -> (Double, Double) {
            calls += Int(Double(cols[offset]) ?? 0)
            err += Int(Double(cols[offset + 1]) ?? 0)
            tokens += Int64(Double(cols[offset + 2]) ?? 0)
            inTok += Int64(Double(cols[offset + 3]) ?? 0)
            outTok += Int64(Double(cols[offset + 4]) ?? 0)
            crTok += Int64(Double(cols[offset + 5]) ?? 0)
            cwTok += Int64(Double(cols[offset + 6]) ?? 0)
            ttftSum += Double(cols[offset + 7]) ?? 0
            ttftCount += Int(Double(cols[offset + 8]) ?? 0)
            let sout = Double(cols[offset + 9]) ?? 0
            let sdur = Double(cols[offset + 10]) ?? 0
            tpsOutSum += sout
            tpsDurSum += sdur
            cost += Double(cols[offset + 11]) ?? 0
            costKnown = true
            return (sout, sdur)
        }
    }

    private nonisolated static func accumulateModels(_ dst: inout [String: ModelStats], _ entries: [[String: Any]]) {
        for entry in entries {
            let name = canonicalModelName(entry["model"] as? String ?? "")
            var cur = dst[name] ?? ModelStats()
            cur.addSerialized(entry)
            dst[name] = cur
        }
    }

    private nonisolated static func serializeModels(_ dict: [String: ModelStats],
                                                    daysMap: [String: [Int64]] = [:],
                                                    hoursMap: [String: [Int64]] = [:]) -> [[String: Any]] {
        dict.sorted { $0.value.tokens == $1.value.tokens ? $0.key < $1.key : $0.value.tokens > $1.value.tokens }
            .map { key, s in
                var row: [String: Any] = ["model": key, "calls": s.calls, "tokens": s.tokens]
                if s.covered > 0 { row["covered"] = s.covered }
                if s.costKnown { row["cost"] = (s.cost * 1000).rounded() / 1000 }
                if s.err > 0 { row["err"] = s.err }
                let hasMix = s.inTok > 0 || s.outTok > 0 || s.crTok > 0 || s.cwTok > 0
                if hasMix {
                    row["mix"] = [s.inTok, s.outTok, s.crTok, s.cwTok] as [Int64]
                    let cacheable = s.inTok + s.crTok + s.cwTok
                    if cacheable > 0 {
                        row["cache"] = Int((Double(s.crTok) * 1000 / Double(cacheable)).rounded())
                    }
                }
                let ttft = s.ttftCount > 0 ? Int((s.ttftSum / Double(s.ttftCount)).rounded()) : 0
                if ttft > 0 { row["ttft"] = ttft }
                let tps = s.tpsDurSum > 0 ? Int((s.tpsOutSum * 1000 / s.tpsDurSum).rounded())
                    : (s.tpsWeight > 0 ? Int((s.tpsWeighted / Double(s.tpsWeight)).rounded()) : 0)
                if tps > 0 { row["tps"] = tps }
                if let d = s.days ?? daysMap[key] { row["days"] = d }
                if let h = s.hours ?? hoursMap[key] { row["hours"] = h }
                return row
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
        let visKey = visibilityKey(for: visibility)
        let isDefaultDB = dbPath == databasePath
        let logFp = (rows(db, "SELECT COUNT(*), COALESCE(MAX(rowid), 0) FROM proxy_request_logs").first ?? []).joined(separator: "|")
        let pricingFp = pricingFingerprint(db)
        // priceCache 使用与 modelPrices() 一致的 2 段指纹，避免命中失效。
        let priceKey = logFp + "|" + pricingFp
        let fingerprint = priceKey + "|" + String(Int(cal.startOfDay(for: now).timeIntervalSince1970)) + "|" + visKey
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

        let rawModelSQL = "CASE WHEN LOWER(TRIM(l.model)) = 'unknown' THEN '' ELSE COALESCE(TRIM(l.model), '') END"
        var daily: [DayUsage] = []
        var modelDays: [String: [Int64]] = [:]
        var toolModelDays: [String: [String: [Int64]]] = [:]
        var modelHours: [String: [Int64]] = [:]
        var toolModelHours: [String: [String: [Int64]]] = [:]
        if dashboard {
            let mdSQL = "SELECT \(canonicalAppSQL), \(rawModelSQL), date(l.created_at, 'unixepoch', 'localtime'), SUM(\(realTotal)), COUNT(*), SUM(CAST(l.total_cost_usd AS REAL)) FROM proxy_request_logs l WHERE l.created_at >= \(weekStart) AND l.created_at <= \(end) AND \(filter) GROUP BY 1, 2, 3"
            for r in rows(db, mdSQL) where r.count >= 4 {
                guard let idx = dayIndexMap[r[2]] else { continue }
                let m = canonicalModelName(r[1])
                let val = Int64(Double(r[3]) ?? 0)
                if r.count >= 6 {
                    daily.append(DayUsage(day: idx, tool: r[0], model: m, tokens: val, calls: Int(r[4]) ?? 0, cost: Double(r[5])))
                }
                modelDays[m, default: Array(repeating: 0, count: 7)][idx] += val
                toolModelDays[r[0], default: [:]][m, default: Array(repeating: 0, count: 7)][idx] += val
            }
            let mhSQL = "SELECT \(canonicalAppSQL), \(rawModelSQL), (l.created_at - \(todayStart)) / 3600, SUM(\(realTotal)) FROM proxy_request_logs l WHERE l.created_at >= \(todayStart) AND l.created_at <= \(end) AND \(filter) GROUP BY 1, 2, 3"
            for r in rows(db, mhSQL) where r.count >= 4 {
                guard let h = Int(r[2]), h >= 0, h < 24 else { continue }
                let m = canonicalModelName(r[1])
                let val = Int64(Double(r[3]) ?? 0)
                modelHours[m, default: Array(repeating: 0, count: 24)][h] += val
                toolModelHours[r[0], default: [:]][m, default: Array(repeating: 0, count: 24)][h] += val
            }
        }

        func modelBreakdown(_ start: Int) -> (models: [[String: Any]], tps: Int) {
            let ms = rows(db, """
                SELECT \(rawModelSQL),
                  COUNT(*),
                  COALESCE(SUM(CASE WHEN l.status_code >= 400 THEN 1 ELSE 0 END), 0),
                  COALESCE(SUM(\(realTotal)), 0),
                  COALESCE(SUM(\(freshInput)), 0),
                  COALESCE(SUM(l.output_tokens), 0),
                  COALESCE(SUM(l.cache_read_tokens), 0),
                  COALESCE(SUM(l.cache_creation_tokens), 0),
                  COALESCE(SUM(CASE WHEN l.first_token_ms > 0 THEN l.first_token_ms ELSE 0 END), 0),
                  COALESCE(SUM(CASE WHEN l.first_token_ms > 0 THEN 1 ELSE 0 END), 0),
                  COALESCE(SUM(CASE WHEN \(streamed) THEN l.output_tokens ELSE 0 END), 0),
                  COALESCE(SUM(CASE WHEN \(streamed) THEN l.latency_ms - l.first_token_ms ELSE 0 END), 0),
                  COALESCE(SUM(CAST(l.total_cost_usd AS REAL)), 0)
                FROM proxy_request_logs l WHERE l.created_at >= \(start) AND l.created_at <= \(end) AND \(filter)
                GROUP BY 1 ORDER BY 4 DESC, 1
                """)
            var stats: [String: ModelStats] = [:]
            var totalOut = 0.0
            var totalDur = 0.0
            for r in ms where r.count >= 13 {
                let name = canonicalModelName(r[0])
                var cur = stats[name] ?? ModelStats()
                let (sout, sdur) = cur.addProxyCols(r, offset: 1)
                stats[name] = cur
                totalOut += sout
                totalDur += sdur
            }
            let mapped = serializeModels(stats, daysMap: modelDays, hoursMap: modelHours)
            return (mapped, totalDur > 0 ? Int((totalOut * 1000 / totalDur).rounded()) : 0)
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
        func periodDict(_ vals: [Double], costPrecision: Double, breakData: (models: [[String: Any]], tps: Int)?,
                        extra: [String: Any] = [:]) -> [String: Any] {
            let cacheable = vals[4] + vals[6] + vals[7]
            var d: [String: Any] = [
                "calls": Int(vals[0]), "ok": Int(vals[1]), "err": Int(vals[2]), "tokens": Int64(vals[3]),
                "cost": (vals[8] * costPrecision).rounded() / costPrecision, "ttft": Int(vals[9]),
                "cache": cacheable > 0 ? Int((vals[6] * 1000 / cacheable).rounded()) : 0,
            ]
            for (k, v) in extra { d[k] = v }
            if let b = breakData {
                d["tps"] = b.tps
                d["mix"] = [vals[4], vals[5], vals[6], vals[7]].map { Int64($0) }
                d["models"] = b.models
            }
            return d
        }
        let todayBreak = dashboard ? modelBreakdown(todayStart) : nil
        let weekBreak = dashboard ? modelBreakdown(weekStart) : nil
        let monthBreak = dashboard ? modelBreakdown(monthStart) : nil
        var msg: [String: Any] = [
            "t": "ai", "daily": daily.map(\.json), "src": "cc-switch", "hasCost": true,
            "today": periodDict(today, costPrecision: 1000, breakData: nil),
            "week": periodDict(week, costPrecision: 100, breakData: weekBreak),
            "month": periodDict(month, costPrecision: 100, breakData: monthBreak, extra: [
                "in": Int64(month[4]), "out": Int64(month[5]), "cr": Int64(month[6]), "cw": Int64(month[7]), "sessions": sessions,
            ]),
            "hours": hours.map { Int64($0) }, "days": days.map { Int64($0) }, "apps": apps,
        ]
        if let l = latest {
            let status = Int(l[1]) ?? 0
            msg["latest"] = ["model": clip(l[0]), "status": status, "latency": Int(l[2]) ?? 0,
                             "failed": !l[3].isEmpty || status < 200 || status >= 400, "ago": max(0, end - (Int(l[4]) ?? end))]
        }
        if let t = top { msg["top"] = ["model": clip(t[0]), "calls": Int(t[1]) ?? 0] }
        let toolList = tools(db, todayStart: todayStart, weekStart: weekStart, monthStart: monthStart, dayIndexMap: dayIndexMap,
                             end: end, filter: filter, visibility: visibility, dashboard: dashboard,
                             modelDays: toolModelDays, modelHours: toolModelHours)
        msg["tools"] = toolList
        let proxiedTools = Set(toolList.compactMap { row -> String? in
            let w = (row["week"] as? [String: Any])?["tokens"] as? Int64 ?? 0
            guard w > 0, let a = row["app"] as? String else { return nil }
            return canonicalTool(a)
        })
        if let b = todayBreak {
            // 模型表和速度统计只给 AgentIsland 用，副屏消息保持原格式。
            msg["dashboard"] = [
                "mix": [today[4], today[5], today[6], today[7]].map { Int64($0) },
                "models": b.models,
                "tps": b.tps,
            ] as [String: Any]
        }
        let prices = loadModelPrices(db)
        if isDefaultDB {
            cacheLock.lock()
            cache[dashboard] = (fingerprint, now, msg, proxiedTools, prices)
            priceCache = (priceKey, now, prices)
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
        var approxModels: Set<String> = []

        func deriveFromTotal(cost: Double, inT: Double, outT: Double, crT: Double, cwT: Double) -> ModelPrice? {
            let units = inT + 5.0 * outT + 0.1 * crT + 1.25 * cwT
            guard cost > 0, units > 0 else { return nil }
            let base = cost / units
            return ModelPrice(inputPerToken: base, outputPerToken: base * 5.0,
                              cacheReadPerToken: base * 0.1, cacheWritePerToken: base * 1.25)
        }

        // 0) 历史汇总表（usage_daily_rollups）：早于 proxy_request_logs 保留期的模型也能保留参考单价（优先级最低）。
        if !rows(db, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='usage_daily_rollups'").isEmpty {
            let rCols = Set(rows(db, "PRAGMA table_info(usage_daily_rollups)").compactMap { $0.count > 1 ? $0[1].lowercased() : nil })
            if ["model", "total_cost_usd", "input_tokens", "output_tokens"].allSatisfy({ rCols.contains($0) }) {
                let crCol = rCols.contains("cache_read_tokens") ? "cache_read_tokens" : "0"
                let cwCol = rCols.contains("cache_creation_tokens") ? "cache_creation_tokens" : "0"
                let inExpr = (rCols.contains("app_type") && rCols.contains("input_token_semantics") && rCols.contains("cache_read_tokens") && rCols.contains("cache_creation_tokens"))
                    ? freshInput : "input_tokens"
                let sql = """
                    SELECT LOWER(TRIM(model)),
                      COALESCE(SUM(CAST(total_cost_usd AS REAL)), 0),
                      COALESCE(SUM(\(inExpr)), 0),
                      COALESCE(SUM(output_tokens), 0),
                      COALESCE(SUM(\(crCol)), 0),
                      COALESCE(SUM(\(cwCol)), 0)
                    FROM usage_daily_rollups
                    WHERE CAST(total_cost_usd AS REAL) > 0
                      AND TRIM(COALESCE(model, '')) <> '' AND LOWER(TRIM(model)) <> 'unknown'
                    GROUP BY 1
                    """
                for r in rows(db, sql) where r.count >= 6 {
                    if let p = deriveFromTotal(cost: Double(r[1]) ?? 0, inT: Double(r[2]) ?? 0,
                                               outT: Double(r[3]) ?? 0, crT: Double(r[4]) ?? 0, cwT: Double(r[5]) ?? 0) {
                        prices[r[0]] = p
                        approxModels.insert(r[0])
                    }
                }
            }
        }

        // 1) 从 proxy_request_logs 提取（优先使用分项成本列；单个模型只有 total_cost_usd、分项全为 0 时回退按总价推算）。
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
                  COALESCE(SUM(CAST(l.total_cost_usd AS REAL)), 0),
                  COALESCE(SUM(\(freshInput)), 0),
                  COALESCE(SUM(l.output_tokens), 0)
                FROM proxy_request_logs l
                WHERE l.status_code >= 200 AND l.status_code < 300
                  AND CAST(l.total_cost_usd AS REAL) > 0
                  AND TRIM(COALESCE(l.model, '')) <> '' AND LOWER(TRIM(l.model)) <> 'unknown'
                GROUP BY 1
                """
            for r in rows(db, sql) where r.count >= 14 {
                let name = r[0]
                let inC = Double(r[1]) ?? 0, inT = Double(r[2]) ?? 0
                let outC = Double(r[3]) ?? 0, outT = Double(r[4]) ?? 0
                let crC = Double(r[5]) ?? 0, crT = Double(r[6]) ?? 0
                let cwC = Double(r[7]) ?? 0, cwT = Double(r[8]) ?? 0
                let allCR = Double(r[9]) ?? 0, allCW = Double(r[10]) ?? 0
                let totalCost = Double(r[11]) ?? 0
                let allIn = Double(r[12]) ?? 0, allOut = Double(r[13]) ?? 0
                let inR = inT > 0 ? inC / inT : 0
                let outR = outT > 0 ? outC / outT : (inR > 0 ? inR * 5.0 : 0)
                let crR = crT > 0 ? crC / crT : (allCR > 0 ? 0 : (inR > 0 ? inR * 0.1 : 0))
                let cwR = cwT > 0 ? cwC / cwT : (allCW > 0 ? 0 : (inR > 0 ? inR * 1.25 : 0))
                if inR > 0 || outR > 0 || crR > 0 || cwR > 0 {
                    prices[name] = ModelPrice(inputPerToken: inR, outputPerToken: outR, cacheReadPerToken: crR, cacheWritePerToken: cwR)
                    approxModels.remove(name)
                } else if let p = deriveFromTotal(cost: totalCost, inT: allIn, outT: allOut, crT: allCR, cwT: allCW) {
                    prices[name] = p
                    approxModels.insert(name)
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
                if let p = deriveFromTotal(cost: Double(r[1]) ?? 0, inT: Double(r[2]) ?? 0,
                                           outT: Double(r[3]) ?? 0, crT: Double(r[4]) ?? 0, cwT: Double(r[5]) ?? 0) {
                    prices[r[0]] = p
                    approxModels.insert(r[0])
                }
            }
        }

        // 2) 若数据库存在 model_pricing 表，用其中的显式配置单价覆盖/补齐。
        var explicitPrices: [String: ModelPrice] = [:]
        let hasPricingTable = !(rows(db, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='model_pricing'").isEmpty)
        if hasPricingTable {
            let pCols = Set(rows(db, "PRAGMA table_info(model_pricing)").compactMap { $0.count > 1 ? $0[1].lowercased() : nil })
            if let idCol = ["model_id", "model", "id", "name"].first(where: { pCols.contains($0) }),
               let inCol = ["input_cost_per_million", "input_price_per_million", "input_price", "input_cost"].first(where: { pCols.contains($0) }),
               let outCol = ["output_cost_per_million", "output_price_per_million", "output_price", "output_cost"].first(where: { pCols.contains($0) }) {
                let crCol = ["cache_read_cost_per_million", "cache_read_price_per_million", "cache_read_price", "cache_read_cost"].first(where: { pCols.contains($0) })
                let cwCol = ["cache_creation_cost_per_million", "cache_write_cost_per_million", "cache_creation_price", "cache_write_price"].first(where: { pCols.contains($0) })
                let hasDisplayName = pCols.contains("display_name")
                let scale = inCol.contains("per_token") ? 1.0 : 1_000_000.0
                let crExpr = crCol.map { "COALESCE(CAST(\($0) AS REAL), 0)" } ?? "0"
                let cwExpr = cwCol.map { "COALESCE(CAST(\($0) AS REAL), 0)" } ?? "0"
                let dnExpr = hasDisplayName ? "COALESCE(LOWER(TRIM(display_name)), '')" : "''"
                var displayAliases: [(String, ModelPrice)] = []
                for r in rows(db, "SELECT LOWER(TRIM(\(idCol))), COALESCE(CAST(\(inCol) AS REAL), 0), COALESCE(CAST(\(outCol) AS REAL), 0), \(crExpr), \(cwExpr), \(dnExpr) FROM model_pricing WHERE TRIM(COALESCE(\(idCol), '')) <> ''") where r.count >= 6 {
                    let inR = (Double(r[1]) ?? 0) / scale
                    let outR = (Double(r[2]) ?? 0) / scale
                    let crR = (Double(r[3]) ?? 0) / scale
                    let cwR = (Double(r[4]) ?? 0) / scale
                    if inR > 0 || outR > 0 {
                        let p = ModelPrice(inputPerToken: inR, outputPerToken: outR, cacheReadPerToken: crR, cacheWritePerToken: cwR)
                        prices[r[0]] = p
                        explicitPrices[r[0]] = p
                        approxModels.remove(r[0])
                        if !r[5].isEmpty { displayAliases.append((r[5], p)) }
                    }
                }
                for (dn, p) in displayAliases {
                    if explicitPrices[dn] == nil { explicitPrices[dn] = p }
                    if prices[dn] == nil { prices[dn] = p }
                }
            }
        }
        // 对于只有总价估算的日志模型（如 opencode 的 step-5），若在 model_pricing 里有对应显式单价（如 step-5-preview），优先采用显式单价。
        if !explicitPrices.isEmpty {
            for name in approxModels {
                if let exact = matchModelPrice(name, prices: explicitPrices) {
                    prices[name] = exact
                }
            }
        }
        return prices
    }

    private static func visibilityKey(for visibility: [String: Bool]) -> String {
        visibility.keys.sorted().map { "\($0)=\(visibility[$0] == true)" }.joined(separator: ",")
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
    private static func tools(_ db: OpaquePointer, todayStart: Int, weekStart: Int, monthStart: Int, dayIndexMap: [String: Int],
                              end: Int, filter: String, visibility: [String: Bool], dashboard: Bool,
                              modelDays: [String: [String: [Int64]]], modelHours: [String: [String: [Int64]]]) -> [[String: Any]] {
        let canonicalVis = visibility.reduce(into: [String: Bool]()) { acc, kv in
            let k = canonicalTool(kv.key)
            acc[k] = (acc[k] ?? true) && kv.value
        }
        let tool = canonicalAppSQL
        // 最后五列：平均首字时间（毫秒），有首字时间的输出 token 和生成用时，输出 token 总数（用于构成 mix），失败调用数。
        let sums = "COUNT(*), COALESCE(SUM(\(realTotal)), 0), COALESCE(SUM(CAST(l.total_cost_usd AS REAL)), 0), "
            + "COALESCE(SUM(\(freshInput)), 0), COALESCE(SUM(l.cache_read_tokens), 0), COALESCE(SUM(l.cache_creation_tokens), 0), "
            + "COALESCE(AVG(CASE WHEN l.first_token_ms > 0 THEN l.first_token_ms END), 0), "
            + "COALESCE(SUM(CASE WHEN \(streamed) THEN l.output_tokens END), 0), COALESCE(SUM(CASE WHEN \(streamed) THEN l.latency_ms - l.first_token_ms END), 0), "
            + "COALESCE(SUM(l.output_tokens), 0), COALESCE(SUM(CASE WHEN l.status_code >= 400 THEN 1 ELSE 0 END), 0)"
        func byTool(_ start: Int) -> [String: [Double]] {
            var out: [String: [Double]] = [:]
            for r in rows(db, "SELECT \(tool), \(sums) FROM proxy_request_logs l WHERE l.created_at >= \(start) AND l.created_at <= \(end) AND \(filter) GROUP BY 1") {
                out[r[0]] = r.dropFirst().map { Double($0) ?? 0 }
            }
            return out
        }
        func toolModels(_ start: Int) -> [String: [[String: Any]]] {
            var perToolStats: [String: [String: ModelStats]] = [:]
            let rawModelSQL = "CASE WHEN LOWER(TRIM(l.model)) = 'unknown' THEN '' ELSE COALESCE(TRIM(l.model), '') END"
            let sql = """
                SELECT \(tool), \(rawModelSQL),
                  COUNT(*),
                  COALESCE(SUM(CASE WHEN l.status_code >= 400 THEN 1 ELSE 0 END), 0),
                  COALESCE(SUM(\(realTotal)), 0),
                  COALESCE(SUM(\(freshInput)), 0),
                  COALESCE(SUM(l.output_tokens), 0),
                  COALESCE(SUM(l.cache_read_tokens), 0),
                  COALESCE(SUM(l.cache_creation_tokens), 0),
                  COALESCE(SUM(CASE WHEN l.first_token_ms > 0 THEN l.first_token_ms ELSE 0 END), 0),
                  COALESCE(SUM(CASE WHEN l.first_token_ms > 0 THEN 1 ELSE 0 END), 0),
                  COALESCE(SUM(CASE WHEN \(streamed) THEN l.output_tokens ELSE 0 END), 0),
                  COALESCE(SUM(CASE WHEN \(streamed) THEN l.latency_ms - l.first_token_ms ELSE 0 END), 0),
                  COALESCE(SUM(CAST(l.total_cost_usd AS REAL)), 0)
                FROM proxy_request_logs l WHERE l.created_at >= \(start) AND l.created_at <= \(end) AND \(filter)
                GROUP BY 1, 2 ORDER BY 5 DESC, 2
                """
            for r in rows(db, sql) where r.count >= 14 {
                let name = canonicalModelName(r[1])
                var cur = perToolStats[r[0], default: [:]][name] ?? ModelStats()
                _ = cur.addProxyCols(r, offset: 2)
                perToolStats[r[0], default: [:]][name] = cur
            }
            var out: [String: [[String: Any]]] = [:]
            for (appName, mDict) in perToolStats {
                out[appName] = serializeModels(mDict, daysMap: modelDays[appName] ?? [:], hoursMap: modelHours[appName] ?? [:])
            }
            return out
        }
        let today = byTool(todayStart), week = byTool(weekStart), month = dashboard ? byTool(monthStart) : [:]
        var days: [String: [Int64]] = [:]
        for r in rows(db, "SELECT \(tool), date(l.created_at, 'unixepoch', 'localtime'), SUM(\(realTotal)) FROM proxy_request_logs l WHERE l.created_at >= \(weekStart) AND l.created_at <= \(end) AND \(filter) GROUP BY 1, 2") {
            if let d = dayIndexMap[r[1]] { days[r[0], default: Array(repeating: 0, count: 7)][d] += Int64(Double(r[2]) ?? 0) }
        }
        var toolHours: [String: [Int64]] = [:]
        if dashboard {
            for r in rows(db, "SELECT \(tool), (l.created_at - \(todayStart)) / 3600, SUM(\(realTotal)) FROM proxy_request_logs l WHERE l.created_at >= \(todayStart) AND l.created_at <= \(end) AND \(filter) GROUP BY 1, 2") {
                if let h = Int(r[1]), h >= 0, h < 24 {
                    toolHours[r[0], default: Array(repeating: 0, count: 24)][h] += Int64(Double(r[2]) ?? 0)
                }
            }
        }
        let todayModMap = dashboard ? toolModels(todayStart) : [:]
        let weekModMap = dashboard ? toolModels(weekStart) : [:]
        let monthModMap = dashboard ? toolModels(monthStart) : [:]
        let activeKeys = dashboard ? Array(Set(week.keys).union(month.keys)) : Array(week.keys)
        let active = activeKeys.filter { canonicalVis[$0] != false }.sorted { a, b in
            let wa = week[a]?[1] ?? 0, wb = week[b]?[1] ?? 0
            if wa != wb { return wa > wb }
            let ma = month[a]?[1] ?? 0, mb = month[b]?[1] ?? 0
            return ma == mb ? a < b : ma > mb
        }
        let zero = Array(repeating: 0.0, count: 11)
        func periodRow(_ v: [Double], models: [[String: Any]]? = nil) -> [String: Any] {
            let cacheable = v[3] + v[4] + v[5]
            var d: [String: Any] = [
                "calls": Int(v[0]), "err": Int(v[10]), "tokens": Int64(v[1]), "cost": (v[2] * 100).rounded() / 100,
                "cache": cacheable > 0 ? Int((v[4] * 1000 / cacheable).rounded()) : -1,
                "ttft": Int(v[6]), "tps": v[8] > 0 ? Int((v[7] * 1000 / v[8]).rounded()) : 0,
            ]
            if dashboard {
                d["mix"] = [Int64(v[3]), Int64(v[9]), Int64(v[4]), Int64(v[5])]
                if let models { d["models"] = models }
            }
            return d
        }
        let used: [[String: Any]] = active.map { name in
            let t = today[name] ?? zero, w = week[name] ?? zero, m = month[name] ?? zero
            var o: [String: Any] = [
                "app": name, "hasCost": true,
                "today": periodRow(t),
                "week": periodRow(w, models: dashboard ? (weekModMap[name] ?? []) : nil),
                "days": days[name] ?? Array(repeating: 0, count: 7),
            ]
            let q = name.replacingOccurrences(of: "'", with: "''")
            if dashboard {
                o["month"] = periodRow(m, models: monthModMap[name] ?? [])
                o["hours"] = toolHours[name] ?? Array(repeating: Int64(0), count: 24)
                o["models"] = todayModMap[name] ?? []
            }
            if let topMod = rows(db, "SELECT l.model, COUNT(*) FROM proxy_request_logs l WHERE \(tool) = '\(q)' AND l.created_at >= \(weekStart) AND l.created_at <= \(end) AND l.model <> '' AND \(filter) GROUP BY l.model ORDER BY 2 DESC, 1 LIMIT 1").first {
                o["model"] = topMod[0].count > 30 ? String(topMod[0].prefix(29)) + "…" : topMod[0]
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
        let idle = canonicalVis.keys.sorted().filter { canonicalVis[$0] == true && !activeKeys.contains($0) }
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
        var hours = Array(repeating: Int64(0), count: 24)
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
        var modelStats: [String: ModelStats] = [:]
        var weekModelStats: [String: ModelStats] = [:]

        struct ToolAgg {
            var days = Array(repeating: Int64(0), count: 7)
            var hours = Array(repeating: Int64(0), count: 24)
            var weekTokens: Int64 = 0
            var weekCalls = 0
            var weekCost = 0.0
            var weekIn: Int64 = 0
            var weekOut: Int64 = 0
            var weekCR: Int64 = 0
            var weekCW: Int64 = 0
            var hasCost = false
            var todayCalls = 0
            var todayCost = 0.0
            var todayIn: Int64 = 0
            var todayOut: Int64 = 0
            var todayCR: Int64 = 0
            var todayCW: Int64 = 0
            var models: [String: ModelStats] = [:]
            var weekModels: [String: ModelStats] = [:]
        }
        var daily: [DayUsage] = []
        var perTool: [String: ToolAgg] = [:]
        var matches: [String: ModelPrice?] = [:]

        for b in buckets {
            guard let date = parseUTCHour(b.hourUTC, calendar: utcCal),
                  let dayIdx = calendar.dateComponents([.day], from: weekStart, to: calendar.startOfDay(for: date)).day,
                  dayIdx >= 0, dayIdx < 7 else { continue }
            let total = b.inputTokens + b.outputTokens + b.cacheReadTokens + b.cacheWriteTokens
            let tool = b.tool.isEmpty ? "antigravity" : canonicalTool(b.tool)
            let matched = matches[b.model] ?? matchModelPrice(b.model, prices: prices)
            matches.updateValue(matched, forKey: b.model)
            let matchedCost: Double? = matched.map { $0.cost(for: b) }
            let bCost = matchedCost ?? 0
            let modelName = canonicalModelName(b.model)
            let todayHr: Int? = {
                guard dayIdx == 6 else { return nil }
                let h = calendar.component(.hour, from: date)
                return (0..<24).contains(h) ? h : nil
            }()
            daily.append(DayUsage(day: dayIdx, tool: tool, model: modelName, tokens: total, calls: b.calls, cost: matchedCost))
            days[dayIdx] += total
            weekTokens += total
            weekCalls += b.calls
            weekIn += b.inputTokens
            weekOut += b.outputTokens
            weekCR += b.cacheReadTokens
            weekCW += b.cacheWriteTokens

            weekModelStats[modelName, default: ModelStats()].addBucket(b, total: total, matchedCost: matchedCost, dayIdx: dayIdx, todayHour: todayHr)

            var ta = perTool[tool] ?? ToolAgg()
            ta.days[dayIdx] += total
            ta.weekTokens += total
            ta.weekCalls += b.calls
            ta.weekIn += b.inputTokens
            ta.weekOut += b.outputTokens
            ta.weekCR += b.cacheReadTokens
            ta.weekCW += b.cacheWriteTokens

            ta.weekModels[modelName, default: ModelStats()].addBucket(b, total: total, matchedCost: matchedCost, dayIdx: dayIdx, todayHour: todayHr)

            if matched != nil {
                weekCost += bCost
                anyWeekCost = true
                ta.weekCost += bCost
                ta.hasCost = true
            }

            if dayIdx == 6 {
                if let hr = todayHr {
                    hours[hr] += total
                    ta.hours[hr] += total
                }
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

                modelStats[modelName, default: ModelStats()].addBucket(b, total: total, matchedCost: matchedCost, dayIdx: dayIdx, todayHour: todayHr)

                ta.todayCalls += b.calls
                ta.todayIn += b.inputTokens
                ta.todayOut += b.outputTokens
                ta.todayCR += b.cacheReadTokens
                ta.todayCW += b.cacheWriteTokens

                ta.models[modelName, default: ModelStats()].addBucket(b, total: total, matchedCost: matchedCost, dayIdx: dayIdx, todayHour: todayHr)
            }
            perTool[tool] = ta
        }

        let todayTotal = todayIn + todayOut + todayCR + todayCW
        let cacheable = todayIn + todayCR + todayCW
        let cachePermille = cacheable > 0 ? Int((Double(todayCR) * 1000 / Double(cacheable)).rounded()) : 0
        let weekCacheable = weekIn + weekCR + weekCW
        let weekCachePermille = weekCacheable > 0 ? Int((Double(weekCR) * 1000 / Double(weekCacheable)).rounded()) : 0
        let zeroHours = Array(repeating: Int64(0), count: 24)
        func withEmptyHours(_ d: [String: ModelStats]) -> [String: ModelStats] {
            d.mapValues { var x = $0; if x.hours == nil { x.hours = zeroHours }; return x }
        }
        let models = serializeModels(withEmptyHours(modelStats))
        let weekModels = serializeModels(withEmptyHours(weekModelStats))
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
                let wCacheable = ta.weekIn + ta.weekCR + ta.weekCW
                let wCache = wCacheable > 0 ? Int((Double(ta.weekCR) * 1000 / Double(wCacheable)).rounded()) : -1
                return [
                    "app": tool, "hasCost": ta.hasCost || hasCost,
                    "today": [
                        "calls": ta.todayCalls, "err": 0, "tokens": tTotal, "cost": (ta.todayCost * 1000).rounded() / 1000,
                        "cache": tCache, "ttft": 0, "tps": 0,
                        "mix": [ta.todayIn, ta.todayOut, ta.todayCR, ta.todayCW],
                    ] as [String: Any],
                    "week": [
                        "calls": ta.weekCalls, "err": 0, "tokens": ta.weekTokens, "cost": (ta.weekCost * 100).rounded() / 100,
                        "cache": wCache, "ttft": 0, "tps": 0,
                        "mix": [ta.weekIn, ta.weekOut, ta.weekCR, ta.weekCW],
                        "models": serializeModels(withEmptyHours(ta.weekModels)),
                    ] as [String: Any],
                    "hours": ta.hours,
                    "days": ta.days,
                    "models": serializeModels(withEmptyHours(ta.models)),
                ] as [String: Any]
            }

        return [
            "t": "ai", "daily": daily.map(\.json), "src": "remote", "hasCost": overallHasCost, "partialCost": isPartial,
            "today": [
                "calls": todayCalls, "err": 0, "tokens": todayTotal, "cost": (todayCost * 1000).rounded() / 1000,
                "cache": cachePermille, "ttft": 0,
            ] as [String: Any],
            "week": [
                "tokens": weekTokens, "cost": (weekCost * 100).rounded() / 100,
                "calls": weekCalls, "err": 0, "cache": weekCachePermille, "ttft": 0, "tps": 0,
                "mix": [weekIn, weekOut, weekCR, weekCW], "models": weekModels,
            ] as [String: Any],
            "hours": hours,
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
        var todayErr = 0
        var todayTokens: Int64 = 0
        var todayCost = 0.0
        var ttftWeighted = 0.0
        var ttftWeight = 0
        var weekCalls = 0
        var weekErr = 0
        var weekTokens: Int64 = 0
        var weekCost = 0.0
        var weekTTFTWeighted = 0.0
        var weekTTFTWeight = 0
        var weekTPSWeighted = 0.0
        var weekTPSWeight = 0
        var weekMix: [Int64] = [0, 0, 0, 0]
        var mix: [Int64] = [0, 0, 0, 0]
        var days: [Int64] = Array(repeating: 0, count: 7)
        var hours: [Int64] = Array(repeating: 0, count: 24)
        var hasHours = false
        var tpsWeighted = 0.0
        var tpsWeight = 0
        var models: [String: ModelStats] = [:]
        var weekModels: [String: ModelStats] = [:]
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
            todayErr += t["err"] as? Int ?? 0
            todayTokens += srcTodayTok
            todayCost += t["cost"] as? Double ?? 0
            if let ttft = t["ttft"] as? Int, ttft > 0 {
                let wt = max(1, srcCalls)
                ttftWeighted += Double(ttft * wt)
                ttftWeight += wt
            }

            let srcWCalls = w["calls"] as? Int ?? 0
            weekCalls += srcWCalls
            weekErr += w["err"] as? Int ?? 0
            weekTokens += srcWeekTok
            weekCost += w["cost"] as? Double ?? 0
            if let wt = w["ttft"] as? Int, wt > 0 {
                let wtC = max(1, srcWCalls)
                weekTTFTWeighted += Double(wt * wtC)
                weekTTFTWeight += wtC
            }
            if let ws = w["tps"] as? Int, ws > 0 {
                let wtC = max(1, srcWCalls)
                weekTPSWeighted += Double(ws * wtC)
                weekTPSWeight += wtC
            }
            if let wm = w["mix"] as? [Int64], wm.count == 4 {
                for i in 0..<4 { weekMix[i] += wm[i] }
            }
            accumulateModels(&weekModels, w["models"] as? [[String: Any]] ?? [])

            if let m = d["mix"] as? [Int64], m.count == 4 {
                for i in 0..<4 { mix[i] += m[i] }
            }
            if let ds = src["days"] as? [Int64], ds.count == 7 {
                for i in 0..<7 { days[i] += ds[i] }
            }
            if let hs = src["hours"] as? [Int64], hs.count == 24 {
                hasHours = true
                for i in 0..<24 { hours[i] += hs[i] }
            }
            if let speed = d["tps"] as? Int, speed > 0 {
                let wCalls = max(1, srcCalls)
                tpsWeighted += Double(speed * wCalls)
                tpsWeight += wCalls
            }
            accumulateModels(&models, d["models"] as? [[String: Any]] ?? [])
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
        let weekCacheable = weekMix[0] + weekMix[2] + weekMix[3]
        let weekCachePermille = weekCacheable > 0 ? Int((Double(weekMix[2]) * 1000 / Double(weekCacheable)).rounded()) : 0
        let sortedModels = serializeModels(models)
        let sortedWeekModels = serializeModels(weekModels)
        let sortedTools = toolRows.values.sorted {
            let a = ($0["week"] as? [String: Any])?["tokens"] as? Int64 ?? 0
            let b = ($1["week"] as? [String: Any])?["tokens"] as? Int64 ?? 0
            return a == b ? (($0["app"] as? String ?? "") < ($1["app"] as? String ?? "")) : a > b
        }
        let tps = tpsWeight > 0 ? Int((tpsWeighted / Double(tpsWeight)).rounded()) : 0
        let ttft = ttftWeight > 0 ? Int((ttftWeighted / Double(ttftWeight)).rounded()) : 0
        let weekTTFT = weekTTFTWeight > 0 ? Int((weekTTFTWeighted / Double(weekTTFTWeight)).rounded()) : 0
        let weekTPS = weekTPSWeight > 0 ? Int((weekTPSWeighted / Double(weekTPSWeight)).rounded()) : 0

        var out: [String: Any] = [
            "t": "ai", "daily": all.flatMap { $0["daily"] as? [[String: Any]] ?? [] }, "src": "merged", "hasCost": anyCost, "partialCost": (anyCost && anyCostless),
            "today": [
                "calls": todayCalls, "err": todayErr, "tokens": todayTokens,
                "cost": (todayCost * 100).rounded() / 100, "cache": cachePermille, "ttft": ttft,
            ] as [String: Any],
            "week": [
                "calls": weekCalls, "err": weekErr, "tokens": weekTokens,
                "cost": (weekCost * 100).rounded() / 100, "cache": weekCachePermille,
                "ttft": weekTTFT, "tps": weekTPS, "mix": weekMix, "models": sortedWeekModels,
            ] as [String: Any],
            "days": days,
            "dashboard": ["mix": mix, "models": sortedModels, "tps": tps] as [String: Any],
            "tools": sortedTools,
        ]
        if hasHours { out["hours"] = hours }
        if let local {
            for k in ["apps", "latest", "top"] where local[k] != nil {
                out[k] = local[k]
            }
            if let month = local["month"] as? [String: Any], !remotes.isEmpty {
                out["month"] = mergePeriodDict(month, remotes: remotes.compactMap { $0["week"] as? [String: Any] },
                                               minTokens: weekTokens)
                if local["monthScope"] != nil { out["monthScope"] = local["monthScope"] }
            } else if let m = local["month"] {
                out["month"] = m
                if local["monthScope"] != nil { out["monthScope"] = local["monthScope"] }
            }
        }
        return out
    }

    private nonisolated static func mergePeriodDict(_ base: [String: Any], remotes: [[String: Any]],
                                                    minTokens: Int64 = 0) -> [String: Any] {
        var calls = base["calls"] as? Int ?? 0
        var err = base["err"] as? Int ?? 0
        var tokens = base["tokens"] as? Int64 ?? 0
        var cost = base["cost"] as? Double ?? 0
        var mIn = (base["in"] as? Int64) ?? ((base["mix"] as? [Int64])?.first ?? 0)
        var mOut = (base["out"] as? Int64) ?? ((base["mix"] as? [Int64]).flatMap { $0.count > 1 ? $0[1] : nil } ?? 0)
        var mCR = (base["cr"] as? Int64) ?? ((base["mix"] as? [Int64]).flatMap { $0.count > 2 ? $0[2] : nil } ?? 0)
        var mCW = (base["cw"] as? Int64) ?? ((base["mix"] as? [Int64]).flatMap { $0.count > 3 ? $0[3] : nil } ?? 0)
        var ttftW = Double((base["ttft"] as? Int ?? 0) * max(1, calls))
        var ttftC = (base["ttft"] as? Int ?? 0) > 0 ? max(1, calls) : 0
        var tpsW = Double((base["tps"] as? Int ?? 0) * max(1, calls))
        var tpsC = (base["tps"] as? Int ?? 0) > 0 ? max(1, calls) : 0
        var models: [String: ModelStats] = [:]
        accumulateModels(&models, base["models"] as? [[String: Any]] ?? [])
        for r in remotes {
            let rc = r["calls"] as? Int ?? 0
            calls += rc
            err += r["err"] as? Int ?? 0
            tokens += r["tokens"] as? Int64 ?? 0
            cost += r["cost"] as? Double ?? 0
            if let m = r["mix"] as? [Int64], m.count == 4 {
                mIn += m[0]; mOut += m[1]; mCR += m[2]; mCW += m[3]
            } else {
                mIn += r["in"] as? Int64 ?? 0; mOut += r["out"] as? Int64 ?? 0
                mCR += r["cr"] as? Int64 ?? 0; mCW += r["cw"] as? Int64 ?? 0
            }
            if let wt = r["ttft"] as? Int, wt > 0 {
                let w = max(1, rc); ttftW += Double(wt * w); ttftC += w
            }
            if let ws = r["tps"] as? Int, ws > 0 {
                let w = max(1, rc); tpsW += Double(ws * w); tpsC += w
            }
            accumulateModels(&models, r["models"] as? [[String: Any]] ?? [])
        }
        let cacheable = mIn + mCR + mCW
        let cache = cacheable > 0 ? Int((Double(mCR) * 1000 / Double(cacheable)).rounded()) : (base["cache"] as? Int ?? 0)
        var out: [String: Any] = [
            "calls": calls, "err": err, "tokens": max(tokens, minTokens),
            "in": mIn, "out": mOut, "cr": mCR, "cw": mCW,
            "cost": (cost * 100).rounded() / 100,
            "sessions": base["sessions"] as? Int ?? 0,
            "cache": cache,
            "ttft": ttftC > 0 ? Int((ttftW / Double(ttftC)).rounded()) : 0,
            "tps": tpsC > 0 ? Int((tpsW / Double(tpsC)).rounded()) : 0,
            "mix": [mIn, mOut, mCR, mCW],
        ]
        if !models.isEmpty || base["models"] != nil {
            out["models"] = serializeModels(models)
        }
        return out
    }

    private nonisolated static func mergeToolRow(_ a: [String: Any], _ b: [String: Any]) -> [String: Any] {
        func mergePeriod(_ pa: [String: Any], _ pb: [String: Any], includeModels: Bool) -> [String: Any] {
            var mix: [Int64] = [0, 0, 0, 0]
            for m in [pa["mix"] as? [Int64], pb["mix"] as? [Int64]].compactMap({ $0 }) where m.count == 4 {
                for i in 0..<4 { mix[i] += m[i] }
            }
            let cacheable = mix[0] + mix[2] + mix[3]
            let cache = cacheable > 0 ? Int((Double(mix[2]) * 1000 / Double(cacheable)).rounded()) : -1
            let cA = max(1, pa["calls"] as? Int ?? 0), cB = max(1, pb["calls"] as? Int ?? 0)
            let tpsA = pa["tps"] as? Int ?? 0, tpsB = pb["tps"] as? Int ?? 0
            let tps = (tpsA > 0 && tpsB > 0) ? (tpsA * cA + tpsB * cB) / (cA + cB) : max(tpsA, tpsB)
            let ttftA = pa["ttft"] as? Int ?? 0, ttftB = pb["ttft"] as? Int ?? 0
            let ttft = (ttftA > 0 && ttftB > 0) ? (ttftA * cA + ttftB * cB) / (cA + cB) : max(ttftA, ttftB)
            var out: [String: Any] = [
                "calls": (pa["calls"] as? Int ?? 0) + (pb["calls"] as? Int ?? 0),
                "err": (pa["err"] as? Int ?? 0) + (pb["err"] as? Int ?? 0),
                "tokens": (pa["tokens"] as? Int64 ?? 0) + (pb["tokens"] as? Int64 ?? 0),
                "cost": (((pa["cost"] as? Double ?? 0) + (pb["cost"] as? Double ?? 0)) * 100).rounded() / 100,
                "cache": cache, "ttft": ttft, "tps": tps, "mix": mix,
            ]
            if includeModels {
                var mods: [String: ModelStats] = [:]
                accumulateModels(&mods, (pa["models"] as? [[String: Any]] ?? []) + (pb["models"] as? [[String: Any]] ?? []))
                out["models"] = serializeModels(mods)
            }
            return out
        }

        let ta = a["today"] as? [String: Any] ?? [:], tb = b["today"] as? [String: Any] ?? [:]
        let wa = a["week"] as? [String: Any] ?? [:], wb = b["week"] as? [String: Any] ?? [:]
        var days: [Int64] = Array(repeating: 0, count: 7)
        for ds in [a["days"] as? [Int64], b["days"] as? [Int64]].compactMap({ $0 }) where ds.count == 7 {
            for i in 0..<7 { days[i] += ds[i] }
        }
        var hours: [Int64] = Array(repeating: 0, count: 24)
        var hasHours = false
        for hs in [a["hours"] as? [Int64], b["hours"] as? [Int64]].compactMap({ $0 }) where hs.count == 24 {
            hasHours = true
            for i in 0..<24 { hours[i] += hs[i] }
        }
        var models: [String: ModelStats] = [:]
        accumulateModels(&models, (a["models"] as? [[String: Any]] ?? []) + (b["models"] as? [[String: Any]] ?? []))
        let hasCost = (a["hasCost"] as? Bool ?? false) || (b["hasCost"] as? Bool ?? false)
        var out: [String: Any] = [
            "app": a["app"] as? String ?? "", "hasCost": hasCost,
            "today": mergePeriod(ta, tb, includeModels: false),
            "week": mergePeriod(wa, wb, includeModels: true),
            "days": days,
            "models": serializeModels(models),
        ]
        if a["month"] != nil || b["month"] != nil {
            out["month"] = mergePeriod(a["month"] as? [String: Any] ?? wa, b["month"] as? [String: Any] ?? wb, includeModels: true)
        }
        if hasHours { out["hours"] = hours }
        if let w = a["window"] as? [String: Any] ?? b["window"] as? [String: Any] { out["window"] = w }
        if let m = a["model"] as? String ?? b["model"] as? String { out["model"] = m }
        return out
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

    private static func openCodeDbPath(home: String) -> String? {
        let fm = FileManager.default
        var candidates: [String] = []
        if home == NSHomeDirectory(),
           let xdg = ProcessInfo.processInfo.environment["XDG_DATA_HOME"], !xdg.isEmpty {
            candidates.append(xdg + "/opencode/opencode.db")
        }
        candidates.append(home + "/.local/share/opencode/opencode.db")
        candidates.append(home + "/.opencode/opencode.db")
        return candidates.first { fm.isReadableFile(atPath: $0) }
    }

    private static func dshHomes(home: String) -> [String] {
        let fm = FileManager.default
        var candidates: [String] = []
        if home == NSHomeDirectory(),
           let env = ProcessInfo.processInfo.environment["DSH_HOME"], !env.isEmpty {
            candidates.append(env)
        }
        candidates.append(home + "/.dsh")
        var seen: Set<String> = []
        var result: [String] = []
        for path in candidates {
            var isDir: ObjCBool = false
            guard fm.fileExists(atPath: path, isDirectory: &isDir), isDir.boolValue else { continue }
            let resolved = URL(fileURLWithPath: path).resolvingSymlinksInPath().path
            if seen.insert(resolved).inserted { result.append(path) }
        }
        return result
    }

    private static func findZstdExecutable() -> String? {
        let fm = FileManager.default
        for path in ["/opt/homebrew/bin/zstd", "/usr/local/bin/zstd", "/usr/bin/zstd", "/opt/local/bin/zstd"] {
            if fm.isExecutableFile(atPath: path) { return path }
        }
        if let envPath = ProcessInfo.processInfo.environment["PATH"] {
            for dir in envPath.split(separator: ":") {
                let candidate = String(dir) + "/zstd"
                if fm.isExecutableFile(atPath: candidate) { return candidate }
            }
        }
        return nil
    }

    /// 64KB 分块流式按行读取，避免大日志文件整块载入内存。
    private static func forEachLine(from handle: FileHandle, _ body: (Data) -> Void) -> Bool {
        var pending = Data()
        while true {
            let chunk: Data
            do {
                guard let data = try handle.read(upToCount: 65536), !data.isEmpty else { break }
                chunk = data
            } catch { return false }
            autoreleasepool {
                var pos = chunk.startIndex
                while let nl = chunk[pos...].firstIndex(of: 0x0A) {
                    var line: Data
                    if pending.isEmpty {
                        line = Data(chunk[pos..<nl])
                    } else {
                        pending.append(chunk[pos..<nl])
                        line = pending
                        pending = Data()
                    }
                    if line.last == 0x0D { line.removeLast() }
                    if !line.isEmpty { body(line) }
                    pos = chunk.index(after: nl)
                }
                if pos < chunk.endIndex {
                    pending.append(chunk[pos..<chunk.endIndex])
                }
            }
        }
        if !pending.isEmpty {
            autoreleasepool {
                if pending.last == 0x0D { pending.removeLast() }
                if !pending.isEmpty { body(pending) }
            }
        }
        return true
    }

    @discardableResult
    private static func forEachLine(at url: URL, _ body: (Data) -> Void) -> Bool {
        guard let handle = try? FileHandle(forReadingFrom: url) else { return false }
        defer { try? handle.close() }
        return forEachLine(from: handle, body)
    }

    /// 流式解压 `.jsonl.zst/.zstd`，逐行回调；超时或解压异常返回 false，调用方丢弃半成品。
    private static func streamZstdLines(at url: URL, zstdPath: String, _ onLine: (Data) -> Void) -> Bool {
        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: zstdPath)
        proc.arguments = ["-dc", "--", url.path]
        let outPipe = Pipe()
        let errPipe = Pipe()
        proc.standardOutput = outPipe
        proc.standardError = errPipe
        do {
            try proc.run()
        } catch {
            return false
        }
        try? outPipe.fileHandleForWriting.close()
        try? errPipe.fileHandleForWriting.close()

        let timeoutLock = NSLock()
        var timedOut = false
        let timer = DispatchSource.makeTimerSource(queue: .global(qos: .utility))
        timer.schedule(deadline: .now() + 10)
        timer.setEventHandler {
            timeoutLock.lock()
            timedOut = true
            timeoutLock.unlock()
            if proc.isRunning {
                proc.terminate()
                let pid = proc.processIdentifier
                DispatchQueue.global(qos: .utility).asyncAfter(deadline: .now() + 0.3) {
                    if proc.isRunning, pid > 0 { kill(pid, SIGKILL) }
                }
            }
        }
        timer.resume()

        let errGroup = DispatchGroup()
        errGroup.enter()
        DispatchQueue.global(qos: .utility).async {
            _ = try? errPipe.fileHandleForReading.readToEnd()
            try? errPipe.fileHandleForReading.close()
            errGroup.leave()
        }

        let complete = forEachLine(from: outPipe.fileHandleForReading, onLine)
        try? outPipe.fileHandleForReading.close()

        proc.waitUntilExit()
        timer.cancel()
        _ = errGroup.wait(timeout: .now() + 1)

        timeoutLock.lock()
        let didTimeout = timedOut
        timeoutLock.unlock()
        return complete && !didTimeout && proc.terminationStatus == 0
    }

    private static func int64Any(_ dict: [String: Any], _ keys: [String]) -> Int64 {
        for k in keys {
            if let n = dict[k] as? NSNumber { return n.int64Value }
        }
        return 0
    }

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
        if openCodeDbPath(home: home) != nil { return true }
        return dshHomes(home: home).contains { root in
            fm.fileExists(atPath: root + "/sessions") || fm.fileExists(atPath: root + "/storages/session_projcache/sessions")
        }
    }

    // Codex 的 token_count 是累计值。只在完整行边界保存偏移，轮转、截断或边界内容变化时重读。
    private struct CodexCursor {
        var offset: UInt64
        var edge: Int
        var model: String
        var previous: (Int64, Int64, Int64)
    }
    private static var codexCursors: [String: CodexCursor] = [:]

    static func collectLocalAgentBuckets(home: String, excluding: Set<String>,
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

        var visited = Set<String>()
        // 读取出错时沿用上次完整结果，不更新签名，下次仍会重试。
        func previousBuckets(_ path: String) -> [RemoteAgentBucket]? {
            guard useCache else { return nil }
            cacheLock.lock()
            defer { cacheLock.unlock() }
            return localFileCache[path]?.buckets
        }

        func cachedOrParse(url: URL, wal: Bool = false, _ parse: () -> [RemoteAgentBucket]?) -> [RemoteAgentBucket] {
            guard let s = sig(of: url, wal: wal) else { return [] }
            if useCache {
                cacheLock.lock()
                visited.insert(url.path)
                if let hit = localFileCache[url.path], hit.sig == s {
                    cacheLock.unlock()
                    return hit.buckets
                }
                cacheLock.unlock()
            }
            guard let parsed = parse() else { return previousBuckets(url.path) ?? [] }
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
                        var steps: [String: (hour: String, model: String, inT: Int64, outT: Int64, crT: Int64, cwT: Int64)] = [:]
                        var idxNo = 0
                        guard forEachLine(at: file, { line in
                            defer { idxNo += 1 }
                            guard let o = (try? JSONSerialization.jsonObject(with: line)) as? [String: Any],
                                  (o["type"] as? String) == "PLANNER_RESPONSE",
                                  let dt = parseISO(o["created_at"]), dt >= cutoff else { return }
                            let key = (o["step_index"] as? Int).map(String.init) ?? "#\(idxNo)"
                            let model = (o["model"] as? String ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
                            steps[key] = (
                                hourFmt.string(from: dt), model,
                                (o["input_tokens"] as? NSNumber)?.int64Value ?? 0,
                                (o["output_tokens"] as? NSNumber)?.int64Value ?? 0,
                                (o["cache_read_tokens"] as? NSNumber)?.int64Value ?? 0,
                                ((o["cache_write_tokens"] ?? o["cache_creation_tokens"]) as? NSNumber)?.int64Value ?? 0
                            )
                        }) else { return nil }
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
                            var msgs: [String: (dt: Date, model: String, inT: Int64, outT: Int64, crT: Int64, cwT: Int64)] = [:]
                            var lineNo = 0
                            guard forEachLine(at: file, { line in
                                defer { lineNo += 1 }
                                guard let o = (try? JSONSerialization.jsonObject(with: line)) as? [String: Any],
                                      (o["isSidechain"] as? Bool) != true,
                                      (o["type"] as? String) == "assistant",
                                      let msg = o["message"] as? [String: Any],
                                      let dt = parseISO(o["timestamp"]) else { return }
                                let model = (msg["model"] as? String ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
                                guard model != "<synthetic>" else { return }
                                let u = msg["usage"] as? [String: Any] ?? [:]
                                let mid = msg["id"] as? String ?? "__\(lineNo)"
                                msgs[mid] = (
                                    dt, model,
                                    (u["input_tokens"] as? NSNumber)?.int64Value ?? 0,
                                    (u["output_tokens"] as? NSNumber)?.int64Value ?? 0,
                                    (u["cache_read_input_tokens"] as? NSNumber)?.int64Value ?? 0,
                                    (u["cache_creation_input_tokens"] as? NSNumber)?.int64Value ?? 0
                                )
                            }) else { return nil }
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
                        guard let handle = try? FileHandle(forReadingFrom: file) else { return nil }
                        defer { try? handle.close() }
                        var model = ""
                        var prev: (Int64, Int64, Int64) = (0, 0, 0)
                        var map: [BKey: RemoteAgentBucket] = [:]
                        func edge(_ offset: UInt64) -> Int? {
                            let count = min(256, offset)
                            do {
                                try handle.seek(toOffset: offset - count)
                                let bytes = try handle.read(upToCount: Int(count))
                                return bytes?.hashValue
                            } catch { return nil }
                        }
                        var start: UInt64 = 0
                        if useCache {
                            cacheLock.lock()
                            let cursor = codexCursors.removeValue(forKey: file.path)
                            let old = localFileCache[file.path]
                            cacheLock.unlock()
                            if let cursor, let old, let size = try? handle.seekToEnd(),
                               size > cursor.offset, edge(cursor.offset) == cursor.edge {
                                start = cursor.offset
                                model = cursor.model
                                prev = cursor.previous
                                for b in old.buckets { map[BKey(tool: b.tool, hour: b.hourUTC, model: b.model)] = b }
                            }
                        }
                        guard (try? handle.seek(toOffset: start)) != nil,
                              let data = try? handle.readToEnd() else { return nil }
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
                        let end = start + UInt64(data.count)
                        if useCache, data.last == 10, let hash = edge(end) {
                            cacheLock.lock()
                            codexCursors[file.path] = CodexCursor(offset: end, edge: hash, model: model, previous: prev)
                            cacheLock.unlock()
                        }
                        return Array(map.values)
                    }
                }
            }
        }

        if !excluding.contains("opencode"), let dbPath = openCodeDbPath(home: home) {
            let dbURL = URL(fileURLWithPath: dbPath)
            out += cachedOrParse(url: dbURL, wal: true) {
                var odb: OpaquePointer?
                guard sqlite3_open_v2(dbURL.path, &odb, SQLITE_OPEN_READONLY, nil) == SQLITE_OK, let odb else {
                    sqlite3_close(odb)
                    return []
                }
                defer { sqlite3_close(odb) }
                sqlite3_busy_timeout(odb, 500)
                let tables = Set(rows(odb, "SELECT name FROM sqlite_master WHERE type='table'").compactMap { $0.first })
                let smCols = tables.contains("session_message") ? Set(rows(odb, "PRAGMA table_info(session_message)").compactMap { $0.count > 1 ? $0[1] : nil }) : []
                let mCols = tables.contains("message") ? Set(rows(odb, "PRAGMA table_info(message)").compactMap { $0.count > 1 ? $0[1] : nil }) : []
                let smOK = Set(["session_id", "time_created", "data"]).isSubset(of: smCols)
                let mOK = Set(["session_id", "time_created", "data"]).isSubset(of: mCols)
                guard smOK || mOK else { return [] }
                let smMx = smOK ? (Double(rows(odb, "SELECT MAX(time_created) FROM session_message").first?.first ?? "0") ?? 0) : 0
                let mMx = mOK ? (Double(rows(odb, "SELECT MAX(time_created) FROM message").first?.first ?? "0") ?? 0) : 0
                let useSM = smOK && (!mOK || smMx >= mMx)
                let msgTable = useSM ? "session_message" : "message"
                let cols = useSM ? smCols : mCols
                let mx = useSM ? smMx : mMx
                let cutArg = Int64(mx > 1e12 ? cutoff.timeIntervalSince1970 * 1000 : cutoff.timeIntervalSince1970)
                let sel = cols.contains("type") ? "type, time_created, data" : "'', time_created, data"
                var map: [BKey: RemoteAgentBucket] = [:]
                for r in rows(odb, "SELECT \(sel) FROM \(msgTable) WHERE time_created >= \(cutArg)") where r.count >= 3 {
                    guard let tc = Double(r[1]), let dt = parseISO(tc), dt >= cutoff,
                          let rawData = r[2].data(using: .utf8),
                          let d = (try? JSONSerialization.jsonObject(with: rawData)) as? [String: Any] else { continue }
                    let role = r[0].isEmpty ? (d["role"] as? String ?? "") : r[0]
                    guard role == "assistant" else { continue }
                    let mObj = d["model"] as? [String: Any]
                    let model = ((d["modelID"] as? String)
                                 ?? (mObj?["modelID"] as? String)
                                 ?? (mObj?["id"] as? String)
                                 ?? (d["model"] as? String)
                                 ?? "")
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

        if !excluding.contains("dsh") {
            let roots = dshHomes(home: home)
            if !roots.isEmpty {
                let zstdExe = findZstdExecutable()
                for dshRoot in roots {
                    var parsedSessions: Set<String> = []
                    let sessionsRoot = URL(fileURLWithPath: dshRoot + "/sessions")
                    if let workspaces = try? fm.contentsOfDirectory(at: sessionsRoot, includingPropertiesForKeys: nil) {
                        for ws in workspaces {
                            guard let sessDirs = try? fm.contentsOfDirectory(at: ws, includingPropertiesForKeys: nil) else { continue }
                            for sessDir in sessDirs {
                                let sid = sessDir.lastPathComponent
                                guard let files = try? fm.contentsOfDirectory(at: sessDir, includingPropertiesForKeys: [.contentModificationDateKey]) else { continue }
                                let candidates = files.filter { f in
                                    let name = f.lastPathComponent
                                    return name.hasPrefix("session")
                                        && (name.hasSuffix(".jsonl") || name.hasSuffix(".jsonl.zstd") || name.hasSuffix(".jsonl.zst"))
                                }.sorted { a, b in
                                    let ma = (try? a.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate) ?? .distantPast
                                    let mb = (try? b.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate) ?? .distantPast
                                    return ma == mb ? a.lastPathComponent > b.lastPathComponent : ma > mb
                                }
                                var sawOldFile = false
                                for file in candidates {
                                    let name = file.lastPathComponent
                                    let compressed = name.hasSuffix(".jsonl.zstd") || name.hasSuffix(".jsonl.zst")
                                    if compressed && zstdExe == nil { continue }
                                    guard let s = sig(of: file) else {
                                        if fm.fileExists(atPath: file.path) { sawOldFile = true }
                                        continue
                                    }
                                    if useCache {
                                        cacheLock.lock()
                                        visited.insert(file.path)
                                        if let hit = localFileCache[file.path], hit.sig == s {
                                            cacheLock.unlock()
                                            out += hit.buckets
                                            parsedSessions.insert(sid)
                                            break
                                        }
                                        cacheLock.unlock()
                                    }
                                    var curModel = ""
                                    var map: [BKey: RemoteAgentBucket] = [:]
                                    let parseLine: (Data) -> Void = { line in
                                        guard let o = (try? JSONSerialization.jsonObject(with: line)) as? [String: Any],
                                              let t = o["type"] as? String else { return }
                                        let d = o["data"] as? [String: Any]
                                        if t == "request/header" {
                                            if let cfg = (d?["header"] as? [String: Any])?["config"] as? [String: Any],
                                               let m = cfg["model"] as? String, !m.isEmpty {
                                                curModel = m.trimmingCharacters(in: .whitespacesAndNewlines)
                                            }
                                        } else if t == "request/context" {
                                            if let m = d?["model"] as? String, !m.isEmpty {
                                                curModel = m.trimmingCharacters(in: .whitespacesAndNewlines)
                                            }
                                        } else if t == "assistant/message",
                                                  let d,
                                                  let u = d["usage"] as? [String: Any],
                                                  let dt = parseISO(o["time"] ?? o["timestamp"]),
                                                  dt >= cutoff {
                                            let inT = int64Any(u, ["inputTokens", "uncachedInputTokens", "input_tokens"])
                                            let outT = int64Any(u, ["outputTokens", "output_tokens"])
                                            let crT = int64Any(u, ["cacheReadTokens", "cache_read_tokens", "cache_read_input_tokens"])
                                            let cwT = int64Any(u, ["cacheWriteTokens", "cache_write_tokens", "cache_creation_tokens", "cache_creation_input_tokens"])
                                            guard (inT + outT + crT + cwT) > 0 else { return }
                                            let src = (d["message"] as? [String: Any])?["source"] as? [String: Any]
                                            let model = ((src?["model"] as? String) ?? (d["model"] as? String) ?? curModel)
                                                .trimmingCharacters(in: .whitespacesAndNewlines)
                                            let hr = hourFmt.string(from: dt)
                                            let k = BKey(tool: "dsh", hour: hr, model: model)
                                            var b = map[k] ?? RemoteAgentBucket(tool: "dsh", hourUTC: hr, model: model, calls: 0, inputTokens: 0, outputTokens: 0, cacheReadTokens: 0, cacheWriteTokens: 0)
                                            b.calls += 1; b.inputTokens += inT; b.outputTokens += outT; b.cacheReadTokens += crT; b.cacheWriteTokens += cwT
                                            map[k] = b
                                        }
                                    }
                                    let ok: Bool
                                    if compressed {
                                        ok = zstdExe.map { streamZstdLines(at: file, zstdPath: $0, parseLine) } ?? false
                                    } else {
                                        ok = forEachLine(at: file, parseLine)
                                    }
                                    guard ok else {
                                        guard let old = previousBuckets(file.path) else { continue }
                                        out += old
                                        parsedSessions.insert(sid)
                                        break
                                    }
                                    let parsed = Array(map.values)
                                    if useCache {
                                        cacheLock.lock()
                                        localFileCache[file.path] = (s, parsed)
                                        cacheLock.unlock()
                                    }
                                    out += parsed
                                    parsedSessions.insert(sid)
                                    break
                                }
                                if !parsedSessions.contains(sid) && sawOldFile {
                                    parsedSessions.insert(sid)
                                }
                            }
                        }
                    }

                    // 当机器未安装 zstd 或没有 jsonl 日志时，回退读明文 session_projcache 汇总缓存。
                    let projDir = URL(fileURLWithPath: dshRoot + "/storages/session_projcache/sessions")
                    if let projFiles = try? fm.contentsOfDirectory(at: projDir, includingPropertiesForKeys: nil) {
                        for file in projFiles where file.pathExtension == "json" {
                            let sid = file.deletingPathExtension().lastPathComponent
                            if parsedSessions.contains(sid) { continue }
                            out += cachedOrParse(url: file) {
                                guard let data = try? Data(contentsOf: file),
                                      let o = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
                                      let record = o["record"] as? [String: Any],
                                      let rows = record["rows"] as? [String: Any],
                                      let tuVal = (rows["tokenUsage"] as? [String: Any])?["val"] as? [String: Any],
                                      let totals = tuVal["totals"] as? [String: Any] else { return [] }
                                let inT = int64Any(totals, ["uncachedInputTokens", "inputTokens", "input_tokens"])
                                let outT = int64Any(totals, ["outputTokens", "output_tokens"])
                                let crT = int64Any(totals, ["cacheReadTokens", "cache_read_tokens", "cache_read_input_tokens"])
                                let cwT = int64Any(totals, ["cacheWriteTokens", "cache_write_tokens", "cache_creation_tokens", "cache_creation_input_tokens"])
                                guard (inT + outT + crT + cwT) > 0 else { return [] }
                                let metaVal = (rows["sessionListMetadata"] as? [String: Any])?["val"] as? [String: Any]
                                let ident = record["identity"] as? [String: Any]
                                let mtime = (try? fm.attributesOfItem(atPath: file.path)[.modificationDate] as? Date)
                                guard let dt = parseISO(metaVal?["lastPromptAt"]) ?? parseISO(ident?["createdAt"]) ?? mtime,
                                      dt >= cutoff else { return [] }
                                let statsVal = (rows["sessionStats"] as? [String: Any])?["val"] as? [String: Any]
                                let steps = (statsVal?["steps"] as? NSNumber)?.intValue ?? 0
                                let turns = (statsVal?["turns"] as? NSNumber)?.intValue ?? 0
                                let calls = max(1, steps > 0 ? steps : turns)
                                let modVal = (rows["modelSelection"] as? [String: Any])?["val"] as? [String: Any]
                                let lastUsed = modVal?["lastUsed"] as? [String: Any]
                                let model = (lastUsed?["model"] as? String ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
                                let hr = hourFmt.string(from: dt)
                                return [RemoteAgentBucket(tool: "dsh", hourUTC: hr, model: model, calls: calls,
                                                          inputTokens: inT, outputTokens: outT, cacheReadTokens: crT, cacheWriteTokens: cwT)]
                            }
                        }
                    }
                }
            }
        }

        if useCache {
            cacheLock.lock()
            codexCursors = codexCursors.filter { visited.contains($0.key) }
            localFileCache = localFileCache.filter { visited.contains($0.key) }
            cacheLock.unlock()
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
