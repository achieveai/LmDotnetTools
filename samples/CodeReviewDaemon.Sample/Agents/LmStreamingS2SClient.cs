using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeReviewDaemon.Sample.Agents;

/// <summary>
/// Thin outbound REST client over an already-running LmStreaming.Sample <b>review host</b>. Wraps an
/// injected <see cref="HttpClient"/> (the caller sets its <see cref="HttpClient.BaseAddress"/>) and speaks
/// the headless conversation + workspace API (<c>/api/conversations</c>, <c>/api/workspaces</c>) using only
/// BCL <c>HttpClient</c> + <c>System.Text.Json</c> — no project reference to LmStreaming.Sample. Modeled on
/// <c>ConversationDaemon.Sample.DaemonRestClient</c>, with two differences: it attaches the S2S auth headers
/// (<c>X-S2S-Auth</c> + the <c>X-Sbx-App-*</c> gateway-credential passthrough) on <b>every</b> request so the
/// sandbox session binds to the daemon's gateway identity, and it adds the <c>api/workspaces</c> list/create
/// calls the review-workspace preparer needs. The final review text rides <c>status.Response</c>, so no
/// message-replay endpoint is used.
/// <para>
/// <b>Never</b> logs or echoes the S2S secret or the app key (AUTH_ENFORCE invariant): the auth values are
/// only ever written into request headers, never into log output or exception messages.
/// </para>
/// </summary>
internal sealed class LmStreamingS2SClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly HttpClient _httpClient;
    private readonly string _baseUrl;
    private readonly string? _s2sSecret;
    private readonly string? _sandboxAppId;
    private readonly string? _sandboxAppKey;

    // A copy of the conversation listing shared by every client in the process. Without one, each lookup pages the
    // host's list itself.
    private readonly ConversationListingCache? _listing;

    public LmStreamingS2SClient(
        HttpClient httpClient,
        string? s2sSecret,
        string? sandboxAppId,
        string? sandboxAppKey,
        ConversationListingCache? listing = null
    )
    {
        _httpClient = httpClient;
        _baseUrl = httpClient.BaseAddress?.ToString() ?? "the configured LmStreaming base URL";
        _s2sSecret = s2sSecret;
        _sandboxAppId = sandboxAppId;
        _sandboxAppKey = sandboxAppKey;
        _listing = listing;
    }

    /// <summary>
    /// The transport budget one S2S request may take, i.e. the injected client's
    /// <see cref="HttpClient.Timeout"/>. Exposed so the wiring test can pin that the operator's configured
    /// stage budget actually reaches the transport. That wiring is otherwise invisible from outside, and its
    /// unset value is not a no-op but .NET's 100-second default — long enough to look configured and short
    /// enough to abandon every real review mid-turn.
    /// </summary>
    internal TimeSpan RequestTimeout => _httpClient.Timeout;

    /// <summary>Lists all workspaces the review host knows about.</summary>
    public async Task<IReadOnlyList<S2SWorkspace>> ListWorkspacesAsync(CancellationToken ct)
    {
        var body = await SendReadAsync(HttpMethod.Get, "api/workspaces", body: null, ct);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.ValueKind switch
        {
            // Backward compatibility with hosts predating the gateway-catalog envelope.
            JsonValueKind.Array => Deserialize<List<S2SWorkspace>>(body),
            JsonValueKind.Object when document.RootElement.TryGetProperty("workspaces", out var workspaces) =>
                workspaces.Deserialize<List<S2SWorkspace>>(JsonOptions)
                    ?? throw new JsonException("The workspace catalog contained a null workspaces list."),
            _ => throw new JsonException("The workspace response was neither an array nor a catalog envelope."),
        };
    }

    /// <summary>
    /// Creates a workspace whose <paramref name="directoryRelPath"/> leaf mounts the daemon's pre-cloned
    /// checkout, with <paramref name="marketplaces"/> attached so the gateway surfaces the
    /// <c>code-reviewer:*</c> sub-agents. Returns the server's stored workspace (its sanitized
    /// <c>DirectoryRelPath</c> + minted <c>Id</c>).
    /// </summary>
    public async Task<S2SWorkspace> CreateWorkspaceAsync(
        string name,
        string directoryRelPath,
        IReadOnlyList<string> marketplaces,
        CancellationToken ct,
        IReadOnlyList<AchieveAi.LmDotnetTools.Sandbox.SandboxPluginRef>? pluginSelection = null
    )
    {
        var body = await SendReadAsync(
            HttpMethod.Post,
            "api/workspaces",
            new
            {
                Name = name,
                DirectoryRelPath = directoryRelPath,
                Marketplaces = marketplaces,
                PluginSelection = pluginSelection,
            },
            ct
        );
        return Deserialize<S2SWorkspace>(body);
    }

    public async Task<S2SWorkspace> GetWorkspaceAsync(string id, CancellationToken ct) =>
        Deserialize<S2SWorkspace>(
            await SendReadAsync(HttpMethod.Get, $"api/workspaces/{Uri.EscapeDataString(id)}", null, ct)
        );

    public async Task<S2SWorkspace> UpdateWorkspaceAsync(
        S2SWorkspace workspace,
        IReadOnlyList<string> marketplaces,
        bool replaceSelection,
        IReadOnlyList<AchieveAi.LmDotnetTools.Sandbox.SandboxPluginRef>? pluginSelection,
        CancellationToken ct
    )
    {
        var payload = new Dictionary<string, object?> { ["marketplaces"] = marketplaces };
        if (replaceSelection)
        {
            payload["pluginSelection"] = pluginSelection;
            payload["pluginsRevision"] =
                workspace.PluginsRevision
                ?? throw new ReviewHostContractException(
                    "The host did not provide a plugin revision; no edit was sent."
                );
        }
        return Deserialize<S2SWorkspace>(
            await SendReadAsync(HttpMethod.Put, $"api/workspaces/{Uri.EscapeDataString(workspace.Id)}", payload, ct)
        );
    }

    public async Task<JsonElement> GetMarketplaceCatalogAsync(IReadOnlyList<string>? marketplaces, CancellationToken ct)
    {
        var query = marketplaces is { Count: > 0 }
            ? "?marketplaces=" + Uri.EscapeDataString(string.Join(',', marketplaces))
            : "";
        var body = await SendReadAsync(HttpMethod.Get, "api/marketplaces" + query, null, ct);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    /// <summary>
    /// Provisions a new conversation thread and returns its server-minted thread id.
    /// <paramref name="systemPromptAppendix"/> is the review profile's system prompt: the optional provision
    /// model/effort fields configure execution rather than instructions, so this is the ONLY channel by which
    /// the daemon's review methodology, output contract and sub-agent-dispatch instructions reach the hosted
    /// agent. The host records it in thread
    /// metadata and composes it into the prompt at agent build via
    /// <c>SystemPromptAugmenter.ComposeAsync</c>, LAST — after the mode prompt, the workspace suffix and
    /// the discovered CLAUDE.md/AGENTS.md block (additive, not a replacement).
    /// <para>
    /// That was NOT true until #528. The value was sent, stored, and read by nothing: the only function
    /// that could apply an appendix had zero production callers, so every S2S review ran under the bare
    /// mode prompt (<c>workspace-agent</c>, the pre-#628 default) — precisely the state
    /// <c>S2SReviewAgentLoopFactory</c>'s own
    /// ArgumentException was written to prevent. Sending it here is still only half the contract; a test
    /// asserting this call carries the field proves delivery to the host, not application to the model.
    /// The test that proves application is
    /// <c>LmStreaming.Sample.E2E.Tests.SystemPromptCompositionTests</c>, which reads the composed prompt
    /// back off the outbound provider request.
    /// </para>
    /// A null/blank value is sent as <c>null</c>, which the host treats the same as absent.
    /// <para>
    /// <paramref name="subAgentModelId"/> is the model every sub-agent spawned in this conversation runs on
    /// unless the spawn names its own. It is conversation-scoped rather than per-turn because the host builds
    /// its sub-agent options once per thread, when the agent is created. Optional and additive: a host that
    /// predates the field ignores it and every child inherits the parent model, which is the behavior this
    /// call had before — so unlike the spawn-suppression and idempotency flags below, there is nothing to
    /// acknowledge and no contract to fail. Blank is sent as <c>null</c>, never as an empty string: a host
    /// that stored <c>""</c> would hand each spawn a blank model id instead of leaving it to inherit.
    /// </para>
    /// </summary>
    public Task<string> ProvisionAsync(
        string workspaceId,
        string providerId,
        string modeId,
        string? systemPromptAppendix,
        string? subAgentModelId,
        string? reasoningEffort,
        CancellationToken ct
    ) =>
        ProvisionAsync(
            workspaceId,
            providerId,
            modeId,
            systemPromptAppendix,
            subAgentModelId,
            reasoningEffort,
            workingDirectory: null,
            ct
        );

    /// <summary>Explicit cwd uses the host's capability-gated WorkingDirectoryRelPath contract.</summary>
    public Task<string> ProvisionAsync(
        string workspaceId,
        string providerId,
        string modeId,
        string? systemPromptAppendix,
        string? subAgentModelId,
        string? reasoningEffort,
        string? workingDirectory,
        CancellationToken ct
    ) =>
        ProvisionAsync(
            workspaceId,
            providerId,
            modeId,
            systemPromptAppendix,
            subAgentModelId,
            reasoningEffort,
            workingDirectory,
            disableClientTools: false,
            ct
        );

    /// <summary>
    /// <paramref name="disableClientTools"/> provisions a headless conversation: nobody is attached to answer
    /// <c>AskUserQuestion</c> or see <c>NotifyClient</c>, so the host leaves both out of the whole agent tree.
    /// Additive like <c>subAgentModelId</c>: a host that predates the field ignores it and keeps both tools.
    /// </summary>
    public Task<string> ProvisionAsync(
        string workspaceId,
        string providerId,
        string modeId,
        string? systemPromptAppendix,
        string? subAgentModelId,
        string? reasoningEffort,
        string? workingDirectory,
        bool disableClientTools,
        CancellationToken ct
    ) =>
        ProvisionAsync(
            workspaceId,
            providerId,
            modeId,
            systemPromptAppendix,
            subAgentModelId,
            reasoningEffort,
            workingDirectory,
            disableClientTools,
            readOnlyEgress: false,
            ct
        );

    /// <summary>
    /// <paramref name="readOnlyEgress"/> asks the host for a thread whose sandbox may only read ADO and GitHub (GET
    /// and HEAD). Unlike <c>disableClientTools</c> this is a contract, not a hint: a host that predates the field
    /// ignores it and would give the thread full egress, and an earlier host narrowed only ADO. So a reply without
    /// both <c>readOnlyEgressAccepted: true</c> and <c>readOnlyGitHubAccepted: true</c> deletes the thread (best
    /// effort) and throws <see cref="ReviewHostContractException"/>.
    /// </summary>
    public Task<string> ProvisionAsync(
        string workspaceId,
        string providerId,
        string modeId,
        string? systemPromptAppendix,
        string? subAgentModelId,
        string? reasoningEffort,
        string? workingDirectory,
        bool disableClientTools,
        bool readOnlyEgress,
        CancellationToken ct
    ) =>
        ProvisionAsync(
            workspaceId,
            providerId,
            modeId,
            systemPromptAppendix,
            subAgentModelId,
            reasoningEffort,
            workingDirectory,
            disableClientTools,
            readOnlyEgress,
            dedicatedSandbox: false,
            ct
        );

    /// <summary>
    /// <paramref name="dedicatedSandbox"/> asks the host for a sandbox of this thread's own, jailed to
    /// <paramref name="workingDirectory"/>: the agent can write only there and reads the rest of the workspace.
    /// A contract like <c>readOnlyEgress</c>: a host that predates it would run the thread in the workspace's
    /// shared sandbox, writable everywhere, so an unacknowledged reply throws after a best-effort delete of the
    /// thread. A failed delete is swallowed, so the thread may outlive the error.
    /// </summary>
    public async Task<string> ProvisionAsync(
        string workspaceId,
        string providerId,
        string modeId,
        string? systemPromptAppendix,
        string? subAgentModelId,
        string? reasoningEffort,
        string? workingDirectory,
        bool disableClientTools,
        bool readOnlyEgress,
        bool dedicatedSandbox,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? env = null
    )
    {
        if (dedicatedSandbox && workingDirectory is null)
        {
            throw new ArgumentException("A dedicated sandbox needs a working directory.", nameof(workingDirectory));
        }
        if (workingDirectory is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
            _ = new AchieveAi.LmDotnetTools.Sandbox.SandboxCommand(["pwd"], workingDirectory);
            await EnsureWorkingDirectoryContractAsync(ct);
        }
        if (dedicatedSandbox)
        {
            await EnsureDedicatedSandboxContractAsync(ct);
        }
        using var response = await ExecuteAsync(
            HttpMethod.Post,
            "api/conversations",
            new
            {
                WorkspaceId = workspaceId,
                ProviderId = providerId,
                ModeId = modeId,
                SystemPromptAppendix = string.IsNullOrWhiteSpace(systemPromptAppendix) ? null : systemPromptAppendix,
                SubAgentModelId = string.IsNullOrWhiteSpace(subAgentModelId) ? null : subAgentModelId,
                // Do not normalize empty to null: empty explicitly asks the host to omit effort, while null
                // leaves the provider's default intact.
                ReasoningEffort = reasoningEffort,
                // Values may contain secrets and are deliberately never logged. The host validates the map
                // before persisting it and applies it only when the conversation's sandbox activates.
                Env = env is { Count: > 0 } ? env : null,
                WorkingDirectoryRelPath = workingDirectory,
                DisableClientTools = disableClientTools,
                ReadOnlyEgress = readOnlyEgress,
                DedicatedSandbox = dedicatedSandbox,
            },
            ct
        );

        // The host's provision route answers 404 for an unresolvable mode (and for an unknown
        // workspace) — before this branch existed that surfaced as a bare HttpRequestException
        // ("response status code does not indicate success: 404"), naming neither the mode nor the
        // host, on every review. Named here and thrown as a CONTRACT failure (bounded retries):
        // a mode id the host cannot resolve stays unresolvable until an operator fixes the
        // configuration or the host's Prompts.yaml, so retrying is pure amplification.
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            var detail = await response.Content.ReadAsStringAsync(ct);
            throw new ReviewHostContractException(
                $"The LmStreaming review host at {_baseUrl} refused to provision the review conversation "
                    + $"(POST api/conversations returned 404). The configured mode id '{modeId}' "
                    + $"(CodeReviewDaemon:LmStreamingModeId) most likely does not resolve on that host - "
                    + $"check the host's Prompts.yaml / user modes. Host response: {detail}"
            );
        }

        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            var detail = await response.Content.ReadAsStringAsync(ct);
            throw new ReviewHostContractException(
                $"The LmStreaming review host at {_baseUrl} rejected the review-conversation contract "
                    + $"(POST api/conversations returned 400). Requested reasoning effort: "
                    + $"'{reasoningEffort ?? "(absent)"}'. Host response: {detail}"
            );
        }

        _ = response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(ct);
        var threadId = ReadStringProperty(body, "threadId");
        // A contract the host did not acknowledge: it predates the field and ignored it.
        var unacknowledged =
            reasoningEffort is not null && !ReadBoolProperty(body, "reasoningEffortAccepted")
                ? $"The LmStreaming review host at {_baseUrl} did not acknowledge requested root reasoning effort "
                    + $"'{reasoningEffort}'. Upgrade the review host before running this review."
            : readOnlyEgress && !ReadBoolProperty(body, "readOnlyEgressAccepted")
                ? $"The LmStreaming review host at {_baseUrl} did not acknowledge requested read-only egress; "
                    + $"thread '{threadId}' was not used and its delete was attempted. Upgrade the review host first."
            // An earlier host narrowed only ADO, so its read-only thread could still push to GitHub.
            : readOnlyEgress && !ReadBoolProperty(body, "readOnlyGitHubAccepted")
                ? $"The LmStreaming review host at {_baseUrl} did not acknowledge read-only GitHub egress; "
                    + $"thread '{threadId}' was not used and its delete was attempted. Upgrade the review host first."
            : dedicatedSandbox && !ReadBoolProperty(body, "dedicatedSandboxAccepted")
                ? $"The LmStreaming review host at {_baseUrl} did not acknowledge a dedicated sandbox; "
                    + $"thread '{threadId}' was not used and its delete was attempted. Upgrade the review host first."
            : null;
        if (unacknowledged is not null)
        {
            try
            {
                _ = await DeleteConversationAsync(threadId, ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Cleanup is best-effort. The stable contract error below is more actionable than a secondary
                // delete failure, and the retention sweeper cannot know this id because provisioning never
                // returned it to the caller.
            }

            throw new ReviewHostContractException(unacknowledged);
        }

        _listing?.Apply(
            threadId,
            _ => new(threadId, null, workspaceId, modeId, providerId, NowMs(), disableClientTools)
        );
        return threadId;
    }

    /// <summary>Updates a conversation's title/preview metadata (e.g. a human-readable "Review PR #n").</summary>
    public async Task UpdateMetadataAsync(string threadId, string? title, string? preview, CancellationToken ct)
    {
        await SendAsync(
            HttpMethod.Put,
            $"api/conversations/{Uri.EscapeDataString(threadId)}/metadata",
            new { Title = title, Preview = preview },
            ct
        );
        if (title is not null)
            _listing?.Apply(threadId, row => row is null ? null : row with { Title = title, LastUpdated = NowMs() });
    }

    /// <summary>
    /// Discards a hosted conversation: the review host evicts its pooled agent and deletes the thread, so
    /// the deep-link <c>?threadId=</c> stops resolving. Returns <c>true</c> when this call deleted it and
    /// <c>false</c> when the host reports it was already gone (404) — an absent conversation is the state
    /// the caller wanted, not a failure, so the retention sweep can treat both as "done" while a genuine
    /// error (auth, 5xx, host down) still throws and leaves the ledger row for the next cycle.
    /// <para>
    /// This is a RETENTION-CEILING operation, never a teardown one. Conversations must outlive their
    /// review — the posted comment's deep-link is the reason the S2S path exists.
    /// </para>
    /// </summary>
    public async Task<bool> DeleteConversationAsync(string threadId, CancellationToken ct)
    {
        using var response = await ExecuteAsync(
            HttpMethod.Delete,
            $"api/conversations/{Uri.EscapeDataString(threadId)}",
            body: null,
            ct
        );

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            _listing?.Apply(threadId, _ => null);
            return false;
        }

        _ = response.EnsureSuccessStatusCode();
        _listing?.Apply(threadId, _ => null);
        return true;
    }

    /// <summary>Checks native workflow publication forwarding and correction suppression before any send.</summary>
    public Task EnsureWorkflowPublicationAsync(
        CancellationToken ct,
        string? providerId = null,
        string? modeId = null,
        bool requireSandboxEnv = false,
        bool requireConversationWorkingDirectory = false
    ) =>
        EnsureHostContractAsync(
            ct,
            requireActionToolSuppression: true,
            requireWorkflowPublication: true,
            requireSandboxEnv: requireSandboxEnv,
            requireConversationWorkingDirectory: requireConversationWorkingDirectory,
            publicationProviderId: providerId,
            publicationModeId: modeId
        );

    /// <summary>
    /// Verifies, WITHOUT creating or queueing anything, that the host implements the three contracts a review
    /// depends on: root reasoning effort, per-turn spawn suppression, and message idempotency.
    /// <para>
    /// Response acknowledgements alone are too late for the FIRST send. An old host ignores unknown request
    /// properties, so the daemon only learns its key was never honored after that turn is already queued and
    /// running — the duplicate the key exists to prevent has been created by the very call that detected the
    /// problem. A capability read has no such side effect, which is also why it (not a probe send) is what a
    /// RESUMED review uses: a resume must never enqueue to find out who it is talking to.
    /// </para>
    /// <para>
    /// Old hosts have no such endpoint and answer 404/405; that is the expected shape of the failure, and it
    /// is reported as a contract failure rather than a transport one so the daemon can bound its retries
    /// instead of re-attempting an incompatibility forever. A rejected CREDENTIAL (401/403) is bounded the
    /// same way and for the same reason: this endpoint carries the host's ordinary inbound-auth policy, so a
    /// refusal here means every subsequent call is refused too. Retrying a wrong or missing shared secret
    /// until the governor's clock runs out only delays the same conclusion.
    /// </para>
    /// </summary>
    public async Task EnsureHostContractAsync(
        CancellationToken ct,
        bool requireResponsesCacheWritePricing = false,
        string? judgeProvider = null,
        bool requireActionToolSuppression = false,
        bool requireWorkflowPublication = false,
        bool requireSandboxEnv = false,
        bool requireConversationWorkingDirectory = false,
        string? publicationProviderId = null,
        string? publicationModeId = null
    )
    {
        var queries = new List<string>();
        if (publicationProviderId is not null)
            queries.Add("providerId=" + Uri.EscapeDataString(publicationProviderId));
        if (publicationModeId is not null)
            queries.Add("modeId=" + Uri.EscapeDataString(publicationModeId));
        var capabilityPath =
            "api/conversations/capabilities" + (queries.Count == 0 ? "" : "?" + string.Join("&", queries));
        using var response = await ExecuteAsync(HttpMethod.Get, capabilityPath, body: null, ct);

        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            throw new ReviewHostContractException(
                $"The LmStreaming review host at {_baseUrl} does not advertise conversation capabilities "
                    + $"(GET api/conversations/capabilities returned {(int)response.StatusCode}), so it "
                    + "predates the root reasoning-effort, per-turn spawn-suppression, and message-idempotency "
                    + "contracts this review requires. Upgrade the review host."
            );
        }

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new ReviewHostContractException(
                $"The LmStreaming review host at {_baseUrl} rejected this daemon's credential on the "
                    + $"capability read (GET api/conversations/capabilities returned "
                    + $"{(int)response.StatusCode}). The inbound S2S secret this daemon presents does not "
                    + "match the host's; no send would be accepted either. Fix the shared secret."
            );
        }

        _ = response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(ct);

        var missing = new List<string>();
        if (!ReadBoolProperty(body, "messageIdempotency"))
        {
            missing.Add("messageIdempotency");
        }

        if (!ReadBoolProperty(body, "spawnSuppression"))
        {
            missing.Add("spawnSuppression");
        }

        if (!ReadBoolProperty(body, "rootReasoningEffort"))
        {
            missing.Add("rootReasoningEffort");
        }
        if (requireResponsesCacheWritePricing && !ReadBoolProperty(body, "responsesCacheWritePricing"))
        {
            missing.Add("responsesCacheWritePricing");
        }

        string[]? fallbackSources = null;
        if (
            judgeProvider is not null
            && !TryReadStringArrayProperty(body, "modelFallbackSourceProviders", out fallbackSources)
        )
        {
            missing.Add("modelFallbackSourceProviders");
        }

        if (requireActionToolSuppression && !ReadBoolProperty(body, "actionToolSuppression"))
        {
            missing.Add("actionToolSuppression");
        }

        if (requireWorkflowPublication && !ReadBoolProperty(body, "workflowPublication"))
        {
            missing.Add("workflowPublication");
        }

        if (requireSandboxEnv && !ReadBoolProperty(body, "sandboxEnv"))
        {
            missing.Add("sandboxEnv");
        }

        if (requireConversationWorkingDirectory && !ReadBoolProperty(body, "conversationWorkingDirectory"))
        {
            missing.Add("conversationWorkingDirectory");
        }

        if (publicationProviderId is not null)
        {
            using var capabilities = JsonDocument.Parse(body);
            if (
                !string.Equals(
                    OptionalString(capabilities.RootElement, "workflowPublicationProviderId"),
                    publicationProviderId,
                    StringComparison.OrdinalIgnoreCase
                )
            )
                missing.Add("native publication for the selected provider");
        }

        if (publicationModeId is not null)
        {
            using var capabilities = JsonDocument.Parse(body);
            if (
                !string.Equals(
                    OptionalString(capabilities.RootElement, "workflowPublicationModeId"),
                    publicationModeId,
                    StringComparison.Ordinal
                )
            )
                missing.Add("provider egress isolation for the selected mode");
        }

        if (missing.Count > 0)
        {
            throw new ReviewHostContractException(
                $"The LmStreaming review host at {_baseUrl} does not support "
                    + $"{string.Join(" and ", missing)}, which this review requires before it may send. "
                    + $"Body: {body}"
            );
        }

        if (judgeProvider is not null && fallbackSources!.Contains(judgeProvider, StringComparer.OrdinalIgnoreCase))
        {
            throw new ReviewHostContractException(
                $"The LmStreaming review host at {_baseUrl} has an available fallback target configured for judge "
                    + $"provider {judgeProvider}. This target may change the model used for the judgment, so the "
                    + "judge requires it to be removed before starting. The runner stopped before sending this request."
            );
        }
    }

    public async Task EnsureWorkingDirectoryContractAsync(CancellationToken ct)
    {
        using var response = await ExecuteAsync(HttpMethod.Get, "api/conversations/capabilities", body: null, ct);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            throw new ReviewHostContractException(
                "The review host predates explicit conversation cwd. Upgrade it before provisioning; no prompt was sent."
            );
        }
        _ = response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!ReadBoolProperty(body, "conversationWorkingDirectory"))
        {
            throw new ReviewHostContractException(
                "The review host does not advertise explicit conversation cwd. No conversation or prompt was created."
            );
        }
    }

    /// <summary>
    /// Fails closed unless the host advertises <c>dedicatedSandbox</c>: per-thread sandboxes jailed to the
    /// thread's working directory, and the <c>sandbox/release</c> route. Read, never probed by a send.
    /// </summary>
    public async Task EnsureDedicatedSandboxContractAsync(CancellationToken ct)
    {
        using var response = await ExecuteAsync(HttpMethod.Get, "api/conversations/capabilities", body: null, ct);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            throw new ReviewHostContractException(
                "The review host predates dedicated sandboxes. Upgrade it before reviewing; no prompt was sent."
            );
        }
        _ = response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!ReadBoolProperty(body, "dedicatedSandbox"))
        {
            throw new ReviewHostContractException(
                "The review host does not advertise dedicated sandboxes. No conversation or prompt was created."
            );
        }
    }

    /// <summary>
    /// Deletes the thread's own sandbox container; its workspace files stay. With
    /// <paramref name="workingDirectory"/> the thread's next turn is jailed there instead, and a thread that ran in
    /// the workspace's shared sandbox becomes a dedicated one. The host refuses (409) while the thread runs.
    /// <para>
    /// A refusal throws <see cref="ReviewHostContractException"/> naming the status and, when it is
    /// <c>unknown_thread</c> on a 404 or one of <see cref="KnownReleaseRefusals"/>, the host's code. The rest of the
    /// host's body is never carried: the runner writes this error to its log, and an upstream body there is arbitrary
    /// text from another service.
    /// </para>
    /// </summary>
    public async Task ReleaseSandboxAsync(string threadId, string? workingDirectory, CancellationToken ct)
    {
        using var response = await ExecuteAsync(
            HttpMethod.Post,
            $"api/conversations/{Uri.EscapeDataString(threadId)}/sandbox/release",
            new { WorkingDirectoryRelPath = workingDirectory },
            ct
        );
        if (!response.IsSuccessStatusCode)
        {
            var code = TryReadStringProperty(await response.Content.ReadAsStringAsync(ct), "code");
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                // The host answers a thread that does not exist, or that this caller cannot see, with its unknown_thread
                // body, and says only that it was not found.
                // Any other 404 is a host without this route: one that predates dedicated sandboxes.
                throw new ReviewHostContractException(
                    code == "unknown_thread"
                        ? $"The review host reports the thread '{threadId}' as not found (404, unknown_thread)."
                        : $"The review host has no sandbox release route (404 for '{threadId}'); it predates dedicated sandboxes."
                );
            }
            var known = code is not null && KnownReleaseRefusals.Contains(code) ? $", {code}" : "";
            throw new ReviewHostContractException(
                $"The review host refused to release the sandbox of '{threadId}' ({(int)response.StatusCode}{known})."
            );
        }
        // A plain release (no directory) moves nothing, so there is no directory to confirm: a 200 means the gateway
        // deleted the thread's container, and the thread keeps its stored directory. Every dedicated thread has one,
        // set when it was provisioned (ProvisionAsync refuses a dedicated sandbox without a working directory).
        if (workingDirectory is not null)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            if (TryReadStringProperty(body, "workingDirectoryRelPath") != workingDirectory)
            {
                throw new ReviewHostContractException(
                    $"The review host did not move '{threadId}' to '{workingDirectory}'."
                );
            }
        }
    }

    /// <summary>The sandbox release refusal codes the host documents; any other code is dropped from the error.</summary>
    internal static readonly IReadOnlySet<string> KnownReleaseRefusals = new HashSet<string>(StringComparer.Ordinal)
    {
        "sandbox_release_while_running",
        "sandbox_release_failed",
        "dedicated_sandbox_required",
        "working_directory_invalid",
        "dedicated_sandbox_mode_unsupported",
    };

    /// <summary>
    /// Whether the host takes manual compaction requests (<c>manualCompaction</c> on
    /// <c>GET api/conversations/capabilities</c>). A host without the capability endpoint, or one that omits the
    /// field, does not. Read this before <see cref="RequestCompactionAsync"/>: an old host answers that route 404,
    /// which reads the same as an unknown thread.
    /// </summary>
    public async Task<bool> SupportsManualCompactionAsync(CancellationToken ct)
    {
        using var response = await ExecuteAsync(HttpMethod.Get, "api/conversations/capabilities", body: null, ct);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            return false;
        }

        _ = response.EnsureSuccessStatusCode();
        return ReadBoolProperty(await response.Content.ReadAsStringAsync(ct), "manualCompaction");
    }

    /// <summary>
    /// Asks the host to compact the conversation's context now, optionally steered by <paramref name="focus"/>.
    /// Returns as soon as the host answers: 202 is an accepted request (its id and <c>queued</c>/<c>running</c>
    /// status), 409 a refusal with the host's reason. Any other status throws, a 404 included.
    /// </summary>
    public async Task<S2SCompactionResult> RequestCompactionAsync(string threadId, string? focus, CancellationToken ct)
    {
        using var response = await ExecuteAsync(
            HttpMethod.Post,
            $"api/conversations/{Uri.EscapeDataString(threadId)}/compaction",
            new { Focus = focus },
            ct
        );

        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            var refusal = await response.Content.ReadAsStringAsync(ct);
            return S2SCompactionResult.Refused(ReadStringProperty(refusal, "reason"));
        }

        _ = response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(ct);
        return new S2SCompactionResult(ReadStringProperty(body, "requestId"), ReadStringProperty(body, "status"), null);
    }

    /// <summary>
    /// Freezes (<paramref name="frozen"/> true) or unfreezes a conversation we own via
    /// <c>POST api/conversations/{threadId}/freeze|unfreeze</c>. A frozen conversation finishes its in-flight
    /// turn (capturing tool results) then stops advancing, so a held review slot can be reclaimed safely.
    /// <para>
    /// A host that does not know the thread (404) answers <see cref="S2SFreezeResult.Present"/> false — the
    /// conversation is not running there, which for a reclaim is the same end state as frozen. An agent the
    /// host refuses to freeze (409, e.g. a provider-owned session) is reported through
    /// <see cref="S2SFreezeResult.Refusal"/> rather than thrown, so the caller decides.
    /// </para>
    /// </summary>
    public async Task<S2SFreezeResult> SetFrozenAsync(string threadId, bool frozen, CancellationToken ct)
    {
        using var response = await ExecuteAsync(
            HttpMethod.Post,
            $"api/conversations/{Uri.EscapeDataString(threadId)}/{(frozen ? "freeze" : "unfreeze")}",
            body: null,
            ct
        );

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return new S2SFreezeResult(Present: false, Frozen: false, Refusal: null);
        }

        if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.Forbidden)
        {
            var refusal = await response.Content.ReadAsStringAsync(ct);
            return new S2SFreezeResult(
                Present: true,
                Frozen: false,
                // A refusal must be reported, never thrown: the body may not be the expected { error } shape
                // (e.g. a plain text 403 page), so parse defensively and fall back to a generic reason.
                Refusal: TryReadStringProperty(refusal, "error") ?? "refused"
            );
        }

        _ = response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(ct);
        using var document = JsonDocument.Parse(body);
        var isFrozen =
            document.RootElement.TryGetProperty("frozen", out var value) && value.ValueKind is JsonValueKind.True;
        return new S2SFreezeResult(Present: true, Frozen: isFrozen, Refusal: null);
    }

    /// <summary>
    /// Queues a user message onto the thread and returns the input id to poll status by.
    /// <para>
    /// <paramref name="suppressSubAgentSpawning"/> asks the host to run THIS turn with no ability to start
    /// new sub-agents (the synthesis turn, after the completion barrier). It is a hard guarantee, not a
    /// hint: when requested, the host must acknowledge it with <c>spawningSuppressed: true</c>, and this
    /// method throws when it does not. That is what makes the call version-safe — a host predating the
    /// field happily ignores the unknown request property and returns a normal 202, so without the
    /// acknowledgement check the daemon would believe it had a guarantee it never got.
    /// </para>
    /// <para>
    /// <paramref name="idempotencyKey"/> is acknowledged the same way and for the same reason. It makes the
    /// send safe to REPEAT: the host records the input under an id derived from the key (folding in the
    /// options that change what the turn does) and reconciles a repeat against its durable accepted-input
    /// ledger, so a caller whose response was lost — a socket reset, or a process that
    /// died between the host accepting and the answer arriving — recovers the same input instead of queueing
    /// a second (minutes-long, sub-agent-fanning) turn. An unacknowledged key means the host minted its own
    /// id and the repeat WOULD duplicate, so the send is failed rather than silently retried into a double
    /// review.
    /// </para>
    /// </summary>
    public async Task<string> SendMessageAsync(
        string threadId,
        string text,
        bool suppressSubAgentSpawning,
        string? idempotencyKey,
        CancellationToken ct,
        bool suppressActionTools = false
    )
    {
        var body = await SendReadAsync(
            HttpMethod.Post,
            $"api/conversations/{Uri.EscapeDataString(threadId)}/messages",
            new
            {
                Text = text,
                SuppressSubAgentSpawning = suppressSubAgentSpawning,
                SuppressActionTools = suppressActionTools,
                IdempotencyKey = idempotencyKey,
            },
            ct
        );

        if (suppressSubAgentSpawning && !ReadBoolProperty(body, "spawningSuppressed"))
        {
            throw new ReviewHostContractException(
                "The review host did not acknowledge the requested sub-agent spawn suppression "
                    + "('spawningSuppressed' was absent or false), so this turn cannot be guaranteed free of "
                    + $"new sub-agents. Upgrade the LmStreaming review host at {_baseUrl}. Body: {body}"
            );
        }

        if (suppressActionTools && !ReadBoolProperty(body, "actionToolsSuppressed"))
        {
            throw new ReviewHostContractException(
                "The review host did not acknowledge action-tool suppression; correction cannot be confirmed safe."
            );
        }

        if (idempotencyKey is not null && !ReadBoolProperty(body, "idempotencyKeyHonored"))
        {
            throw new ReviewHostContractException(
                "The review host did not acknowledge the supplied idempotency key "
                    + "('idempotencyKeyHonored' was absent or false), so re-sending this turn after a lost "
                    + $"response would queue a second one. Upgrade the LmStreaming review host at {_baseUrl}. "
                    + $"Body: {body}"
            );
        }

        return ReadStringProperty(body, "inputId");
    }

    /// <summary>
    /// Resolves a run's status by the input id returned from <see cref="SendMessageAsync"/>. The review
    /// text, once the run is terminal, rides the <c>response</c> field: the server pre-serializes the run's
    /// final assistant non-thinking <c>TextMessage</c> there (snake_case keys), so
    /// <see cref="S2SStatusResult.ResponseText"/> is its <c>text</c> property.
    /// </summary>
    public async Task<S2SStatusResult> GetStatusByInputIdAsync(string threadId, string inputId, CancellationToken ct)
    {
        var body = await SendReadAsync(
            HttpMethod.Get,
            $"api/conversations/{Uri.EscapeDataString(threadId)}/status?inputId={Uri.EscapeDataString(inputId)}",
            body: null,
            ct
        );
        return ParseStatus(body);
    }

    internal async Task RequireUnacceptedInputAsync(string threadId, string inputId, CancellationToken ct)
    {
        using var response = await ExecuteAsync(
            HttpMethod.Get,
            $"api/conversations/{Uri.EscapeDataString(threadId)}/status?inputId={Uri.EscapeDataString(inputId)}",
            null,
            ct
        );
        var body = await response.Content.ReadAsStringAsync(ct);
        if (
            response.StatusCode != HttpStatusCode.NotFound
            || JsonNode.Parse(body)?["code"]?.GetValue<string>() != "unknown_inputId"
        )
            throw new InvalidOperationException("The host did not confirm that this input was never accepted.");
    }

    internal async Task RequireIdleAsync(string threadId, CancellationToken ct)
    {
        if (!await IsConversationIdleAsync(threadId, ct).ConfigureAwait(false))
            throw new InvalidOperationException("Hosted conversation is not proven idle.");
    }

    internal async Task<bool> IsConversationIdleAsync(string threadId, CancellationToken ct)
    {
        var body = await SendReadAsync(
                HttpMethod.Get,
                $"api/conversations/{Uri.EscapeDataString(threadId)}/run-state",
                body: null,
                ct
            )
            .ConfigureAwait(false);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (
            root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("threadId", out var identity)
            || identity.ValueKind != JsonValueKind.String
            || identity.GetString() != threadId
            || !root.TryGetProperty("isInProgress", out var active)
            || active.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
        )
            throw new InvalidOperationException("Hosted conversation activity could not be verified.");
        return active.ValueKind == JsonValueKind.False;
    }

    public async Task EnsureConversationBindingAsync(
        string threadId,
        string workspaceId,
        string providerId,
        string modeId,
        CancellationToken ct
    )
    {
        var row =
            await CurrentConversationAsync(threadId, ct)
            ?? throw new ReviewHostContractException("Bound conversation metadata was not found; no prompt sent.");
        if (row.Workspace != workspaceId || row.Provider != providerId || row.Mode != modeId)
        {
            throw new ReviewHostContractException(
                "Bound conversation workspace/provider/mode differs; no prompt sent."
            );
        }
    }

    /// <summary>
    /// Finds the most recently-updated hosted conversation whose title starts with
    /// <paramref name="titlePrefix"/> and whose workspace/mode match, or null if none exists. The
    /// review client stamps each PR's conversation title as <c>{repo}-{pr}-{sha}</c>
    /// (<see cref="UpdateMetadataAsync"/>), so the host's own conversation list is the durable,
    /// cross-run PR→conversation mapping — no separate binding store is required. Provider is NOT
    /// matched here: a re-review may run a different model, and the caller reconciles it via
    /// <see cref="EnsureConversationReusableAsync"/>. A headless match
    /// (<see cref="S2SConversationMatch.ClientToolsDisabled"/>) is preferred over a newer one that is not; a
    /// match that is not headless is still returned when no headless one exists, so the caller can see it.
    /// </summary>
    public async Task<S2SConversationMatch?> FindConversationByTitlePrefixAsync(
        string titlePrefix,
        string workspaceId,
        string modeId,
        CancellationToken ct
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(titlePrefix);
        S2SConversationMatch? best = null;
        var bestUpdated = long.MinValue;
        foreach (var row in await ListedConversationsAsync(stopAtThread: null, ct))
        {
            if (
                row.Title is null
                || !row.Title.StartsWith(titlePrefix, StringComparison.Ordinal)
                || row.Workspace != workspaceId
                || row.Mode != modeId
            )
            {
                continue;
            }
            // A headless match outranks any match that still has the question tools, whatever its age.
            if (
                best is null
                || (
                    row.ClientToolsDisabled == best.ClientToolsDisabled
                        ? row.LastUpdated >= bestUpdated
                        : row.ClientToolsDisabled
                )
            )
            {
                best = new S2SConversationMatch(row.ThreadId, row.Provider, row.ClientToolsDisabled);
                bestUpdated = row.LastUpdated;
            }
        }
        return best;
    }

    /// <summary>
    /// Whether the listed conversation <paramref name="threadId"/> was provisioned headless, so it has no
    /// <c>AskUserQuestion</c> or <c>NotifyClient</c>. Null when the listing does not contain the thread. A host
    /// that predates the <c>clientToolsDisabled</c> field reports every conversation as not headless.
    /// </summary>
    public async Task<bool?> GetClientToolsDisabledAsync(string threadId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        return (await ListedConversationAsync(threadId, ct))?.ClientToolsDisabled;
    }

    /// <summary>
    /// Switches an idle conversation's provider (model) to <paramref name="providerId"/> via
    /// <c>POST api/conversations/{threadId}/provider</c>. The host allows this only while no run is
    /// streaming (our re-review case — the conversation is idle between reviews) and preserves the
    /// thread's workspace and mode.
    /// </summary>
    public async Task SwitchProviderAsync(string threadId, string providerId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        await SendAsync(
            HttpMethod.Post,
            $"api/conversations/{Uri.EscapeDataString(threadId)}/provider",
            new { ProviderId = providerId },
            ct
        );
        _listing?.Apply(threadId, row => row is null ? null : row with { Provider = providerId });
    }

    /// <summary>
    /// Reuse-path counterpart to <see cref="EnsureConversationBindingAsync"/>: validates that the
    /// conversation's bound-for-life workspace and mode match, and if its provider differs from
    /// <paramref name="providerId"/>, switches it to the current model instead of refusing. Reasoning
    /// effort is a provision-time property with no switch endpoint, so a reused conversation simply
    /// continues in its original effort. Never throws on a provider difference.
    /// </summary>
    public async Task EnsureConversationReusableAsync(
        string threadId,
        string workspaceId,
        string providerId,
        string modeId,
        CancellationToken ct
    )
    {
        var row =
            await CurrentConversationAsync(threadId, ct)
            ?? throw new ReviewHostContractException("Reused conversation metadata was not found; no prompt sent.");
        if (row.Workspace != workspaceId || row.Mode != modeId)
        {
            throw new ReviewHostContractException("Reused conversation workspace/mode differs; no prompt sent.");
        }
        if (!string.Equals(row.Provider, providerId, StringComparison.Ordinal))
        {
            await SwitchProviderAsync(threadId, providerId, ct);
        }
    }

    private async Task<ConversationListingCache.Row?> ListedConversationAsync(string threadId, CancellationToken ct) =>
        (await ListedConversationsAsync(threadId, ct)).FirstOrDefault(row => row.ThreadId == threadId);

    /// <summary>
    /// <paramref name="threadId"/>'s row as the host lists it now, read past the shared copy, which then takes it.
    /// A binding check must see the current workspace, mode and provider: another caller may have switched the
    /// conversation since the copy was fetched, and the copy would pass a binding the host no longer has.
    /// ReviewRunner holds its per-PR lease; MergeRunner holds its source-ref lease. Both await binding before
    /// their own writes to the same conversation. This whole-row refresh relies on that ordering rather than
    /// merging an overlapping own write.
    /// </summary>
    private async Task<ConversationListingCache.Row?> CurrentConversationAsync(string threadId, CancellationToken ct)
    {
        var current = (await FetchListingAsync(threadId, ct)).FirstOrDefault(row => row.ThreadId == threadId);
        _listing?.Apply(threadId, cached => cached is null ? null : current);
        return current;
    }

    /// <summary>
    /// The host's conversation listing, newest first, from the shared copy when there is one. Without a copy, a
    /// lookup for <paramref name="stopAtThread"/> stops paging at the page that holds it.
    /// </summary>
    private Task<IReadOnlyList<ConversationListingCache.Row>> ListedConversationsAsync(
        string? stopAtThread,
        CancellationToken ct
    ) =>
        _listing is null
            ? FetchListingAsync(stopAtThread, ct)
            : _listing.RowsAsync(token => FetchListingAsync(null, token), stopAtThread, ct);

    // The host reads every conversation's key for each created-order page, whatever its size, so the largest page
    // it allows costs the same per call as the smallest and needs a tenth of the calls.
    private const int ListingPageSize = 1000;

    // The newest conversations a lookup can see. Older ones are reported as not found.
    private const int ListingWindow = 10000;

    private async Task<IReadOnlyList<ConversationListingCache.Row>> FetchListingAsync(
        string? stopAtThread,
        CancellationToken ct
    )
    {
        var listed = new List<ConversationListingCache.Row>();
        // Pages are read by offset, so a conversation created between two page reads pushes the last row of one
        // page onto the next and it is listed twice. One row per thread, or a write applied to the first copy
        // leaves the second one behind.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var offset = 0; offset < ListingWindow; offset += ListingPageSize)
        {
            var body = await SendReadAsync(
                HttpMethod.Get,
                $"api/conversations?limit={ListingPageSize}&offset={offset}&sort=created",
                body: null,
                ct
            );
            using var document = JsonDocument.Parse(body);
            var rows = document.RootElement;
            if (rows.ValueKind != JsonValueKind.Array)
            {
                throw new ReviewHostContractException("Conversation metadata listing is invalid.");
            }
            foreach (var row in rows.EnumerateArray())
            {
                if (ListedString(row, "threadId") is not { } threadId || !seen.Add(threadId))
                {
                    continue;
                }
                listed.Add(
                    new(
                        threadId,
                        ListedString(row, "title"),
                        ListedString(row, "workspace"),
                        ListedString(row, "mode"),
                        ListedString(row, "provider"),
                        row.TryGetProperty("lastUpdated", out var lu) && lu.ValueKind == JsonValueKind.Number
                            ? lu.GetInt64()
                            : 0,
                        row.TryGetProperty("clientToolsDisabled", out var flag) && flag.ValueKind == JsonValueKind.True
                    )
                );
                if (threadId == stopAtThread)
                {
                    return listed;
                }
            }
            if (rows.GetArrayLength() < ListingPageSize)
            {
                break;
            }
        }
        return listed;
    }

    private static string? ListedString(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public async Task<S2SRunState> GetRunStateAsync(string threadId, CancellationToken ct)
    {
        var body = await SendReadAsync(
            HttpMethod.Get,
            $"api/conversations/{Uri.EscapeDataString(threadId)}/run-state",
            body: null,
            ct
        );
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (
            !root.TryGetProperty("isInProgress", out var active)
            || active.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
        )
        {
            throw new ReviewHostContractException("The host omitted the global conversation run state.");
        }
        var run =
            root.TryGetProperty("currentRunId", out var value) && value.ValueKind != JsonValueKind.Null
                ? value.GetString()
                : null;
        return new S2SRunState(active.GetBoolean(), run);
    }

    /// <summary>
    /// Reads the host's provider catalog (<c>GET api/providers</c>): provider id to its availability now. Ids
    /// compare case-insensitively, as the host normalizes them.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, bool>> GetProvidersAsync(CancellationToken ct)
    {
        using var document = JsonDocument.Parse(await SendReadAsync(HttpMethod.Get, "api/providers", null, ct));
        if (
            !document.RootElement.TryGetProperty("providers", out var providers)
            || providers.ValueKind != JsonValueKind.Array
        )
        {
            throw new JsonException("The provider catalog has no providers list.");
        }

        var catalog = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in providers.EnumerateArray())
        {
            if (provider.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
            {
                catalog[id.GetString()!] =
                    !provider.TryGetProperty("available", out var available)
                    || available.ValueKind != JsonValueKind.False;
            }
        }

        return catalog;
    }

    /// <summary>
    ///     Creates user chat mode <paramref name="name"/> from <paramref name="payload"/>, or replaces the one already
    ///     named so, and returns its id. The host mints mode ids, so the name is the identity. A system mode of that
    ///     name is refused, never edited. Both requests send <see cref="ChatModeReplacement"/>, so a replaced mode
    ///     holds exactly what a fresh one would.
    /// </summary>
    public async Task<string> EnsureChatModeAsync(string name, JsonObject payload, CancellationToken ct)
    {
        payload = ChatModeReplacement(payload);
        using var modes = JsonDocument.Parse(await SendReadAsync(HttpMethod.Get, "api/chat-modes", null, ct));
        string? existing = null;
        foreach (var mode in modes.RootElement.EnumerateArray())
        {
            if (!mode.TryGetProperty("name", out var named) || named.GetString() != name)
            {
                continue;
            }
            if (mode.TryGetProperty("isSystemDefined", out var system) && system.ValueKind == JsonValueKind.True)
            {
                throw new InvalidOperationException($"'{name}' is a system chat mode; it is never edited.");
            }
            existing = mode.GetProperty("id").GetString();
            break;
        }
        var body = existing is null
            ? await SendReadAsync(HttpMethod.Post, "api/chat-modes", payload, ct)
            : await SendReadAsync(HttpMethod.Put, $"api/chat-modes/{Uri.EscapeDataString(existing)}", payload, ct);
        using var saved = JsonDocument.Parse(body);
        return saved.RootElement.GetProperty("id").GetString()
            ?? throw new ReviewHostContractException("The host saved the chat mode but returned no id.");
    }

    /// <summary>
    ///     The optional fields of the host's chat-mode body (<c>ChatModeCreateUpdate</c>). An update keeps the stored
    ///     value of an omitted one, and a create stores null for it.
    /// </summary>
    internal static readonly IReadOnlyList<string> S_chatModeOptionalFields =
    [
        "description",
        "enabledTools",
        "enabledBuiltInTools",
        "enabledCapabilityTools",
        "subAgentPrompt",
        "subAgentPromptPlacement",
        "subAgentRequiredTools",
        "subAgentReasoningEffort",
        "subAgentModelIntelligenceByType",
        "defaultSubAgentModelIntelligence",
        "env",
        "tiers",
    ];

    // Every field of the host's chat-mode body, by the name the host writes it under.
    private static readonly IReadOnlyList<string> S_chatModeFields =
    [
        "name",
        "systemPrompt",
        .. S_chatModeOptionalFields,
    ];

    /// <summary>
    ///     A copy of <paramref name="payload"/> with every field under the name the host writes it, and every optional
    ///     field it omits set to an explicit null, the value a create stores for it. Sent as an update, it replaces the
    ///     stored mode instead of merging into it.
    /// </summary>
    internal static JsonObject ChatModeReplacement(JsonObject payload)
    {
        var replacement = new JsonObject();
        foreach (var (key, value) in payload)
        {
            // The host binds field names in any letter case, so "SubAgentPrompt" sets subAgentPrompt. Kept as
            // written, the null fill below would add a second subAgentPrompt, and a run's check would compare the
            // stored subAgentPrompt with nothing.
            var field =
                S_chatModeFields.FirstOrDefault(name => string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
                ?? key;
            if (replacement.ContainsKey(field))
            {
                throw new ArgumentException($"The chat mode sets {field} twice, in different letter cases.");
            }
            replacement[field] = value?.DeepClone();
        }
        foreach (var field in S_chatModeOptionalFields)
        {
            if (!replacement.ContainsKey(field))
            {
                replacement[field] = null;
            }
        }
        return replacement;
    }

    /// <summary>Chat mode <paramref name="modeId"/> as the host stores it (<c>GET api/chat-modes/{id}</c>).</summary>
    public async Task<JsonObject> GetChatModeAsync(string modeId, CancellationToken ct) =>
        JsonNode.Parse(await SendReadAsync(HttpMethod.Get, $"api/chat-modes/{Uri.EscapeDataString(modeId)}", null, ct))
            as JsonObject
        ?? throw new ReviewHostContractException($"The host returned no chat mode object for {modeId}.");

    /// <summary>Whether the host resolves chat mode <paramref name="modeId"/> (<c>GET api/chat-modes/{id}</c>; 404 = no).</summary>
    public async Task<bool> ModeExistsAsync(string modeId, CancellationToken ct)
    {
        using var response = await ExecuteAsync(
            HttpMethod.Get,
            $"api/chat-modes/{Uri.EscapeDataString(modeId)}",
            body: null,
            ct
        );
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        _ = response.EnsureSuccessStatusCode();
        return true;
    }

    /// <summary>
    /// Reads the conversation-wide usage and cost aggregate (root plus every descendant) via
    /// <c>GET api/conversations/{threadId}/usage</c>, as the host serialized it. Returns <c>null</c> when the
    /// host answers 404: it has recorded no usage for the thread, or does not know it. Any other failure throws.
    /// </summary>
    public async Task<JsonElement?> GetUsageAsync(string threadId, CancellationToken ct)
    {
        using var response = await ExecuteAsync(
            HttpMethod.Get,
            $"api/conversations/{Uri.EscapeDataString(threadId)}/usage",
            body: null,
            ct
        );
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        _ = response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return document.RootElement.Clone();
    }

    /// <summary>
    /// Reads the versioned recursive descendant graph (schema v1) for <paramref name="rootThreadId"/> via
    /// <c>GET api/conversations/{rootThreadId}/subagents?recursive=true</c>, for the S2S review-completion
    /// source to feed the shared review-completion barrier.
    /// Fails closed (throws <see cref="InvalidOperationException"/> with the raw body embedded) on
    /// anything that is not an unambiguous schema-v1 tree: a missing/unsupported <c>schemaVersion</c>,
    /// the OLD flat (bare-array, pre-versioned) response shape, or a node missing a required
    /// relationship field (<c>agentId</c>/<c>threadId</c>/<c>parentThreadId</c>/<c>depth</c>/
    /// <c>template</c>/<c>status</c>) — an incompatible response is never silently treated as an empty,
    /// successful tree. An unrecognized <c>status</c> string maps to <see cref="ReviewSubAgentStatus.Unknown"/>
    /// rather than throwing or defaulting to a terminal value.
    /// <para>
    /// <b>Deployment order:</b> the review host's recursive endpoint must already be deployed and
    /// serving schema v1 before this client (and the daemon completion barrier that depends on it) is
    /// enabled — enabling the barrier first would fail closed against a host that has not been upgraded
    /// yet.
    /// </para>
    /// </summary>
    public async Task<ReviewSubAgentTreeSnapshot> GetSubAgentTreeAsync(string rootThreadId, CancellationToken ct)
    {
        using var response = await ExecuteAsync(
            HttpMethod.Get,
            $"api/conversations/{Uri.EscapeDataString(rootThreadId)}/subagents?recursive=true",
            body: null,
            ct
        );
        var body = await response.Content.ReadAsStringAsync(ct);
        if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                if (
                    document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("code", out var code)
                    && code.ValueKind == JsonValueKind.String
                    && code.GetString() == "hierarchy_busy"
                )
                    throw new HierarchyBusyException();
            }
            catch (JsonException)
            {
                // An unrecognized error remains an HTTP failure, never a retryable empty tree.
            }
        }
        _ = response.EnsureSuccessStatusCode();
        return ParseSubAgentTree(body);
    }

    /// <summary>
    /// Reads one collaborating agent's transcript via
    /// <c>GET api/conversations/{rootThreadId}/agents/{agentId}/transcript</c> — the read half of the
    /// agent directory the review host publishes over HTTP (<see cref="GetSubAgentTreeAsync"/> is the
    /// roster half). <paramref name="agentId"/> is the <c>AgentId</c> carried by a
    /// <see cref="ReviewSubAgentNode"/>, which is exactly the key the host's hierarchy projection
    /// resolves.
    /// <para>
    /// The daemon reads with no <c>viewer</c>, so the host authorizes it as the ROOT agent — an ancestor
    /// of every descendant, and therefore allowed by the transcript visibility policy. Reasoning is
    /// stripped host-side and never appears in the response.
    /// </para>
    /// <para>
    /// Unlike the sub-agent tree, this route legitimately returns a BARE JSON array (the host's
    /// <c>Ok(result.Messages)</c>), so a bare array is the success shape here — not the version skew it
    /// signals there. Anything that is not an array throws with the raw body embedded rather than being
    /// silently read as an empty transcript.
    /// </para>
    /// </summary>
    public async Task<IReadOnlyList<ReviewAgentTranscriptEntry>> GetAgentTranscriptAsync(
        string rootThreadId,
        string agentId,
        CancellationToken ct
    )
    {
        var body = await SendReadAsync(
            HttpMethod.Get,
            $"api/conversations/{Uri.EscapeDataString(rootThreadId)}"
                + $"/agents/{Uri.EscapeDataString(agentId)}/transcript",
            body: null,
            ct
        );
        return ParseAgentTranscript(body);
    }

    /// <summary>
    /// Reads the root review conversation's own messages via
    /// <c>GET api/conversations/{threadId}/messages</c> — the lead reviewer's transcript.
    /// <para>
    /// A different route from <see cref="GetAgentTranscriptAsync"/> because it has to be. The host's
    /// agent-transcript route resolves its <c>agentId</c> against the polled thread's <b>descendants</b>,
    /// so the root agent is not a candidate there and no id can name it. The messages route serves an
    /// ordinary (non <c>subagent-</c>/<c>workflow-</c>) root conversation to a machine caller and returns
    /// the same persisted-message array, which is why the same parser applies unchanged.
    /// </para>
    /// <para>
    /// Note this route does <b>not</b> strip reasoning the way the descendant route does; the caller is
    /// responsible for deciding what of it is worth retaining.
    /// </para>
    /// </summary>
    public async Task<IReadOnlyList<ReviewAgentTranscriptEntry>> GetConversationTranscriptAsync(
        string threadId,
        CancellationToken ct
    )
    {
        var body = await SendReadAsync(
            HttpMethod.Get,
            $"api/conversations/{Uri.EscapeDataString(threadId)}/messages",
            body: null,
            ct
        );
        return ParseAgentTranscript(body);
    }

    public sealed class HierarchyBusyException()
        : HttpRequestException("Hierarchy discovery is temporarily busy.", null, HttpStatusCode.ServiceUnavailable);

    // ── HTTP plumbing ────────────────────────────────────────────────────────────────────────────

    private async Task SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var response = await ExecuteAsync(method, path, body, ct);
        _ = response.EnsureSuccessStatusCode();
    }

    private async Task<string> SendReadAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var response = await ExecuteAsync(method, path, body, ct);
        _ = response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct);
    }

    private async Task<HttpResponseMessage> ExecuteAsync(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken ct
    )
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        // Auth headers on EVERY request. The inbound guard is marker-gated (armed by X-S2S-Auth OR
        // X-Sbx-App-Id), and the sandbox session binds to whatever app id the caller forwards — so both
        // must ride each call. Values are only ever written to headers, never logged.
        if (!string.IsNullOrEmpty(_s2sSecret))
        {
            request.Headers.TryAddWithoutValidation("X-S2S-Auth", _s2sSecret);
        }

        if (!string.IsNullOrEmpty(_sandboxAppId))
        {
            request.Headers.TryAddWithoutValidation("X-Sbx-App-Id", _sandboxAppId);
        }

        if (!string.IsNullOrEmpty(_sandboxAppKey))
        {
            request.Headers.TryAddWithoutValidation("X-Sbx-App-Key", _sandboxAppKey);
        }

        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, JsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        try
        {
            return await _httpClient.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
            when (ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused })
        {
            // Connection-REFUSED means the review host isn't listening — the actionable "start it" case.
            // Other socket errors are genuine HTTP-layer failures and propagate as HttpRequestException.
            throw new S2SConnectionException(S2SConnectionException.BuildMessage(_baseUrl), ex);
        }
        // Retained for the fake-handler unit test path (which injects a bare SocketException) and as
        // defensiveness: a real HttpClient wraps SocketException in HttpRequestException.
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
        {
            throw new S2SConnectionException(S2SConnectionException.BuildMessage(_baseUrl), ex);
        }
    }

    private static S2SStatusResult ParseStatus(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        var status =
            root.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String
                ? s.GetString()!
                : throw new InvalidOperationException(
                    $"Status response did not contain a 'status' string. Body: {body}"
                );

        string? runId =
            root.TryGetProperty("runId", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;

        // response is the pre-serialized final assistant message (snake_case keys); the review text is its
        // "text" property. Absent/non-object/non-text ⇒ null (run not terminal yet, or a tool-only run).
        string? responseText = null;
        if (
            root.TryGetProperty("response", out var resp)
            && resp.ValueKind == JsonValueKind.Object
            && resp.TryGetProperty("text", out var t)
            && t.ValueKind == JsonValueKind.String
        )
        {
            responseText = t.GetString();
        }

        return new S2SStatusResult(status, runId, responseText);
    }

    private static string ReadStringProperty(string body, string propertyName)
    {
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString();
            if (!string.IsNullOrEmpty(text))
            {
                return text;
            }
        }

        throw new InvalidOperationException($"Server response did not contain a '{propertyName}' string. Body: {body}");
    }

    /// <summary>
    /// Like <see cref="ReadStringProperty"/> but returns null instead of throwing when the body is not JSON or
    /// the property is missing. Used for refusal bodies, which must be surfaced, not thrown.
    /// </summary>
    private static string? TryReadStringProperty(string body, string propertyName)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String)
            {
                var text = value.GetString();
                if (!string.IsNullOrEmpty(text))
                {
                    return text;
                }
            }
        }
        catch (JsonException)
        {
            // Non-JSON refusal body (e.g. a plain 403/409 page); caller falls back to a generic reason.
        }

        return null;
    }

    private static bool ReadBoolProperty(string body, string propertyName)
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.True;
    }

    private static bool TryReadStringArrayProperty(string body, string propertyName, out string[]? values)
    {
        values = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (
                !doc.RootElement.TryGetProperty(propertyName, out var value)
                || value.ValueKind != JsonValueKind.Array
                || value.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String)
            )
            {
                return false;
            }

            values = [.. value.EnumerateArray().Select(item => item.GetString()!)];
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static T Deserialize<T>(string body)
    {
        return JsonSerializer.Deserialize<T>(body, JsonOptions)
            ?? throw new InvalidOperationException(
                $"Could not parse a {typeof(T).Name} from the server response. Body: {body}"
            );
    }

    private static ReviewSubAgentTreeSnapshot ParseSubAgentTree(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        if (root.ValueKind != JsonValueKind.Object)
        {
            // The OLD flat (pre-versioned) endpoint returns a bare SubAgentSummary[] array — never treat
            // that as an empty, successful schema-v1 tree.
            throw new InvalidOperationException(
                $"Sub-agent tree response was not a schema-v1 object (got a bare array — the old, "
                    + $"pre-versioned flat shape?). Body: {body}"
            );
        }

        if (
            !root.TryGetProperty("schemaVersion", out var versionElement)
            || versionElement.ValueKind != JsonValueKind.Number
            || versionElement.GetInt32() != 1
        )
        {
            throw new InvalidOperationException(
                $"Sub-agent tree response has a missing or unsupported schemaVersion (only 1 is "
                    + $"supported). Body: {body}"
            );
        }

        if (!root.TryGetProperty("nodes", out var nodesElement) || nodesElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException(
                $"Sub-agent tree response did not contain a 'nodes' array. Body: {body}"
            );
        }

        var nodes = new List<ReviewSubAgentNode>(nodesElement.GetArrayLength());
        foreach (var element in nodesElement.EnumerateArray())
        {
            nodes.Add(ParseNode(element, body));
        }

        return new ReviewSubAgentTreeSnapshot(nodes);
    }

    private static ReviewSubAgentNode ParseNode(JsonElement element, string fullBody)
    {
        return new ReviewSubAgentNode
        {
            AgentId = RequireString(element, "agentId", fullBody),
            ThreadId = RequireString(element, "threadId", fullBody),
            ParentThreadId = RequireString(element, "parentThreadId", fullBody),
            Depth = RequireInt(element, "depth", fullBody),
            Template = RequireString(element, "template", fullBody),
            Status = ParseNodeStatus(RequireString(element, "status", fullBody)),
            Name = OptionalString(element, "name"),
            TerminalAtUtc = OptionalDateTimeOffset(element, "terminalAtUtc"),
            LastActivityUtc = OptionalDateTimeOffset(element, "lastActivityUtc"),
            FailureCode = OptionalString(element, "failureCode"),
            // OPTIONAL, and this is a compatibility requirement rather than a style choice. The daemon and
            // the S2S host deploy independently, so a new daemon polls an old host that omits these three
            // entirely. RequireString here would turn that omission into a throw at the settlement barrier
            // and fail the whole review over a presentation field. Adding optional fields is why the wire
            // does NOT get a schemaVersion bump for this: bumping to 2 makes every new daemon throw against
            // every not-yet-updated host.
            EffectiveModelId = OptionalString(element, "effectiveModelId"),
            EffectiveModelIntelligence = OptionalInt(element, "effectiveModelIntelligence"),
            ModelSelectionSource = OptionalString(element, "modelSelectionSource"),
            RequestedReasoningEffort = OptionalReasoningEffort(element, "requestedReasoningEffort"),
            ShapedReasoningEffort = OptionalReasoningEffort(
                element,
                "shapedReasoningEffort",
                allowProviderOnlyValues: true
            ),
        };
    }

    private static string RequireString(JsonElement element, string propertyName, string fullBody)
    {
        // An empty string is treated the same as an absent property: a relationship field such as
        // "agentId"/"threadId"/"parentThreadId" is never legitimately empty, so this must fail closed
        // rather than let a blank identifier flow into the barrier — mirroring ReadStringProperty's
        // existing IsNullOrEmpty rejection elsewhere in this file.
        if (element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString();
            if (!string.IsNullOrEmpty(text))
            {
                return text;
            }
        }

        throw new InvalidOperationException(
            $"Sub-agent tree node is missing the required '{propertyName}' string field. Body: {fullBody}"
        );
    }

    private static int RequireInt(JsonElement element, string propertyName, string fullBody) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt32()
            : throw new InvalidOperationException(
                $"Sub-agent tree node is missing the required '{propertyName}' number field. Body: {fullBody}"
            );

    private static string? OptionalString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>
    /// Reads only the closed effort vocabulary produced by the review host. Requested effort is the
    /// provider-independent enum vocabulary; shaped effort additionally admits provider-only values.
    /// Anything else is untrusted presentation data and is omitted rather than retained as telemetry.
    /// </summary>
    private static string? OptionalReasoningEffort(
        JsonElement element,
        string propertyName,
        bool allowProviderOnlyValues = false
    )
    {
        var effort = OptionalString(element, propertyName)?.Trim().ToLowerInvariant();
        return effort switch
        {
            "low" or "medium" or "high" or "xhigh" => effort,
            "none" or "minimal" or "max" when allowProviderOnlyValues => effort,
            _ => null,
        };
    }

    /// <summary>
    /// Reads an optional integer node field. A property that is absent, null, or not an integral number
    /// reads as null rather than throwing — the same fail-soft contract as <see cref="OptionalString"/>,
    /// for the same reason: these fields are presentation, and an old host omits them.
    /// </summary>
    private static int? OptionalInt(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var parsed)
            ? parsed
            : null;

    private static DateTimeOffset? OptionalDateTimeOffset(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetDateTimeOffset()
            : null;

    /// <summary>
    /// Maps the wire status string to <see cref="ReviewSubAgentStatus"/> case-insensitively. Any value that
    /// is not exactly one of Running/Completed/Error/Stopped maps to <see cref="ReviewSubAgentStatus.Unknown"/>
    /// — parsed as a plain string first (never <c>JsonSerializer.Deserialize&lt;ReviewSubAgentStatus&gt;</c>
    /// against the C# enum directly), so an unrecognized or new wire status never throws a JSON enum error
    /// and never silently defaults to a terminal value.
    /// </summary>
    private static ReviewSubAgentStatus ParseNodeStatus(string status) =>
        status.ToLowerInvariant() switch
        {
            "running" => ReviewSubAgentStatus.Running,
            "completed" => ReviewSubAgentStatus.Completed,
            "error" => ReviewSubAgentStatus.Error,
            "stopped" => ReviewSubAgentStatus.Stopped,
            _ => ReviewSubAgentStatus.Unknown,
        };

    /// <summary>
    /// Parses the transcript route's bare array of persisted-message rows. Every field is read
    /// defensively: this feeds a diagnostic artifact, so a row the host shapes slightly differently
    /// should degrade to a blank field rather than abort the whole transcript — but a body that is not
    /// an array at all is a contract failure and throws with the body embedded.
    /// </summary>
    private static IReadOnlyList<ReviewAgentTranscriptEntry> ParseAgentTranscript(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        if (root.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException(
                "Agent transcript response was not a JSON array — the review host may predate the "
                    + $"transcript route or returned an error envelope. Body: {body}"
            );
        }

        var messages = new List<ReviewAgentTranscriptEntry>(root.GetArrayLength());
        foreach (var element in root.EnumerateArray())
        {
            var messageJson = OptionalString(element, "messageJson");
            messages.Add(
                new ReviewAgentTranscriptEntry(
                    MessageType: OptionalString(element, "messageType") ?? string.Empty,
                    Role: OptionalString(element, "role") ?? string.Empty,
                    FromAgent: OptionalString(element, "fromAgent"),
                    TimestampUtc: element.TryGetProperty("timestamp", out var ts)
                    && ts.ValueKind == JsonValueKind.Number
                        ? DateTimeOffset.FromUnixTimeMilliseconds(ts.GetInt64())
                        : null,
                    Body: ExtractTranscriptBody(messageJson),
                    ToolCallId: ExtractToolCallId(messageJson)
                )
            );
        }

        return messages;
    }

    /// <summary>
    /// Reads the <c>tool_call_id</c> of a tool call or tool result payload, or null when there is none or the
    /// payload is not a JSON object. A reader that pairs calls with results treats null as unreadable.
    /// </summary>
    private static string? ExtractToolCallId(string? messageJson)
    {
        if (string.IsNullOrWhiteSpace(messageJson) || !messageJson.Contains("tool_call_id", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(messageJson);
            return
                doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("tool_call_id", out var id)
                && id.ValueKind == JsonValueKind.String
                ? id.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reduces one persisted <c>messageJson</c> payload to the text worth writing down. The host
    /// serializes every <c>IMessage</c> shape through the same field, so this tries the two that carry
    /// plain prose and otherwise keeps the payload verbatim — an unrecognized shape is preserved rather
    /// than dropped, because dropping it would silently lose the very reviewer output we are collecting.
    /// </summary>
    private static string ExtractTranscriptBody(string? messageJson)
    {
        if (string.IsNullOrWhiteSpace(messageJson))
        {
            return string.Empty;
        }

        try
        {
            using var doc = JsonDocument.Parse(messageJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var name in new[] { "text", "content" })
                {
                    if (doc.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                    {
                        return value.GetString() ?? string.Empty;
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON (or not the shape we hoped for) — keep the raw payload below.
        }

        return messageJson;
    }
}

/// <summary>A workspace as returned by the review host's <c>api/workspaces</c> list/create endpoints.</summary>
internal sealed record S2SWorkspace(string Id, string Name, string DirectoryRelPath, IReadOnlyList<string> Marketplaces)
{
    public bool IsSystemDefined { get; init; }
    public IReadOnlyList<AchieveAi.LmDotnetTools.Sandbox.SandboxPluginRef>? PluginSelection { get; init; }
    public int? PluginsRevision { get; init; }
}

/// <summary>
/// A polled run status: the top-level <c>Status</c> string (one of <c>NotStarted</c>/<c>InProgress</c>/
/// <c>Completed</c>/<c>Errored</c>/<c>Interrupted</c>), the run id, and the final assistant text once the
/// run is terminal (null while still running).
/// </summary>
internal sealed record S2SStatusResult(string Status, string? RunId, string? ResponseText);

internal sealed record S2SRunState(bool IsInProgress, string? CurrentRunId);

/// <summary>A hosted conversation located by title prefix: its thread id, currently-bound provider, and whether it
/// was provisioned headless (no client tools).</summary>
internal sealed record S2SConversationMatch(string ThreadId, string? Provider, bool ClientToolsDisabled);

/// <summary>Outcome of a freeze/unfreeze call. <see cref="Present"/> is false when the host does not know the
/// thread (not running there); <see cref="Refusal"/> is set when the host refused (e.g. a provider-owned
/// session) instead of applying it.</summary>
internal sealed record S2SFreezeResult(bool Present, bool Frozen, string? Refusal);

/// <summary>
/// The host's answer to a manual compaction request: an accepted request's id and status (<c>queued</c> or
/// <c>running</c>), or the reason it was refused (compaction_off, provider_owned_session, already_pending,
/// in_progress, nothing_to_compact, no_safe_boundary).
/// </summary>
internal sealed record S2SCompactionResult(string? RequestId, string? Status, string? RefusalReason)
{
    public bool Accepted => RefusalReason is null;

    public static S2SCompactionResult Refused(string reason) => new(null, null, reason);
}

/// <summary>
/// Thrown when the review host cannot honour a message-level contract this review depends on — per-turn
/// spawn suppression or message idempotency — either because it predates the contract or because it
/// answered a send without acknowledging it.
/// <para>
/// A distinct type because the failure is NOT transient: retrying an incompatible host reproduces it
/// exactly, and every attempt costs another (possibly duplicated) review turn. The daemon charges it to the
/// bounded retry budget so an unexpected version skew parks the run instead of amplifying against the host
/// forever. Derives from <see cref="InvalidOperationException"/> so callers that only care that the send
/// failed are unaffected.
/// </para>
/// </summary>
internal sealed class ReviewHostContractException(string message) : InvalidOperationException(message);

/// <summary>
/// Thrown when the daemon cannot open a TCP connection to the LmStreaming review host (it is not running).
/// Carries actionable guidance and is distinct from an HTTP-layer failure so the caller can surface a clean
/// "start the review host" message.
/// </summary>
internal sealed class S2SConnectionException : Exception
{
    public S2SConnectionException(string message, Exception innerException)
        : base(message, innerException) { }

    public static string BuildMessage(string baseUrl) =>
        $"Could not reach the LmStreaming review host at {baseUrl}. "
        + "Start it first (e.g. `dotnet run --project samples/LmStreaming.Sample` with "
        + "ASPNETCORE_URLS set to the review host URL), then re-run the daemon with UseS2SReviewAgent=true.";
}
