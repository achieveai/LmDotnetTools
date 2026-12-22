extern alias Reviewd;

using System.Diagnostics;
using System.Text.Json.Nodes;
using CodeReviewDaemon.Sample.Agents;
using CodeReviewDaemon.Sample.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Reviewd::Reviewd.Sample;

namespace CodeReviewDaemon.Sample.Tests.Scenarios;

/// <summary>
///     judge close: the compose rules (pure) and the two sandbox phases against a throwaway origin and store clone.
/// </summary>
public sealed class ReviewdJudgeCloseTests
{
    private const string SourcePr = "ado/azure-devops/o365exchange/weve_da/nova/5776213";

    internal static JsonObject Lesson(
        string? id,
        string? policy,
        string target,
        string body = "The fact.\nWhy.",
        string op = "update"
    ) =>
        new()
        {
            ["op"] = op,
            ["target"] = target,
            ["title"] = $"Title {id}",
            ["tags"] = new JsonArray("nova", "scope"),
            ["scope"] = "system",
            ["body"] = body,
            ["evidence"] = new JsonArray("a.cs:1"),
            ["sourcePr"] = SourcePr,
            ["lessonId"] = id,
            ["writePolicy"] = policy,
        };

    private static JsonObject Miss(
        string? key,
        string category,
        string? policy = "count-only",
        string change = "Do the check."
    ) =>
        new()
        {
            ["key"] = key,
            ["category"] = category,
            ["change"] = change,
            ["evidence"] = new JsonArray("thread 1/2", "b.cs:3"),
            ["writePolicy"] = policy,
        };

    private static JsonObject Judgment(JsonObject[] knowledge, JsonObject[] improvements) =>
        new() { ["knowledge"] = new JsonArray([.. knowledge]), ["improvements"] = new JsonArray([.. improvements]) };

    private static int PrLines(string text) =>
        text.Split('\n').Count(line => line.StartsWith("- Nova !5776213 · ", StringComparison.Ordinal));

    [Fact]
    public void Close_compose_writes_each_file_once_with_one_ledger_line_per_miss_C4()
    {
        const string Ledger = "Improvements/nova/process.md";
        var existing =
            "# Nova review process ledger\n\n- Nova !1 · process-repo · old · evidence: e · key process-repo/x/old · count-only · 2026-10-01\n";
        var judgment = Judgment(
            [Lesson("nova-5776213-counted", "count-only", "KnowledgeBase/system/a.md")],
            [
                Miss("process-repo/x/one", "process-repo"),
                Miss("process-repo/x/two", "process-repo"),
                Miss("process-repo/x/three", "process-repo"),
                Miss("process-generic/x/four", "process-generic"),
            ]
        );

        var plan = JudgeClose.Compose(
            judgment,
            "Nova",
            "5776213",
            "2026-10-22",
            path => path == Ledger ? existing : null
        );

        plan.Writes.Keys.Should().Equal("Improvements/nova/process.md", "Improvements/process-generic.md");
        plan.Writes[Ledger].Should().StartWith(existing, "close only appends");
        PrLines(plan.Writes[Ledger]).Should().Be(4, "3 repo misses and 1 count-only lesson, each one line");
        PrLines(plan.Writes["Improvements/process-generic.md"]).Should().Be(1);
        plan.NotFiled.Should().BeEmpty();

        // The same misses again (a rerun on a main that already has them) add nothing.
        var again = JudgeClose.Compose(
            judgment,
            "Nova",
            "5776213",
            "2026-10-23",
            path => plan.Writes.GetValueOrDefault(path)
        );
        again.Writes.Should().BeEmpty();
    }

    [Fact]
    public void Close_compose_appends_each_lesson_once_and_creates_a_missing_target()
    {
        var onMain = new Dictionary<string, string>
        {
            ["KnowledgeBase/system/existing.md"] =
                "---\ntitle: Existing\ntags: [a, b]\nscope: system\nsourcePrs: [\"ado/x/1\"]\nupdated: 2026-01-01\n---\n\nOld body.\n",
            ["KnowledgeBase/system/filed.md"] =
                "---\ntitle: Filed\ntags: [a]\nscope: system\nsourcePrs: [\"ado/x/1\"]\nupdated: 2026-01-01\n---\n\nOld.\n\n"
                + "<!-- judge-lesson nova-5776213-filed -->\n### Filed\n\nx\n\nSeen in: Nova !5776213\n",
        };
        var judgment = Judgment(
            [
                Lesson("nova-5776213-a", "write-now", "KnowledgeBase/system/existing.md", op: "create"),
                Lesson("nova-5776213-b", "write-now", "KnowledgeBase/system/existing.md"),
                Lesson("nova-5776213-c", "write-now", "KnowledgeBase/system/new-entry.md"),
                Lesson("nova-5776213-filed", "write-now", "KnowledgeBase/system/filed.md"),
                Lesson("nova-5776213-a", "write-now", "KnowledgeBase/system/existing.md"),
            ],
            []
        );

        var plan = JudgeClose.Compose(judgment, "Nova", "5776213", "2026-10-22", onMain.GetValueOrDefault);

        plan.Writes.Keys.Should()
            .Equal(
                ["KnowledgeBase/_toc.md", "KnowledgeBase/system/existing.md", "KnowledgeBase/system/new-entry.md"],
                "main has no index, and close never starts one"
            );
        var appended = plan.Writes["KnowledgeBase/system/existing.md"];
        var meta = KnowledgeIndex.ParseFrontmatter("system/existing.md", appended)!;
        meta.Title.Should().Be("Existing");
        meta.SourcePrs.Should().Equal("ado/x/1", SourcePr);
        meta.Updated.Should().Be("2026-10-22");
        appended.Should().Contain("Old body.");
        appended
            .Split("<!-- judge-lesson nova-5776213-a -->")
            .Should()
            .HaveCount(2, "lesson a is appended exactly once");
        appended
            .IndexOf("nova-5776213-a", StringComparison.Ordinal)
            .Should()
            .BeLessThan(appended.IndexOf("nova-5776213-b", StringComparison.Ordinal));
        appended.Split("Seen in: Nova !5776213").Should().HaveCount(3);
        KnowledgeIndex
            .ParseFrontmatter("system/existing.md", appended)!
            .SourcePrs.Should()
            .Equal(["ado/x/1", SourcePr], "an entry of provider refs keeps them");
        var created = KnowledgeIndex.ParseFrontmatter(
            "system/new-entry.md",
            plan.Writes["KnowledgeBase/system/new-entry.md"]
        )!;
        created.Scope.Should().Be("Nova", "a new entry in a store without an index is scoped to its repo");
        created.SourcePrs.Should().Equal(["5776213"], "a new entry in a store without an index lists the PR number");
        plan.Writes["KnowledgeBase/system/new-entry.md"].Should().Contain("<!-- judge-lesson nova-5776213-c -->");
        plan.NotFiled.Should()
            .HaveCount(2)
            .And.OnlyContain(reason => reason.Contains("already", StringComparison.Ordinal));
        plan.FirstLines.Should().Contain("nova-5776213-c: The fact.");
    }

    // 21 of the 22 stores list their curated entries in _toc.md alone (no _index.jsonl). Close files lessons there as
    // entries and toc links; an index of close's entries only would hide the curated ones from an index reader.
    [Fact]
    public void Close_compose_files_lessons_into_a_knowledge_base_without_an_index_and_starts_none()
    {
        var onMain = new Dictionary<string, string>
        {
            ["KnowledgeBase/architecture/cmm-contracts.md"] =
                "---\ntitle: CMM Contracts\ntags: [ideascmm, contracts]\nscope: IDEASCMM\nsourcePrs: [5433880, 5461963]\n"
                + "updated: 2026-10-16\n---\n\n# CMM Contracts\n\nCurated text.\n",
            ["KnowledgeBase/_toc.md"] =
                "# Knowledge Base\n\nCurated observations.\n\n## architecture\n\n- [CMM Contracts](architecture/cmm-contracts.md)\n",
        };
        var judgment = Judgment(
            [
                Lesson("ideascmm-5819746-a", "write-now", "KnowledgeBase/architecture/cmm-contracts.md"),
                Lesson("ideascmm-5819746-b", "write-now", "KnowledgeBase/architecture/new-entry.md", op: "create"),
            ],
            []
        );

        var plan = JudgeClose.Compose(judgment, "IDEASCMM", "5819746", "2026-10-28", onMain.GetValueOrDefault);

        plan.Writes.Keys.Should()
            .Equal(
                "KnowledgeBase/_toc.md",
                "KnowledgeBase/architecture/cmm-contracts.md",
                "KnowledgeBase/architecture/new-entry.md"
            );
        plan.NotFiled.Should().BeEmpty();
        var appended = plan.Writes["KnowledgeBase/architecture/cmm-contracts.md"];
        appended.Should().Contain("Curated text.").And.Contain("<!-- judge-lesson ideascmm-5819746-a -->");
        KnowledgeIndex.ParseFrontmatter("architecture/cmm-contracts.md", appended)!.Scope.Should().Be("IDEASCMM");
        appended.Should().Contain("\nsourcePrs: [5433880, 5461963, 5819746]\n", "the entry keeps its plain PR numbers");
        plan.Writes["KnowledgeBase/architecture/new-entry.md"]
            .Should()
            .Contain(
                "\nscope: IDEASCMM\nsourcePrs: [5819746]\n",
                "a curated entry is scoped to its repo and lists PR numbers"
            );
        plan.Writes["KnowledgeBase/_toc.md"]
            .Should()
            .Be(
                onMain["KnowledgeBase/_toc.md"] + "- [Title ideascmm-5819746-b](architecture/new-entry.md)\n",
                "a new entry gets its link; the curated lines stay"
            );
    }

    // A lesson body can quote front matter. Only the entry's own sourcePrs line changes style, and an entry with no
    // source PRs yet takes its store's style.
    [Fact]
    public void Close_compose_restyles_only_the_entry_sourcePrs_line()
    {
        const string Example = "```yaml\nsourcePrs: [\"123\"]\n```";
        static string Entry(string sourcePrs) =>
            $"---\ntitle: E\ntags: [a]\nscope: system\nsourcePrs: {sourcePrs}\nupdated: 2026-01-01\n---\n\nOld.\n";
        var onMain = new Dictionary<string, string>
        {
            ["KnowledgeBase/system/refs.md"] = Entry("[\"ado/x/1\"]"),
            ["KnowledgeBase/system/numbers.md"] = Entry("[5433880]"),
            ["KnowledgeBase/system/none.md"] = Entry("[]"),
            ["KnowledgeBase/_index.jsonl"] = "{\"file\":\"system/none.md\",\"title\":\"E\"}\n",
        };
        var judgment = Judgment(
            [
                Lesson("nova-5776213-r", "write-now", "KnowledgeBase/system/refs.md", body: Example),
                Lesson("nova-5776213-n", "write-now", "KnowledgeBase/system/numbers.md", body: Example),
                Lesson("nova-5776213-e", "write-now", "KnowledgeBase/system/none.md", body: Example),
            ],
            []
        );

        var plan = JudgeClose.Compose(judgment, "Nova", "5776213", "2026-10-28", onMain.GetValueOrDefault);

        plan.Writes["KnowledgeBase/system/refs.md"]
            .Should()
            .Contain($"\nsourcePrs: [\"ado/x/1\", \"{SourcePr}\"]\n")
            .And.Contain(Example, "a body example keeps its quotes");
        plan.Writes["KnowledgeBase/system/numbers.md"]
            .Should()
            .Contain("\nsourcePrs: [5433880, 5776213]\n")
            .And.Contain(Example, "a body example keeps its quotes");
        plan.Writes["KnowledgeBase/system/none.md"]
            .Should()
            .Contain($"\nsourcePrs: [\"{SourcePr}\"]\n", "an entry with no source PRs takes its store's style");
    }

    [Fact]
    public void Close_compose_changes_only_the_listing_lines_of_the_entries_it_wrote()
    {
        // Main's listings are curated, not regenerator output: an unsorted index and a toc with its own preamble.
        var onMain = new Dictionary<string, string>
        {
            ["KnowledgeBase/system/existing.md"] =
                "---\ntitle: Existing\ntags: [a]\nscope: system\nsourcePrs: [\"ado/x/1\"]\nupdated: 2026-01-01\n---\n\nOld.\n",
            ["KnowledgeBase/_index.jsonl"] =
                "{\"title\":\"Zeta\", \"file\":\"system/zeta.md\",\"extra\":1}\n"
                + "{\"file\":\"system/existing.md\",\"title\":\"Existing\",\"sourcePrs\":[\"ado/x/1\"]}\n",
            ["KnowledgeBase/_toc.md"] =
                "# Knowledge Base\n\nCurated preamble.\n\n## developers\n\n- [Dev](developers/d.md)\n\n## system\n\n- [Existing](system/existing.md)\n- [Zeta](system/zeta.md)\n",
        };
        var judgment = Judgment(
            [
                Lesson("nova-5776213-a", "write-now", "KnowledgeBase/system/existing.md"),
                Lesson("nova-5776213-c", "write-now", "KnowledgeBase/system/new-entry.md"),
                Lesson("nova-5776213-t", "write-now", "KnowledgeBase/testing/new-scope.md"),
            ],
            []
        );

        var plan = JudgeClose.Compose(judgment, "Nova", "5776213", "2026-10-22", onMain.GetValueOrDefault);

        var index = KnowledgeIndex.ParseIndex(plan.Writes["KnowledgeBase/_index.jsonl"]);
        index
            .Select(e => e.File)
            .Should()
            .Equal("system/zeta.md", "system/existing.md", "system/new-entry.md", "testing/new-scope.md");
        index[1].SourcePrs.Should().Equal("ado/x/1", SourcePr);
        index[2].SourcePrs.Should().Equal([SourcePr], "a new entry in a store with an index lists the provider ref");
        KnowledgeIndex
            .ParseFrontmatter("system/new-entry.md", plan.Writes["KnowledgeBase/system/new-entry.md"])!
            .Scope.Should()
            .Be("system", "a store with an index scopes an entry by its directory");
        plan.Writes["KnowledgeBase/_index.jsonl"]
            .Split('\n')[0]
            .Should()
            .Be(onMain["KnowledgeBase/_index.jsonl"].Split('\n')[0], "a line close did not write stays byte-identical");
        plan.Writes["KnowledgeBase/_toc.md"]
            .Should()
            .Be(
                "# Knowledge Base\n\nCurated preamble.\n\n## developers\n\n- [Dev](developers/d.md)\n\n## system\n\n- [Existing](system/existing.md)\n"
                    + "- [Zeta](system/zeta.md)\n- [Title nova-5776213-c](system/new-entry.md)\n\n## testing\n\n- [Title nova-5776213-t](testing/new-scope.md)\n"
            );
    }

    [Fact]
    public void Close_compose_does_not_file_malformed_or_marker_bearing_items_C5_C12()
    {
        var judgment = Judgment(
            [
                Lesson("nova-5776213-fm", "write-now", "KnowledgeBase/system/a.md", body: "---\ntitle: x\n---\nbody"),
                Lesson(
                    "nova-5776213-spoof",
                    "write-now",
                    "KnowledgeBase/system/a.md",
                    body: "x <!-- judge-lesson other --> y"
                ),
                Lesson(
                    "nova-5776213-close",
                    "write-now",
                    "KnowledgeBase/system/a.md",
                    body: "<!-- reviewd-close judgment=1 -->"
                ),
                Lesson("nova-5776213-nopolicy", null, "KnowledgeBase/system/a.md"),
                Lesson("nova-5776213-up", "write-now", "KnowledgeBase/../a.md"),
                Lesson("nova-5776213-dev", "write-now", "KnowledgeBase/developers/a.md"),
                Lesson("nova-5776213-case", "write-now", "KnowledgeBase/system/Bad_Name.md"),
                Lesson(null, "write-now", "KnowledgeBase/system/a.md"),
            ],
            [Miss(null, "process-repo"), Miss("process-repo/x/nopolicy", "process-repo", policy: null)]
        );

        var plan = JudgeClose.Compose(judgment, "Nova", "5776213", "2026-10-22", _ => null);

        plan.Writes.Should().BeEmpty();
        plan.NotFiled.Should().HaveCount(10);
        plan.NotFiled.Should()
            .Contain(reason =>
                reason.StartsWith("nova-5776213-fm:", StringComparison.Ordinal)
                && reason.Contains("front matter", StringComparison.Ordinal)
            );
        plan.NotFiled.Should()
            .Contain(reason =>
                reason.StartsWith("nova-5776213-spoof:", StringComparison.Ordinal)
                && reason.Contains("marker", StringComparison.Ordinal)
            );
        plan.NotFiled.Should()
            .Contain(reason =>
                reason.StartsWith("nova-5776213-nopolicy:", StringComparison.Ordinal)
                && reason.Contains("writePolicy", StringComparison.Ordinal)
            );
        plan.NotFiled.Should()
            .Contain(reason =>
                reason.StartsWith("nova-5776213-dev:", StringComparison.Ordinal)
                && reason.Contains("target", StringComparison.Ordinal)
            );
    }

