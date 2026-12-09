using System.Net;
using Microsoft.Extensions.DependencyInjection;

namespace LmStreaming.Sample.Tests.Services;

/// <summary>
/// The sandbox registry the host registers gives each gateway call 90 seconds.
/// </summary>
/// <remarks>
/// Composition-root on purpose: the number is a constructor argument inside <c>Program.cs</c>. The registry's own
/// budget tests build their own clients, and <see cref="FakeGatewayWebAppFactory"/> normally replaces the registry,
/// so nothing else reads the value the host ships. Asserted against a literal rather than
/// <c>Program.SandboxSessionTransportBudget</c>, so editing that constant back to 30 seconds fails here too.
/// </remarks>
public sealed class SandboxGatewayTimeoutCompositionTests
{
    [Fact]
    public async Task The_hosts_sandbox_registry_gives_each_gateway_call_90_seconds()
    {
        await using var host = new FakeGatewayWebAppFactory(
            new OkGateway(),
            "lm-gateway-timeout-test",
            productionSessionRegistry: true
        );

        var registry = host.Services.GetRequiredService<SandboxSessionRegistry>();

        registry
            .TransportBudget.Should()
            .Be(TimeSpan.FromSeconds(90), "30s cut off sandbox creates on a loaded Docker host");
    }

    /// <summary>Answers every gateway call with a bare 200; booting the host dials nothing that needs more.</summary>
    private sealed class OkGateway : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }
}
