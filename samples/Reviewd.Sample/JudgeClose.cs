using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CodeReviewDaemon.Sample.Agents;
using CodeReviewDaemon.Sample.Agents.DeveloperLearnings;
using Microsoft.Data.Sqlite;

namespace Reviewd.Sample;

/// <summary>
///     <c>judge close</c>: files one finished judgment and merges every review round of its PR into the store's
///     remote <c>main</c> as one commit with parents [main, round 1 tip, …, round k tip]. The commit is built in a
///     temporary index from freshly fetched main (JudgeSandbox.py close-prepare / close-commit, run by a local python3
///     on the host), so the store's HEAD, index, local main and working tree never move. The host's git credential
///     helper does the push, which is never forced: a moved main is fetched and composed again, up to 3 tries, then
///     exit 6. Idempotence lives on main: its CLOSING.md marker plus every round merged. Once main holds the rounds,
///     close deletes their review branches on the remote (close-prune); exit 7 when one is left. A round whose branch
///     the remote lacks (never pushed) is read from the store: its files go on main, checked and redacted like the
///     rest, but it is no parent, so its raw commits never leave the store.
/// </summary>
internal static class JudgeClose
{
    private const int Tries = 3;

    /// <summary>Main moved on every try: nothing was pushed; a later run starts over.</summary>
    internal const int MainKeptMovingExitCode = 6;

    /// <summary>
    ///     Closed, but a review branch is left (its delete failed, it moved, or main does not hold it): a later run
    ///     (already closed) tries again.
    /// </summary>
    internal const int BranchesLeftExitCode = 7;

    /// <summary>A Ctrl+C that also stopped the commit's python: its push is unknown. Program prints it.</summary>
    private const string CancelledDuringTheCommit =
        "Cancelled. If the push had started it may have landed; run close again (it says already closed or finishes the close).";

    private static readonly Regex Slug = new("^[a-z0-9][a-z0-9-]*$");
    private static readonly Regex Tag = new("^[A-Za-z0-9][A-Za-z0-9._-]*$");
    private static readonly Regex QuotedNumbers = new(
        @"^sourcePrs: \[""\d+""(?:, ""\d+"")*\]$",
        RegexOptions.Multiline
    );

    private static readonly string[] BadBodyText = ["<!-- judge-lesson", "<!-- reviewd-close", "<!-- judge-habit"];

    // The PR author's habits the judge records (Prompts/merged-judge.md, developerBehaviors), as section titles.
    private static readonly Dictionary<string, string> HabitTitles = new(StringComparer.Ordinal)
    {
        ["closed-without-reply"] = "Closed a review comment with no reply or fix",
        ["question-unanswered"] = "Left a review question unanswered",
        ["merged-before-confirmed"] = "Merged before the review confirmed the fixes",
    };

    /// <summary>
    ///     The files one close writes (one entry per path, full new content) and what it did not file. Added holds
    ///     one line per filed item; Ledger marks a ledger line (CLOSING.md links it to the judgment).
    /// </summary>
    internal sealed record Plan(
        SortedDictionary<string, string> Writes,
        List<(string Text, bool Ledger)> Added,
        List<string> NotFiled,
        List<string> FirstLines
    );

    /// <summary>Runs one close phase: (phase, args) → its JSON result.</summary>
    internal delegate Task<JsonObject> Phase(string name, JsonObject args, CancellationToken ct);

    public static Task<int> RunAsync(CliOptions options, CancellationToken ct) => RunAsync(options, ct, null);

    /// <summary>The CLI entry; <paramref name="phase" /> null runs the phases as a local python3 in --store.</summary>
    internal static async Task<int> RunAsync(CliOptions options, CancellationToken ct, Phase? phase)
    {
        var repo = PrCommands.ParseRepo(options.Required("repo"));
        try
        {
            var store = Path.GetFullPath(options.Required("store"));
            return await CloseAsync(options, store, phase ?? Local(store), ct);
        }
        // Program prints a cancelled close's message and exits 130. Only a commit the Ctrl+C also stopped throws
        // CancelledDuringTheCommit; every other cancel comes before the commit starts.
        catch (OperationCanceledException cancelled)
            when (ct.IsCancellationRequested && cancelled.Message != CancelledDuringTheCommit)
        {
            throw new OperationCanceledException(
                "Cancelled before the commit; nothing was committed or pushed.",
                cancelled,
                ct
            );
        }
        catch (Exception failure) when (!(failure is OperationCanceledException && ct.IsCancellationRequested))
        {
            Console.Error.WriteLine($"{repo.DisplayName} !{options.Required("pr")}: {failure.Message}");
            return 1;
        }
    }

    /// <summary>Runs a phase as a local python3 process in <paramref name="store" />.</summary>
    internal static Phase Local(string store) =>
        async (name, args, ct) =>
        {
            // The script goes in on stdin ("-"), not as a -c argument: it is past Windows' 32,767-character
            // command line, so -c could not start there. UTF-8 without a BOM, because the script is not all ASCII
            // and a Windows pipe defaults to the console code page.
            var start = new ProcessStartInfo("python3")
            {
                WorkingDirectory = store,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
            };
            foreach (var arg in new[] { "-B", "-", name, args.ToJsonString() })
                start.ArgumentList.Add(arg);
            var script = await JudgeRunner.ReadResourceAsync(JudgeRunner.ScriptResource, ct);
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var error = process.StandardError.ReadToEndAsync(ct);
            try
            {
                await process.StandardInput.WriteAsync(script.AsMemory(), ct);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // python3 exited before it read the script (a Store stub, say): its exit code and stderr below say why.
            }
            await process.WaitForExitAsync(ct);
            var (stdout, stderr) = (await output, await error);
            if (process.ExitCode != 0)
            {
                // A push git accepted but close could not read back has landed, so its line does not say "failed".
                // It still exits 1: the operator runs close again.
                var failure = StepError(name, stderr);
                throw new InvalidOperationException(
                    Regex.IsMatch(failure, "^the push of [0-9a-f]+ was accepted but not confirmed: ")
                        ? $"close: push accepted but not confirmed (exit {process.ExitCode}): {failure}"
                        : $"close step {name} failed (exit {process.ExitCode}): {failure}"
                );
            }
            return JsonNode.Parse(stdout)?.AsObject()
                ?? throw new InvalidOperationException($"close step {name} printed no result.");
        };

    /// <summary>
    ///     The script's first error (after "judge &lt;phase&gt;: ERROR: "; a cleanup error after it is not the cause),
    ///     else stderr's last line, on one line.
    /// </summary>
    private static string StepError(string name, string error)
    {
        var marker = $"judge {name}: ERROR: ";
        var at = error.IndexOf(marker, StringComparison.Ordinal);
        var text =
            at >= 0
                ? error[(at + marker.Length)..].Split(marker)[0]
                : error.Split('\n').LastOrDefault(line => line.Trim().Length > 0) ?? "no error output";
        text = Regex.Replace(text, @"\s+", " ").Trim();
        return text.Length <= 400 ? text : text[..399] + "…";
    }

