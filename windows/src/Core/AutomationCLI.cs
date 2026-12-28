using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PullPing;

/// <summary>What a command answers: standard output, standard error, exit code (0 done, 1 failed, 2 wrong use, 3 unreachable).</summary>
internal sealed record CliResult(string Output, string Error, int Status)
{
    internal static CliResult Done(string output) => new(output, "", 0);
}

/// <summary>A run by hand from the command line, checked and ready to plan.</summary>
/// <param name="Saved">The automation as it is in the file: what `Admission.Automation` wants. `Automation` is the one that launches (`AutomationFile.Resolved`).</param>
internal sealed record RunRequest(Automation Automation, Automation Saved, TrackedPR Pr, string EventID, bool DryRun, bool Json)
{
    internal string? NewSessionID { get; init; }
    internal RepoFolders Folders { get; init; } = new();
    internal ValueList<string> Hints { get; init; } = [];
    /// <summary>Added to the run's detail.</summary>
    internal string Note { get; init; } = "";
    /// <summary>`session resume`</summary>
    internal bool Handoff { get; init; }
    internal LaunchTarget? Target { get; init; }
    internal bool Prompt { get; init; } = true;
    internal Scenario Scenario { get; init; } = Scenario.General;
    internal string? Task { get; init; }
    internal string? ResumeNote { get; init; }
    internal OpenFocus Focus { get; init; } = OpenFocus.Show;
    /// <summary>It went into the session, which is open.</summary>
    internal bool Delivered { get; init; }
    /// <summary>Run Now of a waiting run: its event, and the entry it leaves (`Admission.From`).</summary>
    internal PREvent? Event { get; init; }
    internal QueueEntry? From { get; init; }
}

/// <summary>
/// The `pullping` command. Pure but for the stores it is given. Swift's one file is four here, in its order: this one (help, dispatch, rule, hook, output,
/// run, runs, activity, analytics, automations, folders, repos), Session, Targets (targets, prompts, setup, handler) and Background (background, drafts).
/// The help texts of all four are here.
/// </summary>
internal static partial class AutomationCLI
{
    /// <summary>Wrong use: exit code 2, with a pointer to the help.</summary>
    internal sealed class Usage(string message) : Exception(message);
    /// <summary>Exit code 1.</summary>
    internal sealed class Failure(string message) : Exception(message);
    internal sealed class HelpRequested : Exception;

    /// <summary>The kinds a rule can name.</summary>
    internal static readonly ValueList<EventKind> Kinds = RawValue.All<EventKind>().RemoveAll(x => x is EventKind.ReviewReminder or EventKind.Reminder);

    // The link helper looks for the literal pullping session set in the binary.
    internal static string Help => Words.Pc("""
        Usage: pullping <command> [options]

        Everything in Settings → Automations and Rules, from the command line: rules and agent hooks start Claude Code or Codex
        in a terminal when a pull request event arrives. Works while PullPing is not running; a running app applies
        changes at once.

        Commands:
          setup guide|prompt|status|install|uninstall  Let your agent set all of this up with you: setup guide.
          rule add|edit|show|list|enable|disable|rm   Rules: act on events across your pull requests.
          hook add|edit|show|list|enable|disable|rm   Hooks: follow up on one pull request, issue or discussion.
          session set|show|list|rm|find|resume|prune  The agent session linked to a pull request (Resume Session).
          live status|show|test|listen                The live connection to an agent session that is open.
          handler show|set|on|off|run                 The Handle with Agent button on notifications.
          targets list|add|edit|default|rm            Open With: where agent sessions open; the first is the default.
          prompts list|show|set|reset                 The task text of each scenario (review, CI failed, …) and the resume note.
          background status|on|off|set|run|list|cancel  Headless reviews and summaries that end in a draft.
          drafts list|show|discard                    Background run results; you post them in the app, never from here.
          run <id> [--pr <ref>] [--dry-run]           Run a rule or hook now, like the Run Automation menu.
          run now|cancel <id>                         A run its rule still delays (runs --waiting): start it now, or drop it.
          runs [--limit <n> | --all | --waiting]      Recent runs, newest first; --waiting: the ones that start later.
          activity [--since <time>] [--pr <ref>]      What PullPing saw and did: every event, notification and run.
          analytics [--since <time>] [--json]         What you do with pop-ups and how automations run (local only).
          automations status|on|off|focus|folders|repos  The Run Automations switch, automatic-run focus, where {repo_dir} looks.
          kinds                                       The event kinds --on accepts.
          settings list|describe|get|set|reset|path   Every setting, automations' too, e.g. settings set ignoreBots true.
          settings export|import                      All of them with the rules in one file: a copy, or another Mac.
          accounts list|enable|disable                The GitHub accounts PullPing polls (never their tokens).
          dismiss <ref> | undismiss <ref>             Take an item out of Needs Me until something new happens on it.
          pr mute|unmute|snooze|read                  A tracked pull request, issue or discussion, as its menu does.
          repos watch|unwatch                         Watch a repository or owner/*: new items, or --everything there.
          repos mute|unmute|exclude|include           Mute a repository; leave one out of the watched ones.
          launchers                                   The terminal apps --launcher accepts.
          --version                                   PullPing's version.

        From inside a Claude Code session, whenever it creates, reviews or touches a pull request:
          pullping session set --pr <url> --session "$CLAUDE_CODE_SESSION_ID" --agent claude --quiet

        <id> is a unique id prefix of at least 4 characters (see rule list, hook list). Readers and writers take --json:
        the shape automations.json stores. `pullping <command> --help` has the details.

        Automations live in %LOCALAPPDATA%\PullPing\automations.json (PULLPING_AUTOMATIONS overrides it).
        Not here: tokens and sign-in (Settings → Accounts).
        Exit status: 0 ok, 1 not found, ambiguous, blocked or failed, 2 usage error.
        """.ReplaceLineEndings("\n"));

    private static string LimitOptions => string.Join("\n", Limits.Own.Skip(1).Select(l =>
        "  " + $"--{l.Option} <n>".PadRight(36) + $"{l.Title()}: "
        + (l.Unit(2).Length == 0 ? "" : l.Unit(2) + ", ") + l.Allowed + (Limits.OfHook.Contains(l) ? "" : "; rules only")));

    private static string Options => $$"""
        Options for add and edit (edit changes only the ones given; "" clears a list or text):
          --name <text>                       rules: required on add · hooks: default "<repo> #<n> hook"
          --on <kind,…>                       required on add (pullping kinds)
          --prompt <text>                     rules: default the prompt below · hooks: required on add
          --prompt-file <path | ->            the prompt from a file; - reads stdin
          --cwd <dir>                         rules: default {repo_dir}; ~ and placeholders stay as typed
                                              hooks: default the folder the --session Claude session started in, else
                                              the current directory; without --session {repo_dir}
          --scope any|mine|others             rules only; default any
          --applies-to <involved,watched,issues,discussions>
                                              rules only: the kinds of item it runs on. involved: pull requests that
                                              involve you; watched: the ones you only watch (trackPullRequests, you have no
                                              part in them); default involved,issues. A rule never touches discussions or
                                              pull requests you only watch until you add them here
          --repos <owner/name,owner/*,…>      rules only; default every repository. !owner/name or !owner/* leaves those
                                              out: '!octo-org/*' = every repository but octo-org's
          --actors <login,…>                  only events by these logins; default anyone
          --my-review none|changes-requested|approved|commented|not-approved|any
                                              rules only: trigger only while my own review is in this state (none:
                                              not reviewed, or dismissed; pull requests I opened count as none;
                                              not-approved: changes requested or commented); default any
          --ask | --auto                      ask first (a Run button; default) or start at once
          --delay 30m|2h|1d|0                 rules only: wait before starting, up to 7d; 0 (default) = start at once.
                                              Automatic runs only (with --ask there is nothing to wait for). Counted from
                                              the first event; more events in that time are the same run. When it is over
                                              PullPing checks the pull request again and starts only if it still asks for it
                                              (pullping runs --waiting)
          --agent claude|codex                default claude
          --command <exe>                     runs instead of claude/codex (a Windows executable)
          --target <id> | default             where it opens (pullping targets); default: the first target, also after
                                              you change it
          --launcher <id>                     older form of --target: the target with that id or app, created when
                                              there is room (custom: with --custom-command, the target with that exact
                                              line; placeholders {script} {cwd} {title} {prompt_file} {agent_command})
          --custom-command <line>
          --repeat <n> | none | default       successful runs per pull request, 1 to 1000. none: no limit, every matching event
                                              starts an agent, which uses your agent plan. default (a new rule): what
                                              limits.maxRunsPerPR says, 10 unless you change it. A new hook: 1
          Its own numbers for the other limits, each <n> or default (settings describe limits.<name>, for example
          pullping settings set limits.minutesBetweenRuns 5):
        {{LimitOptions}}
          --pr <url | owner/repo#n>           hooks only; required on add. A discussion only by its URL: owner/repo#n is
                                              the pull request or issue of that number
          --session <id> | linked             hooks: resume this session (Claude Code: $CLAUDE_CODE_SESSION_ID; Codex: the
                                              thread id) and link it to the pull request. linked (rules too): the pull
                                              request's linked session (pullping session), skipped where there is none
                                              (a rule with --my-review other than none starts a new session there).
                                              Without it a new session starts; edit: "" = new session
          --expires <days>                    hooks only, 1 to 365; default limits.hookDays, 14 unless you change it
          --enable | --disable                default enabled
          --by <text>                         who wrote it, shown in Settings; default $CLAUDE_CODE_SESSION_ID
          --background review|summarize|triage|off
                                              rules only: run headless and end in a draft (pullping background), instead
                                              of a session in a terminal (Claude Code only, for now); --target,
                                              --session and --prompt are not used
          --focus show|keep|default           whether its automatic runs bring the session they open to the front (show)
                                              or open it without showing (keep: its app does not come forward); default: the
                                              linked session's choice, else pullping automations focus. A click picks it
                                              on its button. A custom command target always opens as its line says
          --json                              print the saved automation as JSON

        Prompt placeholders: {pr_url} {pr_number} {repo} {repo_owner} {repo_name} {repo_dir} {repo_root} {main_dir}
        {worktree_dir} {is_issue} {item} (pull request, issue or discussion) {head_sha} {event} {event_label} {account}
        {session_id} {cwd} {automation}. Text
        written by others on GitHub (cleaned, shortened; never in --cwd): {title} {author} {actor} {summary} {branch}.
        Prompt only: {task} the scenario's task text (pullping prompts; a prompt without it is used exactly as
        written), {scenario} {scenario_label}, {resume_note} (a sentence on a resume, else empty; pullping prompts set resume),
        {session_life_note} (what to do when a round ends; pullping prompts set sessionLife), {lost_session_name}
        {lost_session_id} {lost_agent} {lost_session_dir} {lost_reason} {lost_transcript} (only when a new session takes
        over; else empty), {event_url} (the
        comment or review, else {pr_url}), {reviewed_sha} (the commit of your last review).
        {repo_dir}: the clone of the repository, found by its git remote under the repository folders (pullping
        automations folders, 3 levels deep; pullping automations repos overrides it), else the first <folder>/<repo
        name>, else the fallback folder. {repo_root}: the repository folder holding it. {main_dir}: its main worktree.
        {worktree_dir}: the worktree with the pull request's branch ({branch}) checked out, else {main_dir}. The
        default prompt of a rule:

        {{IndentPrompt(Automation.DefaultPrompt, omitEmpty: true)}}

        PullPing never adds permission-bypass flags: the agent starts exactly as you would start it in a terminal.
        """.ReplaceLineEndings("\n");

    internal static string RuleHelp => $$"""
        Usage: pullping rule <command> [options]

        A rule starts an agent when one of its events arrives on a pull request, issue or (--applies-to) discussion it
        covers: Any, Mine or Others, optionally only some repositories and logins. The same rules as Settings →
        Rules.

        Commands:
          add      --name <text> --on <kind,…> [options]
          edit     <id> [options]
          show     <id> [--json]
          list     [--json]
          enable   <id>, disable <id>
          rm       <id>

        {{Options}}

        Examples:
          pullping rule add --name "Fix failing CI" --on ciFailed --scope mine --repos 'octo-org/*'
          pullping rule add --name "Triage new issues" --on issueOpened --repos 'octo-org/*'
          pullping rule add --name "New discussions" --on discussionOpened --applies-to discussions
          pullping rule add --name "New pull requests" --on pullOpened --applies-to watched --repos octo-org/widgets
        (issueOpened fires only on issues opened by others, so --scope mine never matches it.)
        """.ReplaceLineEndings("\n");