    // Main's KnowledgeBase/ folders as the two live stores hold them: a repo's folder in its own case or lowercase, and
    // MCQdbDEV beside mcqdbdev, which collide in a Windows checkout.
    private static readonly string[] CaseScopes =
    [
        "LmDotnetTools",
        "MCQdbDEV",
        "agentworkbench",
        "developers",
        "mcqdbdev",
        "system",
    ];

    // The judge names a scope in its repo's own case (AgentWorkBench, MCQdbDEV). Close files it into main's folder of
    // exactly that name, else main's folder of that name in another case (the slug one of case variants), and a scope
    // main lacks lowercased.
    [Theory]
    [InlineData("KnowledgeBase/AgentWorkBench/new.md", "KnowledgeBase/agentworkbench/new.md")]
    [InlineData("KnowledgeBase/lmdotnettools/new.md", "KnowledgeBase/LmDotnetTools/new.md")]
    [InlineData("KnowledgeBase/LmDotnetTools/new.md", "KnowledgeBase/LmDotnetTools/new.md")]
    [InlineData("KnowledgeBase/MCQdbDEV/new.md", "KnowledgeBase/MCQdbDEV/new.md")]
    [InlineData("KnowledgeBase/mcqdbdev/new.md", "KnowledgeBase/mcqdbdev/new.md")]
    [InlineData("KnowledgeBase/McqDbDev/new.md", "KnowledgeBase/mcqdbdev/new.md")]
    [InlineData("KnowledgeBase/NewRepo/new.md", "KnowledgeBase/newrepo/new.md")]
    [InlineData("KnowledgeBase/developers/new.md", null)]
    [InlineData("KnowledgeBase/Developers/new.md", null)]
    [InlineData("KnowledgeBase/DEVELOPERS/new.md", null)]
    [InlineData("KnowledgeBase/New_Repo/new.md", null)]
    [InlineData("KnowledgeBase/../new.md", null)]
    [InlineData("KnowledgeBase/AgentWorkBench/x/new.md", null)]
    [InlineData("KnowledgeBase/AgentWorkBench/New.md", null)]
    [InlineData("KnowledgeBase/AgentWorkBench/new.txt", null)]
    public void Close_compose_files_a_scope_into_mains_folder_of_that_name_whatever_its_case(
        string target,
        string? filed
    )
    {
        var judgment = Judgment([Lesson("nova-5776213-case", "write-now", target, op: "create")], []);

        var plan = JudgeClose.Compose(
            judgment,
            "Nova",
            "5776213",
            "2026-12-16",
            _ => null,
            knowledgeScopes: CaseScopes
        );

        if (filed is null)
        {
            plan.Writes.Should().BeEmpty();
            plan.NotFiled.Should().Equal($"nova-5776213-case: bad target {target}");
            return;
        }
        plan.NotFiled.Should().BeEmpty();
        plan.Writes.Keys.Should().BeEquivalentTo(["KnowledgeBase/_toc.md", filed]);
        plan.Writes["KnowledgeBase/_toc.md"]
            .Should()
            .Contain($"## {filed.Split('/')[1]}\n\n- [Title nova-5776213-case]({filed["KnowledgeBase/".Length..]})");
    }

    // An update names main's entry in the judge's case: it appends to the entry, never creates a second one beside it.
    [Fact]
    public void Close_compose_appends_an_update_named_in_another_case_to_mains_entry()
    {
        const string Entry = "KnowledgeBase/agentworkbench/runner-cwd.md";
        var onMain = new Dictionary<string, string>
        {
            [Entry] =
                "---\ntitle: Runner cwd\ntags: [awb]\nscope: AgentWorkBench\nsourcePrs: [12]\nupdated: 2026-01-01\n---\n\nOld body.\n",
        };
        var judgment = Judgment(
            [Lesson("agentworkbench-77-cwd", "write-now", "KnowledgeBase/AgentWorkBench/runner-cwd.md")],
            []
        );

        var plan = JudgeClose.Compose(
            judgment,
            "AgentWorkBench",
            "77",
            "2026-12-16",
            onMain.GetValueOrDefault,
            knowledgeScopes: CaseScopes
        );

        plan.NotFiled.Should().BeEmpty();
        plan.Writes.Keys.Should().Equal([Entry], "an appended entry keeps its toc link");
        plan.Writes[Entry]
            .Should()
            .StartWith("---\ntitle: Runner cwd\n")
            .And.Contain("\nsourcePrs: [12, 77]\n")
            .And.Contain("Old body.")
            .And.Contain("<!-- judge-lesson agentworkbench-77-cwd -->");
        plan.Added.Should().ContainSingle().Which.Text.Should().EndWith($"appended {Entry}");
    }

    // Main holds MCQdbDEV beside mcqdbdev. An update naming MCQdbDEV/runner-cwd.md exactly appends to that entry, with
    // or without a lowercase entry of the same name, which stays as it is.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Close_compose_appends_an_exact_update_to_the_folder_it_names_beside_a_case_variant(bool lowercaseTwin)
    {
        const string Upper = "KnowledgeBase/MCQdbDEV/runner-cwd.md";
        const string Lower = "KnowledgeBase/mcqdbdev/runner-cwd.md";
        static string Entry(string body) =>
            $"---\ntitle: Runner cwd\ntags: [mcq]\nscope: MCQdbDEV\nsourcePrs: [12]\nupdated: 2026-01-01\n---\n\n{body}\n";
        var onMain = new Dictionary<string, string> { [Upper] = Entry("Upper body.") };
        if (lowercaseTwin)
            onMain[Lower] = Entry("Lower body.");
        var judgment = Judgment([Lesson("mcqdbdev-77-cwd", "write-now", Upper)], []);

        var plan = JudgeClose.Compose(
            judgment,
            "MCQdbDEV",
            "77",
            "2026-12-16",
            onMain.GetValueOrDefault,
            knowledgeScopes: CaseScopes
        );

        plan.NotFiled.Should().BeEmpty();
        plan.Writes.Keys.Should().Equal([Upper], "the entry it names exists, so nothing else is created or listed");
        plan.Writes[Upper]
            .Should()
            .Contain("Upper body.")
            .And.NotContain("Lower body.")
            .And.Contain("<!-- judge-lesson mcqdbdev-77-cwd -->");
    }

    private static JsonObject Habit(string kind, string plain = "Closed the null-check thread with no reply.") =>
        new()
        {
            ["kind"] = kind,
            ["plain"] = plain,
            ["threadIds"] = new JsonArray(11, 12),
            ["evidence"] = "Thread 11 closed on day 2, no reply, no change.",
            ["howToAvoid"] = "Reply or fix before closing a thread.",
        };

    [Fact]
    public void Close_compose_files_each_developer_habit_once_in_the_authors_learnings()
    {
        var judgment = Judgment([], []);
        judgment["developerBehaviors"] = new JsonArray(
            Habit("closed-without-reply"),
            Habit("merged-before-confirmed", "Merged before the bot checked the fix."),
            Habit("graded-badly"),
            Habit("question-unanswered", " ")
        );
        var path =
            $"DeveloperLearnings/{CodeReviewDaemon.Sample.Agents.DeveloperLearnings.DeveloperIdentity.SlugifyAuthor("jane.doe@contoso.com")}/review-behaviors.md";

        var plan = JudgeClose.Compose(judgment, "Nova", "5776213", "2026-10-28", _ => null, "jane.doe@contoso.com");

        plan.Writes.Keys.Should().Equal(path);
        var text = plan.Writes[path];
        text.Should().StartWith("# Review habits: jane.doe@contoso.com\n");
        text.Split('\n')
            .Should()
            .ContainInOrder(
                "<!-- judge-habit nova-5776213-closed-without-reply -->",
                "### Closed a review comment with no reply or fix (Nova !5776213, 2026-10-28)",
                "Closed the null-check thread with no reply.",
                "- Evidence: Thread 11 closed on day 2, no reply, no change. (threads 11, 12)",
                "- Avoid it: Reply or fix before closing a thread.",
                "<!-- judge-habit nova-5776213-merged-before-confirmed -->",
                "### Merged before the review confirmed the fixes (Nova !5776213, 2026-10-28)"
            );
        plan.NotFiled.Should()
            .BeEquivalentTo(
                "developer habit graded-badly: unknown kind graded-badly",
                "developer habit question-unanswered: no plain sentence"
            );
        plan.Added.Select(a => a.Text).Should().HaveCount(2).And.AllSatisfy(l => l.Should().EndWith(" · " + path));

        // A rerun on a main that already has them adds nothing; another PR's habit appends below them.
        var again = JudgeClose.Compose(
            judgment,
            "Nova",
            "5776213",
            "2026-10-29",
            p => plan.Writes.GetValueOrDefault(p),
            "jane.doe@contoso.com"
        );
        var next = JudgeClose.Compose(
            judgment,
            "Nova",
            "5776214",
            "2026-10-29",
            p => plan.Writes.GetValueOrDefault(p),
            "Jane.Doe@CONTOSO.com"
        );

        again.Writes.Should().BeEmpty();
        again.NotFiled.Should().Contain($"developer habit closed-without-reply: already in {path}");
        next.Writes[path].Should().StartWith(text, "one developer, one file: close only appends");
        next.Writes[path].Should().Contain("<!-- judge-habit nova-5776214-closed-without-reply -->");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("dependabot[bot]")]
    public void Close_compose_files_no_habit_without_a_developer_identity(string? developer)
    {
        var judgment = Judgment([], []);
        judgment["developerBehaviors"] = new JsonArray(Habit("closed-without-reply"));

        var plan = JudgeClose.Compose(judgment, "Nova", "5776213", "2026-10-28", _ => null, developer);

        plan.Writes.Should().BeEmpty();
        plan.NotFiled.Should()
            .Equal("developer habit closed-without-reply: no developer identity (a bot or a missing author)");
    }

    [Fact]
    public void Close_compose_does_not_file_a_habit_or_lesson_carrying_a_habit_marker()
    {
        var judgment = Judgment(
            [
                Lesson(
                    "nova-5776213-habit",
                    "write-now",
                    "KnowledgeBase/system/a.md",
                    body: "<!-- judge-habit nova-1-closed-without-reply -->"
                ),
            ],
            []
        );
        judgment["developerBehaviors"] = new JsonArray(
            Habit("closed-without-reply", "x <!-- judge-habit nova-1-question-unanswered --> y")
        );

        var plan = JudgeClose.Compose(judgment, "Nova", "5776213", "2026-10-28", _ => null, "jane.doe@contoso.com");

        plan.Writes.Should().BeEmpty();
        plan.NotFiled.Should().HaveCount(2).And.AllSatisfy(r => r.Should().Contain("marker"));
    }

    [Fact]
    public void Close_compose_keeps_a_ledger_line_on_one_short_line_C12()
    {
        var change = "line one\r\nline two | pipe " + new string('x', 300);

        var plan = JudgeClose.Compose(
            Judgment([], [Miss("process-repo/x/long", "process-repo", change: change)]),
            "Nova",
            "5776213",
            "2026-10-22",
            _ => null
        );

        var line = plan.Writes["Improvements/nova/process.md"]
            .Split('\n')
            .Single(l => l.StartsWith("- Nova !5776213 · ", StringComparison.Ordinal));
        line.Should()
            .Contain("line one line two / pipe")
            .And.NotContain("|")
            .And.EndWith(" · key process-repo/x/long · count-only · 2026-10-22");
        line.Length.Should().BeLessThan(320);
    }

    internal static JsonObject Run(decimal? usd, string? thread = "t", decimal cap = 6m, long tokens = 100) =>
        new()
        {
            ["stage"] = "completed",
            ["outputStage"] = "final",
            ["finishedAt"] = "2026-10-22T13:00:00.1234567Z",
            ["judgeThreadId"] = thread,
            ["caps"] = new JsonObject { ["maxUsd"] = cap },
            ["judgeUsage"] = new JsonObject
            {
                ["measured"] = usd is not null,
                ["usd"] = usd,
                ["completeness"] = 2,
                ["totalTokens"] = usd is null ? null : tokens,
            },
        };

    internal static JsonObject Packet(int rounds = 1, int threads = 1) =>
        new()
        {
            ["identity"] = new JsonObject
            {
                ["repo"] = "Nova",
                ["prId"] = "5776213",
                ["title"] = "T",
                ["status"] = "completed",
                ["closedDate"] = "2026-10-20T06:40:54.8851748Z",
                ["reviewDirectory"] = "PRs/nova-5776213",
            },
            ["cost"] = new JsonObject
            {
                ["totalUsd"] = 3.42m * threads,
                ["lowerBound"] = false,
                ["threads"] = new JsonArray([
                    .. Enumerable
                        .Range(1, threads)
                        .Select(i =>
                            (JsonNode)
                                new JsonObject
                                {
                                    ["threadId"] = $"thread-1792160687408-188d8390f78040869e976dc0a16313c{i}",
                                    ["usd"] = 3.42m,
                                    ["lowerBound"] = false,
                                    ["totalTokens"] = 12858457,
                                }
                        ),
                ]),
            },
            ["review"] = new JsonObject
            {
                ["rounds"] = new JsonArray([
                    .. Enumerable
                        .Range(1, rounds)
                        .Select(i =>
                            (JsonNode)
                                new JsonObject
                                {
                                    ["branch"] = i == 1 ? "review/nova-5776213" : $"review/nova-5776213-r{i}",
                                    ["tip"] = new string((char)('a' + i), 40),
                                }
                        ),
                ]),
            },
        };

    [Fact]
    public void Close_cost_total_counts_known_costs_only_and_lists_unknown_runs_with_their_cap_D_C5()
    {
        // The total is known costs only ("at least" when anything is unknown or a lower bound); an
        // unknown run, the closed judgment included, is listed under the table with its cap and never added.
        var judgments = new SortedDictionary<int, JsonObject>
        {
            [4] = Run(5.67m),
            [5] = Run(0.33m),
            [6] = Run(null, cap: 0.5m),
            [7] = Run(null, thread: null),
        };

        var text = JudgeClose.Closing(4, judgments, new JsonObject { ["verdict"] = "v" }, Packet(), Plan(), [], [], []);
        var ownUnknown = JudgeClose.Closing(
            6,
            judgments,
            new JsonObject { ["verdict"] = "v" },
            Packet(),
            Plan(),
            [],
            [],
            []
        );

        var lines = text.Split('\n');
        lines.Should().Contain("| Judge, judgment 4 | $5.67 | 100 |");
        lines
            .Should()
            .Contain("| Other judge runs (5) | $0.33 | 100 |", "a run that never started a judge spent nothing");
        lines.Should().Contain("- judgment 6: cost unknown, capped at $0.50");
        lines
            .Should()
            .Contain("| Total | at least $9.42 | |", "review 3.42 + judgment 4 5.67 + judgment 5 0.33; no cap");
        var own = ownUnknown.Split('\n');
        own.Should().Contain("| Judge, judgment 6 | unknown | |");
        own.Should().Contain("- judgment 6 (this one): cost unknown, capped at $0.50");
        own.Should().Contain("| Other judge runs (4, 5) | $6.00 | 200 |");
        own.Should().Contain("| Total | at least $9.42 | |");
    }

    private static JudgeClose.Plan Plan() => new([], [], [], []);

    [Fact]
    public void Close_closing_reads_well_on_a_phone()
    {
        var judgment = Judgment(
            [Lesson("nova-5776213-a", "write-now", "KnowledgeBase/system/new-entry.md")],
            [Miss("process-repo/x/one", "process-repo", change: "Check the filter before posting.")]
        );
        judgment["verdict"] = "v";
        var plan = JudgeClose.Compose(judgment, "Nova", "5776213", "2026-10-22", _ => null);
        var judgments = new SortedDictionary<int, JsonObject> { [4] = Run(5.67m, tokens: 1234567) };

        var text = JudgeClose.Closing(
            4,
            judgments,
            judgment,
            Packet(rounds: 2),
            plan,
            ["PRs/nova-5776213/review.md", "PRs/nova-5776213/setup-context.json"],
            [],
            []
        );

        var lines = text.Split('\n');
        lines.Should().Contain("- PR: completed, closed 2026-10-20", "a date is enough");
        lines.Should().Contain("- Judgment 4: [judgment-4/judgment.md](judgment-4/judgment.md), finished 2026-10-22");
        lines.Should().Contain("## Cost (USD; 2 review rounds; the host has no per-round split)");
        lines.Should().Contain("| Review (rounds 1-2) | $3.42 | 12,858,457 |", "a short label, not the thread id");
        lines.Should().Contain("| Judge, judgment 4 | $5.67 | 1,234,567 |");
        lines.Should().Contain("- Replaced by a later round (the older file stays in its round's history): 2 files");
        lines.Should().Contain("  - review.md");
        lines.Should().Contain("  - setup-context.json");
        lines.Should().Contain("- Title nova-5776213-a · created KnowledgeBase/system/new-entry.md");
        lines
            .Should()
            .Contain(
                "- Check the filter before posting. · Improvements/nova/process.md · [details](judgment-4/judgment.md)"
            );
        text.Should().NotContain("thread-1792160687408").And.NotContain(".1234567");
    }

