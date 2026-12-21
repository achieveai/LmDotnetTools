extern alias Reviewd;

using System.Diagnostics;
using System.Text.Json.Nodes;
using CodeReviewDaemon.Sample.Tests.Infrastructure;
using Reviewd::Reviewd.Sample;

namespace CodeReviewDaemon.Sample.Tests.Scenarios;

/// <summary>
///     The review archive keeps what the review wrote (Kay9). A 174 MB data dump failed the archive push at GitHub's
///     100 MB limit (Polymer #5807049) and a link failed the commit outright (ideas-exp #5804611). The commit step sets
///     such files aside first. The sandbox's own rule runs here against real files.
/// </summary>
public sealed class ReviewdArchiveSetAsideTests
{
    [SkippableFact]
    public async Task The_commit_keeps_the_review_record_and_sets_aside_data_links_and_special_files()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "the rule is checked against Linux links and FIFOs, as in the sandbox");
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no Python interpreter on PATH, so the sandbox's archive rule cannot be run");
        var work = Path.Combine(Path.GetTempPath(), $"reviewd-set-aside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        var script = Path.Combine(work, "sandbox.py");
        using (
            var resource = typeof(ReviewRunner).Assembly.GetManifestResourceStream(
                "Reviewd.Sample.ReviewRunnerSandbox.py"
            )!
        )
        using (var file = File.Create(script))
            await resource.CopyToAsync(file);
        try
        {
            // The folder holds a review's own text and what the archive does not keep. No name is kept over 1 MiB:
            // the prepared context is written in small pieces, so an oversized one here is old or wrong. The rule
            // runs twice, as a retried commit runs it again.
            const string harness = """
                import ast, json, os, sys
                from pathlib import Path
                script, work = sys.argv[1], Path(sys.argv[2])
                names = {'set_aside', 'set_aside_unarchivable', 'fitting_name', 'ARCHIVE_FILE_LIMIT'}
                body = [n for n in ast.parse(Path(script).read_text(encoding='utf-8')).body
                        if (isinstance(n, ast.FunctionDef) and n.name in names)
                        or (isinstance(n, ast.Assign) and any(getattr(t, 'id', None) in names for t in n.targets))]
                scope = {}
                exec('import hashlib, json, os, shutil\nfrom pathlib import Path\n', scope)
                exec(compile(ast.Module(body, []), 'sandbox', 'exec'), scope)
                folder, quarantine = work / 'PRs' / 'x-1', work / 'quarantine'
                (folder / 'sub').mkdir(parents=True)
                mib = 1024 * 1024
                (folder / 'setup-context.json').write_text('c' * (2 * mib))
                (folder / 'publication_receipts.json').write_text('r' * (2 * mib))
                (folder / 'findings.md').write_text('# findings\n')
                (folder / 'sub' / 'at-limit.txt').write_text('z' * mib)
                (folder / 'dump.json').write_text('y' * (mib + 1))
                (folder / 'sub' / 'setup-context.json').write_text('w' * (mib + 1))
                (folder / 'sub' / 'chart.png').write_bytes(b'\x89PNG\x00small')
                (folder / 'link').symlink_to('findings.md')
                (folder / 'tree').symlink_to('sub')
                os.mkfifo(folder / 'pipe')
                # Both flatten to one quarantine name: the second takes a suffix, never moving over the first.
                (folder / 'a').mkdir()
                (folder / 'a' / 'b.bin').write_bytes(b'\x00b')
                (folder / 'a__b.bin').write_bytes(b'\x00ab')
                first = scope['set_aside_unarchivable'](folder, quarantine)
                second = scope['set_aside_unarchivable'](folder, quarantine)
                notes = {p.relative_to(folder).as_posix(): json.loads(p.read_text())
                         for p in folder.rglob('*.omitted.json')}
                print(json.dumps({
                    'setAside': sorted(n['omitted'] + ':' + n['kind'] for n in first),
                    'again': len(second),
                    'left': sorted(p.relative_to(folder).as_posix() for p in folder.rglob('*')
                                   if not p.name.endswith('.omitted.json') and not p.is_dir()),
                    'quarantined': sorted(p.name for p in quarantine.iterdir()),
                    'dumpNote': notes.get('dump.json.omitted.json'),
                }))
                """;
            var start = new ProcessStartInfo(python!) { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { "-c", harness, script, work })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            process.ExitCode.Should().Be(0, await stderr);
            var result = JsonNode.Parse(await stdout)!.AsObject();

            result["setAside"]!
                .AsArray()
                .Select(node => node!.GetValue<string>())
                .Should()
                .Equal(
                    "a/b.bin:binary",
                    "a__b.bin:binary",
                    "dump.json:large",
                    "link:symlink",
                    "pipe:special",
                    "publication_receipts.json:large",
                    "setup-context.json:large",
                    "sub/chart.png:binary",
                    "sub/setup-context.json:large",
                    "tree:symlink"
                );
            result["left"]!
                .AsArray()
                .Select(node => node!.GetValue<string>())
                .Should()
                .Equal(
                    ["findings.md", "sub/at-limit.txt"],
                    "only the review's text stays; no file over 1 MiB is kept, whatever its name"
                );
            result["again"]!.GetValue<int>().Should().Be(0, "a retried commit finds nothing more to set aside");
            result["quarantined"]!.AsArray().Should().HaveCount(10, "nothing is deleted, only moved out");
            var note = result["dumpNote"]!;
            note["bytes"]!.GetValue<long>().Should().Be((1024 * 1024) + 1);
            note["sha256"]!.GetValue<string>().Should().MatchRegex("^[0-9a-f]{64}$");
        }
        finally
        {
            RealGitFixture.ForceDelete(work);
        }
    }

    [SkippableTheory]
    // One file name holds at most 255 bytes. A deep evidence path flattens to a longer quarantine name, and a file
    // named near the limit has no room for its note's ending. Either one failed every commit of the review.
    [InlineData("deep")]
    [InlineData("long-name")]
    public async Task A_path_or_name_too_long_for_one_file_name_is_still_set_aside_and_noted(string shape)
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "the rule is checked against Linux file name limits, as in the sandbox");
        var work = Directory.CreateTempSubdirectory("reviewd-set-aside-").FullName;
        try
        {
            // 'deep' flattens to 264 bytes. 'long-name' is 250 bytes in 127 characters, so only a byte count sees it.
            const string harness = """
                import ast, json, sys
                from pathlib import Path
                script, work, shape = sys.argv[1], Path(sys.argv[2]), sys.argv[3]
                names = {'set_aside', 'set_aside_unarchivable', 'fitting_name', 'ARCHIVE_FILE_LIMIT'}
                body = [n for n in ast.parse(Path(script).read_text(encoding='utf-8')).body
                        if (isinstance(n, ast.FunctionDef) and n.name in names)
                        or (isinstance(n, ast.Assign) and any(getattr(t, 'id', None) in names for t in n.targets))]
                scope = {}
                exec('import hashlib, json, os, shutil\nfrom pathlib import Path\n', scope)
                exec(compile(ast.Module(body, []), 'sandbox', 'exec'), scope)
                folder, quarantine = work / 'PRs' / 'x-1', work / 'quarantine'
                parts = (['evidence', 'a' * 76, 'b' * 60, 'c' * 38, 'd' * 70 + '.png'] if shape == 'deep'
                         else ['\u00e9' * 123 + '.png'])
                binary = folder.joinpath(*parts)
                binary.parent.mkdir(parents=True)
                binary.write_bytes(b'\x89PNG\x00data')
                first = scope['set_aside_unarchivable'](folder, quarantine)
                second = scope['set_aside_unarchivable'](folder, quarantine)
                print(json.dumps({
                    'path': '/'.join(parts),
                    'setAside': [n['omitted'] for n in first],
                    'again': len(second),
                    'noted': [json.loads(p.read_text())['omitted'] for p in folder.rglob('*.omitted.json')],
                    'left': [p.name for p in folder.rglob('*') if p.is_file() and not p.name.endswith('.omitted.json')],
                    'quarantined': [p.name for p in quarantine.iterdir() if p.read_bytes() == b'\x89PNG\x00data'],
                }))
                """;
            var (exitCode, stdout, stderr) = await ReviewdAutoSlotTests.RunSandboxRuleAsync(harness, work, shape);

            exitCode.Should().Be(0, stderr);
            var result = JsonNode.Parse(stdout)!.AsObject();
            var path = result["path"]!.GetValue<string>();
            result["setAside"]!.AsArray().Select(node => node!.GetValue<string>()).Should().Equal(path);
            result["noted"]!
                .AsArray()
                .Select(node => node!.GetValue<string>())
                .Should()
                .Equal([path], "the note beside where the file was names its whole path");
            result["left"]!.AsArray().Should().BeEmpty();
            result["again"]!.GetValue<int>().Should().Be(0, "a retried commit finds nothing more to set aside");
            result["quarantined"]!
                .AsArray()
                .Select(node => node!.GetValue<string>())
                .Should()
                .ContainSingle("the file is moved out whole, not deleted")
                .Which.Should()
                .EndWith(".png", "the quarantined name keeps the end of the file's name");
        }
        finally
        {
            RealGitFixture.ForceDelete(work);
        }
    }

    [SkippableFact]
    public async Task The_commit_phase_sets_data_and_nested_repositories_aside_before_it_commits_the_folder()
    {
        // The real commit phase runs, with the kit's commit_review replaced by one that reports what it would commit.
        Skip.IfNot(OperatingSystem.IsLinux(), "the sandbox script scans /proc, so it runs only on Linux");
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no Python interpreter on PATH, so the sandbox script cannot be run");
        // The phase quarantines under /tmp/review-quarantine/<repo>-<pr>-<head8>; a PR number of this run's own keeps
        // concurrent runs apart.
        var pr = Random.Shared.Next(1_000_000, int.MaxValue);
        var (root, folder) = await PreparedSlotAsync(pr);
        var quarantine = $"/tmp/review-quarantine/nova-{pr}-hhhhhhhh";
        try
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "findings.md"), "# findings\n");
            await File.WriteAllBytesAsync(Path.Combine(folder, "chart.png"), [0x89, 0x50, 0x4E, 0x47, 0x00]);
            var clone = Directory.CreateDirectory(Path.Combine(folder, "evidence", "clone", ".git")).Parent!.FullName;
            await File.WriteAllTextAsync(Path.Combine(clone, ".git", "HEAD"), "ref: refs/heads/main\n");
            await File.WriteAllTextAsync(Path.Combine(clone, "README.md"), "# a clone of the source\n");
            // The prepared history and its pieces are for the review's history specialist only.
            await File.WriteAllTextAsync(Path.Combine(folder, "setup-context.json"), "{\"history\": {}}\n");
            await File.WriteAllTextAsync(Path.Combine(folder, "setup-history.json"), "{}\n");
            await File.WriteAllTextAsync(Path.Combine(folder, "setup-history.files-1.json"), "{}\n");

            var (exitCode, stdout, stderr) = await ReviewdAutoSlotTests.NativePhaseAsync(
                python!,
                root,
                "commit",
                pr,
                "A"
            );

            exitCode.Should().Be(0, stderr);
            JsonNode
                .Parse(stdout)!
                .AsArray()
                .Select(node => node!.GetValue<string>())
                .Should()
                .Equal(
                    ["chart.png.omitted.json", "findings.md", "setup-context.json"],
                    "the commit sees the review's text, the context and the note, never the data, the prepared "
                        + "history or the nested repository"
                );
            File.Exists(Path.Combine(quarantine, "setup-history.files-1.json"))
                .Should()
                .BeTrue("the prepared history is moved out, not deleted, and leaves no note");
            File.Exists(Path.Combine(quarantine, "chart.png")).Should().BeTrue("the data is moved out, not deleted");
            Directory
                .Exists(Path.Combine(quarantine, "evidence__clone"))
                .Should()
                .BeTrue("a nested repository is moved out whole");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            if (Directory.Exists(quarantine))
                Directory.Delete(quarantine, recursive: true);
        }
    }

    [SkippableFact]
    public async Task A_receipt_over_the_limit_is_kept_as_several_and_verifies_again_after_a_failed_push()
    {
        // A failed push resumes the attempt at verify. The commit used to set a receipt over 1 MiB aside first, so that
        // verify found no receipt. 150 posted comments of 9,000 characters make about 1.4 MB.
        Skip.IfNot(OperatingSystem.IsLinux(), "the sandbox script scans /proc, so it runs only on Linux");
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no Python interpreter on PATH, so the sandbox script cannot be run");
        var pr = Random.Shared.Next(1_000_000, int.MaxValue);
        var (root, folder) = await PreparedSlotAsync(pr);
        var quarantine = $"/tmp/review-quarantine/nova-{pr}-hhhhhhhh";
        try
        {
            var scripts = Path.Combine(root, ".claude/skills/review-setup/scripts");
            await File.WriteAllTextAsync(
                Path.Combine(scripts, "review_commit.py"),
                """
                from pathlib import Path


                def commit_review(root, repo, pr, slot, source_sha, expected_branch, push=True):
                    # The first push fails; the next reports what it committed.
                    failed = Path(root) / 'push-failed'
                    if not failed.exists():
                        failed.touch()
                        raise RuntimeError('push failed')
                    folder = Path(root) / f'slots/{slot}/PRs/{repo.lower()}-{pr}'
                    return sorted(p.relative_to(folder).as_posix() for p in folder.rglob('*') if p.is_file())
                """
            );
            await File.AppendAllTextAsync(
                Path.Combine(scripts, "review_github.py"),
                """


                import json
                from pathlib import Path


                class GitHubClient:
                    # Reads back what the review posted.
                    def __init__(self, owner, repository):
                        pass

                    def request(self, path):
                        return json.loads(Path('posted.json').read_text()).get(path)
                """
            );
            var comments = new JsonArray();
            var posted = new JsonObject();
            for (var id = 1; id <= 150; id++)
            {
                var content = $"Finding {id}: " + new string('x', 9000);
                comments.Add(
                    new JsonObject
                    {
                        ["commentType"] = "issue_comment",
                        ["commentId"] = id,
                        ["kind"] = id == 1 ? "summary" : "finding",
                        ["content"] = content,
                    }
                );
                posted[$"issues/comments/{id}"] = new JsonObject
                {
                    ["id"] = id,
                    ["body"] = content,
                    ["issue_url"] = $"https://api.github.com/repos/org/Nova/issues/{pr}",
                };
            }
            var receipt = new JsonObject
            {
                ["prId"] = pr.ToString(),
                ["headSha"] = new string('h', 40),
                ["mergeSha"] = new string('m', 40),
                ["comments"] = comments,
            };
            await File.WriteAllTextAsync(Path.Combine(folder, "publication_receipts.json"), receipt.ToJsonString());
            await File.WriteAllTextAsync(Path.Combine(root, "posted.json"), posted.ToJsonString());
            new FileInfo(Path.Combine(folder, "publication_receipts.json")).Length.Should().BeGreaterThan(1024 * 1024);
            var verifyArgs = new JsonObject { ["merge"] = new string('m', 40), ["baselineComments"] = new JsonArray() };

            var failedPush = await ReviewdAutoSlotTests.NativePhaseAsync(python!, root, "commit", pr, "A");
            var verify = await ReviewdAutoSlotTests.NativePhaseAsync(
                python!,
                root,
                "verify",
                pr,
                "A",
                extra: verifyArgs
            );
            var commit = await ReviewdAutoSlotTests.NativePhaseAsync(python!, root, "commit", pr, "A");

            failedPush.Stderr.Should().Contain("push failed");
            failedPush.ExitCode.Should().NotBe(0);
            verify.ExitCode.Should().Be(0, verify.Stderr);
            JsonNode.Parse(verify.Stdout)!["comments"]!
                .AsArray()
                .Select(node => node!["commentId"]!.GetValue<int>())
                .Should()
                .Equal(Enumerable.Range(1, 150), "every posted comment is verified again, in order");
            commit.ExitCode.Should().Be(0, commit.Stderr);
            var receipts = Directory.GetFiles(folder, "publication_receipts*");
            receipts.Length.Should().BeGreaterThan(1);
            receipts
                .Select(Path.GetFileName)
                .Should()
                .BeSubsetOf(
                    JsonNode.Parse(commit.Stdout)!.AsArray().Select(node => node!.GetValue<string>()),
                    "the archive keeps every receipt and no note in place of one"
                );
            foreach (var file in receipts)
            {
                new FileInfo(file).Length.Should().BeLessThanOrEqualTo(64 * 1024);
                // The judge reads each publication_receipts*.json as a receipt of its own.
                var part = JsonNode.Parse(await File.ReadAllTextAsync(file))!;
                part["headSha"]!.GetValue<string>().Should().Be(new string('h', 40));
                part["comments"]!.AsArray().Should().NotBeEmpty();
            }
            Directory.Exists(quarantine).Should().BeFalse("nothing is set aside");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            if (Directory.Exists(quarantine))
                Directory.Delete(quarantine, recursive: true);
        }
    }

    [SkippableFact]
    public async Task A_recovered_receipt_over_the_limit_is_kept_as_several_with_every_comment()
    {
        // A review that finds an earlier round's posts unrecorded keeps them in publication_receipts-<head>-recovered.json,
        // and the judge counts every publication_receipts*.json as ours. Set aside at 1 MiB, those comments were lost.
        // A recovered file over the limit that is no receipt is set aside with its note, and the commit still succeeds.
        Skip.IfNot(OperatingSystem.IsLinux(), "the sandbox script scans /proc, so it runs only on Linux");
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no Python interpreter on PATH, so the sandbox script cannot be run");
        var pr = Random.Shared.Next(1_000_000, int.MaxValue);
        var (root, folder) = await PreparedSlotAsync(pr);
        var quarantine = $"/tmp/review-quarantine/nova-{pr}-hhhhhhhh";
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(root, ".claude/skills/review-setup/scripts/review_commit.py"),
                """
                from pathlib import Path


                def commit_review(root, repo, pr, slot, source_sha, expected_branch, push=True):
                    folder = Path(root) / f'slots/{slot}/PRs/{repo.lower()}-{pr}'
                    return sorted(p.relative_to(folder).as_posix() for p in folder.rglob('*') if p.is_file())
                """
            );
            // ADO receipt rows: the judge keys ours by (threadId, commentId).
            JsonObject Receipt(string head, IEnumerable<int> ids) =>
                new()
                {
                    ["prId"] = pr.ToString(),
                    ["headSha"] = head,
                    ["mergeSha"] = new string('m', 40),
                    ["comments"] = new JsonArray(
                        ids.Select(id =>
                                (JsonNode)
                                    new JsonObject
                                    {
                                        ["threadId"] = 10_000 + id,
                                        ["commentId"] = id,
                                        ["kind"] = "inline",
                                        ["content"] = $"Finding {id}: " + new string('x', 9000),
                                    }
                            )
                            .ToArray()
                    ),
                };
            var earlier = new string('e', 40);
            var recoveredName = $"publication_receipts-{earlier}-recovered.json";
            await File.WriteAllTextAsync(
                Path.Combine(folder, "publication_receipts.json"),
                Receipt(new string('h', 40), [1_000]).ToJsonString()
            );
            await File.WriteAllTextAsync(
                Path.Combine(folder, recoveredName),
                Receipt(earlier, Enumerable.Range(1, 150)).ToJsonString()
            );
            new FileInfo(Path.Combine(folder, recoveredName)).Length.Should().BeGreaterThan(1024 * 1024);
            var unreadable = new[]
            {
                $"publication_receipts-{new string('a', 40)}-recovered.json",
                $"publication_receipts-{new string('b', 40)}-recovered.json",
                $"publication_receipts-{new string('c', 40)}-recovered.json",
            };
            await File.WriteAllTextAsync(Path.Combine(folder, unreadable[0]), "{not json " + new string('x', 2 << 20));
            await File.WriteAllTextAsync(
                Path.Combine(folder, unreadable[1]),
                new JsonObject { ["note"] = new string('x', 2 << 20) }.ToJsonString()
            );
            await File.WriteAllTextAsync(
                Path.Combine(folder, unreadable[2]),
                new JsonObject { ["comments"] = null, ["note"] = new string('x', 2 << 20) }.ToJsonString()
            );
            // 20,000 short rows: the size estimate must charge each row's list indent and separator, or most pieces
            // pass 64 KiB. Each commentId sits in two threads 10,000 rows apart, so in two pieces; ours is per thread.
            var shortHead = new string('f', 40);
            var shortRows = Enumerable
                .Range(0, 20_000)
                .Select(row =>
                    (JsonNode)
                        new JsonObject
                        {
                            ["threadId"] = 20_000 + row,
                            ["commentId"] = (row % 10_000) + 1,
                            ["kind"] = "reply",
                            ["content"] = "ok",
                        }
                )
                .ToArray();
            var shortName = $"publication_receipts-{shortHead}-recovered.json";
            await File.WriteAllTextAsync(
                Path.Combine(folder, shortName),
                new JsonObject
                {
                    ["prId"] = pr.ToString(),
                    ["headSha"] = shortHead,
                    ["mergeSha"] = new string('m', 40),
                    ["comments"] = new JsonArray(shortRows),
                }.ToJsonString()
            );
            new FileInfo(Path.Combine(folder, shortName)).Length.Should().BeGreaterThan(1024 * 1024);

            var commit = await ReviewdAutoSlotTests.NativePhaseAsync(python!, root, "commit", pr, "A");

            commit.ExitCode.Should().Be(0, commit.Stderr);
            var archived = JsonNode.Parse(commit.Stdout)!.AsArray().Select(node => node!.GetValue<string>()).ToList();
            var recovered = Directory.GetFiles(folder, $"publication_receipts-{earlier}-recovered*");
            recovered.Length.Should().BeGreaterThan(1);
            recovered
                .Select(Path.GetFileName)
                .Should()
                .BeSubsetOf(archived, "the archive keeps every recovered receipt and no note in place of one");
            foreach (var file in Directory.GetFiles(folder, $"publication_receipts-{shortHead}-recovered*"))
                new FileInfo(file).Length.Should().BeLessThanOrEqualTo(65_536, "a piece stays within 64 KiB");
            foreach (var file in recovered)
            {
                new FileInfo(file).Length.Should().BeLessThanOrEqualTo(64 * 1024);
                var part = JsonNode.Parse(await File.ReadAllTextAsync(file))!;
                part["headSha"]!.GetValue<string>().Should().Be(earlier);
                part["continued_in"].Should().BeNull("a recovered piece stands alone; nothing verifies it back");
            }
            foreach (var name in unreadable)
            {
                File.Exists(Path.Combine(folder, name)).Should().BeFalse($"{name} is no receipt over the limit");
                archived.Should().Contain($"{name}.omitted.json");
            }
            // The judge's own reader and ours collection, over every receipt file the archive keeps.
            var receipts = new JsonObject();
            foreach (var file in Directory.GetFiles(folder, "publication_receipts*.json"))
                receipts[Path.GetFileName(file)] = await File.ReadAllTextAsync(file);
            var ours = await ReviewdJudgeTests.SandboxAsync(
                python!,
                "sorted(list(k) for k in sandbox.collect_ours([(c, n, 'r') for n, t in data.items()"
                    + " for c in (sandbox.parse_receipt(t, n)[0] or {'comments': []})['comments']], []))",
                receipts
            );
            ours.AsArray()
                .Select(pair => (pair![0]!.GetValue<int>(), pair[1]!.GetValue<int>()))
                .Should()
                .BeEquivalentTo(
                    Enumerable
                        .Range(1, 150)
                        .Select(id => (10_000 + id, id))
                        .Append((11_000, 1_000))
                        .Concat(Enumerable.Range(0, 20_000).Select(row => (20_000 + row, (row % 10_000) + 1))),
                    "the judge counts every recovered comment and this run's as ours"
                );
            JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "publication_receipts.json")))!["comments"]!
                .AsArray()
                .Select(node => node!["commentId"]!.GetValue<int>())
                .Should()
                .Equal([1_000], "this run's receipt is left as it was");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            if (Directory.Exists(quarantine))
                Directory.Delete(quarantine, recursive: true);
        }
    }

    [SkippableTheory]
    // A context prepared before contexts were written in pieces may be over 1 MiB. A commit try that then failed has
    // set it aside and left its note, and the resumed attempt runs inspect-prepared again: the note shows the context
    // was there. With neither, the slot holds no prepared review.
    [InlineData("setup-context.json", true)]
    [InlineData("setup-context.json.omitted.json", true)]
    [InlineData(null, false)]
    public async Task A_resumed_attempt_finds_its_prepared_context_or_the_note_left_for_it(string? file, bool found)
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "the sandbox script scans /proc, so it runs only on Linux");
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no Python interpreter on PATH, so the sandbox script cannot be run");
        var pr = Random.Shared.Next(1_000_000, int.MaxValue);
        var (root, folder) = await PreparedSlotAsync(pr);
        try
        {
            if (file is not null)
                await File.WriteAllTextAsync(Path.Combine(folder, file), "{}\n");

            var (exitCode, stdout, stderr) = await ReviewdAutoSlotTests.NativePhaseAsync(
                python!,
                root,
                "inspect-prepared",
                pr,
                "A"
            );

            if (found)
            {
                exitCode.Should().Be(0, stderr);
                JsonNode.Parse(stdout)!["mergeSha"]!.GetValue<string>().Should().Be(new string('m', 40));
            }
            else
            {
                exitCode.Should().NotBe(0);
                stderr.Should().Contain("Retained prepared context is unavailable.");
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [SkippableTheory]
    [InlineData("landed")]
    [InlineData("rejected")]
    [InlineData("different")]
    public async Task Verify_reads_back_the_exact_correction_of_a_merged_summary(string outcome)
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "the sandbox script scans /proc");
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no Python interpreter on PATH");
        const int pr = 17;
        var (root, folder) = await PreparedSlotAsync(pr);
        var head = new string('h', 40);
        var merge = new string('m', 40);
        var approval = $"APPROVE\n\nReviewed commit {head}.";
        var corrected = $"REQUEST_CHANGES\n\nReviewed commit {head}.\n\n- The queue loses work on restart.";
        try
        {
            await File.AppendAllTextAsync(
                Path.Combine(root, ".claude/skills/review-setup/scripts/review_github.py"),
                """


                import json
                from pathlib import Path

                def fetch_pr(client, pr):
                    return {'base': {'repo': {'name': 'Nova', 'owner': {'login': 'org'}}},
                            'state': 'closed', 'merged': True, 'closed_at': '2026-01-15T12:00:00Z'}

                def live_state(payload):
                    return {'prId': '17', 'status': 'completed', 'isDraft': False, 'headSha': 'd' * 40, 'mergeSha': None}

                def read_back(self, path):
                    assert path == 'issues/comments/43', path
                    return json.loads(Path('posted.json').read_text())

                GitHubClient.request = read_back
                """
            );
            var summary = new JsonObject
            {
                ["commentType"] = "issue_comment",
                ["commentId"] = 43,
                ["kind"] = "summary",
                ["content"] = approval,
            };
            var receipt = new JsonObject
            {
                ["prId"] = "17",
                ["headSha"] = head,
                ["mergeSha"] = merge,
                ["comments"] = new JsonArray(summary),
            };
            var receiptPath = Path.Combine(folder, "publication_receipts.json");
            await File.WriteAllTextAsync(receiptPath, receipt.ToJsonString());
            await File.WriteAllTextAsync(
                Path.Combine(folder, "publication-summary-correction.json"),
                new JsonObject
                {
                    ["prId"] = "17",
                    ["headSha"] = head,
                    ["commentType"] = "issue_comment",
                    ["commentId"] = 43,
                    ["oldContent"] = approval,
                    ["content"] = corrected,
                }.ToJsonString()
            );
            await File.WriteAllTextAsync(
                Path.Combine(root, "posted.json"),
                new JsonObject
                {
                    ["id"] = 43,
                    ["issue_url"] = "https://api.github.test/repos/org/Nova/issues/17",
                    ["created_at"] = "2026-01-15T12:00:01Z",
                    ["body"] =
                        outcome == "landed" ? corrected
                        : outcome == "rejected" ? approval
                        : corrected + "\nEdited by someone else.",
                }.ToJsonString()
            );
            await File.WriteAllTextAsync(
                Path.Combine(folder, "merged-follow-up.json"),
                new JsonObject
                {
                    ["marker"] = $"Reviewd source: PR #{pr}, reviewed head {head}",
                    ["status"] = "denied",
                }.ToJsonString()
            );
            var args = new JsonObject
            {
                ["reviewFinished"] = true,
                ["merge"] = merge,
                ["baselineComments"] = new JsonArray(),
            };
            var result = await ReviewdAutoSlotTests.NativePhaseAsync(python!, root, "verify", pr, "A", extra: args);
            (await File.ReadAllTextAsync(receiptPath)).Should().Be(receipt.ToJsonString(), "verification is read-only");
            if (outcome == "landed")
            {
                result.ExitCode.Should().Be(0, result.Stderr);
                var publication = JsonNode.Parse(result.Stdout)!;
                publication["mergedFollowUp"]!["status"]!.GetValue<string>().Should().Be("denied");
                var verified = publication["comments"]!.AsArray().Single()!;
                verified["commentId"]!.GetValue<int>().Should().Be(43);
                verified["contentSha256"]!
                    .GetValue<string>()
                    .Should()
                    .Be(
                        Convert
                            .ToHexString(
                                System.Security.Cryptography.SHA256.HashData(
                                    System.Text.Encoding.UTF8.GetBytes(corrected)
                                )
                            )
                            .ToLowerInvariant()
                    );
                var archive = await ReviewdAutoSlotTests.NativePhaseAsync(
                    python!,
                    root,
                    "commit",
                    pr,
                    "A",
                    extra: args
                );
                archive.ExitCode.Should().Be(0, archive.Stderr);
                JsonNode
                    .Parse(archive.Stdout)!
                    .AsArray()
                    .Select(file => file!.GetValue<string>())
                    .Should()
                    .Contain("publication_receipts.json");
                var archived = JsonNode.Parse(await File.ReadAllTextAsync(receiptPath))!;
                archived["comments"]!.AsArray().Single()!["content"]!.GetValue<string>().Should().Be(corrected);
            }
            else
            {
                result.ExitCode.Should().NotBe(0);
                result.Stderr.Should().Contain("Publication could not be independently verified.");
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [SkippableFact]
    public async Task Verify_and_commit_read_a_github_receipt_written_with_type_id_and_body()
    {
        // LmDotnetTools #1055: the publisher recorded each comment as type, id and body. The verify phase reads them
        // as the keys they stand for, from a first file holding only aliased entries and a file it continues in, and
        // leaves both as the review wrote them. Commit keeps a landed summary correction in the file holding that
        // summary, in the keys verify reads, and leaves every other entry as written.
        Skip.IfNot(OperatingSystem.IsLinux(), "the sandbox script scans /proc");
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no Python interpreter on PATH");
        const int pr = 17;
        var (root, folder) = await PreparedSlotAsync(pr);
        var head = new string('h', 40);
        var merge = new string('m', 40);
        var approval = $"APPROVE\n\nReviewed commit {head}.";
        var corrected = $"REQUEST_CHANGES\n\nReviewed commit {head}.\n\n- The queue loses work on restart.";
        const string Note = "The retry budget resets on restart.";
        try
        {
            await File.AppendAllTextAsync(
                Path.Combine(root, ".claude/skills/review-setup/scripts/review_github.py"),
                """


                import json
                from pathlib import Path

                def fetch_pr(client, pr):
                    return {'base': {'repo': {'name': 'Nova', 'owner': {'login': 'org'}}},
                            'state': 'closed', 'merged': True, 'closed_at': '2026-01-15T12:00:00Z'}

                def live_state(payload):
                    return {'prId': '17', 'status': 'completed', 'isDraft': False, 'headSha': 'd' * 40, 'mergeSha': None}

                def read_back(self, path):
                    return json.loads(Path('posted.json').read_text())[path]

                GitHubClient.request = read_back
                """
            );
            JsonObject Part(JsonObject entry) =>
                new()
                {
                    ["prId"] = "17",
                    ["headSha"] = head,
                    ["mergeSha"] = merge,
                    ["comments"] = new JsonArray(entry),
                };
            var first = Part(
                new JsonObject
                {
                    ["type"] = "issue_comment",
                    ["id"] = 44,
                    ["kind"] = "reply",
                    ["body"] = Note,
                }
            );
            first["continued_in"] = new JsonArray("publication_receipts-2.json");
            var second = Part(
                new JsonObject
                {
                    ["type"] = "issue_comment",
                    ["id"] = 43,
                    ["kind"] = "summary",
                    ["body"] = approval,
                }
            );
            var firstPath = Path.Combine(folder, "publication_receipts.json");
            var secondPath = Path.Combine(folder, "publication_receipts-2.json");
            await File.WriteAllTextAsync(firstPath, first.ToJsonString());
            await File.WriteAllTextAsync(secondPath, second.ToJsonString());
            await File.WriteAllTextAsync(
                Path.Combine(folder, "publication-summary-correction.json"),
                new JsonObject
                {
                    ["prId"] = "17",
                    ["headSha"] = head,
                    ["commentType"] = "issue_comment",
                    ["commentId"] = 43,
                    ["oldContent"] = approval,
                    ["content"] = corrected,
                }.ToJsonString()
            );
            await File.WriteAllTextAsync(
                Path.Combine(root, "posted.json"),
                new JsonObject
                {
                    ["issues/comments/43"] = new JsonObject
                    {
                        ["id"] = 43,
                        ["issue_url"] = "https://api.github.test/repos/org/Nova/issues/17",
                        ["created_at"] = "2026-01-15T12:00:01Z",
                        ["body"] = corrected,
                    },
                    ["issues/comments/44"] = new JsonObject
                    {
                        ["id"] = 44,
                        ["issue_url"] = "https://api.github.test/repos/org/Nova/issues/17",
                        ["created_at"] = "2026-01-15T11:00:00Z",
                        ["body"] = Note,
                    },
                }.ToJsonString()
            );
            await File.WriteAllTextAsync(
                Path.Combine(folder, "merged-follow-up.json"),
                new JsonObject
                {
                    ["marker"] = $"Reviewd source: PR #{pr}, reviewed head {head}",
                    ["status"] = "denied",
                }.ToJsonString()
            );
            var args = new JsonObject
            {
                ["reviewFinished"] = true,
                ["merge"] = merge,
                ["baselineComments"] = new JsonArray(),
            };

            var result = await ReviewdAutoSlotTests.NativePhaseAsync(python!, root, "verify", pr, "A", extra: args);

            result.ExitCode.Should().Be(0, result.Stderr);
            (await File.ReadAllTextAsync(firstPath)).Should().Be(first.ToJsonString(), "verification is read-only");
            (await File.ReadAllTextAsync(secondPath)).Should().Be(second.ToJsonString(), "verification is read-only");
            var verified = JsonNode.Parse(result.Stdout)!["comments"]!.AsArray();
            verified.Select(comment => comment!["commentId"]!.GetValue<int>()).Should().Equal(44, 43);
            verified.Select(comment => comment!["commentType"]!.GetValue<string>()).Should().AllBe("issue_comment");
            verified[1]!["contentSha256"]!
                .GetValue<string>()
                .Should()
                .Be(
                    Convert
                        .ToHexString(
                            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(corrected))
                        )
                        .ToLowerInvariant()
                );

            var archive = await ReviewdAutoSlotTests.NativePhaseAsync(python!, root, "commit", pr, "A", extra: args);

            archive.ExitCode.Should().Be(0, archive.Stderr);
            (await File.ReadAllTextAsync(firstPath))
                .Should()
                .Be(first.ToJsonString(), "only the file holding the corrected summary is rewritten");
            var kept = JsonNode.Parse(await File.ReadAllTextAsync(secondPath))!;
            JsonNode
                .DeepEquals(
                    kept["comments"]!.AsArray().Single(),
                    new JsonObject
                    {
                        ["commentType"] = "issue_comment",
                        ["commentId"] = 43,
                        ["kind"] = "summary",
                        ["content"] = corrected,
                    }
                )
                .Should()
                .BeTrue(kept.ToJsonString());
            ((string?)kept["headSha"], (string?)kept["mergeSha"]).Should().Be((head, merge));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // A native slot prepared for Nova PR <pr> in slot 2, with an empty review folder. The source checkout reads as
    // the prepared merge, and commit_review reports what it would commit instead of committing.
    private static async Task<(string Root, string Folder)> PreparedSlotAsync(int pr)
    {
        var root = await ReviewdAutoSlotTests.NativeRootAsync();
        var scripts = Path.Combine(root, ".claude/skills/review-setup/scripts");
        // The commit phase also checks the source checkout is at the prepared merge and looks up the review branch.
        await File.AppendAllTextAsync(
            Path.Combine(scripts, "review_common.py"),
            """


            def run_git_read(path, args, check=True):
                return SimpleNamespace(stdout='m' * 40 + '\n', returncode=0)


            read_parent_remote_ref = None
            """
        );
        await File.WriteAllTextAsync(
            Path.Combine(scripts, "review_commit.py"),
            """
            from pathlib import Path


            def commit_review(root, repo, pr, slot, source_sha, expected_branch, push=True):
                folder = Path(root) / f'slots/{slot}/PRs/{repo.lower()}-{pr}'
                return sorted(p.relative_to(folder).as_posix() for p in folder.rglob('*') if p.is_file())
            """
        );
        await File.WriteAllTextAsync(
            Path.Combine(root, "state", "prepared-nova-2.json"),
            new JsonObject
            {
                ["schema"] = 1,
                ["repo"] = "Nova",
                ["slot"] = 2,
                ["pr"] = pr,
                ["merge_sha"] = new string('m', 40),
            }.ToJsonString()
        );
        var folder = Directory.CreateDirectory(Path.Combine(root, "slots", "2", "PRs", $"nova-{pr}")).FullName;
        return (root, folder);
    }
}
