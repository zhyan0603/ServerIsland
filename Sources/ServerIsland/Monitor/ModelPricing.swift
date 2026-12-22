import Foundation

extension AIUsage {
    private nonisolated static let pricingQualifiers = [
        "-preview", "-latest", "-beta", "-alpha", "-exp", "-experimental",
        "-xhigh", "-high", "-medium", "-low", "-minimal",
        "-tiered", "-thinking", "-reasoning", "-default",
    ]

    private nonisolated static func normalizePricingKey(_ raw: String) -> String {
        var s = raw.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        if let slash = s.lastIndex(of: "/"), slash < s.index(before: s.endIndex) {
            let tail = String(s[s.index(after: slash)...]).trimmingCharacters(in: .whitespacesAndNewlines)
            if !tail.isEmpty { s = tail }
        }
        s = s.replacingOccurrences(of: #"\[[^\]]+\]$"#, with: "", options: .regularExpression)
        if let colon = s.firstIndex(of: ":") {
            let head = String(s[..<colon]).trimmingCharacters(in: .whitespacesAndNewlines)
            if !head.isEmpty { s = head }
        }
        s = s.replacingOccurrences(of: #"[\s_().]+"#, with: "-", options: .regularExpression)
        s = s.replacingOccurrences(of: #"-+"#, with: "-", options: .regularExpression)
        return s.trimmingCharacters(in: CharacterSet(charactersIn: "-"))
    }

    private nonisolated static func compactLetterDigit(_ s: String) -> String {
        s.replacingOccurrences(of: #"([a-z])-([0-9])"#, with: "$1$2", options: .regularExpression)
    }

    private nonisolated static func stripDateSuffix(_ s: String) -> (base: String, date: String?) {
        for pattern in [#"[-@](\d{8})$"#, #"[-@](20\d{2}(?:0[1-9]|1[0-2]))$"#, #"[-@]((?:2[0-9]|3[0-9])(?:0[1-9]|1[0-2]))$"#] {
            if let r = s.range(of: pattern, options: .regularExpression), r.lowerBound > s.startIndex {
                let stamp = String(s[s.index(after: r.lowerBound)..<r.upperBound])
                return (String(s[..<r.lowerBound]), stamp)
            }
        }
        return (s, nil)
    }

    private nonisolated static func stripPricingQualifiers(_ s: String) -> (base: String, stripped: Int) {
        var cur = s
        var count = 0
        while true {
            var changed = false
            for suffix in pricingQualifiers where cur.hasSuffix(suffix) && cur.count > suffix.count {
                cur = String(cur.dropLast(suffix.count))
                count += 1
                changed = true
                break
            }
            if !changed {
                let d = stripDateSuffix(cur)
                if d.date != nil && !d.base.isEmpty {
                    cur = d.base
                    count += 1
                    changed = true
                }
            }
            if !changed { break }
        }
        return (cur, count)
    }

    private nonisolated static func pricesClose(_ a: ModelPrice, _ b: ModelPrice) -> Bool {
        func close(_ x: Double, _ y: Double) -> Bool { abs(x - y) <= max(1e-9, max(abs(x), abs(y)) * 0.02) }
        return close(a.inputPerToken, b.inputPerToken) && close(a.outputPerToken, b.outputPerToken)
    }

    nonisolated static func matchModelPrice(_ rawModel: String, prices: [String: ModelPrice]) -> ModelPrice? {
        guard !prices.isEmpty else { return nil }
        let raw = rawModel.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard !raw.isEmpty, raw != "unknown" else { return nil }
        if let hit = prices[raw] { return hit }
        if let slash = raw.lastIndex(of: "/"), slash < raw.index(before: raw.endIndex) {
            let tail = String(raw[raw.index(after: slash)...])
            if let hit = prices[tail] { return hit }
        }

        let qNorm = normalizePricingKey(raw)
        guard !qNorm.isEmpty else { return nil }

        // Tier 1: 规范化后精确匹配（provider 去前缀、去 [tag] / :tag、点与空格统一为 -）。
        var normMap: [String: ModelPrice] = [:]
        for (k, v) in prices {
            let nk = normalizePricingKey(k)
            if !nk.isEmpty, normMap[nk] == nil || k == nk { normMap[nk] = v }
        }
        if let hit = normMap[qNorm] { return hit }

        // Tier 2: 去日期后缀匹配（YYYYMMDD / YYYYMM / YYMM）；同一模型多日期时取最新日期，避免无谓判冲突。
        let qNoDate = stripDateSuffix(qNorm).base
        if let hit = normMap[qNoDate] { return hit }
        var dateMap: [String: (date: String, price: ModelPrice)] = [:]
        for (k, v) in prices {
            let nk = normalizePricingKey(k)
            let d = stripDateSuffix(nk)
            guard let stamp = d.date, !d.base.isEmpty else { continue }
            let padded = stamp.count == 4 ? "20" + stamp + "00" : (stamp.count == 6 ? stamp + "00" : stamp)
            if let prev = dateMap[d.base] {
                if padded > prev.date { dateMap[d.base] = (padded, v) }
            } else {
                dateMap[d.base] = (padded, v)
            }
        }
        if let hit = dateMap[qNoDate]?.price { return hit }

        // Tier 3: 去推理档位与发布阶段修饰后缀（如 -xhigh / -tiered-high / -preview / -latest / (Medium)）。
        // 绝不剥离 mini / nano / flash / pro / turbo / lite 等影响定价的规格后缀。
        let qBase = stripPricingQualifiers(qNoDate).base
        guard !qBase.isEmpty else { return nil }
        if let hit = normMap[qBase] { return hit }
        if let hit = dateMap[qBase]?.price { return hit }

        var qualMap: [String: (stripped: Int, date: String, price: ModelPrice, conflict: Bool)] = [:]
        var compactMap: [String: (stripped: Int, date: String, price: ModelPrice, conflict: Bool)] = [:]
        func insertQual(_ map: inout [String: (stripped: Int, date: String, price: ModelPrice, conflict: Bool)],
                        key: String, stripped: Int, date: String, price: ModelPrice) {
            if let prev = map[key] {
                if stripped < prev.stripped || (stripped == prev.stripped && date > prev.date) {
                    map[key] = (stripped, date, price, false)
                } else if stripped == prev.stripped && date == prev.date && !pricesClose(prev.price, price) {
                    map[key] = (prev.stripped, prev.date, prev.price, true)
                }
            } else {
                map[key] = (stripped, date, price, false)
            }
        }
        for (k, v) in prices {
            let nk = normalizePricingKey(k)
            let d = stripDateSuffix(nk)
            let paddedDate = d.date.map { $0.count == 4 ? "20" + $0 + "00" : ($0.count == 6 ? $0 + "00" : $0) } ?? ""
            let q = stripPricingQualifiers(d.base)
            guard !q.base.isEmpty else { continue }
            let totalStripped = q.stripped + (d.date == nil ? 0 : 1)
            insertQual(&qualMap, key: q.base, stripped: totalStripped, date: paddedDate, price: v)
            insertQual(&compactMap, key: compactLetterDigit(q.base), stripped: totalStripped, date: paddedDate, price: v)
        }
        if let entry = qualMap[qBase], !entry.conflict { return entry.price }
        let qCompact = compactLetterDigit(qBase)
        if let entry = compactMap[qCompact], !entry.conflict { return entry.price }
        return nil
    }
}