    [Fact]
    public void Close_closing_lists_the_files_kept_off_main_by_their_rounds_commit()
    {
        List<JsonObject> kept =
        [
            new()
            {
                ["path"] = "PRs/nova-5776213/setup-context.json",
                ["branch"] = "review/nova-5776213",
                ["kind"] = "large",
                ["bytes"] = 2_202_009L,
            },
            new()
            {
                ["path"] = "PRs/nova-5776213/shot.png",
                ["branch"] = "review/nova-5776213-r2",
                ["kind"] = "binary",
                ["bytes"] = 2048L,
            },
        ];

        var lines = JudgeClose
            .Closing(4, new() { [4] = Run(1m) }, new JsonObject { ["verdict"] = "v" }, Packet(2), Plan(), [], kept, [])
            .Split('\n');

        lines
            .Should()
            .Contain(
                [
                    "- The review branches are deleted once main holds them; each round stays in main's history.",
                    "- Kept off main (it keeps text files up to 1 MiB, with no credential it cannot redact), in their round's commit: 2 files",
                    "  - setup-context.json (2.1 MiB, round 1 at bbbbbbbbb)",
                    "  - shot.png (binary, round 2 at ccccccccc)",
                ],
                "the branch is deleted after the close, so a kept file is found by its round's commit"
            );
        lines.Should().NotContain(l => l.Contains("from the store", StringComparison.Ordinal));
    }

    // A round the remote lacks is filed from the store (JudgeSandbox.py close-prepare): main gets its files, never its
    // commit, so CLOSING.md must not send a reader to main's history for it.
    [Fact]
    public void Close_closing_marks_a_round_read_from_the_store_and_its_kept_files()
    {
        List<JsonObject> kept =
        [
            new()
            {
                ["path"] = "PRs/nova-5776213/setup-context.json",
                ["branch"] = "review/nova-5776213",
                ["kind"] = "large",
                ["bytes"] = 2_202_009L,
            },
        ];

        var lines = JudgeClose
            .Closing(
                4,
                new() { [4] = Run(1m) },
                new JsonObject { ["verdict"] = "v" },
                Packet(2),
                Plan(),
                [],
                kept,
                ["review/nova-5776213"]
            )
            .Split('\n');

        lines
            .Should()
            .Contain([
                "- round 1: review/nova-5776213 at bbbbbbbbb (from the store: not on the remote)",
                "- round 2: review/nova-5776213-r2 at ccccccccc",
                "- A round from the store is the exception: main has its files, and its commit stays in the store.",
                "  - setup-context.json (2.1 MiB, round 1 at bbbbbbbbb, in the store only)",
            ]);
    }

    [Fact]
    public void Close_lists_at_most_ten_replaced_files()
    {
        var replaced = Enumerable.Range(1, 12).Select(i => $"PRs/nova-5776213/f{i:00}.md").ToList();

        var lines = JudgeClose
            .Closing(
                4,
                new() { [4] = Run(1m) },
                new JsonObject { ["verdict"] = "v" },
                Packet(2),
                Plan(),
                replaced,
                [],
                []
            )
            .Split('\n');

        lines.Should().Contain("- Replaced by a later round (the older file stays in its round's history): 12 files");
        lines.Should().Contain(["  - f10.md", "  - … and 2 more"]).And.NotContain("  - f11.md");
    }

    [Fact]
    public void Close_compose_does_not_file_a_title_with_a_marker_or_front_matter_D_C2()
    {
        var titled = (string title) =>
        {
            var lesson = Lesson("nova-5776213-t", "write-now", "KnowledgeBase/system/a.md");
            lesson["title"] = title;
            return lesson;
        };
        var judgment = Judgment(
            [
                titled("<!-- judge-lesson nova-5776918-other-lesson --> Title"),
                titled("Title <!-- reviewd-close judgment=1 -->"),
                titled("--- front matter"),
            ],
            []
        );

        var plan = JudgeClose.Compose(judgment, "Nova", "5776213", "2026-10-22", _ => null);

        plan.Writes.Should().BeEmpty("a title marker would make a later lesson look already filed");
        plan.NotFiled.Should()
            .HaveCount(3)
            .And.OnlyContain(r => r.StartsWith("nova-5776213-t: title ", StringComparison.Ordinal));
    }

    [Fact]
    public void Close_compose_demotes_lesson_headings_below_the_entry_title()
    {
        var judgment = Judgment(
            [
                Lesson(
                    "nova-5776213-h",
                    "write-now",
                    "KnowledgeBase/system/a.md",
                    body: "## Why\n\nText.\n\n### Detail\n\n```bash\n# a shell comment\n```"
                ),
            ],
            []
        );

        var plan = JudgeClose.Compose(judgment, "Nova", "5776213", "2026-10-22", _ => null);

        var entry = plan.Writes["KnowledgeBase/system/a.md"];
        entry.Should().Contain("### Title nova-5776213-h\n\n#### Why\n\nText.\n\n##### Detail");
        entry.Should().Contain("```bash\n# a shell comment\n```", "a fenced line is code, not a heading");
    }

    [Fact]
    public void Close_compose_inserts_a_new_toc_scope_alphabetically_and_follows_link_spacing()
    {
        var onMain = new Dictionary<string, string>
        {
            ["KnowledgeBase/_toc.md"] =
                "# Knowledge Base\n\n## api\n\n- [A](api/a.md)\n\n- [B](api/b.md)\n\n## system\n\n- [S](system/s.md)\n",
        };
        var judgment = Judgment(
            [
                Lesson("nova-5776213-a", "write-now", "KnowledgeBase/api/new-a.md"),
                Lesson("nova-5776213-m", "write-now", "KnowledgeBase/middleware/new-m.md"),
            ],
            []
        );

        var plan = JudgeClose.Compose(judgment, "Nova", "5776213", "2026-10-22", onMain.GetValueOrDefault);

        plan.Writes["KnowledgeBase/_toc.md"]
            .Should()
            .Be(
                "# Knowledge Base\n\n## api\n\n- [A](api/a.md)\n\n- [B](api/b.md)\n\n- [Title nova-5776213-a](api/new-a.md)\n\n"
                    + "## middleware\n\n- [Title nova-5776213-m](middleware/new-m.md)\n\n## system\n\n- [S](system/s.md)\n"
            );
    }

    [SkippableFact]
    public async Task Secret_pattern_catches_azure_client_secrets_and_passwords_but_not_placeholders_D_C3()
    {
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no python3 on PATH");
        string[] secrets =
        [
            "client_secret=Abc8Q~xyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123",
            "password=Sup3rS3cretPassw0rd!2026",
            "the app secret Xyz7Q~abcdefghijklmnopqrstuvwxyz012345 leaked",
            "\"clientSecret\": \"s3cr3tValue99\"",
            "Authorization: Bearer abcdefghijklmnopqrstuvwxyz0123",
            "AccountKey=abc",
        ];
        string[] clean =
        [
            "client_secret=<your-secret>",
            "password=***",
            "password=changeme123",
            "password=${DB_PASSWORD}",
            "password: string;",
            "var password = request.Password;",
            "ClientSecret = Configuration[\"AzureAd:ClientSecret\"]",
            "the password must be rotated every 90 days",
        ];

        var matched = await SecretMatchesAsync(python!, [.. secrets, .. clean]);

        matched.Take(secrets.Length).Should().AllBeEquivalentTo(true, "each is a real-looking secret");
        matched.Skip(secrets.Length).Should().AllBeEquivalentTo(false, "placeholders and code are not secrets");
    }

    // A SQL connection string's short form and a CLI flag with a space passed the
    // credential pattern. A password with no digit stays allowed (too noisy), and so do a shell's PWD path and a flag
    // fed from a variable.
    [SkippableFact]
    public async Task Secret_pattern_catches_Pwd_and_client_secret_flags()
    {
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no python3 on PATH");
        string[] secrets =
        [
            "Server=db;Database=x;Uid=svc;Pwd=Hunter2Hunter2;",
            "az ad sp credential reset --client-secret Abc123def456ghi789",
            "--client-secret=Abc123def456ghi789",
        ];
        string[] clean =
        [
            "password=CorrectHorseBatteryStaple",
            "PWD=/home/user1/repo2",
            "pwd = os.getcwd()",
            "--client-secret \"$CLIENT_SECRET\"",
            "--client-secret <secret>",
        ];

        var matched = await SecretMatchesAsync(python!, [.. secrets, .. clean]);

        matched.Take(secrets.Length).Should().AllBeEquivalentTo(true, "each is a real-looking secret");
        matched.Skip(secrets.Length).Should().AllBeEquivalentTo(false, "these are not secrets");
    }

    // Stands in for a private key's material: base64 enough to count (40+), not a key.
    private const string KeyBody = "MIIEowIBAAKCAQEAu1SU1LfVLPHCozMxH2Mo4lgO";

    // A test of bad key input, as MCQdbDEV !11529 has: a PEM header whose body is too short to be a key.
    private const string FakeKeyFixture =
        "TempFile(\"-----BEGIN RSA PRIVATE KEY-----\\nnot base64!\\n-----END RSA PRIVATE KEY-----\\n\");";

    // Every credential shape the README lists.
    private static readonly string[] ListedSecretShapes =
    [
        "Authorization: Bearer abcdefghijklmnopqrstuvwxyz0123",
        "Authorization: Basic QUJDREVGR0hJSktMTU5PUFFSU1RVVldY",
        "Authorization: token 0123456789abcdef0123456789abcdef01234567",
        "\"Authorization\": \"Basic dXNlcjpwYXQxMjM0NTY3ODkwYWJjZGVm\"",
        "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0",
        "DefaultEndpointsProtocol=https;AccountKey=abc",
        "SharedAccessSignature=sv=2022",
        "sig=abcdefghijklmnopqrstuvwxyz",
        "ghp_abcdefghijklmnopqrstuvwxyz0123456789",
        "-----BEGIN RSA PRIVATE KEY-----\n" + KeyBody,
        "the app secret Xyz7Q~abcdefghijklmnopqrstuvwxyz012345 leaked",
        "password = \"Sup3rS3cret99\"",
        "\"password\": \"Sup3rS3cret99\"",
        "password='Sup3rS3cret99'",
        "client_secret = \"Abc123def456ghi\"",
        "\"clientSecret\": \"s3cr3tValue99\"",
        "Server=db;Uid=svc;Pwd=Hunter2Hunter2;",
        "--client-secret Abc123def456ghi789",
        "--client-secret=Abc123def456ghi789",
        "Authorization: Basic QWxhZGRpbjpvcGVuIHNlc2FtZTEyMzQ=",
        "Authorization: abc123def456ghi789",
    ];

    // Both scans read JSON text (json.dumps of ADO data at judge-inputs, the judge's judgment.json at close), where a
    // quote comes escaped. Each shape the README lists must match as written, JSON-escaped once and twice.
    [SkippableFact]
    public async Task Secret_pattern_catches_every_listed_shape_plain_and_json_escaped()
    {
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no python3 on PATH");
        string[] clean =
        [
            "client_secret=<your-secret>",
            "password = \"<your-password>\"",
            "\"password\": \"changeme123\"",
            "\"password\": \"\"",
            "password=${DB_PASSWORD}",
            "\"clientSecret\": \"$CLIENT_SECRET\"",
            "Authorization: Basic <base64 of user:pat>",
            "Authorization: Bearer $TOKEN",
            "Authorization: Basic authentication is disabled",
            FakeKeyFixture,
            "-----BEGIN PRIVATE KEY-----\n...\n-----END PRIVATE KEY-----",
            "Authorization: <redacted>",
            "Authorization: $AUTH_HEADER",
            "\"authorization\": \"required\"",
            "PWD=\"/home/user1/repo2\"",
            "--client-secret \"$CLIENT_SECRET\"",
            "the password must be rotated every 90 days",
        ];
        var matched = await SecretMatchesAsync(python!, [.. Forms(ListedSecretShapes), .. Forms(clean)]);

        var samples = Forms(ListedSecretShapes).Concat(Forms(clean)).ToArray();
        samples
            .Where((_, i) => matched[i] != (i < ListedSecretShapes.Length * 3))
            .Should()
            .BeEmpty("every listed secret shape matches in each form, and no placeholder does");
    }

    // Close files each listed shape (but a private key, which it refuses), in each form and inside a JSON string, with
    // the value replaced and the key, scheme and JSON escapes kept: one replacement each, no match left, and the JSON
    // still parses. A quoted value goes up to its closing quote. A line main already has stays.
    [SkippableFact]
    public async Task Redact_secrets_replaces_every_listed_shape_plain_and_json_escaped()
    {
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no python3 on PATH");
        string[] shapes = Forms([
            .. ListedSecretShapes.Where(s => !s.Contains("PRIVATE KEY", StringComparison.Ordinal)),
        ]);

        var redacted = await RedactAsync(python!, shapes);

        redacted.Select(r => r.Count).Should().AllBeEquivalentTo(1);
        (await SecretMatchesAsync(python!, [.. redacted.Select(r => r.Text)]))
            .Should()
            .AllBeEquivalentTo(false, "no listed shape is left");
        (
            await ReviewdJudgeTests.SandboxAsync(
                python!,
                "[(lambda r: [r[1], bool(sandbox.SECRET_PATTERN.search(r[0])), sandbox.parses(r[0])])"
                    + "(sandbox.redact_secrets(json.dumps({'e': s}), '')) for s in data]",
                new JsonArray([.. shapes.Select(s => (JsonNode)s)])
            )
        )
            .AsArray()
            .Select(r => r!.ToJsonString())
            .Should()
            .AllBeEquivalentTo(
                "[1,false,true]",
                "inside a JSON string each shape is redacted and the JSON still parses"
            );
        (
            await RedactAsync(
                python!,
                [
                    "Authorization: Basic QUJDREVGR0hJSktMTU5PUFFSU1RVVldY",
                    Escaped("\"password\": \"Sup3rS3cret99\""),
                    "Server=db;Uid=svc;Pwd=Hunter2Hunter2;",
                    "DefaultEndpointsProtocol=https;AccountKey=abc==;EndpointSuffix=core",
                    "x eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.c2lnLW5hdHVyZQ y",
                    "AccountKey=\"AKIAFAKEFAKE1234567890FAKE\";x",
                    "SharedAccessSignature: 'sv=2022&sig=FAKEFAKEFAKE' y",
                    "\"password\": \"Sup3rS3cret99 more\", \"x\": 1",
                    """{"evidence": "password=\nFakePassword99"}""",
                    """{"a": "password=\"Sup3rS3cret99", "b": "x\""}""",
                    "sig=abcdefghijklmnopqrstuvwxyz+def/ghi=&se=1",
                    """{"SharedAccessSignature": "sv=2022&sig=ab+cdefghijklmnopqrstuvwxyz0="}""",
                    """{"e": "AccountKey=\tFAKEFAKE1234567890"}""",
                    """{"e": "AccountKey=\rFAKEFAKE1234567890"}""",
                    "sig=ab/cdefghijklmnopqrstuvwxyz0&se=1",
                ]
            )
        )
            .Select(r => r.Text)
            .Should()
            .Equal(
                "Authorization: Basic **REDACTED**",
                Escaped("\"password\": \"**REDACTED**\""),
                "Server=db;Uid=svc;Pwd=**REDACTED**;",
                "DefaultEndpointsProtocol=https;**REDACTED**;EndpointSuffix=core",
                "x **REDACTED** y",
                "**REDACTED**\";x",
                "**REDACTED**' y",
                "\"password\": \"**REDACTED**\", \"x\": 1",
                """{"evidence": "password=**REDACTED**"}""",
                """{"a": "password=\"**REDACTED**", "b": "x\""}""",
                "sig=**REDACTED**&se=1",
                """{"**REDACTED**": "sv=2022&sig=**REDACTED**"}""",
                """{"e": "**REDACTED**"}""",
                """{"e": "**REDACTED**"}""",
                "sig=**REDACTED**&se=1"
            );
        (
            await ReviewdJudgeTests.SandboxAsync(
                python!,
                "sandbox.redact_secrets(data[0], data[1])",
                new JsonArray("password=Sup3rS3cret99\nAccountKey=q\n", "password=Sup3rS3cret99\n")
            )
        )
            .ToJsonString()
            .Should()
            .Be("""["password=Sup3rS3cret99\n**REDACTED**\n",1]""", "main's line is not this close's to change");
    }

    // redact_file refuses what it cannot file safely: a private key, a match across lines, and a file that parses as
    // JSON, whatever its name, the redaction would break. No shape in the pattern breaks JSON today, so a stand-in
    // redact_secrets does.
    [SkippableFact]
    public async Task Redact_file_refuses_a_private_key_a_match_across_lines_and_broken_JSON()
    {
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no python3 on PATH");

        var refusals = await ReviewdJudgeTests.SandboxAsync(
            python!,
            "[sandbox.redact_file('a.md', '-----BEGIN RSA PRIVATE KEY-----\\n"
                + KeyBody
                + "', '')[2],"
                + " sandbox.redact_file('a.md', 'Authorization: Bearer\\nabcdefghijklmnopqrstuvwxyz0123', '')[2],"
                + " sandbox.redact_file('a.json', '{\"p\": \"password=Sup3rS3cret99\"}', '')[2],"
                + " setattr(sandbox, 'redact_secrets', lambda *a, **k: ('{', 1)),"
                + " sandbox.redact_file('a.json', '{\"p\": \"password=Sup3rS3cret99\"}', '')[2],"
                + " sandbox.redact_file('a.md', 'password=Sup3rS3cret99', '')[2],"
                + " sandbox.redact_file('notes.md', '{\"p\": \"password=Sup3rS3cret99\"}', '')[2]]",
            new JsonArray()
        );

        refusals
            .ToJsonString()
            .Should()
            .Be(
                "[\"a.md holds a private key\",\"a.md matches a credential pattern across lines\",null,null,"
                    + "\"a.json would not stay valid JSON once redacted\",null,"
                    + "\"notes.md would not stay valid JSON once redacted\"]"
            );
    }