    private static async Task<int> CloseAsync(CliOptions options, string store, Phase phase, CancellationToken ct)
    {
        var repo = PrCommands.ParseRepo(options.Required("repo"));
        var pr = options.Required("pr");
        var execute = options.Has("execute");
        var db = options.Required("db");
        if (!File.Exists(db))
            return Fail($"there is no database at {db}.");
        var prefix = $"reviewd/judge-run/{repo.NormalizedKey}/{pr}/";
        SortedDictionary<int, JsonObject> judgments;
        using (var connection = new SqliteConnection($"Data Source={db};Mode=ReadOnly"))
        {
            await connection.OpenAsync(ct);
            judgments = JudgeBatch.Judgments(await JudgeBatch.RowsAsync(connection, prefix, ct), prefix);
        }
        if (judgments.Count == 0)
            return Refuse($"no judgment exists for {repo.RepoName} !{pr} in this database.");

        // ---- gate: one completed final judgment whose files still match its receipt. The default is the only
        // completed final one: with two, a test judgment could be filed, and a closed PR cannot be closed again.
        int n;
        if (options.GetCount("judgment") is { } chosen)
            n = chosen;
        else if (
            judgments.FirstOrDefault(j => JudgeRunner.ResumableStages.Contains(Text(j.Value, "stage"))) is
            { Value: not null } running
        )
            return Refuse($"judgment {running.Key} is still running; close after it ends or pass --judgment.");
        else
        {
            var finals = judgments.Where(j => IsFinal(j.Value)).Select(j => j.Key).ToList();
            if (finals.Count > 1)
                return Refuse(
                    $"judgments {string.Join(", ", finals)} are completed final judgments; pass --judgment <n> to pick one."
                );
            n = finals.FirstOrDefault();
        }
        if (!judgments.TryGetValue(n, out var receipt) || !IsFinal(receipt))
            return Refuse(
                n == 0 ? "no completed final judgment to close." : $"judgment {n} is not a completed final judgment."
            );
        // A shadow review is an experiment arm: its judgment is a score, and the KnowledgeBase never learns from it.
        if (receipt["shadow"]?.GetValue<bool>() == true)
        {
            return Refuse($"judgment {n} judged a shadow review; a shadow judgment is never closed into the store.");
        }
        var dir = Text(receipt, "judgmentDir");
        if (!Regex.IsMatch(dir, @"^PRs/[A-Za-z0-9][A-Za-z0-9._-]*/judgment-\d+$"))
            return Refuse($"judgment {n} has no valid judgmentDir.");
        foreach (var output in Outputs(receipt))
        {
            var path = Path.Combine(store, dir, Text(output, "path"));
            // A link (to a credential, say) would file its target's bytes into the review store.
            if (
                new FileInfo(path) is { Exists: true } file
                && (file.LinkTarget is not null || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            )
                return Refuse($"{dir}/{Text(output, "path")} is a link, not a regular file.");
            if (
                !File.Exists(path)
                || Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(path, ct)))
                    != Text(output, "sha256")
            )
                return Refuse($"{dir}/{Text(output, "path")} is missing or differs from the judge receipt.");
        }
        var judgment = JsonNode
            .Parse(await File.ReadAllTextAsync(Path.Combine(store, dir, "judgment.json"), ct))!
            .AsObject();
        // The packet is not a receipt output; its sha in judgment.json says it is the one the judge read. The judge
        // can write both files, so the receipt's sha (recorded by judge-inputs) and the packet's own claims are
        // checked too.
        var packetBytes = await File.ReadAllBytesAsync(Path.Combine(store, dir, "inputs", "packet.json"), ct);
        var packetSha = Convert.ToHexStringLower(SHA256.HashData(packetBytes));
        if (packetSha != Text(judgment["inputs"], "packetSha256"))
            return Refuse(
                $"{dir}/inputs/packet.json is not the packet the judge read (judgment.json inputs.packetSha256)."
            );
        if (Text(receipt["inputs"], "packetSha256") is { Length: > 0 } written && written != packetSha)
            return Refuse(
                $"{dir}/inputs/packet.json is not the packet judge-inputs wrote (the receipt's inputs.packetSha256)."
            );
        var packet = JsonNode.Parse(packetBytes)!.AsObject();
        if (Text(packet["identity"]!, "status") != "completed")
            return Refuse("the packet says the PR is not completed.");
        var reviewDir = Text(packet["identity"]!, "reviewDirectory");
        var rounds = packet["review"]!["rounds"]!
            .AsArray()
            .Select(r => (Branch: RoundBranch(r!), Tip: Text(r!, "tip")))
            .ToList();
        if (Text(packet["identity"]!, "prId") != pr)
            return Refuse($"the packet is for PR {Text(packet["identity"]!, "prId")}, not {pr}.");
        if (dir != $"{reviewDir}/judgment-{n}")
            return Refuse($"the packet's review dir {reviewDir} does not hold judgment {n} ({dir}).");
        var leaf = Regex.Escape(reviewDir[(reviewDir.LastIndexOf('/') + 1)..]);
        if (
            rounds.FirstOrDefault(r => !Regex.IsMatch(r.Branch, $"^review/{leaf}(-[A-Za-z0-9._-]+)?$")).Branch is
            { } stray
        )
            return Refuse($"round branch {stray} is not a review branch of {reviewDir}.");
        var cost = packet["cost"]!;
        var judgeUsage = receipt["judgeUsage"];
        Console.WriteLine(
            $"judgment {n} (finished {Text(receipt, "finishedAt").Split('T')[0]}; judge {Usd(judgeUsage?["usd"])}, review {Usd(cost["totalUsd"])}"
                + $"{(cost["lowerBound"]?.GetValue<bool>() == true ? " lower bound" : "")}): {judgment["knowledge"]?.AsArray().Count ?? 0} knowledge, "
                + $"{Plural(judgment["improvements"]?.AsArray().Count ?? 0, "improvement")}; {Plural(rounds.Count, "round")} of {reviewDir}"
        );

        // ---- sweep: an interrupted close (killed, power loss) leaves its private refs and scratch behind
        var swept = await phase("close-sweep", [], ct);
        if (Text(swept, "status") != "swept")
            throw new InvalidOperationException($"close-sweep returned {swept["status"]}.");
        foreach (var removed in (swept["removed"]?.AsArray() ?? []).OfType<JsonObject>())
        {
            var nonce = Text(removed, "nonce");
            var refs = removed["refs"]?.GetValue<int>() ?? 0;
            var what = new List<string>();
            if (refs > 0)
                what.Add(Plural(refs, "private ref"));
            if (removed["scratch"]?.GetValue<bool>() == true)
                what.Add("its scratch directory");
            Console.Error.WriteLine(
                $"removed a leftover close ({nonce[..Math.Min(8, nonce.Length)]}…, {(removed["ageMinutes"] is null ? "age unknown" : $"{Text(removed, "ageMinutes")} min old")}): {string.Join(" and ", what)}"
            );
        }