    internal static string HookHelp => $$"""
        Usage: pullping hook <command> [options]

        Attach a follow-up to one pull request, issue or discussion: when one of the chosen events arrives, PullPing opens a
        terminal running your agent (Claude Code or Codex) with the prompt. By default it asks first (a Run button
        on the notification and in the pull request's menu); --auto starts it at once. One run, then the hook is
        removed (--repeat for more); an unused hook expires after 14 days (limits.hookDays).

        Commands:
          add      --pr <url | owner/repo#n> --on <kind,…> (--prompt <text> | --prompt-file <path | ->) [options]
          edit     <id> [options]
          show     <id> [--json]
          list     [--pr <ref>] [--json]
          enable   <id>, disable <id>
          rm       <id> | --pr <ref> --all
          kinds    The event kinds --on accepts.

        {{Options}}

        Example, from inside a Claude Code session:
          pullping hook add --pr "$(gh pr view --json url -q .url)" --on reviewApproved,reviewChangesRequested,comment \
            --session "$CLAUDE_CODE_SESSION_ID" --prompt "Review what changed on {pr_url} since my last turn and act on it."
        """.ReplaceLineEndings("\n");

    internal static string RunHelp => """
        Usage: pullping run <id> [--pr <url | owner/repo#n>] [--scenario <id>] [--focus show|keep] [--dry-run] [--json]
               pullping run now <waiting id> [--scenario <id>] [--focus show|keep] [--dry-run] [--json]
               pullping run cancel <waiting id>

        Runs a rule or hook now on a pull request PullPing tracks, like Run Automation in its menus: Run Automations
        must be on, the automation enabled, and its runs per pull request not used up. A rule needs --pr; a hook runs
        on its own pull request. The run shows in Recent Runs (pullping runs). --dry-run prints the working directory,
        the repository folder and how it was found (override, hint, remote, name or fallback; when a folder
        placeholder is used), terminal title, launch line and prompt, and starts and records nothing. --scenario picks
        the task text for {task} (pullping prompts); default: what the pull request needs from you now. --focus: show
        brings the session to the front, keep opens it without showing; default what an automatic run of it would do.

        now, cancel: a run that its rule's --delay still holds (its id: pullping runs --waiting). now starts it at once, with
        the same checks as above; cancel drops it, and only a new event on the pull request brings one back.
        """.ReplaceLineEndings("\n");

    internal static string RunsHelp => """
        Usage: pullping runs [--limit <n> | --all | --waiting] [--json]

        Recent runs, newest first: the last 10 (as in Settings), the last <n>, or all of them (the ledger keeps 500).
        --waiting: the runs that have not started because their rule waits first (rule --delay), the next one first: id, pull
        request, rule, when it starts and why it waits. pullping run now|cancel <id> starts or drops one.
        """.ReplaceLineEndings("\n");

    internal static string AnalyticsHelp => Words.Pc("""
        Usage: pullping analytics [--since <time>] [--json]

        What you do with pop-ups, from the activity log (kept as long as Settings → General → Keep activity for): per reason
        and per event kind, how many showed, how many you acted on (Open, Run, Resume, New Session, Snooze, Mute), ignored
        (closed or hidden on their own) or PullPing took away (handled elsewhere, no longer asks), the top actions and the
        median time to act; runs per automation (ok, failed, not started); main window opens. Local only: nothing leaves
        this Mac, and no titles or comment text are stored. --since as in pullping activity.
        """.ReplaceLineEndings("\n"));

    internal static string ActivityHelp => """
        Usage: pullping activity [--limit <n>] [--since <time>] [--pr <url | owner/repo#n>] [--json]

        The activity log, newest first (the last 20, or --limit): every event PullPing saw on a tracked pull request,
        issue or discussion and what it did with it (banner, alert, phone, or not shown and why: your own, notifications off,
        paused, muted, snoozed, off in Settings, a bot), review reminders, and every run it started. A newly tracked pull
        request's earlier history is not logged. --since: an ISO date (2026-11-01 or 2026-11-01T09:00:00Z) or a
        number with m, h or d (30m, 2d). --json prints the entries as stored.

        The log is %LOCALAPPDATA%\PullPing\activity.jsonl (PULLPING_ACTIVITY overrides it): one JSON
        object per line, kept for 30 days (Settings → General) and at most 5000 entries.
        """.ReplaceLineEndings("\n");

    internal static string AutomationsHelp => """
        Usage: pullping automations status | on | off [--json]
               pullping automations focus [show | keep] [--json]
               pullping automations folders list [--json] | folders add <dir> | folders rm <dir>
               pullping automations fallback [<dir>]
               pullping automations repos list [--json] | repos set <owner/repo> <dir> | repos rm <owner/repo>

        status, on, off: the Run Automations switch in Settings → Automations. Off: no rule or hook starts or offers
        a run, and pullping run refuses. Prints the status: on · 2 rules (1 automatic) · 1 hook · 14 runs, last … OK.

        focus: Settings → Automations → Automatic runs. keep (default): a run that starts on its own opens its
        session without showing it (its app does not come forward); show brings it to the front. Rules,
        hooks (--focus) and linked sessions (session set --focus) can choose their own. Buttons you click open and show,
        unless you click Open Without Showing. The default terminal can open without showing; Windows Terminal opens and
        shows, and a custom command opens as its line says. focus alone prints it.

        folders, fallback: Settings → Automations → Repository Folders. {repo_dir}, the default working directory, is
        the clone whose git remote is the repository (owner/repo, any host or SSH alias), whatever its folder is
        called, up to 3 levels below these folders in list order (main worktrees first); else the first
        <folder>/<repo name> that exists (any case); else the fallback folder, so a run never fails only because the
        repository isn't cloned. Default folders: ~/Code; fallback: ~. fallback alone prints it. folders list also
        prints how many clones PullPing finds (--json: each one). PullPing never creates worktrees.

        repos: a folder for one repository that wins over the lookup, for a clone outside these folders.
        """.ReplaceLineEndings("\n");

    internal static string SessionHelp => Words.Pc("""
        Usage: pullping session set|show|list|rm|find|resume|prune [options]

        A linked session is the agent session that last touched a pull request, issue or discussion: Handle with Agent then offers
        Resume Session, and a rule or hook with --session linked resumes it. One per pull request; the last writer
        wins. PullPing also links every new Claude Code session it starts on a pull request.

        Commands:
          set     --pr <url | owner/repo#n> --session <id> [--agent claude|codex] [--cwd <dir>] [--focus show|keep|default]
                  [--name <text>] [--by <text>] [--quiet] [--json]
          show    --pr <ref> [--json]
          list    [--json]
          rm      --pr <ref>
          find    --pr <ref> [--link] [--days <n>] [--exclude <id>] [--json]
          resume  --pr <ref> [--prompt <text> | --prompt-file <path | -> | --no-prompt] [--target <id>]
                  [--scenario <id>] [--focus show|keep] [--force] [--by <text>] [--json]
          prune   [--older-than <days>] [--dry-run] [--json]

        Options for set:
          --session <id>     Claude Code: $CLAUDE_CODE_SESSION_ID; Codex: the thread id
          --agent            default claude
          --cwd <dir>        where the session resumes; default the folder the Claude Code session was started in (read
                             from its transcript), else the current directory
          --focus            show or keep: whether an automatic run that resumes this session brings it to the front;
                             default (or leaving it out on a new link): the rule's choice. Relinking the same session
                             without --focus keeps its choice
          --name <text>      the session's name, at most 80 characters; with the PullPing plugin it fills itself
          --by <text>        who linked it; default $CLAUDE_CODE_SESSION_ID
          --quiet            print nothing on success

        <ref>: a URL, or owner/repo#n for a pull request or an issue; a discussion only by its URL.
        Works while PullPing is not running and before it tracks the pull request. A link is dropped 30 days after
        it was set, and an hour after a tracked pull request is merged or closed.

        prune: drops the links of pull requests, issues and discussions merged or closed at least --older-than days ago (default:
        settings sessionCleanupDays, 14), looking up on GitHub, with your PullPing accounts, the ones PullPing no longer
        tracks. One no account can look up stays and is listed, as is one whose session is open now.
        --dry-run only lists. The app does the same once a day (settings sessionCleanup, on by default).

        find: which local session last worked on the pull request. Searches your Claude Code transcripts
        ($CLAUDE_CONFIG_DIR and ~/.claude: projects/) and Codex sessions (~/.codex/sessions) for, best first: the
        record Claude writes when a session creates the pull request (pr-link), one PullPing gave the item or that ran a
        command acting on it (worked), a prompt that names its URL or owner/repo#n (asked), a session launched on its
        branch that names the repository (branch), one that only read it or wrote about it (mention). What was written
        before the item was opened does not count, nor do files, command output and lists. Newest first, the last 60 days
        (--days), at most 1.5 GB or 10 s of reading. Prints up to 3 with their transcript path; exit 1 when
        none. --exclude: your own session (default $CLAUDE_CODE_SESSION_ID). --link links the best one (not a mere
        mention) with source found. Reads only; nothing leaves your Mac. Runs whatever Look for earlier sessions says.

        resume: Resume Session from the shell. Hands Handle with Agent's task to the linked session, like the button:
        a session that is open and connected gets it at once, one that is not running is resumed after a second look
        (10 seconds), and one that is open without a live connection is never started twice: "unreachable", exit 1.
        Needs Run Automations and Handle with Agent on, a linked session whose transcript still exists, and PullPing
        tracking the pull request. On an item Handle with Agent does not apply to (pullping handler set --applies-to) it
        works only for a session you or an agent linked, not for one PullPing started. Refuses the calling session itself
        and a second hand-off on the pull request within a minute. --force does nothing any more. --prompt replaces the handler's prompt for this run;
        --no-prompt resumes it with no prompt at all (Resume Without Prompt); --target opens it with another Open
        With target than the default (pullping targets); --scenario picks the task text (pullping prompts; default:
        what the pull request needs from you now); --focus show brings the session to the front, keep opens it without
        showing (default: the link's choice, else pullping automations
        focus); --by (default $CLAUDE_CODE_SESSION_ID) is shown in Recent Runs.
        After a hand-off, say "handed off to session <id>" and stop: never keep editing the same worktree.

        Example, from inside a Claude Code session:
          pullping session set --pr "$(gh pr view --json url -q .url)" --session "$CLAUDE_CODE_SESSION_ID" --agent claude --quiet
          pullping session find --pr https://github.com/octo-org/widgets/pull/12 --link && pullping session resume --pr https://github.com/octo-org/widgets/pull/12
        """.ReplaceLineEndings("\n"));

    internal static string HandlerHelp => $$"""
        Usage: pullping handler show | set [options] | on | off [--json]
               pullping handler run --pr <ref> --dry-run [--new | --resume] [--no-prompt] [--target <id>] [--scenario <id>]
                                    [--focus show|keep] [--json]

        Handle with Agent: a button on the notifications you pick (--on) and an item in the pull request's menu that
        starts your agent on it when you click. With a linked session (pullping session) it becomes Resume Session and New
        Session. It opens with the default Open With target (pullping targets); the pull request's menu offers the others
        and Resume Without Prompt. Off by default; never runs on its own.

        run --dry-run: what a click would start on a pull request PullPing tracks (working directory, launch line, the
        whole prompt), with the same gates; writes and starts nothing. --new / --resume: New Session / Resume Session
        (default: resume when the pull request has a linked session). Without --dry-run it is refused: start real runs
        from the app or with pullping session resume.

        Options for set (only the given ones change; "" clears --command and --custom-command):
          --on <kind,…|all>                   the notifications that show the buttons (pullping kinds; reviewRequested
                                              covers its reminders); default all but ciPassed, newCommits,
                                              conflicts, readyToMerge, convertedToDraft, merged,
                                              closed, retitled, labeled, answered
          --applies-to <involved,issues,discussions>
                                              the kinds of item that get the buttons and the menu item; default
                                              involved,issues (discussions only once you add them)
          --agent claude|codex
          --command <exe>                     runs instead of claude/codex (a Windows executable)
          --launcher <id>                     older form of pullping targets default: makes the target with that id or
                                              app (custom: with --custom-command, that exact line) the default, created
                                              when there is room
          --custom-command <line>
          --cwd <dir>                         default {repo_dir}; ~ and placeholders stay as typed
          --prompt <text> | --prompt-file <path | ->
          --find-sessions on|off              with no linked session, look for an earlier one (pullping session find)
                                              for a notification or the pull request's details; default off
          --repeat <n> | none                 clicks on one pull request that may start or resume an agent, 1 to 1000;
                                              default none
          --hours-waiting <n> | default       hours a click's event waits for its session, 1 to 168
          --background-minutes <n> | default  minutes a background run from the menu may take, 1 to 240
          --by <text>                         who wrote it, shown in Settings; default $CLAUDE_CODE_SESSION_ID

        The default prompt ({task}: the scenario's task text, pullping prompts):

        {{IndentPrompt(Automation.DefaultHandlerPrompt, omitEmpty: true)}}
        """.ReplaceLineEndings("\n");

