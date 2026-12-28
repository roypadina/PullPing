#!/usr/bin/env bash
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
exec python3 -E - "$here" "${1:-}" <<'PY'
import json
import os
from pathlib import Path
from queue import Queue
import re
import signal
import subprocess
import sys
from tempfile import TemporaryDirectory
from threading import Thread
from time import monotonic

here = Path(sys.argv[1])
root = here.parents[2]
swift = root / "Sources" / "PullPingCore"
fixtures = root / "Tests" / "PullPingCoreTests" / "Fixtures"
exe = Path(sys.argv[2]).resolve() if sys.argv[2] else here / "bin" / "Debug" / "net10.0" / "fake-github"
if os.name == "nt" and not exe.exists():
    exe = exe.with_suffix(".exe")
world = here / "worlds" / "basic.json"
basic = json.loads(world.read_text(encoding="utf-8"))
primary = basic["accounts"]["mallow"]["token"]
secondary = basic["accounts"]["bramble"]["token"]
refresh_token = basic["accounts"]["bramble"]["refreshToken"]
assert [len(basic[key]) for key in ("accounts", "pullRequests", "issues", "discussions")] == [2, 12, 5, 2]

queries = {}
for file in ("GraphQL.swift", "RefreshDiscussions.swift", "Review.swift", "LastWord.swift"):
    source = (swift / file).read_text(encoding="utf-8")
    for block, single in re.findall(r'static let \w+ = (?:"""\n(.*?)\n    """|"((?:query|mutation) [^"\n]+)")', source, re.S):
        query = re.sub(r"(?m)^    ", "", block) if block else single
        name = re.match(r"(?:query|mutation) (\w+)", query)[1]
        queries[name] = query

# Use both branch strings and the variable declaration from GraphQL.items.
source = (swift / "GraphQL.swift").read_text(encoding="utf-8")
items_source = source.split("static func items", 1)[1]
template_vars = re.search(r'let variables = .*?\{ "([^"]+)"', items_source)[1].replace(r"\($0)", "{index}")
repo_field, discussion_field, issue_field = re.search(
    r'"([^"]+repository\(owner:[^"]+)" \+ .*?\? "([^"]+)"\s*: "([^"]+)"', items_source, re.S
).groups()
repo_field = repo_field.replace(r"\($0)", "{index}")
discussion_field = discussion_field.replace(r"\($0)", "{index}")
issue_field = issue_field.replace(r"\($0)", "{index}")
refs = [("octo-org", "widgets", 11, False), ("octo-org", "widgets", 24, False), ("octo-org", "widgets", 42, True),
        ("octo-org", "missing", 1, False), ("octo-org", "widgets", 999, False)]
items_vars = {}
for index, (owner, repo, number, _) in enumerate(refs):
    items_vars.update({f"o{index}": owner, f"n{index}": repo, f"k{index}": number})
variables = ", ".join(template_vars.replace("{index}", str(i)) for i in range(len(refs)))
fields = "\n".join(
    (repo_field + (discussion_field if discussion else issue_field) + " }").replace("{index}", str(i))
    for i, (_, _, _, discussion) in enumerate(refs)
)
queries["Items"] = f"query Items({variables}) {{\n{fields}\n}}"
searches = dict(re.findall(r'static let (\w+) = "([^"]+)"',
                           (swift / "SearchQueries.swift").read_text(encoding="utf-8")))
tested = set()


def fixture(name):
    return json.loads((fixtures / (name + ".json")).read_text(encoding="utf-8"))


def shape(example, actual, path="data", optional=(), omitted=()):
    """Check fixture field names, nesting and scalar types without coupling scenario data."""
    if path in omitted:
        return
    if example is None or actual is None and path in optional:
        return
    assert type(example) is type(actual), f"{path} expected {type(example).__name__}, got {type(actual).__name__}"
    if isinstance(example, dict):
        for key, value in example.items():
            field = path + "." + key
            if field in omitted:
                assert key not in actual, f"{field} is absent from the current query"
            else:
                assert key in actual, f"{field} missing"
                shape(value, actual[key], field, optional, omitted)
    elif isinstance(example, list):
        assert len(example) <= len(actual), f"{path} has too few example rows"
        for i, value in enumerate(example):
            if isinstance(value, dict) and "__typename" in value:
                variants = [node for node in actual if isinstance(node, dict) and node.get("__typename") == value["__typename"]]
                assert variants, f"{path} missing {value['__typename']}"
                for candidate in variants:
                    try:
                        shape(value, candidate, f"{path}[]", optional, omitted)
                        break
                    except AssertionError as error:
                        mismatch = str(error)
                else:
                    raise AssertionError(mismatch)
            else:
                shape(value, actual[i], f"{path}[]", optional, omitted)


