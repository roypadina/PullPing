# Vectors

What the core of PullPing answers for a list of inputs. The Mac app (`Sources/PullPingCore`) and the Windows app (`src/Core` in [PullPing-Windows](https://github.com/roypadina/PullPing-Windows)) are two engines that must decide, store and say the same. A Swift test builds every case here from the real code and compares it with these files; the tests of the Windows app read the files from here and compare their own answers.

| File | What |
|---|---|
| `codec-state.json` | `state.json` texts, read and written again |
| `codec-automations.json` | `automations.json` texts, old versions and broken ones too |
| `codec-settings.json` | the settings blob and the accounts |
| `codec-live-activity.json` | files of the live folder, activity lines, requests, drafts |
| `texts.json` | every built-in prompt, note, frame, label and notice by a key |
| `matcher.json` | which rules a check starts, offers, queues or skips, and why |
| `attention.json` | what is new on an item, what counts and what needs me |
| `text-rules.json` | cleaning, cutting, placeholders, valid names, references, mentions, pop-up text |
| `prompts.json` | whole prompts, delivery lines and event ids |
| `settings-catalog.json` | every setting with its type, allowed values, default and help, and checked values |

## Form

`{"about": "...", "cases": [{"name", "input", "expected"}]}`. `about` says how to read the file: what `input` holds and what `expected` is.

- Records in an input have the form in which the app stores them. The time is always part of the input.
- `"machine": true` on a case: its text names the Mac, one of its apps or its menu bar. The Windows app uses its own words there; every other text is the same, character for character.
- What Swift writes in no fixed order (sets, and keys where the encoder does not sort them) is sorted by its bytes. A codec case says so in `order`; the other side sorts its sets too before it compares.
- Characters a reader could not see are written as `\uXXXX`.
- Compare texts by code units. Swift's `==` takes two spellings of é for one; the test does not.
- Left out: launch scripts, terminal lines, locks, dates in the user's language, and the few answers that hang on the order of a Swift dictionary.

## Change them

Never by hand. When a change to the app is meant to change an answer:

```bash
WRITE_VECTORS=1 swift test --filter VectorTests   # writes the files
swift test --filter VectorTests                   # compares them
```

Read the diff: every changed line is something the Windows side has to follow (`AGENTS.md`). A new case goes into `Tests/PullPingCoreTests/VectorTests.swift`. Names and repositories in it are made up.
