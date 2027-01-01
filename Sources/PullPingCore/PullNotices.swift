import Foundation

/// PullPing's notification history vocabulary and the references used to find its live items.
public enum PullNotices {
    public static func url(_ env: [String: String] = ProcessInfo.processInfo.environment) -> URL {
        ActivityLog.defaultURL(env).deletingLastPathComponent().appendingPathComponent("notices.jsonl")
    }

    public static func eventKey(prID: String, eventID: String) -> String {
        NoticeHistory.id(from: "\(prID)|\(eventID)").uuidString
    }

    /// The app supplies NeedReason.panelTitle, which lives alongside its popup theme.
    public static func entry(id: UUID, pr: TrackedPR, events: [PREvent], panelTitle: (NeedReason) -> String) -> NoticeEntry {
        let kind = pr.isIssue ? "issue" : pr.isDiscussion ? "discussion" : "pull"
        let lead = Notify.lead(events, pr: pr)
        let state = lead.map { (lead: (event: PREvent, reason: NeedReason?)) -> String in
            if let reason = lead.reason, reason != .update { return panelTitle(reason) }
            return PopupText.kindTitle(lead.event, pr: pr)
        } ?? "Update"
        func key(_ event: PREvent) -> String { eventKey(prID: pr.id, eventID: event.id) }
        var refs = [
            "item": pr.id,
            "account": pr.accountID.uuidString,
            "ref": "\(pr.repo)#\(pr.number)",
            "events": events.map(key).joined(separator: ",")
        ]
        refs["last"] = pr.events.last.map(key)
        if events.contains(where: { $0.kind == .reviewReminder }) { refs["reminder"] = "1" }  // not among the item's stored events
        return NoticeEntry(id: id, kind: kind, title: PromptTemplate.clean(pr.title, max: 200),
                           place: "\(pr.repo) #\(pr.number) · \(state)", refs: refs)
    }

    public static func note(id: UUID, kind: String, title: String, place: String = "", refs: [String: String] = [:]) -> NoticeEntry {
        NoticeEntry(id: id, kind: kind, title: title, place: place, refs: refs)
    }

    /// A group was held back only when none of it could show and at least one event would normally show.
    /// An ask-mode offer overrides the usual event and style checks, just as it does on the popup.
    public static func heldBack(_ events: [PREvent], pr: TrackedPR, settings: AppSettings, offered: Set<String>, now: Date) -> String? {
        var code: String?
        for event in events {
            let hasOffer = offered.contains(event.id)
            guard let quiet = ActivityEntry.Quiet.reason(event, pr: pr, settings: settings, offered: hasOffer, now: now) else { return nil }
            // Quiet checks style last. A pause, mute or other block can hide a style that was already Off.
            if !hasOffer, let reason = Notify.reason(event, pr: pr, updates: settings.updates), settings.needStyle(reason) == .off { continue }
            switch quiet {
            case .notificationsOff: code = "off"
            case .paused, .muted, .snoozed, .dismissed: code = quiet.rawValue
            case .own, .bot, .activityOnly, .styleOff: break
            }
        }
        return code
    }

    /// Compare arrival order. A late comment can be stored after the anchor even when GitHub dates it earlier.
    public static func newerNews(than known: Set<String>, last: String?, on pr: TrackedPR) -> Bool {
        let anchor = pr.events.lastIndex { event in
            let key = eventKey(prID: pr.id, eventID: event.id)
            return key == last || known.contains(key)
        }
        let later = anchor.map { pr.events.suffix(from: $0 + 1) } ?? pr.events[...]
        return later.contains { !$0.isOwn && $0.mine != true && $0.seeded != true } || (anchor == nil && last != nil)
    }

    public static func words(_ step: NoticeStep) -> String? {
        switch step.code {
        case "updateShown": return "Shown: the update was ready"
        case "updateOpened": return "You opened What’s New"
        case "updateClosed": return "You closed the update notice"
        case "updateLater":
            guard let until = step.until else { return "You chose Later" }
            return "You chose Later, until \(until.formatted(date: .abbreviated, time: .shortened))"
        default: break
        }

        if step.who == .elsewhere, [.acted, .dismissed, .closed, .snoozed].contains(step.what) {
            let sentence: String
            switch (step.what, step.code) {
            case (.acted, "muted"): sentence = "Muted"
            case (.acted, "mutedRepo"): sentence = "Muted its repository"
            case (.acted, "snoozedItem"): sentence = "Snoozed the item" + until(step)
            default:
                var command = step
                command.who = .app
                sentence = NoticeWords.sentence(command)
            }
            return sentence + " from the command line"
        }

        switch (step.what, step.code) {
        case (.acted, "openApp"): return "You opened PullPing"
        case (.acted, "muted"): return "You muted it"
        case (.acted, "mutedRepo"): return "You muted its repository"
        case (.acted, "snoozedItem"): return "You snoozed the item" + until(step)
        case (.acted, "reminder"): return "You set a reminder"
        case (.acted, "untracked"): return "You stopped tracking it"
        case (.acted, "cancelled"): return "You cancelled the run"
        case (.acted, "button"): return step.name.map { "You chose “\($0)”" } ?? "You chose a button"
        case (.dismissed, "untilChange"): return "You hid it until something changes"
        case (.resolved, "merged") where step.who == .elsewhere: return "Merged on GitHub"
        case (.resolved, "closed") where step.who == .elsewhere: return "Closed on GitHub"
        case (.resolved, "settled") where step.who == .elsewhere: return "It asked nothing of you any more"
        case (.resolved, "untracked") where step.who == .app: return "PullPing stopped tracking it"
        case (.resolved, "cleared") where step.who == .app: return "No longer needed"
        case (.notShown, "dismissed"): return "Not shown: you had dismissed it"
        case (.notShown, "settled"): return "Not shown again: nothing left to do on it"
        case (.notShown, "screen"): return "Not shown: no screen"
        case (.runStarted, "resume") where step.who == .rule: return "\(ruleName(step)) resumed the session"
        case (.runStarted, "new") where step.who == .rule: return "\(ruleName(step)) started a session"
        case (.runStarted, "sent") where step.who == .rule: return "\(ruleName(step)) told the open session"
        case (.runStarted, "background") where step.who == .rule: return "\(ruleName(step)) started a background run"
        case (.runStarted, "sent") where step.who == .you: return "You sent it to its open session"
        case (.runStarted, "background") where step.who == .you: return "You started a background run"
        case (.runStarted, "ran") where step.who == .you: return step.name.map { "You ran “\($0)”" } ?? "You ran it"
        case (.runFailed, "refused"): return "The run was refused"
        default: return nil
        }
    }

    private static func until(_ step: NoticeStep) -> String {
        step.until.map { " until \($0.formatted(date: .abbreviated, time: .shortened))" } ?? ""
    }

    private static func ruleName(_ step: NoticeStep) -> String {
        step.name.map { "Your rule “\($0)”" } ?? "Your rule"
    }
}