    internal static string TargetsHelp => $$"""
        Usage: pullping targets list [--json]
               pullping targets add <id> --launcher <id> [--name <text>] [--custom-command <line>] [--first] [--json]
               pullping targets edit <id> [--name <text>] [--launcher <id>] [--custom-command <line>] [--json]
               pullping targets default <id>
               pullping targets rm <id>

        Open With (Settings → Automations): where agent sessions open, at most {{LaunchTarget.MaxCount}}. The first one is the
        default: notification buttons, pullping session resume and rules without --target use it; the pull request's
        menu offers every one.

        Options:
          <id>                       a-z, 0-9 and -, at most 32 characters; what rules (--target) and menus refer to
          --launcher <id>            console, windowsTerminal or custom (pullping launchers)
          --name <text>              the menu title, at most 40 characters; default the app's name
          --custom-command <line>    custom only: the launch line; placeholders: {script} {cwd} {title} {prompt_file}
                                     {agent_command}. Each stays in the argument it stands in; for a shell, put quotes
                                     around {cwd} yourself. A folder's name a shell could run is refused
          --reuse on|off             from older versions: accepted and ignored
          --first                    add it as the default
          --by <text>                who wrote it, shown in Settings; default $CLAUDE_CODE_SESSION_ID

        default moves a target to the front. rm refuses the last one; rules using it fall back to the default.
        """.ReplaceLineEndings("\n");

    private static string ScenarioOptions => string.Join("\n", RawValue.All<Scenario>().Select(x => "  " + x.Raw().PadRight(18) + x.Label));

    internal static string PromptsHelp => $$"""
        Usage: pullping prompts list [--json]
               pullping prompts show <scenario> [--json]
               pullping prompts set <scenario> (--text <text> | --file <path | ->)
               pullping prompts reset <scenario>

        Every agent prompt is a frame (the handler's or a rule's prompt) with a {task} line; {task} becomes the task text
        of the run's scenario: what the pull request needs from you (a review, changes requested, CI failed, …). The
        built-in texts explain and propose, then wait for your OK; set replaces one with yours (at most
        {{ScenarioText.MaxTaskLength}} characters; the frame keeps the safety line), reset goes back to the built-in. Task texts
        take the prompt placeholders too. Three are notes, not tasks: `resume` is the {resume_note} sentence, which only a
        resumed session gets; `sessionLife` is {session_life_note}, what a session does when a round ends; `takeOver`
        takes the {resume_note} place in a Handle with Another Session run, and may use {lost_session_name}
        {lost_session_id} {lost_agent} {lost_session_dir} {lost_reason} {lost_transcript}.

        Scenarios:
        {{ScenarioOptions}}
          resume            Resume note
          sessionLife       Session life note
          takeOver          Take-over note
        """.ReplaceLineEndings("\n");

    internal static string SetupHelp => """
        Usage: pullping setup guide | prompt | status [--json]
               pullping setup install | uninstall --claude [--print]

        guide: the setup guide for an agent (Claude Code, Codex) that configures PullPing's agent automations with you:
        the questions to ask, the pullping commands for each answer, and how to verify. The copy that matches this
        version of PullPing (also docs/agent-setup.md on GitHub).
        prompt: the text to paste into your agent to start it (Settings → Automations → Copy Setup Prompt).
        status: what is set today, in one snapshot.
        install: adds (or, run again after an update, updates) the Claude Code plugin that ships inside the app, with your
        own `claude`. It keeps a live connection, so events reach sessions that are already open. uninstall removes it.
        --print shows the commands and runs nothing.
        """.ReplaceLineEndings("\n");

    internal static string BackgroundHelp => """
        Usage: pullping background status | on | off [--json]
               pullping background set --daily-cap <n>
               pullping background run review|summarize|triage --pr <url | owner/repo#n> [--dry-run] [--json]
                 (a discussion: its url)
               pullping background list [--json]
               pullping background cancel <run id>

        Background runs (Settings → Automations → Background Runs; off by default): PullPing starts your agent without a
        terminal on one pull request, issue or discussion, and the run ends in a draft. The agent can only read: PullPing
        fetches the diff and the discussion into the run's folder first, and the agent gets read-only file tools on that
        folder and the repository's folder: no shell, no network, no MCP servers, no write tools. Background runs need Claude Code
        (2.1.248 or later) for now: with Codex as the agent, a run is refused. Nothing is posted to GitHub until you click
        Post in PullPing's draft window: no command posts, and an approval or a change request is never automatic.

        review: others' open pull requests that are not drafts, with the Review requested task (Re-review when you
        reviewed an older commit; pullping prompts). summarize: any pull request. triage: an open issue or
        discussion; ends in a draft reply (the New issue task, on a discussion the Discussion activity one: pullping
        prompts show issueTriage, discussion). At most 2 runs at once (limits.backgroundAtOnce) and 10 waiting
        (limits.backgroundWaiting), at most --daily-cap runs (default 20) in 24 hours, automatic and manual together; a run
        stops after 10 minutes (limits.backgroundMinutes). Change them with pullping settings set.
        Runs use Handle with Agent's agent and command (pullping handler set); a rule with --background uses its own.

        on, off, status: the switch. set --daily-cap: 1 to 1000.
        run: queues the run; PullPing (it must be running) starts it within 30 seconds. --dry-run prints the working
        directory, the run folder, the agent's command line and the whole prompt, and writes and starts nothing.
        list: background runs, newest first. cancel: a queued run at once, a running one within 30 seconds.
        The drafts: pullping drafts.
        """.ReplaceLineEndings("\n");

    internal static string DraftsHelp => """
        Usage: pullping drafts list [--json]
               pullping drafts show <run id> [--json]
               pullping drafts discard <run id>

        What background runs drafted, kept 7 days: a review (summary, suggested verdict, body), a summary or a reply
        (triage, on an issue or a discussion). Read them here; post a review or a reply only in PullPing's draft
        window (the notification's Review Draft…, or the item's Agent Draft section), where you choose Comment,
        Request changes or Approve (a reply posts as a comment). No command posts. discard deletes one.
        <run id>: a unique prefix of at least 4 characters (pullping drafts list).
        """.ReplaceLineEndings("\n");

    private static readonly ValueSet<string> WriteOptions = [
        "name", "on", "prompt", "prompt-file", "cwd", "scope", "repos", "actors", "my-review", "agent", "command", "launcher",
        "custom-command", "repeat", "pr", "session", "expires", "by", "target", "background", "applies-to", "focus", "delay",
        .. Limits.Own.Select(x => x.Option)
    ];
    private static readonly ValueSet<string> WriteFlags = ["ask", "auto", "enable", "disable", "json"];

    /// <param name="args">Without the program's name. `run`, `session resume`, `session prune`, `handler run`, `live retry` and `live listen` are the program's own.</param>
    /// <param name="installed">`ILauncher.IsInstalled`; null = all Windows launchers are available.</param>
    /// <param name="state">The tracked pull requests, read only when a command needs them.</param>
    /// <param name="prefs">null = `Prefs.Memory()`.</param>
    internal static CliResult Run(IReadOnlyList<string> args, AutomationStore store, IReadOnlyDictionary<string, string> env, DateTimeOffset now, Func<Launcher, bool>? installed = null,
        Func<TrackedState>? state = null, string version = "", Prefs? prefs = null, Func<bool>? appRunning = null)
    {
        var group = args.FirstOrDefault() ?? "--help";
        CliResult result;
        try
        {
            result = Dispatch(group, args, store, env, now, launcher => launcher.IsHere && installed?.Invoke(launcher) != false,
                state ?? (() => new()), version, prefs ?? Prefs.Memory(), appRunning ?? (() => false));
        }
        catch (Exception e)
        {
            result = Outcome(e, group);
        }
        return store.Failure is { } failure ? Outcome(new Failure(failure), group) : result;
    }

    private static CliResult Dispatch(string group, IReadOnlyList<string> args, AutomationStore store, IReadOnlyDictionary<string, string> env,
        DateTimeOffset now, Func<Launcher, bool> installed, Func<TrackedState> state, string version, Prefs prefs, Func<bool> appRunning)
    {
        var command = args.Count > 1 ? args[1] : "--help";
        var rest = args.Skip(2).ToValueList();
        return group switch
        {
            "rule" or "hook" => Automations(group == "hook", command, rest, store, env, now, installed),
            "session" => SessionCommand(command, rest, store, env, now, state),
            "live" => LiveCLI.Run(args.Skip(1).ToValueList(), store, env, now),
            "handler" => CliResult.Done(HandlerCommand(command, rest, store, env, now, installed)),
            "runs" => CliResult.Done(Runs(args.Skip(1).ToValueList(), store, now, state)),
            "activity" => CliResult.Done(Activity(args.Skip(1).ToValueList(), env, now)),
            "analytics" => CliResult.Done(Analytics(args.Skip(1).ToValueList(), env, now)),
            "automations" => CliResult.Done(Master(command, rest, store, env)),
            "kinds" => CliResult.Done(KindList(args.Skip(1).ToValueList())),
            "launchers" => CliResult.Done(LauncherList(args.Skip(1).ToValueList(), installed)),
            "targets" => CliResult.Done(TargetsCommand(command, rest, store, env, installed)),
            "prompts" => CliResult.Done(PromptsCommand(command, rest, store, env)),
            "setup" => CliResult.Done(SetupCommand(command, rest, store, env, installed, version)),
            "background" => CliResult.Done(BackgroundCommand(command, rest, store, env, now, state)),
            "drafts" => CliResult.Done(DraftsCommand(command, rest, store, env, now)),
            "settings" => SettingsCommand(command, rest, prefs, store, env, now, installed),
            "accounts" => CliResult.Done(AccountsCommand(command, rest, prefs)),
            "dismiss" or "undismiss" => CliResult.Done(Queue("pr", group, [command, .. rest], prefs, store, env, now, state, appRunning)),
            "pr" or "repos" => CliResult.Done(Queue(group, command, rest, prefs, store, env, now, state, appRunning)),
            "--version" or "version" => CliResult.Done(version.Length == 0 ? "unknown (a development build)" : version),
            "--help" or "help" or "-h" => CliResult.Done(Help),
            _ => throw new Usage($"unknown command '{group}'"),
        };
    }

    private static Func<string>? HelpFor(string group) => group switch
    {
        "rule" => () => RuleHelp,
        "hook" => () => HookHelp,
        "run" => () => RunHelp,
        "runs" => () => RunsHelp,
        "automations" => () => AutomationsHelp,
        "session" => () => SessionHelp,
        "handler" => () => HandlerHelp,
        "activity" => () => ActivityHelp,
        "targets" => () => TargetsHelp,
        "prompts" => () => PromptsHelp,
        "setup" => () => SetupHelp,
        "background" => () => BackgroundHelp,
        "drafts" => () => DraftsHelp,
        "settings" => () => SettingsHelp,
        "analytics" => () => AnalyticsHelp,
        "accounts" => () => AccountsHelp,
        "pr" or "dismiss" or "undismiss" => () => PrHelp,
        "repos" => () => ReposHelp,
        "live" => () => LiveCLI.Help,
        _ => null,
    };

    /// <summary>Output, error text and exit status for an error `Run` or `PrepareRun` threw. (Swift's `outcome`.)</summary>
    internal static CliResult Outcome(Exception error, string group) => error switch
    {
        Usage when group == "session" => new("", $"pullping: {error.Message} (see pullping session --help)", 2),
        Usage => new("", $"pullping: {error.Message}\nRun `pullping {(HelpFor(group) is null ? "" : group + " ")}--help` for usage.", 2),
        HelpRequested => CliResult.Done(HelpFor(group)?.Invoke() ?? Help),
        _ => new("", $"pullping: {error.Message}", 1),
    };

    // Reading the command line

    private static ValueSet<string> CliWords(params string[] names) => names.ToValueSet();

