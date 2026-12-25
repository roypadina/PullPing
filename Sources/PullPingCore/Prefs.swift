import Foundation
import os

/// The app's preferences as `pullping settings|accounts` read and write them. `domain` is the app's own domain by name: through
/// the `pullping` symlink `Bundle.main` has no identifier, so `UserDefaults.standard` would be another domain. `memory` is the
/// default everywhere else (tests never touch the live domain).
public final class Prefs: @unchecked Sendable {
    public static let appDomain = "com.padina.pullping"
    private let read: (String) -> Any?
    private let write: (String, Any?) -> Void
    private let synchronize: () -> Void
    /// Held for every read-change-write of the CLI and the app (`locked`); nil (memory) = a lock of this object.
    private let lock: URL?
    private let memoryLock = NSLock()
    /// Something was written, or queued for the app: the command tells the running app (`ConfigChange`).
    public internal(set) var changed = false

    public init(read: @escaping (String) -> Any?, write: @escaping (String, Any?) -> Void, synchronize: @escaping () -> Void = {}, lock: URL? = nil) {
        self.read = read; self.write = write; self.synchronize = synchronize; self.lock = lock
    }

    /// `settings.lock` beside `automations.json` (and so elsewhere with `PULLPING_AUTOMATIONS`).
    public static var defaultLock: URL { AutomationStore.defaultURL.deletingLastPathComponent().appendingPathComponent("settings.lock") }

    /// CFPreferences on `name`, synchronized around every change so the running app sees it.
    public static func domain(_ name: String = appDomain, lock: URL = defaultLock) -> Prefs {
        Prefs(read: { CFPreferencesCopyAppValue($0 as CFString, name as CFString) },
              write: { CFPreferencesSetAppValue($0 as CFString, $1 as CFPropertyList?, name as CFString) },
              synchronize: { CFPreferencesAppSynchronize(name as CFString) }, lock: lock)
    }

    /// The running app's own (`UserDefaults.standard`: another domain in a build without a bundle).
    public static func app(lock: URL = defaultLock) -> Prefs {
        Prefs(read: { UserDefaults.standard.object(forKey: $0) }, write: { UserDefaults.standard.set($1, forKey: $0) },
              synchronize: { UserDefaults.standard.synchronize() }, lock: lock)
    }

    /// A dictionary (tests); `values` is the starting content.
    public static func memory(_ values: [String: Any] = [:]) -> Prefs {
        final class Box: @unchecked Sendable { var values: [String: Any] = [:] }
        let box = Box()
        box.values = values
        return Prefs(read: { box.values[$0] }, write: { box.values[$0] = $1 })
    }

    /// One read-change-write: what another process wrote is read inside, and what `body` writes is out before the lock goes.
    /// Take `automations.lock` inside it, never the other way round. Not reentrant.
    public func locked<R>(_ body: () throws -> R) rethrows -> R {
        guard let lock else { return try memoryLock.withLock(body) }
        return try FileLock.with(lock) {
            synchronize()
            defer { synchronize() }
            return try body()
        }
    }

    public func data(_ key: String) -> Data? { read(key) as? Data }
    /// A switch; nil when it was never set. `defaults write … NO` stores text.
    public func flag(_ key: String) -> Bool? { read(key).flatMap { $0 as? Bool ?? ($0 as? NSString)?.boolValue } }
    public func set(_ key: String, _ value: Any?) { write(key, value); changed = true }

    public var settings: AppSettings { data(DefaultsKey.settings).flatMap { try? JSONDecoder().decode(AppSettings.self, from: $0) } ?? AppSettings() }
    public var accounts: [Account] { data(DefaultsKey.accounts).flatMap { try? JSONDecoder().decode([Account].self, from: $0) } ?? [] }

    /// The app's saves: only what the app itself changed, on what is stored now.
    public func save(_ new: AppSettings, was old: AppSettings) {
        locked { set(DefaultsKey.settings, try? JSONEncoder().encode(AppSettings.merged(stored: data(DefaultsKey.settings), old: old, new: new))) }
    }
    public func save(_ new: [Account], was old: [Account]) {
        locked { set(DefaultsKey.accounts, try? JSONEncoder().encode(Account.merged(stored: data(DefaultsKey.accounts), old: old, new: new))) }
    }
}

