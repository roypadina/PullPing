import Foundation

/// `pullping analytics`: what I do with pop-ups, per reason and per event kind, and how automations run, from the activity log
/// (so it keeps what Keep activity for keeps). Pure.
public struct UsageReport: Codable, Sendable, Equatable {
    public struct Row: Codable, Sendable, Equatable {
        /// A reason (`NeedReason`), "update" (no reason: shown for its Run offer), or an event kind.
        public var name: String
        public var shown = 0, acted = 0, ignored = 0, resolved = 0
        /// The most used actions, most first (ties by name), at most 3.
        public var topActions: [String] = []
        /// Median seconds from shown to a button; nil when none was used.
        public var medianSecondsToAct: Double?
    }

    /// Attempts (a launch, a background start, one not started); ok = started (background: its draft ready); not started = asked
    /// instead or refused by a cap or gate.
    public struct RuleRow: Codable, Sendable, Equatable {
        public var name: String
        public var runs = 0, ok = 0, failed = 0, notStarted = 0
    }

    public var since: Date?
    public var byReason: [Row] = []
    public var byKind: [Row] = []
    /// Automations, Handle with Agent and background runs, by name.
    public var automations: [RuleRow] = []
    public var windowOpened = 0

    public static func make(_ entries: [ActivityEntry], since: Date?) -> UsageReport {
        let entries = entries.filter { e in since.map { e.at >= $0 } ?? true }
        let popups = entries.filter { $0.kind == .action && $0.usage != nil && $0.usage != .windowOpened }
        func rows(_ key: (ActivityEntry) -> String) -> [Row] {
            Dictionary(grouping: popups, by: key).map { name, group in
                var row = Row(name: name, shown: group.count)
                let usages = group.compactMap(\.usage)
                row.acted = usages.filter(\.acted).count
                row.ignored = usages.filter(\.ignored).count
                row.resolved = usages.filter { $0 == .resolved }.count
                let counts = Dictionary(grouping: usages.filter(\.acted), by: \.rawValue).mapValues(\.count)
                row.topActions = counts.sorted { ($1.value, $0.key) < ($0.value, $1.key) }.prefix(3).map(\.key)
                let times = group.filter { $0.usage?.acted == true }.compactMap(\.seconds).sorted()
                if !times.isEmpty { row.medianSecondsToAct = times.count % 2 == 1 ? times[times.count / 2] : (times[times.count / 2 - 1] + times[times.count / 2]) / 2 }
                return row
            }.sorted { ($1.shown, $0.name) < ($0.shown, $1.name) }
        }
        var report = UsageReport(since: since)
        report.byReason = rows { $0.need?.rawValue ?? "update" }
        report.byKind = rows { $0.event?.rawValue ?? "none" }
        report.windowOpened = entries.filter { $0.usage == .windowOpened }.count
        // Launches (no stage) by their outcome; a background run by its steps (started, then ready or failed; refused).
        let runs = entries.filter { [.run, .handler].contains($0.kind) && $0.prID != nil && $0.stage.map { [.started, .ready, .failed, .refused].contains($0) } != false }
        report.automations = Dictionary(grouping: runs, by: { $0.automation ?? "" }).map { name, group in
            var row = RuleRow(name: name)
            for e in group {
                switch e.stage {
                case nil:
                    row.runs += 1
                    if e.ok == true { row.ok += 1 } else if e.ok == false { row.failed += 1 } else { row.notStarted += 1 }
                case .started?: row.runs += 1
                case .ready?: row.ok += 1
                case .failed?: row.failed += 1
                default: row.runs += 1; row.notStarted += 1  // refused
                }
            }
            return row
        }.sorted { ($1.runs, $0.name) < ($0.runs, $1.name) }
        return report
    }

    /// The CLI's text.
    public var text: String {
        func table(_ title: String, _ rows: [Row]) -> [String] {
            [title] + (rows.isEmpty ? ["  none"] : rows.map { r in
                "  \(r.name.padding(toLength: 22, withPad: " ", startingAt: 0)) shown \(r.shown)  acted \(r.acted)  ignored \(r.ignored)  resolved \(r.resolved)"
                    + (r.medianSecondsToAct.map { "  median \(Int($0.rounded())) s" } ?? "") + (r.topActions.isEmpty ? "" : "  top: \(r.topActions.joined(separator: ", "))")
            })
        }
        let rules = ["Automations"] + (automations.isEmpty ? ["  none"] : automations.map { r in
            "  \(r.name.padding(toLength: 22, withPad: " ", startingAt: 0)) runs \(r.runs)  ok \(r.ok)  failed \(r.failed)" + (r.notStarted > 0 ? "  not started \(r.notStarted)" : "")
        })
        return (table("Pop-ups by reason", byReason) + table("Pop-ups by event", byKind) + rules + ["Main window opened \(windowOpened) times"])
            .joined(separator: "\n")
    }
}
