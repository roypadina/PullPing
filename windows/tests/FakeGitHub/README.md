# Fake GitHub

From `windows/`, build and start the standalone server.

```sh
dotnet build tests/FakeGitHub -v q -m:1 --disable-build-servers
dotnet tests/FakeGitHub/bin/Debug/net10.0/fake-github.dll --port 0 --world tests/FakeGitHub/worlds/basic.json
```

The first stdout line is `listening http://127.0.0.1:<port>`. Use that address for GitHub API, device sign-in and ntfy calls in a test. Port `0` asks the OS for a free port. Ctrl+C stops the server. With `--with-stdin`, a launcher can keep the stdin pipe open and close it at teardown. `--log <file>` appends a JSON line for each app request and each unmatched route or operation. Without a log file, unmatched calls go to stderr. The server only listens on IPv4 loopback.

Run `tests/FakeGitHub/selftest.sh` after building. It needs Bash, Python 3 and curl. An optional first argument selects a different built executable. It extracts each query and mutation from the Swift source, exercises it with curl and compares the response fields and types with the Swift fixtures. It also checks REST, faults and delays, paging, writes, device approval and token rotation, ntfy, and process shutdown.

## World file

The world is a JSON object. Keys of record objects supply the IDs. Use fake tokens and whole-second UTC timestamps such as `2027-01-15T12:00:00Z`. The world and writes live in memory for one run.

| Top-level key | Contents |
| --- | --- |
| `time` | Fixed server clock. With this key omitted, the server uses UTC wall time until `/_test/time` sets it. |
| `people` | By login. Optional `name`, `avatarUrl` and `type` (`User` by default, or e.g. `Bot`). A missing author login on an item or comment represents a deleted author. |
| `accounts` | By viewer login. Use `token` and `kind` (`classic`, `fine-grained`, or `app`). Classic tokens return `scopes` in `X-OAuth-Scopes`. App tokens return an empty header and should start with `ghu_` or `ghs_` so PullPing recognizes their kind. Fine-grained tokens omit the header. |
| `repositories` | By `owner/name`. Optional `defaultBranch` (defaults to `main`), `private`, `archived`, `readers` (logins), `labels` (names), and `teams` (by slug, each with optional `name` and `members` logins). |
| `pullRequests`, `issues`, `discussions` | By global node ID. Each item needs a `repo` naming a repository and a numeric `number`. |
| `rateLimit` | Optional `remaining` points per account per window (default 5000) and initial `resetAt` (default one hour from startup). Each GraphQL operation costs one point. A new one-hour window starts when a request reaches the reset time. Patching this object starts a new budget. |
| `ntfyTopics` | List of accepted topic names. POST a JSON message with a `topic` to `/`, or POST JSON or plain text to `/<topic>`. |

An account can define `refreshToken`, `clientId` to bind device approval and refresh to a client, and `installations` keyed by owner. An installation with `suspendedAt` is suspended. Use `enterprise: true` to return a slug in place of a login. Private repositories are visible to their owner, their listed readers, and accounts with an active installation for the owner. Account `permissions` can set any of the following flags.

- `contents: false` hides GraphQL commit details and the default branch on private repositories. Their REST fallbacks still work.
- `members: false` leaves GraphQL team review requests unresolved with partial-data errors. `restMembers: false` also refuses the requested-reviewers fallback.
- `discussions: false` refuses discussion reads and writes.
- `pullRequestsWrite`, `issuesWrite` and `discussionsWrite` control posts. They default to false for app accounts and true for the other kinds.

### Item records