        var roundsJson = new JsonArray([
            .. rounds.Select(r => (JsonNode)new JsonObject { ["branch"] = r.Branch, ["tip"] = r.Tip }),
        ]);
        var branches = new JsonArray();
        var (lastMain, detail) = ("", "");
        for (var attempt = 1; attempt <= Tries; attempt++)
        {
            var once = await OnceAsync();
            if (once.Exit is { } exit)
                return exit;
            (lastMain, detail) = (once.Main, once.Detail);
            if (attempt < Tries)
                Console.Error.WriteLine(
                    $"main moved since the fetch (try {attempt} of {Tries}); fetching the new main and composing again."
                );
        }
        Console.WriteLine(
            new JsonObject
            {
                ["judgment"] = n,
                ["status"] = "main-kept-moving",
                ["tries"] = Tries,
                ["main"] = lastMain,
                ["detail"] = detail,
            }.ToJsonString()
        );
        Console.Error.WriteLine("main kept moving; nothing was pushed. Run close again.");
        return MainKeptMovingExitCode;

        // One try: fetch main and the rounds, compose against that main, commit (and push). Exit null: main moved.
        async Task<(int? Exit, string Main, string Detail)> OnceAsync()
        {
            // ---- prepare: fetch main and every round into private refs; hand over main's KnowledgeBase/, Improvements/ and DeveloperLearnings/ files
            var common = new JsonObject
            {
                ["nonce"] = Guid.NewGuid().ToString("N"),
                ["remote"] = options.Get("remote") ?? "origin",
            };
            try
            {
                var prepared = await phase(
                    "close-prepare",
                    Merge(
                        common,
                        new JsonObject
                        {
                            ["reviewDir"] = reviewDir,
                            ["rounds"] = roundsJson.DeepClone(),
                            ["judgment"] = n,
                        }
                    ),
                    ct
                );
                if (Text(prepared, "status") == "refused")
                    return (Refuse(Text(prepared, "reason")), "", "");
                if (Text(prepared, "status") == "already-closed")
                {
                    Console.WriteLine(
                        $"already closed: main {Text(prepared, "main")[..9]} has judgment {n}'s CLOSING.md and every round."
                    );
                    return (PrunedExit(await PruneAsync(Text(prepared, "main"))), "", "");
                }
                if (Text(prepared, "status") != "ready")
                    throw new InvalidOperationException($"close-prepare returned {prepared["status"]}.");
                var main = Text(prepared, "main");
                var scratch = Text(prepared, "scratch");
                var fromStore = prepared["fromStore"]!.AsArray().Select(b => b!.GetValue<string>()).ToList();
                // ---- compose against main's files, in this try's private scratch. Compose is not cancelled part way:
                // one check, right before the commit, decides whether a Ctrl+C stops this close.
                var (onMain, knowledgeScopes) = OnMain(store, prepared);
                var plan = Compose(
                    judgment,
                    repo.RepoName,
                    pr,
                    DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    onMain,
                    Text(packet["identity"]!, "authorUniqueName"),
                    knowledgeScopes
                );
                // One file per write, by number: paths that differ only in case would share a file on this disk.
                var sources = plan.Writes.Keys.Select((path, i) => (path, Source: $"{scratch}/out/{i}")).ToList();
                Directory.CreateDirectory(Path.Combine(store, scratch, "out"));
                foreach (var (path, source) in sources)
                    await File.WriteAllTextAsync(
                        Path.Combine(store, source),
                        plan.Writes[path],
                        CancellationToken.None
                    );
                // close-commit refuses to write a file main does not keep: a judge output over 1 MiB (vgagent !5949945's
                // judgment.json, 262 issues) or binary stays in the store's judgment folder, and CLOSING.md says so.
                var outputs = Outputs(receipt).Select(o => Text(o, "path")).ToList();
                var inStore = outputs.Where(p => !MainKeeps(Path.Combine(store, dir, p))).ToList();
                var closing = Closing(
                    n,
                    judgments,
                    judgment,
                    packet,
                    plan,
                    [.. prepared["overridden"]!.AsArray().Select(p => p!.GetValue<string>())],
                    [.. prepared["keptOnBranch"]!.AsArray().OfType<JsonObject>()],
                    fromStore,
                    inStore
                );
                await File.WriteAllTextAsync(
                    Path.Combine(store, scratch, "CLOSING.md"),
                    closing,
                    CancellationToken.None
                );
                var files = new JsonArray([
                    .. sources.Select(s => (JsonNode)new JsonObject { ["path"] = s.path, ["source"] = s.Source }),
                    new JsonObject { ["path"] = $"{reviewDir}/CLOSING.md", ["source"] = $"{scratch}/CLOSING.md" },
                    .. outputs
                        .Except(inStore)
                        .Select(p => (JsonNode)new JsonObject { ["path"] = $"{dir}/{p}", ["source"] = $"{dir}/{p}" }),
                ]);

                // ---- commit (and with --execute, push); close-commit always removes the private refs and scratch
                // A Ctrl+C before this point cancels: nothing irreversible has begun. Once the commit has started, a
                // cancel never stops the wait on it, because its push may land anyway; close reports what it did.
                // A commit the cancel stopped too (a terminal's Ctrl+C reaches python) ends cancelled: its push is
                // unknown.
                ct.ThrowIfCancellationRequested();
                JsonObject result;
                try
                {
                    result = await phase(
                        "close-commit",
                        Merge(
                            common,
                            new JsonObject
                            {
                                ["main"] = main,
                                ["rounds"] = roundsJson.DeepClone(),
                                ["fromStore"] = prepared["fromStore"]!.DeepClone(),
                                ["files"] = files,
                                ["message"] = $"close: {repo.RepoName} !{pr} (judgment {n})",
                                ["push"] = execute,
                                ["reviewDir"] = reviewDir,
                            }
                        ),
                        CancellationToken.None
                    );
                }
                catch (Exception failure) when (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(CancelledDuringTheCommit, failure, ct);
                }
                if (ct.IsCancellationRequested)
                    Console.Error.WriteLine(
                        "Ctrl+C came during the commit; close waited for it to finish. What it did is below."
                    );
                // A refused commit prints nothing it composed: a refused file may hold a secret.
                if (Text(result, "status") == "refused")
                    return (Refuse(Text(result, "reason")), main, "");
                if (Text(result, "status") == "main-moved")
                    return (null, main, Text(result, "detail"));
                if (Text(result, "status") is not ("planned" or "closed"))
                    return (Fail($"close-commit returned {result["status"]}."), main, "");
                // A close that filed a credential as REDACTED prints none of the text it composed: that text holds it.
                var redacted = result["redacted"]?.AsArray().OfType<JsonObject>().ToList() ?? [];
                foreach (var file in redacted)
                    Console.WriteLine(
                        $"redacted {Text(file, "count")} credential-like value(s) in {Text(file, "path")}"
                    );
                if (redacted.Count == 0)
                    foreach (var line in plan.FirstLines)
                        Console.WriteLine($"body: {line}");
                foreach (var file in result["files"]?.AsArray() ?? [])
                    Console.WriteLine($"  +{Text(file!, "added")} -{Text(file!, "removed")}  {Text(file!, "path")}");
                if (redacted.Count == 0)
                    Console.WriteLine(closing);
                var pruned = await PruneAsync(Text(result, "commit"));
                Console.WriteLine(
                    Merge(
                            new JsonObject
                            {
                                ["judgment"] = n,
                                ["main"] = main,
                                ["notFiled"] =
                                    redacted.Count == 0
                                        ? new JsonArray([.. plan.NotFiled.Select(s => (JsonNode)s)])
                                        : plan.NotFiled.Count,
                                ["branches"] = branches.DeepClone(),
                            },
                            result
                        )
                        .ToJsonString()
                );
                return (PrunedExit(pruned), main, "");
            }
            finally
            {
                // After every try, whatever it did: a Ctrl+C can kill prepare's or commit's python before its own
                // cleanup runs. The abandon removes only this try's private refs and scratch, so a second run is
                // harmless.
                await phase(
                    "close-commit",
                    Merge(common, new JsonObject { ["abandon"] = true }),
                    CancellationToken.None
                );
            }
        }

