using System.Runtime.CompilerServices;
using AchieveAi.LmDotnetTools.LmCore.Agents;
using AchieveAi.LmDotnetTools.LmCore.Core;
using AchieveAi.LmDotnetTools.LmCore.Messages;
using AchieveAi.LmDotnetTools.LmCore.Middleware;
using AchieveAi.LmDotnetTools.LmMultiTurn;
using AchieveAi.LmDotnetTools.LmMultiTurn.ClientTools;
using AchieveAi.LmDotnetTools.LmMultiTurn.Lifecycle;
using AchieveAi.LmDotnetTools.LmMultiTurn.Messages;
using AchieveAi.LmDotnetTools.LmMultiTurn.Triggers;
using FluentAssertions;
using Moq;
using Xunit;

namespace LmMultiTurn.Tests;

/// <summary>
/// The run-end check (<see cref="RunEndCheckOptions"/>): a host's question to an agent that is about to
/// end its run, asked out of view.
/// </summary>
public class RunEndCheckTests
{
    private const string Prompt = "Tasks t1 and t2 are open. Finish them or update the board.";

    private readonly Mock<IStreamingAgent> _model = new();
    private readonly List<IMessage[]> _requests = [];
    private int _workCalls;
    private int _closeCalls;
    private int _refuseCalls;
    private int _evaluations;
    private readonly List<RunEndCheckAnswer> _plainAnswers = [];
    private readonly List<RunEndCheckOutcome> _answers = [];

    [Fact]
    public async Task A_board_only_answer_runs_out_of_view_and_the_run_ends_on_the_reply_before_it()
    {
        Script(Work("w1"), Say("Done."), Call("close-task", "c1"));

        await using var loop = Loop();
        var seen = await RunAsync(loop, "do it");

        _closeCalls.Should().Be(1, "the board call is the agent's answer and must take effect");
        _answers.Should().Equal(new RunEndCheckOutcome(RunEndCheckAnswer.SilentTools, 1));
        LastText(seen).Should().Be("Done.");
        seen.OfType<ToolCallMessage>().Should().NotContain(m => m.FunctionName == "close-task");
        seen.OfType<ToolCallResultMessage>().Should().NotContain(m => m.ToolCallId == "c1");
        seen.OfType<TextMessage>().Should().NotContain(m => m.Text == Prompt);
        IsCheck(_requests[2]).Should().BeTrue("the third request carries the check's prompt");

        // What the next run sends is what history holds: nothing of the exchange.
        Script(Say("Hello again."));
        _ = await RunAsync(loop, "hi");
        _requests[^1].OfType<TextMessage>().Should().NotContain(m => m.Text == Prompt);
        _requests[^1]
            .OfType<ToolsCallMessage>()
            .SelectMany(m => m.ToolCalls)
            .Select(c => c.FunctionName)
            .Should()
            .Equal("work");
    }

    [Fact]
    public async Task An_answer_without_a_tool_call_is_dropped_and_the_run_ends()
    {
        Script(Work("w1"), Say("Done."), Say("Nothing to change."));

        await using var loop = Loop();
        var seen = await RunAsync(loop, "do it");

        LastText(seen).Should().Be("Done.");
        seen.OfType<TextMessage>().Should().NotContain(m => m.Text == "Nothing to change.");
        seen.OfType<TextUpdateMessage>().Should().NotContain(m => m.Text.Contains("Nothing"));
        _requests.Should().HaveCount(3);

        Script(Say("Hello again."));
        _ = await RunAsync(loop, "hi");
        _requests[^1]
            .OfType<TextMessage>()
            .Should()
            .NotContain(m => m.Text == Prompt || m.Text == "Nothing to change.");
    }

