import Foundation
import PullPingCore

/// Runs whose rule waits before starting (`RuleDelay`): what is shown about them, Run Now, Cancel, and the check of GitHub that a run
/// needs when its time comes.
extension Store {
    /// An item's delayed runs, the next one first, with their line: "Starts at 14:30 · Review", or why it would not start now.
    func delayed(_ prID: String, matching events: Set<String>? = nil) -> [(id: UUID, rule: UUID, text: String)] {
        let file = automationFile, pr = tracked.prs[prID]
        return file.queuedRuns.filter {
            $0.event.prID == prID && (events?.contains(PopupHistory.key($0.event)) ?? true)
        }.compactMap { q -> (at: Date, id: UUID, rule: UUID, text: String)? in
            guard let id = q.delay?.id, let a = file.automations.first(where: { $0.id == q.automationID }) else { return nil }
            let at = RuleDelay.startsAt(q, a, pr: pr)
            let held = !file.enabled ? "Waits: Run Automations is off" : isPaused ? "Waits: PullPing is paused"
                : RuleDelay.unfit(q, a, pr: pr, account: pr.flatMap { account($0.accountID) }, runs: file.runs, sessions: file.sessions).map { "Won't start: \($0)" }
            return (at: at, id: id, rule: a.id, text: "\(held ?? RuleDelay.words(startsAt: at, now: now)) · \(a.name)")
        }.sorted { $0.at < $1.at }.map { (id: $0.id, rule: $0.rule, text: $0.text) }
    }

    /// The pop-up's line for the next one, with its buttons.
    func startsLine(_ prID: String, matching events: Set<String>? = nil) -> (line: RunLine, actions: [PanelAction])? {
        let all = delayed(prID, matching: events)
        guard let next = all.first else { return nil }
        return (RunLine(phase: .waiting, text: next.text + (all.count > 1 ? " (+\(all.count - 1) more)" : ""), id: next.id), [
            PanelAction(id: next.rule, title: "Run Now", run: { [weak self] in self?.runDelayed(next.id) }, symbol: "play.fill"),
            PanelAction(id: next.rule, title: "Cancel", run: { [weak self] in self?.cancelDelayed(next.id) }),
        ])
    }

    /// Run Now: the Run menu's run (its exemptions and its refusals), for the event that waited. Taken from the file first, so it
    /// starts once.
    func runDelayed(_ id: UUID) {
        reload()
        guard let q = automationFile.queuedRuns.first(where: { $0.delay?.id == id }), let pr = tracked.prs[q.event.prID],
              let a = automationFile.automations.first(where: { $0.id == q.automationID }) else { return }
        if let why = automationFile.enabled ? runBlocked(a, pr) : "Run Automations is off" {
            return runFailed("\(a.name) didn't run", why, id: a.id, prID: pr.id, event: q.event)
        }
        guard automationStore.mutate({ RuleDelay.take(id, from: &$0) }) != nil else { return reload() }
        run(a, prID: pr.id, event: q.event)
        reload()
    }

    func cancelDelayed(_ id: UUID) {
        let head = automationFile.queuedRuns.first { $0.delay?.id == id }.flatMap { tracked.prs[$0.event.prID]?.headOID }
        if let q = automationStore.mutate({ RuleDelay.cancel(id, in: &$0, head: head, now: Date()) }) {
            history.step(runNotice(q.event.prID, event: q.event), history.gesture(.acted, "cancelled"))
            noteDelayed(q, "cancelled before it started")
        }
        reload()
    }

    /// Runs whose rule was turned off or removed, here or from the command line, go at once. true = some did.
    func dropCancelledDelays() -> Bool {
        guard !RuleDelay.cancelled(automationFile).isEmpty else { return false }
        let gone = automationStore.mutate { file in
            let gone = RuleDelay.cancelled(file)
            for (run, _) in gone { _ = run.delay.flatMap { RuleDelay.take($0.id, from: &file) } }
            return gone
        }
        for (run, why) in gone { noteDelayed(run, "not started: \(why) while it waited") }
        return true
    }

    private func noteDelayed(_ q: QueuedRun, _ text: String) {
        let gone = Automation(id: q.automationID, name: q.delay?.rule ?? "", kinds: [], workingDirectory: "")
        note(automationFile.automations.first { $0.id == q.automationID } ?? gone, tracked.prs[q.event.prID] ?? q.placeholder, q.event.kind, text,
             ticket: history.ticket(prID: q.event.prID, event: q.event, live: nil), about: q.event)
    }

    /// The clock: a run whose time came starts only on fresh state, so it asks for one check. Once each: when that check fails, the
    /// usual ones go on and it starts with the first that works.
    func wantsDelayPoll(now: Date = Date()) -> Bool {
        guard automationFile.enabled, !isPaused else { return false }
        let new = RuleDelay.unchecked(automationFile.queuedRuns, automations: automationFile.automations, state: tracked, now: now)
        defer { askedDelays = new }
        return !new.isSubset(of: askedDelays)
    }
}
