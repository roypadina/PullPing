import Foundation
import PullPingCore

/// A run the user started with a click: what its item's card says, from the click until a while after its session ended.
struct ClickedRun: Equatable {
    enum Phase: Equatable {
        /// The click was taken: a closed session is looked at twice before it is reopened, which takes up to 20 seconds.
        case starting
        case running
        /// Its turn is over and its session is still open.
        case waits(since: Date)
        case finished(at: Date)
    }

    /// How long a card says that a run is over, and how long a session may take to show up.
    static let shownFor: TimeInterval = 15 * 60, startLimit: TimeInterval = 90

    let name: String
    let place: String
    let launcher: Launcher
    let agent: AgentKind
    let at: Date
    /// The conversation; nil: a new Codex session, whose id nobody knows.
    var session: String?
    var phase = Phase.starting
    private var seen = false
    /// Since when it looks over: one look may fall between two turns, or into a wrapper's restart.
    private var quietSince: Date?
    private var goneSince: Date?

    init(name: String, place: LaunchTarget, agent: AgentKind, session: String?, at: Date) {
        (self.name, self.place, self.launcher, self.agent, self.session, self.at) = (name, place.name, place.launcher, agent, session, at)
    }

    /// A second click starts nothing.
    var goesOn: Bool { phase == .starting || phase == .running }

    /// One look at its session. false: there is nothing more to say about it.
    mutating func look(_ sight: DeliveryDesk.Sight, now: Date) -> Bool {
        switch phase {
        case .finished(let at), .waits(let at): if now >= at + Self.shownFor { return false }
        case .starting, .running: break
        }
        if case .finished = phase { return true }
        switch sight {
        case .working:
            (seen, quietSince, goneSince, phase) = (true, nil, nil, .running)
        case .open:
            let since = quietSince ?? now
            (seen, quietSince, goneSince) = (true, since, nil)
            if case .waits = phase { return true }
            phase = now >= since + 9 ? .waits(since: since) : .running
        case .gone:
            guard seen else { return now < at + Self.startLimit }
            let since = goneSince ?? now
            goneSince = since
            if now >= since + 4 { phase = .finished(at: since) }
        }
        return true
    }

    /// "Done 13:53", where there is little room.
    var brief: String? {
        switch phase {
        case .starting, .running: nil
        case .waits: "Waits for you"
        case .finished(let at): "Done \(at.formatted(date: .omitted, time: .shortened))"
        }
    }

    /// "Agent finished 13:53"; nil while it goes on.
    var ended: String? {
        switch phase {
        case .starting, .running: nil
        case .waits: "Agent waits for you"
        case .finished(let at): "Agent finished \(at.formatted(date: .omitted, time: .shortened))"
        }
    }
}

extension Store {
    /// A click that would start what goes on already shows that session instead (`show`). true: start nothing.
    /// `new`: it asks for a session of its own, which only waits for one that is just starting.
    func alreadyClicked(_ prID: String, new: Bool = false, show: Bool = true) -> Bool {
        guard let run = clickedRuns[prID], run.goesOn, !new || run.phase == .starting else { return false }
        _ = NotificationPanels.shared.setRun(prID: prID, RunLine(phase: run.phase == .starting ? .starting : .running, text: run.phase == .starting ? "Starting already…" : "Agent running already"))
        if show, run.phase == .running, let session = run.session { showSession(session, run.agent, in: run.launcher) }
        return true
    }

    /// What a delivery of the click's run says about it.
    func moveClicked(_ r: PendingDelivery, _ phase: ClickedRun.Phase?) {
        guard var run = clickedRuns[r.prID], run.phase == .starting || run.session == r.conversation else { return }
        guard let phase else { return clickedRuns[r.prID] = nil }  // a notice says why
        guard run.goesOn else { return }
        (run.session, run.phase) = (r.conversation, phase)
        clickedRuns[r.prID] = run
        followClicked()
    }

    /// Looks at the clicked runs' sessions every 5 seconds until all are over.
    func followClicked() {
        guard clickedSoon == nil, clickedRuns.values.contains(where: { if case .finished = $0.phase { false } else { true } }) else { return }
        clickedSoon = Task {
            try? await Task.sleep(for: .seconds(5))
            clickedSoon = nil
            await lookAtClicked()
            followClicked()
        }
    }

    func lookAtClicked(now: Date = Date()) async {
        let desk = DeliveryDesk(store: automationStore, env: liveEnvironment)
        for (id, seen) in clickedRuns {
            if case .finished = seen.phase {
                if clickedRuns[id]?.look(.gone, now: now) == false { clickedRuns[id] = nil }
                continue
            }
            let onItsWay = automationStore.load().deliveries.contains { d in d.prID == id && { if case .pushed = d.state { false } else { true } }() }
            // Still being started: its delivery or its launch moves it on.
            if seen.phase == .starting, onItsWay || launching.contains(where: { $0.contains(id) }) { continue }
            let sight: DeliveryDesk.Sight = if let session = seen.session { await Task.detached { desk.sight(session, agent: seen.agent, now: now) }.value } else { .gone }
            guard var run = clickedRuns[id], run.at == seen.at else { continue }  // clicked again meanwhile
            clickedRuns[id] = run.look(sight, now: now) ? run : nil
        }
    }
}
