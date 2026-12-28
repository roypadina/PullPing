namespace PullPing;

internal static partial class AutomationCLI
{
    internal static string BackgroundCommand(string command, IReadOnlyList<string> args, AutomationStore store, IReadOnlyDictionary<string, string> env, DateTimeOffset now, Func<TrackedState> state)
    {
        ValueSet<string> options = command switch { "set" => ["daily-cap"], "run" => ["pr"], _ => [] };
        var (values, flags, positional) = Parse(args, options,
            command == "run" ? ValueSet.Create<string>(["dry-run", "json"]) : ValueSet.Create<string>(["json"]));
        var json = flags.Contains("json");
        string Status(AutomationFile file)
        {
            var runs = file.Runs.Where(r => r.Background is not null).ToValueList();
            var day = runs.Count(r => now.Since(r.At) < 86_400);
            var running = runs.Count(r => r.Status == BackgroundStatus.Running);
            var queued = runs.Count(r => r.Status == BackgroundStatus.Queued);
            return json ? JsonText(Json.Object(("enabled", file.Background.Enabled), ("dailyCap", file.Background.DailyCap), ("last24Hours", day),
                ("running", running), ("queued", queued))) :
                $"Background runs: {(file.Background.Enabled ? "on" : "off")} · {day} of {file.Background.DailyCap} in the last 24 hours · {running} running, {queued} waiting";
        }

        switch (command)
        {
            case "status" or "on" or "off":
                NoArguments(positional);
                return Status(command == "status" ? store.Load() : store.Mutate(file =>
                {
                    var enabled = command == "on";
                    var by = !enabled ? null : file.Background.Enabled ? file.Background.TurnedOnBy :
                        PromptTemplate.Clean(env.GetValueOrDefault("CLAUDE_CODE_SESSION_ID") ?? "", 64);
                    file.Background = file.Background with { Enabled = enabled, TurnedOnBy = by };
                    return file;
                }));
            case "set":
            {
                NoArguments(positional);
                if (!values.TryGetValue("daily-cap", out var raw)) throw new Usage("set needs --daily-cap <n>");
                var (lowest, highest) = BackgroundSettings.DailyCapRange;
                if (Text.Int(raw) is not { } cap || cap < lowest || cap > highest) throw new Usage($"--daily-cap must be {lowest} to {highest}");
                return Status(store.Mutate(file =>
                {
                    file.Background = file.Background with { DailyCap = cap };
                    return file;
                }));
            }
            case "run":
            {
                if (positional.Count != 1 || RawValue.Parse<BackgroundAction>(positional[0]) is not { } action)
                    throw new Usage("run takes review, summarize or triage");
                var item = Ref(values.GetValueOrDefault("pr")) ?? throw new Usage("--pr is required");
                var file = store.Load();
                if (store.Failure is { } failure) throw new Failure(failure);
                var pr = Tracked(item, state()) ?? throw new Failure($"PullPing is not tracking {item.InWords} yet");
                if (!file.Enabled) throw new Failure("Automations are off (pullping automations on)");
                if ((BackgroundPlanner.Unsupported(file.Handler.Agent) ?? BackgroundQueue.Eligible(action, pr)) is { } reason)
                    throw new Failure(reason);
                var runID = Guid.NewGuid().Lower();
                if (flags.Contains("dry-run"))
                {
                    var runDir = Path.Combine(store.RunsDirectory ?? Path.GetTempPath(), runID);
                    var plan = BackgroundPlanner.Plan(action, pr, file, null, runDir, runID, Guid.NewGuid().Lower(), Paths.Home(env), null);
                    var line = CommandLine.Join([.. plan.Command, .. plan.Arguments]);
                    if (json)
                        return JsonText(Json.Object(("cwd", plan.Cwd), ("notCloned", plan.NotCloned), ("runDir", plan.RunDir), ("command", line), ("prompt", plan.Prompt),
                            ("agent", file.Handler.Agent.Raw()), ("sessionID", plan.SessionID ?? "")));
                    var clone = plan.NotCloned ? $" (not cloned here: the {(pr.IsDiscussion ? "" : "diff and ")}discussion only)" : "";
                    return string.Join('\n', new[]
                    {
                        $"cwd          {plan.Cwd}{clone}", $"run folder   {plan.RunDir} (not created)", $"agent        {AgentWord(file.Handler)}",
                        $"command      {line}", "prompt:",
                    }.Concat(SplitLf(plan.Prompt).Select(x => "  " + x)));
                }
                var admitted = store.Admit(new()
                {
                    Pr = pr, EventID = $"manual:{now.Iso()}", Background = action, RunID = runID, Now = now,
                });
                if (!admitted.Go) throw new Failure(admitted.Reason);
                var record = admitted.File!.Runs[^1];
                if (json) return JsonText(Json.Object(("runID", runID), ("status", "queued"), ("action", action.Raw()), ("pr", pr.Ref.Text)));
                return $"Queued {record.Label} (run {runID[..8]}). PullPing starts it within 30 seconds; pullping background list shows it, pullping drafts shows the result.";
            }
            case "list":
            {
                NoArguments(positional);
                var runs = store.Load().Runs.Where(r => r.Background is not null).Reverse().ToValueList();
                if (json) return EncodeText(Json.Array(runs.Select(r => r.ToJson())));
                if (runs.Count == 0) return "No background runs.";
                return string.Join('\n', runs.Select(r => Text.TrimSpaces(string.Join("  ", Stamp(r.At), Pad(r.Status?.Word ?? "", 11),
                    Text.Prefix(r.RunID ?? "", 8), r.Label, r.Ok ? r.Draft is not null ? "draft" : "" : r.Detail))));
            }
            case "cancel":
                if (positional.Count != 1) throw new Usage("cancel takes one run id");
                return store.Mutate(file =>
                {
                    var i = RunIndex(positional[0], file.Runs, _ => true);
                    var record = file.Runs[i];
                    if (record.Status is not (BackgroundStatus.Queued or BackgroundStatus.Running))
                        throw new Failure($"{record.Label} is {record.Status?.Word ?? "finished"} already");
                    // The app stops a running process when it sees the cancellation.
                    file.Runs = file.Runs.SetItem(i, record with { Status = BackgroundStatus.Cancelled, Ok = false, Detail = "Cancelled" });
                    return record.Status == BackgroundStatus.Queued ? $"Cancelled {record.Label}." : $"Cancelling {record.Label}: PullPing stops it within 30 seconds.";
                });
            case "--help" or "help":
                throw new HelpRequested();
            default:
                throw new Usage($"unknown background command {command}");
        }
    }