        // Exit 7: the close landed (or had landed) with a review branch left. A preview deletes nothing, so it exits 1
        // only when it could not check the branches, already closed or not.
        int PrunedExit(bool? pruned) =>
            pruned switch
            {
                true => 0,
                _ when execute => BranchesLeftExitCode,
                null => 1,
                false => 0,
            };

        // Deletes the rounds' review branches once main (here: the close commit, or main when already closed) holds
        // them; a preview only says what it would delete. The close has landed by then, so a branch left (its delete
        // failed, it moved, or main does not hold it) is a warning and exit 7, and a later run (already closed) tries
        // again. True: none is left; false: a branch is left; null: the branches could not be checked.
        async Task<bool?> PruneAsync(string holder)
        {
            JsonObject result;
            try
            {
                result = await phase(
                    "close-prune",
                    new JsonObject
                    {
                        ["remote"] = options.Get("remote") ?? "origin",
                        ["rounds"] = roundsJson.DeepClone(),
                        ["main"] = holder,
                        ["push"] = execute,
                    },
                    CancellationToken.None
                );
            }
            catch (InvalidOperationException failure)
            {
                Console.Error.WriteLine(
                    execute
                        ? $"the review branches were not deleted: {failure.Message} Run close again."
                        : $"could not check the review branches: {failure.Message}"
                );
                return null;
            }
            branches = result["branches"]?.AsArray() ?? [];
            var left = false;
            foreach (var branch in branches.OfType<JsonObject>())
            {
                var (name, status) = (Text(branch, "branch"), Text(branch, "status"));
                if (status is "deleted" or "would-delete")
                    Console.WriteLine($"{(status == "deleted" ? "deleted" : "would delete")} {name}");
                else if (status != "gone")
                {
                    left = true;
                    Console.Error.WriteLine($"{name} {status}: {Text(branch, "reason")}");
                }
            }
            if (left)
                Console.Error.WriteLine(
                    execute
                        ? "The close landed, but a review branch is left (above). Run close again to retry the delete."
                        : "The close would leave a review branch (above)."
                );
            return !left;
        }
    }

    /// <summary>
    ///     Main's files as close-prepare handed them over: path → content, or null when main has no regular file at
    ///     exactly that path (case counts), and main's KnowledgeBase/ folders in their exact case. Prepare writes each
    ///     blob once, under its id: a case-insensitive disk would hold one file for KnowledgeBase/MCQdbDEV/x.md and
    ///     KnowledgeBase/mcqdbdev/x.md.
    /// </summary>
    internal static (Func<string, string?> Read, IReadOnlyCollection<string> KnowledgeScopes) OnMain(
        string store,
        JsonObject prepared
    )
    {
        var blobs = (
            prepared["onMain"] as JsonObject
            ?? throw new InvalidOperationException("close-prepare did not list main's files.")
        ).ToDictionary(f => f.Key, f => f.Value!.GetValue<string>(), StringComparer.Ordinal);
        var dir = Path.Combine(store, Text(prepared, "scratch"), "main");
        List<string> scopes =
        [
            .. blobs
                .Keys.Select(p => p.Split('/'))
                .Where(p => p is ["KnowledgeBase", _, _, ..])
                .Select(p => p[1])
                .Distinct(StringComparer.Ordinal),
        ];
        return (
            path => blobs.TryGetValue(path, out var blob) ? File.ReadAllText(Path.Combine(dir, blob)) : null,
            scopes
        );
    }

    /// <summary>
    ///     The KnowledgeBase/ folder a lesson's <paramref name="scope" /> files into, or null when it may not: main's
    ///     folder of exactly that name; else main's one folder of that name in another case; else, of several, the
    ///     lowercase slug one (folders that differ only in case collide in a Windows checkout); else, when main has
    ///     none, the lowercased scope, which must be a slug. developers/ is never a lesson's folder.
    /// </summary>
    private static string? KnowledgeScope(string scope, IReadOnlyCollection<string> onMain)
    {
        if (!Tag.IsMatch(scope) || scope.Equals("developers", StringComparison.OrdinalIgnoreCase))
            return null;
        if (onMain.Contains(scope, StringComparer.Ordinal))
            return scope;
        var same = onMain.Where(f => f.Equals(scope, StringComparison.OrdinalIgnoreCase)).ToList();
        return same.Count switch
        {
            0 => Slug.IsMatch(scope.ToLowerInvariant()) ? scope.ToLowerInvariant() : null,
            1 => same[0],
            _ => same.FirstOrDefault(Slug.IsMatch),
        };
    }

    /// <summary>
    ///     The KB entries, ledger lines and developer habits for one judgment, composed against main's current files
    ///     (<paramref name="onMain" />: path → content, or null when absent). Every write to one path is folded into
    ///     one result, in judgment order. <paramref name="developer" /> is the PR author's provider-reported unique
    ///     name (the packet's, never the judge's): it names the author's DeveloperLearnings folder.
    ///     <paramref name="knowledgeScopes" /> are main's KnowledgeBase/ folders in their exact case (close-prepare
    ///     reads them from git): a lesson's scope files into the one its name matches, whatever the case.
    /// </summary>
    internal static Plan Compose(
        JsonObject judgment,
        string repo,
        string pr,
        string date,
        Func<string, string?> onMain,
        string? developer = null,
        IReadOnlyCollection<string>? knowledgeScopes = null
    )
    {
        var plan = new Plan(new SortedDictionary<string, string>(StringComparer.Ordinal), [], [], []);
        var current = new Dictionary<string, string?>(StringComparer.Ordinal);
        string? Read(string path) => current.TryGetValue(path, out var text) ? text : current[path] = onMain(path);
        void Write(string path, string text) => plan.Writes[path] = current[path] = text;
        var repoLedger = $"Improvements/{repo.ToLowerInvariant()}/process.md";

        foreach (var item in (judgment["knowledge"]?.AsArray() ?? []).OfType<JsonObject>())
        {
            var (id, policy, target, title, body) = (
                Text(item, "lessonId"),
                Text(item, "writePolicy"),
                Text(item, "target"),
                Text(item, "title"),
                Text(item, "body")
            );
            var sourcePr = Text(item, "sourcePr");
            var tags = (item["tags"]?.AsArray() ?? []).Select(t => t?.ToString() ?? "").ToList();
            var parts = target.Split('/');
            // The judge names a scope in its repo's own case (AgentWorkBench); main's folder may differ in case only.
            var scope = parts is ["KnowledgeBase", var named, _] ? KnowledgeScope(named, knowledgeScopes ?? []) : null;
            if (scope is not null)
                (parts[1], target) = (scope, $"KnowledgeBase/{scope}/{parts[2]}");
            var reason =
                policy.Length == 0 ? "no writePolicy"
                : policy is not ("write-now" or "count-only") ? $"unknown writePolicy {policy}"
                : !Slug.IsMatch(id) ? "no valid lessonId"
                : null;
            if (reason is null && policy == "count-only")
            {
                Ledger(repoLedger, "knowledge", title, item["evidence"], id, policy);
                continue;
            }
            reason ??=
                scope is null || !parts[2].EndsWith(".md", StringComparison.Ordinal) || !Slug.IsMatch(parts[2][..^3])
                    ? $"bad target {Text(item, "target")}"
                : title.Trim().Length == 0 || body.Trim().Length == 0 ? "no title or body"
                : title.TrimStart().StartsWith("---", StringComparison.Ordinal) ? "title starts with front matter"
                : BadBodyText.Any(m => title.Contains(m, StringComparison.Ordinal))
                    ? "title carries a lesson or close marker"
                : body.TrimStart().StartsWith("---", StringComparison.Ordinal) ? "body starts with front matter"
                : BadBodyText.Any(m => body.Contains(m, StringComparison.Ordinal))
                    ? "body carries a lesson or close marker"
                : !Regex.IsMatch(sourcePr, @"^[a-z0-9][^"",\[\]\r\n]*$") ? "no valid sourcePr"
                : !tags.All(Tag.IsMatch) ? "bad tags"
                : null;
            if (reason is not null)
            {
                plan.NotFiled.Add($"{(id.Length > 0 ? id : OneLine(title, 80))}: {reason}");
                continue;
            }
            var marker = $"<!-- judge-lesson {id} -->";
            var existing = Read(target);
            if (existing?.Contains(marker, StringComparison.Ordinal) == true)
            {
                plan.NotFiled.Add($"{id}: already in {target}");
                continue;
            }
            // The judge's op is a hint: it read this host's local KB, which can lag main.
            var section =
                $"{marker}\n### {OneLine(title, 200)}\n\n{DemoteHeadings(body.Trim())}\n\nSeen in: {repo} !{pr}";
            var meta = existing is null
                ? null
                : KnowledgeIndex.ParseFrontmatter(target["KnowledgeBase/".Length..], existing);
            // The curated stores scope an entry to its repo and list plain PR numbers; Nova, the one store with an
            // index, scopes by directory and lists provider refs. An entry keeps its own style, and a new entry takes
            // its store's.
            var curated = Read("KnowledgeBase/_index.jsonl") is null;
            var plain = meta is not { SourcePrs.Count: > 0 }
                ? curated
                : meta.SourcePrs.All(p => p.All(char.IsAsciiDigit));
            var source = plain ? pr : sourcePr;
            // BuildEntry quotes every source PR. Its front matter comes first, so the first quoted list of numbers in a
            // plain entry is its own sourcePrs line; a body example after it keeps its quotes.
            string Styled(string entry) =>
                plain
                    ? QuotedNumbers.Replace(entry, m => m.Value.Replace("\"", "", StringComparison.Ordinal), 1)
                    : entry;
            if (existing is null)
                Write(
                    target,
                    Styled(
                        KnowledgeAgent.BuildEntry(
                            OneLine(title, 200),
                            tags,
                            curated ? repo : parts[1],
                            [source],
                            date,
                            section
                        )
                    )
                );
            else if (meta is not null)
                Write(
                    target,
                    Styled(
                        KnowledgeAgent.BuildEntry(
                            meta.Title,
                            meta.Tags,
                            meta.Scope,
                            KnowledgeAgent.MergeSourcePrs(meta.SourcePrs, source),
                            date,
                            ReviewFeedbackAgent.StripFrontmatter(existing) + "\n\n" + section
                        )
                    )
                );
            else
            {
                plan.NotFiled.Add($"{id}: {target} on main has no front matter");
                continue;
            }
            plan.Added.Add(($"{OneLine(title, 200)} · {(existing is null ? "created" : "appended")} {target}", false));
            Listings(target, plan.Writes[target], created: existing is null);
            plan.FirstLines.Add($"{id}: {body.Trim().Split('\n')[0]}");
        }
        foreach (var item in (judgment["improvements"]?.AsArray() ?? []).OfType<JsonObject>())
        {
            var (key, policy, category) = (Text(item, "key"), Text(item, "writePolicy"), Text(item, "category"));
            if (key.Length == 0 || policy.Length == 0)
                plan.NotFiled.Add(
                    key.Length == 0 ? $"improvement ({OneLine(category, 40)}): no key" : $"{key}: no writePolicy"
                );
            else
                Ledger(
                    category == "process-generic" ? "Improvements/process-generic.md" : repoLedger,
                    category,
                    Text(item, "change"),
                    item["evidence"],
                    key,
                    policy
                );
        }
        // The PR author's habits are feedback for the developer, never a grade: one marked section per PR and habit in
        // the author's DeveloperLearnings file, which a rerun never repeats.
        var habits = DeveloperIdentity.SlugifyAuthor(developer) is { } slug
            ? $"DeveloperLearnings/{slug}/review-behaviors.md"
            : null;
        foreach (var item in (judgment["developerBehaviors"]?.AsArray() ?? []).OfType<JsonObject>())
        {
            var (kind, plain, avoid) = (Text(item, "kind"), Text(item, "plain"), Text(item, "howToAvoid"));
            var threads = string.Join(", ", (item["threadIds"]?.AsArray() ?? []).Select(t => t?.ToString()));
            var evidence = Text(item, "evidence") + (threads.Length > 0 ? $" (threads {threads})" : "");
            var reason =
                habits is null ? "no developer identity (a bot or a missing author)"
                : !HabitTitles.ContainsKey(kind) ? $"unknown kind {OneLine(kind, 40)}"
                : plain.Trim().Length == 0 ? "no plain sentence"
                : BadBodyText.Any(m => (plain + avoid + evidence).Contains(m, StringComparison.Ordinal))
                    ? "carries a lesson or close marker"
                : null;
            if (reason is not null)
            {
                plan.NotFiled.Add($"developer habit {OneLine(kind, 40)}: {reason}");
                continue;
            }
            var marker = $"<!-- judge-habit {repo.ToLowerInvariant()}-{pr}-{kind} -->";
            var text = Read(habits!);
            if (text?.Contains(marker, StringComparison.Ordinal) == true)
            {
                plan.NotFiled.Add($"developer habit {kind}: already in {habits}");
                continue;
            }
            text ??=
                $"# Review habits: {OneLine(developer!, 120)}\n\n"
                + "One section per habit seen in a merged PR, from its review judgment (judge close). Feedback for the "
                + "developer, never a grade.\n";
            Write(
                habits!,
                text.TrimEnd('\n')
                    + $"\n\n{marker}\n### {HabitTitles[kind]} ({repo} !{pr}, {date})\n\n{OneLine(plain, 300)}\n\n"
                    + $"- Evidence: {OneLine(evidence.Trim().Length > 0 ? evidence : "none given", 400)}\n"
                    + $"- Avoid it: {OneLine(avoid.Trim().Length > 0 ? avoid : "none given", 200)}\n"
            );
            plan.Added.Add(($"Developer habit: {HabitTitles[kind]} · {habits}", false));
        }
        return plan;

        // Main's listings are curated, not regenerator output (2fd62b92e and 436d0b702 both drift), so close changes
        // only the lines of entries it wrote: the entry's index line in place (or appended), a toc link for a new one.
        void Listings(string target, string content, bool created)
        {
            const string IndexPath = "KnowledgeBase/_index.jsonl",
                TocPath = "KnowledgeBase/_toc.md";
            var meta = KnowledgeIndex.ParseFrontmatter(target["KnowledgeBase/".Length..], content)!;
            // A KnowledgeBase with no index lists its entries in _toc.md alone. Close never starts an index: one that
            // lists only close's entries would hide the rest from a reader that prefers the index.
            if (Read(IndexPath) is { } onMainIndex)
            {
                var line = KnowledgeIndex.RenderIndex([meta]).TrimEnd('\n');
                List<string> index = [.. onMainIndex.Split('\n').Where(l => l.Length > 0)];
                var at = index.FindIndex(l => KnowledgeIndex.ParseIndex(l).FirstOrDefault()?.File == meta.File);
                if (at >= 0)
                    index[at] = line;
                else
                    index.Add(line);
                Write(IndexPath, string.Join('\n', index) + "\n");
            }
            if (!created)
                return;
            List<string> toc = [.. (Read(TocPath) ?? KnowledgeTableOfContents.Header).TrimEnd('\n').Split('\n')];
            var scope = target.Split('/')[1];
            var heading = toc.IndexOf($"## {scope}");
            var link = $"- [{meta.Title}]({meta.File})";
            if (heading < 0)
            {
                // A new scope goes before the first later one (sections are alphabetical), else at the end.
                var next = toc.FindIndex(l =>
                    l.StartsWith("## ", StringComparison.Ordinal) && string.CompareOrdinal(l[3..], scope) > 0
                );
                if (next < 0)
                    toc.AddRange(["", $"## {scope}", "", link]);
                else
                    toc.InsertRange(next, [$"## {scope}", "", link, ""]);
            }
            else
            {
                var end = heading + 1;
                while (end < toc.Count && !toc[end].StartsWith("## ", StringComparison.Ordinal))
                    end++;
                while (toc[end - 1].Length == 0)
                    end--;
                // A section whose links are blank-separated gets a blank-separated link.
                var spaced = Enumerable
                    .Range(heading + 2, Math.Max(0, end - heading - 3))
                    .Any(i =>
                        toc[i].Length == 0
                        && toc[i - 1].StartsWith("- [", StringComparison.Ordinal)
                        && toc[i + 1].StartsWith("- [", StringComparison.Ordinal)
                    );
                toc.InsertRange(end, spaced ? ["", link] : [link]);
            }
            Write(TocPath, string.Join('\n', toc) + "\n");
        }

        // One line per miss; a rerun or a second judgment of the same PR never repeats a key.
        void Ledger(string path, string category, string change, JsonNode? evidence, string key, string policy)
        {
            var prefix = $"- {repo} !{pr} · ";
            var text = Read(path);
            if (
                text?.Split('\n')
                    .Any(l =>
                        l.StartsWith(prefix, StringComparison.Ordinal)
                        && l.Contains($" · key {key} · ", StringComparison.Ordinal)
                    ) == true
            )
            {
                plan.NotFiled.Add($"{key}: already in {path}");
                return;
            }
            var first = (evidence is JsonArray { Count: > 0 } list ? list[0] : evidence)?.ToString() ?? "none";
            text ??=
                $"# {(path == repoLedger ? repo : "All repositories:")} review process ledger\n\n"
                + "One line per judged miss: PR · category · change · first evidence · key · write policy · date. "
                + "judge close appends lines; it never edits one.\n\n";
            Write(
                path,
                text
                    + (text.EndsWith('\n') ? "" : "\n")
                    + $"{prefix}{OneLine(category, 40)} · {OneLine(change, 200)} · evidence: {OneLine(first, 120)} · key {OneLine(key, 120)} · {OneLine(policy, 20)} · {date}\n"
            );
            plan.Added.Add(($"{OneLine(change, 120)} · {path}", true));
        }
    }

    /// <summary>
    ///     PRs/&lt;dir&gt;/CLOSING.md: the marker close checks for idempotence, then what this close did and cost. The
    ///     total adds known costs only ("at least" when any part is unknown or a lower bound); an unknown judge cost is
    ///     listed under the table with its cap, never added.
    /// </summary>
    internal static string Closing(
        int n,
        SortedDictionary<int, JsonObject> judgments,
        JsonObject judgment,
        JsonObject packet,
        Plan plan,
        List<string> overridden,
        List<JsonObject> keptOnBranch,
        List<string> fromStore,
        List<string>? inStore = null
    )
    {
        var receipt = judgments[n];
        var (identity, cost) = (packet["identity"]!, packet["cost"]!);
        var rounds = packet["review"]!["rounds"]!.AsArray().OfType<JsonObject>().ToList();
        var reviewUsd = Amount(cost["totalUsd"]);
        var reviewLower =
            reviewUsd is null
            || cost["lowerBound"]?.GetValue<bool>() != false
            || cost["unknownThreads"] is JsonArray { Count: > 0 };
        var own = JudgeBatch.SpendOf($"judgment {n} (this one)", receipt, JudgeRunner.DefaultMaxUsd);
        var text = new StringBuilder()
            .Append(
                CultureInfo.InvariantCulture,
                $"<!-- reviewd-close judgment={n} review={Text(rounds[^1], "tip")} -->\n"
            )
            .Append(
                CultureInfo.InvariantCulture,
                $"# Closed: {Text(identity, "repo")} !{Text(identity, "prId")}: {OneLine(Text(identity, "title"), 200)}\n\n"
            )
            .Append(
                CultureInfo.InvariantCulture,
                $"- PR: {Text(identity, "status")}, closed {Date(Text(identity, "closedDate"))}\n"
            )
            .Append(
                CultureInfo.InvariantCulture,
                $"- Judgment {n}: [judgment-{n}/judgment.md](judgment-{n}/judgment.md), finished {Date(Text(receipt, "finishedAt"))}\n"
            )
            .Append(CultureInfo.InvariantCulture, $"- Verdict: {OneLine(Text(judgment, "verdict"), 400)}\n\n")
            .Append(
                CultureInfo.InvariantCulture,
                $"## Cost (USD; {Plural(rounds.Count, "review round")}; the host has no per-round split)\n\n"
            )
            .Append("| Run | USD | Tokens |\n|---|---:|---:|\n");
        // The host keeps cost per conversation, and one conversation can hold several rounds.
        var threads = (cost["threads"]?.AsArray() ?? []).OfType<JsonObject>().ToList();
        foreach (var (thread, i) in threads.Select((t, i) => (t, i + 1)))
        {
            var label =
                threads.Count > 1 ? $"Review conversation {i}"
                : rounds.Count == 1 ? "Review (round 1)"
                : $"Review (rounds 1-{rounds.Count})";
            text.Append(
                CultureInfo.InvariantCulture,
                $"| {label} | {Usd(thread["usd"])}{(thread["lowerBound"]?.GetValue<bool>() == false ? "" : " (lower bound)")} | {Tokens(thread["totalTokens"])} |\n"
            );
        }
        if (own.Unknown)
            text.Append(CultureInfo.InvariantCulture, $"| Judge, judgment {n} | unknown | |\n");
        else
            text.Append(
                CultureInfo.InvariantCulture,
                $"| Judge, judgment {n} | {Usd(own.Usd)}{(own.LowerBound ? " (lower bound)" : "")} | {Tokens(receipt["judgeUsage"]?["totalTokens"])} |\n"
            );
        // Every other judge run of this PR (one that never started a judge spent nothing).
        var others = judgments
            .Where(j => j.Key != n && j.Value["judgeThreadId"] is not null)
            .Select(j =>
                (
                    j.Key,
                    Receipt: j.Value,
                    Spend: JudgeBatch.SpendOf($"judgment {j.Key}", j.Value, JudgeRunner.DefaultMaxUsd)
                )
            )
            .ToList();
        var known = others.Where(o => !o.Spend.Unknown).ToList();
        if (known.Count > 0)
            text.Append(
                CultureInfo.InvariantCulture,
                $"| Other judge runs ({string.Join(", ", known.Select(o => o.Key))}) "
                    + $"| {Usd(known.Sum(o => o.Spend.Usd))}{(known.Any(o => o.Spend.LowerBound) ? " (lower bound)" : "")} "
                    + $"| {known.Sum(o => Amount(o.Receipt["judgeUsage"]?["totalTokens"]) ?? 0).ToString("N0", CultureInfo.InvariantCulture)} |\n"
            );
        var unknown = new[] { own }.Concat(others.Select(o => o.Spend)).Where(s => s.Unknown).ToList();
        var atLeast = reviewLower || own.LowerBound || unknown.Count > 0 || known.Any(o => o.Spend.LowerBound);
        var total = (reviewUsd ?? 0) + (own.Unknown ? 0 : own.Usd) + known.Sum(o => o.Spend.Usd);
        text.Append(CultureInfo.InvariantCulture, $"| Total | {(atLeast ? "at least " : "")}{Usd(total)} | |\n");
        if (unknown.Count > 0)
            text.Append('\n')
                .Append(string.Concat(unknown.Select(u => $"- {u.Label}: cost unknown, capped at {Usd(u.Cap)}\n")));
        text.Append("\n## Review rounds merged\n\n");
        // A round's commit, by its branch: the branch is deleted after the close, the commit stays in main's history,
        // or only in the store for a round read from it.
        string At(string branch) =>
            rounds.Select((r, i) => (r, i)).FirstOrDefault(x => RoundBranch(x.r) == branch) is { r: not null } hit
                ? $"round {hit.i + 1} at {Text(hit.r, "tip")[..Math.Min(9, Text(hit.r, "tip").Length)]}{(fromStore.Contains(branch) ? ", in the store only" : "")}"
                : branch;
        foreach (var (round, i) in rounds.Select((r, i) => (r, i)))
            text.Append(
                CultureInfo.InvariantCulture,
                $"- round {i + 1}: {RoundBranch(round)} at {Text(round, "tip")[..Math.Min(9, Text(round, "tip").Length)]}"
                    + $"{(fromStore.Contains(RoundBranch(round)) ? " (from the store: not on the remote)" : "")}\n"
            );
        text.Append("- The review branches are deleted once main holds them; each round stays in main's history.\n");
        if (fromStore.Count > 0)
            text.Append(
                "- A round from the store is the exception: main has its files, and its commit stays in the store.\n"
            );
        var under = Text(identity, "reviewDirectory") + "/";
        if (overridden.Count > 0)
        {
            text.Append(
                    CultureInfo.InvariantCulture,
                    $"- Replaced by a later round (the older file stays in its round's history): {Plural(overridden.Count, "file")}\n"
                )
                .Append(
                    string.Concat(
                        overridden
                            .Take(10)
                            .Select(p =>
                                $"  - {(p.StartsWith(under, StringComparison.Ordinal) ? p[under.Length..] : p)}\n"
                            )
                    )
                );
            if (overridden.Count > 10)
                text.Append(CultureInfo.InvariantCulture, $"  - … and {overridden.Count - 10} more\n");
        }
        if (keptOnBranch.Count > 0)
        {
            text.Append(
                    CultureInfo.InvariantCulture,
                    $"- Kept off main (it keeps text files up to 1 MiB, with no credential it cannot redact), in their round's commit: {Plural(keptOnBranch.Count, "file")}\n"
                )
                .Append(
                    string.Concat(
                        keptOnBranch
                            .Take(10)
                            .Select(f =>
                            {
                                var path = Text(f, "path");
                                var what = Text(f, "kind") switch
                                {
                                    "large" => ((f["bytes"]?.GetValue<long>() ?? 0) / 1048576.0).ToString(
                                        "0.0 MiB",
                                        CultureInfo.InvariantCulture
                                    ),
                                    "link" => "a link",
                                    var kind => kind,
                                };
                                return $"  - {(path.StartsWith(under, StringComparison.Ordinal) ? path[under.Length..] : path)} ({what}, {At(Text(f, "branch"))})\n";
                            })
                    )
                );
            if (keptOnBranch.Count > 10)
                text.Append(CultureInfo.InvariantCulture, $"  - … and {keptOnBranch.Count - 10} more\n");
        }
        if (inStore is { Count: > 0 })
        {
            text.Append(
                CultureInfo.InvariantCulture,
                $"- Kept off main (over 1 MiB, or binary), only in the judging host's store: {string.Join(", ", inStore.Select(p => $"judgment-{n}/{p}"))}\n"
            );
        }
        text.Append("\n## Added\n\n")
            .Append(
                plan.Added.Count == 0
                    ? "- nothing\n"
                    : string.Concat(
                        plan.Added.Select(a =>
                            a.Ledger ? $"- {a.Text} · [details](judgment-{n}/judgment.md)\n" : $"- {a.Text}\n"
                        )
                    )
            );
        text.Append("\n## Not filed\n\n")
            .Append(plan.NotFiled.Count == 0 ? "- nothing\n" : string.Concat(plan.NotFiled.Select(a => $"- {a}\n")));
        return text.ToString();
    }

    /// <summary>
    ///     Pushes each body heading below the entry's own "### title": the shallowest becomes ####, deeper ones keep
    ///     their depth under it (6 at most). Fenced code is left alone.
    /// </summary>
    private static string DemoteHeadings(string body)
    {
        var lines = body.Split('\n');
        var headings = new List<(int Line, int Level)>();
        string? fence = null;
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (
                fence is null
                && (
                    trimmed.StartsWith("```", StringComparison.Ordinal)
                    || trimmed.StartsWith("~~~", StringComparison.Ordinal)
                )
            )
                fence = trimmed[..3];
            else if (fence is not null && trimmed.StartsWith(fence, StringComparison.Ordinal))
                fence = null;
            else if (fence is null && Regex.Match(lines[i], "^(#{1,6})[ \t]") is { Success: true } heading)
                headings.Add((i, heading.Groups[1].Length));
        }
        if (headings.Count == 0)
            return body;
        var shift = Math.Max(0, 4 - headings.Min(h => h.Level));
        foreach (var (i, level) in headings)
            lines[i] = new string('#', Math.Min(6, level + shift)) + lines[i][level..];
        return string.Join('\n', lines);
    }

    private static string Plural(int count, string word) =>
        string.Create(CultureInfo.InvariantCulture, $"{count} {word}{(count == 1 ? "" : "s")}");

    private static string Date(string timestamp) => timestamp.Split('T')[0];

    private static decimal? Amount(JsonNode? node) =>
        node is JsonValue value
        && (
            value.TryGetValue<decimal>(out var amount)
            || decimal.TryParse(value.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture, out amount)
        )
            ? amount
            : null;

    private static string Tokens(JsonNode? tokens) =>
        Amount(tokens) is { } count ? count.ToString("N0", CultureInfo.InvariantCulture) : "";

    private static string OneLine(string text, int cap)
    {
        var line = Regex.Replace(text, @"[\r\n]+", " ").Replace('|', '/').Trim();
        return line.Length <= cap ? line : line[..(cap - 1)] + "…";
    }

    /// <summary>
    ///     The judge outputs close checks and files: only judgment.json and judgment.md (JudgeSandbox.py JUDGE_OUTPUTS).
    ///     A receipt written before judge-outputs listed only those may name other files the judge left in its dir;
    ///     they are not filed.
    /// </summary>
    internal static IEnumerable<JsonNode> Outputs(JsonObject receipt) =>
        (receipt["outputs"]?.AsArray() ?? [])
            .OfType<JsonNode>()
            .Where(o => Text(o, "path") is "judgment.json" or "judgment.md");

    private static bool IsFinal(JsonObject receipt) =>
        Text(receipt, "stage") == "completed" && Text(receipt, "outputStage") == "final";

    // What close-commit writes to main (JudgeSandbox.py ARCHIVE_FILE_LIMIT): up to 1 MiB, with no NUL in its first
    // 8000 bytes.
    private static bool MainKeeps(string path)
    {
        if (new FileInfo(path).Length > 1024 * 1024)
            return false;
        var bytes = File.ReadAllBytes(path);
        return Array.IndexOf(bytes, (byte)0, 0, Math.Min(bytes.Length, 8000)) < 0;
    }

    // A round's branch as the remote names it. The packet names a round the judge read from a remote-tracking copy by
    // that copy (origin/review/x), which resolves to its tip in the store.
    private static string RoundBranch(JsonNode round)
    {
        var branch = Text(round, "branch");
        return branch.StartsWith("review/", StringComparison.Ordinal)
            ? branch
            : Regex.Replace(branch, "^[^/]+/(?=review/)", "");
    }

    private static string Text(JsonNode? node, string name) => node?[name] is JsonValue value ? value.ToString() : "";

    private static string Usd(JsonNode? usd) =>
        usd is JsonValue value && value.TryGetValue<decimal>(out var amount)
            ? "$" + amount.ToString("0.00", CultureInfo.InvariantCulture)
            : "unknown";

    private static string Usd(decimal usd) => "$" + usd.ToString("0.00", CultureInfo.InvariantCulture);

    private static JsonObject Merge(JsonObject first, JsonObject second)
    {
        var merged = first.DeepClone().AsObject();
        foreach (var (key, value) in second)
            merged[key] = value?.DeepClone();
        return merged;
    }

    /// <summary>A refusal exits 1, like judge run; exit 2 is a usage error only.</summary>
    private static int Refuse(string reason)
    {
        Console.Error.WriteLine($"refused: {reason}");
        return 1;
    }

    private static int Fail(string reason)
    {
        Console.Error.WriteLine(reason);
        return 1;
    }
}
