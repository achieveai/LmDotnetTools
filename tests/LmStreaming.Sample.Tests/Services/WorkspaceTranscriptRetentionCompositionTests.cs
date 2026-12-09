using System.Net;
using LmStreaming.Sample.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog.Events;

namespace LmStreaming.Sample.Tests.Services;

/// <summary>
/// Transcript retention (ADR <c>0021-transcript-retention-is-opt-in</c>) is opt-in at the composition root:
/// <c>Program.cs</c> reads <see cref="WorkspaceTranscriptRetention.RetentionDaysKey"/>, registers the sweeper only
/// for a positive whole number of days, hands it to the mirror, and stops it when the host starts stopping.
/// Booted for real, because that wiring is the whole opt-in and an omission in it is silent: retention either
/// never runs, or runs on a host that never asked for it.
/// </summary>
public sealed class WorkspaceTranscriptRetentionCompositionTests
{
    /// <summary>
    /// Unset, zero and anything that is not a whole number of days leave retention off and the host running;
    /// only a positive number turns it on, and then the mirror holds the same sweeper the container does. A value
    /// that was set but is not a whole number of days is the only one the host warns about, naming the key.
    /// </summary>
    [Theory]
    [InlineData(null, 0, false)]
    [InlineData("0", 0, false)]
    [InlineData("14", 14, false)]
    [InlineData("fourteen", 0, true)]
    [InlineData("99999999999", 0, true)]
    [InlineData("14\0", 0, true)]
    public async Task Host_turns_retention_on_only_for_a_positive_whole_number_of_days(
        string? configured,
        int expectedDays,
        bool warns
    )
    {
        var settings = new Dictionary<string, string>();
        if (configured is not null)
        {
            settings[WorkspaceTranscriptRetention.RetentionDaysKey] = configured;
        }

        HostLogCapture? capture = null;
        await using var host = new FakeGatewayWebAppFactory(
            new NoGateway(),
            "lm-transcript-retention-test",
            settings,
            configureServices: services => capture = HostLogCapture.Install(services)
        );

        var mirror = host.Services.GetRequiredService<WorkspaceTranscriptMirror>();
        var registered = host.Services.GetService<WorkspaceTranscriptRetention>();

        if (expectedDays == 0)
        {
            _ = registered.Should().BeNull("retention is off unless the key is a positive whole number");
            _ = mirror.Retention.Should().BeNull();
        }
        else
        {
            _ = registered.Should().NotBeNull();
            _ = mirror.Retention.Should().BeSameAs(registered, "every writer the mirror creates gets this sweeper");
            _ = registered!.RetentionDays.Should().Be(expectedDays);

            // The sweeper stops when the host starts stopping, not at the container's dispose, which comes only
            // after the hosted services, a gateway this host spawned among them, have stopped. StopApplication
            // runs the stopping callbacks before it returns, so the check is immediate. (Waiting for the loop to
            // end would not tell the two apart: here StopApplication also ends Program's app.Run, which disposes.)
            host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
            _ = registered
                .IsStopped.Should()
                .BeTrue("the sweeper stops taking work as soon as the host starts stopping");
        }

        // The host warns before it starts serving, so the warning is in by the time its services are reachable.
        var warnings = capture!
            .Events.Where(logEvent =>
                logEvent.Level == LogEventLevel.Warning
                && logEvent.Properties.TryGetValue("Key", out var key)
                && key is ScalarValue { Value: string name }
                && name == WorkspaceTranscriptRetention.RetentionDaysKey
            )
            .Select(logEvent => logEvent.RenderMessage())
            .ToList();
        if (warns)
        {
            _ = warnings
                .Should()
                .ContainSingle("a value that is set but not a whole number of days warns once, naming the key")
                .Which.Should()
                .Contain("from 0 to 2147483647", "the warning says which values are accepted");
        }
        else
        {
            _ = warnings.Should().BeEmpty("an unset key or a whole number of days is not a mistake");
        }
    }

    /// <summary>Nothing here reaches the sandbox gateway; any call that does gets a 404.</summary>
    private sealed class NoGateway : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