    [Fact]
    public async Task A_work_tool_in_the_answer_is_not_run_and_the_run_goes_on_with_the_prompt_in_history()
    {
        // The check's answer asks for work: dropped. The next turn does the work in view, then the
        // run is checked once more and ends.
        Script(Work("w1"), Say("Done."), Work("hidden"), Work("w2"), Say("Really done."), Say("Nothing."));

        await using var loop = Loop();
        var seen = await RunAsync(loop, "do it");

        _workCalls.Should().Be(2, "the call made in the check's answer never runs");
        _answers
            .Should()
            .Equal(
                new RunEndCheckOutcome(RunEndCheckAnswer.BackToWork, 0),
                new RunEndCheckOutcome(RunEndCheckAnswer.NothingToChange, 0)
            );
        seen.OfType<ToolCallMessage>().Should().NotContain(m => m.ToolCallId == "hidden");
        LastText(seen).Should().Be("Really done.");
        seen.OfType<TextMessage>().Should().NotContain(m => m.Text == Prompt, "a saved prompt is not published");

        // Request 4 is the ordinary turn after the check: it reads the prompt from history.
        IsCheck(_requests[3]).Should().BeTrue();
        _requests[3]
            .OfType<TextMessage>()
            .Single(m => m.Text == Prompt)
            .Should()
            .Match(m => HostRunNotice.IsNotice((IMessage)m));
    }

    [Fact]
    public async Task A_refused_silent_call_takes_another_turn_with_the_reason_and_an_applied_one_is_not_repeated()
    {
        ScriptTurns(
            [Work("w1")],
            [Say("Done.")],
            [Call("close-task", "c1"), Call("refuse-task", "r1")],
            [Say("Put right.")],
            [Say("Nothing.")]
        );

        await using var loop = Loop();
        var seen = await RunAsync(loop, "do it");

        _closeCalls.Should().Be(1, "a call that took effect is never run again");
        _refuseCalls.Should().Be(1, "the agent repeats a refused call itself, in view");
        _answers
            .Should()
            .Equal(
                new RunEndCheckOutcome(RunEndCheckAnswer.SilentToolsRefused, 1),
                new RunEndCheckOutcome(RunEndCheckAnswer.NothingToChange, 0)
            );
        _plainAnswers
            .Should()
            .Equal(
                [RunEndCheckAnswer.BackToWork, RunEndCheckAnswer.NothingToChange],
                "a host that knows only the first three answers must see a run that goes on"
            );

        // The next turn reads what became of each call; nobody else sees the exchange.
        var note = _requests[3].Last().Should().BeOfType<TextMessage>().Subject;
        HostRunNotice.IsNotice(note).Should().BeTrue();
        note.Text.Should().StartWith(Prompt).And.Contain("\n- close-task {}: applied\n");
        note.Text.Should().Contain("\n- refuse-task {}: refused: The task must be claimed first.");
        note.Text.Length.Should().BeLessThan(Prompt.Length + 700, "a long reason is cut");
        LastText(seen).Should().Be("Put right.");
        seen.OfType<TextMessage>().Should().NotContain(m => m.Text.Contains(Prompt));
        seen.OfType<ToolCallMessage>().Should().NotContain(m => m.FunctionName != "work");
        seen.OfType<ToolCallResultMessage>().Should().NotContain(m => m.ToolCallId != "w1");
    }