def start(port=0):
    process = subprocess.Popen([str(exe), "--port", str(port), "--world", str(world), "--log", str(log),
                                "--with-stdin"], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                               stderr=err, text=True)
    servers.append(process)
    first = Queue()
    Thread(target=lambda: first.put(process.stdout.readline()), daemon=True).start()
    line = first.get(timeout=5).rstrip()
    match = re.fullmatch(r"listening (http://127\.0\.0\.1:([0-9]+))", line)
    assert match and int(match[2]), f"Unexpected startup output {line!r}; {err_path.read_text()}"
    return process, match[1]


def call(path, *, method="GET", token=primary, body=None, headers=(), expected=200, drop=False, raw=False):
    args = ["curl", "--disable", "--noproxy", "*", "--proto", "=http", "--max-time", "6", "-sS",
            "-X", method, "-D", str(header_path), "-w", "\n%{http_code}", base + path]
    if token:
        args += ["-H", "Authorization: bearer " + token]
    for header in headers:
        args += ["-H", header]
    if isinstance(body, (dict, list)):
        args += ["-H", "Content-Type: application/json", "--data-binary", json.dumps(body)]
    elif body is not None:
        args += ["--data-binary", body]
    result = subprocess.run(args, capture_output=True, text=True, encoding="utf-8")
    if drop:
        assert result.returncode == 52, f"{path} expected an empty connection, curl exited {result.returncode}"
        return
    assert result.returncode == 0, f"{method} {path}: {result.stderr}"
    content, status = result.stdout.rsplit("\n", 1)
    assert int(status) == expected, f"{method} {path}: expected HTTP {expected}, got {status}: {content}"
    fields = dict(re.findall(r"(?m)^([^\r\n:]+):[ \t]*([^\r\n]*)", header_path.read_text(encoding="ascii")))
    return (content if raw else json.loads(content)), {key.lower(): value for key, value in fields.items()}


def post(path, body, **kwargs):
    return call(path, method="POST", body=body, **kwargs)[0]


def control(action, **body):
    return post("/_test/" + action, body, token=None)


def gql(name, *, token=primary, expected=200, **variables):
    tested.add(name)
    try:
        return call("/graphql", method="POST", token=token, body={"query": queries[name], "variables": variables},
                    expected=expected)
    except AssertionError as error:
        raise AssertionError(f"{name}: {error}") from error


def read(name, **variables):
    return gql(name, **variables)[0]["data"]


def ids(container):
    return [node["id"] for node in container["nodes"] if node is not None]


