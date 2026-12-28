using System.Text;
using System.Text.Json.Nodes;
using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class VectorTests : IDisposable
{
    private readonly TestFolder folder = new();

    public void Dispose() => folder.Dispose();

    [Fact]
    public void TestCodecState() => Codec("codec-state", (_, text) => Encoding.UTF8.GetString(StateStore.Encode(StateStore.Decode(text))), _ => "keys and sets");

    [Fact]
    public void TestCodecAutomations() => Codec("codec-automations", (_, text) => Vector.MacDefaults(Encoding.UTF8.GetString(AutomationStore.Encode(AutomationStore.Decode(text)))), _ => "sets",
        only: one => one.Name != "a file without targets: from the apps in use");  // the default terminal is another one here, so Terminal gets a target of its own

    [Fact]
    public void TestCodecSettings() => Codec("codec-settings", (kind, text) => Json.Write(kind switch
    {
        "settings" => AppSettings.FromJson(Json.Parse(text)).ToJson(),
        "accounts" => new JsonArray(Json.List(Json.Parse(text), Account.FromJson).Select(account => account.ToJson()).ToArray()),
        _ => throw new InvalidDataException(kind),
    }, JsonStyle.Compact), kind => kind == "accounts" ? "keys" : "keys and sets");

    [Fact]
    public void TestCodecLiveActivity() => Vector.Each("codec-live-activity", one =>
    {
        var input = Json.Object(one.Input);
        var kind = Json.Text(input["kind"]);
        var text = Json.Text(input["text"]);
        if (kind == "activity")
        {
            using var work = new TestFolder();
            var path = work.Write(text, "activity.jsonl");
            var lines = ActivityLog.Read(path).Select(entry => Json.Write(entry.ToJson(), JsonStyle.Line) + "\n");
            Check(one.Expected, Json.Object(("order", "keys"), ("text", string.Concat(lines))));
            return;
        }
        Stored(one, text, json => kind switch
        {
            "agent" => LiveAgent.FromJson(json).ToJson(),
            "event" => LiveEvent.FromJson(json).ToJson(),
            "taken" => TakenEvent.FromJson(json).ToJson(),
            "request" => StateRequest.FromJson(json).ToJson(),
            "draft" => BackgroundDraft.FromJson(json).ToJson(),
            _ => throw new InvalidDataException(kind),
        }, kind switch { "request" => JsonStyle.Compact, "draft" => JsonStyle.Pretties, _ => JsonStyle.Live }, kind == "request" ? "keys" : null);
    });

    /// <summary>The test's folder as `&lt;work&gt;`, and the path behind it with the Mac's slashes.</summary>
    private static string ShortPaths(string text, string work) =>
        System.Text.RegularExpressions.Regex.Replace(text.Replace(work, "<work>", StringComparison.Ordinal), @"<work>[\\\w.-]+", x => x.Value.Replace('\\', '/'));

    private static void Codec(string name, Func<string, byte[], string> roundTrip, Func<string, string> order, Func<Vector.Case, bool>? only = null) =>
        Vector.Each(name, one =>
        {
            var i = Json.Object(one.Input);
            var kind = Json.AsText(i["kind"]) ?? "";
            JsonNode? actual;
            try
            {
                var bytes = Encoding.UTF8.GetBytes(Json.Text(i["text"]));
                actual = Json.Object(("order", order(kind)), ("text", roundTrip(kind, bytes)));
            }
            catch (DecodeException)
            {
                actual = "refused";
            }
            Check(one.Expected, actual);
        }, only);

    private static void Stored(Vector.Case one, string text, Func<JsonNode?, JsonNode> decode, JsonStyle style, string? order)
    {
        JsonNode? actual;
        try { actual = Json.Object(("order", order), ("text", Json.Write(decode(Json.Parse(text)), style))); }
        catch (DecodeException) { actual = "refused"; }
        Check(one.Expected, actual);
    }

    [Fact]
    public void TestTexts() => Vector.Each("texts", one =>
        Check(one.Machine ? MachineWords(one.Expected) : one.Expected, TextAnswer(one.Name, Json.Object(one.Input))));

    private JsonNode? TextAnswer(string name, JsonObject i)
    {
        var parts = name.Split('.');
        var word = parts[^1];
        if (name.StartsWith("popup.next.", StringComparison.Ordinal))
            return PopupText.Next(new PREvent("e", "PR_1", Kind(i, "kind"), "alice", T0, "", null, false), Reason(i), TrackedPR.FromJson(i["item"]));
        if (name.StartsWith("popup.pull.", StringComparison.Ordinal) || name.StartsWith("popup.issue.", StringComparison.Ordinal))
        {
            var e = PREvent.FromJson(i["event"]);
            var pr = TrackedPR.FromJson(i["item"]);
            return Json.Object(("title", PopupText.KindTitle(e, pr)), ("sentence", PopupText.Sentence(e, null, pr, Json.IsoDate(i["now"]))),
                ("who", PopupText.Context(e, pr)), ("next", PopupText.Next(e, null, pr)));
        }
        if (name.StartsWith("background.eligible.", StringComparison.Ordinal))
            return BackgroundQueue.Eligible(Json.Word<BackgroundAction>(i["action"]), TrackedPR.FromJson(i["item"]));
        if (name.StartsWith("background.refusal.", StringComparison.Ordinal))
            return BackgroundQueue.Admit(Json.Word<BackgroundAction>(i["action"]), TrackedPR.FromJson(i["item"]), BackgroundSettings.FromJson(i["settings"]),
                Json.List(i["runs"], RunRecord.FromJson), Json.IsoDate(i["now"]), Json.Flag(i["auto"]), Json.Int(i["waiting"]));
        if (name.StartsWith("draft.refusal.", StringComparison.Ordinal))
            return DraftPost.Refusal(Json.Word<DraftPost.Event>(i["event"]), Json.Text(i["body"]), Json.Text(i["draftHead"]), Json.Text(i["head"]),
                Json.Flag(i["open"]), Json.Flag(i["issue"]));
        if (name.StartsWith("handler.menu.background.", StringComparison.Ordinal))
            return Menu(HandlerMenuModel.Background(Json.List(i["actions"], Json.Word<BackgroundAction>),
                Parse<BackgroundAction>(i["running"]), Json.Flag(i["discussion"])));
        if (name.StartsWith("handler.menu.", StringComparison.Ordinal))
        {
            var targets = Json.List(i["targets"], LaunchTarget.FromJson).Select(target =>
                target.Launcher == Launcher.Terminal ? target with { Launcher = Launcher.Console } : target).ToValueList();
            return Menu(HandlerMenuModel.Sections(targets, Json.AsText(i["linked"]), Json.AsText(i["earlier"]), Json.Flag(i["weak"])));
        }
        if (name.StartsWith("delivery.notice.", StringComparison.Ordinal))
        {
            var text = Delivery.TextFor(Json.Word<Delivery.Notice>(i["notice"]), PendingDelivery.FromJson(i["delivery"]),
                Json.AsText(i["place"]), Json.Flag(i["canShow"]), Json.Text(i["home"]));
            return Json.Object(("title", text.Title), ("session", text.Session), ("text", text.Text), ("buttons", Json.Array(text.Buttons.Select(x => x.Raw()))));
        }
        if (name.StartsWith("delivery.reason.", StringComparison.Ordinal))
            return Delivery.Reason(word switch
            {
                "command" => new Delivery.Failure.Command("exit 1\a"),
                "endedAtOnce" => new Delivery.Failure.EndedAtOnce(1),
                "noSign" => new Delivery.Failure.NoSign(),
                "unknown" => null,
                _ => throw new InvalidDataException(name),
            });
        if (name.StartsWith("scenario.of.", StringComparison.Ordinal)) return Scenario.Of(NamedReason(word)).Raw();
        if (name.StartsWith("popup.case.", StringComparison.Ordinal)) return PopupCase.Of(NamedReason(word)).Raw();
        if (parts is ["scenario", var scenario, var property])
        {
            var value = Read<Scenario>(scenario);
            return property == "label" ? value.Label : value.BuiltIn;
        }
        if (parts is ["prompt", "note", var key])
        {
            var note = AutomationFile.PromptNotes.Single(x => x.Key == key);
            return Json.Object(("label", note.Label), ("placeholder", note.Placeholder), ("text", note.BuiltIn));
        }
        if (parts is ["limit", not "none"])
        {
            var limit = Read<Limit>(word);
            return Json.Object(("title", limit.Title()), ("titleOnAnIssue", limit.Title("issue")), ("help", limit.Help), ("option", limit.Option),
                ("allowed", limit.Allowed), ("one", limit.Words(1)), ("ten", limit.Words(10)), ("builtIn", limit.BuiltIn), ("shared", limit.IsShared));
        }
        if (parts is ["target", _])
        {
            var target = Read<AutomationTarget>(word);
            return Json.Object(("title", target.Title), ("words", target.InWords));
        }
        if (parts is ["background", "status", _]) return Read<BackgroundStatus>(word).Word;
        if (parts is ["background", "review" or "summarize" or "triage"])
        {
            var action = Read<BackgroundAction>(word);
            return Json.Object(("title", action.Title), ("titleOnADiscussion", action.TitleFor(true)),
                ("result", action.Result), ("resultOnADiscussion", action.ResultFor(true)));
        }
        if (parts is ["delay", _])
        {
            var minutes = Json.Int(i["minutes"]);
            return Json.Object(("words", RuleDelay.Words(minutes)), ("short", RuleDelay.Short(minutes)));
        }
        return name switch
        {
            "prompt.rule" => Automation.DefaultPrompt,
            "prompt.rule.0.14" => Automation.DefaultPrompt14,
            "prompt.rule.0.7" => Automation.DefaultPrompt07,
            "prompt.rule.legacy" => Automation.LegacyPrompt,
            "prompt.handler" => Automation.DefaultHandlerPrompt,
            "prompt.handler.0.14" => Automation.HandlerPrompt14,
            "prompt.handler.0.12" => Automation.HandlerPrompt12,
            "prompt.handler.0.7" => Automation.HandlerPrompt07,
            "prompt.handler.legacy" => Automation.LegacyHandlerPrompt,
            "prompt.startedByHand" => ScenarioText.StartedByHand,
            "background.frame" => BackgroundPlanner.Frame,
            "background.frame.issue" => BackgroundPlanner.IssueFrame,
            "background.frame.discussion" => BackgroundPlanner.DiscussionFrame,
            "background.task.summarize" => BackgroundPlanner.SummarizeTask,
            "background.schema" => BackgroundPlanner.Schema,
            "limit.none" => Limit.MaxRunsPerPR.Words(Limits.None),
            "draft.readOnly" => DraftPost.ReadOnlyRefusal(Json.Text(i["login"])),
            "launch.error.badWorkingDirectory" => LaunchError.BadWorkingDirectory("/gone").Message,
            "launch.error.badSessionID" => LaunchError.BadSessionID().Message,
            "launch.error.emptyCustomCommand" => LaunchError.EmptyCustomCommand().Message,
            "launch.error.badRepository" => LaunchError.BadRepository("x").Message,
            "launch.error.noLinkedSession" => LaunchError.NoLinkedSession().Message,
            "launch.error.sessionFolderGone" => LaunchError.SessionFolderGone("/gone").Message,
            "launch.error.notInstalled" => LaunchError.NotInstalled("Ghostty").Message,
            "launch.error.sessionGone" => LaunchError.SessionGone("s1").Message,
            "settings.notHere" => SettingsNotHere(),
            _ => parts[0] switch
            {
                "kind" => Read<EventKind>(word).Label,
                "reason" => NamedReason(word)!.Value.Raw(),
                "agent" => BackgroundPlanner.Unsupported(Read<AgentKind>(parts[1])),
                "launcher" => Read<Launcher>(word).Title,
                "focus" => Read<OpenFocus>(word).Title,
                "quiet" => Read<ActivityEntry.Quiets>(word).Label,
                "stage" => Read<ActivityEntry.Stages>(word).Label,
                "waiting" => Read<WaitReason>(word).InWords,
                "draft" when parts[1] == "verdict" => Read<BackgroundDraft.Verdicts>(word).Phrase,
                "draft" when parts[1] == "event" => Read<DraftPost.Event>(word).Title,
                _ => throw new InvalidDataException(name),
            },
        };
    }

    [Fact]
    public void TestMatcher() => Vector.Each("matcher", one => Check(one.Expected, MatchAnswer(Json.Object(one.Input))));

    private static JsonNode MatchAnswer(JsonObject input)
    {
        var now = Json.IsoDate(input["now"]);
        var accounts = Json.List(input["accounts"] ?? new JsonArray(), Account.FromJson);
        var items = Json.List(input["items"] ?? new JsonArray(), TrackedPR.FromJson);
        var events = Json.List(input["events"] ?? new JsonArray(), PREvent.FromJson);
        var file = AutomationFile.FromJson(input["file"] ?? new JsonObject());
        var prs = items.ToValueMap(pr => pr.Id, pr => pr);
        var enabled = Json.AsFlag(input["enabled"]) != false;
        var paused = Json.AsFlag(input["paused"]) == true;
        var budget = Json.AsInt(input["budget"]) ?? 3;

        JsonNode? Dropped(ValueList<(WaitingRun Run, string Why)> dropped) => ArrayOrNull(dropped.Select(x => Json.Object(
            ("rule", file.Automations.FirstOrDefault(a => a.Id == x.Run.AutomationID)?.Name ?? ""), ("item", x.Run.Event.PrID), ("why", x.Why))));

        JsonObject Held((ValueList<AutomationMatcher.Match> Start, ValueList<WaitingRun> Keep, ValueList<(WaitingRun Run, string Why)> Dropped) result) =>
            Json.Object(("start", Matches(result.Start)), ("keep", ArrayOrNull(result.Keep.Select(x => x.ToJson()))), ("dropped", Dropped(result.Dropped)));

        switch (Json.AsText(input["call"]))
        {
            case "each kind":
                var item = Assert.Single(items);
                var kinds = RawValue.All<EventKind>().RemoveAll(x => x is EventKind.DiscussionOpened or EventKind.Answered or EventKind.PullOpened);
                var baseline = V0141.Behaviour(file, [item], kinds);
                var recorded = Fixture.Json("v0141-behaviour");
                foreach (var (key, lines) in baseline) Assert.Equal(Json.Texts(recorded[key]), lines);
                Assert.Equal(recorded.Count(x => x.Key.StartsWith(item.Id + " ", StringComparison.Ordinal)), baseline.Count);
                return Json.Object(baseline.Select(x => (x.Key[(item.Id.Length + 1)..], (JsonNode?)Json.Array(x.Value))).ToArray());
            case "plan":
                var working = Json.Texts(input["working"] ?? new JsonArray()).ToValueSet();
                var known = file.QueuedRuns.Select(x => x.Delay?.Id).OfType<Guid>().ToValueSet();
                var p = AutomationMatcher.Plan(events, prs, file.Automations, file.Runs, enabled, paused, accounts, now,
                    file.Sessions, Json.AsFlag(input["background"]) != false, file.QueuedRuns, budget,
                    stacked: Stacks.Keys(prs).Keys.ToValueSet(), working: working.Contains, refreshed: _ => Json.AsFlag(input["refreshed"]) != false);
                var queued = p.Queued.Select(run =>
                {
                    var value = run.ToJson();
                    if (run.Delay is { } delay && !known.Contains(delay.Id)) Json.Object(value["delay"])["id"] = "new";
                    return value;
                });
                return Json.Object(("auto", Matches(p.Auto)), ("offers", Matches(p.Offers)), ("queued", ArrayOrNull(queued)),
                    ("limited", Matches(p.Limited)), ("skipped", ArrayOrNull(p.Skipped.Select(x => Match(x.Match, x.Why)))),
                    ("failed", Matches(p.Failed)), ("headsUp", Matches(p.HeadsUp)));
            case "release":
                return Held(Stacks.Release(file.StackRuns, prs, file.Automations, file.Runs, enabled, paused, accounts, now, file.Sessions, budget));
            case "resume":
                return Held(AutomationMatcher.Resume(file.WaitingRuns, prs, file.Automations, file.Runs, enabled, paused, accounts, now, file.Sessions));
            case "handler":
                return Json.Object(("event", file.Handler.HandlerEvent(events, items[0])?.Id));
            default:
                throw new InvalidDataException("Unknown matcher call.");
        }
    }

    private static JsonNode? Matches(IEnumerable<AutomationMatcher.Match> list) => ArrayOrNull(list.Select(x => Match(x)));

    private static JsonObject Match(AutomationMatcher.Match m, string? why = null) =>
        Json.Object(("rule", m.Automation.Name), ("item", m.Pr.Id), ("event", m.Event.Id), ("kind", m.Event.Kind.Raw()), ("why", why), ("also", Matches(m.Also)));

    [Fact]
    public void TestTextRules() => Vector.Each("text-rules", one =>
    {
        var i = Json.Object(one.Input);
        var text = Json.Text(i["text"]);
        var rule = one.Name[..one.Name.IndexOf(':')];
        JsonNode? answer = rule switch
        {
            "clean" => PromptTemplate.Clean(text, Json.Int(i["max"])),
            "draft clean" => BackgroundPlanner.Clean(text),
            "render" => PromptTemplate.Render(text, Json.Map(i["values"], Json.Text)),
            "ids" => Json.Object(("session", LaunchPlanner.IsValidSessionID(text)), ("target", LaunchTarget.IsValidID(text)),
                ("event", Live.IsValidID(text)), ("run", BackgroundDraft.PathOf(text, folder.Path) is not null)),
            "repository" => LaunchPlanner.IsValidRepo(text),
            "reference" => AutomationCLI.ParseRef(text) is { } reference
                ? Json.Object(("ref", reference.ToJson()), ("text", reference.Text), ("words", reference.InWords)) : null,
            "remote" => RepoIndex.Key(text),
            "mentions" => EventEngine.Mentions(text, Json.Text(i["login"])),
            "first line" => EventEngine.FirstLine(text),
            "pop-up plain" => PopupText.Clean(text),
            "excerpt" => PopupText.Excerpt(text, Json.AsText(i["me"])),
            "watch list" => WatchList(text, Json.Flag(i["wildcards"])),
            _ => throw new InvalidDataException(rule),
        };
        Check(one.Expected, answer);
    });

    private static JsonObject WatchList(string text, bool wildcards)
    {
        var parsed = IssueWatch.Parse(text, wildcards);
        return Json.Object(("patterns", Json.Array(parsed.Patterns)), ("rejected", Json.Array(parsed.Rejected)));
    }

    [Fact]
    public void TestPrompts() => Vector.Each("prompts", one =>
    {
        using var work = new TestFolder();
        var i = Json.Object(Transform(one.Input, text => text.Replace("<work>/", work.Path + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            .Replace("<work>", work.Path, StringComparison.Ordinal)));
        JsonNode actual;
        try { actual = Prompt(i, work); }
        catch (LaunchError error) { actual = Json.Object(("error", error.Message)); }
        catch (BackgroundError error) { actual = Json.Object(("error", error.Message)); }
        actual = Transform(actual, text => ShortPaths(text, work.Path))!;
        Check(one.Machine ? MachineWords(one.Expected) : one.Expected, actual);
    });

    private static JsonObject Prompt(JsonObject i, TestFolder work)
    {
        var entries = Json.List(i["index"] ?? new JsonArray(), entry =>
        {
            var path = Json.Text(entry?["path"]);
            Directory.CreateDirectory(path);
            return new RepoEntry(path, Json.AsText(entry?["main"]) ?? path, Json.AsText(entry?["branch"]), ["octo-org/widgets"], work.Path);
        });
        var index = new RepoIndex(T0) { Roots = [work.Path], Entries = entries };
        TrackedPR Item() => TrackedPR.FromJson(i["item"]);
        PREvent? Event() => i["event"] is { } node ? PREvent.FromJson(node) : null;
        switch (Json.AsText(i["call"]))
        {
            case "launch":
                var pr = Item();
                var e = Event();
                var take = i["takeOver"] is JsonObject t
                    ? t["values"] is JsonObject values ? new TakeOver(Json.AsText(t["note"]) ?? ScenarioText.TakeOver, Json.Map(values, Json.Text))
                        : new TakeOver("", [])
                    : null;
                var launch = LaunchPlanner.Plan(Automation.FromJson(i["rule"]), pr, e, Me, "run", work["runs"], work.Path, new LaunchPlanner.Options
                {
                    NewSessionID = Json.AsText(i["newSessionID"]),
                    Folders = new RepoFolders { Roots = [work.Path], Fallback = work.Path },
                    Index = index,
                    Prompt = Json.AsFlag(i["prompt"]) != false,
                    Scenario = Parse<Scenario>(i["scenario"]) ?? Scenario.Derive(e is null ? [] : [e], pr),
                    Task = Json.AsText(i["task"]),
                    ResumeNote = Json.AsText(i["resumeNote"]),
                    SessionLife = Json.AsText(i["sessionLife"]),
                    TakeOver = take,
                    ByHand = Json.AsFlag(i["byHand"]) == true,
                });
                return Json.Object(("prompt", launch.PromptText), ("cwd", launch.Cwd), ("title", launch.Title), ("found", launch.Repo?.Source));
            case "background":
                var file = AutomationFile.FromJson(i["file"] ?? new JsonObject());
                var action = Json.Word<BackgroundAction>(i["action"]);
                var item = Item();
                var first = entries.FirstOrDefault();
                var location = first is null ? null : new RepoLocation(first.Path, work.Path, first.Path, first.Path, "remote");
                var plan = BackgroundPlanner.Plan(action, Parse<AgentKind>(i["agent"]) ?? AgentKind.Claude, "", item, work["runs", "r1"], "r1", location,
                    BackgroundPlanner.TaskText(action, item, file), Json.AsText(i["sessionID"]), work.Path);
                return Json.Object(("prompt", plan.Prompt), ("cwd", plan.Cwd), ("notCloned", plan.NotCloned));
            case "stack":
                return Json.Object(("prompt", Stacks.PromptText(Json.List(i["pulls"], pull => (Json.Text(pull?["url"]), Json.Text(pull?["head"]))))));
            case "new session":
                return Json.Object(("prompt", Automation.PromptForNewSession(Json.Text(i["prompt"]))));
            case "delivery":
                var record = PendingDelivery.FromJson(i["delivery"]);
                return Json.Object(("id", record.Id), ("line", record.LiveEvent.Line));
            case "heads-up":
                var headItem = Item();
                var headEvent = Assert.IsType<PREvent>(Event());
                return Json.Object(("id", Delivery.EventIDOf(Json.Guid(i["rule"]), headItem.Id, $"heads-up|{headEvent.Id}", 1)),
                    ("line", Delivery.HeadsUp(headEvent.Kind.Label, headEvent.Actor, headItem.Url.Text, headItem.HeadOID)));
            default:
                throw new InvalidDataException("Unknown prompt call.");
        }
    }

    [Fact]
    public void TestSettingsCatalog() => Vector.Each("settings-catalog", one =>
    {
        var i = Json.Object(one.Input);
        var key = Json.Text(i["key"]);
        if (Setting.MacOnly.Contains(key)) { Assert.False(Setting.ByKey.ContainsKey(key)); return; }
        var setting = Setting.ByKey[key];
        JsonNode actual;
        if (Json.AsText(i["typed"]) is { } raw)
        {
            using var work = new TestFolder();
            work.Folder("Code");
            var context = new SettingContext(work.Env(("PWD", work.Path)), T0, "s1", launcher => launcher != Launcher.WindowsTerminal);
            try
            {
                var value = setting.Checked(setting.Type.Parse(key == "targets" ? WindowsTargetInput(raw) : raw), context);
                actual = new JsonObject { ["value"] = value?.DeepClone() };
            }
            catch (Exception error) when (error is DecodeException or ArgumentException or InvalidOperationException or AutomationCLI.Usage or AutomationCLI.Failure)
            {
                actual = Json.Object(("refused", error.Message));
            }
            actual = Transform(actual, text => ShortPaths(text, work.Path))!;
        }
        else
        {
            var section = Setting.Catalog.Single(section => section.Settings.Any(x => x.Key == key));
            actual = new JsonObject
            {
                ["section"] = section.Title,
                ["type"] = setting.Type.Word,
                ["allowed"] = setting.Type.AllowedJson?.DeepClone(),
                ["words"] = setting.Type.Allowed,
                ["default"] = setting.DefaultValue?.DeepClone(),
                ["help"] = setting.Help,
            };
        }
        var expected = one.Machine ? MachineWords(one.Expected) : one.Expected;
        Check(key == "targets" ? WindowsTargetWords(expected) : Transform(expected, text => text
            .Replace("without the Command key", "without Ctrl", StringComparison.Ordinal)
            .Replace("a program or shell function", "a Windows program (.exe)", StringComparison.Ordinal)), actual);
    });

    private static string WindowsTargetInput(string raw) => raw.Replace("\"terminal\"", "\"console\"", StringComparison.Ordinal)
        .Replace("\"ghostty\"", "\"windowsTerminal\"", StringComparison.Ordinal);

    private static JsonNode? WindowsTargetWords(JsonNode? expected) => Transform(expected, text => text switch
    {
        "terminal" => "console",
        "Terminal" => "Default terminal",
        _ => text.Replace("terminal, iterm2, ghostty, ghostex, custom", "console, windowsTerminal, custom", StringComparison.Ordinal)
            .Replace("Ghostty is not installed", "Windows Terminal is not installed", StringComparison.Ordinal),
    });

    private string SettingsNotHere()
    {
        var result = AutomationCLI.Run(["settings", "list"], new AutomationStore(null), folder.Env(), T0, prefs: Prefs.Memory());
        Assert.Equal(0, result.Status);
        const string heading = "Not here:";
        var index = result.Output.IndexOf(heading, StringComparison.Ordinal);
        Assert.True(index >= 0, result.Output);
        return result.Output[index..].TrimEnd('\r', '\n');
    }

    private static EventKind Kind(JsonObject i, string key) => Json.Word<EventKind>(i[key]);
    private static NeedReason? Reason(JsonObject i) => Parse<NeedReason>(i["reason"]);
    private static NeedReason? NamedReason(string name) => name == "nothing" ? null : RawValue.All<NeedReason>().Single(x =>
        string.Equals(x.ToString(), name, StringComparison.OrdinalIgnoreCase));
    private static T? Parse<T>(JsonNode? node) where T : struct, Enum => RawValue.Parse<T>(Json.AsText(node));
    private static T Read<T>(string raw) where T : struct, Enum => RawValue.Parse<T>(raw) ?? throw new InvalidDataException(raw);

    private static JsonArray Menu(IEnumerable<HandlerMenuSection> sections) => new(sections.Select(section =>
        Json.Object(("title", section.Title), ("items", Json.Array(section.Items.Select(item => item.Title))))).ToArray());

    private static JsonArray? ArrayOrNull(IEnumerable<JsonNode> items)
    {
        var array = items.ToArray();
        return array.Length == 0 ? null : new JsonArray(array);
    }

    private static JsonNode? MachineWords(JsonNode? expected) => Transform(expected, Words.Pc);

    private static JsonNode? Transform(JsonNode? node, Func<string, string> transform) => node switch
    {
        JsonObject obj => new JsonObject(obj.Select(pair => KeyValuePair.Create(pair.Key, Transform(pair.Value, transform)))),
        JsonArray array => new JsonArray(array.Select(item => Transform(item, transform)).ToArray()),
        JsonValue value when value.TryGetValue<string>(out var text) => JsonValue.Create(transform(text)),
        _ => node?.DeepClone(),
    };

    private static void Check(JsonNode? expected, JsonNode? actual) =>
        Assert.Equal(Json.Write(expected, JsonStyle.Line), Json.Write(actual, JsonStyle.Line));
}
