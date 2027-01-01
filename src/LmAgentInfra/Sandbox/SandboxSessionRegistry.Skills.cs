using AchieveAi.LmDotnetTools.Sandbox;

namespace AchieveAi.LmDotnetTools.LmAgentInfra.Sandbox;

/// <summary>
/// Credential-routed pass-throughs to the gateway's per-agent skill tiers (gateway ADR 0041). Each call
/// resolves the session's own credential, like every other control-plane call on this registry.
/// </summary>
public sealed partial class SandboxSessionRegistry
{
    /// <summary>
    /// One agent's skill catalog for <paramref name="sessionId"/>. <paramref name="agentId"/> null or
    /// <c>""</c> reads the DEFAULT agent's catalog: every admitted skill, with the default agent's tiers.
    /// Propagates <see cref="SandboxException"/>.
    /// </summary>
    public Task<SandboxSkillCatalog> GetSkillCatalogAsync(
        string sessionId,
        string? agentId = null,
        CancellationToken ct = default
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return ClientFor(CredentialFor(sessionId)).GetSkillsAsync(sessionId, agentId, ct: ct);
    }

    /// <summary>
    /// Sets skill tiers for ONE named agent. Fails closed on the default agent: the SDK maps a null or
    /// <c>""</c> agent id to the default agent, which every conversation on a shared session lands in, so
    /// this refuses any id that is not a valid gateway agent id before a request is built.
    /// Propagates <see cref="SandboxException"/>.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="agentId"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="agentId"/> is empty or not a valid gateway agent id.</exception>
    public Task<SandboxSkillCatalog> PatchSkillTiersAsync(
        string sessionId,
        string agentId,
        IReadOnlyDictionary<string, SandboxSkillTier> set,
        bool reset,
        CancellationToken ct = default
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        SandboxAgentId.ThrowIfInvalid(agentId, nameof(agentId));
        ArgumentNullException.ThrowIfNull(set);
        return ClientFor(CredentialFor(sessionId)).UpdateSkillTiersAsync(sessionId, set, reset, agentId, ct);
    }

    /// <summary>
    /// Replaces ONE named agent's skill tiers with <paramref name="set"/> (a <c>reset</c> PATCH), but keeps every
    /// skill that agent is denied. Any caller holding the session's credential may PATCH an agent's skill to
    /// <c>Unavailable</c>, and a reset alone would clear that denial. So this reads the agent's
    /// <c>Unavailable</c> overrides first and sends each again, as <c>Unavailable</c>, in the same PATCH: the
    /// gateway applies the reset and the set in one transaction. A denial written between the read and the PATCH
    /// is still cleared; the gateway has no conditional PATCH. Fails closed on the default agent like
    /// <see cref="PatchSkillTiersAsync"/>. Propagates <see cref="SandboxException"/>, from the read too.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="agentId"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="agentId"/> is empty or not a valid gateway agent id.</exception>
    public async Task<SandboxSkillCatalog> ReplaceSkillTiersKeepingDenialsAsync(
        string sessionId,
        string agentId,
        IReadOnlyDictionary<string, SandboxSkillTier> set,
        CancellationToken ct = default
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        SandboxAgentId.ThrowIfInvalid(agentId, nameof(agentId));
        ArgumentNullException.ThrowIfNull(set);
        var client = ClientFor(CredentialFor(sessionId));
        var denials = await client
            .GetSkillsAsync(sessionId, agentId, SandboxSkillTier.Unavailable, ct: ct)
            .ConfigureAwait(false);
        return await client
            .UpdateSkillTiersAsync(sessionId, KeepDenials(set, denials), reset: true, agentId, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// <paramref name="set"/> with every <c>Unavailable</c> override in <paramref name="denials"/> sent again as
    /// <c>Unavailable</c>. The gateway refuses two refs to one skill with different tiers, so a denial replaces the
    /// set's own entry for that path (a trailing slash aside) rather than sitting beside it.
    /// </summary>
    internal static IReadOnlyDictionary<string, SandboxSkillTier> KeepDenials(
        IReadOnlyDictionary<string, SandboxSkillTier> set,
        SandboxSkillCatalog denials
    )
    {
        var denied = denials
            .Marketplaces.SelectMany(m => m.Plugins)
            .SelectMany(p => p.Skills)
            .Concat(denials.WorkspaceSkills)
            .Where(s => s is { Tier: SandboxSkillTier.Unavailable, TierOrigin: SandboxSkillTierOrigin.Override })
            .Select(s => s.Path)
            .ToList();
        if (denied.Count == 0)
        {
            return set;
        }

        var deniedPaths = denied.Select(p => p.TrimEnd('/')).ToHashSet(StringComparer.Ordinal);
        var kept = set.Where(e => !deniedPaths.Contains(e.Key.TrimEnd('/')))
            .ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);
        foreach (var path in denied)
        {
            kept[path] = SandboxSkillTier.Unavailable;
        }

        return kept;
    }
}
