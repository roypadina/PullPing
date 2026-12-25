import PullPingCore
import SwiftUI

/// Settings: discussions on or off, and what Waiting for My Reply counts. In Notifications until the Repositories tab can take it
/// (move this one line there).
struct DiscussionSettings: View {
    @Bindable var store: Store

    var body: some View {
        Section {
            Toggle("Track discussions in watched repositories", isOn: $store.settings.trackDiscussions).controlSize(.mini)
                .onChange(of: store.settings.trackDiscussions) { store.refresh() }  // the next poll adds or drops them
        } header: {
            Text("Discussions")
        } footer: {
            Text("Watched repositories are set in Settings › Repositories: your own (Track Issues in My Repositories) and Other Repositories, without Excluded Repositories. A fine-grained token needs “Discussions: Read”.").formFooter()
        }
        Section {
            Toggle("Count issues opened by bots", isOn: $store.settings.countBotIssues).controlSize(.mini)
                .onChange(of: store.settings.countBotIssues) { store.applyBotIssues() }
        } header: {
            Text("Waiting for My Reply")
        } footer: {
            Text("Lists an issue in your repositories that a bot opened and nobody answered, such as a bug report an app filed.").formFooter()
        }
    }
}