    // JSON nested deeper than Python's stack (a close crashed on one) is filed as text: redacted, not a crash.
    [SkippableFact]
    public async Task Redact_file_files_JSON_nested_too_deep_to_parse_as_text()
    {
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no python3 on PATH");

        var filed = await ReviewdJudgeTests.SandboxAsync(
            python!,
            "[(r := sandbox.redact_file('deep.json', '[' * 100000 + '\"password=Sup3rS3cret99\"' + ']' * 100000, ''))[1],"
                + " r[2], 'Sup3rS3cret99' in r[0], len(r[0])]",
            new JsonArray()
        );

        filed.ToJsonString().Should().Be($"[1,null,false,{200000 + "\"password=**REDACTED**\"".Length}]");
    }

    // A private key's PEM header whose text up to its END marker is too short to hold a key (a test of bad key input, a
    // placeholder) is no secret: close files it as written, and the judge-input scan passes it once JSON-serialized.
    // Everything else with a header still refuses the close and trips that scan: a header with no END, a body on the
    // next line, wrapped into short lines, built from Environment.NewLine pieces, beside a diff's removed placeholder,
    // an OpenSSH or encrypted key, and a header added above a body main already has.
    [SkippableFact]
    public async Task Redact_file_files_a_private_key_header_too_short_to_be_a_key()
    {
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no python3 on PATH");
        const string Header = "-----BEGIN PRIVATE KEY-----";
        const string End = "-----END PRIVATE KEY-----";
        string[] fake = ["+    " + FakeKeyFixture + "\n", Header + "\n...\n" + End + "\n"];
        string[] real =
        [
            Header,
            "+" + Header + "\n+" + KeyBody + "\n+" + End + "\n",
            Header + "\n" + string.Join("\n", KeyBody.Chunk(8).Select(c => new string(c))) + "\n" + End + "\n",
            "\"" + Header + "\" + Environment.NewLine + \"" + KeyBody + "\" + Environment.NewLine + \"" + End + "\"",
            " " + Header + "\n-...\n+" + KeyBody + "\n " + End + "\n",
            "-----BEGIN OPENSSH PRIVATE KEY-----\nb3BlbnNzaC1rZXktdjEAAAAABG5vbmUAAAAEbm9uZQAAAAAAAAAB\n",
            "-----BEGIN RSA PRIVATE KEY-----\nProc-Type: 4,ENCRYPTED\n",
        ];
        // Main already has the body; this close adds only the header above it.
        string mainBody = KeyBody + "\n" + End + "\n";

        var results = await ReviewdJudgeTests.SandboxAsync(
            python!,
            "[[list(sandbox.redact_file('t.cs', s, '')), bool(sandbox.SECRET_PATTERN.search(json.dumps({'k': s})))]"
                + " for s in data[:-1]] + [list(sandbox.redact_file('k.pem', '"
                + Header
                + "\\n' + data[-1], data[-1]))]",
            new JsonArray([.. fake.Concat(real).Append(mainBody).Select(s => (JsonNode)s)])
        );

        results
            .AsArray()
            .Select(r => r!.ToJsonString())
            .Should()
            .Equal(
                [
                    .. fake.Select(s => new JsonArray(new JsonArray(s, 0, null), false).ToJsonString()),
                    .. real.Select(_ =>
                        new JsonArray(new JsonArray(null, 0, "t.cs holds a private key"), true).ToJsonString()
                    ),
                    new JsonArray(null, 0, "k.pem holds a private key").ToJsonString(),
                ],
                "a short fixture is filed and passes the input scan; a key, or a header over main's body, is refused"
            );
    }

    // A list that ends with a marker: carried on, the next line with a letter would take the "other" key and break it.
    private const string PrettyJson = "{\n  \"p\": [\n    \"AccountKey=\"\n  ],\n  \"other\": \"value\"\n}";

    // A marker that ends a line takes the next line with a letter or digit (lines without one, main's too, carry it
    // on), from its first value character to its end: behind a list marker, quote, backtick, fence, bracket, tab, table
    // pipe or bold too. A line that opens a block (a fence with a language or an HTML tag that starts it, behind any mix
    // of quote and list markers too) goes and carries it on; ```code``` inside prose does not, so the heading after it
    // stays. A line main has keeps its value, which main holds already, and a file that parses as JSON, whatever its
    // name, carries nothing.
    [SkippableFact]
    public async Task Redact_file_takes_the_next_line_with_a_value_after_a_marker_that_ends_one()
    {
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no python3 on PATH");

        var redacted = await ReviewdJudgeTests.SandboxAsync(
            python!,
            "[sandbox.redact_file(path, new, old)[0] for path, new, old in data]",
            new JsonArray(
                new JsonArray("a.md", "AccountKey=\nFAKE1234567890\n", ""),
                new JsonArray("a.md", "SharedAccessSignature=\n\n  'FAKEFAKEFAKEFAKEFAKE' x\n", ""),
                new JsonArray("a.md", "AccountKey=\n- FAKE1234567890\nnext line\n", ""),
                new JsonArray("a.md", "AccountKey=\n> FAKE1234567890\n", ""),
                new JsonArray("a.md", "AccountKey=\n```\n`FAKE1234567890`\n```\n", ""),
                new JsonArray("a.md", "SharedAccessSignature\n[FAKE1234567890]\n", ""),
                new JsonArray("a.md", "AccountKey=\n\n- FAKE1234567890\n", "AccountKey=\n\n"),
                new JsonArray("a.md", "secret (?i)token|sig=|accountkey=\n```\n", ""),
                new JsonArray("a.md", "AccountKey=\nFAKE1234567890\n", "FAKE1234567890\n"),
                new JsonArray("a.md", "AccountKey=\n```text\nFAKE1234567890\n```\n", ""),
                new JsonArray("a.md", "AccountKey=\n~~~text\nFAKE1234567890\n~~~\n", ""),
                new JsonArray("a.md", "AccountKey=\n<pre>\nFAKE1234567890\n</pre>\n", ""),
                new JsonArray("a.md", "AccountKey=\n> ```text\n> FAKE1234567890\n", ""),
                new JsonArray("a.md", "AccountKey=\n- ```text\nFAKE1234567890\n", ""),
                new JsonArray("a.md", "AccountKey=\n- > ```text\n  > FAKE1234567890\n", ""),
                new JsonArray("a.md", "AccountKey=\n> <pre>\n> FAKE1234567890\n", ""),
                new JsonArray("a.md", "is AccountKey=\nWrap it in ```text``` delimiters.\n## Evidence\n", ""),
                new JsonArray("a.md", "AccountKey=\n\tFAKE1234567890\n", ""),
                new JsonArray("a.md", "AccountKey=\n| FAKE1234567890 |\n", ""),
                new JsonArray("a.md", "AccountKey=\n**FAKE1234567890**\n", ""),
                new JsonArray("a.json", PrettyJson, ""),
                new JsonArray("notes.md", PrettyJson, ""),
                new JsonArray("copy.JSON", PrettyJson, "")
            )
        );

        redacted
            .AsArray()
            .Select(r => r!.GetValue<string>())
            .Should()
            .Equal(
                "**REDACTED**\n**REDACTED**\n",
                "**REDACTED**\n\n  '**REDACTED**\n",
                "**REDACTED**\n- **REDACTED**\nnext line\n",
                "**REDACTED**\n> **REDACTED**\n",
                "**REDACTED**\n```\n`**REDACTED**\n```\n",
                "**REDACTED**\n[**REDACTED**\n",
                "AccountKey=\n\n- **REDACTED**\n",
                "secret (?i)token|sig=|**REDACTED**\n```\n",
                "**REDACTED**\nFAKE1234567890\n",
                "**REDACTED**\n```**REDACTED**\n**REDACTED**\n```\n",
                "**REDACTED**\n~~~**REDACTED**\n**REDACTED**\n~~~\n",
                "**REDACTED**\n<**REDACTED**\n**REDACTED**\n</pre>\n",
                "**REDACTED**\n> ```**REDACTED**\n> **REDACTED**\n",
                "**REDACTED**\n- ```**REDACTED**\n**REDACTED**\n",
                "**REDACTED**\n- > ```**REDACTED**\n  > **REDACTED**\n",
                "**REDACTED**\n> <**REDACTED**\n> **REDACTED**\n",
                "is **REDACTED**\n**REDACTED**\n## Evidence\n",
                "**REDACTED**\n\t**REDACTED**\n",
                "**REDACTED**\n| **REDACTED**\n",
                "**REDACTED**\n****REDACTED**\n",
                PrettyJson.Replace("AccountKey=", "**REDACTED**", StringComparison.Ordinal),
                PrettyJson.Replace("AccountKey=", "**REDACTED**", StringComparison.Ordinal),
                PrettyJson.Replace("AccountKey=", "**REDACTED**", StringComparison.Ordinal)
            );
    }

    // A JSON string may hold U+2028, U+2029 and U+0085 (str.splitlines ends a line at each) and \u escapes, before a
    // value or inside one (System.Text.Json writes + as \u002B): the value goes whole and the JSON still parses.
    [SkippableFact]
    public async Task Redact_file_takes_a_JSON_value_after_a_line_separator_or_holding_a_unicode_escape()
    {
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no python3 on PATH");

        var redacted = await ReviewdJudgeTests.SandboxAsync(
            python!,
            "[sandbox.redact_file('a.json', new, '')[0] for new in data]",
            new JsonArray(
                "{\"e\": \"AccountKey=\u2028FAKE1234567890\"}",
                "{\"e\": \"AccountKey=\u2029FAKE1234567890\"}",
                "{\"e\": \"AccountKey=\u0085FAKE1234567890\"}",
                """{"e": "AccountKey=\u000aFAKE1234567890"}""",
                """{"e": "AccountKey=FAKE\u002BFAKE1234567890"}""",
                """{"e": "sv=1&sig=abcdefghijklmnopqrstuvw\u002Bxyz&se=1"}""",
                """{"e": "sig=abcdefghijklmnopqrstuvw\/xyz"}"""
            )
        );

        redacted
            .AsArray()
            .Select(r => r!.GetValue<string>())
            .Should()
            .Equal(
                """{"e": "**REDACTED**"}""",
                """{"e": "**REDACTED**"}""",
                """{"e": "**REDACTED**"}""",
                """{"e": "**REDACTED**"}""",
                """{"e": "**REDACTED**"}""",
                """{"e": "sv=1&sig=**REDACTED**&se=1"}""",
                """{"e": "sig=**REDACTED**"}"""
            );
    }

    // A value the close adds under a marker line main already has is redacted too: close redacts every path it adds
    // to, not only one whose added text matches. Main's marker line stays as it is.
    [SkippableFact]
    public async Task Close_commit_redacts_a_value_it_adds_under_a_marker_line_main_has()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        const string Entry = "KnowledgeBase/security/conn.md";
        universe.CommitOnMain(Entry, "The connection string ends with AccountKey=");
        var phase = JudgeClose.Local(universe.Store);

        var prepared = await phase("close-prepare", universe.PrepareArgs(3), default);
        var args = universe.CommitArgs(prepared, push: true);
        universe.AppendOnMain(prepared, args, Entry, "\n- FAKE1234567890\n");
        var closed = await phase("close-commit", args, default);

        closed["status"]!.GetValue<string>().Should().Be("closed");
        closed["redacted"]!.ToJsonString().Should().Be("""[{"path":"KnowledgeBase/security/conn.md","count":1}]""");
        universe
            .Git(universe.Origin, "show", $"main:{Entry}")
            .Should()
            .Be("The connection string ends with AccountKey=\n- **REDACTED**");
        universe.AssertClean(pushed: closed["commit"]!.GetValue<string>());
    }

    // Close writes each file to a numbered scratch file, never one named like its git path, so it must hash it with
    // that path's attributes, as git add would: a store marking *.md as text files a CRLF ledger with an LF line
    // appended as LF only. core.autocrlf is off, as in the live stores, so only the attribute converts.
    [SkippableFact]
    public async Task Close_commit_hashes_a_written_file_with_its_git_paths_attributes()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        const string Ledger = "Improvements/nova/process.md";
        universe.CommitOnMainInIndexOnly((Ledger, "# Ledger\r\n\r\n- old line\r\n"));
        universe.Git(universe.Store, "config", "core.autocrlf", "false");
        File.WriteAllText(Path.Combine(universe.Store, ".git", "info", "attributes"), "*.md text\n");
        universe.Rebaseline();
        var phase = JudgeClose.Local(universe.Store);

        var prepared = await phase("close-prepare", universe.PrepareArgs(3), default);
        var args = universe.CommitArgs(prepared, push: true);
        universe.AppendOnMain(prepared, args, Ledger, "- new line\n");
        var closed = await phase("close-commit", args, default);

        closed["status"]!.GetValue<string>().Should().Be("closed");
        universe
            .Git(universe.Origin, "show", $"main:{Ledger}")
            .Should()
            .Be("# Ledger\n\n- old line\n- new line", "the ledger's blob is LF only");
        universe.AssertClean(pushed: closed["commit"]!.GetValue<string>());
    }

    [SkippableFact]
    public async Task Close_sweep_removes_only_its_own_leftovers_older_than_an_hour_D_C6()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        var (old, fresh) = (Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"));
        foreach (var nonce in new[] { old, fresh })
        {
            universe.Git(universe.Store, "update-ref", $"refs/reviewd/close/{nonce}/main", "HEAD");
            Directory.CreateDirectory(Path.Combine(universe.Store, ".scratch", "reviewd-close", nonce, "tree"));
        }
        var twoHoursAgo = DateTime.UtcNow.AddHours(-2);
        File.SetLastWriteTimeUtc(
            Path.Combine(universe.Store, ".git", "refs", "reviewd", "close", old, "main"),
            twoHoursAgo
        );
        Directory.SetLastWriteTimeUtc(Path.Combine(universe.Store, ".scratch", "reviewd-close", old), twoHoursAgo);
        universe.Git(universe.Store, "update-ref", "refs/other/keep", "HEAD");

        var swept = await JudgeClose.Local(universe.Store)(
            "close-sweep",
            new JsonObject { ["nonce"] = Guid.NewGuid().ToString("N") },
            default
        );

        swept["removed"]!.AsArray().Select(r => r!["nonce"]!.GetValue<string>()).Should().Equal(old);
        universe
            .Git(universe.Store, "for-each-ref", "--format=%(refname)")
            .Split('\n')
            .Should()
            .Contain([$"refs/reviewd/close/{fresh}/main", "refs/other/keep"])
            .And.NotContain($"refs/reviewd/close/{old}/main");
        Directory.Exists(Path.Combine(universe.Store, ".scratch", "reviewd-close", old)).Should().BeFalse();
        Directory.Exists(Path.Combine(universe.Store, ".scratch", "reviewd-close", fresh)).Should().BeTrue();
    }

    [SkippableFact]
    public async Task A_failed_close_step_names_the_step_and_the_git_error_not_a_sandbox()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        var dir = Directory.CreateTempSubdirectory("rj-close-nogit-").FullName;
        try
        {
            var prepare = () =>
                JudgeClose.Local(dir)(
                    "close-prepare",
                    new JsonObject
                    {
                        ["nonce"] = Guid.NewGuid().ToString("N"),
                        ["remote"] = Path.Combine(dir, "missing.git"),
                        ["reviewDir"] = "PRs/x",
                        ["judgment"] = 1,
                        ["rounds"] = new JsonArray(
                            new JsonObject { ["branch"] = "review/x", ["tip"] = new string('a', 40) }
                        ),
                    },
                    default
                );

            var failure = (await prepare.Should().ThrowAsync<InvalidOperationException>()).Which;

            // The first error is the cause (the fetch); the cleanup that fails after it in a non-repo comes second.
            failure.Message.Should().StartWith("close step close-prepare failed (exit 2): git fetch ");
            failure.Message.Should().NotContain("for-each-ref");
            failure.Message.Should().NotContain("Sandbox").And.NotContain("retained");
        }
        finally
        {
            RealGitFixture.ForceDelete(dir);
        }
    }

    [Fact]
    public void Close_help_lists_exit_6_for_a_main_that_kept_moving_and_130_for_ctrl_c()
    {
        var options = CliOptions.Parse(["judge", "close", "--help"]);
        var help = CliOptions.HelpFor(options.Command);

        var exitCodes = help[help.IndexOf("judge close exit codes:", StringComparison.Ordinal)..];
        exitCodes.Should().Contain("  6    main kept moving").And.Contain("  130  Ctrl+C");
        help.Should().Contain("only when exactly one completed final judgment exists");
    }

    private static string Escaped(string text) => text.Replace("\\", "\\\\").Replace("\"", "\\\"");

    // Each text as written, JSON-escaped once and twice.
    private static string[] Forms(string[] texts) =>
        [.. texts.SelectMany(t => new[] { t, Escaped(t), Escaped(Escaped(t)) })];

    // Runs the embedded JudgeSandbox.py's redact_secrets over each sample as one added line.
    private static async Task<(string Text, int Count)[]> RedactAsync(string python, string[] samples) =>
        [
            .. (
                await ReviewdJudgeTests.SandboxAsync(
                    python,
                    "[sandbox.redact_secrets(s, '') for s in data]",
                    new JsonArray([.. samples.Select(s => (JsonNode)s)])
                )
            )
                .AsArray()
                .Select(r => (r![0]!.GetValue<string>(), r[1]!.GetValue<int>())),
        ];

    // Runs the embedded JudgeSandbox.py's SECRET_PATTERN over each sample.
    private static async Task<bool[]> SecretMatchesAsync(string python, string[] samples) =>
        [
            .. (
                await ReviewdJudgeTests.SandboxAsync(
                    python,
                    "[bool(sandbox.SECRET_PATTERN.search(s)) for s in data]",
                    new JsonArray([.. samples.Select(s => (JsonNode)s)])
                )
            )
                .AsArray()
                .Select(m => m!.GetValue<bool>()),
        ];

    [Fact]
    public async Task Close_refusal_exits_1_like_judge_run()
    {
        var dir = Directory.CreateTempSubdirectory("rj-close-exit-").FullName;
        try
        {
            var db = Path.Combine(dir, "reviews.db");
            using (var connection = new SqliteConnection($"Data Source={db};Pooling=False"))
            {
                connection.Open();
                using var create = connection.CreateCommand();
                create.CommandText = "CREATE TABLE cache (key TEXT PRIMARY KEY, value TEXT NOT NULL)";
                create.ExecuteNonQuery();
            }
            var options = CliOptions.Parse([
                "judge",
                "close",
                "--repo",
                "O365Exchange/Weve_DA/Nova",
                "--pr",
                "5776213",
                "--db",
                db,
                "--store",
                dir,
            ]);

            var exit = await JudgeClose.RunAsync(options, default);

            exit.Should().Be(1, "no final judgment is a refusal, and refusals exit 1 like judge run; 2 is usage only");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            RealGitFixture.ForceDelete(dir);
        }
    }

    // ---- the two phases, on a real origin and store clone

    [SkippableFact]
    public async Task Close_phases_merge_every_round_and_the_later_round_wins_C1()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        // Git for Windows' defaults, and a store that marks files as text: close composes against main's bytes, so the
        // files prepare hands over must not get CRLF.
        universe.Git(universe.Store, "config", "core.autocrlf", "true");
        universe.Git(universe.Store, "config", "core.eol", "crlf");
        File.WriteAllText(Path.Combine(universe.Store, ".git", "info", "attributes"), "* text\n");
        var phase = JudgeClose.Local(universe.Store);

        var prepared = await phase("close-prepare", universe.PrepareArgs(3), default);

        prepared["status"]!.GetValue<string>().Should().Be("ready");
        prepared["main"]!.GetValue<string>().Should().Be(universe.Main);
        prepared["overridden"]!.AsArray().Select(p => p!.GetValue<string>()).Should().Equal("PRs/x/review.md");
        JudgeClose.OnMain(universe.Store, prepared).Read("KnowledgeBase/system/a.md").Should().Be("main entry\n");
        var closed = await phase("close-commit", universe.CommitArgs(prepared, push: true), default);

        closed["status"]!.GetValue<string>().Should().Be("closed");
        var commit = closed["commit"]!.GetValue<string>();
        universe.Git(universe.Origin, "rev-parse", "main").Should().Be(commit);
        universe
            .Git(universe.Origin, "rev-list", "--parents", "-n1", commit)
            .Split(' ')
            .Skip(1)
            .Should()
            .Equal(universe.Main, universe.Round1, universe.Round2);
        universe
            .Git(universe.Origin, "show", $"{commit}:PRs/x/review.md")
            .Should()
            .Be("round 2", "the later round wins");
        universe
            .Git(universe.Origin, "ls-tree", "--name-only", $"{commit}:PRs/x")
            .Split('\n')
            .Should()
            .Equal("CLOSING.md", "r1.md", "r2.md", "review.md");
        universe
            .Git(universe.Origin, "show", $"{commit}:KnowledgeBase/system/b.md")
            .Should()
            .Be("main moved", "main's own changes stay");
        universe
            .Git(universe.Origin, "log", "-1", "--format=%an <%ae>|%s", commit)
            .Should()
            .Be("Store Owner <owner@example.com>|close: X !1 (judgment 3)");
        universe.AssertClean(pushed: commit);
    }

    // Close copied every round file onto main: over the 1,246 merged, unjudged PRs that was 2.1 GB, 263 files over
    // 1 MiB. Main keeps what a review archive keeps; the rest stays on its round branch.
    [SkippableFact]
    public async Task Close_leaves_large_and_binary_round_files_and_their_older_versions_off_main()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        universe.AddToRound2("PRs/x/setup-context.json", new string('a', (1024 * 1024) + 1));
        universe.AddToRound2("PRs/x/at-limit.json", new string('b', 1024 * 1024));
        universe.AddToRound2("PRs/x/shot.png", "PNG\0pixels");
        // Round 1's small r1.md is replaced by round 2's large one: neither reaches main.
        universe.AddToRound2("PRs/x/r1.md", new string('c', 2 * 1024 * 1024));
        universe.AddToRound2("PRs/x/run.sh", "echo ok\n", mode: "100755");
        universe.AddToRound2("PRs/x/latest", "review.md", mode: "120000");
        var phase = JudgeClose.Local(universe.Store);

        var prepared = await phase("close-prepare", universe.PrepareArgs(3), default);

        prepared["status"]!.GetValue<string>().Should().Be("ready");
        prepared["keptOnBranch"]!
            .AsArray()
            .Select(f => $"{f!["path"]} {f["kind"]} {f["bytes"]} {f["branch"]}")
            .Should()
            .BeEquivalentTo(
                "PRs/x/latest link 9 review/x-2e69ca4b",
                "PRs/x/r1.md large 2097152 review/x-2e69ca4b",
                "PRs/x/setup-context.json large 1048577 review/x-2e69ca4b",
                "PRs/x/shot.png binary 10 review/x-2e69ca4b"
            );
        var closed = await phase("close-commit", universe.CommitArgs(prepared, push: true), default);

        closed["status"]!.GetValue<string>().Should().Be("closed");
        var commit = closed["commit"]!.GetValue<string>();
        universe
            .Git(universe.Origin, "ls-tree", "--name-only", $"{commit}:PRs/x")
            .Split('\n')
            .Should()
            .Equal("CLOSING.md", "at-limit.json", "r2.md", "review.md", "run.sh");
        universe
            .Git(universe.Origin, "ls-tree", commit, "PRs/x/run.sh")
            .Should()
            .StartWith("100755 ", "main keeps an executable as the archive does");
        universe.AssertClean(pushed: commit);
    }

    [SkippableFact]
    public async Task Close_excluded_winning_round_file_removes_an_older_main_version()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create(existingReview: "old main review");
        universe.AddToRound2("PRs/x/review.md", new string('a', (1024 * 1024) + 1));
        var phase = JudgeClose.Local(universe.Store);

        var prepared = await phase("close-prepare", universe.PrepareArgs(3), default);

        prepared["status"]!.GetValue<string>().Should().Be("ready");
        prepared["keptOnBranch"]!
            .AsArray()
            .Select(f => $"{f!["path"]} {f["kind"]} {f["bytes"]} {f["branch"]}")
            .Should()
            .Equal("PRs/x/review.md large 1048577 review/x-2e69ca4b");
        var closed = await phase("close-commit", universe.CommitArgs(prepared, push: true), default);

        closed["status"]!.GetValue<string>().Should().Be("closed");
        var commit = closed["commit"]!.GetValue<string>();
        universe.Git(universe.Origin, "ls-tree", "--name-only", commit, "PRs/x/review.md").Should().BeEmpty();
        universe.Git(universe.Origin, "show", $"{commit}:PRs/x/r1.md").Should().Be("1");
        universe.Git(universe.Origin, "show", $"{commit}:KnowledgeBase/system/b.md").Should().Be("main moved");
        universe.AssertClean(pushed: commit);
    }

    [SkippableFact]
    public async Task Close_prepare_says_already_closed_for_the_same_judgment_and_refuses_another()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        var closed = universe.CloseByHand(judgment: 3);
        var phase = JudgeClose.Local(universe.Store);

        var again = await phase("close-prepare", universe.PrepareArgs(3), default);
        var other = await phase("close-prepare", universe.PrepareArgs(4), default);

        again["status"]!.GetValue<string>().Should().Be("already-closed");
        other["reason"]!.GetValue<string>().Should().Contain("re-closing is not supported");
        universe.Git(universe.Origin, "rev-parse", "main").Should().Be(closed);
        universe.AssertClean();
    }

    private static JsonObject PruneArgs(
        Universe universe,
        string main,
        bool push,
        params (string Branch, string Tip)[] rounds
    ) =>
        new()
        {
            ["remote"] = universe.Origin,
            ["main"] = main,
            ["push"] = push,
            ["rounds"] = new JsonArray([
                .. rounds.Select(r => (JsonNode)new JsonObject { ["branch"] = r.Branch, ["tip"] = r.Tip }),
            ]),
        };

    private static string Statuses(JsonObject pruned) =>
        string.Join(
            "; ",
            pruned["branches"]!
                .AsArray()
                .Select(b => $"{b!["branch"]} {b["status"]}{(b["reason"] is { } why ? $" ({why})" : "")}")
        );

    [SkippableFact]
    public async Task Close_prune_deletes_each_round_main_holds_and_keeps_a_branch_that_moved()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        var closed = universe.CloseByHand(judgment: 3);
        var (round1, round2) = (universe.Round1, universe.Round2);
        universe.AddToRound2("PRs/x/late.md", "work after the judge");
        var phase = JudgeClose.Local(universe.Store);
        var args = PruneArgs(universe, closed, true, ("review/x", round1), ("review/x-2e69ca4b", round2));

        var pruned = await phase("close-prune", args, default);
        var again = await phase("close-prune", args, default);

        Statuses(pruned).Should().Be($"review/x deleted; review/x-2e69ca4b kept (it moved to {universe.Round2[..9]})");
        universe
            .Git(universe.Origin, "for-each-ref", "--format=%(refname) %(objectname)", "refs/heads/review")
            .Should()
            .Be($"refs/heads/review/x-2e69ca4b {universe.Round2}", "a moved branch keeps its new work");
        Statuses(again).Should().StartWith("review/x gone; ");
        universe.Git(universe.Origin, "rev-parse", "main").Should().Be(closed);
    }

    [SkippableFact]
    public async Task Close_prune_keeps_a_round_main_does_not_hold_and_a_preview_deletes_nothing()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        var phase = JudgeClose.Local(universe.Store);
        (string, string)[] rounds = [("review/x", universe.Round1), ("review/x-2e69ca4b", universe.Round2)];

        var unmerged = await phase("close-prune", PruneArgs(universe, universe.Main, true, rounds), default);
        var closed = universe.CloseByHand(judgment: 3);
        var preview = await phase("close-prune", PruneArgs(universe, closed, false, rounds), default);

        Statuses(unmerged)
            .Should()
            .Be(
                $"review/x kept (main {universe.Main[..9]} does not hold it); "
                    + $"review/x-2e69ca4b kept (main {universe.Main[..9]} does not hold it)"
            );
        Statuses(preview).Should().Be("review/x would-delete; review/x-2e69ca4b would-delete");
        universe
            .Git(universe.Origin, "for-each-ref", "--format=%(refname)", "refs/heads/review")
            .Split('\n')
            .Should()
            .Equal("refs/heads/review/x", "refs/heads/review/x-2e69ca4b");
    }

    // The delete's lease on the round's tip: a branch that moves after the prune's check (here, as the push connects)
    // is kept with its new work, not deleted.
    [SkippableFact]
    public async Task Close_prune_keeps_a_branch_that_moves_between_its_check_and_the_delete()
    {
        Skip.If(OperatingSystem.IsWindows(), "a shell script stands in for the remote's receive-pack");
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        var closed = universe.CloseByHand(judgment: 3);
        var receivePack = Path.Combine(universe.Store, ".git", "move-then-receive-pack");
        File.WriteAllText(
            receivePack,
            $"#!/bin/sh\ngit --git-dir='{universe.Origin}' update-ref refs/heads/review/x {universe.Round2}\n"
                + "exec git receive-pack \"$@\"\n"
        );
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(
                receivePack,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            );
        universe.Git(universe.Store, "config", "remote.origin.receivepack", receivePack);
        var phase = JudgeClose.Local(universe.Store);
        var args = PruneArgs(universe, closed, true, ("review/x", universe.Round1));
        args["remote"] = "origin";

        var pruned = await phase("close-prune", args, default);

        Statuses(pruned).Should().StartWith("review/x failed");
        universe
            .Git(universe.Origin, "rev-parse", "refs/heads/review/x")
            .Should()
            .Be(universe.Round2, "the lease keeps a branch that moved");
    }

    // A second close of one author's PR appends to the habits file an earlier close left on main: prepare puts main's
    // DeveloperLearnings in the files compose reads, or the write would replace the file and drop the earlier
    // PR's sections.
    [SkippableFact]
    public async Task Close_prepare_lets_a_second_close_append_to_the_authors_habits_on_main()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        var judgment = Judgment([], []);
        judgment["developerBehaviors"] = new JsonArray(Habit("closed-without-reply"));
        var path =
            $"DeveloperLearnings/{CodeReviewDaemon.Sample.Agents.DeveloperLearnings.DeveloperIdentity.SlugifyAuthor("jane.doe@contoso.com")}/review-behaviors.md";
        var earlier = JudgeClose
            .Compose(judgment, "Nova", "5776212", "2026-10-27", _ => null, "jane.doe@contoso.com")
            .Writes[path];
        universe.CommitOnMain(path, earlier);
        var phase = JudgeClose.Local(universe.Store);

        var prepared = await phase("close-prepare", universe.PrepareArgs(3), default);
        var plan = JudgeClose.Compose(
            judgment,
            "Nova",
            "5776213",
            "2026-10-28",
            JudgeClose.OnMain(universe.Store, prepared).Read,
            "jane.doe@contoso.com"
        );

        prepared["status"]!.GetValue<string>().Should().Be("ready");
        plan.Writes[path].Should().StartWith(earlier, "the earlier PR's section stays");
        plan.Writes[path].Should().Contain("<!-- judge-habit nova-5776213-closed-without-reply -->");
    }

    // A rerun after a close deleted the PR's round branches: prepare reads main's CLOSING.md before it fetches any
    // round, so it says already closed instead of failing to fetch a branch that is gone.
    [SkippableFact]
    public async Task Close_prepare_says_already_closed_after_the_round_branches_are_deleted()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        universe.CloseByHand(judgment: 3);
        universe.Git(
            universe.Store,
            "push",
            "-q",
            universe.Origin,
            ":refs/heads/review/x",
            ":refs/heads/review/x-2e69ca4b"
        );
        var phase = JudgeClose.Local(universe.Store);

        var again = await phase("close-prepare", universe.PrepareArgs(3), default);

        again["status"]!.GetValue<string>().Should().Be("already-closed");
        universe.Git(universe.Store, "for-each-ref", "refs/reviewd").Should().BeEmpty("close deletes its private refs");
    }

    [SkippableFact]
    public async Task Close_prepare_refuses_a_moved_round_and_a_PR_dir_changed_on_main()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        var phase = JudgeClose.Local(universe.Store);
        var moved = universe.PrepareArgs(3);
        moved["rounds"]![1]!["tip"] = universe.Main;

        var stale = await phase("close-prepare", moved, default);
        universe.CommitOnMain("PRs/x/note.md", "PR dir on main");
        var changed = await phase("close-prepare", universe.PrepareArgs(3), default);

        stale["reason"]!.GetValue<string>().Should().Contain("on the remote is");
        changed["reason"]!.GetValue<string>().Should().Contain("changed on main");
        universe.AssertClean();
    }

    // A round committed in the store and never pushed (11 merged PRs, October 2026) failed every close at its fetch.
    // Close reads it from the store: main gets its files, checked and redacted like any round's, and never its commit,
    // so text close did not check never reaches the remote. A rerun says already closed.
    [SkippableFact]
    public async Task Close_files_a_round_the_remote_never_had_from_the_store_without_pushing_its_commit()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        var local = universe.RoundOnlyInStore(("PRs/x/leak.sh", "curl \"$U?sig=abcdefghijklmnopqrstuvwxyz&se=1\"\n"));
        var raw = universe.Git(universe.Store, "rev-parse", $"{local["tip"]}:PRs/x/leak.sh");
        var phase = JudgeClose.Local(universe.Store);
        JsonObject Args(JsonObject args)
        {
            args["rounds"]!.AsArray().Add(local.DeepClone());
            return args;
        }

        var prepared = await phase("close-prepare", Args(universe.PrepareArgs(3)), default);
        var closed = await phase("close-commit", Args(universe.CommitArgs(prepared, push: true)), default);
        var again = await phase("close-prepare", Args(universe.PrepareArgs(3)), default);

        prepared["fromStore"]!.AsArray().Select(b => b!.GetValue<string>()).Should().Equal("review/x-3c0d1e2f");
        closed["status"]!.GetValue<string>().Should().Be("closed");
        var commit = closed["commit"]!.GetValue<string>();
        universe
            .Git(universe.Origin, "rev-list", "--parents", "-n1", commit)
            .Split(' ')
            .Skip(1)
            .Should()
            .Equal([universe.Main, universe.Round1, universe.Round2], "a round from the store is no parent");
        universe
            .Git(universe.Origin, "show", $"{commit}:PRs/x/leak.sh")
            .Should()
            .Be("curl \"$U?sig=**REDACTED**&se=1\"");
        universe
            .Git(universe.Origin, "cat-file", "--batch-check=%(objectname)", "--batch-all-objects")
            .Split('\n')
            .Should()
            .NotContain([local["tip"]!.GetValue<string>(), raw], "neither its commit nor its raw file was pushed");
        again["status"]!.GetValue<string>().Should().Be("already-closed");
        universe.AssertClean(pushed: commit);
    }

    // A store round's file main does not keep (a binary that wins over round 2's text on the same path) stays in the
    // store: prepare names that round for CLOSING.md, main drops the path, and origin gets neither the file nor its
    // commit.
    [SkippableFact]
    public async Task Close_keeps_a_store_rounds_binary_winner_off_main_and_off_the_remote()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        var local = universe.RoundOnlyInStore(("PRs/x/review.md", "binary\0round 3"));
        var blob = universe.Git(universe.Store, "rev-parse", $"{local["tip"]}:PRs/x/review.md");
        var phase = JudgeClose.Local(universe.Store);
        JsonObject Args(JsonObject args)
        {
            args["rounds"]!.AsArray().Add(local.DeepClone());
            return args;
        }

        var prepared = await phase("close-prepare", Args(universe.PrepareArgs(3)), default);
        var closed = await phase("close-commit", Args(universe.CommitArgs(prepared, push: true)), default);

        prepared["keptOnBranch"]!
            .ToJsonString()
            .Should()
            .Be("""[{"path":"PRs/x/review.md","branch":"review/x-3c0d1e2f","kind":"binary","bytes":14}]""");
        var commit = closed["commit"]!.GetValue<string>();
        universe
            .Git(universe.Origin, "ls-tree", "--name-only", $"{commit}:PRs/x")
            .Split('\n')
            .Should()
            .Equal(
                ["CLOSING.md", "r1.md", "r2.md"],
                "the winning file is the store round's binary, which main does not keep"
            );
        universe
            .Git(universe.Origin, "cat-file", "--batch-check=%(objectname)", "--batch-all-objects")
            .Split('\n')
            .Should()
            .NotContain([local["tip"]!.GetValue<string>(), blob]);
        universe.AssertClean(pushed: commit);
    }

    // The remote can be a URL with a user and password, or a credential in its query (access_token, sig, key, signature,
    // password, client_secret, X-Amz-Signature, X-Amz-Credential), including a value holding or starting with an
    // apostrophe and a name spelled with percent-encoding (api%5Fkey, %6Bey; %% in the ext command), brackets or
    // punctuation (k-e-y). When round discovery (git ls-remote) fails after main was fetched, prepare fails without
    // printing them, origin main does not move, and its private refs and scratch go.
    [SkippableFact]
    public async Task Close_prepare_fails_on_a_failed_round_discovery_without_printing_remote_credentials()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        Skip.If(OperatingSystem.IsWindows(), "the failing transport is a sh script");
        using var universe = Universe.Create();
        var args = universe.PrepareArgs(3);
        args["remote"] = universe.FailSecondConnection(
            "https://fake-user:FAKE-TOKEN-0000@example.invalid/store.git?access_token=FAKE-AT-1111&sig=FAKE-SIG-2222"
                + "&key=FAKE-KEY-3333&signature=FAKE-SN-4444&password=FAKE-PW'5555&client_secret=FAKE-CS-6666"
                + "&X-Amz-Signature=FAKE-AMZ-7777&X-Amz-Credential=FAKE-CRED-8888&db_password='FAKE-Q-9999"
                + "&api_key[]=FAKE-BR-1010&api%%5Fkey=FAKE-ENC-1111&%%6Bey=FAKE-ENC-1212&k-e-y=FAKE-NORM-1313"
        );

        var prepare = () => JudgeClose.Local(universe.Store)("close-prepare", args, default);

        var failure = (await prepare.Should().ThrowAsync<InvalidOperationException>()).Which;
        failure.Message.Should().StartWith("close step close-prepare failed (exit 2): git ls-remote ext::");
        failure
            .Message.Should()
            .Contain(
                "https://***@example.invalid/store.git?access_token=***&sig=***&key=***&signature=***&password=***"
                    + "&client_secret=***&X-Amz-Signature=***&X-Amz-Credential=***&db_password=***&api_key[]=***"
                    + "&api%%5Fkey=***&%%6Bey=***&k-e-y=***"
            );
        failure.Message.Should().NotContain("FAKE-").And.NotContain("fake-user");
        universe.Git(universe.Origin, "rev-parse", "main").Should().Be(universe.Main);
        universe.AssertClean();
    }

    // A query value can carry a URL of its own: redirect=https://h/x?token=..., next=/a?api_key=..., one
    // percent-encoded (%% in the ext command), or one mixing an encoded credential with a raw one (mix=). A credential
    // inside it is masked too, and a plain pair (ref=main) stays. Its own test: with the names above the error would pass the 400-character cap and hide what it checks.
    [SkippableFact]
    public async Task Close_prepare_fails_on_a_failed_round_discovery_without_printing_a_credential_nested_in_a_query_value()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        Skip.If(OperatingSystem.IsWindows(), "the failing transport is a sh script");
        using var universe = Universe.Create();
        var args = universe.PrepareArgs(3);
        args["remote"] = universe.FailSecondConnection(
            "https://h.invalid/s.git?redirect=https://h.invalid/x?token=FAKE-NEST-1111&next=/a?api_key=FAKE-NEXT-2222"
                + "&back=https%%3A%%2F%%2Fh.invalid%%2Fy%%3Fsig%%3DFAKE-ENC-3333"
                + "&mix=https%%3A%%2F%%2Fh.invalid%%2Fy%%3Fsig%%3DFAKE-MIX-4444?token=FAKE-MIX-5555&ref=main"
        );

        var prepare = () => JudgeClose.Local(universe.Store)("close-prepare", args, default);

        var failure = (await prepare.Should().ThrowAsync<InvalidOperationException>()).Which;
        failure.Message.Should().StartWith("close step close-prepare failed (exit 2): git ls-remote ext::");
        failure
            .Message.Should()
            .Contain(
                "https://h.invalid/s.git?redirect=https://h.invalid/x?token=***&next=/a?api_key=***&back=***&mix=***"
                    + "&ref=main"
            );
        failure.Message.Should().NotContain("FAKE-");
        universe.AssertClean();
    }

    // Query values nested 17 deep (n=x?n=...): past 16 the value is hidden whole. A chain whose every level is encoded
    // once more than the one holding it is masked in two forms per level, raw and decoded; without masked()'s cache 16
    // levels took over a second each, so twelve of them here would take far past the budget.
    [SkippableFact]
    public async Task Close_prepare_fails_on_a_failed_round_discovery_hiding_a_value_nested_past_16_levels_in_time()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        Skip.If(OperatingSystem.IsWindows(), "the failing transport is a sh script");
        static string Chain(int levels)
        {
            var chain = "ref=a%2Fb";
            for (var level = 1; level < levels; level++)
                chain = "x?n=" + chain.Replace("%", "%25", StringComparison.Ordinal);
            return chain;
        }
        using var universe = Universe.Create();
        var args = universe.PrepareArgs(3);
        var url = "https://h.invalid/s.git?n=" + Chain(17) + string.Concat(Enumerable.Repeat("&n=" + Chain(16), 12));
        args["remote"] = universe.FailSecondConnection(url.Replace("%", "%%", StringComparison.Ordinal));

        var prepare = () => JudgeClose.Local(universe.Store)("close-prepare", args, default);

        var clock = Stopwatch.StartNew();
        var failure = (await prepare.Should().ThrowAsync<InvalidOperationException>()).Which;
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "masking is cached, not redone twice per level");
        failure.Message.Should().StartWith("close step close-prepare failed (exit 2): git ls-remote ext::");
        failure
            .Message.Should()
            .Contain("https://h.invalid/s.git?n=" + string.Concat(Enumerable.Repeat("x?n=", 16)) + "***&n=x?n=");
        universe.AssertClean();
    }

    [SkippableFact]
    public async Task Close_prepare_refuses_a_round_neither_the_remote_nor_the_store_has()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        var args = universe.PrepareArgs(3);
        args["rounds"]!
            .AsArray()
            .Add(new JsonObject { ["branch"] = "review/x-3c0d1e2f", ["tip"] = new string('d', 40) });

        var refused = await JudgeClose.Local(universe.Store)("close-prepare", args, default);

        refused["reason"]!
            .GetValue<string>()
            .Should()
            .Be("review/x-3c0d1e2f is not on the remote, and this store does not have the judged round 3 (ddddddddd)");
        universe.AssertClean();
    }

    [SkippableFact]
    public async Task Close_prepare_does_not_fetch_inside_a_populated_submodule()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        var (round, submodule) = universe.PopulateSubmoduleAndBumpItsPin();
        var before = universe.Git(submodule, "for-each-ref", "--format=%(refname) %(objectname)");
        var phase = JudgeClose.Local(universe.Store);
        var args = universe.PrepareArgs(3);
        args["rounds"]!.AsArray().Add(round);

        var prepared = await phase("close-prepare", args, default);
        await phase(
            "close-commit",
            new JsonObject { ["nonce"] = args["nonce"]!.DeepClone(), ["abandon"] = true },
            default
        );

        prepared["status"]!.GetValue<string>().Should().Be("ready");
        universe
            .Git(submodule, "for-each-ref", "--format=%(refname) %(objectname)")
            .Should()
            .Be(before, "close fetches into the store's private refs only, never inside a submodule");
        universe.AssertClean();
    }

    [SkippableFact]
    public async Task Close_commit_pushes_nothing_when_main_moves_after_the_fetch_C3()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        var phase = JudgeClose.Local(universe.Store);

        var prepared = await phase("close-prepare", universe.PrepareArgs(3), default);
        universe.CommitOnMain("KnowledgeBase/system/c.md", "other writer");
        var pushed = await phase("close-commit", universe.CommitArgs(prepared, push: true), default);

        pushed["status"]!.GetValue<string>().Should().Be("main-moved");
        pushed["detail"]!
            .GetValue<string>()
            .Should()
            .StartWith("! [rejected]", "the JSON line carries git's one rejected line, not a tail cut mid-word")
            .And.NotContain("\n");
        universe.Git(universe.Origin, "log", "-1", "--format=%s", "main").Should().Be("other writer");
        universe.AssertClean();
    }

    // Two closes on one store (shard lanes) can push main at once. The server then refuses the loser's stale update, in
    // git's words from a local remote and in GitHub's; that is main moving, so close fetches and composes again. A hook
    // that declines the push is not.
    [SkippableFact]
    public async Task A_push_that_lost_main_to_a_concurrent_push_reads_as_main_moved()
    {
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no python3 on PATH");

        var moved = await ReviewdJudgeTests.SandboxAsync(
            python!,
            "[bool(sandbox.MAIN_MOVED.search(s)) for s in data]",
            new JsonArray(
                " ! [rejected]        5f1c2e9 -> main (fetch first)",
                " ! [rejected]        5f1c2e9 -> main (non-fast-forward)",
                " ! [remote rejected] 5f1c2e9 -> main (incorrect old value provided)",
                " ! [remote rejected] main -> main (cannot lock ref 'refs/heads/main': is at 1111111 but expected 2222222)",
                " ! [remote rejected] main -> main (pre-receive hook declined)",
                " ! [remote rejected] main -> main (protected branch hook declined)"
            )
        );

        moved.ToJsonString().Should().Be("[true,true,true,true,false,false]");
    }

    // The same race through close-commit: another writer moves main while origin applies the push, so git itself saw
    // no stale tip. Close pushes nothing and says main moved, with git's one rejected line as the detail.
    [SkippableFact]
    public async Task Close_commit_says_main_moved_when_main_moves_while_the_push_is_applied()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        var version = universe
            .Git(universe.Store, "--version")
            .Split(' ')[2] // "git version 2.53.0"
            .Split('.')
            .Take(2)
            .Select(part => int.Parse(part, System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();
        Skip.If(
            new Version(version[0], version[1]) < new Version(2, 51),
            "git before 2.51 words the race 'failed to update ref'; GitHub and later git name the old value"
        );
        var phase = JudgeClose.Local(universe.Store);
        var prepared = await phase("close-prepare", universe.PrepareArgs(3), default);
        universe.MoveMainWhileThePushIsApplied();

        var pushed = await phase("close-commit", universe.CommitArgs(prepared, push: true), default);

        pushed["status"]!.GetValue<string>().Should().Be("main-moved");
        pushed["detail"]!
            .GetValue<string>()
            .Should()
            .StartWith("! [remote rejected]")
            .And.EndWith("(incorrect old value provided)")
            .And.NotContain("\n");
        universe.Git(universe.Origin, "log", "-1", "--format=%s", "main").Should().Be("other writer");
        universe.AssertClean();
    }

    // A hook that declines the push is not main moving: close fails and says why, and main keeps no close.
    [SkippableFact]
    public async Task Close_commit_fails_when_a_hook_declines_the_push()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        var phase = JudgeClose.Local(universe.Store);
        var prepared = await phase("close-prepare", universe.PrepareArgs(3), default);
        var main = universe.Git(universe.Origin, "rev-parse", "main");
        universe.DeclineThePush();

        var commit = () => phase("close-commit", universe.CommitArgs(prepared, push: true), default);

        var failure = (await commit.Should().ThrowAsync<InvalidOperationException>()).Which;
        failure
            .Message.Should()
            .StartWith("close step close-commit failed (exit 2): push failed (1): ! [remote rejected] ")
            .And.Contain("(pre-receive hook declined)");
        universe.Git(universe.Origin, "rev-parse", "main").Should().Be(main);
        universe.AssertClean();
    }

    [SkippableFact]
    public async Task Close_commit_says_closed_when_another_writer_built_on_it_before_the_check()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        var phase = JudgeClose.Local(universe.Store);
        var prepared = await phase("close-prepare", universe.PrepareArgs(3), default);
        universe.BuildOnMainRightAfterThePush();

        var closed = await phase("close-commit", universe.CommitArgs(prepared, push: true), default);

        closed["status"]!.GetValue<string>().Should().Be("closed");
        universe.Git(universe.Origin, "rev-parse", "main^").Should().Be(closed["commit"]!.GetValue<string>());
        universe.AssertClean(pushed: closed["commit"]!.GetValue<string>());
    }

    // git accepted the push, so a failed read of main after it is not a plain git failure: the close landed, and the
    // line does not say "failed" up front. The remote pushes to origin but reads from a missing path, so ls-remote
    // fails after the push.
    [SkippableFact]
    public async Task Close_commit_says_a_push_it_cannot_read_back_was_accepted_but_not_confirmed()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        var phase = JudgeClose.Local(universe.Store);
        var prepared = await phase("close-prepare", universe.PrepareArgs(3), default);
        var args = universe.CommitArgs(prepared, push: true);
        args["remote"] = universe.SplitRemote(fetchUrl: universe.Origin + "-missing");

        var commit = () => phase("close-commit", args, default);

        var failure = (await commit.Should().ThrowAsync<InvalidOperationException>()).Which;
        var landed = universe.Git(universe.Origin, "rev-parse", "main");
        universe.Git(universe.Origin, "log", "-1", "--format=%s", landed).Should().Be("close: X !1 (judgment 3)");
        failure
            .Message.Should()
            .StartWith(
                $"close: push accepted but not confirmed (exit 2): the push of {landed[..9]} was accepted but not "
                    + "confirmed: git ls-remote failed ("
            )
            .And.Contain("; run close again: it says already closed.");
        universe.AssertClean();
    }

    // The other read: ls-remote shows a main without the close (the store's own), and the fetch that would confirm
    // it cannot write its private ref, which a ref below it blocks.
    [SkippableFact]
    public async Task Close_commit_says_accepted_but_not_confirmed_when_the_confirming_fetch_fails()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        var phase = JudgeClose.Local(universe.Store);
        var prepared = await phase("close-prepare", universe.PrepareArgs(3), default);
        var args = universe.CommitArgs(prepared, push: true);
        args["remote"] = universe.SplitRemote(fetchUrl: universe.Store);
        universe.Git(universe.Store, "update-ref", $"refs/reviewd/close/{args["nonce"]}/after/blocker", "HEAD");

        var commit = () => phase("close-commit", args, default);

        var failure = (await commit.Should().ThrowAsync<InvalidOperationException>()).Which;
        universe.Git(universe.Origin, "log", "-1", "--format=%s", "main").Should().Be("close: X !1 (judgment 3)");
        failure
            .Message.Should()
            .StartWith("close: push accepted but not confirmed (exit 2): the push of ")
            .And.Contain(" was accepted but not confirmed: git fetch failed (")
            .And.Contain("; run close again: it says already closed.");
        universe.AssertClean();
    }

    // A credential in text close adds is filed as **REDACTED**: main never gets the value, and the close goes on. The
    // JSON names the path and a count, never the value.
    [SkippableFact]
    public async Task Close_commit_files_a_credential_it_adds_as_REDACTED_C11()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        var phase = JudgeClose.Local(universe.Store);

        var prepared = await phase("close-prepare", universe.PrepareArgs(3), default);
        var args = universe.CommitArgs(prepared, push: true);
        File.AppendAllText(
            Path.Combine(universe.Store, prepared["scratch"]!.GetValue<string>(), "CLOSING.md"),
            "Endpoint=https;AccountKey=abc;x\n"
        );
        var closed = await phase("close-commit", args, default);

        closed["status"]!.GetValue<string>().Should().Be("closed");
        closed["redacted"]!.ToJsonString().Should().Be("""[{"path":"PRs/x/CLOSING.md","count":1}]""");
        closed.ToJsonString().Should().NotContain("AccountKey");
        universe
            .Git(universe.Origin, "show", "main:PRs/x/CLOSING.md")
            .Should()
            .EndWith("Endpoint=https;**REDACTED**;x");
        universe.AssertClean(pushed: closed["commit"]!.GetValue<string>());
    }

    [SkippableFact]
    public async Task Close_commit_scans_only_the_text_it_adds_not_old_text_on_main_C11()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        const string Entry = "KnowledgeBase/security/old.md";
        universe.CommitOnMain(Entry, "Authorization: Bearer abcdefghijklmnopqrstuvwxyz0123");
        var phase = JudgeClose.Local(universe.Store);

        var prepared = await phase("close-prepare", universe.PrepareArgs(3), default);
        var args = universe.CommitArgs(prepared, push: false);
        universe.AppendOnMain(prepared, args, Entry, "\n\nA clean appended lesson.\n");
        var planned = await phase("close-commit", args, default);

        planned["status"]!.GetValue<string>().Should().Be("planned", "the token-like text was already on main");
        universe.AssertClean();
    }

    // An overlaid round file is text close adds too. Its mode stays, and only the lines main lacks change.
    [SkippableFact]
    public async Task Close_commit_redacts_a_secret_in_a_round_file_it_overlays_C11()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        universe.AddToRound2("PRs/x/leak.sh", "#!/bin/sh\ncurl \"$U?sig=abcdefghijklmnopqrstuvwxyz&se=1\"\n", "100755");
        var phase = JudgeClose.Local(universe.Store);

        var prepared = await phase("close-prepare", universe.PrepareArgs(3), default);
        var closed = await phase("close-commit", universe.CommitArgs(prepared, push: true), default);

        closed["status"]!.GetValue<string>().Should().Be("closed", "an overlaid round file is text close adds");
        closed["redacted"]!.ToJsonString().Should().Be("""[{"path":"PRs/x/leak.sh","count":1}]""");
        universe
            .Git(universe.Origin, "show", "main:PRs/x/leak.sh")
            .Should()
            .Be("#!/bin/sh\ncurl \"$U?sig=**REDACTED**&se=1\"");
        universe.Git(universe.Origin, "ls-tree", "main", "PRs/x/leak.sh").Should().StartWith("100755 blob ");
        universe.AssertClean(pushed: closed["commit"]!.GetValue<string>());
    }

    // A quoted or spaced value goes whole, up to its closing quote, and a JSON-escaped newline before a password or a
    // SAS goes with it, so the filed JSON still parses. A doubled or escaped quote, or a space after the quote, before
    // an AccountKey goes too, and so does a value on the next line with a letter or digit after a marker that ends
    // one, short or not, behind a list marker or after a fence. Main gets neither the value nor any part of it.
    [SkippableTheory]
    [InlineData("PRs/x/conn.md", "AccountKey=\"AKIAFAKEFAKE1234567890FAKE\";x", "**REDACTED**\";x", "AKIAFAKE")]
    [InlineData("PRs/x/sas.md", "SharedAccessSignature: 'sv=2022&sig=FAKEFAKEFAKE'", "**REDACTED**'", "FAKEFAKE")]
    [InlineData("PRs/x/pw.md", "\"password\": \"FakePassw0rd99 two\"", "\"password\": \"**REDACTED**\"", "two")]
    [InlineData("PRs/x/space.md", "AccountKey=\" AKIAFAKEFAKE1234567890FAKE\"", "**REDACTED**\"", "AKIAFAKE")]
    [InlineData("PRs/x/doubled.md", "AccountKey=''AKIAFAKEFAKE1234567890FAKE'", "**REDACTED**'", "AKIAFAKE")]
    [InlineData("PRs/x/escaped.md", "x = \"AccountKey=\\\" AKIAFAKE1234\\\"\"", "x = \"**REDACTED**\\\"\"", "AKIAFAKE")]
    [InlineData("PRs/x/next.md", "AccountKey=\nFAKE1234567890", "**REDACTED**\n**REDACTED**", "FAKE1234567890")]
    [InlineData(
        "PRs/x/list.md",
        "AccountKey=\n```\n- FAKE1234567890",
        "**REDACTED**\n```\n- **REDACTED**",
        "FAKE1234567890"
    )]
    [InlineData(
        "PRs/x/next-sas.md",
        "SharedAccessSignature=\n\n  FAKEFAKEFAKEFAKEFAKE x",
        "**REDACTED**\n\n  **REDACTED**",
        "FAKEFAKE"
    )]
    [InlineData(
        "PRs/x/key.json",
        """{"e": "SharedAccessSignature=\nsv=2022&sig=FAKEFAKE"}""",
        """{"e": "**REDACTED**"}""",
        "FAKEFAKE"
    )]
    [InlineData(
        "PRs/x/notes.json",
        """{"evidence": "password=\nFakePassword99"}""",
        """{"evidence": "password=**REDACTED**"}""",
        "FakePassword99"
    )]
    public async Task Close_commit_files_a_quoted_or_escaped_credential_without_any_of_its_value(
        string path,
        string text,
        string filed,
        string value
    )
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        universe.AddToRound2(path, text);
        var phase = JudgeClose.Local(universe.Store);

        var prepared = await phase("close-prepare", universe.PrepareArgs(3), default);
        var closed = await phase("close-commit", universe.CommitArgs(prepared, push: true), default);

        closed["status"]!.GetValue<string>().Should().Be("closed");
        var onMain = universe.Git(universe.Origin, "show", $"main:{path}");
        onMain.Should().Be(filed).And.NotContain(value);
        universe.AssertClean(pushed: closed["commit"]!.GetValue<string>());
    }

    // A round's own CLOSING.md (from an earlier, refused close) is replaced by the one this close composes, even when
    // the round's copy needed redacting: each path is redacted from the source it is committed from.
    [SkippableFact]
    public async Task Close_commit_files_its_own_CLOSING_md_over_a_redacted_one_in_a_round()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        universe.AddToRound2("PRs/x/CLOSING.md", "old close\npassword=FakeRoundPass99\n");
        var phase = JudgeClose.Local(universe.Store);

        var prepared = await phase("close-prepare", universe.PrepareArgs(3), default);
        var closed = await phase("close-commit", universe.CommitArgs(prepared, push: true), default);

        closed["status"]!.GetValue<string>().Should().Be("closed");
        closed["redacted"].Should().BeNull("the CLOSING.md this close files holds no credential");
        universe
            .Git(universe.Origin, "show", "main:PRs/x/CLOSING.md")
            .Should()
            .Be("<!-- reviewd-close judgment=3 review=x -->");
        universe.AssertClean(pushed: closed["commit"]!.GetValue<string>());
    }

    // A round file holding a test of bad key input (a PEM header over "not base64!", as MCQdbDEV !11529's diff has) is
    // filed byte for byte with nothing redacted: the close is not refused.
    [SkippableFact]
    public async Task Close_commit_files_a_fake_private_key_fixture_unchanged()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        universe.AddToRound2("PRs/x/fixture.patch", "+    " + FakeKeyFixture);
        var phase = JudgeClose.Local(universe.Store);

        var prepared = await phase("close-prepare", universe.PrepareArgs(3), default);
        var closed = await phase("close-commit", universe.CommitArgs(prepared, push: true), default);

        closed["status"]!.GetValue<string>().Should().Be("closed");
        closed["redacted"].Should().BeNull("a header too short to hold a key is no credential");
        universe.Git(universe.Origin, "show", "main:PRs/x/fixture.patch").Should().Be("+    " + FakeKeyFixture);
        universe.AssertClean(pushed: closed["commit"]!.GetValue<string>());
    }

    // A private key is not redacted: close never files one, and no single line holds a match that spans two. A round
    // file with either stays off main in its round's commit, as a large one does, and the rest closes: in December 14
    // closes were refused whole for a test fixture's key or a vendored file in a review's scratch copy of the source.
    // A private key on the line after a marker is still one.
    [SkippableTheory]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----\n" + KeyBody + "\n", "holds a private key")]
    [InlineData("Authorization: Bearer\nabcdefghijklmnopqrstuvwxyz0123\n", "matches a credential pattern across lines")]
    [InlineData("AccountKey=\n-----BEGIN RSA PRIVATE KEY-----\n" + KeyBody + "\n", "holds a private key")]
    public async Task Close_leaves_a_round_file_with_a_credential_it_cannot_redact_off_main(string text, string why)
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        universe.AddToRound2("PRs/x/leak.md", text);
        var phase = JudgeClose.Local(universe.Store);

        var prepared = await phase("close-prepare", universe.PrepareArgs(3), default);

        prepared["keptOnBranch"]!
            .AsArray()
            .Select(f => $"{f!["path"]} {f["kind"]} {f["branch"]}")
            .Should()
            .Equal($"PRs/x/leak.md {why} review/x-2e69ca4b");
        var closed = await phase("close-commit", universe.CommitArgs(prepared, push: true), default);

        closed["status"]!.GetValue<string>().Should().Be("closed");
        var commit = closed["commit"]!.GetValue<string>();
        universe
            .Git(universe.Origin, "ls-tree", "--name-only", $"{commit}:PRs/x")
            .Split('\n')
            .Should()
            .Equal("CLOSING.md", "r1.md", "r2.md", "review.md");
        universe.AssertClean(pushed: commit);
    }

    // The judge's own files are filed whole or not at all: one close cannot redact refuses the close.
    [SkippableFact]
    public async Task Close_commit_refuses_a_judge_written_file_with_a_credential_it_cannot_redact()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        const string Written = "PRs/x/judgment-3/judgment.md";
        Directory.CreateDirectory(Path.Combine(universe.Store, "PRs/x/judgment-3"));
        File.WriteAllText(Path.Combine(universe.Store, Written), "-----BEGIN RSA PRIVATE KEY-----\n" + KeyBody + "\n");
        universe.Rebaseline();
        var phase = JudgeClose.Local(universe.Store);

        var prepared = await phase("close-prepare", universe.PrepareArgs(3), default);
        var args = universe.CommitArgs(prepared, push: true);
        args["files"]!.AsArray().Add(new JsonObject { ["path"] = Written, ["source"] = Written });
        var refused = await phase("close-commit", args, default);

        refused["status"]!.GetValue<string>().Should().Be("refused");
        refused["reason"]!.GetValue<string>().Should().Be($"{Written} holds a private key; nothing was committed");
        universe.Git(universe.Origin, "rev-parse", "main").Should().Be(universe.Main);
        universe.AssertClean();
    }

    // The judge's own outputs are JSON, where a quoted value comes escaped. The redacted copy keeps the escapes, so
    // the filed judgment.json still parses; the judge's local file is not changed.
    [SkippableFact]
    public async Task Close_commit_redacts_an_escaped_quoted_password_in_a_judgment_and_keeps_its_JSON_valid()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        const string Judgment = "PRs/x/judgment-3/judgment.json";
        Directory.CreateDirectory(Path.Combine(universe.Store, "PRs/x/judgment-3"));
        File.WriteAllText(
            Path.Combine(universe.Store, Judgment),
            """{"issues": [{"evidence": "password = \"Sup3rS3cret99\""}]}"""
        );
        universe.Rebaseline();
        var phase = JudgeClose.Local(universe.Store);

        var prepared = await phase("close-prepare", universe.PrepareArgs(3), default);
        var args = universe.CommitArgs(prepared, push: true);
        args["files"]!.AsArray().Add(new JsonObject { ["path"] = Judgment, ["source"] = Judgment });
        var closed = await phase("close-commit", args, default);

        closed["redacted"]!.ToJsonString().Should().Be($$"""[{"path":"{{Judgment}}","count":1}]""");
        var filed = universe.Git(universe.Origin, "show", $"main:{Judgment}");
        filed.Should().Be("""{"issues": [{"evidence": "password = \"**REDACTED**\""}]}""");
        JsonNode.Parse(filed)!["issues"]![0]!["evidence"]!
            .GetValue<string>()
            .Should()
            .Be("password = \"**REDACTED**\"");
        File.ReadAllText(Path.Combine(universe.Store, Judgment)).Should().Contain("Sup3rS3cret99");
        universe.AssertClean(pushed: closed["commit"]!.GetValue<string>());
    }

    // Close copies every file the judge wrote besides its inputs. Main keeps only what a review archive keeps.
    [SkippableTheory]
    [InlineData("notes.bin", "large")]
    [InlineData("shot.png", "binary")]
    public async Task Close_commit_refuses_a_judge_written_file_main_does_not_keep(string name, string kind)
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        var written = $"PRs/x/judgment-3/{name}";
        Directory.CreateDirectory(Path.Combine(universe.Store, "PRs/x/judgment-3"));
        File.WriteAllText(
            Path.Combine(universe.Store, written),
            kind == "large" ? new string('a', (1024 * 1024) + 1) : "PNG\0pixels"
        );
        universe.Rebaseline();
        var phase = JudgeClose.Local(universe.Store);

        var prepared = await phase("close-prepare", universe.PrepareArgs(3), default);
        var args = universe.CommitArgs(prepared, push: true);
        args["files"]!.AsArray().Add(new JsonObject { ["path"] = written, ["source"] = written });
        var refused = await phase("close-commit", args, default);

        refused["status"]!.GetValue<string>().Should().Be("refused");
        refused["reason"]!
            .GetValue<string>()
            .Should()
            .Be($"{written} is {kind}: main keeps only text files up to 1 MiB; nothing was committed");
        universe.Git(universe.Origin, "rev-parse", "main").Should().Be(universe.Main);
        universe.AssertClean();
    }

    // A missing prepared index reads as an empty one: the tree would hold only this close's files, and a plain push
    // of it still descends from main.
    [SkippableFact]
    public async Task Close_commit_refuses_when_its_prepared_index_is_gone()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        var phase = JudgeClose.Local(universe.Store);

        var prepared = await phase("close-prepare", universe.PrepareArgs(3), default);
        var args = universe.CommitArgs(prepared, push: true);
        File.Delete(Path.Combine(universe.Store, prepared["scratch"]!.GetValue<string>(), "index"));
        var refused = await phase("close-commit", args, default);

        refused["status"]!.GetValue<string>().Should().Be("refused");
        refused["reason"]!.GetValue<string>().Should().Contain("prepared index is gone");
        universe.Git(universe.Origin, "rev-parse", "main").Should().Be(universe.Main);
        universe.AssertClean();
    }

    [SkippableFact]
    public async Task Close_commit_refuses_a_tree_that_drops_a_path_on_main_outside_the_PR_dir()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = Universe.Create();
        var phase = JudgeClose.Local(universe.Store);

        var prepared = await phase("close-prepare", universe.PrepareArgs(3), default);
        var args = universe.CommitArgs(prepared, push: true);
        var drop = new ProcessStartInfo("git") { WorkingDirectory = universe.Store, RedirectStandardError = true };
        drop.Environment["GIT_INDEX_FILE"] = Path.Combine(
            universe.Store,
            prepared["scratch"]!.GetValue<string>(),
            "index"
        );
        foreach (var arg in new[] { "rm", "-q", "--cached", "KnowledgeBase/system/a.md" })
            drop.ArgumentList.Add(arg);
        using (var git = Process.Start(drop)!)
        {
            var error = await git.StandardError.ReadToEndAsync();
            await git.WaitForExitAsync();
            git.ExitCode.Should().Be(0, error);
        }
        var refused = await phase("close-commit", args, default);

        refused["status"]!.GetValue<string>().Should().Be("refused");
        refused["reason"]!.GetValue<string>().Should().Contain("KnowledgeBase/system/a.md");
        universe.Git(universe.Origin, "rev-parse", "main").Should().Be(universe.Main);
        universe.AssertClean();
    }

    /// <summary>A bare origin with main and two sibling review rounds of PRs/x, and a store clone of it.</summary>
    internal sealed class Universe : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "rj-close-" + Guid.NewGuid().ToString("N"));
        private string _nonce = "";
        private string _baseline = "";
        private string _tracking = "";

        public string Origin => Path.Combine(_root, "origin.git");
        public string Store => Path.Combine(_root, "store");
        private string Seed => Path.Combine(_root, "seed");
        public string Main { get; private set; } = "";
        public string Round1 { get; private set; } = "";
        public string Round2 { get; private set; } = "";

        public static Universe Create(string? existingReview = null)
        {
            var u = new Universe();
            Directory.CreateDirectory(u._root);
            u.Git(u._root, "init", "-q", "--bare", "--initial-branch=main", "origin.git");
            u.Git(u._root, "init", "-q", "--initial-branch=main", "seed");
            var basis = u.Commit("KnowledgeBase/system/a.md", "main entry\n", "base");
            if (existingReview is not null)
                basis = u.Commit("PRs/x/review.md", existingReview, "existing review on main");
            u.Round1 = u.Branch("review/x", basis, ("PRs/x/review.md", "round 1"), ("PRs/x/r1.md", "1"));
            u.Round2 = u.Branch("review/x-2e69ca4b", basis, ("PRs/x/review.md", "round 2"), ("PRs/x/r2.md", "2"));
            u.Git(u.Seed, "checkout", "-q", "main");
            u.Main = u.Commit("KnowledgeBase/system/b.md", "main moved", "main moved");
            u.Git(u.Seed, "push", "-q", u.Origin, "main", "review/x", "review/x-2e69ca4b");
            u.Git(u._root, "clone", "-q", u.Origin, "store");
            u.Git(u.Store, "config", "user.name", "Store Owner");
            u.Git(u.Store, "config", "user.email", "owner@example.com");
            u.Rebaseline();
            return u;
        }

        /// <summary>
        /// Records the store's HEAD, local main, index, status and refs; AssertClean compares against it. origin/main
        /// (and origin/HEAD, which points at it) is recorded apart, because a push may move it.
        /// </summary>
        public void Rebaseline() => (_baseline, _tracking) = (Fingerprint(), Tracking());

        private string Tracking() => Git(Store, "rev-parse", "refs/remotes/origin/main");

        private string Fingerprint() =>
            string.Join(
                '\n',
                "HEAD " + Git(Store, "rev-parse", "HEAD"),
                "main " + Git(Store, "rev-parse", "refs/heads/main"),
                "index "
                    + Convert.ToHexStringLower(
                        System.Security.Cryptography.SHA256.HashData(
                            File.ReadAllBytes(Path.Combine(Store, ".git", "index"))
                        )
                    ),
                "status " + Git(Store, "--no-optional-locks", "status", "--porcelain=v1", "-uall"),
                "refs "
                    + string.Join(
                        '\n',
                        Git(Store, "for-each-ref", "--format=%(refname) %(objectname)")
                            .Split('\n')
                            .Where(r =>
                                !r.StartsWith("refs/remotes/origin/HEAD ", StringComparison.Ordinal)
                                && !r.StartsWith("refs/remotes/origin/main ", StringComparison.Ordinal)
                            )
                    )
            );

        public JsonObject PrepareArgs(int judgment)
        {
            _nonce = Guid.NewGuid().ToString("N");
            return new JsonObject
            {
                ["nonce"] = _nonce,
                ["remote"] = Origin,
                ["reviewDir"] = "PRs/x",
                ["judgment"] = judgment,
                ["rounds"] = Rounds(),
            };
        }

        public JsonObject CommitArgs(JsonObject prepared, bool push)
        {
            File.WriteAllText(
                Path.Combine(Store, prepared["scratch"]!.GetValue<string>(), "CLOSING.md"),
                "<!-- reviewd-close judgment=3 review=x -->\n"
            );
            return new()
            {
                ["nonce"] = _nonce,
                ["remote"] = Origin,
                ["main"] = prepared["main"]!.DeepClone(),
                ["rounds"] = Rounds(),
                ["fromStore"] = prepared["fromStore"]!.DeepClone(),
                ["files"] = new JsonArray(
                    new JsonObject { ["path"] = "PRs/x/CLOSING.md", ["source"] = $"{prepared["scratch"]}/CLOSING.md" }
                ),
                ["message"] = "close: X !1 (judgment 3)",
                ["push"] = push,
                ["reviewDir"] = "PRs/x",
            };
        }

        private JsonArray Rounds() =>
            new(
                new JsonObject { ["branch"] = "review/x", ["tip"] = Round1 },
                new JsonObject { ["branch"] = "review/x-2e69ca4b", ["tip"] = Round2 }
            );

        /// <summary>
        /// Commits round review/x-3c0d1e2f (off main's base, with <paramref name="files" />) and fetches it into the
        /// store's own branch, never pushing it: the remote has neither the branch nor its objects. Returns it as a
        /// round.
        /// </summary>
        public JsonObject RoundOnlyInStore(params (string Path, string Content)[] files)
        {
            var tip = Branch("review/x-3c0d1e2f", Git(Seed, "rev-parse", "main~1"), files);
            Git(Seed, "checkout", "-q", "main");
            Git(Store, "fetch", "-q", Seed, "review/x-3c0d1e2f:review/x-3c0d1e2f");
            Rebaseline();
            return new JsonObject { ["branch"] = "review/x-3c0d1e2f", ["tip"] = tip };
        }

        /// <summary>
        /// A remote URL (git's ext transport, allowed in the store) that serves origin on the first connection and fails
        /// every later one, naming <paramref name="decoy" /> in its error as git names a URL it cannot reach. Close's
        /// main fetch is the first connection, its round discovery the second.
        /// </summary>
        public string FailSecondConnection(string decoy)
        {
            var script = Path.Combine(_root, "flaky.sh");
            File.WriteAllText(
                script,
                """
                #!/bin/sh
                n=$(cat "$0.count" 2>/dev/null || echo 0)
                echo $((n + 1)) > "$0.count"
                if [ "$n" -gt 0 ]; then
                    echo "fatal: unable to access '$3/': The requested URL returned error: 503" >&2
                    exit 128
                fi
                exec git "$1" "$2"

                """.Replace("\r\n", "\n", StringComparison.Ordinal)
            );
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Git(Store, "config", "protocol.ext.allow", "always");
            return $"ext::{script} %s {Origin} {decoy}";
        }

        public void CommitOnMain(string path, string message)
        {
            Commit(path, message, message);
            Git(Seed, "push", "-q", Origin, "main");
        }

        /// <summary>
        /// Files main's <paramref name="path" /> with <paramref name="added" /> appended, as close does: the new text
        /// goes in a numbered file in prepare's scratch, and <paramref name="args" /> lists it.
        /// </summary>
        public void AppendOnMain(JsonObject prepared, JsonObject args, string path, string added)
        {
            var scratch = prepared["scratch"]!.GetValue<string>();
            var files = args["files"]!.AsArray();
            var source = $"{scratch}/out/{files.Count}";
            Directory.CreateDirectory(Path.Combine(Store, scratch, "out"));
            File.WriteAllText(Path.Combine(Store, source), JudgeClose.OnMain(Store, prepared).Read(path) + added);
            files.Add(new JsonObject { ["path"] = path, ["source"] = source });
        }

        /// <summary>
        /// Commits <paramref name="files" /> on main through the seed's index alone and pushes it: folders that differ
        /// only in case (MCQdbDEV and mcqdbdev) cannot share a Windows working tree. They are marked skip-worktree, so a
        /// later commit's add -A keeps them. Each blob holds <paramref name="files" />' bytes as given (no filters), so
        /// a CRLF file stays CRLF on main.
        /// </summary>
        public void CommitOnMainInIndexOnly(params (string Path, string Content)[] files)
        {
            var blob = Path.Combine(_root, "blob");
            foreach (var (path, content) in files)
            {
                File.WriteAllText(blob, content);
                var id = Git(Seed, "hash-object", "-w", "--no-filters", blob);
                Git(Seed, "-c", "core.ignorecase=false", "update-index", "--add", "--cacheinfo", $"100644,{id},{path}");
                Git(Seed, "-c", "core.ignorecase=false", "update-index", "--skip-worktree", "--", path);
            }
            Git(Seed, "commit", "-q", "-m", "case variants");
            Git(Seed, "push", "-q", Origin, "main");
        }

        /// <summary>
        /// Adds a file to round 2 and pushes it. A <paramref name="mode"/> (100755, or 120000 with the link target as
        /// <paramref name="content"/>) goes into the index as is, with no file on disk, so no filesystem symlink is needed.
        /// </summary>
        public void AddToRound2(string path, string content, string? mode = null)
        {
            Git(Seed, "checkout", "-q", "review/x-2e69ca4b");
            if (mode is null)
                Round2 = Commit(path, content, "round 2 again");
            else
            {
                var file = Path.Combine(_root, "blob");
                File.WriteAllText(file, content);
                Git(
                    Seed,
                    "update-index",
                    "--add",
                    "--cacheinfo",
                    $"{mode},{Git(Seed, "hash-object", "-w", file)},{path}"
                );
                Git(Seed, "commit", "-q", "-m", "round 2 again");
                Round2 = Git(Seed, "rev-parse", "HEAD");
            }
            Git(Seed, "push", "-q", Origin, "review/x-2e69ca4b");
            Git(Seed, "checkout", "-q", "main");
        }

        /// <summary>
        /// Gives main a submodule repos/src that the store has populated, then pushes round review/x-5ab0c1d2, which
        /// moves its pin to a commit the store's copy has never fetched. Returns that round and the submodule's path.
        /// </summary>
        public (JsonObject Round, string Submodule) PopulateSubmoduleAndBumpItsPin()
        {
            var src = Path.Combine(_root, "src");
            Git(_root, "init", "-q", "--initial-branch=main", "src");
            string CommitInSource(string content)
            {
                File.WriteAllText(Path.Combine(src, "a.txt"), content);
                Git(src, "add", "-A");
                Git(src, "commit", "-q", "-m", content);
                return Git(src, "rev-parse", "HEAD");
            }
            var pinned = CommitInSource("1");
            File.WriteAllText(
                Path.Combine(Seed, ".gitmodules"),
                // Forward slashes: git config reads a backslash in a Windows path as an escape.
                $"[submodule \"repos/src\"]\n\tpath = repos/src\n\turl = {src.Replace('\\', '/')}\n"
            );
            Git(Seed, "add", ".gitmodules");
            Git(Seed, "update-index", "--add", "--cacheinfo", $"160000,{pinned},repos/src");
            Git(Seed, "commit", "-q", "-m", "add source");
            Main = Git(Seed, "rev-parse", "HEAD");
            Git(Seed, "push", "-q", Origin, "main");
            Git(Store, "pull", "-q", "--ff-only");
            Git(Store, "-c", "protocol.file.allow=always", "submodule", "update", "-q", "--init");
            Git(Store, "config", "protocol.file.allow", "always");
            var bumped = CommitInSource("2");
            Git(Seed, "checkout", "-q", "-b", "review/x-5ab0c1d2");
            Directory.CreateDirectory(Path.Combine(Seed, "PRs/x"));
            File.WriteAllText(Path.Combine(Seed, "PRs/x/r3.md"), "3");
            Git(Seed, "add", "PRs/x/r3.md");
            Git(Seed, "update-index", "--cacheinfo", $"160000,{bumped},repos/src");
            Git(Seed, "commit", "-q", "-m", "round 3 bumps the pin");
            var tip = Git(Seed, "rev-parse", "HEAD");
            Git(Seed, "checkout", "-q", "main");
            Git(Seed, "push", "-q", Origin, "review/x-5ab0c1d2");
            Rebaseline();
            return (
                new JsonObject { ["branch"] = "review/x-5ab0c1d2", ["tip"] = tip },
                Path.Combine(Store, "repos/src")
            );
        }

        /// <summary>Another writer: a post-receive hook on origin commits on top of the next pushed main.</summary>
        public void BuildOnMainRightAfterThePush()
        {
            var hook = Path.Combine(Origin, "hooks", "post-receive");
            File.WriteAllText(
                hook,
                """
                #!/bin/sh
                while read old new ref; do
                    [ "$ref" = refs/heads/main ] || continue
                    export GIT_AUTHOR_NAME=Other GIT_AUTHOR_EMAIL=other@example.com
                    export GIT_COMMITTER_NAME=Other GIT_COMMITTER_EMAIL=other@example.com
                    git update-ref refs/heads/main "$(git commit-tree "$new^{tree}" -p "$new" -m other)" "$new"
                done
                rm -f "$0"

                """.Replace("\r\n", "\n", StringComparison.Ordinal)
            );
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        /// <summary>
        /// Another writer: a pre-receive hook on origin moves main once, after git checked the tip and before origin
        /// applies the push. The hook leaves the push's quarantine, where git refuses ref updates.
        /// </summary>
        public void MoveMainWhileThePushIsApplied() =>
            OriginHook(
                """
                #!/bin/sh
                cat >/dev/null
                unset GIT_QUARANTINE_PATH GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES
                export GIT_AUTHOR_NAME=Other GIT_AUTHOR_EMAIL=other@example.com
                export GIT_COMMITTER_NAME=Other GIT_COMMITTER_EMAIL=other@example.com
                main=$(git rev-parse refs/heads/main)
                git update-ref refs/heads/main "$(git commit-tree "$main^{tree}" -p "$main" -m 'other writer')" "$main"
                rm -f "$0"

                """
            );

        /// <summary>A pre-receive hook on origin that declines every push.</summary>
        public void DeclineThePush() =>
            OriginHook(
                """
                #!/bin/sh
                cat >/dev/null
                echo 'main is frozen' >&2
                exit 1

                """
            );

        private void OriginHook(string script)
        {
            var hook = Path.Combine(Origin, "hooks", "pre-receive");
            File.WriteAllText(hook, script.Replace("\r\n", "\n", StringComparison.Ordinal));
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        /// <summary>
        /// Adds the store remote "split", which pushes to origin and reads (ls-remote, fetch) from
        /// <paramref name="fetchUrl" />. It has no fetch refspec, so a push to it moves no refs/remotes ref.
        /// </summary>
        public string SplitRemote(string fetchUrl)
        {
            Git(Store, "config", "remote.split.url", fetchUrl);
            Git(Store, "config", "remote.split.pushurl", Origin);
            return "split";
        }

        /// <summary>Puts a close of <paramref name="judgment" /> on origin main by hand: parents [main, r1, r2] plus CLOSING.md.</summary>
        public string CloseByHand(int judgment)
        {
            Directory.CreateDirectory(Path.Combine(Seed, "PRs/x"));
            File.WriteAllText(
                Path.Combine(Seed, "PRs/x/CLOSING.md"),
                $"<!-- reviewd-close judgment={judgment} review=x -->\n"
            );
            Git(Seed, "add", "-A");
            var commit = Git(
                Seed,
                "commit-tree",
                Git(Seed, "write-tree"),
                "-p",
                Main,
                "-p",
                Round1,
                "-p",
                Round2,
                "-m",
                "closed"
            );
            Git(Seed, "push", "-q", Origin, $"{commit}:refs/heads/main");
            return commit;
        }

        /// <param name="pushed">
        /// The commit close pushed to origin main, if it pushed one. git moves origin/main to it after a push to origin,
        /// and from Git 2.56 also after a push to origin's URL, which is how these tests name the remote.
        /// </param>
        /// <param name="pruned">
        /// Close deleted the round branches on origin; like origin/main after a push, git may drop their
        /// refs/remotes/origin/review/* refs.
        /// </param>
        public void AssertClean(string? pushed = null, bool pruned = false)
        {
            Git(Store, "for-each-ref", "refs/reviewd").Should().BeEmpty("close deletes its private refs");
            string Kept(string fingerprint) =>
                pruned
                    ? string.Join(
                        '\n',
                        fingerprint
                            .Split('\n')
                            .Where(l => !l.StartsWith("refs/remotes/origin/review/", StringComparison.Ordinal))
                    )
                    : fingerprint;
            Kept(Fingerprint())
                .Should()
                .Be(Kept(_baseline), "close never moves the store's HEAD, local main, index, status or refs");
            Tracking()
                .Should()
                .BeOneOf(
                    pushed is null ? [_tracking] : [_tracking, pushed],
                    "only git's own update after a push moves origin/main; close's fetches use --refmap="
                );
            var scratch = Path.Combine(Store, ".scratch", "reviewd-close");
            (Directory.Exists(scratch) ? Directory.GetFileSystemEntries(scratch) : [])
                .Should()
                .BeEmpty("close deletes its scratch");
        }

        private string Commit(string path, string content, string message)
        {
            var file = Path.Combine(Seed, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, content);
            Git(Seed, "add", "-A");
            Git(Seed, "commit", "-q", "-m", message);
            return Git(Seed, "rev-parse", "HEAD");
        }

        private string Branch(string name, string from, params (string Path, string Content)[] files)
        {
            Git(Seed, "checkout", "-q", "-b", name, from);
            foreach (var (path, content) in files)
                Commit(path, content, name);
            return Git(Seed, "rev-parse", "HEAD");
        }

        public string Git(string dir, params string[] args)
        {
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = dir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in (string[])["-c", "user.name=Seed", "-c", "user.email=seed@example.com", .. args])
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEnd();
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            process.ExitCode.Should().Be(0, $"git {string.Join(' ', args)}: {error}");
            return output.TrimEnd('\n');
        }

        public void Dispose() => RealGitFixture.ForceDelete(_root);
    }
}
