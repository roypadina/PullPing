import Foundation

/// `pullping settings|accounts|pr|repos`: the app's settings and switches for agents. Settings and accounts go straight to the
/// app's preferences (`Prefs`), which the running app reloads on its 30 s clock and merges on save (`AppSettings.merged`);
/// item and repository changes are queued for the app (`StateRequest`).
extension AutomationCLI {
    static let settingsHelp = """
        Usage: pullping settings list|get|set|reset|path

        Every app setting (Settings window), by its stored key. Values are JSON; a value that isn't JSON is a string.
          list [--json]                        every key and its value (ntfyTopic shortened: get prints it)
          get <key> [--json]                   one value (a string prints bare without --json)
          set <key> <value> [--merge]          replace the value; --merge adds a JSON object's entries to an object setting
          reset <key>                          back to the default
          path                                 where settings are stored

        Examples:
          pullping settings set ignoreBots true
          pullping settings set needStyles '{"mentioned":"alert"}' --merge
          pullping settings set pausedUntil 2026-12-11T18:00:00Z     (null resumes)
        A value PullPing would not keep as given (wrong type, unknown choice) is refused: exit 1, nothing changed. The running
        app picks a change up within 30 seconds.
        Not here: tokens and sign-in (Settings → Accounts), the phone push token (Settings → Notifications), Open at Login
        and Show in the Menu Bar (Settings → General / Menu Bar), window and pop-up state.
        """

    static let accountsHelp = """
        Usage: pullping accounts list [--json] | enable <login> | disable <login>

        The GitHub accounts PullPing polls: login, name, sign-in kind and whether it is on. A disabled account is not polled
        and its items leave every list. Not here: tokens and sign-in (Settings → Accounts).
        """

    static let prHelp = """
        Usage: pullping pr mute|unmute|hide|unhide|read <ref> | pr snooze <ref> 15m|1h|3h|tomorrow

        What the menu of a pull request, issue or discussion does, for a tracked item: <ref> is a URL or owner/repo#number (a
        discussion only by its URL). The change is queued for the app: applied within 30 seconds, or at the next launch when PullPing is not running.
        """

    static let reposHelp = """
        Usage: pullping repos mute|unmute|exclude|include <owner/name>

          mute|unmute      Mute Repository: its items are muted, new ones too (queued for the app, like pullping pr).
          exclude|include  Leave a repository out of the watched-issue search (setting excludedIssueRepos).
        """

    static func settings(_ command: String, _ args: [String], prefs: Prefs) throws -> String {
        let (_, flags, positional) = try parse(args, options: [], flags: ["json", "merge"])
        let current = prefs.data(DefaultsKey.settings).flatMap { try? JSONDecoder().decode(AppSettings.self, from: $0) } ?? AppSettings()
        let object = current.jsonObject
        func key() throws -> String {
            guard let key = positional.first else { throw Usage(message: "\(command) needs a key (pullping settings list)") }
            guard AppSettings.cliKeys.contains(key) else { throw Failure(message: "no setting \(key) (pullping settings list)") }
            return key
        }
        /// For output: dates as ISO 8601, absent as null.
        func shown(_ key: String, _ value: Any?) -> Any {
            if AppSettings.dateKeys.contains(key), let seconds = value as? Double {
                return Date(timeIntervalSinceReferenceDate: seconds).ISO8601Format()
            }
            return value ?? NSNull()
        }
        func text(_ value: Any) -> String {
            String(decoding: (try? JSONSerialization.data(withJSONObject: value, options: [.fragmentsAllowed, .sortedKeys, .withoutEscapingSlashes])) ?? Data(), as: UTF8.self)
        }
        switch command {
        case "list":
            try noArguments(positional)
            var all = Dictionary(uniqueKeysWithValues: AppSettings.cliKeys.map { ($0, shown($0, object[$0])) })
            // The topic is the password of a public ntfy topic: `get ntfyTopic` prints it whole, a list doesn't.
            if let topic = all["ntfyTopic"] as? String { all["ntfyTopic"] = maskedTopic(topic) }
            if flags.contains("json") { return json(all) }
            return AppSettings.cliKeys.sorted().map { $0.padding(toLength: 22, withPad: " ", startingAt: 0) + text(all[$0]!) }.joined(separator: "\n")
        case "get":
            let key = try key()
            let value = shown(key, object[key])
            if !flags.contains("json"), let string = value as? String { return string }
            return text(value)
        case "set", "reset":
            let key = try key()
            var value: Any?
            if command == "reset" {
                value = AppSettings().jsonObject[key]
            } else {
                guard positional.count == 2 else { throw Usage(message: "set needs a key and a value") }
                let raw = positional[1]
                value = (try? JSONSerialization.jsonObject(with: Data(raw.utf8), options: .fragmentsAllowed)) ?? raw
                if AppSettings.dateKeys.contains(key), let string = value as? String {
                    guard let date = try? Date(string, strategy: .iso8601) else { throw Failure(message: "\(key): expected an ISO 8601 date or null") }
                    value = date.timeIntervalSinceReferenceDate
                }
                if flags.contains("merge") {
                    guard let add = value as? [String: Any], let base = object[key] as? [String: Any] else {
                        throw Usage(message: "--merge needs an object setting and a JSON object")
                    }
                    value = base.merging(add) { $1 }
                }
            }
            var changed = object
            changed[key] = value is NSNull ? nil : value
            guard let data = try? JSONSerialization.data(withJSONObject: changed),
                  let decoded = try? JSONDecoder().decode(AppSettings.self, from: data) else {
                throw Failure(message: "\(key): PullPing can't read that value; nothing changed")
            }
            let kept = decoded.jsonObject[key]
            if let options = AppSettings.cliChoices[key], let n = kept as? Int, !options.contains(n) {
                throw Failure(message: "\(key) must be one of \(options.map(String.init).joined(separator: ", ")); nothing changed")
            }
            guard sameJSON(kept, value) else {
                throw Failure(message: "\(key): PullPing would keep \(text(shown(key, kept))) instead; nothing changed")
            }
            prefs.set(DefaultsKey.settings, try JSONEncoder().encode(decoded))
            return "\(key) = \(text(shown(key, kept)))"
        case "path":
            return "defaults domain \(Prefs.appDomain), key \"\(DefaultsKey.settings)\" (JSON): ~/Library/Preferences/\(Prefs.appDomain).plist"
        case "--help", "help": throw HelpRequested()
        default: throw Usage(message: "unknown settings command '\(command)'")
        }
    }

