import Foundation
import PullPingCore

/// Local pop-up usage (`ActivityEntry.UsageAction`, `pullping analytics`): one activity line per pop-up item when it leaves the
/// screen, with how and how fast, and one per main-window open. The entries never leave the Mac (coarse counts of them go into the anonymous usage report, `UsageData`); no titles or text. The pop-up calls
/// these one line each, so a redesign re-wires them easily: `shown` when an item appears, `left` at each button and close.
@MainActor enum Analytics {
    private struct Shown { let at: Date; let style: AlertStyle; let need: NeedReason?; let event: EventKind?; let offered: Bool }
    /// Items on screen, by pull request id. A coalesced update to one on screen doesn't come here (`NotificationPanels.place`).
    private static var onScreen: [String: Shown] = [:]

    /// A pull request's or issue's pop-up appeared, alone (`style`) or as a group row (`.digest`); replaces any older entry (one
    /// that never got on screen). Notes are not counted.
    static func shown(_ model: PanelModel, style: AlertStyle, offered: Bool) {
        guard model.note == nil else { return }
        let lead = Notify.lead(model.events, pr: model.pr)
        UsageData.count("popupsShown")
        onScreen[model.pr.id] = Shown(at: Date(), style: style, need: lead?.reason, event: lead?.event.kind, offered: offered)
    }

    /// It left the screen this way. Only the first call per appearance counts: a button logs before the close it causes.
    static func left(_ prID: String, _ usage: ActivityEntry.UsageAction, detail: String? = nil) {
        guard let s = onScreen.removeValue(forKey: prID) else { return }
        record(ActivityEntry(usage: usage, style: s.style, need: s.need, event: s.event, offered: s.offered,
                             seconds: Date().timeIntervalSince(s.at), detail: detail, at: Date()))
    }

    /// Every item of a pop-up (a group block's rows) left this way.
    static func left(_ model: PanelModel, _ usage: ActivityEntry.UsageAction) {
        ([model] + model.rows).forEach { left($0.pr.id, usage) }
    }

    /// A pop-up's Run button: which kind of run it was (`PanelAction.id`).
    static func ran(_ prID: String, _ actionID: UUID) {
        switch actionID {
        case Automation.handlerID: left(prID, .newSession)
        case Automation.handlerResumeActionID: left(prID, .resume)
        case Automation.handlerMenuActionID: left(prID, .agentMenu)
        default: left(prID, .run, detail: actionID.uuidString.lowercased())
        }
    }

    static func windowOpened() { record(ActivityEntry(usage: .windowOpened, at: Date())) }

    /// Usage data counter for a pop-up outcome or a window open: coarse names only. Agent runs are counted where they are logged.
    private static func count(_ usage: ActivityEntry.UsageAction) {
        switch usage {
        case .open, .openApp: UsageData.count("popupOpened")
        case .snooze: UsageData.count("popupSnoozed")
        case .mute: UsageData.count("popupMuted")
        case .windowOpened: UsageData.count("windowOpened")
        case _ where usage.ignored: UsageData.count("popupClosed")
        default: break
        }
    }

    private static func record(_ entry: ActivityEntry) {
        if let usage = entry.usage { count(usage) }
        NotificationPanels.shared.store?.record([entry])
    }
}
