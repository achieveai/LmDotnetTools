using System.Net;
using AchieveAi.LmDotnetTools.LmAgentInfra.Auth;
using AchieveAi.LmDotnetTools.LmAgentInfra.Sandbox;
using AchieveAi.LmDotnetTools.Sandbox;
using Microsoft.Extensions.Logging.Abstractions;

namespace AchieveAi.LmDotnetTools.LmAgentInfra.Tests.Sandbox;

/// <summary>
/// The skill-tier PATCH pass-through fails closed on the default agent. The SDK maps a null or empty
/// agent id to the DEFAULT agent, which every conversation on a shared sandbox session uses; one
/// <c>{reset, every skill available}</c> sent there would empty every conversation's <c>Skill</c> list.
/// </summary>
public class SandboxSessionRegistrySkillsTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task PatchSkillTiers_NullOrEmptyAgent_ThrowsBeforeAnyHttpRequest(string? agentId)
    {
        var gateway = new RecordingGateway();
        await using var registry = CreateRegistry(gateway);

        var act = () =>
            registry.PatchSkillTiersAsync(
                "sess-1",
                agentId!,
                new Dictionary<string, SandboxSkillTier>
                {
                    ["/marketplaces/m/p/skills/s"] = SandboxSkillTier.Available,
                },
                reset: true
            );

        _ = await act.Should().ThrowAsync<ArgumentException>();
        gateway.RequestCount.Should().Be(0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task ReplaceSkillTiersKeepingDenials_NullOrEmptyAgent_ThrowsBeforeAnyHttpRequest(string? agentId)
    {
        var gateway = new RecordingGateway();
        await using var registry = CreateRegistry(gateway);

        var act = () =>
            registry.ReplaceSkillTiersKeepingDenialsAsync(
                "sess-1",
                agentId!,
                new Dictionary<string, SandboxSkillTier> { ["/marketplaces/m/p/skills/s"] = SandboxSkillTier.Available }
            );

        _ = await act.Should().ThrowAsync<ArgumentException>();
        gateway.RequestCount.Should().Be(0);
    }

    // A denial replaces the set's own entry for its path, a trailing slash aside: the gateway refuses two refs to one
    // skill with different tiers. A denied skill the set never named is denied again too, and the rest pass through.
    [Fact]
    public void KeepDenials_EachDenialReplacesTheSetsEntryForItsPath_OrJoinsTheSet()
    {
        var set = new Dictionary<string, SandboxSkillTier>
        {
            ["/marketplaces/m/p/skills/denied"] = SandboxSkillTier.Included,
            ["/workspace/.claude/skills/found/"] = SandboxSkillTier.Included,
            ["/marketplaces/m/p/skills/kept"] = SandboxSkillTier.Available,
        };
        var denials = Catalog(
            [
                Skill("/marketplaces/m/p/skills/denied", SandboxSkillTier.Unavailable),
                Skill("/marketplaces/m/p/skills/unnamed", SandboxSkillTier.Unavailable),
            ],
            [Skill("/workspace/.claude/skills/found", SandboxSkillTier.Unavailable)]
        );

        SandboxSessionRegistry
            .KeepDenials(set, denials)
            .Should()
            .BeEquivalentTo(
                new Dictionary<string, SandboxSkillTier>
                {
                    ["/marketplaces/m/p/skills/denied"] = SandboxSkillTier.Unavailable,
                    ["/marketplaces/m/p/skills/unnamed"] = SandboxSkillTier.Unavailable,
                    ["/workspace/.claude/skills/found"] = SandboxSkillTier.Unavailable,
                    ["/marketplaces/m/p/skills/kept"] = SandboxSkillTier.Available,
                }
            );
    }

    // Only the agent's own unavailable overrides are denials: nothing else in the read changes the set.
    [Fact]
    public void KeepDenials_NoUnavailableOverride_TheSetUnchanged()
    {
        var set = new Dictionary<string, SandboxSkillTier>
        {
            ["/marketplaces/m/p/skills/a"] = SandboxSkillTier.Included,
        };
        var denials = Catalog(
            [
                Skill("/marketplaces/m/p/skills/a", SandboxSkillTier.Available),
                Skill("/marketplaces/m/p/skills/b", SandboxSkillTier.Unavailable, SandboxSkillTierOrigin.Default),
            ],
            []
        );

        SandboxSessionRegistry.KeepDenials(set, denials).Should().BeSameAs(set);
    }

    private static SandboxSkill Skill(
        string path,
        SandboxSkillTier tier,
        SandboxSkillTierOrigin origin = SandboxSkillTierOrigin.Override
    ) => new(path.Split('/')[^1], path, "", tier, origin, Loaded: false, LoadedAt: null, Notified: null, false);

    private static SandboxSkillCatalog Catalog(
        IReadOnlyList<SandboxSkill> marketplaceSkills,
        IReadOnlyList<SandboxSkill> workspaceSkills
    ) =>
        new(
            "sess-1",
            "agent-1",
            SandboxSkillTier.Included,
            new SandboxSkillCounts(0, 0, 0, 0),
            [new SandboxSkillMarketplace("m", [new SandboxSkillPlugin("p", null, "", marketplaceSkills)])],
            workspaceSkills,
            ToolsListChanged: false
        );

    private static SandboxSessionRegistry CreateRegistry(RecordingGateway gateway)
    {
        var options = new SandboxGatewayOptions { BaseUrl = "http://localhost:3000" };
        var lifetime = new SandboxGatewayLifetime(
            options,
            NullLogger<SandboxGatewayLifetime>.Instance,
            new HttpClient(new RecordingGateway())
        );
        return new SandboxSessionRegistry(
            lifetime,
            options,
            NullLogger<SandboxSessionRegistry>.Instance,
            new HttpClient(gateway),
            new AuthOptions(),
            new SessionSecretStore(
                Path.Combine(Path.GetTempPath(), "lmagentinfra-test-secrets", Guid.NewGuid().ToString("N")),
                NullLogger<SessionSecretStore>.Instance
            )
        );
    }

    /// <summary>Counts every request and answers each with 500, so a request that slips through cannot pass.</summary>
    private sealed class RecordingGateway : HttpMessageHandler
    {
        private int _requestCount;

        public int RequestCount => Volatile.Read(ref _requestCount);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            _ = Interlocked.Increment(ref _requestCount);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        }
    }
}