def run():
    me, headers = gql("Me")
    assert me["data"]["viewer"] == {"login": "mallow", "avatarUrl": None}
    assert headers["x-oauth-scopes"] == "repo, read:org"
    assert gql("Me", token=secondary)[1]["x-oauth-scopes"] == ""
    assert call("/user")[0]["login"] == "mallow"
    assert call("/user/installations?per_page=100", token=secondary)[0]["installations"][1]["suspended_at"]
    assert call("/user/teams")[0] == [{"slug": "core", "name": "Widget Core"}]
    assert call("/orgs/octo-org/teams")[0][0]["slug"] == "core"
    assert call("/repos/octo-org/widgets")[0]["default_branch"] == "main"

    discovered = {name: read("Discover", q=query) for name, query in searches.items()}
    shape(fixture("discover")["data"], discovered["involved"])
    assert "PR_1" in ids(discovered["involved"]["search"])
    assert set(ids(discovered["requested"]["search"])) == {"PR_2", "PR_7", "PR_8", "PR_9"}
    assert set(ids(discovered["reviewed"]["search"])) == {"PR_8", "PR_10"}
    assert set(ids(discovered["issues"]["search"])) == {"I_21", "I_22", "I_23"}

    examples = {
        "is:pr is:open archived:false sort:created-desc repo:octo-org/widgets": 10,
        "is:issue is:open archived:false sort:created-desc user:@me repo:octo-org/widgets": 3,
        "is:issue is:open archived:false sort:created-desc user:@me repo:octo-org/widgets -repo:octo-org/widgets": 1,
        "is:pr author:bramble": 5,
        "is:issue assignee:@me": 1,
        "is:issue mentions:@me": 2,
        "is:pr is:closed closed:2027-01-14": 2,
        "is:pr is:closed closed:2027-01-14..2027-01-15": 2,
        "is:pr is:closed closed:>2027-01-14": 0,
    }
    for query, count in examples.items():
        answer = read("Discover", q=query)["search"]
        assert answer["issueCount"] == count, f"{query}: expected {count}, got {answer['issueCount']}"

    stamps = gql("Stamps", ids=["PR_11", "MISSING", "I_24"])[0]
    shape(fixture("stamps")["data"], stamps["data"])
    shape(fixture("stamps")["errors"], stamps["errors"], "errors")
    assert stamps["data"]["nodes"][2]["issueState"] == "CLOSED"

    refresh = read("Refresh", ids=["PR_2", "MISSING", "I_24", "PR_11"], since=None)
    refresh_example = fixture("refresh")["data"]
    timeline_example = refresh_example["nodes"][0]["timelineItems"]["nodes"]
    shape(next(node for node in timeline_example if node["__typename"] == "MergedEvent"),
          refresh["nodes"][3]["timelineItems"]["nodes"][0])
    timeline_example[:] = [node for node in timeline_example if node["__typename"] != "MergedEvent"]
    shape(refresh_example, refresh, optional=("data.nodes[].author.avatarUrl",))
    pull = refresh["nodes"][0]
    assert pull["commits"]["totalCount"] == 1 and pull["viewerLatestReview"]["state"] == "PENDING"
    assert {node["__typename"] for node in pull["timelineItems"]["nodes"]} >= {"LabeledEvent", "UnlabeledEvent"}
    assert refresh["nodes"][2]["timelineItems"]["nodes"][0]["stateReason"] == "COMPLETED"
    more_recent = read("Refresh", ids=["PR_2"], since="2027-01-14T10:00:00Z")["nodes"][0]["timelineItems"]["nodes"]
    assert all((entry.get("createdAt") or entry.get("submittedAt") or "9999") >= "2027-01-14T10:00:00Z" for entry in more_recent)
    auto = read("Refresh", token=secondary, ids=["PR_6"], since=None)
    # Older fixtures can omit requested fields and show different nullable states in each scenario.
    shape({"nodes": [fixture("refresh-070")["data"]["nodes"][0]], "rateLimit": fixture("refresh-070")["data"]["rateLimit"]},
          auto)
    assert [review["fullDatabaseId"] for review in auto["nodes"][0]["latestOpinionatedReviews"]["nodes"]] == ["311", "306"]

    open_discussions = read("DiscoverDiscussions", q="is:open sort:updated-desc user:@me repo:octo-org/widgets", after=None)
    assert ids(open_discussions["search"]) == ["D_41"]
    discussion_stamps = read("DiscussionStamps", ids=["D_42", "MISSING"])
    assert discussion_stamps["nodes"][0]["isAnswered"] and discussion_stamps["nodes"][1] is None
    discussions = read("RefreshDiscussions", ids=["D_42", "MISSING"])
    shape(fixture("refresh-discussions")["data"], discussions, omitted=("data.nodes[].url",))
    thread = read("DiscussionThread", id="D_42")["node"]
    assert thread["answer"]["body"] == "Set version in widgets.json."
    assert thread["comments"]["nodes"][1]["isAnswer"] is True and thread["closed"] is True
    assert [comment["author"]["__typename"] for comment in read("LastWords", ids=["I_21"])["nodes"][0]["comments"]["nodes"]] == ["User", "Bot"]
    assert any(review["comments"]["nodes"] for review in read("Discussion", id="PR_2")["node"]["reviews"]["nodes"])
    assert read("IssueDiscussion", id="I_23")["node"]["repository"]["labels"]["nodes"][0] == {"name": "bug"}
    cleanup = gql("Items", **items_vars)[0]
    assert "rateLimit" not in cleanup["data"] and len(cleanup["errors"]) == 2
    assert cleanup["data"]["i0"]["issueOrPullRequest"]["state"] == "MERGED"
    assert cleanup["data"]["i1"]["issueOrPullRequest"]["issueState"] == "CLOSED"
    assert cleanup["data"]["i2"]["discussion"]["closed"] and cleanup["data"]["i3"] is None

    head = read("Head", id="PR_8")["node"]
    pull_path = "/repos/octo-org/widgets/pulls/"
    assert call(pull_path + "8")[0]["head"]["sha"] == head["headRefOid"]
    commits = call(pull_path + "8/commits?per_page=1&page=2")[0]
    assert len(commits) == 1 and commits[0]["sha"] == head["headRefOid"] and commits[0]["author"]["login"] == "bramble"
    assert call(pull_path + "8/reviews/308")[0]["commit_id"] == "0000000a1b2c3"
    requested = call(pull_path + "2/requested_reviewers")[0]
    assert requested["teams"][0]["slug"] == "core"
    diff, media = call(pull_path + "2", headers=["Accept: application/vnd.github.diff"], raw=True)
    assert "+cache=12" in diff and media["content-type"].startswith("application/vnd.github.diff")

    # A patch adds keyed records while preserving their neighbors and advances the stamp.
    control("time", time="2027-01-15T13:00:00Z")
    control("patch", pullRequests={"PR_8": {
        "comments": {"IC_PATCH": {"body": "Updated @mallow", "author": "bramble"}},
        "commits": {"nexthead": {"author": "bramble", "committedDate": "2027-01-15T13:00:00Z"}},
        "checks": {"build": {"conclusion": "FAILURE"}},
        "reviewRequests": ["mallow", "thimble"]
    }, "PR_12": {"state": "MERGED", "mergedAt": "2027-01-15T13:00:00Z", "closedAt": None}})
    changed = read("Refresh", ids=["PR_8", "PR_12"], since=None)["nodes"]
    assert changed[0]["updatedAt"] == "2027-01-15T13:00:00Z" and changed[0]["headRefOid"] == "nexthead"
    assert changed[0]["statusCheckRollup"]["state"] == "FAILURE" and changed[0]["commits"]["totalCount"] == 3
    assert changed[0]["reviewRequests"]["nodes"][1]["requestedReviewer"]["login"] == "thimble"
    assert any(event["id"] == "IC_PATCH" for event in changed[0]["timelineItems"]["nodes"])
    assert changed[1]["mergedAt"] == changed[1]["closedAt"] == "2027-01-15T13:00:00Z"

    control("patch", repositories={"octo-org/vault": {"private": True}}, accounts={
        "thimble": {"kind": "fine-grained", "token": "github_pat_fake_thimble"},
    }, pullRequests={"PR_201": {"repo": "octo-org/vault", "number": 201, "author": "bramble",
                               "commits": {"hiddenoid": {"author": "bramble"}}, "reviewRequests": ["octo-org/core"]}})
    private = gql("Refresh", token=secondary, ids=["PR_201"], since=None)[0]
    assert private["data"]["nodes"][0]["commits"] == {"totalCount": 1, "nodes": []}
    assert any(error["path"][-1] == "requestedReviewer" for error in private["errors"])
    assert read("Stamps", ids=["PR_201"])["nodes"] == [None]
    assert "x-oauth-scopes" not in call("/user", token="github_pat_fake_thimble")[1]
    assert call("/repos/octo-org/vault/pulls/201/commits", token=secondary)[0][0]["sha"] == "hiddenoid"

    paging_rows = {f"P_{i:03}": {"repo": "octo-org/widgets", "number": i, "author": "thimble"} for i in range(1000, 1102)}
    old_comments = {f"IC_{i:03}": {"author": "thimble", "body": str(i), "createdAt": "2027-01-15T12:00:00Z"} for i in range(55)}
    more_discussions = {f"MORE_{i}": {"repo": "mallow/workbench", "number": i, "author": "mallow"} for i in range(1200, 1301)}
    control("patch", pullRequests={**paging_rows, "PR_8": {"comments": old_comments}}, discussions=more_discussions)
    query = "is:pr is:open author:thimble repo:octo-org/widgets"
    first = read("Discover", q=query)["search"]
    assert first["issueCount"] == 102 and len(first["nodes"]) == 100 and first["pageInfo"]["hasNextPage"]
    page = read("Page", q=query, after=first["pageInfo"]["endCursor"])
    shape(fixture("page")["data"], page)
    assert set(ids(first)).isdisjoint(ids(page["search"])) and len(page["search"]["nodes"]) == 2
    q = "is:open sort:updated-desc user:@me"
    first = read("DiscoverDiscussions", q=q, after=None)["search"]
    second = read("DiscoverDiscussions", q=q, after=first["pageInfo"]["endCursor"])["search"]
    assert first["discussionCount"] == second["discussionCount"] == 102
    assert len(first["nodes"]) == 100 and len(second["nodes"]) == 2
    timeline = read("Refresh", ids=["PR_8"], since="2027-01-15T12:00:00Z")["nodes"][0]["timelineItems"]
    tail = read("Refresh", ids=["PR_8"], since="2027-01-15T12:00:00Z", after=timeline["pageInfo"]["endCursor"])
    assert len(timeline["nodes"]) == 50 and len(tail["nodes"][0]["timelineItems"]["nodes"]) == 6

    late_notes = {
        f"LATE_{i}": {"author": "bramble", "body": f"Note {i}", "createdAt": "2027-01-15T13:00:00Z"}
        for i in range(101)
    }
    late_replies = {
        f"REPLY_{i}": {"author": "thimble", "body": f"Reply {i}", "createdAt": "2027-01-15T13:00:00Z"}
        for i in range(12)
    }
    control("patch",
            issues={"I_21": {"comments": late_notes}},
            discussions={"D_42": {"comments": {**late_notes, "LATE_100": {"replies": late_replies}}}})
    words = read("LastWords", ids=["I_21"])["nodes"][0]["comments"]
    assert words["totalCount"] == 103 and len(words["nodes"]) == 5
    snapshot = read("RefreshDiscussions", ids=["D_42"])["nodes"][0]["comments"]
    assert snapshot["totalCount"] == 104 and len(snapshot["nodes"]) == 20
    replies = snapshot["nodes"][-1]["replies"]
    assert replies["totalCount"] == 12 and ids(replies) == [f"REPLY_{i}" for i in range(2, 12)], replies
    old_answer = read("DiscussionThread", id="D_42")["node"]
    assert old_answer["answer"]["body"] == "Set version in widgets.json."
    assert len(old_answer["comments"]["nodes"]) == 100 and not any(
        comment["isAnswer"] for comment in old_answer["comments"]["nodes"]
    )

    review = {"pullRequestId": "PR_8", "commitOID": "nexthead", "event": "APPROVE", "body": "Ready to ship."}
    assert read("AddReview", input=review)["addPullRequestReview"]["pullRequestReview"]["state"] == "APPROVED"
    assert read("AddComment", input={"subjectId": "I_23", "body": "Investigating."})["addComment"]["commentEdge"]["node"]["url"]
    assert read("AddDiscussionComment", input={"discussionId": "D_41", "body": "Let's try that."})["addDiscussionComment"]["comment"]["url"]
    assert read("Posted", id="PR_8")["node"]["viewerLatestReview"]["body"] == "Ready to ship."
    assert read("Posted", id="D_41")["node"]["comments"]["nodes"][-1] | {"createdAt": ""} == {"body": "Let's try that.", "createdAt": "", "viewerDidAuthor": True}
    denied = gql("AddDiscussionComment", token=secondary, input={"discussionId": "D_41", "body": "Denied."})[0]
    assert denied["errors"][0]["type"] == "FORBIDDEN"
    assert read("Head", id="PR_8")["node"]["headRefOid"] == "nexthead"
    assert read("Refresh", ids=["PR_8"], since=None)["nodes"][0]["viewerLatestReview"]["state"] == "APPROVED"
    assert read("LastWords", ids=["I_23"])["nodes"][0]["comments"]["nodes"][-1]["author"]["login"] == "mallow"
    rest_review = post(pull_path + "7/reviews", {"event": "COMMENT", "body": "REST note."})
    assert rest_review["state"] == "COMMENTED"
    rest_comment = post("/repos/octo-org/widgets/issues/22/comments", {"body": "REST reply."}, expected=201)
    assert rest_comment["html_url"]
    assert [row["kind"] for row in call("/_test/posts", token=None)[0]] == [
        "review", "comment", "discussion-comment", "review", "comment",
    ]

    control("fail", kind=502, count=2, operation="Me")
    gql("Me", expected=502)
    assert call("/user")[0]["login"] == "mallow"
    gql("Me", expected=502)
    gql("Me")
    for status in (401, 500):
        control("fail", kind=status)
        gql("Me", expected=status)
    control("fail", kind=403)
    blocked, headers = gql("Me", expected=403)
    assert "SAML" in blocked["errors"][0]["message"] and headers["x-github-sso"] == "required"
    control("fail", kind="rate-limited")
    limited, headers = gql("Me", expected=403)
    assert limited["errors"][0]["type"] == "RATE_LIMITED" and headers["x-ratelimit-remaining"] == "0"
    assert int(headers["x-ratelimit-reset"]) > 0
    control("fail", kind="drop")
    call("/user", drop=True)
    control("slow", milliseconds=150, path="/user")
    started = monotonic()
    call("/user")
    assert monotonic() - started >= .15
    control("patch", rateLimit={"remaining": 1})
    assert read("Me")["rateLimit"]["remaining"] == 0
    gql("Me", expected=403)
    gql("Items", expected=403, **items_vars)
    control("time", time="2027-01-15T14:01:00Z")
    assert read("Me")["rateLimit"]["resetAt"] == "2027-01-15T15:01:00Z"

    def oauth(form):
        return post("/login/oauth/access_token", form, token=None, headers=["Accept: application/json"])

    def start_device():
        return post("/login/device/code", "client_id=fake-client&scope=repo%20read:org", token=None,
                    headers=["Accept: application/json"])

    device = start_device()
    assert device["verification_uri"] == base + "/login/device" and device["interval"] == 1
    call("/login/device", token=None, raw=True)
    grant = "client_id=fake-client&grant_type=urn:ietf:params:oauth:grant-type:device_code&device_code=" + device["device_code"]
    assert oauth(grant)["error"] == "authorization_pending"
    control("approve-device", userCode=device["user_code"], account="bramble")
    signed = oauth(grant)
    assert signed["access_token"] == secondary and signed["refresh_token"] == refresh_token
    assert oauth(grant)["error"] == "expired_token"
    control("expire-token", account="bramble")
    call("/user", token=secondary, expected=401)
    renewal = "client_id=fake-client&grant_type=refresh_token&refresh_token="
    assert oauth(renewal + "bad")["error"] == "bad_refresh_token"
    renewed = oauth(renewal + refresh_token)
    assert renewed["access_token"].startswith("ghu_") and renewed["refresh_token"] != refresh_token
    assert call("/user", token=renewed["access_token"])[0]["login"] == "bramble"
    call("/user", token=secondary, expected=401)
    assert oauth(renewal + refresh_token)["error"] == "bad_refresh_token"
    expiring = start_device()
    control("time", time="2027-01-15T14:17:00Z")
    assert oauth(grant.rsplit("=", 1)[0] + "=" + expiring["device_code"])["error"] == "expired_token"

    assert post("/", {"topic": "pullping", "title": "Quick note", "message": "Widgets", "tags": ["pullping"]})["id"]
    assert post("/pullping-fallback", "Plain message", token=None,
                headers=["Transfer-Encoding: chunked", "Expect: 100-continue"])["id"]
    assert [record["message"] for record in call("/_test/ntfy", token=None)[0]] == ["Widgets", "Plain message"]
    unknown = post("/graphql", {"query": "query UnknownThing { viewer { login } }"}, expected=501)
    assert "UnknownThing" in unknown["message"]
    assert "/missing-route" in call("/missing-route", expected=501)[0]["message"]
    assert "/missing-route" in post("/missing-route", {}, expected=501)["message"]
    journal = call("/_test/requests", token=None)[0]
    assert any(row.get("operation") == "Page" and row.get("search") == query for row in journal)
    assert any(row.get("path") == "/<topic>" for row in journal)
    log_text = log.read_text(encoding="utf-8")
    assert "UnknownThing" in log_text and "/missing-route" in log_text
    for secret in (primary, secondary, refresh_token, renewed["access_token"], renewed["refresh_token"], device["device_code"]):
        assert secret not in log_text and secret not in json.dumps(journal), "Credentials leaked into the request log"
    assert tested == queries.keys(), f"Swift operations without curl coverage: {queries.keys() - tested}"


with TemporaryDirectory(prefix="fake-github-") as folder:
    folder = Path(folder)
    log = folder / "requests.log"
    header_path = folder / "headers"
    err_path = folder / "stderr"
    servers = []
    with err_path.open("w", encoding="utf-8") as err:
        try:
            server, base = start()
            run()
            server.stdin.close()
            assert server.wait(timeout=5) == 0, "Server did not exit cleanly on stdin EOF"
            if os.name != "nt":
                restarted, address = start(int(base.rsplit(":", 1)[1]))
                assert address == base, "Server ignored the explicit port"
                restarted.send_signal(signal.SIGINT)
                assert restarted.wait(timeout=5) == 0, "Server did not exit cleanly on SIGINT"
        finally:
            for server in servers:
                if server.poll() is None:
                    server.terminate()
                    try:
                        server.wait(timeout=3)
                    except subprocess.TimeoutExpired:
                        server.kill()
                        server.wait()

print(f"fake-github selftest passed ({len(tested)} Swift GraphQL operations, REST, controls, ntfy, and shutdown)")
PY
