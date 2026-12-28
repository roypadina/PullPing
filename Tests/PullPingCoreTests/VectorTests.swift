import XCTest
@testable import PullPingCore

/// `vectors/*.json`: what this code answers for a list of inputs. The Windows app (PullPing-Windows) reads the same files, so both sides
/// decide, store and say the same. Red here = the answers changed: change the C# side too, then write the files again with
/// `WRITE_VECTORS=1 swift test --filter VectorTests` (`vectors/README.md`).
final class VectorTests: XCTestCase {
    // MARK: Files

    private struct Case {
        var name: String
        var input: JSONValue = [:]
        var expected: JSONValue
        /// A text that names the Mac: the Windows app says it with its own words.
        var machine = false

        init(_ name: String, _ input: JSONValue = [:], _ expected: JSONValue, machine: Bool = false) {
            (self.name, self.input, self.expected, self.machine) = (name, input, expected, machine)
        }

        /// One line for each part, so a diff shows which one changed.
        var text: String {
            "    {\n      \"name\": \(compact(.string(name))),\n" + (machine ? "      \"machine\": true,\n" : "")
                + "      \"input\": \(compact(input)),\n      \"expected\": \(compact(expected))\n    }"
        }
    }

    private struct Stored: Decodable { var about: String, cases: [Entry] }
    private struct Entry: Decodable { var name: String, machine: Bool?, input: JSONValue, expected: JSONValue }

    private static let folder = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
        .appendingPathComponent("vectors")

    /// Compares the cases with the file, or writes it.
    private func check(_ file: String, _ about: String, _ cases: [Case]) throws {
        XCTAssertEqual(Set(cases.map(\.name)).count, cases.count, "\(file): two cases with one name")
        let url = Self.folder.appendingPathComponent(file + ".json")
        if ProcessInfo.processInfo.environment["WRITE_VECTORS"] == "1" {
            let text = "{\n  \"about\": \(compact(.string(about))),\n  \"cases\": [\n" + cases.map(\.text).joined(separator: ",\n") + "\n  ]\n}\n"
            return try Data(text.utf8).write(to: url)
        }
        let stored = try JSONDecoder().decode(Stored.self, from: Data(contentsOf: url))
        XCTAssertEqual(stored.about, about)
        XCTAssertEqual(stored.cases.map(\.name), cases.map(\.name), "\(file): the list of cases")
        let known = Dictionary(stored.cases.map { ($0.name, $0) }, uniquingKeysWith: { a, _ in a })
        for now in cases {
            guard let was = known[now.name] else { continue }
            let old = Case(was.name, was.input, was.expected, machine: was.machine ?? false).text
            // Bytes: Swift's == takes two spellings of é for one.
            if Data(old.utf8) != Data(now.text.utf8) { XCTFail("\(file), \(now.name): " + Self.difference(old, now.text)) }
        }
    }

    private static func difference(_ old: String, _ new: String) -> String {
        let same = zip(old.unicodeScalars, new.unicodeScalars).prefix { $0 == $1 }.count
        func part(_ s: String) -> String { String(String.UnicodeScalarView(s.unicodeScalars.dropFirst(max(0, same - 60)).prefix(160))) }
        return "the file has\n\(part(old))\nthe code gives\n\(part(new))"
    }

    private var work: URL!

