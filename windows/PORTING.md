# The Windows app: rules

PullPing for Windows is a second engine in C# (`windows/src/Core`), the app's own logic without a window (`windows/src/AppModel`), a command line (`windows/src/Cli`) and a WPF app (`windows/src/App`). The Swift code of the Mac app is the reference: same decisions, same stored forms, same command line, same words. A change to what the app decides is done when both sides have it and both pass the vectors.

## Shape
- One C# file per Swift file, same name, same order inside, same names in C# case (`needReason` -> `NeedReason`). A later Swift diff then shows where the C# change goes. A Swift enum used as a namespace becomes a static class. Everything is `internal`.
- Port behaviour, not syntax. Keep the comments that say why. No features, options or abstractions that Swift does not have.
- `Core`, `AppModel` and `Cli` build and are tested on macOS too. Windows parts sit behind `OperatingSystem.IsWindows()`.
- No packages. No reflection (JSON by hand, see below).
- `Store` (AppModel) is what Swift's `@MainActor` class is: used on one thread only, the one with the app's `SynchronizationContext`. After an `await` it is back there. Slow work goes to `Task.Run` and touches no state. Never `ConfigureAwait(false)`, `.Result` or `.Wait()`. Its checks against starting twice rest on this.
- Swift actors (`Poller`): `Actor` in `Actor.cs`. Between two awaits nothing else runs, so add no await that Swift does not have.

## Values
- Swift structs are copied, C# classes are shared: stored and passed types are `sealed record` with `init` or `set` properties and are changed with `with { … }`. Lists, sets and dictionaries in them are `ValueList`, `ValueSet`, `ValueMap` (`Values.cs`): `==` on a record compares whole values, as in Swift. Only `AutomationFile` and `TrackedState` have settable properties: `Mutate` and `Update` hand out a copy. Swift `inout` on a value is `ref`.
- `Date` -> `DateTimeOffset` (UTC), `TimeInterval` -> `double` seconds, `UUID` -> `Guid`, `Int` -> `long` only for sizes and epoch numbers, else `int`; `Int32` pids -> `int`.
- `Date.distantPast` is `DateTimeOffset.MinValue`. Swift goes below it, .NET throws: add and subtract through `Dates.Plus`.
- `now` is a parameter wherever Swift has it.
- `sorted` in Swift keeps equal items in order: `OrderBy`, never `List.Sort`. `max(by:)`/`min(by:)` give the first of equal items: `MaxBy`/`MinBy` do too.
- Dictionaries and sets have no order. Where Swift sorts, sort the same way.

## Text
- Texts shown to people or agents are copied character for character. Words about the machine change through `Words` only ("this Mac" -> "this PC", "menu bar" -> "system tray", "keychain" -> "Windows"). Built-in prompts, notes and frames never change: a stored prompt equal to an old default is replaced on load.
- `count` and `prefix` on a String are about what a person sees as one character: `Text.Count`, `Text.Prefix`. `utf8.count` and byte caps are bytes.
- Compare and sort ids, logins, repositories and paths with `StringComparison.Ordinal`; lower case with `ToLowerInvariant`; `caseInsensitiveCompare` -> `OrdinalIgnoreCase` on `Text.Canonical`. Swift's `==` treats two spellings of é as equal: `Text.Same` where the text comes from people.
- `\r\n` is ONE character in Swift: `split(separator: "\n")` does not split there. Port what Swift does, except in `DiffLines.parse`, where Windows does the right thing (a line ends at `\n`, a `\r` before it goes).
- `.whitespaces` trims spaces, tabs and U+200B, not line ends: `Text.TrimSpaces`. `.whitespacesAndNewlines`: `Text.Trim`.
- Regular expressions: a whole match is `\A(?:…)\z` (`$` also matches before a last line end). `[0-9]`, never `\d`. `RegexOptions.CultureInvariant`. ICU's `(?m)^` and `$` also stop at `\r`, U+0085, U+2028. Long input gets a time limit.
- Numbers and dates in stored or machine-read text: invariant culture. For people: the user's culture, as Swift does.
- Paths: absolute is `Path.IsPathFullyQualified`; `~`, `~/` and `~\` expand; compare without case and with both slashes; `/c/Users/x` in a transcript is `C:\Users\x` (`Paths`).

## JSON (`Json.cs`)
- Written and read by hand through the helpers; `JsonNode` is the only tree. The stored form equals the Mac's: keys and their order, two spaces, `"key" : value`, an empty list as `[`, empty line, `]`. `/` is escaped where the Swift encoder escapes it. Letters stay letters (no `\u05D0`).
- Two key orders: `Order.Bytes` (Swift's encoder) and `Order.Names` (JSONSerialization: without case, numbers by value).
- GUIDs are written in upper case, in JSON and in every string built from one. Dictionaries keyed by a GUID are lists `[key, value, …]`.
- Four date forms: ISO 8601 whole seconds, cut not rounded (state, rules, activity, requests, drafts); seconds since 2001 (settings); seconds since 1970 with a fraction (live); milliseconds since 1970 (Claude's files).
- Nil is left out, `false` is written, with the exceptions named in the contract.
- Lenient where Swift is lenient, strict where it throws. A value that does not decode never crashes: reading a broken string from a `JsonNode` throws `InvalidOperationException`, so go through the helpers.
- `KeepsUnknown` lists keep entries they cannot read and write them back.

## Files, programs, secrets
- Only `Files.cs` touches files of the app: `Read`, `Write`, `Replace`, `Claim`, `Delete`, `Lock`. Read its comment first. Decide by which files exist, never by the error of a move.
- Under a lock: read again, check again, save, and only then act. A lock or a save that fails means that nothing starts.
- Nothing may depend on clean-up code: Windows ends programs without running it.
- Other programs: `IProcesses` for facts, `ProcessStartInfo.ArgumentList` to start one. Never a shell, never a `.cmd`/`.bat` with text in its arguments.
- Text from GitHub never becomes a file name, a folder, a program, an option or a log line of its own.
- Tokens: `ISecretStore`. Never in a log, an error, an argument, a test name or a stored file of another kind.
- Every request to GitHub goes through `IHttp` with addresses from `GitHubServer`. Another address than GitHub's is taken only when it is this computer (loopback) and `PULLPING_HOME` names a test folder.

## Tests
- xunit v3. `windows/tests/Core` and `windows/tests/AppModel`: one file per Swift test file, same test names in C# case, every assertion kept. What cannot apply is listed at the top of the file with the reason. A test is never weakened to pass: say so instead.
- Fixtures: `Fixture.Read("refresh")`. Vectors: `Vector.Cases("events")`.
- One class: `windows/tests/Core/bin/Debug/net10.0/PullPing.Core.Tests --filter-class '*FilesTests'`.
- Folders come from `TestFolder`, with a space and a Hebrew letter in the name. Never the real home, `~/.claude`, `~/.codex`, GitHub, a real `gh` or a real agent.
- No names, hosts or folders of real people or test machines in this repository. Made-up logins and `octo-org/widgets`.