- Common fields are `title`, `author` (login), `body`, `createdAt`, `updatedAt`, optional `closedAt` and optional `url`. If omitted, `createdAt` defaults to the startup clock and `updatedAt` to `createdAt`. The server supplies canonical GitHub links from repository and number.
- Pull requests and issues accept `state` (default `OPEN`, also `CLOSED`, plus `MERGED` for pull requests), `assignees`, `labels`, and optional extra `mentions`, all lists of strings except `state`. Issues can set `stateReason`. If a closed or merged item has no `closedAt`, its merge or update date supplies it.
- `comments` is an object keyed by comment ID. Each record accepts `author`, `body`, `createdAt` (defaults to the item's update date), and optional numeric `databaseId` or explicit `url` for links. A discussion comment can have `replies` with the same record shape.
- `timeline` adds records keyed by event ID. Give each an event `type` as named in the Swift `Refresh` fragments, `actor`, `createdAt`, and where applicable `label` (a name), `currentTitle`, `afterOid` or `stateReason`. Comments and reviews are included automatically. `Refresh` filters the chronological timeline by inclusive `since` and pages 50 records at a time.
- Pull requests can set `isDraft`, `mergedAt`, `reviewDecision`, `mergeStateStatus`, `isInMergeQueue`, `autoMergeEnabledAt`, `headRefName`, `baseRefName`, `diff` and optional `diffStatus` (406 or 422). `commits` is keyed by SHA. Records accept `author` (login), `authorName` (free text), `committedDate`, and `message`. The newest commit is the head unless the pull request supplies `headRefOid`. Records with equal dates keep their file order.
- `reviewRequests` is a list of logins or `owner/team-slug` strings. A team request matches `review-requested:@me` for a listed member. `reviews` is keyed by review ID. Each review accepts a numeric `databaseId`, `author`, `state`, `commitOid`, `submittedAt`, `body`, and an optional `comments` array of inline `path`, `line`, `body`, and `author` records.
- `checks` is keyed by check ID. A `CheckRun` accepts `name`, `conclusion`, `status`, `detailsUrl`, `startedAt`, `completedAt`, and optional `checkSuite` with `status` and `workflowRun` (`runNumber`, `event`, and `workflow.id`). With `type: "StatusContext"`, use `context`, `state`, `targetUrl` and `createdAt`. The rollup uses failure before pending before success. Use `checkState` to explicitly set the rollup.
- Discussions use `closed`, `locked`, `stateReason`, `category` (with `name` and `isAnswerable`), and optional `viewerCanClose` and `viewerCanReopen`. Set `answerId` to any comment or reply ID and use `answerChosenAt` and `answerChosenBy` for the answer event.

See [worlds/basic.json](worlds/basic.json) for two accounts, 12 pull requests, five issues, and two discussions. The sample covers draft, fix, ready to merge, waiting on review, CI or merge, requested review, re-review, team review, reviewed, merged and closed. Try the second account for watch-only pulls and the watch search `user:@me repo:octo-org/widgets` for both sample repositories under the first account.

### Search and writes

Search supports PullPing's `is:`, `archived:`, `author:`, `assignee:`, `review-requested:`, `reviewed-by:`, `mentions:`, `involves:`, `repo:`, `user:`, and date qualifiers, with `@me` resolved from the token. Positive repo and owner qualifiers form a union. Negative qualifiers exclude matches. Dates accept a day, ISO timestamp, comparisons, and ranges such as `closed:2027-01-12..2027-01-15`. Search pages hold 100 results in the requested creation or update order. Default order is most recently updated. Cursors are deterministic offsets.

GraphQL writes use the same payloads as PullPing. The REST equivalents are `POST /repos/<owner>/<repo>/pulls/<number>/reviews` and `POST /repos/<owner>/<repo>/issues/<number>/comments`. Successful reviews and comments appear in subsequent reads, and a submitted review clears that user's direct review request. The fake implements the app's request and response surface. Search ranking, permissions, and device flow use the world rules above.

## Controls

Send JSON to the following endpoints. Controls need no token and are independent of scheduled faults and delays.

| POST path | JSON body and effect |
| --- | --- |
| `/_test/patch` | World fields to merge. Objects merge by key, arrays and scalar values replace, and null removes a key. An existing item changed without an explicit `updatedAt` is stamped with the server time. |
| `/_test/fail` | `{"kind":502,"count":2,"operation":"Refresh"}`. Supported kinds are `401`, `403` (SAML error and SSO header), `500`, `502`, `"drop"` and `"rate-limited"`. Optionally restrict matching by GraphQL `operation` and/or URL `path`. Default count is one. |
| `/_test/slow` | `{"milliseconds":250,"count":1,"path":"/user"}`. The same filters apply. Each matching request consumes a delay and a failure independently before it is processed. |
| `/_test/approve-device` | `{"userCode":"TEST-0001","account":"bramble"}`. Approves an active device code and returns that account's token pair on the next OAuth poll. Omit `userCode` to use the latest active code. Use `"deny":true` to deny it. |
| `/_test/expire-token` | `{"account":"bramble"}`. Further use of its access token returns 401. The correct refresh token can be exchanged once for a new pair. |
| `/_test/time` | `{"time":"2027-01-15T13:00:00Z"}`. Sets the clock used by controls, posts, device code expiry, and rate limits. |

For example, after advancing the clock, POST the following to `/_test/patch` to make a push, check failure, comment and review request visible together.

```json
{
  "pullRequests": {
    "PR_8": {
      "commits": { "fb12345": { "author": "bramble", "committedDate": "2027-01-15T13:00:00Z" } },
      "checks": { "build": { "conclusion": "FAILURE", "completedAt": "2027-01-15T13:00:00Z" } },
      "comments": { "IC_PUSH": { "author": "bramble", "createdAt": "2027-01-15T13:00:00Z", "body": "Ready for another look." } },
      "reviewRequests": ["mallow"]
    },
    "PR_12": { "state": "MERGED", "closedAt": "2027-01-15T13:00:00Z", "mergedAt": "2027-01-15T13:00:00Z" }
  }
}
```

- `GET /_test/requests` returns app requests in arrival order, with method, path, GraphQL operation or search and selected IDs where applicable. It omits credentials, OAuth forms, and post bodies.
- `GET /_test/posts` returns successful reviews and comments with their `kind`, `account`, `subjectId`, `repo`, `number`, `id`, `body`, `url`, and `createdAt`. Reviews also give `event` and `commitOID`.
- `GET /_test/ntfy` returns accepted ntfy messages. The request log represents named topic paths as `/<topic>`.
