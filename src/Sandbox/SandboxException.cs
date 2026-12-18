namespace AchieveAi.LmDotnetTools.Sandbox;

/// <summary>
/// Thrown by <see cref="SandboxClient"/> for every gateway/transport failure that is NOT caller
/// cancellation (which always surfaces as a plain <see cref="OperationCanceledException"/>). Carries
/// a stable <see cref="Kind"/> so callers can branch on failure category without parsing message
/// text or depending on the underlying transport exception type.
/// </summary>
/// <remarks>
/// The message is always built from information that is safe to surface to callers/logs: the
/// gateway response status code, the closed-vocabulary <c>error_code</c>, and the local operation being
/// attempted. It never echoes a REST error body's free-text <c>error</c> field, never reads a <c>401</c>
/// body or a direct-API <c>401</c>/<c>403</c> body at all (an auth rejection is the upstream output most likely to
/// include credential material), reads a control-plane <c>403</c> body only up to 4 KiB plus one overflow probe byte and keeps nothing from it
/// but an allowlisted <c>error_code</c> (<c>marketplace_access_denied</c>), and never includes any
/// <see cref="SandboxClientOptions.ClientSecret"/>-derived
/// value. A JSON-RPC error's <c>message</c> is never included either (<see cref="SandboxErrorKind.McpCallFailed"/>
/// carries only <see cref="JsonRpcCode"/>), and neither is a failed operation's free-text <c>error</c>
/// (<see cref="SandboxErrorKind.OperationFailed"/> / <see cref="SandboxErrorKind.ExecutableNotRunnable"/> carry
/// a fixed message plus the closed-vocabulary <see cref="ErrorCode"/>).
/// </remarks>
public sealed class SandboxException : Exception
{
    /// <summary>Stable classification of the failure. See <see cref="SandboxErrorKind"/>.</summary>
    public SandboxErrorKind Kind { get; }

    /// <summary>
    /// The gateway's HTTP status code, when the failure originated from a received response.
    /// <c>null</c> when the failure is a transport-level condition with no response (e.g. the
    /// gateway was unreachable, or the client-side transport timeout elapsed before any response
    /// arrived).
    /// </summary>
    public int? StatusCode { get; }

    /// <summary>
    /// The operation id that IDENTIFIES which operation failed. It carries one of two kinds of id:
    /// <list type="bullet">
    /// <item>a <b>command</b> id: the resolved id of a command execution, caller-supplied or SDK-generated;</item>
    /// <item>a <b>source-preparation</b> id: the id the gateway assigned to an accepted preparation
    /// (<see cref="SandboxClient.PrepareSourcesAsync"/>, <see cref="SandboxClient.ResumeSourcePreparationAsync"/> and the
    /// plugin and archive selection calls).</item>
    /// </list>
    /// <c>null</c> for failures with no operation at all (other control-plane calls, or failures that occur before an
    /// operation id is resolved). Never secret-bearing.
    /// </summary>
    /// <remarks>
    /// A non-null id identifies an operation; it does not guarantee recovery. The id is stamped on every failure of an
    /// operation that has one, INCLUDING deterministic ones such as <see cref="SandboxErrorKind.Authorization"/> (a
    /// <c>401</c>/<c>403</c>) and a refused redirect. How to use it depends on the kind of id:
    /// <list type="bullet">
    /// <item>an ordinary <see cref="SandboxClient.ExecuteAsync"/> command id: for an ambiguous failure such as a
    /// lost response, reuse this id to recover the existing operation while the same gateway still retains it.</item>
    /// <item>a staged <see cref="SandboxClient.ExecuteWhenAdmittedAsync"/> command id: after a lost start reply,
    /// inspect the existing operation with a GET to the same gateway, session, and operation id. An absent record
    /// after restart leaves the outcome unknown. Submitting the command again can run it twice.</item>
    /// <item>a source-preparation id: <see cref="SandboxClient.ResumeSourcePreparationAsync"/> polls the same app's
    /// existing operation by GET without another POST. That includes after a <see cref="SandboxErrorKind.Protocol"/>
    /// failure from a malformed HTTP <c>202</c> that carried a validated id. It is never a command id to replay.</item>
    /// </list>
    /// An id is not a reason to retry an authorization rejection, a refused redirect, or a terminal preparation failure
    /// unchanged.
    /// </remarks>
    public string? OperationId { get; }

    /// <summary>
    /// The gateway's stable, machine-readable <c>error_code</c> from a non-2xx error body (e.g.
    /// <c>path_not_found</c>, <c>session_not_found</c>, <c>image_not_found</c>, <c>workspace_purged</c>) or
    /// from a failed operation's status (e.g. <c>executable_not_runnable</c>), when the gateway sent one.
    /// <c>null</c> for auth rejections (a <c>401</c> body is never read, and a <c>403</c> keeps only the
    /// allowlisted <c>marketplace_access_denied</c>) and any response with no machine-readable body.
    /// It is a closed, gateway-defined vocabulary — safe to surface and branch on, like a JSON-RPC error
    /// <c>code</c> — so a caller can distinguish, for example, a genuinely missing PATH from an evicted
    /// SESSION even though both classify as <see cref="SandboxErrorKind.NotFound"/>. Never the gateway's
    /// free-text <c>error</c> message, which is never copied into this exception. Set via object
    /// initializer at the throw site (deliberately kept OFF the constructor so its 5-argument signature
    /// stays binary-stable for already-compiled callers).
    /// </summary>
    public string? ErrorCode { get; init; }

