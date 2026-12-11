import Foundation
import PullPingCore
import ServiceManagement

extension Store {
    /// Settings snapshot for the daily usage report: booleans, enums and buckets only. Never account names, tokens, repositories,
    /// the ntfy server or topic, rule or prompt text, or paths.
    func usageSettings() -> [String: String] {
        let s = settings
        var out: [String: String] = [
            "accounts": UsageData.bucket(accounts.count),
            "pollMinutes": String(s.pollIntervalMinutes),
            "notifications": String(s.notificationsEnabled),
            "sound": String(s.playSound),
            "autoHide": String(s.autoHideSeconds),
            "reminderMinutes": String(s.reminderMinutes),
            "inboxLayout": s.inboxLayout.rawValue,
            "badgeMode": s.badgeMode.rawValue,
            "menuBarIcon": String(s.showMenuBarIcon),
            "menuBarDot": String(s.menuBarDot),
            "phonePush": String(!s.ntfyTopic.isEmpty),
            "phoneSelfHosted": String(!s.ntfyTopic.isEmpty && s.ntfyServer != "https://ntfy.sh"),
            "trackIssues": String(s.trackIssues),
            "watchOwnedIssues": String(s.watchOwnedIssues),
            "watchedRepos": UsageData.bucket(s.watchedIssueRepos.count),
            "excludedRepos": UsageData.bucket(s.excludedIssueRepos.count),
            "ignoreBots": String(s.ignoreBots),
            "singleKeyShortcuts": String(s.singleKeyShortcuts),
            "groupAlwaysExpanded": String(s.groupRows == .alwaysExpanded),
            "sessionCleanup": String(s.sessionCleanup),
            "activityDays": String(s.activityDays),
            "retentionDays": String(s.retentionDays),
            "automations": String(automationsEnabled),
            "rules": UsageData.bucket(rules.count),
            "launchAtLogin": String(SMAppService.mainApp.status == .enabled),
        ]
        for c in PopupCase.allCases { out["style" + c.rawValue.capitalized] = s.alertStyle(for: c).rawValue }
        return out
    }
}