    override func setUpWithError() throws {
        work = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString).resolvingSymlinksInPath()
        try FileManager.default.createDirectory(at: work, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: work) }

    // MARK: Stored forms

    /// The stored text read and written again: "refused", or the text and what the Mac leaves open in it (`order`), which is sorted here.
    private func stored<T: Codable>(_ type: T.Type, _ text: String, _ decoder: JSONDecoder, _ encoder: JSONEncoder, order: String?) -> JSONValue {
        guard let value = try? decoder.decode(type, from: Data(text.utf8)) else { return "refused" }
        return object(["order": order.map { .string($0) }, "text": .string(written(value, encoder))])
    }

    private static let keysAndSets = "keys and sets"

    func testCodecState() throws {
        func item(_ more: String = "") -> String {
            #"{"accountID":"\#(id(1))","assignees":[],"authorLogin":"dana","checks":[],"ci":"none","events":[],"firstTrackedAt":"2027-01-15T08:00:00Z","headOID":"","id":"PR_1","isDraft":false,"lastSeenAt":"0001-01-01T00:00:00Z","mergeState":"","muted":false,"number":7,"repo":"octo-org/widgets","requestedTeams":[],"reviewers":[],"roles":["author"],"seenEventIDs":[],"state":"open","title":"Add widget cache","updatedAt":"0001-01-01T00:00:00Z","url":"https://github.com/octo-org/widgets/pull/7"\#(more)}"#
        }
        func state(_ item: String = "", polled: String = "", _ more: String = "") -> String {
            #"{"baselinedAccounts":[],"ignoredIDs":[],"lastPollAt":[\#(polled)],"prs":{\#(item.isEmpty ? "" : #""PR_1":"# + item)}\#(more)}"#
        }
        func swap(_ old: String, _ new: String) -> String {
            XCTAssertTrue(item().contains(old), old)
            return state(item().replacingOccurrences(of: old, with: new))
        }
        func polled(_ date: String) -> String { state(polled: #""\#(id(1))",\#(date)"#) }
        func event(_ kind: String) -> String {
            #"{"id":"IC_1","prID":"PR_1","kind":"\#(kind)","actor":"alice","at":"2027-01-15T08:00:00Z","summary":"Hi","isOwn":false}"#
        }
        var texts: [(String, String)] = ["old-format-state", "v061-state", "v0141-state"].map { ("file: \($0)", String(decoding: fixture($0), as: UTF8.self)) }
        texts += [
            ("everything set", written(Self.fullState(), StateStore.encoder)),
            ("empty lists", state()),
            ("no keys", "{}"),
            ("a list missing", #"{"baselinedAccounts":[],"lastPollAt":[],"prs":{}}"#),
            ("nothing", ""),
            ("not JSON", "{\"prs\":"),
            ("a list instead of an object", "[]"),
            ("null", "null"),
            ("unknown keys", state(item(#","later":{"a":1}"#), #","later":[1]"#)),
            ("an unknown event kind", swap(#""events":[]"#, #""events":[\#(event("someFutureKind"))]"#)),
            ("a known event kind", swap(#""events":[]"#, #""events":[\#(event("comment"))]"#)),
            ("an unknown role", swap(#"["author"]"#, #"["author","someFutureRole"]"#)),
            ("a role twice", swap(#"["author"]"#, #"["reviewer","author","reviewer"]"#)),
            ("a required field missing", swap(#""repo":"octo-org/widgets","#, "")),
            ("null in an optional date", state(item(#","closedAt":null"#))),
            ("null in a flag that may be missing", state(item(#","hidden":null"#))),
            ("a flag that may be missing is on", state(item(#","hidden":true,"isDiscussion":true"#))),
            ("a flag as a number", state(item(#","hidden":1"#))),
            ("null in a required flag", swap(#""muted":false"#, #""muted":null"#)),
            ("a whole number with a point", swap(#""number":7"#, #""number":7.0"#)),
            ("a number with a fraction", swap(#""number":7"#, #""number":7.5"#)),
            ("a number as text", swap(#""number":7"#, #""number":"7""#)),
            ("Hebrew, emoji, quotes and a line end in a title", swap("Add widget cache", #"תיקון \"מטמון\" 🚀 a/b\\c\n<b>&amp;</b> + \u05d0 \ud83d\ude00"#)),
            ("a decomposed letter in a title", swap("Add widget cache", #"cafe\u0301 café"#)),
            ("an address without text", swap("https://github.com/octo-org/widgets/pull/7", "")),
            ("an account id in lower case", state(polled: #""0000000a-0000-0000-0000-00000000000b","2027-01-15T08:00:00Z""#)),
            ("a broken account id", state(polled: #""me","2027-01-15T08:00:00Z""#)),
            ("an account without its date", state(polled: #""\#(id(1))""#)),
            ("dates of accounts as an object", #"{"baselinedAccounts":[],"ignoredIDs":[],"lastPollAt":{"\#(id(1))":"2027-01-15T08:00:00Z"},"prs":{}}"#),
            ("two accounts", state(polled: #""\#(id(2))","2027-01-15T08:00:00Z","\#(id(1))","2027-01-15T09:00:00Z""#)),
            ("a date with a fraction", polled(#""2027-01-15T08:00:00.987Z""#)),
            ("a date with an offset", polled(#""2027-01-15T10:00:00+02:00""#)),
            ("a date without a zone", polled(#""2027-01-15T08:00:00""#)),
            ("a day without a time", polled(#""2027-01-15""#)),
            ("a date as a number", polled("800000000")),
            ("the earliest and the latest date", state(polled: #""\#(id(1))","0001-01-01T00:00:00Z","\#(id(2))","4001-01-01T00:00:00Z""#)),
        ]
        try check("codec-state", "state.json: a stored text read and written again. \"refused\": the file is moved aside and the app starts empty. The Mac writes keys and sets in no fixed order; here keys are sorted by their bytes, sets by their text, and the lists of [account id, value, …] by the id.",
                  texts.map { name, text in Case(name, ["text": .string(text)], stored(TrackedState.self, text, StateStore.decoder, StateStore.encoder, order: Self.keysAndSets)) })
    }

    func testCodecAutomations() throws {
        let rule = #"{"id":"\#(id(101))","name":"R","kinds":["comment"],"prompt":"p","workingDirectory":"/tmp","createdAt":"2027-01-15T08:00:00Z"}"#
        let event = #"{"id":"e1","prID":"PR_1","kind":"comment","actor":"alice","at":"2027-01-15T08:00:00Z","summary":"","isOwn":false}"#
        func plus(_ text: String, _ more: String) -> String { text.dropLast() + "," + more + "}" }
        func file(_ keys: String) -> String { #"{"version":4,\#(keys)}"# }
        func rules(_ rules: String...) -> String { file(#""automations":[\#(rules.joined(separator: ","))]"#) }
        func handler(_ prompt: String, _ kinds: String, version: Int) -> String {
            #"{"version":\#(version),"handler":{"id":"\#(Automation.handlerID)","name":"Handle with Agent","kinds":\#(kinds),"prompt":\#(quoted(prompt)),"workingDirectory":"{repo_dir}","createdAt":"1970-01-01T00:00:00Z"}}"#
        }
        func kinds(_ kinds: Set<EventKind>) -> String { compact(.array(kinds.map(\.rawValue).sorted().map { .string($0) })) }
        func launcher(_ n: Int, _ keys: String) -> String { plus(rule.replacingOccurrences(of: id(101).uuidString, with: id(100 + n).uuidString), keys) }
        var texts: [(String, String)] = ["v061-automations", "v0141-automations"].map { ("file: \($0)", String(decoding: fixture($0), as: UTF8.self)) }
        texts += [
            ("everything set", written(Self.fullFile(), AutomationStore.encoder)),
            ("no keys", "{}"),
            ("a rule with the required keys only", rules(rule)),
            ("nothing", ""),
            ("not JSON", "{\"automations\":["),
            ("a rule without an id", rules(rule, #"{"name":"R","kinds":[],"prompt":"","workingDirectory":"","createdAt":"2027-01-15T08:00:00Z"}"#)),
            ("rules that are no list", file(#""automations":5"#)),
            ("a switch as text", file(#""enabled":"yes""#)),
            ("a rule with wrong types in optional keys", rules(plus(rule, #""enabled":"no","scope":5,"repos":"octo-org/*","actors":null,"mode":"sometimes","launcher":"someFutureLauncher","maxRunsPerPR":"3","limits":[],"myReview":"someday","focus":"later","background":"dance","appliesTo":"issues","pr":{"repo":"octo-org/widgets"}"#))),
            ("unknown words are kept", rules(plus(rule.replacingOccurrences(of: #"["comment"]"#, with: #"["someFutureKind","merged",{"a":[1,2.5,null,true]},"comment"]"#),
                                                  #""agent":"someFutureAgent","appliesTo":["watched","someFutureTarget","involved"]"#))),
            ("unknown entries in the lists are kept", file(#""sessions":[{"pr":{"repo":"octo-org/widgets","number":1},"agent":"someFutureAgent","sessionID":"s","extra":{"n":1,"f":1.5,"on":true,"list":[null,"x/y"]}},{"pr":{"repo":"octo-org/widgets","number":2},"agent":"codex","sessionID":"s2","cwd":"/tmp","setAt":"2027-01-15T08:00:00Z","source":"cli","by":"","focus":"someday"}],"queuedRuns":[{"automationID":"\#(id(101))","event":\#(event.replacingOccurrences(of: "comment", with: "someFutureKind"))},{"automationID":"\#(id(101))","event":\#(event)}],"waitingRuns":["later"],"deliveries":[{"ruleID":7}]"#)),
            ("lists that are no lists", file(#""sessions":{},"queuedRuns":7,"waitingRuns":null,"limits":"many","handler":[],"repoFolders":[],"findSessions":1,"scenarioPrompts":[],"background":true,"autoFocus":"front","heads":[]"#)),
            ("discussion false is left out", rules(plus(rule, #""pr":{"repo":"octo-org/widgets","number":43,"discussion":false}"#))),
            ("discussion true", rules(plus(rule, #""pr":{"repo":"octo-org/widgets","number":43,"discussion":true}"#))),
            ("no delay is left out", rules(plus(rule, #""delayMinutes":0"#))),
            ("a delay below and above the range", rules(plus(rule, #""delayMinutes":-5"#), launcher(2, #""delayMinutes":99999"#), launcher(3, #""delayMinutes":45"#))),
            ("stored defaults are not read", rules(plus(rule, #""defaults":{"failedStarts":9}"#))),
            ("the limits of the file and of a rule", file(#""limits":{"failedStarts":5,"later":1},"automations":[\#(plus(rule, #""maxRunsPerPR":1000000,"limits":{"hoursWaiting":999}"#))]"#)),
            ("a date with a fraction and one with an offset", rules(plus(rule, #""expiresAt":"2027-01-15T08:00:00.999Z","autoNoticeAt":"2027-01-15T03:30:00-05:30""#))),
            ("a broken date in an optional key", rules(plus(rule, #""expiresAt":"tomorrow""#))),
            ("a broken date in a required key", rules(rule.replacingOccurrences(of: "2027-01-15T08:00:00Z", with: "tomorrow"))),
            ("Hebrew, emoji and slashes", rules(plus(rule.replacingOccurrences(of: #""name":"R""#, with: #""name":"סקירה 🚀 a/b""#), #""agentCommand":"~/bin/my agent \"x\"""#))),
            ("targets: bad, repeated and too many", file(##""targets":[{"id":"Bad Id","launcher":"terminal"},{"id":"a","launcher":"someFutureLauncher"},{"id":"a","launcher":"ghostex"},{"id":"b"},{"id":"c","launcher":"custom","customCommand":"open {script}"},{"id":"d"},{"id":"e"},{"id":"f"}]"##)),
            ("targets: nothing usable", file(#""targets":[{"id":"NOPE"}]"#)),
            ("a file without targets: from the apps in use", rules(launcher(1, #""launcher":"ghostty""#), launcher(2, #""launcher":"terminal""#), launcher(3, #""launcher":"custom","customCommand":"one {script}""#),
                                                                   launcher(4, #""launcher":"custom","customCommand":"two {script}""#), launcher(5, #""launcher":"ghostty""#), launcher(6, #""launcher":"iterm2""#),
                                                                   launcher(7, #""launcher":"ghostex""#))),
            ("a rule whose target is gone", file(#""targets":[{"id":"main","name":"Main","launcher":"iterm2"}],"automations":[\#(plus(rule, #""target":"gone","launcher":"ghostty""#))]"#)),
            ("repository folders", file(#""repoFolders":{"overrides":{"Octo-Org/Widgets":"~/Code/widgets"}}"#)),
            ("a daily cap out of range", file(#""background":{"enabled":true,"dailyCap":5000,"turnedOnBy":"s1"}"#)),
            ("kinds of version 1, as they came", handler("edited", kinds(Automation.legacyHandlerKinds), version: 1)),
            ("kinds of version 2, as they came", handler("edited", kinds(Automation.handlerKinds2), version: 2)),
            ("kinds of version 3, as they came", handler("edited", kinds(Automation.handlerKinds3), version: 3)),
            ("kinds of version 1 in a file of version 4", handler("edited", kinds(Automation.legacyHandlerKinds), version: 4)),
            ("kinds the user changed", handler("edited", #"["comment"]"#, version: 1)),
            ("every kind", handler("edited", "[]", version: 1)),
            ("a version from later", handler("edited", "[]", version: 9)),
        ]
        for (name, prompt) in [("before 0.7", Automation.legacyHandlerPrompt), ("0.7", Automation.handlerPrompt07), ("0.12", Automation.handlerPrompt12), ("0.14", Automation.handlerPrompt14)] {
            texts.append(("the handler's prompt of \(name)", handler(prompt, "[]", version: 4)))
        }
        for (name, prompt) in [("before 0.7", Automation.legacyPrompt), ("0.7", Automation.defaultPrompt07), ("0.14", Automation.defaultPrompt14), ("0.14, edited", Automation.defaultPrompt14 + " ")] {
            texts.append(("a rule's prompt of \(name)", rules(rule.replacingOccurrences(of: #""prompt":"p""#, with: "\"prompt\":" + quoted(prompt)))))
        }
        try check("codec-automations", "automations.json: a stored text read and written again. \"refused\": the file is moved aside and the app starts without rules. The Mac writes sets in no fixed order; here their known words are sorted, and what it did not know follows in the order of the file. Everything else is the exact text.",
                  texts.map { name, text in Case(name, ["text": .string(text)], stored(AutomationFile.self, text, StateStore.decoder, AutomationStore.encoder, order: "sets")) })
    }

    func testCodecSettings() throws {
        var all = AppSettings()
        (all.pollIntervalMinutes, all.pausedUntil, all.ntfyTopic, all.inboxLayout) = (10, t0, "made-up_topic", .perAccount)
        (all.phoneMine, all.updateKindsByRepo) = ([.merged, .ciFailed], ["octo-org/*": [.merged, .closed], "octo-org/widgets": []])
        (all.watchedIssueRepos, all.everythingRepos, all.alertStyles) = (["octo-org/widgets", "octo-org/*"], ["octo-org/*"], [.fix: .hairline])
        var texts: [(String, String)] = ["old-format-settings", "v061-settings", "v0141-settings"].map { ("file: \($0)", String(decoding: fixture($0), as: UTF8.self)) }
        texts += [
            ("everything as it comes", written(AppSettings(), JSONEncoder())),
            ("many changed", written(all, JSONEncoder())),
            ("no keys", "{}"),
            ("not JSON", "{"),
            ("a list", "[]"),
            ("a wrong type", #"{"pollIntervalMinutes":"3"}"#),
            ("a number as a flag", #"{"playSound":1}"#),
            ("null in every kind of key", #"{"pollIntervalMinutes":null,"needStyles":null,"pausedUntil":null,"updateKinds":null,"updateKindsByRepo":null,"alertStyles":null,"groupRows":null}"#),
            ("an unknown word in a choice", #"{"badgeMode":"someday"}"#),
            ("an unknown reason that counts", #"{"badgeReasons":["to review","someday"]}"#),
            ("an unknown reason with a style", #"{"needStyles":{"someday":"alert"}}"#),
            ("an unknown style of a reason", #"{"needStyles":{"to review":"loud"}}"#),
            ("an unknown kind with a style", #"{"styles":{"someFutureKind":"alert"}}"#),
            ("an unknown kind on the phone", #"{"phoneMine":["someFutureKind"]}"#),
            ("unknown kinds in the checklists", #"{"updateKinds":["merged","someFutureKind"],"updateKindsByRepo":{"octo-org/*":["someFutureKind","closed"]}}"#),
            ("pop-up styles: unknown cases and styles", #"{"alertStyles":{"fix":"hairline","someday":"island","ready":"digest","review":"loud"},"groupRows":"someday"}"#),
            ("pop-up styles: one that is no text", #"{"alertStyles":{"fix":"hairline","ready":5},"groupRows":7}"#),
            ("reasons: updates never count, a reminder always does", #"{"badgeReasons":["updates"],"trackIssues":true,"watchOwnedIssues":true,"trackPullRequests":false,"updateKinds":[],"needStyles":{}}"#),
            ("reasons: none, from before every later key", #"{"badgeReasons":[]}"#),
            ("styles per kind, from before reasons", #"{"styles":{"reviewChangesRequested":"off","ciFailed":"banner","comment":"off","reviewCommented":"off"},"otherStyles":{"reviewRequested":"off","mentioned":"off","assigned":"banner"}}"#),
            ("paused, with a fraction", #"{"pausedUntil":800000000.5}"#),
            ("paused, as text", #"{"pausedUntil":"2027-01-15T08:00:00Z"}"#),
            ("Hebrew and slashes", #"{"ntfyServer":"https://ntfy.example.org/א","ntfyTopic":"נושא"}"#),
            ("unknown keys", #"{"someday":true}"#),
        ]
        var account = Account(id: id(1), login: "dana", avatarURL: URL(string: "https://example.org/a.png"), label: "עבודה 🚀", authKind: .oauth, clientID: "Iv1.abc")
        account.enabled = false
        let plain = written([Account(id: id(1), login: "dana")], JSONEncoder())
        let accounts: [(String, String)] = [
            ("accounts: old-format-accounts", String(decoding: fixture("old-format-accounts"), as: UTF8.self)),
            ("accounts: every field, and one with few", written([account, Account(id: id(2), login: "alice")], JSONEncoder())),
            ("accounts: none", "[]"),
            ("accounts: an unknown way to sign in", plain.replacingOccurrences(of: #""pat""#, with: #""passkey""#)),
            ("accounts: a field missing", #"[{"id":"\#(id(1))","login":"dana"}]"#),
            ("accounts: unknown keys and an id in lower case", plain.replacingOccurrences(of: #""login""#, with: #""later":1,"login""#).replacingOccurrences(of: #""id":"\#(id(1))""#, with: #""id":"0000000a-0000-0000-0000-00000000000b""#)),
        ]
        try check("codec-settings", "The settings blob and the accounts: a stored text read and written again. \"refused\": all settings take their defaults, or there are no accounts. Dates are seconds since 2001. The Mac writes keys and sets in no fixed order; here both are sorted.",
                  texts.map { name, text in Case(name, ["kind": "settings", "text": .string(text)], stored(AppSettings.self, text, JSONDecoder(), JSONEncoder(), order: Self.keysAndSets)) }
                      + accounts.map { name, text in Case(name, ["kind": "accounts", "text": .string(text)], stored([Account].self, text, JSONDecoder(), JSONEncoder(), order: "keys")) })
    }

    func testCodecLiveActivity() throws {
        // `Live` keeps its reader to itself; its writer is the real one, so another date form in it turns this red.
        let live = JSONDecoder()
        live.dateDecodingStrategy = .secondsSince1970
        let at = t0.addingTimeInterval(0.25)
        let agent = LiveAgent(agent: "claude", pid: 4242, started: 1_799_990_000.5, conversation: "0f3c1234-0000-4000-8000-000000000001", name: "סקירה 🚀 a/b", cwd: "/tmp/widgets",
                              configDir: "/tmp/config", transcript: "/tmp/t.jsonl", asking: true, pluginVersion: "0.17.0", updatedAt: at)
        let few = LiveAgent(agent: "codex", pid: 1, started: 1_799_990_000, conversation: "c", cwd: "/", updatedAt: t0)
        let event = LiveEvent(id: "pp-0123456789ab", conversation: "c", pr: "https://github.com/octo-org/widgets/pull/12", line: "PullPing (Review): New commits", prompt: "Line one\nline \"two\"", createdAt: at)
        let taken = TakenEvent(event: event, by: "listener", at: at.addingTimeInterval(1), agent: agent)
        let agentText = written(few, Live.encoder), eventText = written(event, Live.encoder), takenText = written(taken, Live.encoder)
        func agents(_ name: String, _ text: String) -> Case { Case("agent: " + name, ["kind": "agent", "text": .string(text)], stored(LiveAgent.self, text, live, Live.encoder, order: nil)) }
        func events(_ name: String, _ text: String) -> Case { Case("event: " + name, ["kind": "event", "text": .string(text)], stored(LiveEvent.self, text, live, Live.encoder, order: nil)) }
        func takens(_ name: String, _ text: String) -> Case { Case("taken: " + name, ["kind": "taken", "text": .string(text)], stored(TakenEvent.self, text, live, Live.encoder, order: nil)) }
        var cases = [
            agents("every field", written(agent, Live.encoder)), agents("the optional ones missing", agentText),
            agents("null and unknown keys", agentText.replacingOccurrences(of: #""agent""#, with: #""configDir":null,"later":1,"agent""#)),
            agents("a date with microseconds", agentText.replacingOccurrences(of: #""updatedAt" : 1800000000"#, with: #""updatedAt" : 1800000000.123456"#)),
            agents("a date as text", agentText.replacingOccurrences(of: "1800000000", with: #""2027-01-15T08:00:00Z""#)),
            agents("asking missing", agentText.replacingOccurrences(of: #""asking" : false,"#, with: "")),
            agents("a process id that is too large", agentText.replacingOccurrences(of: #""pid" : 1,"#, with: #""pid" : 3000000000,"#)),
            agents("nothing", ""),
            events("not yet delivered", eventText), events("again", eventText.replacingOccurrences(of: #""again" : false"#, with: #""again" : true"#)),
            events("without a line", eventText.replacingOccurrences(of: #""line" : "PullPing (Review): New commits","#, with: "")),
            takens("complete", takenText), takens("moved, not completed", eventText),
            takens("null where it is not completed", eventText.replacingOccurrences(of: #""again""#, with: #""by":null,"at":null,"again""#)),
            takens("without an event", #"{"by":"stop","at":1800000000}"#),
        ]

        var item = TrackedPR(id: "PR_1", accountID: id(1), firstTrackedAt: t0)
        (item.repo, item.number, item.title, item.url) = ("octo-org/widgets", 12, "מטמון 🚀 a/b", URL(string: "https://github.com/octo-org/widgets/pull/12")!)
        var push = PREvent(id: "head:b2", prID: "PR_1", kind: .newCommits, actor: "alice", at: t0, summary: "pushed 2 commits", url: nil, isOwn: false)
        let rule = Self.rule(101, "Review", [.comment])
        let shown = ActivityEntry(event: push, pr: item, account: "dana", panel: .banner, quiet: nil, phone: true, updates: UpdateRules(kinds: [.newCommits]), at: t0)
        push.isOwn = true
        let lines = [shown, ActivityEntry(event: push, pr: item, account: "dana", panel: .notShown, quiet: .own, phone: false, updates: UpdateRules(), at: t0),
                     ActivityEntry(run: rule, pr: item, account: "dana", event: .comment, error: nil, at: t0),
                     ActivityEntry(run: rule, pr: item, account: "dana", event: nil, error: "Terminal is not installed", at: t0),
                     ActivityEntry(run: .defaultHandler(), pr: item, account: "dana", event: .comment, error: nil, at: t0, scenario: .comments),
                     ActivityEntry(background: "Review in Background", stage: .refused, pr: item, account: "dana", runID: "0f3c1234-aaaa", error: "off", at: t0),
                     ActivityEntry(setting: "Background Runs", what: "Turned on", by: "s1", at: t0),
                     ActivityEntry(usage: .snooze, style: .digest, need: .toReview, event: .reviewRequested, offered: true, seconds: 2.5, detail: "1h", at: t0),
                     ActivityEntry(usage: .windowOpened, at: t0)]
        func activity(_ name: String, _ text: String) throws -> Case {
            let file = work.appendingPathComponent("activity.jsonl")
            try Data(text.utf8).write(to: file)
            return Case("activity: " + name, ["kind": "activity", "text": .string(text)],
                        ["order": "keys", "text": .string(ActivityLog.read(file).map { written($0, ActivityLog.encoder) + "\n" }.joined())])
        }
        cases += [
            try activity("one line of each kind", lines.map { written($0, ActivityLog.encoder) + "\n" }.joined()),
            try activity("a line from before 0.7", #"{"at":"2026-10-01T08:00:00Z","kind":"event","account":"dana","repo":"octo-org/widgets","number":12,"title":"Add cache","event":"comment","actor":"bob","panel":"banner","phone":false}"# + "\n"),
            try activity("broken, empty and unfinished lines are skipped", "{\"at\":\"2027-01-15T08:00:00Z\",\"kind\":\"run\"}\nnonsense\n\n{\"at\":\"2027-01-15T08:00:00Z\"}\n{\"at\":\"2027-01-15T08:00:00Z\",\"kind\":\"someday\"}\n{\"at\":\"2027-01-15T08:00:00Z\",\"kind\":\"ru"),
            try activity("wrong types and unknown words in optional fields", #"{"at":"2027-01-15T08:00:00.9Z","kind":"event","account":7,"accountID":"me","number":"12","title":null,"url":"","event":"someFutureKind","panel":"loud","quiet":"someday","phone":1,"own":false,"need":"someday","ok":"yes","stage":"later","usage":"dance","style":"loud","seconds":3.0,"offered":false}"#),
        ]

        let request = written(StateRequest(action: .snooze, target: "octo-org/widgets#12", snooze: "1h", at: t0, by: "s1"), StateStore.encoder)
        func requests(_ name: String, _ text: String) -> Case { Case("request: " + name, ["kind": "request", "text": .string(text)], stored(StateRequest.self, text, StateStore.decoder, StateStore.encoder, order: "keys")) }
        cases += [
            requests("snooze", request), requests("the word of an older version", request.replacingOccurrences(of: #""action":"snooze""#, with: #""action":"hide""#)),
            requests("without a snooze", #"{"action":"muteRepo","at":"2027-01-15T08:00:00Z","by":"","target":"octo-org/widgets"}"#),
            requests("without who", #"{"action":"muteRepo","at":"2027-01-15T08:00:00Z","target":"octo-org/widgets"}"#),
            requests("an unknown action", request.replacingOccurrences(of: #""action":"snooze""#, with: #""action":"explode""#)),
        ]

        let draft = BackgroundDraft(runID: "0f3c1234-aaaa", action: .review, prID: "PR_1", repo: "octo-org/widgets", number: 12, url: item.url, title: "מטמון 🚀", accountID: id(1), login: "dana",
                                    head: "abc1234", agent: .claude, sessionID: "0f3c1234-0000-4000-8000-000000000001", cwd: "/tmp", notCloned: true, createdAt: t0, summary: "s", verdict: .requestChanges,
                                    body: "# One\n- `a/b.swift:3`: two", diffCut: .init(kept: 10, total: 20))
        let draftText = written(draft, AutomationStore.encoder)
        func drafts(_ name: String, _ text: String) -> Case { Case("draft: " + name, ["kind": "draft", "text": .string(text)], stored(BackgroundDraft.self, text, StateStore.decoder, AutomationStore.encoder, order: nil)) }
        cases += [
            drafts("of a review", draftText), drafts("an unknown verdict", draftText.replacingOccurrences(of: "request_changes", with: "someday")),
            drafts("without a body", draftText.replacingOccurrences(of: #""body""#, with: #""text""#)),
        ]
        try check("codec-live-activity", "Files of the live folder (agent, event, taken: seconds since 1970, fractions kept), lines of activity.jsonl, requests and drafts: a stored text read and written again. \"refused\": it counts as not there. `order`: what the Mac writes in no fixed order and is sorted here; without it the text is exact.", cases)
    }

    // MARK: Texts

    func testTexts() throws {
        var cases: [Case] = []
        func add(_ key: String, _ value: JSONValue, _ input: JSONValue = [:], machine: Bool = false) {
            cases.append(Case(key, input, value, machine: machine || namesTheMac(value)))
        }
        func add(_ key: String, _ text: String?, _ input: JSONValue = [:], machine: Bool = false) { add(key, text.map { JSONValue.string($0) } ?? .null, input, machine: machine) }

        add("prompt.rule", Automation.defaultPrompt)
        add("prompt.rule.0.14", Automation.defaultPrompt14)
        add("prompt.rule.0.7", Automation.defaultPrompt07)
        add("prompt.rule.legacy", Automation.legacyPrompt)
        add("prompt.handler", Automation.defaultHandlerPrompt)
        add("prompt.handler.0.14", Automation.handlerPrompt14)
        add("prompt.handler.0.12", Automation.handlerPrompt12)
        add("prompt.handler.0.7", Automation.handlerPrompt07)
        add("prompt.handler.legacy", Automation.legacyHandlerPrompt)
        add("prompt.startedByHand", Scenario.startedByHand)
        for n in AutomationFile.promptNotes { add("prompt.note.\(n.key)", ["label": .string(n.label), "placeholder": .string(n.placeholder), "text": .string(n.builtIn)]) }
        for s in Scenario.allCases {
            add("scenario.\(s.rawValue).label", s.label)
            add("scenario.\(s.rawValue).task", s.builtIn)
        }
        for r in NeedReason.allCases { add("scenario.of.\(r)", Scenario(r).rawValue) }
        add("scenario.of.nothing", Scenario(nil).rawValue)
        add("background.frame", BackgroundPlanner.frame)
        add("background.frame.issue", BackgroundPlanner.issueFrame)
        add("background.frame.discussion", BackgroundPlanner.discussionFrame)
        add("background.task.summarize", BackgroundPlanner.summarizeTask)
        add("background.schema", BackgroundPlanner.schema)

        for k in EventKind.allCases { add("kind.\(k.rawValue)", k.label) }
        for r in NeedReason.allCases { add("reason.\(r)", r.rawValue) }
        for r in NeedReason.allCases { add("popup.case.\(r)", PopupCase.of(r).rawValue) }
        add("popup.case.nothing", PopupCase.of(nil).rawValue)
        for a in AgentKind.allCases { add("agent.\(a.rawValue).background", BackgroundPlanner.unsupported(a)) }
        for l in Launcher.allCases { add("launcher.\(l.rawValue)", l.title, machine: true) }
        for f in OpenFocus.allCases { add("focus.\(f.rawValue)", f.title) }
        for t in AutomationTarget.allCases { add("target.\(t.rawValue)", ["title": .string(t.title), "words": .string(t.words)]) }
        for l in Limit.allCases {
            add("limit.\(l.rawValue)", ["title": .string(l.title()), "titleOnAnIssue": .string(l.title("issue")), "help": .string(l.help), "option": .string(l.option), "allowed": .string(l.allowed),
                                        "one": .string(l.words(1)), "ten": .string(l.words(10)), "builtIn": .int(l.builtIn), "shared": .bool(l.isShared)])
        }
        add("limit.none", Limit.maxRunsPerPR.words(Limit.none))
        for q in ActivityEntry.Quiet.allCases { add("quiet.\(q.rawValue)", q.label) }
        for s in [ActivityEntry.Stage.started, .ready, .failed, .refused, .discarded, .posted] { add("stage.\(s.rawValue)", s.label) }
        for w in WaitReason.allCases { add("waiting.\(w.rawValue)", w.words) }
        for (n, minutes) in [1, 30, 60, 90, 120, 1440, 2880].enumerated() { add("delay.\(n + 1)", ["words": .string(RuleDelay.words(minutes)), "short": .string(RuleDelay.short(minutes))], ["minutes": .int(minutes)]) }

        for a in BackgroundAction.allCases {
            add("background.\(a.rawValue)", ["title": .string(a.title), "titleOnADiscussion": .string(a.title(discussion: true)), "result": .string(a.result), "resultOnADiscussion": .string(a.result(discussion: true))])
        }
        for s in BackgroundStatus.allCases { add("background.status.\(s.rawValue)", s.word) }
        for v in BackgroundDraft.Verdict.allCases { add("draft.verdict.\(v.rawValue)", v.phrase) }
        for e in DraftPost.Event.allCases { add("draft.event.\(e.rawValue)", e.title) }
        add("draft.readOnly", DraftPost.readOnlyRefusal("dana"), ["login": "dana"])
        for (name, event, body, open, issue) in [("noReply", .comment, " ", true, true), ("noReview", .requestChanges, "", true, false), ("closed", .approve, "", false, false), ("moved", .approve, "", true, false)]
            as [(String, DraftPost.Event, String, Bool, Bool)] {
            add("draft.refusal.\(name)", DraftPost.refusal(event, body: body, draftHead: "abc1234def", head: "def5678abc", open: open, issue: issue),
                ["event": .string(event.rawValue), "body": .string(body), "draftHead": "abc1234def", "head": "def5678abc", "open": .bool(open), "issue": .bool(issue)])
        }
        let pull = Self.pull("PR_1", 12), issue = Self.pull("I_1", 43) { $0.isIssue = true }, discussion = Self.pull("D_1", 43) { $0.isDiscussion = true }
        var closed = pull, draft = pull, mine = pull, over = issue
        (closed.state, draft.isDraft, mine.roles, over.state) = (.closed, true, [.author], .closed)
        for (name, action, pr) in [("triageAPull", .triage, pull), ("triageAClosedIssue", .triage, over), ("reviewAnIssue", .review, issue), ("summarizeADiscussion", .summarize, discussion), ("mine", .review, mine),
                                   ("closed", .review, closed), ("draft", .review, draft), ("fits", .review, pull)] as [(String, BackgroundAction, TrackedPR)] {
            add("background.eligible.\(name)", BackgroundQueue.eligible(action, pr: pr), ["action": .string(action.rawValue), "item": tree(pr)])
        }
        func admit(_ name: String, _ action: BackgroundAction, _ pr: TrackedPR, _ change: (inout BackgroundSettings, inout [RunRecord], inout Int) -> Void) {
            var settings = BackgroundSettings(), waiting = 10
            settings.enabled = true
            var runs = [RunRecord.background(action, pr: pr, rule: nil, eventID: "e", runID: "run-0001", at: t0)]
            change(&settings, &runs, &waiting)
            add("background.refusal.\(name)", BackgroundQueue.admit(action, pr: pr, settings: settings, waiting: waiting, runs: runs, now: t0.addingTimeInterval(60), auto: true),
                ["action": .string(action.rawValue), "item": tree(pr), "settings": tree(settings), "waiting": .int(waiting), "runs": tree(runs), "now": .string(iso(t0.addingTimeInterval(60))), "auto": true])
        }
        admit("off", .review, pull) { s, _, _ in s.enabled = false }
        admit("cap", .review, pull) { s, _, _ in s.dailyCap = 1 }
        admit("line", .review, pull) { _, _, waiting in waiting = 1 }
        admit("running", .review, pull) { _, _, _ in }
        admit("reviewed", .review, pull) { _, runs, _ in runs[0].status = .done }
        admit("triaged", .triage, issue) { _, runs, _ in runs[0].status = .done }
        admit("replied", .triage, discussion) { _, runs, _ in runs[0].status = .done }
        admit("none", .review, pull) { _, runs, _ in runs = [] }

        let one = [LaunchTarget(id: "main", name: "Main", launcher: .terminal)], custom = [LaunchTarget(id: "mine", name: "Mine", launcher: .custom, customCommand: "x {script}")]
        for (name, targets, linked, earlier, weak) in [("plain", one, nil, nil, false), ("linked", one, "1a2b3c4d", nil, false), ("earlier", one, nil, "1a2b…, 2 hr. ago", false), ("weak", one, nil, "1a2b…, 2 hr. ago", true),
                                                       ("custom", custom, "1a2b3c4d", nil, false), ("several", one + custom, nil, nil, false), ("severalLinked", one + custom, "1a2b3c4d", nil, false),
                                                       ("severalEarlier", one + custom, nil, "1a2b…, 2 hr. ago", false)] as [(String, [LaunchTarget], String?, String?, Bool)] {
            add("handler.menu.\(name)", Self.menu(HandlerMenuModel.sections(targets: targets, linked: linked, earlier: earlier, weak: weak)),
                object(["targets": tree(targets), "linked": linked.map { .string($0) }, "earlier": earlier.map { .string($0) }, "weak": .bool(weak)]))
        }
        for (name, actions, running, discussion) in [("offered", BackgroundAction.allCases, nil, false), ("offeredOnADiscussion", [.triage], nil, true), ("reviewing", [], .review, false), ("summarizing", [], .summarize, false),
                                                     ("triaging", [], .triage, false), ("replying", [], .triage, true), ("nothing", [], nil, false)] as [(String, [BackgroundAction], BackgroundAction?, Bool)] {
            add("handler.menu.background.\(name)", Self.menu(HandlerMenuModel.background(actions: actions, running: running, discussion: discussion)),
                object(["actions": .array(actions.map { .string($0.rawValue) }), "running": running.map { .string($0.rawValue) }, "discussion": .bool(discussion)]))
        }

        for (name, error) in [("badWorkingDirectory", .badWorkingDirectory("/gone")), ("badSessionID", .badSessionID), ("emptyCustomCommand", .emptyCustomCommand), ("badRepository", .badRepository("x")), ("noLinkedSession", .noLinkedSession),
                              ("sessionFolderGone", .sessionFolderGone("/gone")), ("notInstalled", .notInstalled("Ghostty")), ("sessionGone", .sessionGone("s1"))] as [(String, LaunchError)] {
            add("launch.error.\(name)", error.errorDescription)
        }

        var record = Self.delivery("e1"), nameless = record
        (nameless.name, nameless.cwd, nameless.actor, nameless.url, nameless.hours) = (nil, "/srv/widgets", "", "https://github.com/octo-org/widgets/discussions/12", 1)
        let notices: [Delivery.Notice] = [.question, .noConnection, .notResumed, .notPickedUp, .gaveUp]
        func notice(_ name: String, _ kind: Delivery.Notice, _ r: PendingDelivery, place: String? = nil, canShow: Bool = true) {
            let t = Delivery.text(kind, for: r, place: place, canShow: canShow, home: "/home/dana")
            add("delivery.notice.\(name)", ["title": .string(t.title), "session": .string(t.session), "text": .string(t.text), "buttons": .array(t.buttons.map { .string($0.rawValue) })],
                object(["notice": .string(kind.rawValue), "delivery": tree(r), "place": place.map { .string($0) }, "canShow": .bool(canShow), "home": "/home/dana"]))
        }
        for n in notices { notice(n.rawValue, n, record, place: "process 123 on ttys004") }
        for n in notices { notice(n.rawValue + ".plain", n, nameless, canShow: false) }
        for (name, failure) in [("command", .command("exit 1\u{7}")), ("endedAtOnce", .endedAtOnce(code: 1)), ("noSign", .noSign)] as [(String, Delivery.Failure)] {
            record.failure = failure
            add("delivery.reason.\(name)", Delivery.reason(failure))
            notice("notResumed.\(name)", .notResumed, record)
        }
        add("delivery.reason.unknown", Delivery.reason(nil))

        for r in NeedReason.allCases {
            for state in [PRState.open, .merged, .closed] {
                var pr = Self.pull("PR_1", 12)
                pr.state = state
                add("popup.next.\(r).\(state.rawValue)", PopupText.next(Self.event("e", .comment, 0), reason: r, pr: pr), ["kind": "comment", "reason": .string(r.rawValue), "item": tree(pr)])
            }
        }
        for (name, item) in [("pull", Self.pull("PR_1", 12)), ("issue", issue)] {
            for k in EventKind.allCases {
                var e = Self.event("e", k, 0)
                e.summary = k == .ciFailed ? "build, lint" : ""
                add("popup.\(name).\(k.rawValue)", object(["title": .string(PopupText.kindTitle(e, pr: item)), "sentence": PopupText.sentence(e, reason: nil, pr: item, now: t0).map { .string($0) },
                                                           "who": PopupText.context(e, pr: item).map { .string($0) }, "next": PopupText.next(e, reason: nil, pr: item).map { .string($0) }]),
                    ["event": tree(e), "item": tree(item), "now": .string(iso(t0))])
            }
        }
        add("settings.notHere", Setting.notHere)
        try check("texts", "Every built-in text by a key: prompts, notes, frames and the schema, tasks and labels of the scenarios, words of kinds, reasons, limits, the handler's menus, background runs, launch errors, delivery notices and pop-ups. \"machine\": it names the Mac or one of its apps, so the Windows app says it with its own words; all others are the same, character for character. null: there is no text.",
                  cases)
    }

    private static func menu(_ sections: [HandlerMenuSection]) -> JSONValue {
        .array(sections.map { s in object(["title": s.title.map { .string($0) }, "items": .array(s.items.map { .string($0.title) })]) })
    }

    private static func pull(_ id: String, _ number: Int, head: String = "a1", _ change: (inout TrackedPR) -> Void = { _ in }) -> TrackedPR {
        var pr = TrackedPR(id: id, accountID: PullPingCoreTests.id(1), firstTrackedAt: t0)
        (pr.repo, pr.number, pr.authorLogin, pr.headOID, pr.roles) = ("octo-org/widgets", number, "alice", head, [.reviewRequested])
        change(&pr)
        pr.url = URL(string: "https://github.com/\(pr.repo)/\(pr.isIssue ? "issues" : pr.isDiscussion ? "discussions" : "pull")/\(number)")!
        return pr
    }

    // MARK: What is new

    /// Each item with the ids that are new on it. "dana" and "dana-work" are my accounts; the item is the first one's.
    func testAttention() throws {
        typealias V = VectorTests
        func item(_ events: [PREvent], _ change: (inout TrackedPR) -> Void = { _ in }) -> TrackedPR {
            V.pull("PR_1", 12) { $0.roles = [.reviewer]; $0.events = events; change(&$0) }
        }
        func merged(_ pr: inout TrackedPR) { (pr.state, pr.closedAt) = (.merged, t0.addingTimeInterval(3600)) }
        func issue(_ pr: inout TrackedPR) { (pr.isIssue, pr.roles, pr.headOID) = (true, [.commenter], "") }
        let asked = V.event("rr", .reviewRequested, 1), pushed = V.event("head", .newCommits, 2), said = V.event("said", .comment, 3), mention = V.event("mention", .mentioned, 3)
        let mine = V.event("mine", .comment, 5, by: "dana", own: true), later = V.event("later", .comment, 7), reminder = V.event("remind", .reminder, 3, by: "PullPing")
        func read(_ minutes: Double) -> (inout TrackedPR) -> Void { { $0.lastReadAt = t0.addingTimeInterval(minutes * 60) } }
        let list: [(String, TrackedPR, [String])] = [
            ("open: a review request, a push and a comment", item([asked, pushed, said]), ["rr", "head", "said"]),
            ("open: read since", item([asked, said, later], read(4)), ["later"]),
            ("merged: a review request and a push are over", item([asked, pushed], merged), []),
            ("closed without a merge: the same", item([asked, pushed]) { $0.state = .closed }, []),
            ("merged: checks, conflicts, ready and draft are over", item([V.event("ci", .ciFailed, 1, by: "CI"), V.event("ok", .ciPassed, 2, by: "CI"), V.event("dirty", .conflicts, 3, by: "CI"),
                                                                  V.event("ready", .readyToMerge, 4, by: "CI"), V.event("draft", .convertedToDraft, 5), V.event("undraft", .readyForReview, 6)], merged), []),
            ("merged by someone else: the merge and the comment are news", item([asked, said, V.event("merge", .merged, 6)], merged), ["said", "merge"]),
            ("a comment after it closed is new", item([asked, pushed, V.event("merge", .merged, 5, by: "dana", own: true), later], merged), ["later"]),
            ("merged by me: everything before is read", item([asked, said, mention, V.event("merge", .merged, 5, by: "dana", own: true)], merged), []),
            ("reopened: what it asks is new again", item([asked, V.event("close", .closed, 2), V.event("open", .reopened, 3)]), ["rr", "close", "open"]),
            ("answered with a comment", item([said, mine]), []),
            ("answered, then someone else wrote", item([said, mine, later]), ["later"]),
            ("a mention I answered", item([mention, mine], issue), []),
            ("a mention after my answer", item([mine, V.event("mention", .mentioned, 6)], issue), ["mention"]),
        ] + [EventKind.reviewApproved, .reviewChangesRequested, .reviewCommented, .closed, .reopened].map { kind in
            ("my \(kind.rawValue) reads what came before", item([said, V.event("mine", kind, 5, by: "dana", own: true), later]), ["later"])
        } + [EventKind.newCommits, .retitled, .labeled, .readyForReview].map { kind in
            ("my \(kind.rawValue) reads nothing", item([said, V.event("mine", kind, 5, by: "dana", own: true)]), ["said"])
        } + [
            ("someone answered in the same second as me", item([mine, V.event("tie", .comment, 5)]), ["tie"]),
            ("a mention in a text of my other account is no answer", item([V.event("mention", .mentioned, 3), V.event("body:PR_1", .mentioned, 6, by: "dana-work")], issue), ["mention"]),
            ("a dismissed review reads what came before", item([said, later]) { $0.myReview = MyReview(state: "DISMISSED", commitOID: "b2", submittedAt: t0.addingTimeInterval(300)) }, ["later"]),
            ("my other account answered", item([said, V.event("work", .comment, 5, by: "Dana-Work")]), []),
            ("my other account wrote last: that is not news", item([V.event("work", .comment, 5, by: "dana-work")]), []),
            ("my other account pushed: not news, and reads nothing", item([said, V.event("work", .newCommits, 5, by: "dana-work")]), ["said"]),
            ("my other account's pull request asks for my review", item([V.event("rr", .reviewRequested, 5, by: "dana-work")]), ["rr"]),
            ("my other account's issue is assigned to me", item([V.event("assign", .assigned, 5, by: "dana-work")], issue), ["assign"]),
            ("a push my review has seen", item([pushed]) { $0.myReview = MyReview(state: "APPROVED", commitOID: "a1", submittedAt: t0) }, []),
            ("a push after my review", item([pushed]) { $0.myReview = MyReview(state: "APPROVED", commitOID: "b2", submittedAt: t0) }, ["head"]),
            ("a push after a review whose commit is gone", item([pushed]) { $0.myReview = MyReview(state: "APPROVED", commitOID: nil, submittedAt: t0) }, ["head"]),
            ("a reminder stays after my comment", item([said, reminder, mine]), ["remind"]),
            ("a reminder stays on a merged one", item([asked, reminder], merged), ["remind"]),
            ("a reminder that was read", item([reminder], read(4)), []),
            ("marked unread wins over my comment", item([said, mine]) { $0.markedUnread = true }, ["said"]),
            ("marked unread wins on a merged one", item([asked, pushed]) { merged(&$0); $0.markedUnread = true }, ["rr", "head"]),
            ("marked unread with no event", item([]) { $0.markedUnread = true }, []),
            ("muted: the item's own dot stays", item([said]) { $0.muted = true }, ["said"]),
            ("muted and merged: over", item([asked]) { merged(&$0); $0.muted = true }, []),
            ("dismissed", item([said]) { $0.hidden = true }, ["said"]),
            ("snoozed", item([said]) { $0.snoozedUntil = t0.addingTimeInterval(86_400) }, ["said"]),
            ("history from before it was tracked reads too", item([said]) { pr in
                var old = V.event("old", .comment, 5, by: "dana", own: true); old.seeded = true; pr.events.append(old) }, []),
            ("a silent bot is not me", item([said]) { pr in
                var bot = V.event("bot", .comment, 5, by: "helper", own: true); bot.bot = true; pr.events.append(bot) }, ["said"]),
            ("a discussion closed by nobody known is not me", item([said, V.event("close", .closed, 5, by: "someone", own: true)]) { ($0.isDiscussion, $0.state, $0.roles) = (true, .closed, [.commenter]) }, ["said"]),
            ("mine: a comment I answered needs nothing", item([said, mine]) { $0.roles = [.author]; $0.reviewDecision = "REVIEW_REQUIRED" }, []),
            ("mine: a comment I only pushed after still waits", item([said, V.event("mine", .newCommits, 5, by: "dana", own: true)]) { $0.roles = [.author]; $0.reviewDecision = "REVIEW_REQUIRED" }, ["said"]),
        ]
        let now = t0.addingTimeInterval(7200)
        func answer(_ pr: TrackedPR) -> JSONValue {
            ["new": .array(Attention.news(pr).map { .string($0.id) }), "dot": .bool(Attention.unread(pr) > 0), "counts": .bool(Attention.isNew(pr, now: now)),
             "needs": Attention.needReason(pr).map { .string($0.rawValue) } ?? .null]
        }
        try check("attention", "What is new on an item (Attention.news, by id) after my logins are marked (markMine): `dot` the row's own, `counts` in the lists' numbers, `needs` why it needs me. `unread`: the same after Mark as Unread, with the read mark it sets.",
                  list.map { name, item, new in
            var pr = item
            Attention.markMine(&pr, logins: ["dana", "dana-work"])
            XCTAssertEqual(Attention.news(pr).map(\.id), new, name)
            var unread = pr
            Attention.markUnread(&unread)
            XCTAssertTrue(Attention.unread(unread) > 0, "\(name): Mark as Unread always wins")
            var read = pr
            Attention.markRead(&read, now: now)
            XCTAssertEqual(Attention.unread(read), 0, "\(name): and reading ends it")
            return Case(name, ["item": tree(item), "logins": ["dana", "dana-work"], "now": .string(iso(now))],
                        object(["is": answer(pr), "unread": answer(unread), "readMark": unread.lastReadAt.map { .string(iso($0)) }]))
        })
    }

    // MARK: The matcher

    func testMatcher() throws {
        // Recorded on 0.14.1 (`AppliesToTests`): its rule file, seven items, every kind of event by someone else and by me.
        let recorded = try JSONDecoder().decode([String: [String]].self, from: fixture("v0141-behaviour"))
        let file = try StateStore.decoder.decode(AutomationFile.self, from: fixture("v0141-automations"))
        let before = EventKind.allCases.filter { ![.discussionOpened, .answered, .pullOpened].contains($0) }
        var count = 0
        var cases = V0141.items().map { item -> Case in
            var answers: [String: JSONValue] = [:]
            for (key, lines) in V0141.behaviour(file, on: [item], kinds: before) {
                XCTAssertEqual(recorded[key], lines, key)
                answers[String(key.dropFirst(item.id.count + 1))] = .array(lines.map { .string($0) })
            }
            count += answers.count
            return Case("0.14.1: \(item.id)", ["call": "each kind", "now": .string(iso(V0141.now)), "accounts": tree([V0141.account]), "items": tree([item]), "file": tree(file)], .object(answers))
        }
        XCTAssertEqual(count, recorded.count)

        for (name, input) in try matcherInputs() { cases.append(Case(name, input, try Self.answer(input))) }
        try check("matcher", "What one check does. `call` \"plan\": AutomationMatcher.plan on the file's rules, runs, links and queue, with the stacks of the items; \"release\": Stacks.release of the file's stackRuns; \"resume\": AutomationMatcher.resume of its waitingRuns; \"handler\": the event Handle with Agent takes. Left out of an input: budget 3, enabled, not paused, background runs on, no session working, every account read. An id the check makes up is \"new\". \"each kind\" (recorded on 0.14.1): for each kind of event, by bob or by me, one event a minute before now, alone: a line per result, then \"button\" when the handler takes it; \"menu\": the rules that fit the item; \"missed\": what CatchUp.missed starts when the head was seen two hours ago.",
                  cases)
    }

    /// The answer to one input, read from its stored form like the other side does.
    private static func answer(_ input: JSONValue) throws -> JSONValue {
        let now = try read([Date].self, [input["now"]!])[0]
        let accounts = try read([Account].self, input["accounts"] ?? []), items = try read([TrackedPR].self, input["items"] ?? []), events = try read([PREvent].self, input["events"] ?? [])
        let file = try read(AutomationFile.self, input["file"] ?? [:])
        let prs = Dictionary(uniqueKeysWithValues: items.map { ($0.id, $0) })
        let enabled = input["enabled"] != false, paused = input["paused"]?.flag ?? false
        func match(_ m: AutomationMatcher.Match, _ why: String? = nil) -> JSONValue {
            object(["rule": .string(m.automation.name), "item": .string(m.pr.id), "event": .string(m.event.id), "kind": .string(m.event.kind.rawValue), "why": why.map { .string($0) },
                    "also": m.also.isEmpty ? nil : .array(m.also.map { match($0) })])
        }
        func matches(_ list: [AutomationMatcher.Match]) -> JSONValue? { list.isEmpty ? nil : .array(list.map { match($0) }) }
        func dropped(_ list: [(WaitingRun, String)]) -> JSONValue? {
            list.isEmpty ? nil : .array(list.map { w, why in ["rule": .string(file.automations.first { $0.id == w.automationID }?.name ?? ""), "item": .string(w.event.prID), "why": .string(why)] })
        }
        switch input["call"]?.text {
        case "plan":
            let working = Set((input["working"]?.list ?? []).compactMap(\.text)), known = Set(file.queuedRuns.compactMap { $0.delay?.id })
            let p = AutomationMatcher.plan(events: events, prs: prs, automations: file.automations, runs: file.runs, settingsEnabled: enabled, paused: paused, accounts: accounts, now: now,
                                           sessions: file.sessions, background: input["background"] != false, queue: file.queuedRuns, budget: input["budget"]?.number ?? 3,
                                           stacked: Set(Stacks.keys(prs).keys), working: working.contains, refreshed: { _ in input["refreshed"] != false })
            let queued = p.queued.map { q -> JSONValue in
                guard case .object(var run) = tree(q), case .object(var delay)? = run["delay"] else { return tree(q) }
                if !known.contains(q.delay!.id) { delay["id"] = "new" }
                run["delay"] = .object(delay)
                return .object(run)
            }
            return object(["auto": matches(p.auto), "offers": matches(p.offers), "queued": queued.isEmpty ? nil : .array(queued), "limited": matches(p.limited),
                           "skipped": p.skipped.isEmpty ? nil : .array(p.skipped.map { match($0.0, $0.1) }), "failed": matches(p.failed), "headsUp": matches(p.headsUp)])
        case "release":
            let r = Stacks.release(held: file.stackRuns, prs: prs, automations: file.automations, runs: file.runs, settingsEnabled: enabled, paused: paused, accounts: accounts, now: now,
                                   sessions: file.sessions, count: input["budget"]?.number ?? 3)
            return object(["start": matches(r.start), "keep": r.keep.isEmpty ? nil : tree(r.keep), "dropped": dropped(r.dropped)])
        case "resume":
            let r = AutomationMatcher.resume(waiting: file.waitingRuns, prs: prs, automations: file.automations, runs: file.runs, settingsEnabled: enabled, paused: paused, accounts: accounts,
                                             now: now, sessions: file.sessions)
            return object(["start": matches(r.start), "keep": r.keep.isEmpty ? nil : tree(r.keep), "dropped": dropped(r.dropped)])
        default:
            return object(["event": file.handler.handlerEvent(in: events, on: items[0]).map { .string($0.id) }])
        }
    }

    private func matcherInputs() throws -> [(String, JSONValue)] {
        typealias V = VectorTests
        let dana = Account(id: id(1), login: "dana")
        func at(_ minutes: Double) -> Date { t0.addingTimeInterval(minutes * 60) }
        func ran(_ a: Automation, _ minutes: Double, _ event: String = "old", on pr: String = "PR_1", head: String = "a1", ok: Bool = true) -> RunRecord {
            RunRecord(automationID: a.id, prID: pr, eventID: event, at: at(minutes), ok: ok, detail: "", head: head)
        }
        func link(_ pr: TrackedPR, _ session: String = "s1", _ minutes: Double = 0) -> SessionLink {
            SessionLink(pr: pr.ref, agent: .claude, sessionID: session, cwd: "/tmp", setAt: at(minutes), source: "cli", by: "")
        }
        func reviewed(_ state: String, _ commit: String? = "a1", _ minutes: Double = 0) -> MyReview { MyReview(state: state, commitOID: commit, submittedAt: at(minutes)) }

        var result: [(String, JSONValue)] = []
        func add(_ name: String, _ call: String = "plan", at minutes: Double, _ items: [TrackedPR], _ rules: [Automation], _ events: [PREvent] = [], runs: [RunRecord] = [], links: [SessionLink] = [],
                 queue: [QueuedRun] = [], held: [WaitingRun] = [], limits: [String: Int]? = nil, handler: Automation? = nil, accounts: [Account]? = nil, _ more: [String: JSONValue] = [:]) {
            var file = AutomationFile()
            (file.automations, file.runs, file.sessions, file.queuedRuns, file.limits) = (rules, runs, links, queue, limits)
            if call == "release" { file.stackRuns = held } else { file.waitingRuns = held }
            guard case .object(var keys) = tree(file) else { return }
            keys = keys.filter { ["version", "automations", "runs", "sessions", "queuedRuns", "waitingRuns", "stackRuns", "limits"].contains($0.key) && $0.value != [] }
            keys["handler"] = handler.map { tree($0) }
            let input = object(["call": .string(call), "now": .string(iso(at(minutes))), "accounts": tree(accounts ?? [dana]), "items": tree(items), "events": events.isEmpty ? nil : tree(events), "file": .object(keys)])
            guard case .object(let all) = input else { return }
            result.append((name, .object(all.merging(more) { $1 })))
        }
        /// What `name` left in the queue, as the next check finds it.
        func queue(after name: String) throws -> [QueuedRun] {
            let output = try V.answer(result.first { $0.0 == name }!.1)
            return try (output["queued"]?.list ?? []).enumerated().map { n, run in
                guard case .object(var o) = run else { throw CancellationError() }
                if case .object(var delay)? = o["delay"], delay["id"] == "new" { delay["id"] = .string(id(901 + n).uuidString); o["delay"] = .object(delay) }
                return try read(QueuedRun.self, .object(o))
            }
        }
        let comment = V.event("IC_1", .comment, 1), theirs = V.pull("PR_1", 12), mine = V.pull("PR_1", 12) { $0.roles = [.author] }
        let auto = V.rule(101, "Auto", [.comment]), ask = V.rule(102, "Ask", [.comment], .ask)

        // Whose event, which item.
        add("own: a merge of mine starts a rule, a comment, a push and history do not", at: 2, [mine], [V.rule(101, "Merged", [.merged]), V.rule(102, "Comment", [.comment]), V.rule(103, "Push", [.newCommits]), V.rule(104, "Closed", [.closed])],
            [V.event("m", .merged, 1, by: "DANA", own: true), V.event("c", .comment, 1, by: "dana", own: true), V.event("p", .newCommits, 1, by: "dana", own: true), V.event("x", .closed, -60, by: "dana", own: true)])
        var bot = V.event("b", .comment, 1, by: "claude", own: true)
        bot.bot = true
        add("own: a silenced bot", at: 2, [theirs], [auto, ask], [bot])
        add("scope, repositories and people", at: 2, [theirs, V.pull("PR_2", 13) { ($0.roles, $0.repo) = ([.author], "Octo-Org/Legacy") }],
            [V.rule(101, "Mine", [.comment]) { $0.scope = .mine }, V.rule(102, "Others", [.comment]) { $0.scope = .others }, V.rule(103, "Owner", [.comment]) { $0.repos = [" OCTO-ORG/* "] },
             V.rule(104, "But legacy", [.comment]) { $0.repos = ["octo-org/*", "!octo-org/legacy"] }, V.rule(105, "Only not", [.comment]) { $0.repos = ["!octo-org/widgets"] }, V.rule(106, "Prefix", [.comment]) { $0.repos = ["octo/*"] },
             V.rule(107, "Alice", [.comment]) { $0.actors = ["ALICE"] }, V.rule(108, "Bob", [.comment]) { $0.actors = ["bob"] }, V.rule(109, "Off", [.comment]) { $0.enabled = false }],
            [comment, V.event("IC_2", .comment, on: "PR_2", 1)], ["budget": 100])
        add("hooks: their own item in any case of its name, not when expired", at: 2, [theirs, V.pull("D_1", 12) { $0.isDiscussion = true }],
            [V.rule(101, "Hook", [.comment]) { ($0.pr, $0.repos, $0.scope) = (PRRef(repo: "OCTO-ORG/Widgets", number: 12), ["other/*"], .mine) }, V.rule(102, "Expired", [.comment]) { ($0.pr, $0.expiresAt) = (PRRef(repo: "octo-org/widgets", number: 12), at(2)) },
             V.rule(103, "Other number", [.comment]) { $0.pr = PRRef(repo: "octo-org/widgets", number: 13) }, V.rule(104, "Discussion", [.comment], .ask) { $0.pr = PRRef(repo: "octo-org/widgets", number: 12, discussion: true) }],
            [comment, V.event("DC_1", .comment, on: "D_1", 1)])
        let states: [String?] = [nil, "DISMISSED", "COMMENTED", "CHANGES_REQUESTED", "APPROVED"]
        add("my review: every condition with every state", at: 2, states.enumerated().map { n, s in V.pull("PR_\(n)", 20 + n) { $0.myReview = s.map { reviewed($0) } } },
            [V.rule(101, "Any", [.comment], .ask)] + MyReviewCondition.allCases.enumerated().map { n, c in V.rule(102 + n, c.rawValue, [.comment], .ask) { $0.myReview = c } },
            states.indices.map { V.event("IC_\($0)", .comment, on: "PR_\($0)", 1) })
        add("my review: a push that dismissed my approval", at: 2, [V.pull("PR_1", 12, head: "b2") { $0.myReview = reviewed("DISMISSED") }], [V.rule(101, "Approved", [.newCommits]) { $0.myReview = .approved }], [V.event("head:b2", .newCommits, 1)])
        add("my review: the same push where a first review rule takes it", at: 2, [V.pull("PR_1", 12, head: "b2") { $0.myReview = reviewed("DISMISSED") }],
            [V.rule(101, "Approved", [.newCommits]) { $0.myReview = .approved }, V.rule(102, "First", [.newCommits]) { $0.myReview = .notReviewed }], [V.event("head:b2", .newCommits, 1)])
        add("gates: muted, dismissed, snoozed, snooze over", at: 2, [V.pull("PR_1", 1) { $0.muted = true }, V.pull("PR_2", 2) { $0.hidden = true }, V.pull("PR_3", 3) { $0.snoozedUntil = at(3) }, V.pull("PR_4", 4) { $0.snoozedUntil = at(2) }], [auto, ask],
            (1...4).map { V.event("IC_\($0)", .comment, on: "PR_\($0)", 1) })
        add("gates: the account is off, or gone", at: 2, [theirs, V.pull("PR_2", 13) { $0.accountID = id(9) }], [auto], [comment, V.event("IC_2", .comment, on: "PR_2", 1)], accounts: [{ var a = dana; a.enabled = false; return a }()])

        // The budget and the queue.
        let four = (1...4).map { V.pull("PR_\($0)", $0) }
        add("budget: the newest three start, the fourth waits", at: 2, four, [auto], (1...4).map { V.event("IC_\($0)", .comment, on: "PR_\($0)", Double($0) / 10) })
        add("budget: the one that waited goes first", at: 5, four, [auto], [V.event("IC_9", .comment, on: "PR_2", 4)], queue: try queue(after: "budget: the newest three start, the fourth waits"), ["budget": 1])
        add("budget: 0 counts as 1", at: 2, four, [auto], [V.event("IC_1", .comment, on: "PR_1", 1), V.event("IC_2", .comment, on: "PR_2", 1)], ["budget": 0])
        let waiting = [QueuedRun(automationID: auto.id, event: comment)]
        add("queue: paused keeps it", at: 2, [theirs], [auto], [comment], queue: waiting, ["paused": true])
        add("queue: automations off keeps it", at: 2, [theirs], [auto], [comment], queue: waiting, ["enabled": false])
        add("queue: the rule asks now", at: 2, [theirs], [{ var a = auto; a.mode = .ask; return a }(), ask], queue: waiting)
        add("queue: the rule is off, the item gone, or it ran", at: 60, [theirs, V.pull("PR_2", 13)], [auto, V.rule(103, "Off", [.comment]) { $0.enabled = false }], runs: [ran(auto, 1, "IC_1")],
            queue: waiting + [QueuedRun(automationID: id(103), event: comment), QueuedRun(automationID: auto.id, event: V.event("IC_7", .comment, on: "PR_7", 1))])

        // The time between two runs.
        let review = V.rule(101, "Review", [.newCommits, .reviewRequested, .comment]), b2 = V.pull("PR_1", 12, head: "b2")
        add("cooldown: a push waits it out", at: 5, [b2], [review], [V.event("head:b2", .newCommits, 5)], runs: [ran(review, 0)])
        add("cooldown: not over yet", at: 9.9, [b2], [review], runs: [ran(review, 0)], queue: try queue(after: "cooldown: a push waits it out"))
        add("cooldown: over", at: 10, [b2], [review], runs: [ran(review, 0)], queue: try queue(after: "cooldown: a push waits it out"))
        add("cooldown: a newer push takes the place", at: 6, [V.pull("PR_1", 12, head: "c3")], [review], [V.event("head:c3", .newCommits, 6), V.event("IC_0", .comment, 4)], runs: [ran(review, 0)], queue: try queue(after: "cooldown: a push waits it out"))
        add("cooldown: closed meanwhile", at: 11, [V.pull("PR_1", 12, head: "b2") { $0.state = .closed }], [review], runs: [ran(review, 0)], queue: try queue(after: "cooldown: a push waits it out"))
        add("cooldown: a run by hand covered the commit", at: 11, [b2], [review], runs: [ran(review, 0), ran(review, 6, "manual:x", head: "b2")], queue: try queue(after: "cooldown: a push waits it out"))
        add("cooldown: a request for the commit that just ran, a comment from before and one from after", at: 3, [theirs, V.pull("PR_2", 13)], [review],
            [V.event("rr", .reviewRequested, 2), V.event("IC_1", .comment, on: "PR_2", -1)], runs: [ran(review, 0), ran(review, 0, on: "PR_2")])
        add("cooldown: another account of mine", at: 4, [theirs], [review], [V.event("IC_9", .comment, 4, by: "Dana-At-Work")], runs: [ran(review, 0)], accounts: [dana, Account(id: id(2), login: "dana-at-work")])
        add("cooldown: a working session gets the push at once", at: 2, [b2], [{ var a = review; a.sessionID = Automation.linkedSession; return a }()], [V.event("head:b2", .newCommits, 2)], runs: [ran(review, 0)], links: [link(b2)], ["working": ["s1"]])
        add("cooldown: a rule that asks offers at once", at: 2, [theirs], [ask], [comment], runs: [ran(ask, 0)])
        add("cooldown: a rule's own minutes and the file's", at: 5, [theirs], [V.rule(101, "Own", [.comment]) { $0.setOwn(.minutesBetweenRuns, 2) }, V.rule(102, "File", [.comment])], [V.event("IC_5", .comment, 5)],
            runs: [ran(V.rule(101, "", []), 0), ran(V.rule(102, "", []), 0)], limits: ["minutesBetweenRuns": 25])
        add("a push after a run: offered on mine, started on others'", at: 60, [V.pull("PR_1", 12, head: "b2") { $0.roles = [.author] }, V.pull("PR_2", 13, head: "b2")], [review],
            [V.event("p1", .newCommits, 60), V.event("p2", .newCommits, on: "PR_2", 60)], runs: [ran(review, 0), ran(review, 0, on: "PR_2")])

        // The other limits.
        func many(_ a: Automation, _ n: Int, ok: Bool = true, head: String = "a1") -> [RunRecord] { (0..<n).map { ran(a, Double($0), "r\($0)", head: head, ok: ok) } }
        let late = V.event("IC_9", .comment, 600)
        add("limits: runs per pull request, the built-in 10", at: 600, [theirs], [auto], [late], runs: many(auto, 10))
        add("limits: runs per pull request, a changed default and an own number", at: 600, [theirs], [auto, V.rule(103, "Own", [.comment]) { $0.maxRunsPerPR = 6 }, V.rule(104, "None", [.comment]) { $0.maxRunsPerPR = Limit.none }], [late],
            runs: many(auto, 4) + many(V.rule(103, "", []), 5) + many(V.rule(104, "", []), 12), limits: ["maxRunsPerPR": 4])
        add("limits: a used-up hook is no news", at: 600, [theirs], [V.rule(101, "Hook", [.comment]) { ($0.pr, $0.maxRunsPerPR) = (theirs.ref, 1) }], [late], runs: many(auto, 1))
        add("limits: three failed starts stop it", at: 600, [theirs], [auto], [late], runs: many(auto, 3, ok: false))
        add("limits: a new commit gets new tries", at: 600, [b2], [auto], [late], runs: many(auto, 3, ok: false))
        add("limits: a failed run does not use up its event", at: 600, [theirs], [auto], [late], runs: [ran(auto, 1, "IC_9", ok: false)])
        add("limits: one failure is allowed, and numbers out of range", at: 600, [theirs], [V.rule(101, "One", [.comment]) { $0.limits = ["failedStarts": 1] }, V.rule(102, "Low", [.comment]) { $0.limits = ["failedStarts": -4] }, V.rule(103, "High", [.comment]) { $0.limits = ["minutesBetweenRuns": 99_999] }],
            [late], runs: many(auto, 1, ok: false) + many(ask, 1, ok: false) + many(V.rule(103, "", []), 1))

        // Wait before starting.
        let slow = V.rule(101, "Slow", [.reviewRequested, .readyForReview]) { ($0.delayMinutes, $0.scope) = (120, .others) }
        add("delay: the clock starts at the first event", at: 30, [theirs], [slow], [V.event("ready", .readyForReview, 20), V.event("rr", .reviewRequested, 10)])
        let delayed = try queue(after: "delay: the clock starts at the first event")
        add("delay: a newer event joins", at: 60, [b2], [slow], [V.event("rr2", .reviewRequested, 59)], queue: delayed)
        add("delay: not over", at: 129, [theirs], [slow], queue: delayed)
        add("delay: over, with this check's newest event", at: 130, [theirs], [slow], [V.event("rr3", .reviewRequested, 129)], queue: delayed)
        add("delay: over, but GitHub was not read", at: 130, [theirs], [slow], queue: delayed, ["refreshed": false])
        add("delay: a snooze that ends later", at: 130, [V.pull("PR_1", 12) { $0.snoozedUntil = at(200) }], [slow], queue: delayed)
        add("delay: a clock ahead of ours", at: 30, [theirs], [slow], [V.event("rr", .reviewRequested, 45)])
        add("delay: longer ago than the delay", at: 300, [theirs], [slow], [V.event("rr", .reviewRequested, 10)])
        add("delay: a hook and a rule that asks do not wait", at: 1, [theirs], [V.rule(101, "Hook", [.reviewRequested]) { ($0.delayMinutes, $0.pr) = (120, theirs.ref) }, V.rule(102, "Ask", [.reviewRequested], .ask) { $0.delayMinutes = 120 }], [V.event("rr", .reviewRequested, 0)])
        let quick = V.rule(101, "Quick", [.newCommits]) { $0.delayMinutes = 5 }
        add("delay: shorter than the cooldown", at: 6, [b2], [quick], runs: [ran(quick, 0)], queue: [QueuedRun(automationID: quick.id, event: V.event("head:b2", .newCommits, 1), delay: { var d = QueuedRun.Delay(since: at(1), rule: "Quick", item: b2.ref); d.id = id(901); return d }())])
        // Each reason not to start one that waited.
        let kinds: [(EventKind, (inout TrackedPR) -> Void)] = [
            (.reviewRequested, { ($0.state, $0.closedAt) = (.merged, at(50)) }), (.reviewRequested, { $0.myReview = reviewed("APPROVED", "a1", 40) }), (.reviewRequested, { $0.roles = [.reviewer] }),
            (.reviewRequested, { $0.muted = true }), (.reviewRequested, { $0.hidden = true }), (.readyForReview, { $0.isDraft = true }), (.ciFailed, { $0.ci = .success }), (.ciPassed, { $0.ci = .pending }),
            (.newCommits, { $0.myReview = reviewed("COMMENTED") }), (.comment, { $0.repo = "other/widgets" }), (.merged, { _ in }), (.comment, { ($0.state, $0.closedAt) = (.closed, at(-5)) }),
        ]
        let every = V.rule(101, "Every", Set(kinds.map(\.0))) { ($0.delayMinutes, $0.repos) = (120, ["octo-org/*"]) }
        func held(_ n: Int, _ kind: EventKind) -> QueuedRun {
            var delay = QueuedRun.Delay(since: t0, rule: "Every", item: PRRef(repo: "octo-org/widgets", number: 20 + n))
            delay.id = id(901 + n)
            return QueuedRun(automationID: every.id, event: V.event("e\(n)", kind, on: "PR_\(n)", 0), delay: delay)
        }
        add("delay: each reason not to start", at: 121, kinds.enumerated().map { n, k in V.pull("PR_\(n)", 20 + n, k.1) }, [every], queue: kinds.enumerated().map { held($0, $1.0) } + [held(99, .comment)], ["budget": 100])

        // Stacks.
        func stack(_ n: Int, _ name: String = "S", _ change: (Int, inout TrackedPR) -> Void = { _, _ in }) -> [TrackedPR] {
            (1...n).map { i in V.pull("\(name)\(i)", 100 + i, head: "b\(i)") { ($0.headRef, $0.baseRef, $0.defaultBranch) = ("\(name)-\(i)", i == 1 ? "main" : "\(name)-\(i - 1)", "main"); change(i, &$0) } }
        }
        func pushes(_ prs: [TrackedPR], _ minutes: Double) -> [PREvent] { prs.map { V.event("head:\($0.id)", .newCommits, on: $0.id, minutes) } }
        func holding(_ prs: [TrackedPR], _ rule: (Int) -> Automation, pushed: Double = 0, since: Double = 0) -> [WaitingRun] {
            zip(prs.indices, pushes(prs, pushed)).map { WaitingRun(automationID: rule($0).id, event: $1, sessionID: "", since: at(since)) }
        }
        let push = V.rule(101, "Push", [.newCommits]), other = V.rule(102, "Other", [.newCommits, .reviewRequested])
        add("stack: takes nothing from the budget", at: 1, stack(3) + [V.pull("PR_1", 12)], [push], pushes(stack(3) + [V.pull("PR_1", 12)], 1), ["budget": 1])
        add("stack: a branch from the default one, another author and a closed one are no stack", at: 1,
            [V.pull("A", 1) { ($0.headRef, $0.baseRef, $0.defaultBranch) = ("main", "stable", "main") }, V.pull("B", 2) { ($0.headRef, $0.baseRef, $0.defaultBranch) = ("x", "main", "main") },
             V.pull("C", 3) { ($0.headRef, $0.baseRef, $0.defaultBranch, $0.authorLogin) = ("y", "x", "main", "bob") }, V.pull("D", 4) { ($0.headRef, $0.baseRef, $0.defaultBranch, $0.state) = ("z", "x", "main", .closed) }],
            [push], pushes(["A", "B", "C"].map { V.pull($0, 1) }, 1), ["budget": 1])
        add("stack: not quiet yet", "release", at: 2.9, stack(3), [push], held: holding(stack(3), { _ in push }))
        add("stack: quiet, one run from the bottom up", "release", at: 3, stack(3).reversed(), [push], held: holding(stack(3).reversed(), { _ in push }))
        add("stack: never quiet, the longest wait is over", "release", at: 15, stack(2), [push], held: holding(stack(2), { _ in push }, pushed: 14))
        add("stack: the longer quiet time of two rules counts", "release", at: 8, stack(2), [push, V.rule(102, "Calm", [.newCommits]) { $0.setOwn(.stackQuietMinutes, 9) }], held: holding(stack(2), { $0 == 0 ? push : other }))
        add("stack: a run minutes ago", "release", at: 5, stack(2), [push], runs: [ran(push, 0, on: "S1")], held: holding(stack(2), { _ in push }))
        add("stack: the session with most of it", "release", at: 5, stack(5), [push, other], links: stack(5).enumerated().map { link($1, $0 < 2 ? "low" : "most", Double($0)) }, held: holding(stack(5), { $0 < 2 ? push : other }))
        add("stack: another rule's run is part of it", "release", at: 5, stack(2), [push, other], held: holding(stack(2), { _ in push }) + holding(Array(stack(2).prefix(1)), { _ in other }, pushed: -1))
        add("stack: two stacks, one may start", "release", at: 5, stack(2) + stack(2, "T"), [push], held: holding(stack(2) + stack(2, "T"), { _ in push }), ["budget": 1])
        let together = stack(2).enumerated().map { n, pr -> QueuedRun in
            var delay = QueuedRun.Delay(since: at(Double(n) * 5), rule: "Slow", item: pr.ref)
            delay.id = id(901 + n)
            return QueuedRun(automationID: id(101), event: V.event("p\(n)", .newCommits, on: pr.id, 0), delay: delay)
        }
        for minutes in [121.0, 125] { add("stack: due with a delay 5 minutes apart, at minute \(Int(minutes))", at: minutes, stack(2), [V.rule(101, "Slow", [.newCommits]) { $0.delayMinutes = 120 }], queue: together) }

        // The first review.
        let first = V.rule(101, "First", [.reviewRequested, .readyForReview]) { ($0.myReview, $0.scope) = (.notReviewed, .others) }
        let after = V.rule(102, "After", [.newCommits, .reviewRequested, .comment]) { ($0.myReview, $0.sessionID) = (.notApproved, Automation.linkedSession) }
        let approved = V.rule(103, "Approved", [.newCommits]) { ($0.myReview, $0.sessionID) = (.approved, Automation.linkedSession) }
        let rules = [first, after, approved], began = [ran(first, 0, "rr")]
        add("first review: a push waits and is told", at: 12, [b2], rules, [V.event("head:b2", .newCommits, 12)], runs: began)
        let push2 = try queue(after: "first review: a push waits and is told")
        add("first review: a comment is only told", at: 15, [theirs], rules, [V.event("IC_1", .comment, 15)], runs: began)
        add("first review: posted, the re-review starts", at: 25, [V.pull("PR_1", 12, head: "b2") { $0.myReview = reviewed("COMMENTED", "a1", 20) }], rules, runs: began, queue: push2)
        add("first review: approved, the rule for that starts", at: 25, [V.pull("PR_1", 12, head: "b2") { $0.myReview = reviewed("APPROVED", "a1", 20) }], rules, runs: began, queue: push2)
        add("first review: it covers the newest commit", at: 25, [V.pull("PR_1", 12, head: "b2") { $0.myReview = reviewed("COMMENTED", "b2", 20) }], rules, runs: began, queue: push2)
        add("first review: nothing posted, 30 minutes after the last word", at: 41, [b2], rules, runs: began, queue: push2)
        add("first review: nothing posted, it runs again", at: 42, [b2], rules, runs: began, queue: push2)
        add("first review: a draft, a merge, a day", at: 1440, [V.pull("PR_1", 12, head: "b2") { $0.isDraft = true }, V.pull("PR_2", 13) { $0.state = .merged }, V.pull("PR_3", 14)], rules, runs: began,
            queue: push2 + ["PR_2", "PR_3"].map { QueuedRun(automationID: first.id, event: V.event("head:x", .newCommits, on: $0, 12), firstReview: t0) })
        add("first review: a stack waits for all of its first reviews", at: 25, stack(2, "S") { i, pr in pr.myReview = i == 1 ? reviewed("COMMENTED", "a1", 20) : nil }, rules, runs: ["S1", "S2"].map { ran(first, 0, "rr", on: $0) },
            queue: ["S1", "S2"].map { n in var q = QueuedRun(automationID: first.id, event: V.event("head:\(n)", .newCommits, on: n, 12), firstReview: t0); q.headsUp = at(12); return q })

        // Linked sessions.
        add("linked: nothing without a link, except after a review of mine", at: 2, [V.pull("PR_1", 12, head: "b2") { $0.myReview = reviewed("COMMENTED") }], [after, V.rule(104, "Linked", [.newCommits]) { $0.sessionID = Automation.linkedSession }], [V.event("head:b2", .newCommits, 1)])
        add("linked: with a link", at: 2, [theirs], [V.rule(104, "Linked", [.comment]) { $0.sessionID = Automation.linkedSession }], [comment], links: [link(theirs)])
        let linked = V.rule(104, "Linked", [.comment]) { $0.sessionID = Automation.linkedSession }
        func wait(_ a: Automation, _ pr: String = "PR_1", since: Double = 2, _ event: String = "IC_1") -> WaitingRun { WaitingRun(automationID: a.id, event: V.event(event, .comment, on: pr, 1), sessionID: "s1", since: at(since)) }
        add("waiting: starts, waits out the cooldown, or is dropped with why", "resume", at: 60, [theirs, V.pull("PR_2", 13), V.pull("PR_3", 14), V.pull("PR_4", 15) { $0.muted = true }, V.pull("PR_5", 16)], [auto, linked],
            runs: [ran(auto, 55, "x", on: "PR_2"), ran(auto, 30, "y", on: "PR_3")], held: [wait(auto), wait(auto, "PR_2", since: 58), wait(auto, "PR_3"), wait(auto, "PR_4"), wait(linked, "PR_5"), wait(auto, "PR_5", since: -1380)])

        // Watched pull requests, issues and discussions.
        let watched = V.pull("PR_W", 90) { ($0.roles, $0.foundByList) = ([], true) }, issue = V.pull("I_1", 43) { ($0.isIssue, $0.watched, $0.roles) = (true, true, []) }, discussion = V.pull("D_1", 43) { ($0.isDiscussion, $0.roles) = (true, []) }
        let targets = [V.rule(101, "As it comes", [.comment]), V.rule(102, "Watched", [.comment]) { $0.appliesTo = [.watched] }, V.rule(103, "Discussions", [.comment]) { $0.appliesTo = [.discussions] }, V.rule(104, "Involved and issues", [.comment], .ask) { $0.appliesTo = [.involved, .issues] },
                       V.rule(105, "Nothing", [.comment]) { $0.appliesTo = [] }, V.rule(106, "Hook on the watched one", [.comment], .ask) { $0.pr = watched.ref }, V.rule(107, "Hook on issue 43", [.comment], .ask) { $0.pr = issue.ref }]
        add("targets: a watched pull request, an issue, a discussion and one that involves me", at: 2, [watched, issue, discussion, theirs], targets, ["PR_W", "I_1", "D_1", "PR_1"].map { V.event("IC_\($0)", .comment, on: $0, 1) }, ["budget": 100])

        // Background rules.
        let background = [V.rule(101, "Review", [.newCommits]) { $0.background = .review }, V.rule(102, "Triage", [.comment]) { $0.background = .triage }, V.rule(103, "Summarize", [.comment], .ask) { $0.background = .summarize }]
        add("background: what fits, what does not and why", at: 2, [theirs, V.pull("PR_2", 13) { $0.roles = [.author] }, V.pull("PR_3", 14) { $0.isDraft = true }, issue], background,
            [V.event("p1", .newCommits, 1), V.event("p2", .newCommits, on: "PR_2", 1), V.event("p3", .newCommits, on: "PR_3", 1), V.event("c1", .comment, on: "I_1", 1), V.event("c2", .comment, on: "PR_2", 1)])
        add("background: off", at: 2, [theirs], background, [V.event("p1", .newCommits, 1)], ["background": false])
        var done = RunRecord.background(.review, pr: theirs, rule: background[0], eventID: "p0", runID: "run-0001", at: at(-600))
        done.status = .done
        add("background: done at this commit", at: 2, [theirs], background, [V.event("p1", .newCommits, 1)], runs: [done])

        // Handle with Agent.
        var handler = Automation.defaultHandler()
        handler.prompt = "p"
        let shown = [V.event("a", .comment, 0), V.event("b", .ciFailed, 1), V.event("c", .merged, 2)]
        add("handler: the last event of its kinds", "handler", at: 2, [theirs], [], shown, handler: handler)
        add("handler: a review reminder follows review requests", "handler", at: 2, [theirs], [], [V.event("r", .reviewReminder, 0)], handler: handler)
        add("handler: nothing it takes", "handler", at: 2, [theirs], [], [V.event("c", .ciPassed, 2)], handler: handler)
        add("handler: not on a discussion", "handler", at: 2, [discussion], [], shown, handler: handler)
        add("handler: not on a pull request I only watch", "handler", at: 2, [watched], [], [V.event("o", .pullOpened, 0)], handler: handler)
        (handler.kinds, handler.appliesTo) = ([], [.watched, .discussions])
        add("handler: every kind", "handler", at: 2, [discussion], [], shown, handler: handler)
        add("handler: a watched pull request, once it applies to them", "handler", at: 2, [watched], [], [V.event("o", .pullOpened, 0)], handler: handler)
        return result
    }

    // MARK: Text

    func testTextRules() throws {
        let family = "👨‍👩‍👧‍👦", accent = "e\u{301}", long = String(repeating: family, count: 130)
        var cases: [Case] = []
        func add(_ rule: String, _ inputs: [(String, JSONValue)], _ answer: (JSONValue) -> JSONValue) {
            for (name, input) in inputs { cases.append(Case("\(rule): \(name)", input, answer(input))) }
        }
        func texts(_ list: [(String, String)]) -> [(String, JSONValue)] { list.map { ($0, ["text": .string($1)]) } }

        let odd = [("plain", "Add widget cache"), ("empty", ""), ("line ends", "a\r\nb\nc\rd"), ("other line ends", "a\u{2028}b\u{2029}c\u{85}d\u{B}e\u{C}f"), ("tabs and controls", "\ta\u{0}b\u{1B}[31mc\u{7F}d\u{9F} "),
                   ("spaces around", " \u{A0}\u{3000} a  b \u{2009}"), ("zero-width", "\u{200B}a\u{200B}b\u{200C}\u{200D}\u{2060}\u{FEFF}c\u{200B}"), ("text direction", "abc\u{202E}def\u{202C}\u{2066}x\u{2069}\u{200F}"),
                   ("soft hyphen, fillers and tags", "a\u{AD}b\u{3164}c\u{115F}d\u{E0041}\u{E0062}e\u{34F}f\u{180E}g"), ("Hebrew", "תיקון שָׁלוֹם 12"), ("family", family + "!"), ("variation selector and flag of England", "❤️ 🏴\u{E0067}\u{E0062}\u{E0065}\u{E006E}\u{E0067}\u{E007F} 🇮🇱 👍🏽"),
                   ("composed and decomposed", "\u{E9} \(accent)"), ("marks", "a\u{301}\u{302}\u{303} क्षि ക്ഷ"), ("only invisible", "\u{200B}\u{202E}\u{FEFF}")]
        add("clean", texts(odd).map { ($0, object(["text": $1["text"] ?? "", "max": 200])) }
            + [("cut at people", long, 120), ("cut inside a pair of marks", String(repeating: accent, count: 12), 10), ("cut to nothing", "abc", 0), ("cut after the trim", "  abcdef  ", 4), ("a space at the cut stays", "abc def", 4),
               ("Indic letters count as people see them", String(repeating: "क्ष", count: 8), 5), ("two line ends are two spaces", "a\r\n\r\nb", 4)].map { ($0, ["text": .string($1), "max": .int($2)]) }) {
            .string(PromptTemplate.clean($0["text"]!.text!, max: $0["max"]!.number!))
        }
        add("draft clean", texts(odd)) { .string(BackgroundPlanner.clean($0["text"]!.text!)) }
        let values: JSONValue = ["repo": "octo-org/widgets", "title": "{repo} $1 \\0 {title}", "a_b": "x", "empty": ""]
        add("render", texts([("words", "{repo} #{a_b}"), ("a value is not read again", "{title}"), ("unknown and stray", "{unknown} {} { repo } {repo {{repo}} {Repo} {repo2} {repo-x}"), ("empty", "[{empty}]"), ("a mark after the bracket", "{repo}\u{301} {repo}"),
                             ("zero-width inside", "{re\u{200B}po} {repo}\u{200B}"), ("line ends", "{repo}\r\n{repo}\u{2028}{a_b}"), ("nothing to fill", "plain"), ("next to people", "\(family){repo}\(family)")]).map { ($0, object(["text": $1["text"] ?? "", "values": values])) }) { input in
            guard case .object(let v)? = input["values"] else { return .null }
            return .string(PromptTemplate.render(input["text"]!.text!, v.compactMapValues(\.text)))
        }

        let ids = [("a session", "0f3c1234-0000-4000-8000-000000000001"), ("dots and underscores", "my.thread_1-a"), ("empty", ""), ("a line end after it", "abc\n"), ("a space", "a b"), ("128 letters", String(repeating: "a", count: 128)),
                   ("129 letters", String(repeating: "a", count: 129)), ("an option", "--resume"), ("other digits", "١٢٣"), ("an accent", "caf\u{E9}"), ("a mark", "a\u{301}"), ("capitals", "ABC"), ("32 letters", String(repeating: "a", count: 32)),
                   ("33 letters", String(repeating: "a", count: 33)), ("an event", "pp-0123456789ab"), ("an event again", "pp-0123456789ab-2"), ("an event with a capital", "pp-0123456789aB"), ("an event, attempt 10", "pp-0123456789ab-10"), ("a run", "0f3c1234-aaaa"), ("a path", "../../x/yyyyy")]
        add("ids", texts(ids)) { input in
            let id = input["text"]!.text!
            return ["session": .bool(LaunchPlanner.isValidSessionID(id)), "target": .bool(LaunchTarget.isValidID(id)), "event": .bool(Live.isValidID(id)), "run": .bool(BackgroundDraft.url(runID: id, runsDir: self.work) != nil)]
        }
        add("repository", texts([("plain", "octo-org/widgets"), ("dots", "Octo.Org/.github_x"), ("one part", "widgets"), ("three parts", "a/b/c"), ("empty owner", "/b"), ("empty name", "a/"), ("a space", "a/b c"), ("a line end after it", "a/b\n"),
                                 ("CRLF after it", "a/b\r\n"), ("an accent", "a/caf\u{E9}"), ("a mark on the slash", "a/\u{301}b"), ("Hebrew", "א/ב"), ("dots only", "../.."), ("empty", "")])) {
            .bool(LaunchPlanner.isValidRepo($0["text"]!.text!))
        }
        add("reference", texts([("pull request", "https://github.com/octo-org/widgets/pull/12"), ("its files", "https://github.com/octo-org/widgets/pull/12/files?w=1#diff"), ("issue", " https://github.com/octo-org/widgets/issues/12 "), ("discussion", "https://github.com/octo-org/widgets/discussions/43"),
                                ("an organization's discussion", "https://github.com/orgs/octo-org/discussions/43"), ("short", "octo-org/widgets#12"), ("short, spaces", "\t octo-org/widgets#12 "), ("a plus", "octo-org/widgets#+5"), ("zero", "octo-org/widgets#0"), ("negative", "octo-org/widgets#-1"),
                                ("a space before the number", "octo-org/widgets# 12"), ("a comment after it", "https://github.com/octo-org/widgets/pull/12#issuecomment-1"), ("another host, capitals", "HTTPS://ghe.example.org/Octo-Org/Widgets/pull/7"), ("no scheme", "github.com/octo-org/widgets/pull/12"),
                                ("other digits", "octo-org/widgets#١٢"), ("a list", "https://github.com/octo-org/widgets/pulls"), ("a commit", "https://github.com/octo-org/widgets/commit/12"), ("too large", "octo-org/widgets#99999999999999999999"), ("two marks", "octo-org/widgets#1#2"),
                                ("a line end after it", "octo-org/widgets#12\n"), ("empty", "")])) {
            AutomationCLI.parseRef($0["text"]!.text!).map { ref in ["ref": tree(ref), "text": .string(ref.text), "words": .string(ref.words)] } ?? .null
        }
        add("remote", texts([("ssh", "git@github.com:Octo-Org/Widgets.git"), ("an ssh alias", "github-work:octo-org/widgets"), ("https", "https://github.com/octo-org/widgets"), ("https, both ends", " https://github.com/octo-org/widgets.git// "), ("ssh address", "ssh://git@ghe.example.org:22/octo-org/widgets.git"),
                             ("a slash after .git", "https://github.com/octo-org/widgets.git/"), (".git twice", "https://github.com/octo-org/widgets.git.git"), ("a folder", "/srv/git/widgets.git"), ("a Windows folder", #"C:\git\widgets.git"#), ("one part", "widgets"), ("a space in the name", "https://example.org/a/b c"), ("empty", "")])) {
            RepoIndex.key(remoteURL: $0["text"]!.text!).map { .string($0) } ?? .null
        }

        let mentions: [(String, String, String)] = [("alone", "@dana", "dana"), ("any case", "hi @DaNa!", "dana"), ("a longer login", "@dana-b @dana_b @danab", "dana"), ("an address", "me@dana.org", "dana"), ("after a line end", "a\r\n@dana\u{2028}", "dana"), ("after a Hebrew letter", "א@dana ב", "dana"),
                                                    ("a dot after it", "@dana.", "dana"), ("two at signs", "@@dana", "dana"), ("a login with brackets", "@helper[bot] hi", "helper[bot]"), ("a mark after it", "@dana\u{301}", "dana"), ("a dotted capital I", "@D\u{130}NA @dına", "dina"), ("a team", "@octo-org/dana", "dana"),
                                                    ("a long s", "@\u{17F}am", "sam"), ("nobody", "", "dana")]
        add("mentions", mentions.map { ($0, ["text": .string($1), "login": .string($2)]) }) { .bool(EventEngine.mentions($0["text"]!.text!, $0["login"]!.text!)) }
        add("first line", texts(odd + [("empty lines first", "\r\n \t\n\u{200B}\n  second \nthird"), ("121 people", long), ("exactly 120", String(repeating: "a", count: 120)), ("spaces at the cut", String(repeating: "ab ", count: 50)), ("a zero-width no-break space", "\u{FEFF}\nx")])) {
            .string(EventEngine.firstLine($0["text"]!.text!))
        }

        let markdown = [("links and images", "See [the docs](https://example.org/a(b)) ![shot](x.png) and [a] (b)"), ("HTML", "<details><summary>More</summary>a<br/>b</details> Array<String> <!-- x\r\ny --> <DIV>c</DIV>"), ("code", "```swift\nlet a = 1\n```\nUse `foo()` and ``bar``"),
                        ("fences with CRLF", "```\r\na\r\n```\r\nb"), ("headers, quotes and rules", "# Title\n> quote\n>> twice\n---\n * * *\n#hash\n####### seven"), ("the same with CRLF", "# Title\r\n> quote\r\n---\r\ntext"), ("the same with other line ends", "# Title\u{2028}> quote\u{85}---\u{2029}# end"),
                        ("bold and italics", "**bold** __too__ *it* _is_ 2**3"), ("a bot's job link", "**Done** —— [View job](https://example.org) · next"), ("a task list", "- [x] one\n- [ ] two"), ("Hebrew and emoji", "## \(family) שלום **עולם**"), ("a comment that never ends", "<!-- a\nb"), ("nothing but marks", "**\n---\n```")]
        add("pop-up plain", texts(markdown + odd)) { .string(PopupText.clean($0["text"]!.text!)) }
        let excerpts: [(String, String, String?)] = [("one paragraph", "Hi **there**", nil), ("joined", "a\n\nb\r\nc", nil), ("400", String(repeating: "a", count: 400), nil), ("401", String(repeating: "a", count: 401), nil), ("401 people", String(repeating: family, count: 401), nil),
                                                     ("my name first", "bot finished @dana's task\nother\n@dana please look", "dana"), ("my name in the first", "@dana look\nother", "dana"), ("no name", "a\nb", "dana"), ("nothing left", "---\n<br>", nil), ("CRLF is one character", String(repeating: "ab\r\n", count: 150), nil)]
        add("excerpt", excerpts.map { ($0, object(["text": .string($1), "me": $2.map { .string($0) }])) }) { PopupText.excerpt($0["text"]!.text!, me: $0["me"]?.text).map { .string($0) } ?? .null }

        let watch: [(String, String, Bool)] = [("a list", "Octo-Org/widgets, octo-org/*  foo", true), ("no wildcards", "octo-org/widgets,octo-org/*", false), ("twice", "a/b,A/B a/b", true), ("line ends and other spaces", "a/b\r\nc/d\u{2028}e/f\u{A0}g/h\u{85}i/j", true), ("zero-width", "a/b\u{200B}c/d", true),
                                               ("bad ones", "a/b/c, /x, x/, */*, a/**, https://github.com/a/b", true), ("more than 20", (1...22).map { "o/r\($0)" }.joined(separator: ","), true), ("empty", " , ", true), ("an accent", "caf\u{E9}/x cafe\u{301}/y", true)]
        add("watch list", watch.map { ($0, ["text": .string($1), "wildcards": .bool($2)]) }) {
            let r = IssueWatch.parse($0["text"]!.text!, wildcards: $0["wildcards"]!.flag)
            return ["patterns": .array(r.patterns.map { .string($0) }), "rejected": .array(r.rejected.map { .string($0) })]
        }
        try check("text-rules", "Small rules on texts, the rule before the colon. clean: PromptTemplate.clean(text, max). draft clean: BackgroundPlanner.clean. render: PromptTemplate.render. ids: whether it may be a session, an Open With target, a live event, a background run. repository: LaunchPlanner.isValidRepo. reference: AutomationCLI.parseRef. remote: RepoIndex.key. mentions, first line: EventEngine. pop-up plain, excerpt: PopupText. watch list: IssueWatch.parse. null: no answer.",
                  cases)
    }

    // MARK: Prompts

    func testPrompts() throws {
        var cases: [Case] = []
        for (n, (name, input)) in promptInputs().enumerated() {
            let folder = work.appendingPathComponent("\(n)")
            try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
            let real = try replacing(input, "<work>", with: folder.path)
            for entry in real["index"]?.list ?? [] { try FileManager.default.createDirectory(atPath: entry["path"]!.text!, withIntermediateDirectories: true) }
            var answer: JSONValue
            do { answer = try prompt(real, work: folder) } catch { answer = ["error": .string(error.localizedDescription)] }
            answer = try replacing(answer, folder.path, with: "<work>")
            cases.append(Case(name, input, answer, machine: namesTheMac(answer)))
        }
        try check("prompts", "What an agent is told. `call` \"launch\": LaunchPlanner.plan (its prompt, folder, title and where the code was found) as the app calls it: without a `scenario` it is the one of the event and the item. \"background\": BackgroundPlanner.plan with the file's task. \"stack\": Stacks.promptText. \"new session\": Automation.promptForNewSession. \"delivery\": the id and the line of a record; \"heads-up\": Delivery.headsUp and its id. <work> is a new, empty folder for each case, in which the folders of `index` are made first. `machine`: the prompt names the Mac.",
                  cases)
    }

    private func prompt(_ i: JSONValue, work: URL) throws -> JSONValue {
        func item() throws -> TrackedPR { try read(TrackedPR.self, i["item"]!) }
        func event() throws -> PREvent? { try i["event"].map { try read(PREvent.self, $0) } }
        let index = RepoIndex(entries: (i["index"]?.list ?? []).map { e in
            RepoEntry(path: e["path"]!.text!, main: e["main"]?.text ?? e["path"]!.text!, branch: e["branch"]?.text, keys: ["octo-org/widgets"], root: work.path)
        }, roots: [work.path], scannedAt: t0)
        switch i["call"]?.text {
        case "launch":
            var folders = RepoFolders()
            (folders.roots, folders.fallback) = ([work.path], work.path)
            let pr = try item(), event = try event()
            let takeOver = i["takeOver"].map { t -> TakeOver in
                guard case .object(let v)? = t["values"] else { return TakeOver(note: "", values: [:]) }
                return TakeOver(note: t["note"]?.text ?? Scenario.takeOver, values: v.compactMapValues(\.text))
            }
            let plan = try LaunchPlanner.plan(read(Automation.self, i["rule"]!), pr: pr, event: event, account: "dana", runID: "run", runsDir: work.appendingPathComponent("runs"), home: work.path,
                                              newSessionID: i["newSessionID"]?.text, folders: folders, index: index, prompt: i["prompt"] != false,
                                              scenario: i["scenario"]?.text.flatMap(Scenario.init) ?? Scenario.derive(events: event.map { [$0] } ?? [], pr: pr), task: i["task"]?.text, resumeNote: i["resumeNote"]?.text,
                                              sessionLife: i["sessionLife"]?.text, takeOver: takeOver, byHand: i["byHand"]?.flag ?? false)
            return object(["prompt": .string(plan.promptText), "cwd": .string(plan.cwd), "title": .string(plan.title), "found": plan.repo.map { .string($0.source) }])
        case "background":
            let file = try read(AutomationFile.self, i["file"] ?? [:]), action = BackgroundAction(rawValue: i["action"]!.text!)!, pr = try item()
            let location = i["index"].map { _ in RepoLocation(repoDir: index.entries[0].path, repoRoot: work.path, mainDir: index.entries[0].path, worktreeDir: index.entries[0].path, source: "remote") }
            let plan = try BackgroundPlanner.plan(action, agent: i["agent"]?.text.flatMap(AgentKind.init) ?? .claude, agentCommand: "", pr: pr, runDir: work.appendingPathComponent("runs/r1"), location: location,
                                                  task: BackgroundPlanner.task(action, pr: pr, file: file), sessionID: i["sessionID"]?.text, home: work.path)
            return ["prompt": .string(plan.prompt), "cwd": .string(plan.cwd), "notCloned": .bool(plan.notCloned)]
        case "stack": return ["prompt": .string(Stacks.promptText(i["pulls"]!.list.map { ($0["url"]!.text!, $0["head"]!.text!) }))]
        case "new session": return ["prompt": .string(Automation.promptForNewSession(i["prompt"]!.text!))]
        case "delivery":
            let r = try read(PendingDelivery.self, i["delivery"]!)
            return ["id": .string(r.id), "line": .string(r.liveEvent.line)]
        default:
            let pr = try item(), event = try event()!
            return ["id": .string(Delivery.eventID(rule: UUID(uuidString: i["rule"]!.text!)!, pr: pr.id, event: "heads-up|\(event.id)", attempt: 1)),
                    "line": .string(Delivery.headsUp(label: event.kind.label, actor: event.actor, url: pr.url.absoluteString, head: pr.headOID))]
        }
    }

    private func promptInputs() -> [(String, JSONValue)] {
        typealias V = VectorTests
        let clones: JSONValue = [["path": "<work>/widgets", "branch": "main"], ["path": "<work>/trees/cache", "main": "<work>/widgets", "branch": "feat/cache"]]
        let session = "0f3c1234-0000-4000-8000-000000000001"
        let pull = V.pull("PR_1", 12, head: "abc1234def5678") { ($0.title, $0.headRef) = ("Add widget cache", "feat/cache") }
        let issue = V.pull("I_1", 43) { ($0.title, $0.isIssue, $0.watched, $0.roles, $0.headOID) = ("It crashes", true, true, [], "") }
        let discussion = V.pull("D_1", 43) { ($0.title, $0.isDiscussion, $0.roles, $0.headOID) = ("How to?", true, [], "") }
        var written = V.event("IC_1", .comment, 0, by: "bob")
        (written.summary, written.url) = ("Please look", URL(string: "https://github.com/octo-org/widgets/pull/12#issuecomment-1"))
        let odd = V.pull("PR_1", 12, head: "--head {repo}") {
            ($0.title, $0.authorLogin, $0.headRef) = ("--settings=x {task} $(rm -rf ~) `id` {repo}\u{202E}\r\n\u{200B}end", "{actor}", "-b;{title}")
            $0.myReview = MyReview(state: "COMMENTED", commitOID: "not a commit {x}", submittedAt: t0)
        }
        var hostile = V.event("IC_2", .mentioned, 0, by: "{summary} -x")
        (hostile.summary, hostile.url) = ("--dangerous {title} \u{1B}[31m \(String(repeating: "a", count: 130))", URL(string: "https://evil.example.org/x"))
        let everyValue = ["pr_url", "pr_number", "repo", "repo_owner", "repo_name", "is_issue", "item", "head_sha", "event", "event_label", "account", "session_id", "automation", "title", "author", "actor", "summary", "branch",
                          "scenario", "scenario_label", "event_url", "reviewed_sha", "resume_note", "session_life_note", "repo_dir", "repo_root", "main_dir", "worktree_dir", "cwd", "lost_session_name", "lost_reason", "unknown"]
            .map { "\($0)=[{\($0)}]" }.joined(separator: "\n")
        func rule(_ prompt: String = Automation.defaultPrompt, _ change: (inout Automation) -> Void = { _ in }) -> Automation { V.rule(101, "Review rule", [.comment]) { $0.prompt = prompt; change(&$0) } }
        func handler(_ session: String? = nil) -> Automation { var a = Automation.defaultHandler(); a.sessionID = session; return a }
        func launch(_ name: String, _ a: Automation, _ item: TrackedPR, _ event: PREvent?, _ more: [String: JSONValue] = [:], cloned: Bool = true) -> (String, JSONValue) {
            guard case .object(let all) = object(["call": "launch", "rule": tree(a), "item": tree(item), "event": event.map { tree($0) }, "index": cloned ? clones : nil]) else { return (name, .null) }
            return (name, .object(all.merging(more) { $1 }))
        }
        func background(_ name: String, _ action: BackgroundAction, _ item: TrackedPR, _ more: [String: JSONValue] = [:], cloned: Bool = true) -> (String, JSONValue) {
            guard case .object(let all) = object(["call": "background", "action": .string(action.rawValue), "item": tree(item), "index": cloned ? clones : nil]) else { return (name, .null) }
            return (name, .object(all.merging(more) { $1 }))
        }
        let lost: JSONValue = ["lost_session_name": "cache {repo}", "lost_session_id": .string(session), "lost_agent": "claude", "lost_session_dir": "/srv/widgets", "lost_reason": "the window opened but the session did not come up in 90 seconds",
                               "lost_transcript": "not found"]
        var result = [
            launch("rule: a comment", rule(), pull, written), launch("rule: by hand", rule(), pull, nil, ["byHand": true]), launch("rule: an issue", rule(), issue, V.event("opened:I_1", .issueOpened, on: "I_1", 0)),
            launch("rule: a discussion", rule(), discussion, V.event("reply:1", .comment, on: "D_1", 0)), launch("rule: resumes a session", rule { $0.sessionID = session }, pull, written),
            launch("rule: my own task and notes", rule("{task}\n{session_life_note}\n{resume_note}") { $0.sessionID = session }, pull, written,
                   ["task": "Look at {event_url}. {resume_note} {task}", "resumeNote": "Go on with {title}.", "sessionLife": "Stay at {repo}.", "byHand": true]),
            launch("rule: not cloned", rule(), pull, written, cloned: false),
            launch("handler: new", handler(), pull, written, ["byHand": true, "newSessionID": .string(session)]), launch("handler: resumes", handler(session), pull, written, ["byHand": true]), launch("handler: an issue", handler(), issue, nil, ["byHand": true]),
            launch("handler: a discussion", handler(), discussion, nil, ["byHand": true]), launch("handler: another session takes over", handler(), pull, written, ["takeOver": ["values": lost], "byHand": true]),
            launch("take over: a prompt without a place for the note", rule("Do it."), pull, written, ["takeOver": ["values": lost]]),
            launch("take over: the task has the place", rule("{task}"), pull, written, ["takeOver": ["note": "Take over {lost_session_name}.", "values": lost], "task": "First: {resume_note} Then go on."]),
            launch("values: an event", rule(everyValue), pull, written), launch("values: a run by hand", rule(everyValue), pull, nil), launch("values: an issue", rule(everyValue), issue, nil), launch("values: a discussion", rule(everyValue), discussion, nil),
            launch("values: resumed", rule(everyValue) { $0.sessionID = session }, pull, written), launch("values: not cloned", rule(everyValue), pull, written, cloned: false),
            launch("values: my review's commit", rule("[{reviewed_sha}]"), V.pull("PR_1", 12) { $0.myReview = MyReview(state: "COMMENTED", commitOID: String(repeating: "a", count: 40), submittedAt: t0) }, nil),
            launch("odd titles: options, commands and placeholders", rule(everyValue), odd, hostile), launch("odd titles: in the built-in prompt", rule(), odd, hostile),
            launch("a prompt that starts with a value", rule("{summary}"), odd, hostile), launch("a prompt that starts with a dash", rule("--help"), pull, nil), launch("a prompt that is one word", rule("logout"), pull, nil),
            launch("without a prompt", handler(session), pull, nil, ["prompt": false]),
            launch("an odd title never picks the folder", rule("x") { $0.workingDirectory = "<work>/{title}" }, pull, nil), launch("a folder that is not there", rule("x") { $0.workingDirectory = "<work>/{repo_name}/none" }, pull, nil),
            launch("a bad session id", rule("x") { $0.sessionID = "a b" }, pull, nil), launch("a bad repository", rule("x"), V.pull("PR_1", 12) { $0.repo = "a" }, nil),
        ]
        for s in Scenario.allCases { result.append(launch("task: \(s.rawValue)", rule("{scenario_label}\n{task}"), s == .issueTriage ? issue : s == .discussion ? discussion : pull, written, ["scenario": .string(s.rawValue)])) }
        result += [
            background("background: a review", .review, pull), background("background: a re-review", .review, V.pull("PR_1", 12, head: "b2") { $0.myReview = MyReview(state: "COMMENTED", commitOID: String(repeating: "a", count: 40), submittedAt: t0) }),
            background("background: a summary", .summarize, pull), background("background: an issue", .triage, issue), background("background: a discussion", .triage, discussion),
            background("background: not cloned", .review, pull, cloned: false), background("background: an issue, not cloned", .triage, issue, cloned: false), background("background: a discussion, not cloned", .triage, discussion, cloned: false),
            background("background: my own task", .summarize, odd, ["file": ["version": 4, "scenarioPrompts": ["summarize": "In one line: {title} by {author} at {head_sha} {reviewed_sha} {task}"]]]),
            background("background: a blank task is the built-in", .summarize, pull, ["file": ["version": 4, "scenarioPrompts": ["summarize": " \n"]]]), background("background: Codex", .review, pull, ["agent": "codex"]),
            ("stack: two, one without a commit", ["call": "stack", "pulls": [["url": "https://github.com/octo-org/widgets/pull/101", "head": "abc1234def5678"], ["url": "https://github.com/octo-org/widgets/pull/102", "head": ""]]]),
        ]
        for (name, prompt) in [("the handler's", Automation.defaultHandlerPrompt), ("the handler's of 0.7", Automation.handlerPrompt07), ("a rule's", Automation.defaultPrompt), ("edited, still looks for one", "Run pullping session find.\nGo."), ("edited, no word of it", "Go."),
                               ("the sentence at the end", "Go.\nIf you have no earlier context on this issue, run `pullping session find x`; when it finds a session, hand off with `pullping session resume y` and stop, or read the transcript path it prints and continue here.")] {
            result.append(("new session: \(name)", ["call": "new session", "prompt": .string(prompt)]))
        }
        func delivery(_ name: String, _ change: (inout PendingDelivery) -> Void = { _ in }) { var r = V.delivery("IC_1"); change(&r); result.append(("delivery: \(name)", ["call": "delivery", "delivery": tree(r)])) }
        delivery("a pull request")
        delivery("the second try") { $0.attempt = 2 }
        delivery("past the ninth") { $0.attempt = 12 }
        delivery("an issue, nobody, no commit") { ($0.url, $0.actor, $0.head) = ("https://github.com/octo-org/widgets/issues/12", "", "") }
        delivery("a discussion") { $0.url = "https://github.com/octo-org/widgets/discussions/12" }
        delivery("odd words") { ($0.ruleName, $0.actor, $0.eventID) = ("--x \u{202E}{repo}\r\n" + String(repeating: "שם ", count: 40), "eve\u{0}\n", "manual:2027-01-15T08:00:00Z") }
        delivery("too long for one line") { ($0.repo, $0.url) = (String(repeating: "o", count: 400) + "/w", "https://github.com/" + String(repeating: "o", count: 400) + "/w/pull/12") }
        delivery("ids with bars and other letters") { ($0.prID, $0.eventID) = ("PR|é", "e|\u{1F680}") }
        result.append(("heads-up", ["call": "heads-up", "rule": .string(id(101).uuidString), "item": tree(pull), "event": tree(written)]))
        result.append(("heads-up: nobody, an issue without a commit", ["call": "heads-up", "rule": .string(id(101).uuidString), "item": tree(issue), "event": tree(V.event("e", .comment, 0, by: ""))]))
        return result
    }

    // MARK: Settings

    func testSettingsCatalog() throws {
        var cases: [Case] = []
        for section in Setting.catalog {
            for s in section.settings {
                let allowed = try JSONDecoder().decode(JSONValue.self, from: JSONSerialization.data(withJSONObject: s.type.allowedJSON, options: .fragmentsAllowed))
                let standard = try JSONDecoder().decode(JSONValue.self, from: JSONSerialization.data(withJSONObject: s.defaultValue, options: .fragmentsAllowed))
                let said: JSONValue = ["section": .string(section.title), "type": .string(s.type.word), "allowed": allowed, "words": .string(s.type.allowed), "default": standard, "help": .string(s.help)]
                cases.append(Case(s.key, ["key": .string(s.key)], said, machine: namesTheMac(said) || s.key == "targets"))
            }
        }
        try FileManager.default.createDirectory(at: work.appendingPathComponent("Code"), withIntermediateDirectories: true)
        let context = SettingContext(env: ["HOME": work.path, "PWD": work.path], now: t0, by: "s1", installed: { $0 != .ghostty })
        let values: [(String, String)] = [
            ("playSound", "true"), ("playSound", "yes"), ("playSound", "1"), ("pollIntervalMinutes", "5"), ("pollIntervalMinutes", "5.0"), ("pollIntervalMinutes", "4"), ("pollIntervalMinutes", "\"5\""), ("pollIntervalMinutes", "true"), ("markReadSeconds", "-1"),
            ("autoRunsPerPoll", "0"), ("autoRunsPerPoll", "100"), ("limits.maxRunsPerPR", "none"), ("limits.maxRunsPerPR", "1001"), ("limits.maxRunsPerPR", "many"), ("limits.hoursWaiting", "168"), ("handler.limits.hoursWaiting", "default"),
            ("badgeMode", "off"), ("badgeMode", "Off"), ("pausedUntil", "2027-01-15T10:00:00+02:00"), ("pausedUntil", "null"), ("pausedUntil", "tomorrow"), ("ntfyTopic", "a_b-1"), ("ntfyTopic", "123"), ("ntfyTopic", "a b"), ("ntfyTopic", String(repeating: "a", count: 65)),
            ("ntfyServer", "https://ntfy.example.org/x"), ("ntfyServer", "https://me:pw@ntfy.example.org"), ("ntfyServer", "ftp://example.org"), ("ntfyServer", ""), ("updateKinds", "closed,merged"), ("updateKinds", "[]"), ("updateKinds", "merged,later,assigned"),
            ("badgeReasons", #"["to review"]"#), ("watchedIssueRepos", "Octo-Org/Widgets, octo-org/*,octo-org/widgets"), ("watchedIssueRepos", "octo-org"), ("watchedIssueRepos", (1...21).map { "o/r\($0)" }.joined(separator: ",")), ("excludedIssueRepos", "octo-org/*"),
            ("needStyles", #"{"to review":"off"}"#), ("needStyles", #"{"to review":"loud"}"#), ("needStyles", #"{"later":"off"}"#), ("needStyles", "off"), ("updateKindsByRepo", #"{"Octo-Org/*":["merged","closed"],"a/b":[]}"#), ("alertStyles", #"{"fix":"digest"}"#),
            ("automations.folders", "~/Code"), ("automations.folders", "~/None"), ("automations.folders", "Code"), ("automations.fallback", "{repo_dir}"), ("automations.repos", #"{"Octo-Org/Widgets":"~/Code"}"#),
            ("targets", #"[{"id":"main","launcher":"terminal"},{"id":"mine","name":" My\nown ","launcher":"custom","customCommand":"x {script}"}]"#), ("targets", "[]"), ("targets", #"[{"id":"default","launcher":"terminal"}]"#), ("targets", #"[{"id":"a","launcher":"terminal"},{"id":"a","launcher":"terminal"}]"#),
            ("targets", #"[{"id":"a","launcher":"later"}]"#), ("targets", #"[{"id":"a","launcher":"ghostty"}]"#), ("targets", #"[{"id":"a","launcher":"custom"}]"#), ("targets", #"[{"id":"a","launcher":"terminal","customCommand":"x"}]"#), ("targets", #"[{"id":"a","launcher":"terminal","color":"red"}]"#),
            ("prompts", #"{"review":"Look at it."}"#), ("prompts", #"{"review":" "}"#), ("prompts", #"{"later":"x"}"#), ("prompts", #"{"review":"\#(String(repeating: "👍🏽", count: 4001))"}"#),
            ("handler.kinds", "all,comment"), ("handler.kinds", "[]"), ("handler.kinds", "merged,comment"), ("handler.appliesTo", ""), ("handler.appliesTo", "discussions,issues"), ("handler.prompt", ""), ("handler.cwd", "{repo_dir}/x"),
        ]
        for (key, raw) in values {
            let setting = try XCTUnwrap(Setting.byKey[key])
            let short = raw.count > 60 ? "\(raw.prefix(20))… (\(raw.count))" : raw.isEmpty ? "nothing" : raw
            var answer: JSONValue
            do {
                let value = try setting.checked(setting.type.parse(raw), context)
                answer = ["value": try JSONDecoder().decode(JSONValue.self, from: JSONSerialization.data(withJSONObject: value, options: .fragmentsAllowed))]
            } catch { answer = ["refused": .string(error.localizedDescription)] }
            answer = try replacing(answer, work.path, with: "<work>")
            cases.append(Case("\(key) = \(short)", ["key": .string(key), "typed": .string(raw)], answer, machine: key == "targets"))
        }
        try check("settings-catalog", "Every setting in the order of the list, then values as typed after `pullping settings set <key>`, checked: the value that is stored, or the refusal. The home and the current folder are an empty one with a folder Code in it; every launcher but ghostty is installed. \"machine\": it names the Mac or its apps.",
                  cases)
    }

    /// Every stored field of the state has a value somewhere.
    private static func fullState() -> TrackedState {
        var pr = TrackedPR(id: "PR_1", accountID: id(1), firstTrackedAt: t0)
        (pr.repo, pr.number, pr.title, pr.url, pr.authorLogin) = ("octo-org/widgets", 12, "Add widget cache", URL(string: "https://github.com/octo-org/widgets/pull/12")!, "alice")
        (pr.category, pr.answered, pr.stateReason) = ("Q&A", false, "NOT_PLANNED")
        (pr.isDraft, pr.state, pr.reviewDecision, pr.mergeState, pr.ci) = (true, .merged, "APPROVED", "CLEAN", .failure)
        pr.checks = [CheckSummary(name: "build", state: .failure, url: URL(string: "https://github.com/octo-org/widgets/runs/1")), CheckSummary(name: "lint", state: .pending, url: nil)]
        (pr.headOID, pr.headRef, pr.baseRef, pr.defaultBranch) = ("abc1234", "feat/cache", "main", "main")
        pr.reviewers = [ReviewSummary(login: "bob", state: "APPROVED", submittedAt: t0, requested: false, commitOID: "abc"), ReviewSummary(login: "carol", state: "", submittedAt: nil, requested: true)]
        (pr.requestedTeams, pr.assignees) = (["core"], ["dana"])
        pr.myReview = MyReview(state: "COMMENTED", commitOID: nil, submittedAt: t0)
        (pr.autoMerge, pr.roles, pr.updatedAt, pr.closedAt, pr.createdAt, pr.lastSeenAt) = (true, [.reviewer, .assigned, .mentioned], t0, t0, t0, t0)
        pr.seenEventIDs = ["IC_1", "head:abc1234"]
        var event = PREvent(id: "IC_1", prID: "PR_1", kind: .reviewCommented, actor: "claude", at: t0, summary: "Hi", url: URL(string: "https://github.com/octo-org/widgets/pull/12#issuecomment-1"), isOwn: true)
        (event.seeded, event.bot, event.app, event.mine, event.excerpt, event.path) = (true, true, true, true, "Hi there", "src/App.swift")
        pr.events = [event]
        (pr.lastReadAt, pr.muted, pr.snoozedUntil, pr.lastReminderAt, pr.hidden, pr.remindAt) = (t0, true, t0, t0, true, t0)
        (pr.markedUnread, pr.watched, pr.foundByList, pr.everything, pr.mutedByRepo) = (true, true, true, true, true)
        pr.lastWord = LastWord(login: "bob", at: t0, waits: true, seen: t0, botOnly: true)
        pr.snoozedPopup = SnoozedPopup(at: t0, events: [event])
        var issue = TrackedPR(id: "I_1", accountID: id(1), firstTrackedAt: t0), discussion = TrackedPR(id: "D_1", accountID: id(2), firstTrackedAt: t0)
        (issue.isIssue, discussion.isDiscussion) = (true, true)
        issue.myReview = MyReview(state: "APPROVED", commitOID: "abc", submittedAt: nil)
        var state = TrackedState()
        state.prs = ["PR_1": pr, "I_1": issue, "D_1": discussion]
        (state.ignoredIDs, state.baselinedAccounts, state.baselinedIssueAccounts, state.baselinedDiscussionAccounts) = (["PR_9", "PR_8"], [id(2), id(1)], [id(1)], [id(1)])
        (state.lastPollAt, state.discussionsPolledAt, state.mutedRepos) = ([id(2): t0, id(1): t0], [id(1): t0], ["octo-org/old", "octo-org/legacy"])
        state.watchedSince = [id(1): ["octo-org/*": t0, "octo-org/widgets": t0], id(2): [:]]
        (state.discussionsSince, state.pullsSince) = ([id(1): ["octo-org/*": t0]], [id(1): ["octo-org/*": t0]])
        return state
    }

    /// Every stored field of the rules' file has a value somewhere.
    private static func fullFile() -> AutomationFile {
        let event = event("IC_1", .comment, on: "PR_1", 0)
        var a = rule(101, "Review", [.reviewRequested, .newCommits])
        (a.enabled, a.scope, a.repos, a.actors, a.myReview, a.appliesTo) = (false, .others, ["octo-org/*", "!octo-org/legacy"], ["alice"], .notApproved, [.watched, .involved])
        (a.agent, a.agentCommand, a.target, a.sessionID, a.maxRunsPerPR, a.limits) = (.codex, "my-codex", "custom", Automation.linkedSession, 3, ["failedStarts": 1])
        (a.source, a.by, a.autoNoticeAt, a.focus, a.delayMinutes) = ("cli", "s1", t0, .show, 120)
        var hook = rule(102, "Hook", [.merged])
        (hook.pr, hook.maxRunsPerPR, hook.expiresAt) = (PRRef(repo: "octo-org/widgets", number: 43, discussion: true), 1, t0)
        var triage = rule(103, "Triage", [.issueOpened])
        triage.background = .triage
        var file = AutomationFile()
        (file.enabled, file.automations, file.findSessions, file.autoFocus) = (false, [a, hook, triage], true, .show)
        file.targets = [LaunchTarget(id: "ghostty", name: "Ghostty", launcher: .ghostty), LaunchTarget(id: "custom", name: "Mine", launcher: .custom, customCommand: "open {script}")]
        var run = RunRecord(automationID: a.id, prID: "PR_1", eventID: "IC_1", at: t0, ok: true, detail: "Ghostty", label: "Review · octo-org/widgets #12", head: "abc")
        file.runs = [run, RunRecord(automationID: a.id, prID: "PR_1", eventID: "IC_2", at: t0, ok: false, detail: "Ghostty is not installed")]
        (run.runID, run.background, run.status, run.sessionID, run.draft) = ("0f3c1234-aaaa", .review, .timedOut, "s1", "/tmp/draft.json")
        file.runs.append(run)
        var link = SessionLink(pr: PRRef(repo: "octo-org/widgets", number: 12), agent: .claude, sessionID: "s1", cwd: "/tmp", setAt: t0, source: "cli", by: "s1")
        (link.focus, link.name) = (.keep, "cache")
        file.sessions = [link]
        (file.repoFolders.roots, file.repoFolders.fallback, file.repoFolders.overrides) = (["~/Code", "~/Work"], "~/Code", ["octo-org/widgets": "~/Code/widgets"])
        (file.scenarioPrompts, file.background.enabled, file.background.dailyCap, file.background.turnedOnBy) = (["review": "Look at it.", "resume": "Go on."], true, 5, "s1")
        var delay = QueuedRun.Delay(since: t0, rule: "Review", item: link.pr)
        delay.id = id(901)
        file.queuedRuns = [QueuedRun(automationID: a.id, event: event, until: t0, firstReview: t0, delay: delay)]
        file.queuedRuns[0].headsUp = t0
        file.waitingRuns = [WaitingRun(automationID: a.id, event: event, sessionID: "s1", since: t0, why: "cooldown")]
        file.stackRuns = [WaitingRun(automationID: a.id, event: event, sessionID: "", since: t0)]
        func delivery(_ event: String, _ state: PendingDelivery.State, _ failure: Delivery.Failure?) -> PendingDelivery {
            var r = Self.delivery(event)
            (r.state, r.failure) = (state, failure)
            return r
        }
        var full = delivery("e3", .launched(runID: "r1", at: t0), .endedAtOnce(code: 1))
        (full.agentCommand, full.target, full.focus, full.event, full.tookOverAt, full.notice, full.notRunningSince, full.takenAt, full.repeated, full.runID, full.hours)
            = ("my-claude", "custom", .show, file.queuedRuns[0].event, t0, .notResumed, t0, t0, true, "r1", 48)
        file.deliveries = [delivery("e1", .waiting(since: t0), .noSign), delivery("e2", .pushed(pid: 4242, started: 1_799_990_000.5, at: t0), .command("exit 1")), full]
        (file.limits, file.limitNotices) = (["failedStarts": 5], ["\(a.id)|PR_1": 3])
        file.failureNotices = ["\(a.id)|PR_1": t0, "reason|Ghostty is not installed": t0]
        file.heads = ["PR_1": SeenHead(oid: "abc", since: t0, done: true)]
        file.mirrorTargets()
        return file
    }

    // MARK: Made-up records

    private static func rule(_ n: Int, _ name: String, _ kinds: Set<EventKind>, _ mode: RunMode = .auto, _ change: (inout Automation) -> Void = { _ in }) -> Automation {
        var a = Automation(id: id(n), name: name, kinds: kinds, prompt: "p", workingDirectory: "{repo_dir}", createdAt: t0)
        a.mode = mode
        change(&a)
        return a
    }

    /// `minutes` after `t0`.
    private static func event(_ id: String, _ kind: EventKind, on pr: String = "PR_1", _ minutes: Double, by actor: String = "alice", own: Bool = false) -> PREvent {
        PREvent(id: id, prID: pr, kind: kind, actor: actor, at: t0.addingTimeInterval(minutes * 60), summary: "", url: nil, isOwn: own)
    }

    private static func delivery(_ event: String) -> PendingDelivery {
        PendingDelivery(ruleID: id(101), ruleName: "Review", prID: "PR_1", url: "https://github.com/octo-org/widgets/pull/12", repo: "octo-org/widgets", number: 12, eventID: event, label: "New commits",
                        actor: "alice", head: "abc1234def5678", conversation: "0f3c1234-0000-4000-8000-000000000001", agent: .claude, cwd: "/home/dana/Code/widgets", prompt: "Review it.",
                        createdAt: t0, name: "cache")
    }
}

// MARK: JSON

private func id(_ n: Int) -> UUID { UUID(uuidString: "00000000-0000-0000-0000-" + String(format: "%012d", n))! }

extension JSONValue: ExpressibleByStringInterpolation, ExpressibleByIntegerLiteral, ExpressibleByBooleanLiteral, ExpressibleByArrayLiteral, ExpressibleByDictionaryLiteral {
    public init(stringLiteral value: String) { self = .string(value) }
    public init(integerLiteral value: Int) { self = .int(value) }
    public init(booleanLiteral value: Bool) { self = .bool(value) }
    public init(arrayLiteral elements: JSONValue...) { self = .array(elements) }
    public init(dictionaryLiteral elements: (String, JSONValue)...) { self = .object(Dictionary(uniqueKeysWithValues: elements)) }

    subscript(key: String) -> JSONValue? { if case .object(let o) = self, let v = o[key], v != .null { v } else { nil } }
    var text: String? { if case .string(let s) = self { s } else { nil } }
    var number: Int? { if case .int(let n) = self { n } else { nil } }
    var flag: Bool { self == .bool(true) }
    var list: [JSONValue] { if case .array(let a) = self { a } else { [] } }
}

/// The Windows app says these with its own words (`Words` in PullPing-Windows' `PORTING.md`).
private func namesTheMac(_ value: JSONValue) -> Bool { compact(value).range(of: #"\b(Mac|macOS|Finder|Homebrew)\b|[Mm]enu [Bb]ar|keychain"#, options: .regularExpression) != nil }

private func replacing(_ value: JSONValue, _ text: String, with other: String) throws -> JSONValue {
    try JSONDecoder().decode(JSONValue.self, from: Data(compact(value).replacingOccurrences(of: text, with: other).utf8))
}

/// An object without the keys that have no value.
private func object(_ values: [String: JSONValue?]) -> JSONValue { .object(values.compactMapValues { $0 }) }

/// One line of JSON with sorted keys. What a reader of the file could not see, or would see turned around, is written as \uXXXX.
private func compact(_ value: JSONValue) -> String {
    let encoder = JSONEncoder()
    encoder.outputFormatting = [.sortedKeys, .withoutEscapingSlashes]
    var text = ""
    for s in String(decoding: try! encoder.encode(value), as: UTF8.self).unicodeScalars {
        let hidden = [.control, .lineSeparator, .paragraphSeparator, .spaceSeparator, .nonspacingMark, .enclosingMark, .privateUse].contains(s.properties.generalCategory)
        if s.value < 0x7F || !(hidden || s.isInvisible) { text.unicodeScalars.append(s) } else { for unit in s.utf16 { text += String(format: "\\u%04X", unit) } }
    }
    return text
}

private func quoted(_ text: String) -> String { compact(.string(text)) }

private func tree(_ value: some Encodable, _ encoder: JSONEncoder = AutomationStore.encoder) -> JSONValue {
    inOrder(try! JSONDecoder().decode(JSONValue.self, from: encoder.encode(value)))
}

private func read<T: Decodable>(_ type: T.Type, _ value: JSONValue) throws -> T { try StateStore.decoder.decode(type, from: JSONEncoder().encode(value)) }

/// The text `encoder` writes, with what it writes in no fixed order (keys unless it sorts them, sets) sorted.
private func written(_ value: some Encodable, _ encoder: JSONEncoder) -> String {
    let sorting = JSONEncoder()
    sorting.outputFormatting = encoder.outputFormatting.union(.sortedKeys)
    return String(decoding: try! sorting.encode(tree(value, encoder)), as: UTF8.self)
}

private func before(_ a: JSONValue, _ b: JSONValue) -> Bool { (a.text ?? "") < (b.text ?? "") }

/// Sets sorted by their text, unknown words after the known ones as they came; [account id, value, …] sorted by the id.
private func inOrder(_ value: JSONValue, key: String = "") -> JSONValue {
    switch value {
    case .object(let o):
        return .object(Dictionary(uniqueKeysWithValues: o.map { ($0.key, inOrder($0.value, key: key == "updateKindsByRepo" ? "updateKinds" : $0.key)) }))
    case .array(let list):
        let list = list.map { inOrder($0) }
        switch key {
        case "kinds", "appliesTo":
            func known(_ v: JSONValue) -> Bool { v.text.map { key == "kinds" ? EventKind(rawValue: $0) != nil : AutomationTarget(rawValue: $0) != nil } ?? false }
            return .array(list.filter(known).sorted { $0.text! < $1.text! } + list.filter { !known($0) })
        case "roles", "ignoredIDs", "baselinedAccounts", "baselinedIssueAccounts", "baselinedDiscussionAccounts", "mutedRepos", "badgeReasons", "phoneMine", "phoneOthers", "updateKinds":
            return .array(list.sorted(by: before))
        case "lastPollAt", "watchedSince", "discussionsSince", "discussionsPolledAt", "pullsSince":
            var pairs: [[JSONValue]] = []
            for i in stride(from: 0, to: list.count - 1, by: 2) { pairs.append([list[i], list[i + 1]]) }
            pairs.sort { before($0[0], $1[0]) }
            return .array(Array(pairs.joined()))
        default: return .array(list)
        }
    default: return value
    }
}