    /// <summary>`--key value` options and bare `--flag`s; anything else is positional. `--help` anywhere prints the help.</summary>
    internal static (Dictionary<string, string> Values, HashSet<string> Flags, List<string> Positional) Parse(IReadOnlyList<string> args, IReadOnlySet<string> options, IReadOnlySet<string> flags)
    {
        var (values, set, positional) = (new Dictionary<string, string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal), new List<string>());
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal)) { positional.Add(arg); continue; }
            var name = arg[2..];
            if (name == "help") throw new HelpRequested();
            if (flags.Contains(name)) { set.Add(name); continue; }
            if (!options.Contains(name)) throw new Usage($"unknown option {arg}");
            if (++i >= args.Count) throw new Usage($"{arg} needs a value");
            values[name] = args[i];
        }
        return (values, set, positional);
    }

    internal static void NoArguments(IReadOnlyList<string> positional)
    {
        if (positional.Count > 0) throw new Usage($"unexpected argument {positional[0]}");
    }

    /// <summary>
    /// `https://github.com/o/r/pull/12`, `…/issues/12`, `…/discussions/12`, or `o/r#12` (a pull request or an issue). Not an
    /// organization's `/orgs/o/discussions/12`: it doesn't say which repository.
    /// </summary>
    internal static PRRef? ParseRef(string text)
    {
        text = Text.TrimSpaces(text);
        var (repo, number, discussion) = ("", (int?)null, false);
        if (Url.Parse(text) is { Scheme: "http" or "https" } url)
        {
            var parts = url.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4 || parts[2] is not ("pull" or "issues" or "discussions") || (parts[0] == "orgs" && parts[2] == "discussions")) return null;
            (repo, number, discussion) = ($"{parts[0]}/{parts[1]}", Text.Int(parts[3]), parts[2] == "discussions");
        }
        else if (text.LastIndexOf('#') is >= 0 and var hash) (repo, number) = (text[..hash], Text.Int(text[(hash + 1)..]));
        return number is > 0 and var n && LaunchPlanner.IsValidRepo(repo) ? new PRRef(repo, n, discussion) : null;
    }

    /// <summary>The value of `--pr`; null when it was not given.</summary>
    internal static PRRef? Ref(string? value) => value is null ? null
        : ParseRef(value) ?? throw new Usage($"--pr: expected a pull request, issue or discussion URL or owner/repo#number, got {value}");

    internal static ValueList<string> List(string text) => text.Split(',').Select(Text.TrimSpaces).Where(x => x.Length > 0).ToValueList();

    /// <summary>Relative to `PWD` (Git Bash writes it its own way) or the current folder, `~` expanded, `..` resolved. (Swift's `path`.)</summary>
    internal static string PathOf(string raw, IReadOnlyDictionary<string, string> env)
    {
        var path = Paths.FromGitBash(Paths.Expand(raw, Paths.Home(env)));
        if (Paths.IsAbsolute(path)) return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var here = Paths.Variable(env, "PWD") is { } pwd && Paths.IsAbsolute(Paths.FromGitBash(pwd)) ? Paths.FromGitBash(pwd) : Environment.CurrentDirectory;
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path, here));
    }

    /// <summary>`--prompt-file` becomes `--prompt`; read before the lock: stdin may take its time.</summary>
    internal static void ReadPromptFile(Dictionary<string, string> values, IReadOnlyDictionary<string, string> env)
    {
        if (!values.Remove("prompt-file", out var file)) return;
        if (values.ContainsKey("prompt")) throw new Usage("use --prompt or --prompt-file, not both");
        values["prompt"] = Contents(file, "--prompt-file", env);
    }
    // rule / hook

    private static CliResult Automations(bool hook, string command, IReadOnlyList<string> args, AutomationStore store, IReadOnlyDictionary<string, string> env,
        DateTimeOffset now, Func<Launcher, bool> installed)
    {
        var noun = hook ? "hook" : "rule";
        switch (command)
        {
            case "add" or "edit" or "enable" or "disable":
            {
                var (values, flags, positional) = Parse(command is "add" or "edit" ? args : [.. args, $"--{command}"], WriteOptions, WriteFlags);
                ReadPromptFile(values, env);
                Automation saved;
                if (command == "add")
                {
                    NoArguments(positional);
                    var a = Defaults(values, hook, store.Load().LimitOf(Limit.HookDays), env, now);
                    Apply(values, flags, ref a, hook, env, now, installed);
                    saved = store.Mutate(file =>
                    {
                        SelectTarget(values, ref a, file);
                        a = a with { Defaults = file.Limits ?? [] };
                        file.Automations = file.Automations.Add(a);
                        if (SessionLinkFor(a, values, env, now) is { } link) file.SetLink(link);
                        return a;
                    });
                }
                else
                {
                    if (positional.Count != 1) throw new Usage($"{command} takes one id prefix");
                    if (values.Count == 0 && flags.All(x => x == "json")) throw new Usage("edit needs an option to change");
                    saved = store.Mutate(file =>
                    {
                        var a = Resolve(positional[0], file.Automations, hook);
                        Apply(values, flags, ref a, hook, env, now, installed);
                        SelectTarget(values, ref a, file);
                        file.Automations = file.Automations.SetItem(file.Automations.FindIndex(x => x.Id == a.Id), a);
                        if (SessionLinkFor(a, values, env, now) is { } link) file.SetLink(link);
                        return a;
                    });
                }
                var output = flags.Contains("json") ? EncodeText(saved.ToJson()) : Summary(saved, command == "add" ? "Added" : "Updated", values.GetValueOrDefault("on"));
                var note = saved.Mode == RunMode.Ask && saved.DelayMinutes > 0 ? "note: --delay has no effect until the rule runs automatically (--auto): a Run button starts at once"
                    : saved.Mode == RunMode.Auto && saved.Actors.Count == 0
                    ? $"note: {(saved.UsesLinkedSession ? "resumes the pull request's linked session" : "runs")} for events by anyone who can comment on the repository; add --actors to limit it" : "";
                var alone = Kinds.Where(x => (x is EventKind.DiscussionOpened or EventKind.Answered) && saved.Kinds.Contains(x)).Select(x => x.Raw()).ToArray();
                var never = saved.IsHook || saved.AppliesTo.Contains(AutomationTarget.Discussions) || alone.Length == 0 ? ""
                    : $"note: {string.Join(" and ", alone)} only {(alone.Length == 1 ? "arrives" : "arrive")} on discussions, which this rule does not apply to (--applies-to discussions)";
                var unseen = saved.IsHook || saved.AppliesTo.Contains(AutomationTarget.Watched) || !saved.Kinds.Contains(EventKind.PullOpened) ? ""
                    : "note: pullOpened only arrives on pull requests you only watch, which this rule does not apply to (--applies-to watched)";
                return new(output, string.Join("\n", new[] { note, never, unseen }.Where(x => x.Length > 0)), 0);
            }
            case "show":
            {
                var (_, flags, positional) = Parse(args, CliWords(), CliWords("json"));
                if (positional.Count != 1) throw new Usage("show takes one id prefix");
                var a = Resolve(positional[0], store.Load().Automations, hook);
                return CliResult.Done(flags.Contains("json") ? EncodeText(a.ToJson()) : Show(a));
            }
            case "list":
            {
                var (values, flags, positional) = Parse(args, hook ? CliWords("pr") : CliWords(), CliWords("json"));
                NoArguments(positional);
                var filter = Ref(values.GetValueOrDefault("pr"));
                var items = store.Load().Automations.Where(x => x.IsHook == hook && (filter is null || x.Pr?.Matches(filter) == true)).ToArray();
                if (flags.Contains("json")) return CliResult.Done(EncodeText(Json.Array(items.Select(x => x.ToJson()))));
                return CliResult.Done(items.Length == 0 ? $"No {noun}s." : string.Join("\n", items.Select(Row)));
            }
            case "rm": return CliResult.Done(Remove(args, hook, store));
            case "kinds" when hook: return CliResult.Done(KindList(args));
            case "--help" or "help": throw new HelpRequested();
            default: throw new Usage($"unknown {noun} command {command}");
        }
    }

    private static SessionLink? SessionLinkFor(Automation a, IReadOnlyDictionary<string, string> values, IReadOnlyDictionary<string, string> env, DateTimeOffset now) =>
        values.ContainsKey("session") && a.Pr is { } pr && a.SessionID is { } id && !a.UsesLinkedSession && !CoordinatorSelfLink(id, env)
            ? new(pr, a.Agent, id, a.WorkingDirectory, now, "cli", a.By) : null;

    /// <summary>`--target &lt;id | default&gt;`, or the older `--launcher` (`--custom-command` alone on a custom one).</summary>
    internal static void SelectTarget(IReadOnlyDictionary<string, string> values, ref Automation a, AutomationFile file, bool handler = false)
    {
        if (values.GetValueOrDefault("target") is { } id)
        {
            if (values.ContainsKey("launcher")) throw new Usage("use --target or --launcher, not both");
            if (id != "default") CheckTarget(id, file);
            a = a with { Target = id == "default" ? null : id };
        }
        else if (values.ContainsKey("launcher") || (values.ContainsKey("custom-command") && a.Launcher == Launcher.Custom))
        {
            var launcher = a.Launcher;
            var line = Text.Trim(a.CustomCommand);
            var launcherID = launcher.Raw().ToLowerInvariant();
            var match = launcher == Launcher.Custom
                ? file.Targets.FirstOrDefault(x => x.Launcher == Launcher.Custom && Text.Same(Text.Trim(x.CustomCommand), line))
                : file.Targets.FirstOrDefault(x => x.Id == launcherID) ?? file.Targets.FirstOrDefault(x => x.Launcher == launcher);
            if (match is null)
            {
                if (file.Targets.Count >= LaunchTarget.MaxCount)
                    throw new Usage($"--launcher: there are already {LaunchTarget.MaxCount} targets; pick one with --target, or remove one (pullping targets)");
                match = file.NewTarget(launcher, a.CustomCommand) with { Source = "cli", By = a.By };
                file.Targets = file.Targets.Add(match);
            }
            if (handler) file.MakeDefault(match.Id);
            else a = a with { Target = match.Id };
        }
        var target = file.TargetFor(a).Target;
        a = a with { Launcher = target.Launcher, CustomCommand = target.CustomCommand };
    }

    private static Automation Defaults(IReadOnlyDictionary<string, string> values, bool hook, int hookDays, IReadOnlyDictionary<string, string> env, DateTimeOffset now)
    {
        foreach (var key in hook ? new[] { "pr", "on", "prompt" } : ["name", "on"])
        {
            if (values.ContainsKey(key)) continue;
            throw new Usage(key switch
            {
                "prompt" => "--prompt or --prompt-file is required",
                "on" => "--on is required (see pullping kinds)",
                _ => $"--{key} is required",
            });
        }
        var a = new Automation("", [], Automation.DefaultDirectory, createdAt: now);
        if (!hook || Ref(values.GetValueOrDefault("pr")) is not { } pr) return a;
        var session = values.GetValueOrDefault("session");
        if (session == "") throw new Usage("--session is empty ($CLAUDE_CODE_SESSION_ID is set only inside Claude Code); leave it out for a new session");
        var cwd = !values.ContainsKey("cwd") && session is not (null or Automation.LinkedSession)
            ? DirectoryFor(env.GetValueOrDefault("PWD") ?? Environment.CurrentDirectory, hook: true, env) : a.WorkingDirectory;
        return a with { Name = $"{pr.InWords} hook", MaxRunsPerPR = 1, ExpiresAt = now.Plus(hookDays * 86_400.0), WorkingDirectory = cwd };
    }

    /// <summary>A file's text, relative to `PWD`; `-` reads stdin.</summary>
    internal static string Contents(string file, string option, IReadOnlyDictionary<string, string> env)
    {
        try
        {
            byte[]? data;
            if (file == "-")
            {
                using var all = new MemoryStream();
                Console.OpenStandardInput().CopyTo(all);
                data = all.ToArray();
            }
            else data = Files.Read(PathOf(file, env));
            // A byte order mark is Windows' editors' own and no part of the text.
            if (data is not null) return new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true).GetString(data.AsSpan(data.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? 3 : 0));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        throw new Usage($"can't read {option} {file}");
    }

    /// <summary>The options of `rule|hook add|edit` on `a`. Throws `Usage` or `Failure`; then `a` is as it was.</summary>
    internal static void Apply(IReadOnlyDictionary<string, string> values, IReadOnlySet<string> flags, ref Automation a, bool hook, IReadOnlyDictionary<string, string> env, DateTimeOffset now,
        Func<Launcher, bool>? installed = null)
    {
        var wasAutomatic = a.Mode == RunMode.Auto && a.Enabled;
        var other = (hook ? new[] { "scope", "applies-to", "repos", "my-review" } : ["pr", "expires"]).FirstOrDefault(values.ContainsKey);
        if (other is not null)
            throw new Usage(hook ? $"--{other} is for rules only: a hook matches its one pull request"
                : other == "expires" ? "--expires is for hooks only: rules don't expire" : $"--{other} is for hooks only");
        if (hook && values.ContainsKey("delay")) throw new Usage("--delay is for rules only: a hook starts at once");
        if (hook && values.ContainsKey("background")) throw new Usage("--background is for rules only: a hook always opens a session");
        var session = values.GetValueOrDefault("session");
        if (!hook && session is not (null or "" or Automation.LinkedSession))
            throw new Usage("--session on a rule can only be linked (the pull request's linked session): a rule covers many pull requests");
        foreach (var (one, two) in new[] { ("ask", "auto"), ("enable", "disable") })
            if (flags.Contains(one) && flags.Contains(two)) throw new Usage($"use --{one} or --{two}, not both");

        var edited = a;
        if (values.GetValueOrDefault("name") is { } name) edited = edited with { Name = PromptTemplate.Clean(name, 200) };
        if (values.GetValueOrDefault("on") is { } on) edited = edited with { Kinds = a.Id == Automation.HandlerID && on == "all" ? [] : KindSet(on) };
        if (values.GetValueOrDefault("prompt") is { } prompt) edited = edited with { Prompt = prompt };
        if (values.GetValueOrDefault("cwd") is { } cwd) edited = edited with { WorkingDirectory = DirectoryFor(cwd, hook, env) };
        if (values.GetValueOrDefault("scope") is { } scope) edited = edited with { Scope = Choice<AutomationScope>(scope, "--scope") };
        if (values.GetValueOrDefault("applies-to") is { } targets)
        {
            var names = List(targets);
            if (names.Count == 0) throw new Usage("--applies-to needs at least one of involved, watched, issues or discussions");
            edited = edited with
            {
                AppliesTo = names.Select(raw => RawValue.Parse<AutomationTarget>(raw)
                    ?? throw new Usage($"--applies-to must be involved, watched, issues or discussions (comma separated), got {raw}")).ToValueSet()
            };
        }
        if (values.GetValueOrDefault("my-review") is { } review)
        {
            var condition = RawValue.Parse<MyReviewCondition>(review);
            if (condition is null && review != "any") throw new Usage("--my-review must be none, changes-requested, approved, commented, not-approved or any");
            edited = edited with { MyReview = condition };
        }
        if (values.GetValueOrDefault("repos") is { } repos)
        {
            var names = List(repos);
            if (names.FirstOrDefault(x => !Regex.IsMatch(x, @"\A!?[A-Za-z0-9_.-]+/(?:[A-Za-z0-9_.-]+|\*)\z",
                    RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)) is { } bad)
                throw new Usage($"--repos: expected owner/name, owner/* or either with a leading ! (leave out), got {bad}");
            edited = edited with { Repos = names };
        }
        if (values.GetValueOrDefault("actors") is { } actors) edited = edited with { Actors = List(actors) };
        if (flags.Contains("ask")) edited = edited with { Mode = RunMode.Ask };
        if (flags.Contains("auto")) edited = edited with { Mode = RunMode.Auto };
        if (values.GetValueOrDefault("delay") is { } delay)
            edited = edited with { DelayMinutes = RuleDelay.Parse(delay) ?? throw new Usage("--delay must be a number with m, h or d, at most 7d (30m, 2h, 1d), or 0 for no wait") };
        if (values.GetValueOrDefault("agent") is { } agent) edited = edited with { Agent = Choice<AgentKind>(agent, "--agent") };
        if (values.GetValueOrDefault("command") is { } command) edited = edited with { AgentCommand = command };
        if (values.GetValueOrDefault("launcher") is { } launcher)
        {
            var chosen = LauncherChoice(launcher);
            if (installed?.Invoke(chosen) == false)
                throw new Usage($"--launcher {launcher}: {chosen.Title} is not installed (see pullping launchers)");
            edited = edited with { Launcher = chosen };
        }
        if (values.GetValueOrDefault("custom-command") is { } custom) edited = edited with { CustomCommand = custom };
        foreach (var limit in Limits.Own)
        {
            if (values.GetValueOrDefault(limit.Option) is not { } raw) continue;
            if (hook && !Limits.OfHook.Contains(limit))
                throw new Usage($"--{limit.Option} is for rules only: a hook {(limit == Limit.BackgroundMinutes ? "always opens a session" : "is never a first review")}");
            var number = limit.Parse(raw);
            if (number is null && raw != "default") throw new Usage($"--{limit.Option} must be {limit.Allowed} or default");
            edited = edited.WithOwn(limit, number);
        }
        if (Ref(values.GetValueOrDefault("pr")) is { } pr) edited = edited with { Pr = pr };
        if (session is not null)
        {
            if (session.Length > 0 && !LaunchPlanner.IsValidSessionID(session))
                throw new Usage("--session may only contain letters, digits, '.', '_' and '-' (at most 128)");
            edited = edited with { SessionID = session.Length == 0 ? null : session };
            // Claude resumes from the folder where its session started.
            if (hook && !values.ContainsKey("cwd") && edited.Agent == AgentKind.Claude && session.Length > 0 && !edited.UsesLinkedSession
                && ClaudeSessions.LaunchDirectory(session, env) is { } found)
            {
                try { edited = edited with { WorkingDirectory = DirectoryFor(found, hook: true, env) }; }
                catch (Usage) { }
            }
        }
        if (values.GetValueOrDefault("expires") is { } expires)
        {
            if (Text.Int(expires) is not (>= 1 and <= 365 and var days)) throw new Usage("--expires must be 1 to 365 days");
            edited = edited with { ExpiresAt = now.Plus(days * 86_400.0) };
        }
        if (values.GetValueOrDefault("background") is { } background)
        {
            var action = RawValue.Parse<BackgroundAction>(background);
            if (action is null && background != "off") throw new Usage("--background must be review, summarize, triage or off");
            edited = edited with { Background = action };
        }
        if (values.GetValueOrDefault("focus") is { } focus) edited = edited with { Focus = FocusChoice(focus, allowDefault: true) };
        if (flags.Contains("enable")) edited = edited with { Enabled = true };
        if (flags.Contains("disable")) edited = edited with { Enabled = false };
        if (Text.IsBlank(edited.Name)) throw new Usage("the name is empty");
        if (Text.IsBlank(edited.Prompt)) throw new Usage("the prompt is empty");
        if (edited.Launcher == Launcher.Custom && Text.IsBlank(edited.CustomCommand)) throw new Usage("--launcher custom needs --custom-command");
        if (edited.Background is not null && BackgroundPlanner.Unsupported(edited.Agent) is { } reason)
            throw new Usage($"{reason}: --background needs --agent claude");
        var notice = edited.AutoNoticeAt;
        if (wasAutomatic && edited.Source != "cli") notice ??= now;  // Settings already gave any automatic-run notice.
        if (!wasAutomatic && edited.Mode == RunMode.Auto && edited.Enabled) notice = null;
        a = edited with { Source = "cli", By = PromptTemplate.Clean(values.GetValueOrDefault("by") ?? env.GetValueOrDefault("CLAUDE_CODE_SESSION_ID") ?? "", 64), AutoNoticeAt = notice };
    }

    internal static OpenFocus? FocusChoice(string raw, bool allowDefault) => allowDefault && raw == "default" ? null
        : RawValue.Parse<OpenFocus>(raw) ?? throw new Usage("--focus must be show or keep" + (allowDefault ? " (or default)" : ""));

    internal static string FocusWord(OpenFocus focus) => $"{focus.Raw()} ({focus.Title})";

    private static ValueSet<EventKind> KindSet(string text)
    {
        var names = List(text);
        if (names.Count == 0) throw new Usage("--on needs at least one kind (see pullping kinds)");
        return names.Select(raw => RawValue.Parse<EventKind>(raw) is { } kind && Kinds.Contains(kind) ? kind
            : throw new Usage($"unknown event kind {raw} (see pullping kinds)")).ToValueSet();
    }

    /// <summary>The value of an option with fixed words; throws `Usage` with all of them. (Swift's `choice`.)</summary>
    /// <summary>One of this PC's terminals; the Mac's are words of the stored files only.</summary>
    private static Launcher LauncherChoice(string raw) => RawValue.Parse<Launcher>(raw) is { IsHere: true } launcher ? launcher
        : throw new Usage($"--launcher must be {string.Join(", ", LauncherText.Here.SkipLast(1).Select(x => x.Raw()))} or {LauncherText.Here[^1].Raw()}");
    internal static T Choice<T>(string raw, string option) where T : struct, Enum
    {
        if (RawValue.Parse<T>(raw) is { } value) return value;
        var names = RawValue.All<T>().Select(x => x.Raw()).ToValueList();
        throw new Usage($"{option} must be {string.Join(", ", names.Take(names.Count - 1))} or {names[^1]}");
    }
    /// <summary>
    /// Swift's `directory(_:hook:env:)`. Hooks: resolved against `PWD`. Rules: absolute ones, `~…` and anything with a placeholder stay as typed (as in the rule editor),
    /// the rest resolves against `PWD`. Without a placeholder it must be a folder PullPing can start the agent in.
    /// </summary>
    internal static string DirectoryFor(string raw, bool hook, IReadOnlyDictionary<string, string> env)
    {
        if (!hook && raw.Contains('{')) return raw;
        var path = Paths.FromGitBash(raw);
        try
        {
            if (hook || (!Paths.IsAbsolute(path) && !path.StartsWith('~'))) path = PathOf(raw, env);
            if (LaunchPlanner.FindDirectory(path, Paths.Home(env)) is not null) return path;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException) { }
        throw new Usage($"--cwd is not an existing directory: {path}");
    }
    internal static Automation Resolve(string prefix, IReadOnlyList<Automation> automations, bool? hook)
    {
        var noun = hook switch { true => "hook", false => "rule", null => "automation" };
        if (Text.Count(prefix) < 4) throw new Usage("the id prefix needs at least 4 characters");
        var found = automations.Where(a => (hook is null || a.IsHook == hook) && a.Id.Lower().StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (found.Length == 0) throw new Failure($"no {noun} matches {prefix}");
        if (found.Length != 1) throw new Failure($"{prefix} matches {found.Length} {noun}s; use more characters");
        return found[0];
    }
    private static string Remove(IReadOnlyList<string> args, bool hook, AutomationStore store)
    {
        var (values, flags, positional) = Parse(args, hook ? CliWords("pr") : CliWords(), hook ? CliWords("all") : CliWords());
        if (Ref(values.GetValueOrDefault("pr")) is { } pr)
        {
            if (!flags.Contains("all") || positional.Count != 0) throw new Usage("rm --pr needs --all, and no id");
            var count = store.Mutate(file =>
            {
                var before = file.Automations.Count;
                file.Automations = file.Automations.RemoveAll(x => x.Pr?.Matches(pr) == true);
                return before - file.Automations.Count;
            });
            return $"Removed {count} {(count == 1 ? "hook" : "hooks")} on {pr.InWords}.";
        }
        if (positional.Count != 1 || flags.Contains("all"))
            throw new Usage(hook ? "rm takes one id prefix, or --pr <ref> --all" : "rm takes one id prefix");
        var removed = store.Mutate(file =>
        {
            var a = Resolve(positional[0], file.Automations, hook);
            file.Automations = file.Automations.RemoveAll(x => x.Id == a.Id);
            return a;
        });
        return removed.Pr is { } item ? $"Removed hook {ShortID(removed)} on {item.InWords}." : $"Removed rule {ShortID(removed)} ({removed.Name}).";
    }

    // Output

    /// <summary>A record as it is stored (`rule show --json`). (Swift's `encode`.)</summary>
    internal static string EncodeText(JsonNode? value) => Json.Write(value, JsonStyle.Pretties);
    /// <summary>An answer made for `--json`. (Swift's `json`.)</summary>
    internal static string JsonText(JsonNode? value) => Json.Write(value, JsonStyle.Output);

    internal static ValueList<string> KindNames(Automation a) => Kinds.Where(a.Kinds.Contains).Select(x => x.Raw()).ToValueList();
    /// <summary>"involved,issues": a rule's or the handler's targets in fixed order.</summary>
    internal static string TargetNames(Automation a) => string.Join(",", RawValue.All<AutomationTarget>().Where(a.AppliesTo.Contains).Select(x => x.Raw()));
    /// <summary>All of a rule, a hook or the handler, for people.</summary>
    internal static string Show(Automation a, IReadOnlyList<(string Name, string Value)>? extra = null)
    {
        var handler = a.Id == Automation.HandlerID;
        List<(string Name, string Value)> rows = [
            ("id", a.Id.Lower()), ("name", a.Name), ("enabled", a.Enabled ? "on" : "off"), ("kinds", handler && a.Kinds.Count == 0 ? "all" : string.Join(",", KindNames(a))),
            ("scope", a.Scope.Raw()), ("applies to", a.IsHook ? "" : TargetNames(a)), ("repos", string.Join(",", a.Repos)), ("actors", string.Join(",", a.Actors)),
            ("my review", a.MyReview?.Raw() ?? "any"), ("mode", a.Mode.Raw()), ("agent", a.Agent.Raw()), ("command", a.AgentCommand), ("target", a.Target ?? "default"),
            ("launcher", a.Launcher.Raw()), ("custom command", a.CustomCommand), ("cwd", a.WorkingDirectory), ("pr", a.Pr?.Text ?? ""), ("session", a.SessionID ?? ""),
            ("expires", a.ExpiresAt?.Iso() ?? ""), ("focus", a.Focus is { } focus ? FocusWord(focus) : "default"), ("source", a.Source), ("by", a.By), ("created", a.CreatedAt.Iso()),
        ];
        var limits = handler ? Limits.OfHandler : a.IsHook ? Limits.OfHook : Limits.Own;
        rows.AddRange(limits.Select(l => (l.Raw(), l.Words(a.LimitOf(l)) + (a.Own(l) is null ? " (default)" : ""))));
        if (!a.IsHook && !handler) rows.Add(("delay", RuleDelay.Short(a.DelayMinutes)));
        if (a.Background is { } background) rows.Add(("background", background.Raw()));
        if (extra is not null) rows.AddRange(extra);
        return string.Join("\n", Table(rows).Concat(["prompt:", .. PromptLines(a.Prompt)]));
    }

    private static string Row(Automation a)
    {
        var on = a.Enabled ? "on" : "off";
        var source = a.Source.Length == 0 ? "-" : a.Source;
        var kinds = string.Join(",", KindNames(a));
        if (a.Pr is { } item)
        {
            var expires = a.ExpiresAt is { } at ? $"expires {at.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}" : "";
            return string.Join("  ", ShortID(a), item.InWords, kinds, AgentWord(a), SessionWord(a), a.Mode.Raw(), expires, on, source);
        }
        var scope = a.Scope.Raw() + (a.AppliesTo == Automation.DefaultTargets ? "" : " " + TargetNames(a));
        var repos = a.Repos.Count == 0 ? "all" : string.Join(",", a.Repos);
        var launcher = a.Background is { } background ? $"background {background.Raw()}" : a.Launcher.Title;
        var limit = a.LimitOf(Limit.MaxRunsPerPR);
        var repeat = limit >= Limits.None ? "no limit" : $"{limit}/pr" + (a.Own(Limit.MaxRunsPerPR) is null ? " (default)" : "");
        List<string> columns = [ShortID(a), a.Name, kinds, scope, repos, a.Mode.Raw(), AgentWord(a), SessionWord(a), launcher, repeat];
        if (a.DelayMinutes > 0) columns.Add($"delay {RuleDelay.Short(a.DelayMinutes)}");
        columns.AddRange([on, source]);
        return string.Join("  ", columns);
    }

    private static string RunWords(Automation a)
    {
        var n = a.LimitOf(Limit.MaxRunsPerPR);
        return (n >= Limits.None ? "no limit on runs" : $"{n} {(n == 1 ? "run" : "runs")}") + (a.Own(Limit.MaxRunsPerPR) is null ? " (the default)" : "");
    }

    private static string Summary(Automation a, string verb, string? on)
    {
        var names = string.Join(", ", on is null ? KindNames(a) : List(on).Distinct(StringComparer.Ordinal));
        var end = a.Enabled ? "." : ", off.";
        if (a.Pr is { } pr)
            return $"{verb} hook {ShortID(a)}: {names} on {pr.InWords} → {AgentWord(a)} ({SessionWord(a)}) in {a.Launcher.Title}, {a.Mode.Raw()}{end}";
        var repos = a.Repos.Count == 0 ? "" : $" ({string.Join(", ", a.Repos)})";
        var items = a.AppliesTo == Automation.DefaultTargets ? "" : $", only {TargetNames(a)}";
        var runs = a.Background is { } action
            ? $"{AgentWord(a)} {(action == BackgroundAction.Review ? "reviews" : action == BackgroundAction.Triage ? "triages" : "summarizes")} in the background (a draft)"
            : $"{AgentWord(a)}{(a.UsesLinkedSession ? " (linked session)" : "")} in {a.Launcher.Title}";
        var delay = a.Delay > 0 ? $" after {RuleDelay.Words(a.DelayMinutes)}" : "";
        return $"{verb} rule {ShortID(a)}: {a.Name} — {names} on {a.Scope.Raw()}{repos}{items} → {runs}, {a.Mode.Raw()}{delay}, {RunWords(a)} per {a.ItemNoun}{end}";
    }

    private static string KindList(IReadOnlyList<string> args)
    {
        var (_, flags, positional) = Parse(args, CliWords(), CliWords("json"));
        NoArguments(positional);
        return flags.Contains("json")
            ? JsonText(Json.Array(Kinds.Select(x => Json.Object(("kind", x.Raw()), ("label", x.Label)))))
            : string.Join("\n", Kinds.Select(x => x.Raw().PadRight(24) + x.Label));
    }

    private static string LauncherList(IReadOnlyList<string> args, Func<Launcher, bool> installed)
    {
        var (_, flags, positional) = Parse(args, CliWords(), CliWords("json"));
        NoArguments(positional);
        return flags.Contains("json")
            ? JsonText(Json.Array(LauncherText.Here.Select(x => Json.Object(("id", x.Raw()), ("title", x.Title), ("installed", installed(x))))))
            : string.Join("\n", LauncherText.Here.Select(x => x.Raw().PadRight(17) + x.Title + (installed(x) ? "" : " (not installed)")));
    }

    // In Swift CRLF is one character, so a split on LF leaves it in the prompt.
    private static IEnumerable<string> PromptLines(string prompt, bool omitEmpty = false) =>
        Regex.Split(prompt, @"(?<!\r)\n", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)).Where(x => !omitEmpty || x.Length != 0).Select(x => "  " + x);

    private static string IndentPrompt(string prompt, bool omitEmpty) => string.Join("\n", PromptLines(prompt, omitEmpty));

    /// <summary>Two columns.</summary>
    internal static ValueList<string> Table(IReadOnlyList<(string Name, string Value)> rows) =>
        rows.Select(x => Text.TrimSpaces(x.Name.PadRight(Math.Max(16, x.Name.Length + 2)) + x.Value)).ToValueList();

    // run

    internal static RunRequest PrepareRun(IReadOnlyList<string> args, AutomationStore store, TrackedState state, IReadOnlyDictionary<string, string> env, DateTimeOffset now)
    {
        if (args.Count == 0) throw new HelpRequested();
        var (values, flags, positional) = Parse(args, CliWords("pr", "scenario", "focus"), CliWords("dry-run", "json"));
        var held = positional.FirstOrDefault() == "now";
        if (positional.Count != (held ? 2 : 1))
            throw new Usage(held ? "run now takes one id prefix (pullping runs --waiting)" : "run takes one id prefix");
        if (held && values.ContainsKey("pr")) throw new Usage("run now takes no --pr: the waiting run has its pull request");
        var picked = values.GetValueOrDefault("scenario") is { } rawScenario ? ScenarioNamed(rawScenario) : (Scenario?)null;
        var focus = values.GetValueOrDefault("focus") is { } rawFocus ? FocusChoice(rawFocus, allowDefault: false) : null;
        var file = store.Load();
        if (store.Failure is { } failure) throw new Failure(failure);
        var waiting = held ? WaitingRunOf(positional[1], file) : null;
        var a = waiting is not null ? Resolve(waiting.AutomationID.Upper(), file.Automations, hook: false) : Resolve(positional[0], file.Automations, hook: null);
        var item = Ref(values.GetValueOrDefault("pr")) ?? waiting?.Delay?.Item ?? a.Pr ?? throw new Usage("--pr is required to run a rule");
        var pr = Tracked(item, state) ?? throw new Failure($"PullPing is not tracking {item.InWords} yet");
        if (!file.Enabled) throw new Failure("Automations are off (pullping automations on)");
        if (AutomationMatcher.Current(a.Id, file.Automations, now) is null)
            throw new Failure(a.Enabled ? $"{a.Name} has expired" : $"{a.Name} is off (pullping {(a.IsHook ? "hook" : "rule")} enable {ShortID(a)})");
        if (a.Refusal(pr) is { } refusal)
            throw new Failure(refusal + (a.IsHook ? "" : $" (pullping rule edit {ShortID(a)} --applies-to)"));
        var eventID = waiting?.Event.Id ?? $"manual:{now.Iso()}";
        if (AutomationMatcher.Blocked(a, pr.Id, eventID, file.Runs, now, manual: true) is { } reason) throw new Failure(reason);
        var resolved = file.Resolved(a, pr.Ref, env, headRef: pr.HeadRef);
        var scenario = picked ?? Scenario.Derive(waiting is null ? [] : [waiting.Event], pr);
        return new(resolved.Automation, a, pr, eventID, flags.Contains("dry-run"), flags.Contains("json"))
        {
            NewSessionID = LaunchPlanner.NewSessionID(resolved.Automation), Folders = file.RepoFolders,
            Hints = file.LinkFor(pr.Ref) is { } link ? [link.Cwd] : [], Note = resolved.Note,
            Target = resolved.Target, Scenario = scenario, Task = file.TaskText(scenario), ResumeNote = file.ResumeNote,
            Focus = focus ?? file.FocusFor(resolved.Automation, pr.Ref), Event = waiting?.Event,
            // Admission removes the wait only after rechecking the gates and reserving the run.
            From = waiting is null ? null : QueueEntry.Of(waiting),
        };
    }

    /// <summary>Cancels a wait or queues a background Run Now. Interactive Run Now leaves the wait for admission.</summary>
    internal static string? Waiting(IReadOnlyList<string> args, AutomationStore store, TrackedState state, DateTimeOffset now, Action<QueuedRun, Automation, TrackedPR?> log)
    {
        var command = args.FirstOrDefault();
        if (command is not ("now" or "cancel")) return null;
        var (_, flags, positional) = Parse(args.Skip(1).ToValueList(), command == "now" ? CliWords("scenario", "focus") : CliWords(),
            command == "now" ? CliWords("dry-run", "json") : CliWords());
        if (positional.Count != 1) throw new Usage($"run {command} takes one id prefix (pullping runs --waiting)");
        var file = store.Load();
        if (store.Failure is { } failure) throw new Failure(failure);
        var q = WaitingRunOf(positional[0], file);
        var delay = q.Delay!;
        var item = delay.Item.InWords;
        var name = delay.Rule;
        var rule = file.Automations.FirstOrDefault(x => x.Id == q.AutomationID);
        var pr = state.Prs.Find(q.Event.PrID);
        if (command == "cancel")
        {
            var cancelled = store.Mutate(f => RuleDelay.Cancel(delay.Id, f, pr?.HeadOID, now));
            if (store.Failure is { } broken) throw new Failure(broken);
            if (cancelled is null) throw new Failure("that run started or was cancelled a moment ago");
            log(cancelled, rule ?? new Automation(name, [], "", id: q.AutomationID), pr);
            return $"Cancelled {name} on {item}.";
        }
        if (rule?.BackgroundAction is not { } action) return null;
        if (flags.Contains("dry-run")) throw new Usage($"--dry-run: {name} runs in the background; pullping background run --dry-run shows such a run");
        if (pr is null) throw new Failure($"PullPing is not tracking {item} yet");
        if (!file.Enabled) throw new Failure("Automations are off (pullping automations on)");
        if (!rule.Enabled) throw new Failure($"{name} is off (pullping rule enable {ShortID(rule)})");
        if ((AutomationMatcher.Blocked(rule, pr.Id, q.Event.Id, file.Runs, now, manual: true)
            ?? BackgroundPlanner.Unsupported(rule.Agent) ?? BackgroundQueue.Eligible(action, pr)) is { } reason) throw new Failure(reason);
        var admitted = store.Admit(new Admission
        {
            Automation = rule, Pr = pr, Event = q.Event, EventID = q.Event.Id,
            From = [QueueEntry.Of(q)], Background = action, Name = name, Now = now,
        });
        if (!admitted.Go) throw new Failure(store.Failure ?? admitted.Reason);
        var runID = admitted.RunID;
        if (flags.Contains("json"))
            return JsonText(Json.Object(("runID", runID), ("status", "queued"), ("action", action.Raw()), ("pr", $"{pr.Repo}#{pr.Number}")));
        return $"Queued {name} on {item} (run {runID[..8]}). PullPing starts it within 30 seconds.";
    }

    private static QueuedRun WaitingRunOf(string prefix, AutomationFile file)
    {
        if (Text.Count(prefix) < 4) throw new Usage("the id prefix needs at least 4 characters");
        var found = file.QueuedRuns.Where(q => q.Delay?.Id.Lower().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true).ToArray();
        if (found.Length == 0) throw new Failure($"no waiting run matches {prefix} (pullping runs --waiting)");
        if (found.Length != 1) throw new Failure($"{prefix} matches {found.Length} waiting runs; use more characters");
        return found[0];
    }

    /// <summary>Swift's `scenario(_:)`.</summary>
    internal static Scenario ScenarioNamed(string raw) => RawValue.Parse<Scenario>(raw) ?? throw new Usage($"unknown scenario {raw} (pullping prompts list)");
    private static void CheckTarget(string? id, AutomationFile file)
    {
        if (id is not null && !file.Targets.Any(x => x.Id == id)) throw new Usage($"--target {id}: no such target (pullping targets list)");
    }

    internal static RunRequest PrepareHandlerRun(IReadOnlyList<string> args, AutomationStore store, TrackedState state, IReadOnlyDictionary<string, string> env, DateTimeOffset now)
    {
        var (values, flags, positional) = Parse(args, CliWords("pr", "prompt", "prompt-file", "by", "target", "scenario", "focus"),
            CliWords("force", "json", "no-prompt"));
        NoArguments(positional);
        if (flags.Contains("no-prompt") && (values.ContainsKey("prompt") || values.ContainsKey("prompt-file")))
            throw new Usage("use --prompt or --no-prompt, not both");
        ReadPromptFile(values, env);
        var item = Ref(values.GetValueOrDefault("pr")) ?? throw new Usage("--pr is required");
        var picked = values.GetValueOrDefault("scenario") is { } rawScenario ? ScenarioNamed(rawScenario) : (Scenario?)null;
        var file = store.Load();
        if (store.Failure is { } failure) throw new Failure(failure);
        var target = values.GetValueOrDefault("target");
        CheckTarget(target, file);
        if (!file.Enabled) throw new Failure("Automations are off (pullping automations on)");
        if (!file.Handler.Enabled) throw new Failure("Handle with Agent is off (pullping handler on)");
        var link = file.LinkFor(item) ?? throw new Failure($"No session linked to {item.InWords} (pullping session find --pr <url> --link)");
        if (link.SessionID == env.GetValueOrDefault("CLAUDE_CODE_SESSION_ID"))
            throw new Failure($"Session {Text.Prefix(link.SessionID, 8)}… is this session; continue here");
        var pr = Tracked(item, state) ?? throw new Failure($"PullPing is not tracking {item.InWords} yet");
        if (link.Source == "app" && file.Handler.Refusal(pr) is { } refusal) throw new Failure(refusal + " (pullping handler set --applies-to)");
        var transcript = SessionFinder.TranscriptOf(link.Agent, link.SessionID, env);
        if (transcript is null && link.Agent == AgentKind.Claude && ClaudeSessions.ProjectDirectories(env).Count > 0)
            throw LaunchError.SessionGone(link.SessionID);
        var last = file.Runs.LastOrDefault(x => x.AutomationID == Automation.HandlerID && x.PrID == pr.Id && x.Ok && x.Label.Contains(" (resume ", StringComparison.Ordinal));
        if (last is not null && now.Since(last.At) < 60)
            throw new Failure($"Handed off {(int)Math.Max(0, now.Since(last.At))} s ago");
        if (AutomationMatcher.Blocked(file.Handler, pr.Id, "manual:", file.Runs, now, manual: true) is { } reason) throw new Failure(reason);
        var focus = values.GetValueOrDefault("focus") is { } rawFocus ? FocusChoice(rawFocus, allowDefault: false)!.Value : link.Focus ?? file.AutoFocus;
        var handler = file.Handler with { SessionID = Automation.LinkedSession, Prompt = values.GetValueOrDefault("prompt") ?? file.Handler.Prompt };
        var resolved = file.Resolved(handler, pr.Ref, env, target: target, headRef: pr.HeadRef);
        var by = PromptTemplate.Clean(values.GetValueOrDefault("by") ?? env.GetValueOrDefault("CLAUDE_CODE_SESSION_ID") ?? "", 64);
        var scenario = picked ?? Scenario.Derive([], pr);
        return new(resolved.Automation, file.Handler, pr, $"manual:{now.Iso()}", false, flags.Contains("json"))
        {
            Folders = file.RepoFolders, Hints = [link.Cwd], Note = resolved.Note + (by.Length == 0 ? "" : $" · by {by}"), Handoff = true,
            Target = resolved.Target, Prompt = !flags.Contains("no-prompt"), Scenario = scenario, Task = file.TaskText(scenario), ResumeNote = file.ResumeNote,
            Focus = focus,
        };
    }

    internal static RunRequest PrepareHandlerDryRun(IReadOnlyList<string> args, AutomationStore store, TrackedState state, IReadOnlyDictionary<string, string> env, DateTimeOffset now)
    {
        var (values, flags, positional) = Parse(args, CliWords("pr", "target", "scenario", "focus"), CliWords("dry-run", "new", "resume", "no-prompt", "json"));
        NoArguments(positional);
        if (!flags.Contains("dry-run")) throw new Usage("handler run needs --dry-run: real runs start from the app or with pullping session resume");
        if (flags.Contains("new") && flags.Contains("resume")) throw new Usage("use --new or --resume, not both");
        if (flags.Contains("new") && flags.Contains("no-prompt")) throw new Usage("--no-prompt is for a resume: a new session needs its prompt");
        var item = Ref(values.GetValueOrDefault("pr")) ?? throw new Usage("--pr is required");
        var picked = values.GetValueOrDefault("scenario") is { } rawScenario ? ScenarioNamed(rawScenario) : (Scenario?)null;
        var file = store.Load();
        if (store.Failure is { } failure) throw new Failure(failure);
        var target = values.GetValueOrDefault("target");
        CheckTarget(target, file);
        var pr = Tracked(item, state) ?? throw new Failure($"PullPing is not tracking {item.InWords} yet");
        if (!file.Enabled) throw new Failure("Automations are off (pullping automations on)");
        if (!file.Handler.Enabled) throw new Failure("Handle with Agent is off (pullping handler on)");
        if (file.Handler.Refusal(pr) is { } refusal) throw new Failure(refusal + " (pullping handler set --applies-to)");
        if (AutomationMatcher.Blocked(file.Handler, pr.Id, "manual:", file.Runs, now, manual: true) is { } reason) throw new Failure(reason);
        var link = file.LinkFor(pr.Ref);
        var resume = flags.Contains("resume") || (!flags.Contains("new") && link is not null);
        if (flags.Contains("no-prompt") && !resume) throw new Failure($"No session linked to {pr.Ref.InWords}: --no-prompt resumes one");
        var handler = file.Handler with { SessionID = resume ? Automation.LinkedSession : null };
        var resolved = file.Resolved(handler, pr.Ref, env, target: target, headRef: pr.HeadRef);
        var scenario = picked ?? Scenario.Derive([], pr);
        return new(resolved.Automation, file.Handler, pr, $"manual:{now.Iso()}", true, flags.Contains("json"))
        {
            NewSessionID = LaunchPlanner.NewSessionID(resolved.Automation), Folders = file.RepoFolders, Hints = link is null ? [] : [link.Cwd],
            Note = resolved.Note, Target = resolved.Target, Prompt = !flags.Contains("no-prompt"), Scenario = scenario,
            Task = file.TaskText(scenario), ResumeNote = file.ResumeNote,
            Focus = values.GetValueOrDefault("focus") is { } rawFocus ? FocusChoice(rawFocus, allowDefault: false)!.Value : OpenFocus.Show,
        };
    }
    /// <summary>After the start: `AutomationStore.Finish` and the answer. The record itself was made by `AutomationStore.Admit`.</summary>
    internal static CliResult FinishRun(RunRequest request, string runID, string? error, AutomationStore store, DateTimeOffset now, string? cwd = null)
    {
        var a = request.Automation;
        var item = request.Pr.Ref;
        var detail = error ?? (request.Delivered ? "Live connection" : a.Launcher.Title) + request.Note;
        try
        {
            var finished = store.Finish(runID, error, detail, file =>
            {
                if (error is not null || request.NewSessionID is not { } id || cwd is null) return;
                file.SetLink(new(item, AgentKind.Claude, id, cwd, now, "cli", ""));
                file.Runs = file.Runs.Select(x => x.RunID == runID ? x with { SessionID = id } : x).ToValueList();
            });
            if (store.Failure is { } failure) return error is null ? new(StartedText(), $"pullping: started, but not saved: {failure}", 0) : Outcome(new Failure(failure), "run");
            if (!finished) return Outcome(new Failure($"no run matches {runID}"), "run");
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException)
        {
            // It runs. "Failed" would make the caller start another one; the app asks about the run ("Not confirmed").
            if (error is null) return new(StartedText(), $"pullping: started, but not saved: {store.Failure ?? e.Message}", 0);
            return Outcome(store.Failure is { } failure ? new Failure(failure) : e, "run");
        }
        var ok = error is null;
        var output = request.Json
            ? JsonText(Json.Object(("ok", ok), ("runID", runID), ("automation", a.Id.Upper()), ("pr", item.Text), ("detail", detail),
                ("session", request.Handoff ? a.SessionID ?? "" : null)))
            : ok ? StartedText() : "";
        return new(output, ok ? "" : $"pullping: {error}", ok ? 0 : 1);

        string StartedText()
        {
            var session = Text.Prefix(a.SessionID ?? "", 8);
            if (request.Delivered) return $"Sent to {AgentWord(a)} {session}…, which is open, for {item.InWords}.";
            if (request.Handoff)
                return $"Resumed {AgentWord(a)} {session}… on {item.InWords} in {a.Launcher.Title} ({Tilde(cwd ?? a.WorkingDirectory, Paths.Home(Paths.Environment))}).";
            return $"Started {a.Name} on {item.InWords} in {a.Launcher.Title}.";
        }
    }
    /// <summary>Swift's `dryRun`.</summary>
    internal static string DryRunText(LaunchPlan plan, bool json, RunRequest? request = null)
    {
        var line = plan.Launcher == Launcher.Custom && plan.CustomLine.Count > 0 ? CommandLine.Join(plan.CustomLine) : plan.LaunchLine;
        if (json)
            return JsonText(Json.Object(("cwd", plan.Cwd), ("title", plan.Title), ("launchLine", line), ("prompt", plan.PromptText),
                ("focus", plan.Focus.Raw()), ("repo", plan.Repo?.RepoDir), ("repoSource", plan.Repo?.Source),
                ("scenario", request?.Scenario.Raw()), ("target", request?.Target?.Id)));
        List<string> rows = [$"cwd          {plan.Cwd}"];
        if (plan.Repo is { } repo) rows.Add($"repo         {repo.RepoDir} ({repo.Source})");
        if (request?.Target is { } target) rows.Add($"target       {target.Id} ({target.Name})");
        if (request is not null) rows.Add($"scenario     {request.Scenario.Raw()} ({request.Scenario.Label})");
        rows.AddRange([$"title        {plan.Title}", $"focus        {FocusWord(plan.Focus)}", $"launch line  {line}"]);
        if (plan.PromptPath.Length == 0) rows.Add("prompt       none (resume without prompt)");
        else rows.AddRange(["prompt:", .. PromptLines(plan.PromptText)]);
        return string.Join("\n", rows);
    }

    // runs / activity / analytics

    private static string Runs(IReadOnlyList<string> args, AutomationStore store, DateTimeOffset now, Func<TrackedState> state)
    {
        var (values, flags, positional) = Parse(args, CliWords("limit"), CliWords("all", "json", "waiting"));
        NoArguments(positional);
        var raw = values.GetValueOrDefault("limit");
        if (flags.Contains("waiting"))
        {
            if (raw is not null || flags.Contains("all")) throw new Usage("--waiting lists every waiting run: no --limit or --all");
            return WaitingRuns(store.Load(), state(), now, flags.Contains("json"));
        }
        if (raw is not null && flags.Contains("all")) throw new Usage("use --limit or --all, not both");
        var limit = ReadLimit(raw, 10);
        var all = store.Load().Runs;
        var runs = (flags.Contains("all") ? all.AsEnumerable() : all.TakeLast(limit)).Reverse().ToArray();
        if (flags.Contains("json")) return EncodeText(Json.Array(runs.Select(x => x.ToJson())));
        if (runs.Length == 0) return "No runs yet.";
        return string.Join("\n", runs.Select(x =>
            string.Join("  ", Stamp(x.At), x.Ok ? "OK  " : "FAIL", x.Label.Length == 0 ? x.AutomationID.Lower()[..8] : x.Label, x.Detail)));
    }

    private static string WaitingRuns(AutomationFile file, TrackedState state, DateTimeOffset now, bool json)
    {
        var runs = from q in file.QueuedRuns
                   let delay = q.Delay
                   let rule = file.Automations.FirstOrDefault(x => x.Id == q.AutomationID)
                   where delay is not null && rule is not null
                   let at = RuleDelay.StartsAt(q, rule, state.Prs.Find(q.Event.PrID))
                   orderby at
                   select (Run: q, Delay: delay, Rule: rule, At: at);

        string Why(QueuedRun q, Automation a) => !file.Enabled ? "Run Automations is off"
            : RuleDelay.Due(q, a, null) > now ? $"its rule waits {RuleDelay.Words(a.DelayMinutes)}"
            : state.Prs.Find(q.Event.PrID)?.SnoozedUntil > now ? "the pull request is snoozed"
            : q.Until > now ? "it ran on this pull request a few minutes ago" : "its wait is over";

        if (json)
            return JsonText(Json.Array(runs.Select(x => Json.Object(
                ("id", x.Delay.Id.Lower()), ("automation", x.Rule.Id.Lower()), ("rule", x.Rule.Name), ("repo", x.Delay.Item.Repo),
                ("number", x.Delay.Item.Number), ("discussion", x.Delay.Item.Discussion == true), ("event", x.Run.Event.Kind.Raw()),
                ("since", x.Delay.Since.Iso()), ("startsAt", x.At.Iso()), ("why", Why(x.Run, x.Rule))))));
        var rows = runs.Select(x => string.Join("  ", x.Delay.Id.Lower()[..8], x.Delay.Item.InWords, x.Rule.Name,
            RuleDelay.StartsWords(x.At, now), Why(x.Run, x.Rule))).ToArray();
        return rows.Length == 0 ? "No waiting runs." : string.Join("\n", rows);
    }

    private static string Activity(IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env, DateTimeOffset now)
    {
        var (values, flags, positional) = Parse(args, CliWords("limit", "since", "pr"), CliWords("json"));
        NoArguments(positional);
        var limit = ReadLimit(values.GetValueOrDefault("limit"), 20);
        var since = ReadSince(values.GetValueOrDefault("since"), now);
        var pr = Ref(values.GetValueOrDefault("pr"));
        var entries = ActivityLog.Read(ActivityLog.DefaultPath(env)).Reverse()
            .Where(e => e.Kind != ActivityEntry.Kinds.Action && (since is null || e.At >= since) && (pr is null || pr.Matches(e.Ref)))
            .Take(limit).ToArray();
        if (flags.Contains("json")) return EncodeText(Json.Array(entries.Select(x => x.ToJson())));
        if (entries.Length == 0) return "No activity.";
        return string.Join("\n", entries.Select(e => string.Join("  ", Stamp(e.At), e.PrID is null ? "-" : e.Ref.InWords, e.What, $"→ {e.Outcome}", e.Title)));
    }

    private static string Analytics(IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env, DateTimeOffset now)
    {
        var (values, flags, positional) = Parse(args, CliWords("since"), CliWords("json"));
        NoArguments(positional);
        var since = ReadSince(values.GetValueOrDefault("since"), now);
        var report = UsageReport.Make(ActivityLog.Read(ActivityLog.DefaultPath(env)), since);
        return flags.Contains("json") ? EncodeText(report.ToJson()) : report.Text;
    }

    private static long? Integer(ReadOnlySpan<char> raw) =>
        !raw.IsEmpty && raw[(raw[0] is '+' or '-' ? 1 : 0)..] is { IsEmpty: false } digits && !digits.ContainsAnyExceptInRange('0', '9')
        && long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static int ReadLimit(string? raw, int fallback) => raw is null ? fallback
        : Integer(raw) is >= 1 and var n ? (int)Math.Min(n, int.MaxValue) : throw new Usage("--limit must be a number from 1");

    private static DateTimeOffset? ReadSince(string? raw, DateTimeOffset now) => raw is null ? null
        : SinceDate(raw, now) ?? throw new Usage($"--since: expected an ISO date or a number with m, h or d (30m, 2d), got {raw}");

    internal static DateTimeOffset? SinceDate(string text, DateTimeOffset now)
    {
        if (text.Length == 0) return null;
        var seconds = text[^1] switch { 'm' => 60.0, 'h' => 3600, 'd' => 86_400, _ => 0 };
        if (seconds > 0 && Integer(text.AsSpan(0, text.Length - 1)) is >= 0 and var n) return now.Plus(-n * seconds);
        if (Dates.ParseIso(text) is { } iso) return iso;
        var parts = text.Split('-');
        if (parts.Length != 3 || Text.Int(Text.Trim(parts[0])) is not (>= 1 and <= 9999 and var year)
            || Text.Int(Text.Trim(parts[1])) is not (>= 1 and <= 12 and var month)
            || Text.Int(Text.Trim(parts[2])) is not (>= 1 and var date) || date > DateTime.DaysInMonth(year, month)) return null;
        var day = new DateTime(year, month, date);
        return new DateTimeOffset(day, TimeSpan.Zero).Plus(-TimeZoneInfo.Local.GetUtcOffset(day).TotalSeconds);
    }

    /// <summary>Local time, minutes: "2026-11-01 14:02".</summary>
    internal static string Stamp(DateTimeOffset date) => date.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static string Master(string command, IReadOnlyList<string> args, AutomationStore store, IReadOnlyDictionary<string, string> env)
    {
        if (command is "folders" or "fallback" or "repos") return Folders(command, args, store, env);
        var (_, flags, positional) = Parse(args, CliWords(), CliWords("json"));
        if (command == "focus")
        {
            if (positional.Count > 1) throw new Usage("focus takes show or keep");
            var focus = positional.Count == 0 ? null : FocusChoice(positional[0], allowDefault: false);
            var chosen = focus is { } set ? store.Mutate(file =>
            {
                file.AutoFocus = set;
                return set;
            }) : store.Load().AutoFocus;
            return flags.Contains("json") ? JsonText(Json.Object(("autoFocus", chosen.Raw()))) : $"Automatic runs: {FocusWord(chosen)}";
        }
        NoArguments(positional);
        var file = command switch
        {
            "status" => store.Load(),
            "on" or "off" => store.Mutate(f =>
            {
                f.Enabled = command == "on";
                return f;
            }),
            "--help" or "help" => throw new HelpRequested(),
            _ => throw new Usage($"unknown automations command {command}"),
        };
        var rules = file.Automations.Where(x => !x.IsHook).ToArray();
        var hooks = file.Automations.Count - rules.Length;
        if (flags.Contains("json"))
            return JsonText(Json.Object(("enabled", file.Enabled), ("rules", rules.Length), ("hooks", hooks), ("runs", file.Runs.Count),
                ("handler", file.Handler.Enabled), ("sessions", file.Sessions.Count), ("findSessions", file.FindSessions), ("autoFocus", file.AutoFocus.Raw())));
        static string Count(int n, string noun) => $"{n} {noun}{(n == 1 ? "" : "s")}";
        var automatic = rules.Count(x => x.Enabled && x.Mode == RunMode.Auto);
        return $"{(file.Enabled ? "on" : "off")} · {Count(rules.Length, "rule")}" + (automatic > 0 ? $" ({automatic} automatic)" : "")
            + $" · {Count(hooks, "hook")} · {Count(file.Runs.Count, "run")}"
            + (file.Runs.LastOrDefault() is { } last ? $", last {Stamp(last.At)} {(last.Ok ? "OK" : "FAIL")}" : "")
            + $" · handler {(file.Handler.Enabled ? "on" : "off")}" + (file.FindSessions ? " · find sessions on" : "")
            + (file.AutoFocus == OpenFocus.Show ? " · automatic runs show" : "");
    }

    private static string Folders(string command, IReadOnlyList<string> args, AutomationStore store, IReadOnlyDictionary<string, string> env)
    {
        var (_, flags, positional) = Parse(args, CliWords(), CliWords("json"));
        var json = flags.Contains("json");
        if (command == "repos") return Repos(positional, json, store, env);
        if (command == "fallback")
        {
            if (positional.Count > 1) throw new Usage("fallback takes one folder");
            if (positional.Count == 0) return store.Load().RepoFolders.Fallback;
            var dir = Folder(positional[0], env);
            store.Mutate(file => { file.RepoFolders = file.RepoFolders with { Fallback = dir }; });
            return $"Fallback folder: {dir}.";
        }
        bool Same(string a, string b) => Paths.Same(PathOf(a, env), PathOf(b, env));
        switch (positional.FirstOrDefault() ?? "--help", positional.Count)
        {
            case ("list", 1):
            {
                var folders = store.Load().RepoFolders;
                var clock = Stopwatch.StartNew();
                var index = RepoIndex.Scan(folders.Roots, Paths.Home(env), DateTimeOffset.UtcNow);
                if (json)
                    return JsonText(Json.Object(("folders", Json.Array(folders.Roots)), ("fallback", folders.Fallback), ("truncated", index.Truncated),
                        ("index", Json.Array(index.Entries.Select(x => new JsonObject
                        {
                            ["path"] = x.Path, ["main"] = x.Main, ["branch"] = x.Branch, ["keys"] = Json.Array(x.Keys),
                        })))));
                var scanned = $"repos scanned: {index.Entries.Count} ({clock.ElapsedMilliseconds} ms{(index.Truncated ? ", stopped at the limit" : "")})";
                return string.Join("\n", folders.Roots.Concat([$"fallback: {folders.Fallback}", scanned]));
            }
            case ("add", 2):
            {
                var dir = Folder(positional[1], env);
                var added = store.Mutate(file =>
                {
                    if (file.RepoFolders.Roots.Any(x => Same(x, dir))) return false;
                    file.RepoFolders = file.RepoFolders with { Roots = file.RepoFolders.Roots.Add(dir) };
                    return true;
                });
                return added ? $"Added {dir} to the repository folders." : $"{dir} is already a repository folder.";
            }
            case ("rm", 2):
            {
                var dir = positional[1];
                var removed = store.Mutate(file =>
                {
                    var roots = file.RepoFolders.Roots.RemoveAll(x => Same(x, dir));
                    if (roots.Count == file.RepoFolders.Roots.Count) return false;
                    file.RepoFolders = file.RepoFolders with { Roots = roots };
                    return true;
                });
                if (!removed) throw new Failure($"{dir} is not a repository folder");
                return $"Removed {dir} from the repository folders.";
            }
            case ("--help" or "help", _): throw new HelpRequested();
            default: throw new Usage("expected folders list, folders add <dir> or folders rm <dir>");
        }
    }

    private static string Folder(string raw, IReadOnlyDictionary<string, string> env) => raw.Contains('{')
        ? throw new Usage($"a folder can't hold placeholders: {raw}") : DirectoryFor(raw, hook: false, env);

    private static string Repos(IReadOnlyList<string> positional, bool json, AutomationStore store, IReadOnlyDictionary<string, string> env)
    {
        static string Key(string raw) => LaunchPlanner.IsValidRepo(raw) ? raw.ToLowerInvariant() : throw new Usage($"expected owner/repo, got {raw}");
        switch (positional.FirstOrDefault() ?? "--help", positional.Count)
        {
            case ("list", 1):
            {
                var overrides = store.Load().RepoFolders.Overrides;
                if (json) return JsonText(Json.Map(overrides, x => x));
                if (overrides.Count == 0) return "No repository overrides.";
                var home = Paths.Home(env);
                return string.Join("\n", overrides.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x =>
                    $"{x.Key}  {x.Value}" + (LaunchPlanner.FindDirectory(Paths.FromGitBash(x.Value), home) is null ? "  (missing)" : "")));
            }
            case ("set", 3):
            {
                var repo = Key(positional[1]);
                var dir = Folder(positional[2], env);
                store.Mutate(file => { file.RepoFolders = file.RepoFolders with { Overrides = file.RepoFolders.Overrides.SetItem(repo, dir) }; });
                return $"{repo} → {dir}.";
            }
            case ("rm", 2):
            {
                var repo = Key(positional[1]);
                var removed = store.Mutate(file =>
                {
                    if (!file.RepoFolders.Overrides.ContainsKey(repo)) return false;
                    file.RepoFolders = file.RepoFolders with { Overrides = file.RepoFolders.Overrides.Remove(repo) };
                    return true;
                });
                if (!removed) throw new Failure($"No override for {repo}");
                return $"Removed the override for {repo}.";
            }
            case ("--help" or "help", _): throw new HelpRequested();
            default: throw new Usage("expected repos list, repos set <owner/repo> <dir> or repos rm <owner/repo>");
        }
    }
}
