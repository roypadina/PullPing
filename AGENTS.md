# Rule for changes

PullPing has two engines: Swift for the Mac (here, `Sources/`) and C# for Windows, in its own repo [PullPing-Windows](https://github.com/roypadina/PullPing-Windows), which holds this repo as a pinned submodule.

**A change to what the core or the app decides, stores or says is done when both repos have it and both pass the vectors in `vectors/`.** This repo is the source of the shared files (`vectors/`, the test fixtures, the plugin's hooks, monitor and skill): change them here, never in the Windows repo's submodule. Order:

1. Commit here.
2. In the Windows repo: move the pin (`external/PullPing`), change the C# code, run the tests, push.

A fix that starts on Windows: push it, bring it here, then set `twin-seen` here to that Windows commit. Every change here gets a line in the Windows
repo's `MAC-CHANGES.md` (`to do`, `done` or `not for Windows`): the maintainer decides, so ask. A Windows change this app does not need:
move `twin-seen` and say why in the commit. The `Twin` workflow lists the Windows commits nobody has looked at in its run summary, and opens one issue labelled `twin` when one has waited for a day.

`swift test --filter VectorTests` turns red when the Swift code answers differently. When that is meant, write the vectors again with `WRITE_VECTORS=1 swift test --filter VectorTests`, read the diff, and make the C# side follow in its repo. Never edit the files by hand (`vectors/README.md`).