    private static int RunIndex(string prefix, IReadOnlyList<RunRecord> runs, Func<RunRecord, bool> accept)
    {
        if (Text.Count(prefix) < 4) throw new Usage("the run id prefix needs at least 4 characters");
        var key = prefix.ToLowerInvariant();
        var found = Enumerable.Range(0, runs.Count).Where(i => runs[i].Background is not null && accept(runs[i]) &&
            (runs[i].RunID ?? "").StartsWith(key, StringComparison.Ordinal)).ToValueList();
        if (found.Count == 0) throw new Failure($"no background run matches {prefix}");
        if (found.Count > 1) throw new Failure($"{prefix} matches {found.Count} runs; use more characters");
        return found[0];
    }

    /// <summary>Only the app's draft window can post a draft.</summary>
    internal static string DraftsCommand(string command, IReadOnlyList<string> args, AutomationStore store, IReadOnlyDictionary<string, string> env, DateTimeOffset now)
    {
        var (_, flags, positional) = Parse(args, ValueSet<string>.Empty, ValueSet.Create<string>(["json"]));
        var runsDir = store.RunsDirectory;
        BackgroundDraft? Draft(RunRecord r) => runsDir is not null && r.RunID is { } id ? BackgroundDraft.Load(id, runsDir) : null;
        switch (command)
        {
            case "list":
            {
                NoArguments(positional);
                var drafts = store.Load().Runs.Where(r => r.Draft is not null).Reverse().Select(Draft).OfType<BackgroundDraft>().ToValueList();
                if (flags.Contains("json")) return EncodeText(Json.Array(drafts.Select(d => d.ToJson())));
                if (drafts.Count == 0) return "No drafts.";
                return string.Join('\n', drafts.Select(d => string.Join("  ", new[]
                {
                    Stamp(d.CreatedAt), Text.Prefix(d.RunID, 8), d.Pr.Ref.InWords, d.Result,
                    d.Action == BackgroundAction.Review ? $"suggests {d.Verdict.Phrase}" : "",
                    Text.Count(d.Summary) > 60 ? Text.Prefix(d.Summary, 59) + "…" : d.Summary,
                }.Where(field => field.Length > 0))));
            }
            case "show":
            {
                if (positional.Count != 1) throw new Usage("show takes one run id");
                var file = store.Load();
                var d = Draft(file.Runs[RunIndex(positional[0], file.Runs, r => r.Draft is not null)]) ?? throw new Failure("the draft is gone");
                if (flags.Contains("json")) return EncodeText(d.ToJson());
                var rows = Table([("run", d.RunID), (d.Pr.Noun, $"{d.Pr.Ref.InWords} — {d.Title}"), ("action", d.Action.Raw()),
                    ("verdict", d.Verdict.Phrase), ("commit", d.Head), ("account", $"@{d.Login}"),
                    ("agent", $"{d.Agent.Raw()} · session {d.SessionID} · {d.Cwd}" + (d.NotCloned ? " (not cloned)" : "")),
                    ("drafted", d.CreatedAt.Iso()), ("summary", d.Summary)]);
                return string.Join('\n', rows.Append("body:").Concat(SplitLf(d.Body).Select(x => "  " + x)));
            }
            case "discard":
            {
                if (positional.Count != 1) throw new Usage("discard takes one run id");
                var (record, gone) = store.Mutate(file =>
                {
                    if (store.Failure is { } failure) throw new Failure(failure);
                    var i = RunIndex(positional[0], file.Runs, r => r.Draft is not null);
                    var record = file.Runs[i];
                    var gone = Draft(record);
                    file.Runs = file.Runs.SetItem(i, record with { Draft = null });
                    return (record, gone);
                });
                if (store.Failure is { } failed) throw new Failure(failed);
                if (runsDir is not null && record.RunID is { } id && BackgroundDraft.PathOf(id, runsDir) is { } path)
                {
                    try { Files.Delete(path); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
                if (store.File is not null && gone is not null)
                    ActivityLog.Write([ActivityEntry.OfBackground(gone.Action.TitleFor(gone.IsDiscussion), ActivityEntry.Stages.Discarded,
                        gone.Pr, gone.Login, gone.RunID, now)], ActivityLog.DefaultPath(env));
                return $"Discarded the {gone?.Result ?? record.Background?.Result ?? "draft"} of {record.Label}.";
            }
            case "--help" or "help":
                throw new HelpRequested();
            default:
                throw new Usage($"unknown drafts command {command}");
        }
    }
}