    /// "team-…": up to a first "-" within 10 characters, else the first 3 characters, then "…"; empty stays empty.
    static func maskedTopic(_ topic: String) -> String {
        guard !topic.isEmpty else { return topic }
        let head = topic.prefix(10).firstIndex(of: "-").map { topic[...$0] } ?? topic.prefix(3)
        return head + "…"
    }

    static func accounts(_ command: String, _ args: [String], prefs: Prefs) throws -> String {
        let (_, flags, positional) = try parse(args, options: [], flags: ["json"])
        var list = prefs.data(DefaultsKey.accounts).flatMap { try? JSONDecoder().decode([Account].self, from: $0) } ?? []
        switch command {
        case "list":
            try noArguments(positional)
            // Never the keychain service names or tokens.
            let rows = list.map { ["id": $0.id.uuidString.lowercased(), "login": $0.login, "name": $0.label, "kind": $0.authKind.rawValue, "enabled": $0.enabled] as [String: Any] }
            if flags.contains("json") { return json(rows) }
            guard !list.isEmpty else { return "No accounts." }
            return list.map { [$0.login, $0.authKind.rawValue, $0.enabled ? "on" : "off", $0.label].joined(separator: "  ").trimmingCharacters(in: .whitespaces) }.joined(separator: "\n")
        case "enable", "disable":
            guard positional.count == 1, let login = positional.first else { throw Usage(message: "\(command) needs one login") }
            let hits = list.indices.filter { list[$0].login.lowercased() == login.lowercased() }
            guard !hits.isEmpty else { throw Failure(message: "no account \(login) (pullping accounts list)") }
            for i in hits { list[i].enabled = command == "enable" }
            prefs.set(DefaultsKey.accounts, try JSONEncoder().encode(list))
            return "\(login): \(command == "enable" ? "on" : "off")"
        case "--help", "help": throw HelpRequested()
        default: throw Usage(message: "unknown accounts command '\(command)'")
        }
    }

    /// `pr …` and `repos mute|unmute`: queued (`StateRequest`); `repos exclude|include`: the setting.
    static func queue(_ group: String, _ command: String, _ args: [String], prefs: Prefs, env: [String: String], now: Date,
                      state: () -> TrackedState, appRunning: () -> Bool) throws -> String {
        let (values, _, positional) = try parse(args, options: ["by"], flags: [])
        if ["--help", "help"].contains(command) { throw HelpRequested() }
        guard let target = positional.first else { throw Usage(message: "\(command) needs \(group == "pr" ? "a pull request" : "a repository")") }
        var request: StateRequest
        if group == "repos" {
            guard LaunchPlanner.isValidRepo(target), positional.count == 1 else { throw Usage(message: "expected one owner/name, got \(positional.joined(separator: " "))") }
            switch command {
            case "mute", "unmute": request = StateRequest(action: command == "mute" ? .muteRepo : .unmuteRepo, target: target.lowercased(), at: now)
            case "exclude", "include":
                var list = (prefs.data(DefaultsKey.settings).flatMap { try? JSONDecoder().decode(AppSettings.self, from: $0) } ?? AppSettings()).excludedIssueRepos
                list.removeAll { $0.lowercased() == target.lowercased() }
                if command == "exclude" { list.append(target) }
                return try settings("set", ["excludedIssueRepos", String(decoding: JSONEncoder().encode(list), as: UTF8.self)], prefs: prefs)
            default: throw Usage(message: "unknown repos command '\(command)'")
            }
        } else {
            let actions: [String: StateRequest.Action] = ["mute": .mute, "unmute": .unmute, "snooze": .snooze, "hide": .hide, "unhide": .unhide, "read": .read]
            guard let action = actions[command] else { throw Usage(message: "unknown pr command '\(command)'") }
            guard let ref = parseRef(target) else { throw Usage(message: "expected a pull request, issue or discussion URL or owner/repo#number, got \(target)") }
            let snooze = action == .snooze ? positional.dropFirst().first : nil
            guard positional.count == (action == .snooze ? 2 : 1), snooze.map(StateRequest.snoozeWords.contains) ?? true else {
                throw Usage(message: action == .snooze ? "snooze needs <ref> 15m|1h|3h|tomorrow" : "\(command) takes one pull request")
            }
            request = StateRequest(action: action, target: ref.text, snooze: snooze, at: now)
            guard !request.ids(in: state()).isEmpty else { throw Failure(message: "\(request.target) is not tracked") }
        }
        request.by = values["by"] ?? env["CLAUDE_CODE_SESSION_ID"] ?? ""
        try request.enqueue(in: StateRequest.directory(env))
        let what = "\(group) \(command) \(request.target)\(request.snooze.map { " \($0)" } ?? "")"
        return appRunning() ? "Queued: \(what). PullPing applies it within 30 seconds."
                            : "Queued: \(what). PullPing is not running: it applies this at its next launch."
    }
}