    [Theory]
    [InlineData("refuse-task", "r1", "The task must be claimed first.")]
    [InlineData("throw-task", "t1", "The board is gone.")]
    [InlineData("unknown-task", "u1", "Unknown function")]
    [InlineData("close-task", "", "ToolCallId is required")]
    public async Task A_silent_call_that_did_not_take_effect_never_ends_the_run_silently(
        string tool,
        string id,
        string reason
    )
    {
        Script(Work("w1"), Say("Done."), Call(tool, id), Say("Put right."), Say("Nothing."));

        await using var loop = Loop();
        var seen = await RunAsync(loop, "do it");

        _answers[0].Should().Be(new RunEndCheckOutcome(RunEndCheckAnswer.SilentToolsRefused, 0));
        _requests[3]
            .OfType<TextMessage>()
            .Last()
            .Text.Should()
            .Contain($"- {tool} {{}}: refused: ")
            .And.Contain(reason);
        LastText(seen).Should().Be("Put right.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_tool_the_provider_ran_in_the_answer_sends_the_agent_back_to_work(bool withASilentCall)
    {
        // The provider has already run its own search, inside the answer, so the loop is handed no call to execute.
        IMessage[] answer =
        [
            Call("web_search", "s1") with
            {
                FunctionArgs = """{"query":"latest"}""",
                ExecutionTarget = ExecutionTarget.ProviderServer,
            },
            new ToolCallResultMessage
            {
                ToolCallId = "s1",
                ToolName = "web_search",
                Result = "[]",
                ExecutionTarget = ExecutionTarget.ProviderServer,
                Role = Role.Assistant,
            },
            Say("Found it."),
        ];
        ScriptTurns(
            [Work("w1")],
            [Say("Done.")],
            withASilentCall ? [Call("close-task", "c1"), .. answer] : answer,
            [Say("In view.")],
            [Say("Nothing.")]
        );

        await using var loop = Loop();
        var seen = await RunAsync(loop, "do it");

        _answers[0].Should().Be(new RunEndCheckOutcome(RunEndCheckAnswer.BackToWork, 0));
        _closeCalls.Should().Be(0, "nothing of an answer that went back to work runs");
        HostRunNotice.IsNotice(_requests[3].Last()).Should().BeTrue("the next turn reads the saved prompt");
        LastText(seen).Should().Be("In view.");
        seen.OfType<TextMessage>().Should().NotContain(m => m.Text == "Found it.");
    }

    [Theory]
    [InlineData("Wait", false)]
    [InlineData("TriggerTools-Wait", true)]
    public async Task A_wait_listed_as_silent_is_armed_only_in_view_and_resolves_once(string wait, bool nameTaken)
    {
        ScriptTurns(
            [Work("w1")],
            [Say("Done.")],
            [Call("close-task", "c1"), WaitCall(wait, "hidden")],
            [WaitCall(wait, "visible")],
            [Say("It fired.")],
            [Say("Nothing.")]
        );
        var source = new CountingTriggerSource();

        await using var loop = Loop(
            _ => new RunEndCheckRequest
            {
                Prompt = Prompt,
                SilentToolNames = new HashSet<string> { "close-task", wait },
            },
            takenName: nameTaken ? WaitToolProvider.WaitToolName : null,
            triggers: new TriggerOptions
            {
                AdditionalRegistrations =
                [
                    new TriggerSourceRegistration
                    {
                        Kind = "manual",
                        Description = "Fires on demand",
                        ArgsSchema = "{}",
                        Capabilities = new TriggerCapabilities(
                            SupportsBlock: true,
                            SupportsNotify: false,
                            SupportsRestore: false
                        ),
                        Source = source,
                    },
                ],
            }
        );
        loop.RegisteredToolNames.Should().Contain(wait, "the case is about a name the loop really has");
        _ = await RunAsync(loop, "do it");

        _answers[0].Should().Be(new RunEndCheckOutcome(RunEndCheckAnswer.BackToWork, 0));
        _closeCalls.Should().Be(0, "nothing of an answer that holds a wait runs");
        source.Armed.Should().Equal("visible");
        (await loop.GetDeferredToolCallsAsync()).Should().ContainSingle(d => d.ToolCallId == "visible");

        // The fire answers the one call the agent made in view.
        await source.FireAsync("the build is green");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (_requests.Count < 5)
        {
            await Task.Delay(10, timeout.Token);
        }

        var result = _requests[4]
            .OfType<ToolsCallResultMessage>()
            .SelectMany(m => m.ToolCallResults)
            .Should()
            .ContainSingle(r => r.ToolCallId != "w1")
            .Subject;
        result.ToolCallId.Should().Be("visible");
        result.IsDeferred.Should().BeFalse();
        result.IsError.Should().BeFalse();
        result.Result.Should().Contain("the build is green");
        (await loop.GetDeferredToolCallsAsync()).Should().BeEmpty();
        source.Armed.Should().Equal("visible");
    }

    [Theory]
    [InlineData("AskUserQuestion", false)]
    [InlineData("ClientTools-AskUserQuestion", true)]
    public async Task A_question_listed_as_silent_is_not_asked_out_of_view(string question, bool nameTaken)
    {
        ScriptTurns(
            [Work("w1")],
            [Say("Done.")],
            [Call("close-task", "c1"), Call(question, "q1")],
            [Say("In view.")],
            [Say("Nothing.")]
        );

        await using var loop = Loop(
            _ => new RunEndCheckRequest
            {
                Prompt = Prompt,
                SilentToolNames = new HashSet<string> { "close-task", question },
            },
            takenName: nameTaken ? AskUserQuestionToolProvider.ToolName : null
        );
        loop.RegisteredToolNames.Should().Contain(question, "the case is about a name the loop really has");
        var seen = await RunAsync(loop, "do it");

        _answers[0].Should().Be(new RunEndCheckOutcome(RunEndCheckAnswer.BackToWork, 0));
        _closeCalls.Should().Be(0, "nothing of an answer that holds a question runs");
        LastText(seen).Should().Be("In view.");
    }

    [Theory]
    [InlineData(RunEndCheckAnswer.NothingToChange, 0)]
    [InlineData(RunEndCheckAnswer.SilentTools, 1)]
    [InlineData(RunEndCheckAnswer.BackToWork, 2)]
    [InlineData(RunEndCheckAnswer.SilentToolsRefused, 3)]
    public void The_numbers_of_the_answers_are_fixed(RunEndCheckAnswer answer, int number) =>
        ((int)answer).Should().Be(number, "a host may have stored or compiled in the published numbers");

    [Fact]
    public async Task A_throw_in_one_answer_handler_does_not_keep_the_other_from_hearing()
    {
        Script(Work("w1"), Say("Done."), Call("close-task", "c1"));

        List<string> heard = [];
        await using var loop = Loop(
            answered: answer =>
            {
                heard.Add($"Answered {answer}");
                throw new InvalidOperationException("The host's handler broke.");
            },
            answeredWithOutcome: outcome => heard.Add($"AnsweredWithOutcome {outcome.Answer} {outcome.AppliedCalls}")
        );
        var seen = await RunAsync(loop, "do it");

        heard.Should().Equal("Answered SilentTools", "AnsweredWithOutcome SilentTools 1");
        LastText(seen).Should().Be("Done.");
    }

    [Fact]
    public async Task A_run_that_only_talked_is_never_checked()
    {
        Script(Say("Which one do you mean?"));

        await using var loop = Loop();
        _ = await RunAsync(loop, "do it");

        _evaluations.Should().Be(0);
        _requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task Nothing_to_ask_costs_no_model_call()
    {
        Script(Work("w1"), Say("Done."));

        await using var loop = Loop(_ => null);
        var seen = await RunAsync(loop, "do it");

        _evaluations.Should().Be(1);
        _requests.Should().HaveCount(2);
        LastText(seen).Should().Be("Done.");
    }

    [Fact]
    public async Task A_run_gets_at_most_its_limit_of_checks()
    {
        // Every check sends the agent back to work, and it stops short again each time.
        Script(Work("w1"), Say("Done 1."), Work("h1"), Say("Done 2."), Work("h2"), Say("Done 3."));

        await using var loop = Loop();
        var seen = await RunAsync(loop, "do it");

        _evaluations.Should().Be(2);
        _requests.Should().HaveCount(6);
        LastText(seen).Should().Be("Done 3.");
    }

    [Fact]
    public async Task A_check_whose_model_call_fails_ends_the_run_as_if_none_were_set()
    {
        Script(Work("w1"), Say("Done."));

        await using var loop = Loop();
        var seen = await RunAsync(loop, "do it");

        // The script ran out at the check's own request, which threw.
        _requests.Should().HaveCount(3);
        LastText(seen).Should().Be("Done.");
        seen.OfType<RunCompletedMessage>().Should().ContainSingle().Which.IsError.Should().BeFalse();
    }

    [Fact]
    public async Task A_run_at_its_turn_cap_is_not_checked_so_no_wrap_up_turn_follows_a_finished_run()
    {
        Script(Work("w1"), Say("Done."));

        await using var loop = Loop(maxTurnsPerRun: 2);
        var seen = await RunAsync(loop, "do it");

        _evaluations.Should().Be(0);
        _requests.Should().HaveCount(2);
        LastText(seen).Should().Be("Done.");
    }

    [Fact]
    public void Compaction_does_not_count_a_host_note_as_human_input()
    {
        var note = new AchieveAi.LmDotnetTools.LmMultiTurn.Compaction.SequencedMessage(
            1,
            "run",
            null,
            HostRunNotice.Build(Prompt)
        );
        var typed = new AchieveAi.LmDotnetTools.LmMultiTurn.Compaction.SequencedMessage(
            2,
            "run",
            null,
            new TextMessage { Text = "hi", Role = Role.User }
        );

        note.IsHumanRow.Should().BeFalse();
        typed.IsHumanRow.Should().BeTrue();
    }

    [Fact]
    public async Task A_run_start_note_reaches_the_model_and_no_subscriber()
    {
        Script(Say("Hello."));
        var registry = new FunctionRegistry();
        await using var loop = new MultiTurnAgentLoop(_model.Object, registry, "run-start-note-thread")
        {
            RunStartNote = _ => "2 tasks are still open.",
        };

        var seen = await RunAsync(loop, "hi");

        _requests[0]
            .OfType<TextMessage>()
            .Should()
            .ContainSingle(m => m.Text == "2 tasks are still open.")
            .Which.Role.Should()
            .Be(Role.User);
        _requests[0].Last().Should().Match(m => HostRunNotice.IsNotice((IMessage)m), "the note follows the input");
        seen.OfType<TextMessage>().Should().NotContain(m => m.Text == "2 tasks are still open.");
    }

    private MultiTurnAgentLoop Loop(
        Func<RunEndCheckContext, RunEndCheckRequest?>? evaluate = null,
        int maxTurnsPerRun = 50,
        TriggerOptions? triggers = null,
        Action<RunEndCheckAnswer>? answered = null,
        Action<RunEndCheckOutcome>? answeredWithOutcome = null,
        string? takenName = null
    )
    {
        var registry = new FunctionRegistry();
        if (takenName is not null)
        {
            // Another tool with this name: the registry then prefixes both.
            _ = registry.AddFunction(
                new FunctionContract
                {
                    Name = takenName,
                    ClassName = "Other",
                    Description = "Has a loop tool's name",
                },
                (_, _, _) => Task.FromResult<ToolHandlerResult>(ToolHandlerResult.FromText("other")),
                "Other"
            );
        }

        _ = registry.AddFunction(
            new FunctionContract { Name = "work", Description = "Does work" },
            (_, _, _) =>
            {
                _workCalls++;
                return Task.FromResult<ToolHandlerResult>(ToolHandlerResult.FromText("ok"));
            }
        );
        _ = registry.AddFunction(
            new FunctionContract { Name = "close-task", Description = "Closes a task" },
            (_, _, _) =>
            {
                _closeCalls++;
                return Task.FromResult<ToolHandlerResult>(ToolHandlerResult.FromText("closed"));
            }
        );
        _ = registry.AddFunction(
            new FunctionContract { Name = "refuse-task", Description = "Always refuses, at length" },
            (_, _, _) =>
            {
                _refuseCalls++;
                return Task.FromResult<ToolHandlerResult>(
                    ToolHandlerResult.FromError(
                        "The task must be claimed first. " + new string('x', 2000),
                        "task_not_claimed"
                    )
                );
            }
        );
        _ = registry.AddFunction(
            new FunctionContract { Name = "throw-task", Description = "Always throws" },
            (_, _, _) => throw new InvalidOperationException("The board is gone.")
        );

        evaluate ??= _ => new RunEndCheckRequest
        {
            Prompt = Prompt,
            SilentToolNames = new HashSet<string> { "close-task", "refuse-task", "throw-task", "unknown-task" },
        };
        return new MultiTurnAgentLoop(
            _model.Object,
            registry,
            "run-end-check-thread",
            maxTurnsPerRun: maxTurnsPerRun,
            triggerOptions: triggers
        )
        {
            RunEndCheck = new RunEndCheckOptions
            {
                Evaluate = context =>
                {
                    _evaluations++;
                    return evaluate(context);
                },
                Answered = answered ?? _plainAnswers.Add,
                AnsweredWithOutcome = answeredWithOutcome ?? _answers.Add,
            },
        };
    }

    /// <summary>The model's replies, one per request, in order. A request past the end throws.</summary>
    private void Script(params IMessage[] replies) => ScriptTurns([.. replies.Select(r => new[] { r })]);

    /// <summary><see cref="Script"/>, for replies that hold several messages.</summary>
    private void ScriptTurns(params IMessage[][] replies)
    {
        var queue = new Queue<IMessage[]>(replies);
        _model
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .Returns<IEnumerable<IMessage>, GenerateReplyOptions, CancellationToken>(
                (messages, _, _) =>
                {
                    _requests.Add([.. messages]);
                    return queue.TryDequeue(out var reply)
                        ? Task.FromResult(ToAsyncEnumerable(reply))
                        : throw new InvalidOperationException("The scripted model has no reply left.");
                }
            );
    }

    private static async Task<List<IMessage>> RunAsync(MultiTurnAgentLoop loop, string text)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        _ = loop.RunAsync(cts.Token);
        var seen = new List<IMessage>();
        await foreach (
            var message in loop.ExecuteRunAsync(
                new UserInput([new TextMessage { Text = text, Role = Role.User }]),
                cts.Token
            )
        )
        {
            seen.Add(message);
        }

        return seen;
    }

    private static bool IsCheck(IMessage[] request) => request.Any(HostRunNotice.IsNotice);

    private static string? LastText(List<IMessage> seen) =>
        seen.OfType<TextMessage>().LastOrDefault(m => m.Role == Role.Assistant)?.Text;

    private static ToolCallMessage Work(string id) => Call("work", id);

    private static ToolCallMessage Call(string name, string id) =>
        new()
        {
            FunctionName = name,
            FunctionArgs = "{}",
            ToolCallId = id,
            Role = Role.Assistant,
        };

    private static ToolCallMessage WaitCall(string name, string id) =>
        Call(name, id) with
        {
            FunctionArgs = """{"kind":"manual","args":{},"timeout":"5m"}""",
        };

    private static TextMessage Say(string text) => new() { Text = text, Role = Role.Assistant };

    private static async IAsyncEnumerable<IMessage> ToAsyncEnumerable(
        IMessage[] messages,
        [EnumeratorCancellation] CancellationToken ct = default
    )
    {
        foreach (var message in messages)
        {
            ct.ThrowIfCancellationRequested();
            yield return message;
            await Task.Yield();
        }
    }

    /// <summary>Records every arm, so a wait armed out of view cannot hide.</summary>
    private sealed class CountingTriggerSource : ITriggerSource
    {
        private volatile ITriggerEventSink? _sink;

        public List<string> Armed { get; } = [];

        public ValueTask<IArmedTrigger> ArmAsync(
            TriggerArmRequest request,
            ITriggerEventSink eventSink,
            CancellationToken cancellationToken
        )
        {
            Armed.Add(request.WaitId);
            _sink = eventSink;
            return ValueTask.FromResult<IArmedTrigger>(new Handle(request.WaitId));
        }

        public async Task FireAsync(string payload) =>
            await _sink!.FireAsync(new TriggerFireEvent(payload), CancellationToken.None);

        private sealed class Handle(string waitId) : IArmedTrigger
        {
            public string WaitId => waitId;

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
