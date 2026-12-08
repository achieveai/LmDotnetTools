using System.Net;
using LmStreaming.Sample.Services;
using Microsoft.Extensions.DependencyInjection;

namespace LmStreaming.Sample.Tests.Services;

/// <summary>
/// Transcript retention (ADR 0021) is opt-in at the composition root: <c>Program.cs</c> reads
/// <see cref="WorkspaceTranscriptRetention.RetentionDaysKey"/>, registers the sweeper only for a positive whole
/// number of days, and hands it to the mirror. Booted for real, because that wiring is the whole opt-in and an
/// omission in it is silent: retention either never runs, or runs on a host that never asked for it.
/// </summary>
public sealed class WorkspaceTranscriptRetentionCompositionTests
{
    /// <summary>
    /// Unset, zero and anything that is not a whole number of days leave retention off and the host running;
    /// only a positive number turns it on, and then the mirror holds the same sweeper the container does.
    /// </summary>
    [Theory]
    [InlineData(null, 0)]
    [InlineData("0", 0)]
    [InlineData("14", 14)]
    [InlineData("fourteen", 0)]
    [InlineData("99999999999", 0)]
    public async Task Host_turns_retention_on_only_for_a_positive_whole_number_of_days(
        string? configured,
        int expectedDays
    )
    {
        var settings = new Dictionary<string, string>();
        if (configured is not null)
        {
            settings[WorkspaceTranscriptRetention.RetentionDaysKey] = configured;
        }

        await using var host = new FakeGatewayWebAppFactory(new NoGateway(), "lm-transcript-retention-test", settings);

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