/// `flock` on a lock file, for one read-change-write shared by the app and the CLI.
enum FileLock {
    static func with<R>(_ url: URL, _ body: () throws -> R) rethrows -> R {
        try? FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        let fd = open(url.path, O_RDWR | O_CREAT | O_CLOEXEC, 0o600)
        if fd >= 0 { flock(fd, LOCK_EX) } else {
            Logger(subsystem: "com.padina.pullping", category: "automation").error("\(url.lastPathComponent, privacy: .public) could not be opened; going on without the lock")
        }
        defer { if fd >= 0 { flock(fd, LOCK_UN); close(fd) } }
        return try body()
    }
}

/// "The configuration changed", from the `pullping` command (`main.swift`, never tests) to the running app, which then reads
/// it at once instead of on its next clock tick. It carries nothing: anyone on this Mac can post it, so the app only looks.
public enum ConfigChange {
    public static let name = Notification.Name("com.padina.pullping.configurationChanged")
    public static func post() { DistributedNotificationCenter.default().postNotificationName(name, object: nil, userInfo: nil, deliverImmediately: true) }
}

extension AppSettings {
    /// The settings as a JSON object, keyed like the stored data.
    public var jsonObject: [String: Any] {
        (try? JSONEncoder().encode(self)).flatMap { try? JSONSerialization.jsonObject(with: $0) as? [String: Any] } ?? [:]
    }

    /// Three-way merge: what is `stored` now, with what changed between `old` and `new` applied (`mergedJSON`). The app saves
    /// through this, so a `pullping settings set` since its last load survives its next save. nil `stored`: `new`.
    public static func merged(stored: Data?, old: AppSettings, new: AppSettings) -> AppSettings {
        guard let stored, let disk = try? JSONDecoder().decode(AppSettings.self, from: stored),
              let result = mergedJSON(stored: disk.jsonObject, old: old.jsonObject, new: new.jsonObject) else { return new }
        return (try? JSONSerialization.data(withJSONObject: result)).flatMap { try? JSONDecoder().decode(AppSettings.self, from: $0) } ?? new
    }
}

extension Account {
    /// Three-way merge by id, as `AppSettings.merged`: the app's list (added and removed accounts are its own), each account
    /// with what the app changed on it over what is stored (`pullping accounts enable|disable`).
    public static func merged(stored: Data?, old: [Account], new: [Account]) -> [Account] {
        guard let stored, let disk = try? JSONDecoder().decode([Account].self, from: stored) else { return new }
        func json(_ a: Account) -> Any? { (try? JSONEncoder().encode(a)).flatMap { try? JSONSerialization.jsonObject(with: $0) } }
        return new.map { a in
            guard let was = old.first(where: { $0.id == a.id }), let now = disk.first(where: { $0.id == a.id }),
                  let result = mergedJSON(stored: json(now), old: json(was), new: json(a)) else { return a }
            return (try? JSONSerialization.data(withJSONObject: result)).flatMap { try? JSONDecoder().decode(Account.self, from: $0) } ?? a
        }
    }
}

/// `stored` with the change `old` → `new` applied: an object entry by entry and a list value by value, so two sides that
/// changed different entries both keep theirs; the same entry, or a plain value, changed on both sides takes `new`.
func mergedJSON(stored: Any?, old: Any?, new: Any?) -> Any? {
    if sameJSON(old, new) { return stored }
    if var result = stored as? [String: Any], let old = old as? [String: Any], let new = new as? [String: Any] {
        for key in Set(old.keys).union(new.keys) { result[key] = mergedJSON(stored: result[key], old: old[key], new: new[key]) }
        return result
    }
    if let stored = stored as? [Any], let old = old as? [Any], let new = new as? [Any] {
        func has(_ list: [Any], _ value: Any) -> Bool { list.contains { sameJSON($0, value) } }
        return stored.filter { has(new, $0) || !has(old, $0) } + new.filter { !has(old, $0) && !has(stored, $0) }
    }
    return new
}

/// JSON values equal, arrays compared in any order (sets encode in no fixed order), null the same as absent.
func sameJSON(_ a: Any?, _ b: Any?) -> Bool {
    func normal(_ v: Any?) -> Any? {
        switch v {
        case nil, is NSNull: return nil
        case let d as [String: Any]: return d.compactMapValues(normal) as NSDictionary
        case let a as [Any]: return a.compactMap(normal).sorted { "\($0)" < "\($1)" } as NSArray
        default: return v
        }
    }
    switch (normal(a), normal(b)) {
    case (nil, nil): return true
    case let (x?, y?): return (x as AnyObject).isEqual(y)
    default: return false
    }
}
