import Foundation
import PullPingCore

struct PopupReminders {
    private var entries: [String: (until: Date, popup: SnoozedPopup)] = [:]

    mutating func snooze(_ id: String, _ option: Snooze?, events: [PREvent], now: Date) {
        entries[id] = option.map { ($0.until(from: now), SnoozedPopup(at: now, events: events)) }
    }

    func isSnoozed(_ id: String, now: Date) -> Bool { entries[id].map { $0.until > now } ?? false }

    mutating func takeDue(now: Date, prs: [String: TrackedPR]) -> [SnoozedPopup] {
        let due = entries.filter { $0.value.until <= now }
        for id in due.keys { entries.removeValue(forKey: id) }
        return due.sorted { $0.value.until < $1.value.until }.compactMap { id, entry in
            guard let pr = prs[id] else { return nil }
            let events = Notify.stillAsking(entry.popup.events, pr: pr).filter { event in
                switch event.kind {
                case .ciFailed: pr.state == .open && pr.ci == .failure
                case .conflicts: pr.state == .open && pr.mergeState == "DIRTY"
                case .reviewChangesRequested: pr.state == .open && Attention.decision(pr) == "CHANGES_REQUESTED"
                default: true
                }
            }
            return events.isEmpty ? nil : SnoozedPopup(at: entry.popup.at, events: events)
        }
    }
}