    /// <summary>
    /// Whether this failure is a DEFINITIVE "the path is not there" signal a best-effort caller may treat
    /// as a missing file/directory: a <see cref="SandboxErrorKind.NotFound"/> whose gateway
    /// <see cref="ErrorCode"/> is EXPLICITLY <c>path_not_found</c>. A code-less 404 is deliberately NOT
    /// treated as a missing path: the direct API also answers <c>404</c> for an evicted session/mount, so
    /// inferring "missing path" from an absent <see cref="ErrorCode"/> would mask a dead session as a
    /// silent null/empty (and could fire an unintended <c>mkdir -p</c> retry on write). The pinned gateway
    /// always stamps <c>error_code=path_not_found</c> on a genuine miss, so requiring it is exact, not
    /// speculative. An explicit eviction code (<c>session_not_found</c>/<c>mount_not_found</c>) or a
    /// code-less 404 therefore surfaces as a real <see cref="SandboxErrorKind.NotFound"/> error. This is
    /// the single shared signal both the file/directory best-effort degrade paths and the nested-write
    /// <c>mkdir -p</c> self-heal trigger on, so the two never drift.
    /// </summary>
    public bool IsDefiniteMissingPath => Kind == SandboxErrorKind.NotFound && ErrorCode == "path_not_found";

    /// <summary>
    /// Whether this failure is the SDK refusing to buffer a direct-read response whose size exceeded the
    /// effective read cap — either a declared <c>Content-Length</c> over the cap or a body that streamed past
    /// it. It is a CLIENT-SIDE guard (not a gateway error), so it carries no <see cref="ErrorCode"/> and its
    /// <see cref="Kind"/> is <see cref="SandboxErrorKind.Protocol"/>; this flag lets a caller map the
    /// condition to a "payload too large" outcome without parsing message text. Set via object initializer at
    /// the over-cap throw sites (kept OFF the constructor so its signature stays binary-stable).
    /// </summary>
    public bool IsDirectReadCapExceeded { get; init; }

    /// <summary>
    /// The offending environment-variable keys from a gateway <c>400 invalid_env</c> response (see
    /// <see cref="SandboxErrorKind.InvalidEnv"/>), when the gateway reported them. <c>null</c> for
    /// every other failure and for an <see cref="SandboxErrorKind.InvalidEnv"/> whose body did not
    /// carry a <c>keys</c> array. Set via object initializer at the throw site (kept OFF the
    /// constructor so its signature stays binary-stable for already-compiled callers).
    /// </summary>
    public IReadOnlyList<string>? InvalidKeys { get; init; }

    /// <summary>
    /// The gateway's own <c>retryable</c> hint from the error body: whether the same request might succeed
    /// unchanged on retry. <c>null</c> when the body did not carry one (several gateway routes, including the
    /// image-policy errors, never do) or was not read. Branch on <see cref="Kind"/> first; this refines it.
    /// </summary>
    public bool? Retryable { get; init; }

    /// <summary>
    /// The delay the gateway asked for in a <c>Retry-After</c> header (delta-seconds form), when it sent one —
    /// today only the browser relay's <c>503 browser_capacity</c>. <c>null</c> otherwise.
    /// </summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>
    /// The partial snapshot ids from a <c>409 only_partial_snapshots</c> create rejection: the workspace has
    /// only incomplete backups, and one of these must be restored explicitly before the create is retried.
    /// <c>null</c> for every other failure.
    /// </summary>
    public IReadOnlyList<string>? SnapshotIds { get; init; }

    /// <summary>
    /// The gateway's <c>available</c> marketplace aliases from a <c>400</c> unknown-alias (or unknown-item)
    /// rejection, in the gateway's order: the aliases this caller's app may select (operator aliases plus the
    /// app's materialized registrations). <c>null</c> when the body did not carry the field, and for every
    /// other failure.
    /// </summary>
    public IReadOnlyList<string>? AvailableMarketplaces { get; init; }

    /// <summary>
    /// The JSON-RPC <c>error.code</c> of a <see cref="SandboxErrorKind.McpCallFailed"/> failure, when the
    /// envelope carried an integer code. <c>null</c> for every other failure.
    /// </summary>
    public int? JsonRpcCode { get; init; }

    /// <summary>
    /// The conformance report from a <c>422 image_unsupported</c> create rejection, when the gateway's probe
    /// produced one (a wrong os/architecture rejected before the probe carries none). Says why the image was
    /// refused, for example <see cref="SandboxImageReport.DebianFamily"/> <c>false</c>. <c>null</c> for every
    /// other failure.
    /// </summary>
    public SandboxImageReport? ImageReport { get; init; }

    public SandboxException(
        SandboxErrorKind kind,
        string message,
        int? statusCode = null,
        Exception? innerException = null,
        string? operationId = null
    )
        : base(message, innerException)
    {
        Kind = kind;
        StatusCode = statusCode;
        OperationId = operationId;
    }
}
