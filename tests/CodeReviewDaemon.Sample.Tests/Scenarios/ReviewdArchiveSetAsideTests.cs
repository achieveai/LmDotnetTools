extern alias Reviewd;

using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
                names = {'set_aside', 'set_aside_unarchivable', 'fitting_name', 'note_name', 'read_note', 'ARCHIVE_FILE_LIMIT'}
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
                names = {'set_aside', 'set_aside_unarchivable', 'fitting_name', 'note_name', 'read_note', 'ARCHIVE_FILE_LIMIT'}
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
    // was there. The note took the first of its names the folder did not hold, so one held by another file or a folder
    // moves it to the next. Without the context or its note, the slot holds no prepared review.
    [InlineData(true, "setup-context.json")]
    [InlineData(true, "setup-context.json.omitted.json:note")]
    [InlineData(true, "setup-context.json.omitted.json:other", "setup-context.json.1.omitted.json:note")]
    [InlineData(true, "setup-context.json.omitted.json/", "setup-context.json.1.omitted.json:note")]
    [InlineData(false)]
    [InlineData(false, "setup-context.json.omitted.json:other", "setup-context.json.1.omitted.json:other")]
    [InlineData(false, "setup-context.json.omitted.json/")]
    public async Task A_resumed_attempt_finds_its_prepared_context_or_the_note_left_for_it(
        bool found,
        params string[] entries
    )
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "the sandbox script scans /proc, so it runs only on Linux");
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no Python interpreter on PATH, so the sandbox script cannot be run");
        var pr = Random.Shared.Next(1_000_000, int.MaxValue);
        var (root, folder) = await PreparedSlotAsync(pr);
        try
        {
            foreach (var entry in entries)
            {
                if (entry.EndsWith('/'))
                {
                    Directory.CreateDirectory(Path.Combine(folder, entry));
                    continue;
                }
                var (name, kind) = entry.Split(':') is [var file, var what] ? (file, what) : (entry, "context");
                var omitted = kind switch
                {
                    "note" => "setup-context.json",
                    "other" => "dump.json",
                    _ => null,
                };
                await File.WriteAllTextAsync(
                    Path.Combine(folder, name),
                    omitted is null ? "{}\n" : $$"""{"omitted": "{{omitted}}", "kind": "large"}""" + "\n"
                );
            }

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

    [SkippableFact]
    public async Task A_resumed_attempt_finds_the_numbered_note_after_the_commit_set_aside_what_held_the_first_name()
    {
        // The commit's own walk reaches an old oversized context while a binary holds its note's first name, so the
        // note takes the next; the walk then sets that binary aside too and the first name is empty again. A folder
        // lists its files in no fixed order, so the walk here is sorted: the order that leaves the gap.
        Skip.IfNot(OperatingSystem.IsLinux(), "the sandbox script scans /proc, so it runs only on Linux");
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no Python interpreter on PATH, so the sandbox script cannot be run");
        var pr = Random.Shared.Next(1_000_000, int.MaxValue);
        var (root, folder) = await PreparedSlotAsync(pr);
        var work = Directory.CreateTempSubdirectory("reviewd-set-aside-").FullName;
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
            await File.WriteAllTextAsync(Path.Combine(folder, "setup-context.json"), new string('c', 2 << 20));
            await File.WriteAllBytesAsync(Path.Combine(folder, "setup-context.json.omitted.json"), [0, 0x68, 0x65]);
            const string harness = """
                import ast, json, os, sys
                from pathlib import Path
                script, folder, quarantine = sys.argv[1], Path(sys.argv[2]), Path(sys.argv[3])
                names = {'set_aside', 'set_aside_unarchivable', 'fitting_name', 'note_name', 'read_note', 'ARCHIVE_FILE_LIMIT'}
                body = [n for n in ast.parse(Path(script).read_text(encoding='utf-8')).body
                        if (isinstance(n, ast.FunctionDef) and n.name in names)
                        or (isinstance(n, ast.Assign) and any(getattr(t, 'id', None) in names for t in n.targets))]
                scope = {}
                exec('import hashlib, json, os, shutil\nfrom pathlib import Path\n', scope)
                exec(compile(ast.Module(body, []), 'sandbox', 'exec'), scope)
                walk = os.walk
                def in_order(top):
                    for current, dirs, files in walk(top):
                        dirs.sort()
                        files.sort()
                        yield current, dirs, files
                os.walk = in_order
                scope['set_aside_unarchivable'](folder, quarantine)
                print(json.dumps(sorted(p.name for p in folder.iterdir())))
                """;
            var start = new ProcessStartInfo(python!) { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { "-c", harness, script, folder, Path.Combine(work, "quarantine") })
                start.ArgumentList.Add(argument);
            using (var process = Process.Start(start)!)
            {
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();
                process.ExitCode.Should().Be(0, await stderr);
                JsonNode
                    .Parse(await stdout)!
                    .AsArray()
                    .Select(node => node!.GetValue<string>())
                    .Should()
                    .Equal(
                        ["setup-context.json.1.omitted.json", "setup-context.json.omitted.json.omitted.json"],
                        "the context's note took the next name, and the binary that held the first was set aside"
                    );
            }

            var (exitCode, stdout2, stderr2) = await ReviewdAutoSlotTests.NativePhaseAsync(
                python!,
                root,
                "inspect-prepared",
                pr,
                "A"
            );

            exitCode.Should().Be(0, stderr2);
            JsonNode.Parse(stdout2)!["mergeSha"]!.GetValue<string>().Should().Be(new string('m', 40));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(work, recursive: true);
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

    [SkippableFact]
    public async Task A_copied_source_tree_is_archived_as_it_is_on_disk_with_names_and_attributes_git_cannot_keep_set_aside()
    {
        // A reviewer's copy of the source kept its .gitattributes, and git stored the files beside it with other line
        // endings, so the commit no longer matched the disk (Blackstone #6022740). A name with a backslash, as .NET
        // writes on Linux, failed the kit's own path check (VGbackend #5948720). A note never takes a name already in
        // use, even by a note naming the same file. A commit stopped between a note and its move leaves the note beside
        // the file, and the retry keeps that note rather than adding a second. The real kit checks the folder here.
        var work = Directory.CreateTempSubdirectory("reviewd-set-aside-").FullName;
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
            const string harness = """
                import ast, json, os, subprocess, sys
                from pathlib import Path
                kit, script, work = sys.argv[1], sys.argv[2], Path(sys.argv[3])
                names = {'set_aside', 'set_aside_unarchivable', 'fitting_name', 'note_name', 'read_note', 'ARCHIVE_FILE_LIMIT'}
                body = [n for n in ast.parse(Path(script).read_text(encoding='utf-8')).body
                        if (isinstance(n, ast.FunctionDef) and n.name in names)
                        or (isinstance(n, ast.Assign) and any(getattr(t, 'id', None) in names for t in n.targets))]
                scope = {}
                exec('import hashlib, json, os, shutil\nfrom pathlib import Path\n', scope)
                exec(compile(ast.Module(body, []), 'sandbox', 'exec'), scope)
                sys.path.insert(0, kit)
                from review_commit import inventory

                def git(*args):
                    return subprocess.run(['git', '-c', 'user.name=t', '-c', 'user.email=t@example.com',
                                           '-c', 'commit.gpgsign=false', '-c', 'core.autocrlf=false',
                                           '-C', str(work / 'outer'), *args],
                                          check=True, capture_output=True, text=True).stdout.strip()

                folder, quarantine = work / 'outer' / 'PRs' / 'x-1', work / 'quarantine'
                copy = folder / 'scratch-head'
                (copy / 'src').mkdir(parents=True)
                (copy / '.gitattributes').write_text('* text=auto\n')
                (copy / 'src' / 'Program.cs').write_bytes(b'class A\r\n{\r\n}\r\n')
                # The names two notes would take are already used: by a note of other contents naming the same file, and
                # by a folder. Both stay as they are.
                (copy / '.gitattributes.omitted.json').write_text('{"omitted": "scratch-head/.gitattributes", "kind": "mine"}\n')
                (copy / 'src' / 'app.dll').write_bytes(b'MZ\x00dll')
                (copy / 'src' / 'app.dll.omitted.json').mkdir()
                (copy / 'src' / 'app.dll.omitted.json' / 'kept.md').write_text('taken\n')
                (copy / 'obj\\project.assets.txt').write_text('{}\n')
                (copy / 'bin\\Debug').mkdir()
                (copy / 'bin\\Debug' / 'out.txt').write_text('out\n')
                (folder / 'notes\tdraft.md').write_text('draft\n')
                (folder / 'notes\\draft.md').write_text('draft\n')
                # Their notes' names without the tab or the backslash are this binary's own note name.
                (folder / 'notes_draft.md').write_bytes(b'\x00draft')
                (folder / 'findings.md').write_text('# findings\n')
                occupants = ['scratch-head/.gitattributes.omitted.json', 'scratch-head/src/app.dll.omitted.json/kept.md']

                def notes():
                    return {p.relative_to(folder).as_posix(): json.loads(p.read_text())['omitted']
                            for p in folder.rglob('*.omitted.json')
                            if p.is_file() and p.relative_to(folder).as_posix() not in occupants}

                # A commit stopped after a note and before its move leaves that note beside the file; the retry keeps it.
                set_aside, asked = scope['set_aside'], []
                def stopped(path, folder, quarantine):
                    asked.append(path)
                    raise OSError('stopped before the move')
                scope['set_aside'] = stopped
                try:
                    scope['set_aside_unarchivable'](folder, quarantine)
                except OSError:
                    pass
                scope['set_aside'] = set_aside
                stop = {'path': asked[0].relative_to(folder).as_posix(), 'there': os.path.lexists(asked[0]),
                        'notes': sorted(notes().values())}
                # The retry finds that note equal to its own and leaves it as it is: rewritten here on one line, the same
                # record in other bytes, it comes through the retry unchanged.
                held = folder / next(iter(notes()))
                held.write_text(json.dumps(json.loads(held.read_text()), separators=(',', ':')))
                stop['bytes'] = held.read_text()
                first = scope['set_aside_unarchivable'](folder, quarantine)
                second = scope['set_aside_unarchivable'](folder, quarantine)
                git('init', '-q', '--initial-branch=main')
                kept = sorted(Path(p).relative_to('PRs/x-1').as_posix() for p in inventory(work / 'outer', 'PRs/x-1'))
                git('add', '--all', '--force', '--', 'PRs/x-1')
                git('commit', '-q', '-m', 'review')

                print(json.dumps({
                    'setAside': sorted(n['omitted'] + ':' + n['kind'] for n in first),
                    'again': len(second),
                    'stop': stop,
                    'held': held.read_text(),
                    'notes': notes(),
                    'taken': [(folder / p).read_text() for p in occupants],
                    'kept': kept,
                    'changed': [p for p in git('ls-files', '-z', '--', 'PRs/x-1').split('\0')
                                if p and git('rev-parse', f'HEAD:{p}') != git('hash-object', '--no-filters', '--', p)],
                    'quarantined': len(list(quarantine.iterdir())),
                }))
                """;
            var (exitCode, stdout, stderr) = await ReviewdPreparedContextTests.RunKitAsync(harness, script, work);

            exitCode.Should().Be(0, stderr);
            var result = JsonNode.Parse(stdout)!.AsObject();
            result["setAside"]!
                .AsArray()
                .Select(node => node!.GetValue<string>())
                .Should()
                .Equal(
                    "notes\tdraft.md:unsafe-name",
                    "notes\\draft.md:unsafe-name",
                    "notes_draft.md:binary",
                    "scratch-head/.gitattributes:git-attributes",
                    "scratch-head/bin\\Debug:unsafe-name",
                    "scratch-head/obj\\project.assets.txt:unsafe-name",
                    "scratch-head/src/app.dll:binary"
                );
            var notes = result["notes"]!
                .AsObject()
                .ToDictionary(note => note.Key, note => note.Value!.GetValue<string>());
            notes
                .Values.Order(StringComparer.Ordinal)
                .Should()
                .Equal(
                    [
                        "notes\tdraft.md",
                        "notes\\draft.md",
                        "notes_draft.md",
                        "scratch-head/.gitattributes",
                        "scratch-head/bin\\Debug",
                        "scratch-head/obj\\project.assets.txt",
                        "scratch-head/src/app.dll",
                    ],
                    "each file set aside keeps one note of its own, a retried commit included; none overwrites another"
                );
            notes["notes_draft.md.omitted.json"].Should().Be("notes_draft.md", "a safe name keeps its usual note name");
            foreach (var unsafeName in new[] { "notes\tdraft.md", "notes\\draft.md" })
            {
                // Both drop to notes_draft.md; the short hash of each one's own path keeps their notes apart.
                var hash = Hex(SHA256.HashData(Encoding.UTF8.GetBytes(unsafeName)))[..8];
                notes[$"notes_draft.md.{hash}.omitted.json"].Should().Be(unsafeName);
            }
            notes["scratch-head/.gitattributes.1.omitted.json"].Should().Be("scratch-head/.gitattributes");
            notes["scratch-head/src/app.dll.1.omitted.json"].Should().Be("scratch-head/src/app.dll");
            result["taken"]!
                .AsArray()
                .Select(node => node!.GetValue<string>())
                .Should()
                .Equal(
                    ["{\"omitted\": \"scratch-head/.gitattributes\", \"kind\": \"mine\"}\n", "taken\n"],
                    "a note takes the next free name and leaves what held its own, byte for byte"
                );
            var stop = result["stop"]!;
            stop["there"]!.GetValue<bool>().Should().BeTrue("a move that did not happen removes nothing");
            stop["notes"]!
                .AsArray()
                .Select(node => node!.GetValue<string>())
                .Should()
                .Equal(
                    [stop["path"]!.GetValue<string>()],
                    "the note is written before the move, so it is already there"
                );
            stop["bytes"]!.GetValue<string>().Should().NotContain("\n", "the note left behind is in other bytes");
            result["held"]!
                .GetValue<string>()
                .Should()
                .Be(
                    stop["bytes"]!.GetValue<string>(),
                    "a retry keeps an equal note as it is and does not write it again"
                );
            result["kept"]!
                .AsArray()
                .Select(node => node!.GetValue<string>())
                .Should()
                .BeEquivalentTo(
                    notes
                        .Keys.Append("findings.md")
                        .Append("scratch-head/src/Program.cs")
                        .Append("scratch-head/.gitattributes.omitted.json")
                        .Append("scratch-head/src/app.dll.omitted.json/kept.md"),
                    "the kit's path check passes: the review's text, the copied source, every note and what held a note's name"
                );
            result["changed"]!.AsArray().Should().BeEmpty("git stores every kept file exactly as it is on disk");
            result["again"]!.GetValue<int>().Should().Be(0, "a retried commit finds nothing more to set aside");
            result["quarantined"]!.GetValue<int>().Should().Be(7, "nothing is deleted, only moved out");
        }
        finally
        {
            RealGitFixture.ForceDelete(work);
        }
    }

    [SkippableFact]
    public async Task A_pipe_or_socket_is_left_behind_when_the_quarantine_is_on_another_disk()
    {
        // The quarantine is under /tmp, another disk from the review folder in the sandbox, so a move there copies.
        // A .NET diagnostics socket in a reviewer's scratch could not be copied and failed every commit of its review
        // (Experimentation #6016739). A nested repository moved out whole can hold git's own socket the same way. A
        // regular file arrives with every byte, and one the copy cannot even look at fails the move, removing nothing.
        Skip.IfNot(OperatingSystem.IsLinux(), "the rule is checked against Linux pipes and sockets, as in the sandbox");
        Skip.IfNot(Directory.Exists("/dev/shm"), "no second disk to hold the quarantine");
        var work = Directory.CreateTempSubdirectory("reviewd-set-aside-").FullName;
        var quarantine = Path.Combine("/dev/shm", $"reviewd-set-aside-{Guid.NewGuid():N}");
        try
        {
            const string harness = """
                import ast, json, os, socket, sys
                from pathlib import Path
                script, work, quarantine = sys.argv[1], Path(sys.argv[2]), Path(sys.argv[3])
                names = {'set_aside', 'set_aside_unarchivable', 'fitting_name', 'note_name', 'read_note', 'ARCHIVE_FILE_LIMIT'}
                body = [n for n in ast.parse(Path(script).read_text(encoding='utf-8')).body
                        if (isinstance(n, ast.FunctionDef) and n.name in names)
                        or (isinstance(n, ast.Assign) and any(getattr(t, 'id', None) in names for t in n.targets))]
                scope = {}
                exec('import hashlib, json, os, shutil\nfrom pathlib import Path\n', scope)
                exec(compile(ast.Module(body, []), 'sandbox', 'exec'), scope)
                if os.stat(work).st_dev == os.stat(quarantine.parent).st_dev:
                    print(json.dumps({'sameDisk': True}))
                    sys.exit(0)
                folder = work / 'PRs' / 'x-1'
                (folder / 'scratch' / 'tmp').mkdir(parents=True)
                (folder / 'findings.md').write_text('# findings\n')
                (folder / 'scratch' / 'core.123').write_bytes(b'\x7fELF\x00core')
                os.mkfifo(folder / 'scratch' / 'tmp' / 'pipe')
                socket.socket(socket.AF_UNIX).bind(str(folder / 'scratch' / 'tmp' / 'dotnet-diagnostic'))
                clone = folder / 'evidence' / 'clone'
                (clone / '.git').mkdir(parents=True)
                (clone / 'README.md').write_text('# a clone of the source\n')
                socket.socket(socket.AF_UNIX).bind(str(clone / '.git' / 'fsmonitor--daemon.ipc'))
                # As the commit phase moves a nested repository out whole, before it sets files aside.
                moved = scope['set_aside'](clone, folder, quarantine)
                first = scope['set_aside_unarchivable'](folder, quarantine)
                result = {
                    'sameDisk': False,
                    'setAside': sorted(n['omitted'] + ':' + n['kind'] for n in first),
                    'notes': {p.relative_to(folder).as_posix(): [json.loads(p.read_text())[key] for key in ('omitted', 'kind')]
                              for p in folder.rglob('*.omitted.json')},
                    'left': sorted(p.relative_to(folder).as_posix() for p in folder.rglob('*')
                                   if not p.is_dir() and not p.name.endswith('.omitted.json')),
                    'clone': sorted(p.relative_to(moved).as_posix() for p in moved.rglob('*')),
                    'bytes': [(quarantine / 'scratch__core.123').read_bytes().hex(), (moved / 'README.md').read_bytes().hex()],
                    'quarantined': sorted(p.name for p in quarantine.iterdir()),
                }
                # A file the copy cannot even look at fails the move, and nothing is removed.
                other = work / 'PRs' / 'x-2'
                (other / 'locked').mkdir(parents=True)
                (other / 'locked' / 'data.bin').write_bytes(b'\x00kept bytes')
                lstat = os.lstat
                def refusing(path, *rest, **options):
                    if os.fspath(path).endswith('data.bin'):
                        raise PermissionError(13, 'Permission denied', os.fspath(path))
                    return lstat(path, *rest, **options)
                os.lstat = refusing
                try:
                    scope['set_aside'](other / 'locked', other, quarantine)
                    result['refused'] = None
                except OSError as error:
                    result['refused'] = type(error).__name__
                finally:
                    os.lstat = lstat
                result['kept'] = (other / 'locked' / 'data.bin').read_bytes().hex()
                print(json.dumps(result))
                """;
            var (exitCode, stdout, stderr) = await ReviewdAutoSlotTests.RunSandboxRuleAsync(harness, work, quarantine);

            exitCode.Should().Be(0, stderr);
            var result = JsonNode.Parse(stdout)!.AsObject();
            Skip.If(result["sameDisk"]!.GetValue<bool>(), "/dev/shm is on the same disk as the temporary folder");
            result["setAside"]!
                .AsArray()
                .Select(node => node!.GetValue<string>())
                .Should()
                .Equal("scratch/core.123:binary", "scratch/tmp/dotnet-diagnostic:special", "scratch/tmp/pipe:special");
            result["notes"]!
                .AsObject()
                .ToDictionary(
                    note => note.Key,
                    note => string.Join(':', note.Value!.AsArray().Select(part => part!.GetValue<string>()))
                )
                .Should()
                .BeEquivalentTo(
                    new Dictionary<string, string>
                    {
                        ["scratch/core.123.omitted.json"] = "scratch/core.123:binary",
                        ["scratch/tmp/dotnet-diagnostic.omitted.json"] = "scratch/tmp/dotnet-diagnostic:special",
                        ["scratch/tmp/pipe.omitted.json"] = "scratch/tmp/pipe:special",
                    },
                    "each note is on disk where its file was, naming it and its kind"
                );
            result["left"]!.AsArray().Select(node => node!.GetValue<string>()).Should().Equal("findings.md");
            result["clone"]!
                .AsArray()
                .Select(node => node!.GetValue<string>())
                .Should()
                .Equal([".git", "README.md"], "the clone's files move across; git's socket holds nothing to copy");
            result["bytes"]!
                .AsArray()
                .Select(node => node!.GetValue<string>())
                .Should()
                .Equal(
                    [Hex("\u007fELF\0core"u8), Hex("# a clone of the source\n"u8)],
                    "a file copied to the other disk keeps every byte"
                );
            result["quarantined"]!
                .AsArray()
                .Select(node => node!.GetValue<string>())
                .Should()
                .Equal(["evidence__clone", "scratch__core.123"], "data moves across; a pipe or socket is left out");
            (result["refused"]?.GetValue<string>())
                .Should()
                .NotBeNullOrEmpty("a file the copy cannot look at fails the move");
            result["kept"]!
                .GetValue<string>()
                .Should()
                .Be(Hex("\0kept bytes"u8), "a failed move removes nothing, so the file is still where it was");
        }
        finally
        {
            RealGitFixture.ForceDelete(work);
            if (Directory.Exists(quarantine))
                RealGitFixture.ForceDelete(quarantine);
        }
    }

    [SkippableFact]
    [SupportedOSPlatform("linux")] // The Linux skip below is what enforces this; CA1416 cannot read it.
    public async Task The_commit_sets_aside_exact_copies_of_the_source_and_keeps_what_the_review_wrote()
    {
        // A reviewer's copy of the source tree made the archive push too big for the gateway's egress proxy, which
        // refuses a request body over 10 MiB: every push of VGui #6087531 (34 MB, 202 of its 204 MiB copies) failed. A
        // file is a copy only when the reviewed head or the target keeps its exact bytes, so an edited copy, or one a
        // checkout gave other line endings, is the review's own, and so is one only a save ref keeps: that ref can go,
        // and the bytes with it. The real commit phase runs against a real source repository.
        Skip.IfNot(OperatingSystem.IsLinux(), "the sandbox script scans /proc, so it runs only on Linux");
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no Python interpreter on PATH, so the sandbox script cannot be run");
        var pr = Random.Shared.Next(1_000_000, int.MaxValue);
        var (root, folder) = await PreparedSlotAsync(pr);
        var quarantine = "";
        try
        {
            byte[] program = "class A\n{\n}\n"u8.ToArray();
            byte[] logo = [0x89, 0x50, 0x4E, 0x47, 0x00, 0x01];
            byte[] attributes = "*.png binary\n"u8.ToArray();
            byte[] feature = "class F\n{\n}\n"u8.ToArray();
            var (source, head) = await SourceRepositoryAsync(
                root,
                new()
                {
                    ["src/Program.cs"] = program,
                    ["assets/logo.png"] = logo,
                    ["src/Empty.cs"] = [],
                    [".gitattributes"] = attributes,
                },
                new() { ["src/Feature.cs"] = feature },
                new() { ["src/Temp.cs"] = "class T\n{\n}\n"u8.ToArray() }
            );
            quarantine = $"/tmp/review-quarantine/nova-{pr}-{head[..8]}";
            await File.WriteAllTextAsync(Path.Combine(folder, "findings.md"), "# findings\n");
            WriteBytes(folder, "scratch/head/src/Program.cs", program);
            WriteBytes(folder, "scratch/head/assets/logo.png", logo);
            WriteBytes(folder, "scratch/head/src/Empty.cs", []);
            WriteBytes(folder, "scratch/head/src/Feature.cs", feature);
            WriteBytes(folder, "scratch/head/.gitattributes", attributes);
            WriteBytes(folder, "scratch/preserved/Temp.cs", "class T\n{\n}\n"u8.ToArray());
            WriteBytes(folder, "scratch/edited/Program.cs", "class A\n{\n    int x;\n}\n"u8.ToArray());
            WriteBytes(folder, "scratch/crlf/Program.cs", "class A\r\n{\r\n}\r\n"u8.ToArray());
            WriteBytes(folder, "scratch/locked/Program.cs", program);
            File.SetUnixFileMode(Path.Combine(folder, "scratch/locked"), Locked);
            // An earlier try that stopped after it moved one copy left the list naming that copy.
            var earlier = Encoding.UTF8.GetBytes(
                new JsonObject
                {
                    ["kind"] = "source-copies",
                    ["files"] = new JsonObject { ["scratch/moved/Program.cs"] = new string('b', 40) },
                }.ToJsonString()
            );
            WriteBytes(folder, "source-copies.omitted.json", earlier);

            var (exitCode, stdout, stderr) = await ReviewdAutoSlotTests.NativePhaseAsync(
                python!,
                root,
                "commit",
                pr,
                "A",
                extra: new JsonObject { ["head"] = head }
            );

            exitCode.Should().Be(0, stderr);
            JsonNode
                .Parse(stdout)!
                .AsArray()
                .Select(node => node!.GetValue<string>())
                .Should()
                .Equal(
                    [
                        "findings.md",
                        "scratch/crlf/Program.cs",
                        "scratch/edited/Program.cs",
                        "scratch/head/.gitattributes.omitted.json",
                        "scratch/head/src/Empty.cs",
                        "scratch/locked/Program.cs",
                        "scratch/preserved/Temp.cs",
                        "source-copies-2.omitted.json",
                        "source-copies.omitted.json",
                    ],
                    "the commit keeps what the review wrote, an empty file, a copy it cannot move and one only a save "
                        + "ref keeps, notes the attributes, and adds the copies it moved to the list"
                );
            File.ReadAllBytes(Path.Combine(folder, "source-copies.omitted.json"))
                .Should()
                .Equal(earlier, "a list file is never rewritten, so a commit stopped anywhere keeps what it named");
            JsonNode.Parse(
                await File.ReadAllTextAsync(Path.Combine(folder, "scratch/head/.gitattributes.omitted.json"))
            )!["kind"]!
                .GetValue<string>()
                .Should()
                .Be("git-attributes", "a copied .gitattributes is set aside by its own rule, not as a copy");
            var list = JsonNode.Parse(
                await File.ReadAllTextAsync(Path.Combine(folder, "source-copies-2.omitted.json"))
            )!;
            list["kind"]!.GetValue<string>().Should().Be("source-copies");
            list["commits"]!
                .AsArray()
                .Select(node => node!.GetValue<string>())
                .Should()
                .Equal([await GitAsync(source, "rev-parse", "HEAD^1"), head], "the target tip and the reviewed head");
            JsonNode
                .DeepEquals(
                    list["files"],
                    new JsonObject
                    {
                        ["scratch/head/assets/logo.png"] = await GitAsync(source, "rev-parse", "HEAD:assets/logo.png"),
                        ["scratch/head/src/Feature.cs"] = await GitAsync(source, "rev-parse", "HEAD:src/Feature.cs"),
                        ["scratch/head/src/Program.cs"] = await GitAsync(source, "rev-parse", "HEAD:src/Program.cs"),
                    }
                )
                .Should()
                .BeTrue($"the list names the blob that gives each copy back, a binary copy too: {list["files"]}");
            File.ReadAllBytes(Path.Combine(quarantine, "scratch__head__src__Program.cs"))
                .Should()
                .Equal(program, "the copy is moved out, not deleted");
            stderr
                .Should()
                .Contain(
                    $"Set aside 3 copies of source files ({program.Length + logo.Length + feature.Length} bytes)",
                    "one line, not one a file"
                )
                .And.Contain("listed in source-copies*.omitted.json");
        }
        finally
        {
            var locked = Path.Combine(folder, "scratch/locked");
            if (Directory.Exists(locked))
                File.SetUnixFileMode(locked, Locked | UnixFileMode.UserWrite);
            RealGitFixture.ForceDelete(root);
            if (Directory.Exists(quarantine))
                RealGitFixture.ForceDelete(quarantine);
        }
    }

    [SkippableFact]
    public async Task A_replayed_commit_adds_to_the_list_of_copies_and_never_rewrites_a_list_or_a_name_the_review_holds()
    {
        // A commit can stop anywhere, and the gateway can replay it. An earlier try that stopped after it listed a copy
        // left both, under the same commits; the retry moves the copy and adds only what the list lacks, in a new file.
        // A list name the review itself holds stays the review's and is never taken for a copy, even when the source
        // keeps its bytes. Two commits of one slot at once, with the kit's own locks, change nothing before they hold the slot:
        // each copy is moved and listed once, one commit completes, and the other completes too or gives up on the
        // slot. Each looks up its review branch while it holds the slot, where no other commit can be taking one. A
        // later replay finds the copies gone and adds nothing.
        Skip.IfNot(OperatingSystem.IsLinux(), "the sandbox script scans /proc, so it runs only on Linux");
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no Python interpreter on PATH, so the sandbox script cannot be run");
        var pr = Random.Shared.Next(1_000_000, int.MaxValue);
        var (root, folder) = await PreparedSlotAsync(pr);
        var quarantine = "";
        Process? holder = null;
        try
        {
            byte[] program = "class A\n{\n}\n"u8.ToArray();
            byte[] logo = [0x89, 0x50, 0x4E, 0x47, 0x00, 0x01];
            byte[] reviewsFile = "a file of the review's\n"u8.ToArray();
            var (source, head) = await SourceRepositoryAsync(
                root,
                new() { ["src/Program.cs"] = program, ["assets/logo.png"] = logo },
                new() { ["docs/note.txt"] = reviewsFile },
                new() { ["src/Temp.cs"] = "class T\n{\n}\n"u8.ToArray() }
            );
            var earlier = Encoding.UTF8.GetBytes(
                new JsonObject
                {
                    ["kind"] = "source-copies",
                    ["commits"] = new JsonArray(await GitAsync(source, "rev-parse", "HEAD^1"), head),
                    ["files"] = new JsonObject { ["scratch/head/src/Program.cs"] = BlobId(program) },
                }.ToJsonString()
            );
            quarantine = $"/tmp/review-quarantine/nova-{pr}-{head[..8]}";
            await File.WriteAllTextAsync(Path.Combine(folder, "findings.md"), "# findings\n");
            WriteBytes(folder, "scratch/head/src/Program.cs", program);
            WriteBytes(folder, "scratch/head/assets/logo.png", logo);
            WriteBytes(folder, "source-copies.omitted.json", earlier);
            WriteBytes(folder, "source-copies-2.omitted.json/findings.md", "# a folder of the review's\n"u8.ToArray());
            WriteBytes(folder, "source-copies-3.omitted.json", reviewsFile);
            var before = Listing(folder);
            string[] kept =
            [
                "findings.md",
                "source-copies-2.omitted.json/findings.md",
                "source-copies-3.omitted.json",
                "source-copies-4.omitted.json",
                "source-copies.omitted.json",
            ];
            var extra = new JsonObject { ["head"] = head };
            holder = await HoldSlotAsync(python!, root);

            var overlapping = new[]
            {
                ReviewdAutoSlotTests.NativePhaseAsync(python!, root, "commit", pr, "A", extra: extra),
                ReviewdAutoSlotTests.NativePhaseAsync(python!, root, "commit", pr, "A", extra: extra),
            };
            await WaitForAsync(
                () => WaitingOn(Path.Combine(root, "state", "slot-locks", "nova-2.lock"), holder.Id) == 2,
                "both commits wait for the slot"
            );
            Listing(folder).Should().Equal(before, "neither commit changes the folder before it holds the slot");
            holder.StandardInput.Close();
            var results = await Task.WhenAll(overlapping);
            var replay = await ReviewdAutoSlotTests.NativePhaseAsync(python!, root, "commit", pr, "A", extra: extra);

            results
                .Should()
                .Contain(result => result.ExitCode == 0, string.Join("\n---\n", results.Select(r => r.Stderr)));
            foreach (var result in results)
            {
                if (result.ExitCode == 0)
                    JsonNode
                        .Parse(result.Stdout)!
                        .AsArray()
                        .Select(node => node!.GetValue<string>())
                        .Should()
                        .Equal(
                            kept,
                            "the copies move out; the review's names stay and the list takes the next free one"
                        );
                else
                    result
                        .Stderr.Should()
                        .Contain("Timed out waiting for nova slot 2", "the other commit held the slot");
            }
            File.ReadAllBytes(Path.Combine(folder, "source-copies.omitted.json"))
                .Should()
                .Equal(earlier, "the earlier list is never rewritten");
            File.ReadAllBytes(Path.Combine(folder, "source-copies-2.omitted.json", "findings.md"))
                .Should()
                .Equal("# a folder of the review's\n"u8.ToArray());
            File.ReadAllBytes(Path.Combine(folder, "source-copies-3.omitted.json"))
                .Should()
                .Equal(reviewsFile, "a list name is never taken for a copy, though the head keeps its bytes");
            JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "source-copies-4.omitted.json")))!["files"]!
                .AsObject()
                .Select(entry => entry.Key)
                .Should()
                .Equal(["scratch/head/assets/logo.png"], "each copy is listed once: the earlier list names the other");
            File.ReadAllBytes(Path.Combine(quarantine, "scratch__head__src__Program.cs")).Should().Equal(program);
            File.ReadAllBytes(Path.Combine(quarantine, "scratch__head__assets__logo.png")).Should().Equal(logo);
            replay.ExitCode.Should().Be(0, replay.Stderr);
            JsonNode
                .Parse(replay.Stdout)!
                .AsArray()
                .Select(node => node!.GetValue<string>())
                .Should()
                .Equal(kept, "a replay finds the copies gone and lists nothing again");
            File.ReadAllLines(Path.Combine(root, "state", "branch-lookups.txt"))
                .Should()
                .Equal(["held", "held", "held"], "each commit looks up its branch while it holds the slot");
        }
        finally
        {
            if (holder is { HasExited: false })
                holder.Kill();
            holder?.Dispose();
            RealGitFixture.ForceDelete(root);
            if (Directory.Exists(quarantine))
                RealGitFixture.ForceDelete(quarantine);
        }
    }

    [SkippableFact]
    public async Task An_earlier_list_the_archive_sets_aside_as_binary_has_its_entries_listed_again_in_a_readable_one()
    {
        // A list rewritten in UTF-16 still reads as JSON, but the archive sets it aside as binary, so every copy it
        // names would drop out of the archive with it. Its entries go in new lists beside the new copies, kept as
        // path and blob pairs under its own commits: a pair the new copies' list names under other commits is listed
        // again, a new copy where a listed one was, or two lists naming one path, keep both blobs, and no file names
        // a path twice. A retry adds nothing.
        Skip.IfNot(OperatingSystem.IsLinux(), "the sandbox script scans /proc, so it runs only on Linux");
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no Python interpreter on PATH, so the sandbox script cannot be run");
        var pr = Random.Shared.Next(1_000_000, int.MaxValue);
        var (root, folder) = await PreparedSlotAsync(pr);
        var quarantine = "";
        try
        {
            byte[] program = "class A\n{\n}\n"u8.ToArray();
            byte[] logo = [0x89, 0x50, 0x4E, 0x47, 0x00, 0x01];
            var (_, head) = await SourceRepositoryAsync(
                root,
                new() { ["src/Program.cs"] = program, ["assets/logo.png"] = logo },
                new() { ["src/Feature.cs"] = "class F\n{\n}\n"u8.ToArray() },
                new() { ["src/Temp.cs"] = "class T\n{\n}\n"u8.ToArray() }
            );
            quarantine = $"/tmp/review-quarantine/nova-{pr}-{head[..8]}";
            await File.WriteAllTextAsync(Path.Combine(folder, "findings.md"), "# findings\n");
            WriteBytes(folder, "scratch/head/src/Program.cs", program);
            WriteBytes(folder, "scratch/head/assets/logo.png", logo);
            // An earlier round's tries listed the first copy, an earlier blob at its path, and two blobs of a moved
            // path, then both lists were rewritten in UTF-16.
            string earlierProgram = new('c', 40),
                moved = new('b', 40),
                movedAgain = new('d', 40),
                earlierHead = new('a', 40);
            WriteBytes(
                folder,
                "source-copies.omitted.json",
                Encoding.Unicode.GetBytes(
                    new JsonObject
                    {
                        ["kind"] = "source-copies",
                        ["commits"] = new JsonArray(earlierHead),
                        ["files"] = new JsonObject
                        {
                            ["scratch/head/src/Program.cs"] = BlobId(program),
                            ["scratch/moved/Old.cs"] = moved,
                        },
                    }.ToJsonString()
                )
            );
            WriteBytes(
                folder,
                "source-copies-2.omitted.json",
                Encoding.Unicode.GetBytes(
                    new JsonObject
                    {
                        ["kind"] = "source-copies",
                        ["commits"] = new JsonArray(earlierHead),
                        ["files"] = new JsonObject
                        {
                            ["scratch/head/src/Program.cs"] = earlierProgram,
                            ["scratch/moved/Old.cs"] = movedAgain,
                        },
                    }.ToJsonString()
                )
            );
            var extra = new JsonObject { ["head"] = head };

            var first = await ReviewdAutoSlotTests.NativePhaseAsync(python!, root, "commit", pr, "A", extra: extra);
            var retry = await ReviewdAutoSlotTests.NativePhaseAsync(python!, root, "commit", pr, "A", extra: extra);

            string[] kept =
            [
                "findings.md",
                "source-copies-2.omitted.json.omitted.json",
                "source-copies-3.omitted.json",
                "source-copies-4.omitted.json",
                "source-copies-5.omitted.json",
                "source-copies-6.omitted.json",
                "source-copies.omitted.json.omitted.json",
            ];
            first.ExitCode.Should().Be(0, first.Stderr);
            JsonNode
                .Parse(first.Stdout)!
                .AsArray()
                .Select(node => node!.GetValue<string>())
                .Should()
                .Equal(
                    kept,
                    "both UTF-16 lists are set aside as binary with a note, and readable lists take their place"
                );
            JsonNode List(int number) =>
                JsonNode.Parse(File.ReadAllText(Path.Combine(folder, $"source-copies-{number}.omitted.json")))!;
            JsonNode
                .DeepEquals(
                    List(3)["files"],
                    new JsonObject
                    {
                        ["scratch/head/assets/logo.png"] = BlobId(logo),
                        ["scratch/head/src/Program.cs"] = BlobId(program),
                    }
                )
                .Should()
                .BeTrue("the new copies are listed under the commits that keep them");
            List(3)["commits"]!.AsArray().Select(node => node!.GetValue<string>()).Should().Contain(head);
            JsonNode
                .DeepEquals(List(4)["files"], new JsonObject { ["scratch/head/src/Program.cs"] = earlierProgram })
                .Should()
                .BeTrue("an earlier blob at a path a new copy took is kept");
            JsonNode
                .DeepEquals(
                    List(5)["files"],
                    new JsonObject
                    {
                        ["scratch/head/src/Program.cs"] = BlobId(program),
                        ["scratch/moved/Old.cs"] = moved,
                    }
                )
                .Should()
                .BeTrue("a pair the new copies' list names under other commits is listed under its own too");
            JsonNode
                .DeepEquals(List(6)["files"], new JsonObject { ["scratch/moved/Old.cs"] = movedAgain })
                .Should()
                .BeTrue("the second blob of one path goes in another file");
            foreach (var number in new[] { 4, 5, 6 })
                List(number)["commits"]!
                    .AsArray()
                    .Select(node => node!.GetValue<string>())
                    .Should()
                    .Equal([earlierHead], "the UTF-16 lists' entries stay under their commits");
            retry.ExitCode.Should().Be(0, retry.Stderr);
            JsonNode
                .Parse(retry.Stdout)!
                .AsArray()
                .Select(node => node!.GetValue<string>())
                .Should()
                .Equal(kept, "a retry finds every entry listed and adds nothing");
        }
        finally
        {
            RealGitFixture.ForceDelete(root);
            if (Directory.Exists(quarantine))
                RealGitFixture.ForceDelete(quarantine);
        }
    }

    [SkippableFact]
    public async Task A_list_file_that_fails_to_read_or_write_stops_the_commit_before_anything_moves()
    {
        // The new copies and an earlier binary list's entries go in two new list files. When the earlier list cannot
        // be read (a disk error), or the second new one cannot be written (a full disk), the commit stops before
        // anything moves: the copies and the earlier list stay, and the retry writes the rest.
        Skip.IfNot(OperatingSystem.IsLinux(), "the sandbox script scans /proc, so it runs only on Linux");
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no Python interpreter on PATH, so the sandbox script cannot be run");
        var pr = Random.Shared.Next(1_000_000, int.MaxValue);
        var (root, folder) = await PreparedSlotAsync(pr);
        var quarantine = "";
        try
        {
            byte[] program = "class A\n{\n}\n"u8.ToArray();
            byte[] logo = [0x89, 0x50, 0x4E, 0x47, 0x00, 0x01];
            var (_, head) = await SourceRepositoryAsync(
                root,
                new() { ["src/Program.cs"] = program, ["assets/logo.png"] = logo },
                new() { ["src/Feature.cs"] = "class F\n{\n}\n"u8.ToArray() },
                new() { ["src/Temp.cs"] = "class T\n{\n}\n"u8.ToArray() }
            );
            quarantine = $"/tmp/review-quarantine/nova-{pr}-{head[..8]}";
            await File.WriteAllTextAsync(Path.Combine(folder, "findings.md"), "# findings\n");
            WriteBytes(folder, "scratch/head/src/Program.cs", program);
            WriteBytes(folder, "scratch/head/assets/logo.png", logo);
            var earlier = Encoding.Unicode.GetBytes(
                new JsonObject
                {
                    ["kind"] = "source-copies",
                    ["files"] = new JsonObject { ["scratch/moved/Old.cs"] = new string('b', 40) },
                }.ToJsonString()
            );
            WriteBytes(folder, "source-copies.omitted.json", earlier);
            var before = Listing(folder);
            var extra = new JsonObject { ["head"] = head };
            var failRead = Path.Combine(root, "state", "fail-read");
            await File.WriteAllTextAsync(failRead, "source-copies.omitted.json");

            var unread = await ReviewdAutoSlotTests.NativePhaseAsync(python!, root, "commit", pr, "A", extra: extra);

            unread.ExitCode.Should().NotBe(0);
            unread
                .Stderr.Should()
                .Contain("Could not read or write the list of source copies")
                .And.Contain("Input/output error")
                .And.Contain("nothing was moved");
            Listing(folder).Should().Equal(before, "an earlier list that cannot be read is not skipped");
            File.ReadAllBytes(Path.Combine(folder, "source-copies.omitted.json")).Should().Equal(earlier);
            Directory.Exists(quarantine).Should().BeFalse("nothing was set aside");

            File.Delete(failRead);
            var failWrite = Path.Combine(root, "state", "fail-write");
            await File.WriteAllTextAsync(failWrite, "source-copies-3.omitted.json");
            var failed = await ReviewdAutoSlotTests.NativePhaseAsync(python!, root, "commit", pr, "A", extra: extra);

            failed.ExitCode.Should().NotBe(0);
            failed
                .Stderr.Should()
                .Contain("Could not read or write the list of source copies")
                .And.Contain("nothing was moved");
            Listing(folder)
                .Should()
                .Equal(
                    before.Append("source-copies-2.omitted.json").Order(StringComparer.Ordinal),
                    "the first new list is written; no copy and not the earlier list moves"
                );
            File.ReadAllBytes(Path.Combine(folder, "source-copies.omitted.json")).Should().Equal(earlier);
            Directory.Exists(quarantine).Should().BeFalse("nothing was set aside");
            var firstList = File.ReadAllBytes(Path.Combine(folder, "source-copies-2.omitted.json"));

            File.Delete(failWrite);
            var retry = await ReviewdAutoSlotTests.NativePhaseAsync(python!, root, "commit", pr, "A", extra: extra);

            retry.ExitCode.Should().Be(0, retry.Stderr);
            JsonNode
                .Parse(retry.Stdout)!
                .AsArray()
                .Select(node => node!.GetValue<string>())
                .Should()
                .Equal(
                    [
                        "findings.md",
                        "source-copies-2.omitted.json",
                        "source-copies-3.omitted.json",
                        "source-copies.omitted.json.omitted.json",
                    ],
                    "the retry lists the earlier list's entry, then sets that list aside"
                );
            File.ReadAllBytes(Path.Combine(folder, "source-copies-2.omitted.json")).Should().Equal(firstList);
            JsonNode
                .DeepEquals(
                    JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "source-copies-3.omitted.json")))!["files"],
                    new JsonObject { ["scratch/moved/Old.cs"] = new string('b', 40) }
                )
                .Should()
                .BeTrue();
            File.ReadAllBytes(Path.Combine(quarantine, "scratch__head__src__Program.cs")).Should().Equal(program);
        }
        finally
        {
            RealGitFixture.ForceDelete(root);
            if (Directory.Exists(quarantine))
                RealGitFixture.ForceDelete(quarantine);
        }
    }

    [SkippableFact]
    public async Task An_earlier_list_over_the_limit_or_binary_is_listed_again_when_no_copy_is_left_to_list()
    {
        // A retry can find every copy already moved. An earlier list the archive sets aside, as binary or as over the
        // file limit, still has its entries listed again, each under the limit and under that list's own commits. When
        // such a list cannot be read, the commit stops with it as it is, and the retry lists its entries once.
        Skip.IfNot(OperatingSystem.IsLinux(), "the sandbox script scans /proc, so it runs only on Linux");
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no Python interpreter on PATH, so the sandbox script cannot be run");
        var pr = Random.Shared.Next(1_000_000, int.MaxValue);
        var (root, folder) = await PreparedSlotAsync(pr);
        var quarantine = "";
        try
        {
            var (_, head) = await SourceRepositoryAsync(
                root,
                new() { ["src/Program.cs"] = "class A\n{\n}\n"u8.ToArray() },
                new() { ["src/Feature.cs"] = "class F\n{\n}\n"u8.ToArray() },
                new() { ["src/Temp.cs"] = "class T\n{\n}\n"u8.ToArray() }
            );
            quarantine = $"/tmp/review-quarantine/nova-{pr}-{head[..8]}";
            await File.WriteAllTextAsync(Path.Combine(folder, "findings.md"), "# findings\n");
            var binary = new JsonObject { ["scratch/moved/Old.cs"] = new string('b', 40) };
            var utf16 = Encoding.Unicode.GetBytes(
                new JsonObject { ["kind"] = "source-copies", ["files"] = binary.DeepClone() }.ToJsonString()
            );
            WriteBytes(folder, "source-copies.omitted.json", utf16);
            var large = new JsonObject();
            for (var n = 0; n < 16_000; n++)
                large[$"scratch/moved/many/{n:00000}.cs"] = n.ToString("x40");
            var earlierCommit = new string('e', 40);
            await File.WriteAllTextAsync(
                Path.Combine(folder, "source-copies-2.omitted.json"),
                new JsonObject
                {
                    ["kind"] = "source-copies",
                    ["commits"] = new JsonArray(earlierCommit),
                    ["files"] = large.DeepClone(),
                }.ToJsonString()
            );
            new FileInfo(Path.Combine(folder, "source-copies-2.omitted.json"))
                .Length.Should()
                .BeGreaterThan(1024 * 1024, "the earlier list is over the archive's file limit");
            var extra = new JsonObject { ["head"] = head };
            var before = Listing(folder);
            var failRead = Path.Combine(root, "state", "fail-read");
            await File.WriteAllTextAsync(failRead, "source-copies.omitted.json");

            var unread = await ReviewdAutoSlotTests.NativePhaseAsync(python!, root, "commit", pr, "A", extra: extra);

            unread.ExitCode.Should().NotBe(0);
            unread
                .Stderr.Should()
                .Contain("Could not read or write the list of source copies")
                .And.Contain("nothing was moved");
            Listing(folder).Should().Equal(before, "a list that cannot be read stops the commit with no copy to list");
            File.ReadAllBytes(Path.Combine(folder, "source-copies.omitted.json")).Should().Equal(utf16);
            Directory.Exists(quarantine).Should().BeFalse("nothing was set aside");

            File.Delete(failRead);
            var first = await ReviewdAutoSlotTests.NativePhaseAsync(python!, root, "commit", pr, "A", extra: extra);
            var retry = await ReviewdAutoSlotTests.NativePhaseAsync(python!, root, "commit", pr, "A", extra: extra);

            string[] kept =
            [
                "findings.md",
                "source-copies-2.omitted.json.omitted.json",
                "source-copies-3.omitted.json",
                "source-copies-4.omitted.json",
                "source-copies-5.omitted.json",
                "source-copies.omitted.json.omitted.json",
            ];
            first.ExitCode.Should().Be(0, first.Stderr);
            JsonNode
                .Parse(first.Stdout)!
                .AsArray()
                .Select(node => node!.GetValue<string>())
                .Should()
                .Equal(kept, "both earlier lists are set aside with a note, and readable lists take their place");
            JsonNode List(int number) =>
                JsonNode.Parse(File.ReadAllText(Path.Combine(folder, $"source-copies-{number}.omitted.json")))!;
            var relisted = new JsonObject();
            foreach (var number in new[] { 3, 4 })
            {
                new FileInfo(Path.Combine(folder, $"source-copies-{number}.omitted.json"))
                    .Length.Should()
                    .BeLessThanOrEqualTo(1024 * 1024, "each new list stays under the limit");
                List(number)["commits"]!
                    .AsArray()
                    .Select(node => node!.GetValue<string>())
                    .Should()
                    .Equal(earlierCommit);
                foreach (var (path, blob) in List(number)["files"]!.AsObject())
                    relisted.Add(path, blob!.DeepClone());
            }
            JsonNode
                .DeepEquals(relisted, large)
                .Should()
                .BeTrue("every entry of the list over the limit is listed again");
            JsonNode.DeepEquals(List(5)["files"], binary).Should().BeTrue("the binary list's entry is listed again");
            List(5)["commits"]!.AsArray().Should().BeEmpty("the binary list named no commits");
            retry.ExitCode.Should().Be(0, retry.Stderr);
            JsonNode
                .Parse(retry.Stdout)!
                .AsArray()
                .Select(node => node!.GetValue<string>())
                .Should()
                .Equal(kept, "a retry finds every entry listed and adds nothing");
        }
        finally
        {
            RealGitFixture.ForceDelete(root);
            if (Directory.Exists(quarantine))
                RealGitFixture.ForceDelete(quarantine);
        }
    }

    [SkippableFact]
    public async Task A_list_write_stopped_between_two_new_files_loses_no_entry_and_the_retry_lists_each_copy_once()
    {
        // The list grows a file at a time, each under the archive's file limit, and no list file is rewritten. A commit
        // stopped after the first of two new files keeps the earlier list and that file as they are; the retry adds the
        // rest, once each.
        var work = Directory.CreateTempSubdirectory("reviewd-copy-list-").FullName;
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
            const string harness = """
                import ast, json, os, re, sys, tempfile
                from pathlib import Path
                script, folder = sys.argv[2], Path(sys.argv[3])
                names = {'list_source_copies', 'replace_file', 'SOURCE_COPIES', 'STAGING_PREFIX', 'LIST_READ_LIMIT'}
                body = [n for n in ast.parse(Path(script).read_text(encoding='utf-8')).body
                        if (isinstance(n, ast.FunctionDef) and n.name in names)
                        or (isinstance(n, ast.Assign) and any(getattr(t, 'id', None) in names for t in n.targets))]
                scope = {'json': json, 'os': os, 're': re, 'tempfile': tempfile, 'Path': Path, 'ARCHIVE_FILE_LIMIT': 2048}
                exec(compile(ast.Module(body, []), 'sandbox', 'exec'), scope)
                copies = {f'scratch/head/src/File{n:02}.cs': f'{n:040x}' for n in range(24)}
                commits = ['a' * 40, 'c' * 40]
                earlier = json.dumps({'kind': 'source-copies', 'files': {'scratch/moved/Old.cs': 'b' * 40}})
                (folder / 'source-copies.omitted.json').write_text(earlier)

                def files():
                    return {p.name: p.read_bytes() for p in sorted(folder.iterdir())}

                replace, written = scope['replace_file'], []
                def stops_after_one(folder, name, text):
                    if written:
                        raise OSError('stopped between two new list files')
                    replace(folder, name, text)
                    written.append(name)
                scope['replace_file'] = stops_after_one
                try:
                    scope['list_source_copies'](folder, copies, commits)
                except OSError:
                    pass
                stopped = files()
                scope['replace_file'] = replace
                again = scope['list_source_copies'](folder, copies, commits)
                entries = [(p.name, path) for p in sorted(folder.iterdir())
                           for path in json.loads(p.read_text())['files']]
                print(json.dumps({
                    'stopped': sorted(stopped),
                    'earlierKept': files()['source-copies.omitted.json'] == earlier.encode(),
                    'stoppedKept': all(files()[name] == data for name, data in stopped.items()),
                    'again': again,
                    'entries': sorted(path for _, path in entries),
                    'largest': max(len(data) for data in files().values()),
                }))
                """;
            var folder = Directory.CreateDirectory(Path.Combine(work, "folder")).FullName;

            var (exitCode, stdout, stderr) = await ReviewdPreparedContextTests.RunKitAsync(harness, script, folder);

            exitCode.Should().Be(0, stderr);
            var result = JsonNode.Parse(stdout)!;
            result["stopped"]!
                .AsArray()
                .Select(node => node!.GetValue<string>())
                .Should()
                .Equal(["source-copies-2.omitted.json", "source-copies.omitted.json"], "the stop came after one file");
            result["earlierKept"]!.GetValue<bool>().Should().BeTrue("the earlier list is never rewritten");
            result["stoppedKept"]!.GetValue<bool>().Should().BeTrue("the retry rewrites nothing the stopped try wrote");
            result["again"]!
                .AsArray()
                .Select(node => node!.GetValue<string>())
                .Should()
                .Equal(
                    ["source-copies-3.omitted.json", "source-copies-4.omitted.json"],
                    "the retry adds the rest in new files"
                );
            result["entries"]!
                .AsArray()
                .Select(node => node!.GetValue<string>())
                .Should()
                .Equal(
                    Enumerable
                        .Range(0, 24)
                        .Select(n => $"scratch/head/src/File{n:00}.cs")
                        .Prepend("scratch/moved/Old.cs")
                        .Order(StringComparer.Ordinal),
                    "every entry is on disk, once"
                );
            result["largest"]!.GetValue<int>().Should().BeLessThanOrEqualTo(2048, "each file stays under the limit");
        }
        finally
        {
            RealGitFixture.ForceDelete(work);
        }
    }

    // A test's read-only tree, as a reviewer's pytest run leaves one.
    private const UnixFileMode Locked = UnixFileMode.UserRead | UnixFileMode.UserExecute;

    [SkippableFact]
    public async Task A_source_that_is_no_repository_sets_nothing_aside_though_the_review_repository_holds_the_bytes()
    {
        // With no repository of its own at the source path, git would look up into the review repository, which holds
        // what earlier rounds archived, and take the review's own file for a copy of the source. The look fails
        // instead, and the commit goes on with every file, as before.
        Skip.IfNot(OperatingSystem.IsLinux(), "the sandbox script scans /proc, so it runs only on Linux");
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no Python interpreter on PATH, so the sandbox script cannot be run");
        var pr = Random.Shared.Next(1_000_000, int.MaxValue);
        var (root, folder) = await PreparedSlotAsync(pr);
        var quarantine = $"/tmp/review-quarantine/nova-{pr}-hhhhhhhh";
        try
        {
            var outer = Path.Combine(root, "slots", "2");
            Directory.CreateDirectory(Path.Combine(outer, "src", "Nova"));
            WriteBytes(outer, "PRs/nova-1/findings.md", "# findings\n"u8.ToArray());
            await GitAsync(outer, "init", "-q");
            await GitAsync(outer, "add", "PRs/nova-1");
            await GitAsync(outer, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "round 1");
            await File.WriteAllTextAsync(Path.Combine(folder, "findings.md"), "# findings\n");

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
                .Equal(["findings.md"], "the review's own file is never taken for a copy of the source");
            stderr.Should().Contain("Could not look for copies of the source");
        }
        finally
        {
            RealGitFixture.ForceDelete(root);
            if (Directory.Exists(quarantine))
                RealGitFixture.ForceDelete(quarantine);
        }
    }

    // The files in folder, by path relative to it.
    private static string[] Listing(string folder) =>
        [
            .. Directory
                .EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(folder, path))
                .Order(StringComparer.Ordinal),
        ];

    // The id git gives a file with these bytes.
    private static string BlobId(byte[] bytes) =>
        Hex(SHA1.HashData([.. Encoding.ASCII.GetBytes($"blob {bytes.Length}\0"), .. bytes]));

    // Another same-slot operation, as a replayed commit is: a process holding the kit's compatibility and slot locks
    // for Nova slot 2 under root's state until its standard input closes.
    private static async Task<Process> HoldSlotAsync(string python, string root)
    {
        const string holder = """
            import importlib.util, sys
            from pathlib import Path
            spec = importlib.util.spec_from_file_location('kit_common', sys.argv[1])
            kit = importlib.util.module_from_spec(spec)
            sys.modules['kit_common'] = kit
            spec.loader.exec_module(kit)
            state = type('State', (), {'directory': Path(sys.argv[2])})()
            with kit.lock_session(5), kit.ReviewState.lock(state, shared=True, phase='holder'):
                with kit.ReviewState.slot_lock(state, 'nova', 2, phase='holder'):
                    print('held', flush=True)
                    sys.stdin.read()
            """;
        var start = new ProcessStartInfo(python)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (
            var argument in new[]
            {
                "-I",
                "-c",
                holder,
                ReviewdCommittedCleanupTests.KitReviewCommon(),
                Path.Combine(root, "state"),
            }
        )
            start.ArgumentList.Add(argument);
        var process = Process.Start(start)!;
        // Its error output ends only when it exits, so it is read only when the holder has failed.
        if (await process.StandardOutput.ReadLineAsync() is not "held")
            throw new InvalidOperationException(await process.StandardError.ReadToEndAsync());
        return process;
    }

    // How many processes other than owner have the lock file open, as one waiting for that lock has.
    private static int WaitingOn(string lockFile, int owner)
    {
        var count = 0;
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), out var pid) || pid == owner)
                continue;
            try
            {
                if (
                    Directory
                        .EnumerateFileSystemEntries(Path.Combine(directory, "fd"))
                        .Any(fd => new FileInfo(fd).LinkTarget == lockFile)
                )
                    count++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return count;
    }

    private static async Task WaitForAsync(Func<bool> condition, string what)
    {
        for (var waited = Stopwatch.StartNew(); !condition(); await Task.Delay(50))
            waited.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30), $"{what} within 30 s");
    }

    private static void WriteBytes(string directory, string relative, byte[] bytes)
    {
        var path = Path.Combine(directory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    private static async Task<string> GitAsync(string directory, params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        process.ExitCode.Should().Be(0, error);
        return (await output).Trim();
    }

    private static string Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    // A source checkout as a slot prepares it: HEAD is the merge of the reviewed head into the target, and a save ref
    // keeps a commit neither of them has. The sandbox reads the returned head as the PR's live head.
    private static async Task<(string Source, string Head)> SourceRepositoryAsync(
        string root,
        Dictionary<string, byte[]> target,
        Dictionary<string, byte[]> head,
        Dictionary<string, byte[]> saved
    )
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "slots", "2", "src", "Nova")).FullName;
        await GitAsync(source, "init", "-q");
        var tip = await CommitAsync(source, "target", target);
        var reviewed = await CommitAsync(source, "head", head);
        await GitAsync(source, "checkout", "-q", "--detach", tip);
        await CommitAsync(source, "saved", saved);
        await GitAsync(source, "update-ref", "refs/reviewd/preserved/nova/2", "HEAD");
        await GitAsync(source, "checkout", "-q", "--detach", tip);
        await GitAsync(
            source,
            "-c",
            "user.name=t",
            "-c",
            "user.email=t@t",
            "merge",
            "-q",
            "--no-ff",
            "-m",
            "m",
            reviewed
        );
        await File.AppendAllTextAsync(
            Path.Combine(root, ".claude/skills/review-setup/scripts/review_github.py"),
            $$"""


            def live_state(payload):
                return {'prId': '8', 'status': 'active', 'isDraft': False, 'createdAt': None, 'headSha': '{{reviewed}}',
                        'mergeSha': 'm' * 40}
            """
        );
        return (source, reviewed);
    }

    private static async Task<string> CommitAsync(string source, string message, Dictionary<string, byte[]> files)
    {
        foreach (var (relative, bytes) in files)
            WriteBytes(source, relative, bytes);
        await GitAsync(source, "add", "-A");
        await GitAsync(source, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", message);
        return await GitAsync(source, "rev-parse", "HEAD");
    }

    // A native slot prepared for Nova PR <pr> in slot 2, with an empty review folder. The source checkout reads as
    // the prepared merge, the locks are the kit's own, and commit_review takes them as the kit's does, then reports
    // what it would commit instead of committing.
    private static async Task<(string Root, string Folder)> PreparedSlotAsync(int pr)
    {
        var root = await ReviewdAutoSlotTests.NativeRootAsync();
        var scripts = Path.Combine(root, ".claude/skills/review-setup/scripts");
        var kit = JsonSerializer.Serialize(ReviewdCommittedCleanupTests.KitReviewCommon());
        // The commit phase also checks the source checkout is at the prepared merge and looks up the review branch.
        await File.AppendAllTextAsync(
            Path.Combine(scripts, "review_common.py"),
            $$"""


            def run_git_read(path, args, check=True):
                if args[:1] == ['symbolic-ref']:
                    # The commit looks up the slot's branch: note whether it holds the slot then.
                    held = any(e['kind'] == 'slot' and e['scope'] == 'slot 2' for e in _kit._HELD_LOCKS.get())
                    with open(_state / 'branch-lookups.txt', 'a') as log:
                        log.write('held\n' if held else 'free\n')
                return SimpleNamespace(stdout='m' * 40 + '\n', returncode=0)


            read_parent_remote_ref = None


            # A test names a file in state/fail-write to make its write fail, as a full disk would.
            import os as _os
            from pathlib import Path as _Path
            _state = _Path(__file__).resolve().parents[4] / 'state'
            if (_state / 'fail-write').exists():
                _replace, _failing = _os.replace, (_state / 'fail-write').read_text().strip()

                def _replace_unless_failing(source, target, *args, **kwargs):
                    if _os.path.basename(target) == _failing:
                        raise OSError(28, 'No space left on device', str(target))
                    return _replace(source, target, *args, **kwargs)

                _os.replace = _replace_unless_failing


            # And a file in state/fail-read to make reading it fail, as a disk error would.
            if (_state / 'fail-read').exists():
                _read_bytes, _unreadable = _Path.read_bytes, (_state / 'fail-read').read_text().strip()

                def _read_bytes_unless_failing(self):
                    if self.name == _unreadable:
                        raise OSError(5, 'Input/output error', str(self))
                    return _read_bytes(self)

                _Path.read_bytes = _read_bytes_unless_failing


            # The installed kit's own locks: real flocks under state/, one wait budget, and its lock order.
            import importlib.util as _util, sys as _sys
            _spec = _util.spec_from_file_location('kit_common', {{kit}})
            _kit = _util.module_from_spec(_spec)
            _sys.modules['kit_common'] = _kit
            _spec.loader.exec_module(_kit)
            ReviewState.lock, ReviewState.slot_lock = _kit.ReviewState.lock, _kit.ReviewState.slot_lock
            lock_session = _kit.lock_session
            """
        );
        await File.WriteAllTextAsync(
            Path.Combine(scripts, "review_commit.py"),
            """
            from pathlib import Path
            from review_common import ReviewState, lock_session


            # Takes the locks the kit's commit_review takes, in its order and with its budget, then reports the files it
            # would commit.
            def commit_review(root, repo, pr, slot, source_sha, expected_branch, push=True):
                state = ReviewState(root, read_only=True)
                with lock_session(0), state.lock(shared=True, phase='review-commit'):
                    with state.slot_lock('nova', slot, phase='review-commit'):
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
