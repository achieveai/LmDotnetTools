using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AchieveAi.LmDotnetTools.Sandbox.Wire;

namespace AchieveAi.LmDotnetTools.Sandbox;

public sealed partial class SandboxClient
{
    /// <summary>
    /// Defensive upper bound on a single direct-API byte download the SDK buffers whole into memory (a
    /// file body or a command's stdout/stderr artifact). The download is streamed and rejected the instant
    /// it declares (<c>Content-Length</c>) OR actually streams past this, so a huge, chunked, or
    /// lying-<c>Content-Length</c> body can never force an unbounded allocation. Set generously at
    /// 64&#160;MiB — comfortably above the gateway's 8&#160;MiB default operation output cap, so ordinary
    /// command output and normal workspace files are never affected; it only guards against a pathological
    /// or malformed response.
    /// </summary>
    internal const long MaxDirectReadBytes = 64L * 1024 * 1024;

    /// <summary>
    /// Arms ONE per-call transport budget: a <see cref="CancellationTokenSource"/> that cancels after
    /// <see cref="SandboxClientOptions.TransportTimeout"/> measured on <see cref="TransportClock"/>.
    /// On the default system clock this is exactly the old <c>CancelAfter</c> behavior; a test that
    /// injects a manual clock can instead fire the expiry deterministically. Callers link the returned
    /// source's token with the caller's own token and must dispose both.
    /// </summary>
    private CancellationTokenSource StartTransportBudget() => new(_options.TransportTimeout, TransportClock);

    /// <summary>
    /// Sends a session-scoped direct-API <c>GET</c> whose response body the SDK materializes whole (a file
    /// body or a command stdout/stderr artifact) and returns those bytes, BOUNDED in both size and time.
    /// Unlike <see cref="SendDirectAsync"/> (which buffers the whole body under
    /// <see cref="HttpCompletionOption.ResponseContentRead"/> before the caller can inspect its size), this
    /// completes on <see cref="HttpCompletionOption.ResponseHeadersRead"/> and streams the body under the
    /// SAME per-call transport-timeout CTS: a declared-oversize <c>Content-Length</c> is refused before a
    /// byte is read, and a body with no/under-reported length is capped by a running byte count that throws
    /// the instant it exceeds <see cref="MaxDirectReadBytes"/>. Keeping the streaming read inside the
    /// timeout scope preserves the whole-call time bound the buffered path had. This is the ONLY byte-
    /// download seam; the small-JSON endpoints (operations submit/poll, directory listing, write response)
    /// stay on <see cref="SendDirectAsync"/>, where the cap does not apply.
    /// </summary>
    private async Task<byte[]> DownloadCappedBytesAsync(
        string relativeUri,
        string sessionId,
        string operation,
        string? operationId,
        long? maxBytes,
        CancellationToken ct
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // A caller may impose a TIGHTER cap than the default 64 MiB direct-read ceiling (the file-preview
        // path reads only the first 256 KiB + 1). A null maxBytes keeps the default; a supplied value is
        // never allowed to exceed the default ceiling, so the whole-body allocation bound still holds.
        var cap = maxBytes is { } requested ? Math.Min(requested, MaxDirectReadBytes) : MaxDirectReadBytes;

        using var request = new HttpRequestMessage(HttpMethod.Get, ResolveRequestUri(relativeUri));
        StampAuthHeaders(request);
        _ = request.Headers.TryAddWithoutValidation(SessionIdHeader, sessionId);

        using var budgetCts = StartTransportBudget();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, budgetCts.Token);
        try
        {
            using var response = await Transport
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                // Pass the CALLER's ct (so genuine caller cancellation still surfaces as OCE) AND this
                // call's already-running whole-call CTS as the read budget, so the error-body parse shares
                // the SAME single TransportTimeout the headers consumed — the whole download is bounded by
                // one deadline, never two composed back-to-back. The operationId rides along for the same
                // reason the sibling exits below stamp it: by this point the command has already RUN, and a
                // gateway rejection on its stdout/stderr artifact leaves the caller holding output it cannot
                // see — the id is what lets it re-address the operation and collect that output.
                throw await MapDirectErrorAsync(response, operation, sessionId, ct, timeoutCts.Token, operationId)
                    .ConfigureAwait(false);
            }

            var declaredLength = response.Content.Headers.ContentLength;
            if (declaredLength is { } length && length > cap)
            {
                throw new SandboxException(
                    SandboxErrorKind.Protocol,
                    $"Sandbox gateway response for {operation} declared {declaredLength} bytes, exceeding the "
                        + $"{cap}-byte direct-read cap; refusing to buffer it.",
                    (int)response.StatusCode,
                    operationId: operationId
                )
                {
                    IsDirectReadCapExceeded = true,
                };
            }

            return await ReadStreamCappedAsync(response, operation, operationId, cap, timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Our own linked token fired (the transport deadline, including a slow/never-ending body
            // stream), not the caller's — surface it as a client-side transport timeout, preserving the
            // operationId so a timed-out artifact fetch stays recoverable by re-issuing the same command.
            throw new SandboxException(
                SandboxErrorKind.TransportTimeout,
                $"Sandbox gateway request to '{relativeUri}' did not complete within the configured "
                    + $"transport timeout ({_options.TransportTimeout}).",
                operationId: operationId
            );
        }
        catch (HttpRequestException ex)
        {
            throw new SandboxException(
                SandboxErrorKind.TransportTimeout,
                $"Could not reach the sandbox gateway at '{_options.ServerAddress}'.",
                statusCode: null,
                ex,
                operationId
            );
        }
    }

    /// <summary>
    /// Reads <paramref name="response"/>'s body stream into a byte array, throwing
    /// <see cref="SandboxErrorKind.Protocol"/> the instant the running byte count exceeds
    /// <paramref name="cap"/> — so a chunked or under-declared body that streams past the cap is
    /// rejected mid-read rather than buffered whole. No read asks for more than the remaining allowance plus one
    /// probe byte, so at most <paramref name="cap"/> + 1 bytes are ever taken from the stream. All reads run under
    /// the caller's (transport-timeout) token, so time stays bounded too.
    /// </summary>
    private static async Task<byte[]> ReadStreamCappedAsync(
        HttpResponseMessage response,
        string operation,
        string? operationId,
        long cap,
        CancellationToken ct
    )
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

        // Pre-size only when the gateway declared a sane (already-capped) length; otherwise start empty
        // and let the buffer grow so a missing/over-declared length never drives a huge up-front alloc.
        var declaredLength = response.Content.Headers.ContentLength;
        var initialCapacity = declaredLength is > 0 && declaredLength <= cap ? (int)declaredLength.Value : 0;
        using var buffer = new MemoryStream(initialCapacity);

        // Each read asks for at most the remaining allowance plus one byte, so a body is never consumed more than one
        // probe byte past the cap (the probe is what proves it is oversized).
        var chunk = new byte[(int)Math.Min(81920, cap + 1)];
        long total = 0;
        int read;
        while (
            (
                read = await stream
                    .ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, cap - total + 1)), ct)
                    .ConfigureAwait(false)
            ) > 0
        )
        {
            total += read;
            if (total > cap)
            {
                throw new SandboxException(
                    SandboxErrorKind.Protocol,
                    $"Sandbox gateway response for {operation} exceeded the {cap}-byte "
                        + "direct-read cap while streaming; refusing to buffer it.",
                    (int)response.StatusCode,
                    operationId: operationId
                )
                {
                    IsDirectReadCapExceeded = true,
                };
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// Sends a REST call with the gateway's snake_case JSON body (when <paramref name="body"/> is
    /// non-null), stamping <see cref="AppIdHeader"/>/<see cref="AppKeyHeader"/> (and
    /// <see cref="SessionIdHeader"/> when <paramref name="sessionId"/> is supplied) on the OUTGOING
    /// request only — never on <see cref="HttpClient.DefaultRequestHeaders"/>, which would leak this
    /// credential onto every other concurrent caller sharing a borrowed client.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="SandboxClientOptions.TransportTimeout"/> is enforced via a token LINKED to
    /// <paramref name="ct"/> rather than <see cref="HttpClient.Timeout"/>, so it applies identically
    /// whether the underlying client is owned or borrowed (mutating a borrowed client's
    /// <see cref="HttpClient.Timeout"/> would affect every other concurrent caller of that shared
    /// client, exactly like <see cref="HttpClient.DefaultRequestHeaders"/>).
    /// </para>
    /// <para>
    /// The request URI is always resolved as an ABSOLUTE URI against the validated
    /// <see cref="SandboxClientOptions.ServerAddress"/> (see <see cref="ResolveRequestUri"/>) rather
    /// than left relative for <see cref="Transport"/> to combine with its own
    /// <see cref="HttpClient.BaseAddress"/>. A borrowed <see cref="HttpClient"/>'s
    /// <see cref="HttpClient.BaseAddress"/> can be <c>null</c> (which would make a relative request
    /// throw) or point at an unrelated/mismatched host (which would silently send this credential to
    /// that host instead) — this call site never trusts it either way.
    /// </para>
    /// </remarks>
    private async Task<HttpResponseMessage> SendRestAsync(
        HttpMethod method,
        string relativeUri,
        object? body,
        string? sessionId,
        CancellationToken ct
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        using var request = new HttpRequestMessage(method, ResolveRequestUri(relativeUri));
        if (body is not null)
        {
            request.Content = body as HttpContent ?? JsonContent.Create(body, options: SandboxJson.RestOptions);
        }

        StampAuthHeaders(request);
        if (sessionId is not null)
        {
            _ = request.Headers.TryAddWithoutValidation(SessionIdHeader, sessionId);
        }

        using var budgetCts = StartTransportBudget();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, budgetCts.Token);
        HttpResponseMessage? response = null;
        try
        {
            // ResponseHeadersRead + a streamed size cap so a large/chunked control-plane body is never
            // buffered whole (the same bound as the direct downloads). On success the capped bytes are
            // copied into an in-memory ByteArrayContent BEFORE this method returns, so the caller can still
            // read the response after `using var request` disposes it — the request's own JsonContent was
            // fully sent by the time the headers arrived, and the body now lives in memory, not on the
            // connection. A non-success response is returned unread: MapErrorResponseAsync decides whether
            // its body may be read at all (never for 401/403) and bounds that read itself.
            response = await Transport
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                var declaredLength = response.Content.Headers.ContentLength;
                if (declaredLength is > MaxDirectReadBytes)
                {
                    throw new SandboxException(
                        SandboxErrorKind.Protocol,
                        $"Sandbox gateway response for '{relativeUri}' declared {declaredLength} bytes, exceeding "
                            + $"the {MaxDirectReadBytes}-byte cap; refusing to buffer it.",
                        (int)response.StatusCode
                    );
                }

                var bytes = await ReadStreamCappedAsync(
                        response,
                        $"'{relativeUri}'",
                        operationId: null,
                        MaxDirectReadBytes,
                        timeoutCts.Token
                    )
                    .ConfigureAwait(false);
                var contentType = response.Content.Headers.ContentType;
                response.Content.Dispose();
                var capped = new ByteArrayContent(bytes);
                if (contentType is not null)
                {
                    capped.Headers.ContentType = contentType;
                }

                response.Content = capped;
            }

            return response;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Our own linked token fired, not the caller's — this is the client-side transport
            // deadline elapsing, not caller cancellation (which is re-thrown as-is by the bare catch below).
            response?.Dispose();
            throw new SandboxException(
                SandboxErrorKind.TransportTimeout,
                $"Sandbox gateway request to '{relativeUri}' did not complete within the configured "
                    + $"transport timeout ({_options.TransportTimeout})."
            );
        }
        catch (HttpRequestException ex)
        {
            response?.Dispose();
            throw new SandboxException(
                SandboxErrorKind.TransportTimeout,
                $"Could not reach the sandbox gateway at '{_options.ServerAddress}'.",
                statusCode: null,
                ex
            );
        }
        catch (IOException ex)
        {
            // The connection broke: before the headers (a raw I/O failure from the transport) or while a success body
            // was streaming. Either way no usable reply arrived, so it is a transport failure like the one above, never
            // a raw IOException past every caller's catch (SandboxException).
            response?.Dispose();
            throw new SandboxException(
                SandboxErrorKind.TransportTimeout,
                $"The connection to the sandbox gateway failed during '{relativeUri}'.",
                statusCode: null,
                ex
            );
        }
        catch
        {
            // Any other failure (an over-cap Protocol throw, or genuine caller cancellation) must not leak
            // the response — dispose it, then re-throw unchanged.
            response?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Stamps the per-app bearer headers (ADR 0029) onto <paramref name="request"/>. This is the
    /// ONLY place gateway auth headers are attached — every gated call site routes through
    /// <see cref="SendRestAsync"/> or <see cref="SendDirectAsync"/>, both of which call this, so
    /// a single seam stamps them consistently. Deliberately never touches
    /// <see cref="HttpClient.DefaultRequestHeaders"/>.
    /// </summary>
    private void StampAuthHeaders(HttpRequestMessage request)
    {
        _ = request.Headers.TryAddWithoutValidation(AppIdHeader, _options.AppId);

        // Keyless dev path (AUTH_ENFORCE=off): an empty secret means no X-Sbx-App-Key header at all,
        // so an empty value never reaches the gateway and a borrowed transport's own auth handler can
        // supply the header instead without colliding with an empty one stamped here.
        if (!string.IsNullOrEmpty(_options.ClientSecret))
        {
            _ = request.Headers.TryAddWithoutValidation(AppKeyHeader, _options.ClientSecret);
        }
    }

    /// <summary>
    /// Resolves <paramref name="relativeUri"/> to an ABSOLUTE <see cref="Uri"/> against the
    /// constructor-validated <see cref="SandboxClientOptions.ServerAddress"/> — never against
    /// <see cref="Transport"/>'s own <see cref="HttpClient.BaseAddress"/>. Every call site in this
    /// class (control-plane REST, the direct file/command APIs, and <c>/health</c>) routes through
    /// this so a borrowed <see cref="HttpClient"/>
    /// can never redirect a request (and the <see cref="AppIdHeader"/>/<see cref="AppKeyHeader"/>
    /// credentials stamped on it) to a host other than the one this client was constructed for, even
    /// when that borrowed client's <see cref="HttpClient.BaseAddress"/> is <c>null</c> or points
    /// somewhere else entirely. Passing an already-absolute <see cref="Uri"/> on the outgoing
    /// <see cref="HttpRequestMessage"/> makes <see cref="HttpClient"/> ignore its own
    /// <see cref="HttpClient.BaseAddress"/> for that request.
    /// </summary>
    private Uri ResolveRequestUri(string relativeUri) => new(_options.ServerAddress, relativeUri);

    /// <summary>
    /// Upper bound on a non-2xx error body the SDK reads to classify a failure. Most gateway error bodies are a
    /// few hundred bytes, but the unknown-alias <c>400</c> lists every selectable alias in <c>available</c>
    /// (<see cref="SandboxException.AvailableMarketplaces"/>), about 30 bytes each, so 4 MiB keeps roughly
    /// 140,000 aliases. Anything past this is not read in full and is classified by status alone.
    /// </summary>
    internal const long MaxErrorBodyBytes = 4L * 1024 * 1024;

    /// <summary>
    /// Classifies a non-success control-plane (REST) response into a <see cref="SandboxException"/>.
    /// A <c>401</c>/<c>403</c> is classified as <see cref="SandboxErrorKind.Authorization"/> WITHOUT reading
    /// the body: an auth rejection is the upstream output most likely to echo submitted credential material,
    /// and an empty body (e.g. a bare <c>401</c>) must classify identically to one carrying a payload. The one
    /// exception: a <c>403</c> body is read up to <see cref="MaxForbiddenBodyBytes"/> plus one overflow probe byte for
    /// an allowlisted <c>error_code</c> (<c>marketplace_access_denied</c>), which then rides on
    /// <see cref="SandboxException.ErrorCode"/>; nothing else from that body is kept. Every
    /// other status has its body read — bounded to <see cref="MaxErrorBodyBytes"/> under a fresh transport
    /// budget, see <see cref="TryReadGatewayErrorAsync"/> — so the gateway's closed-vocabulary
    /// <c>error_code</c>, <c>retryable</c>, and structured fields drive the classification (for example
    /// <c>404 image_not_found</c> is <see cref="SandboxErrorKind.ImageRejected"/>, never "session gone"). An
    /// unreadable body falls back to status-only classification. The free-text <c>error</c> message is never
    /// echoed or logged, same as <see cref="MapDirectErrorAsync"/>.
    /// </summary>
    /// <remarks>
    /// A <c>3xx</c> is treated as an explicit protocol violation, never followed: this SDK's owned
    /// transport disables auto-redirect, and a borrowed transport is required to do the same (see the
    /// borrowed-client constructor's security precondition). If a <c>3xx</c> is nevertheless observed
    /// here, refusing it — rather than chasing the <c>Location</c> — is the only redirect protection
    /// enforceable at this seam, and it keeps this SDK from ever replaying the <c>X-Sbx-*</c>
    /// credential headers to a redirect target itself.
    /// </remarks>
    private async Task<SandboxException> MapErrorResponseAsync(
        HttpResponseMessage response,
        string operation,
        CancellationToken ct
    )
    {
        var statusCode = (int)response.StatusCode;
        if (statusCode is >= 300 and < 400)
        {
            return RedirectRefused(statusCode, operation, operationId: null);
        }

        if (response.StatusCode is HttpStatusCode.Forbidden)
        {
            var allowedCode = await TryReadAllowedForbiddenCodeAsync(response, ct).ConfigureAwait(false);
            if (allowedCode is not null)
            {
                return new SandboxException(
                    SandboxErrorKind.Authorization,
                    $"Sandbox gateway returned {statusCode} for {operation} (error_code {allowedCode}).",
                    statusCode
                )
                {
                    ErrorCode = allowedCode,
                };
            }
        }

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return new SandboxException(
                SandboxErrorKind.Authorization,
                $"Sandbox gateway returned {statusCode} for {operation}.",
                statusCode
            );
        }

        using var budgetCts = StartTransportBudget();
        var error = await TryReadGatewayErrorAsync(response, ct, budgetCts.Token).ConfigureAwait(false);
        return ToGatewayException(response, operation, error, operationId: null);
    }

    /// <summary>The most a <c>403</c> body is read to look for an allowlisted <c>error_code</c>.</summary>
    internal const int MaxForbiddenBodyBytes = 4 * 1024;

    /// <summary>
    /// The <c>403</c> codes a caller may see. A repository-grant denial (<c>marketplace_access_denied</c>) must stay
    /// distinguishable from a rejected app credential; every other <c>403</c> keeps the status-only classification.
    /// </summary>
    private static readonly HashSet<string> S_allowedForbiddenCodes = new(StringComparer.Ordinal)
    {
        "marketplace_access_denied",
    };

    /// <summary>
    /// Reads at most <see cref="MaxForbiddenBodyBytes"/> plus one overflow probe byte of a <c>403</c> body and returns
    /// its <c>error_code</c> only when it is exactly an allowlisted code. Nothing else in the body (the free-text
    /// <c>error</c>, URLs, any echoed credential) is kept. An empty, oversized, malformed or late body returns <c>null</c>, which leaves the caller on
    /// the status-only path. Caller cancellation propagates.
    /// </summary>
    private async Task<string?> TryReadAllowedForbiddenCodeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        using var budgetCts = StartTransportBudget();
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct, budgetCts.Token);
        try
        {
            var body = await ReadStreamCappedAsync(response, "error body", null, MaxForbiddenBodyBytes, readCts.Token)
                .ConfigureAwait(false);
            if (body.Length == 0)
            {
                return null;
            }

            using var document = JsonDocument.Parse(body);
            return ReadAllowedForbiddenCode(document.RootElement);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
            when (ex
                    is JsonException
                        or OperationCanceledException
                        or HttpRequestException
                        or IOException
                        or SandboxException { IsDirectReadCapExceeded: true }
            )
        {
            return null;
        }
    }

    /// <summary>
    /// The allowlisted <c>error_code</c> of a parsed <c>403</c> body, or <see langword="null"/>. An undecodable code or
    /// member name (an escaped lone surrogate, for which System.Text.Json throws <see cref="InvalidOperationException"/>)
    /// is no code, like a malformed body.
    /// </summary>
    private static string? ReadAllowedForbiddenCode(JsonElement root)
    {
        try
        {
            return
                root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("error_code", out var code)
                && code.ValueKind == JsonValueKind.String
                && code.GetString() is { } value
                && S_allowedForbiddenCodes.Contains(value)
                ? value
                : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static SandboxException RedirectRefused(int statusCode, string operation, string? operationId) =>
        new(
            SandboxErrorKind.Protocol,
            $"Sandbox gateway returned redirect status {statusCode} for {operation}; this SDK never "
                + "follows redirects (following one would replay the X-Sbx-* credential headers to the "
                + "redirect target). Point ServerAddress directly at the gateway's canonical origin.",
            statusCode,
            operationId: operationId
        );

    /// <summary>
    /// Reads and parses a non-2xx gateway error body, bounded to <see cref="MaxErrorBodyBytes"/> and to
    /// <paramref name="readBudget"/> (linked with <paramref name="callerToken"/>). Returns <c>null</c> when
    /// the body is empty, oversized, malformed, not JSON, or did not arrive within the budget — the caller
    /// then classifies by status alone, so an already-received gateway error is never lost to an
    /// SDK-internal read failure. Genuine CALLER cancellation propagates as a plain
    /// <see cref="OperationCanceledException"/>, honouring this SDK's documented cancellation contract.
    /// </summary>
    /// <remarks>
    /// The body is parsed from raw bytes, never through the <c>Content-Type</c>: a proxy's error page with a
    /// <c>text/html</c> type or a charset the runtime does not know (<c>charset=windows-1252</c>) would
    /// otherwise throw <see cref="NotSupportedException"/>/<see cref="InvalidOperationException"/> from the
    /// media-type-validating readers and escape every caller's <c>catch (SandboxException)</c>. A connection
    /// failure mid-body (<see cref="HttpRequestException"/>/<see cref="IOException"/>) is likewise a lost
    /// body, not a new failure: the status already arrived.
    /// </remarks>
    private static async Task<GatewayErrorDto?> TryReadGatewayErrorAsync(
        HttpResponseMessage response,
        CancellationToken callerToken,
        CancellationToken readBudget
    )
    {
        try
        {
            using var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken, readBudget);
            var body = await ReadStreamCappedAsync(response, "error body", null, MaxErrorBodyBytes, bodyCts.Token)
                .ConfigureAwait(false);
            return body.Length == 0 ? null : JsonSerializer.Deserialize<GatewayErrorDto>(body, SandboxJson.RestOptions);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
            when (ex
                    is JsonException
                        or InvalidOperationException
                        or NotSupportedException
                        or OperationCanceledException
                        or HttpRequestException
                        or IOException
                        or SandboxException { IsDirectReadCapExceeded: true }
            )
        {
            return null;
        }
    }

    /// <summary>
    /// Builds the classified <see cref="SandboxException"/> for a non-2xx response from its (possibly
    /// absent) parsed error body: the kind from <see cref="MapGatewayErrorKind"/>, plus every structured
    /// field the gateway sent (<c>error_code</c>, <c>retryable</c>, <c>keys</c>, <c>snapshots</c>, <c>available</c>) and a
    /// delta-seconds <c>Retry-After</c>. Shared by the control-plane and direct-API mappers so both speak
    /// one vocabulary.
    /// </summary>
    private static SandboxException ToGatewayException(
        HttpResponseMessage response,
        string operation,
        GatewayErrorDto? error,
        string? operationId
    )
    {
        var statusCode = (int)response.StatusCode;
        var errorCode = error?.ErrorCode;
        var codeSuffix = string.IsNullOrEmpty(errorCode) ? string.Empty : $" (error_code {errorCode})";
        return new SandboxException(
            MapGatewayErrorKind(response.StatusCode, errorCode),
            $"Sandbox gateway returned {statusCode} for {operation}{codeSuffix}.",
            statusCode,
            operationId: operationId
        )
        {
            ErrorCode = errorCode,
            Retryable = error?.Retryable,
            InvalidKeys = error?.Keys,
            SnapshotIds = error?.Snapshots,
            AvailableMarketplaces = ToAvailableMarketplaces(error?.Available, error?.Unknown),
            RetryAfter = response.Headers.RetryAfter?.Delta,
            ImageReport = error?.Report is { } report ? TryToImageReport(report) : null,
        };
    }

    /// <summary>
    /// The error body's <c>available</c> field as marketplace aliases, in order, only when it is an array of
    /// strings (the unknown-alias/item 400). The unknown-plugin 400 sends <c>{marketplace, plugin}</c> refs
    /// under the same name; those are not aliases, so that 400 yields <c>null</c>, even with an empty
    /// <c>available</c> (its <c>unknown</c> entries name a <c>plugin</c>), as does any non-string element. An alias that
    /// cannot be decoded (an escaped lone surrogate) is skipped, and an undecodable member name in <c>unknown</c> is
    /// never <c>plugin</c>: the error body only enriches a failure the status already decided, so it never replaces it.
    /// </summary>
    private static IReadOnlyList<string>? ToAvailableMarketplaces(JsonElement? available, JsonElement? unknown)
    {
        if (available is not { ValueKind: JsonValueKind.Array } array || NamesPlugins(unknown))
        {
            return null;
        }

        var aliases = new List<string>(array.GetArrayLength());
        foreach (var element in array.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            if (TryDecodeString(element) is { } alias)
            {
                aliases.Add(alias);
            }
        }

        return aliases;
    }

    private static bool NamesPlugins(JsonElement? unknown) =>
        unknown is { ValueKind: JsonValueKind.Array } entries
        && entries
            .EnumerateArray()
            .Any(entry =>
                entry.ValueKind == JsonValueKind.Object
                && entry.EnumerateObject().Any(member => NameEquals(member, "plugin"))
            );

    /// <summary>
    /// Sends a session-scoped direct-API (ADR 0031) request that returns a SMALL JSON snapshot and hands
    /// back the RAW <see cref="HttpResponseMessage"/> for the caller to read — the caller owns and disposes
    /// it. Used by the operations submit/poll, directory listing, and file <c>PUT</c> endpoints; the two
    /// byte-DOWNLOAD paths (file read and command artifact) instead use <see cref="DownloadCappedBytesAsync"/>,
    /// which streams under a size cap. Reuses the same auth-header stamping, absolute-URI resolution (never
    /// trusting a borrowed transport's <see cref="HttpClient.BaseAddress"/>), no-auto-redirect posture, and
    /// per-call transport-timeout hardening. Completes on <see cref="HttpCompletionOption.ResponseContentRead"/>
    /// so the configured <see cref="SandboxClientOptions.TransportTimeout"/> bounds the WHOLE call — headers
    /// AND the small body — not just the headers; the response bodies here are tiny gateway-shaped JSON, so
    /// buffering costs nothing and closes the body-stall gap a headers-only completion would leave under the
    /// caller's token alone. <paramref name="content"/>, when supplied, is the request body (JSON for
    /// <c>operations</c>, octet bytes for a file <c>PUT</c>).
    /// </summary>
    /// <remarks>
    /// <paramref name="operationId"/>, when supplied by the operations submit/poll callers, is stamped onto
    /// every <see cref="SandboxException"/> this method raises. That id is the ONLY way a caller can re-poll
    /// a command whose response was lost — and when the SDK generated it (the caller passed no
    /// <see cref="SandboxCommand.OperationId"/>) the exception is the only place it is ever surfaced, so
    /// dropping it here would strand a side-effecting command with no recovery handle at all.
    /// </remarks>
    private async Task<HttpResponseMessage> SendDirectAsync(
        HttpMethod method,
        string relativeUri,
        HttpContent? content,
        string sessionId,
        CancellationToken ct,
        string? operationId = null
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var request = new HttpRequestMessage(method, ResolveRequestUri(relativeUri));
        if (content is not null)
        {
            request.Content = content;
        }

        StampAuthHeaders(request);
        _ = request.Headers.TryAddWithoutValidation(SessionIdHeader, sessionId);

        using var budgetCts = StartTransportBudget();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, budgetCts.Token);
        try
        {
            // ResponseContentRead: SendAsync completes only once the entire body is buffered, so the
            // linked transport-timeout token covers the body, not just the headers. The caller then reads
            // that in-memory buffer synchronously (no further network), so it is safe for this method's
            // `timeoutCts` to be disposed on return. `request` is intentionally not wrapped in `using`:
            // disposing it here could tear down an in-flight request content stream, and its managed
            // content is released by GC (the PUT body is disposed by the caller's own `using`).
            return await Transport
                .SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            request.Dispose();
            throw new SandboxException(
                SandboxErrorKind.TransportTimeout,
                $"Sandbox gateway request to '{relativeUri}' did not complete within the configured "
                    + $"transport timeout ({_options.TransportTimeout}).",
                operationId: operationId
            );
        }
        catch (HttpRequestException ex)
        {
            request.Dispose();
            throw new SandboxException(
                SandboxErrorKind.TransportTimeout,
                $"Could not reach the sandbox gateway at '{_options.ServerAddress}'.",
                statusCode: null,
                ex,
                operationId
            );
        }
    }

    /// <summary>
    /// Classifies a non-success direct-API (ADR 0031) response into a <see cref="SandboxException"/>.
    /// For a NON-auth response it reads the gateway's small, stable
    /// <c>{ error, code, error_code, retryable }</c> body and maps the fixed-string <c>error_code</c>
    /// (a closed, gateway-defined vocabulary — safe to surface, like a JSON-RPC <c>code</c>) to a
    /// <see cref="SandboxErrorKind"/>; the human <c>error</c> message is never echoed. A <c>401</c>/
    /// <c>403</c> is classified as <see cref="SandboxErrorKind.Authorization"/> WITHOUT reading the
    /// body (an auth rejection is the response most likely to echo credential material — the same
    /// invariant <see cref="MapErrorResponseAsync"/> holds; the gateway's own <c>403</c> error codes like
    /// <c>mount_read_only</c> are therefore indistinguishable here, which is acceptable because the
    /// write path only ever targets the writable workspace). A <c>3xx</c> is refused, never followed.
    /// </summary>
    /// <remarks>
    /// The error body is read under a token linked to <paramref name="callerToken"/>, and the two
    /// cancellation sources are distinguished:
    /// <list type="bullet">
    /// <item>A genuine CALLER cancellation propagates as a plain <see cref="OperationCanceledException"/>,
    /// honouring this SDK's documented cancellation contract.</item>
    /// <item>The read deadline elapsing (caller NOT cancelled), or a malformed body, falls back to
    /// status-only classification — an already-received gateway error is never lost to an SDK-internal
    /// timeout.</item>
    /// <item>A well-formed body yields the <c>error_code</c> classification (including the
    /// <c>session_not_found</c> mount-cache eviction).</item>
    /// </list>
    /// <paramref name="readBudget"/> lets the streaming download path (<see cref="DownloadCappedBytesAsync"/>)
    /// pass its ALREADY-RUNNING whole-call transport CTS so the error-body read shares the SAME single
    /// <see cref="SandboxClientOptions.TransportTimeout"/> the headers consumed — headers + error body are
    /// bounded by ONE deadline, never two composed back-to-back. When it is <c>null</c> (the buffered
    /// <c>SendDirect</c> callers, whose body already arrived under their own earlier, separate budget and
    /// parses from memory instantly) a fresh transport deadline is imposed here, which is harmless.
    /// </remarks>
    private async Task<SandboxException> MapDirectErrorAsync(
        HttpResponseMessage response,
        string operation,
        string sessionId,
        CancellationToken callerToken,
        CancellationToken? readBudget = null,
        string? operationId = null
    )
    {
        var statusCode = (int)response.StatusCode;
        if (statusCode is >= 300 and < 400)
        {
            return RedirectRefused(statusCode, operation, operationId);
        }

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return new SandboxException(
                SandboxErrorKind.Authorization,
                $"Sandbox gateway returned {statusCode} for {operation}.",
                statusCode,
                operationId: operationId
            );
        }

        // Link to the caller's token so a caller cancel trips IMMEDIATELY. When the caller (the download
        // path) supplies its already-running whole-call CTS, the read shares that ONE deadline (headers +
        // error body bounded together); otherwise impose the SDK's transport deadline here. On the env
        // routes an unreadable body falling back to status-only (rather than escaping as a non-Sandbox
        // exception) is also what lets the old-gateway 404/405 degradation run.
        using var bodyBudgetCts = readBudget is null ? StartTransportBudget() : null;
        var error = await TryReadGatewayErrorAsync(response, callerToken, readBudget ?? bodyBudgetCts!.Token)
            .ConfigureAwait(false);

        // A definitive "this session is gone" drops the stale sessionId→mountId cache entry so a later
        // call re-resolves the mount (or fails cleanly) instead of replaying a dead mapping. Skipped when
        // the body did not parse (errorCode null) — best-effort, acceptable.
        if (string.Equals(error?.ErrorCode, "session_not_found", StringComparison.Ordinal))
        {
            EvictWorkspaceMountId(sessionId);
        }

        return ToGatewayException(response, operation, error, operationId);
    }

    /// <summary>
    /// Maps a gateway <c>error_code</c> (preferred) or, absent one, the raw status to a
    /// <see cref="SandboxErrorKind"/>. One table serves the control-plane and direct APIs: the codes are
    /// distinct strings, so a code always means the same thing wherever it appears. The operation terminal
    /// states <c>timed_out</c>/<c>output_limit_exceeded</c> are NOT handled here — they arrive as a
    /// <c>200</c> status body, not an HTTP error, and are classified by the command poll loop.
    /// </summary>
    /// <remarks>
    /// Image codes split by who failed (gateway image policy, ADR 0039): a refused or unusable REFERENCE
    /// (<c>image_not_allowed</c>, <c>image_unsupported_backend</c>, <c>image_not_found</c>,
    /// <c>image_unsupported</c>) is <see cref="SandboxErrorKind.ImageRejected"/> — retrying the same reference
    /// cannot help, and <c>image_not_found</c> must never read as a missing SESSION. A failed or timed-out
    /// PULL (<c>image_pull_failed</c> 502, <c>image_pull_timeout</c> 504) is
    /// <see cref="SandboxErrorKind.Unavailable"/>: the registry or the gateway's network failed, and the same
    /// request may succeed later. The gateway sends no <c>retryable</c> on image errors, so
    /// <see cref="SandboxException.Retryable"/> stays <c>null</c> for them.
    /// <para>
    /// Backup codes (gateway <c>api/backup.rs</c>): <c>404 backup_disabled</c> is
    /// <see cref="SandboxErrorKind.Unavailable"/> with <c>retryable: false</c> — the gateway does not offer
    /// backups, which says nothing about a missing session, so it must not read as
    /// <see cref="SandboxErrorKind.NotFound"/>. <c>snapshot_not_found</c> is <see cref="SandboxErrorKind.NotFound"/>,
    /// <c>workspace_attached</c> (retryable) is <see cref="SandboxErrorKind.Conflict"/>, and
    /// <c>backup_unavailable</c> (retryable) is <see cref="SandboxErrorKind.Unavailable"/>. The <c>400</c>
    /// argument rejections (<c>app_id_required</c>, <c>invalid_app_id</c>, <c>invalid_workspace</c>,
    /// <c>invalid_group_by</c>, <c>invalid_since</c>) stay <see cref="SandboxErrorKind.Protocol"/> like every other
    /// <c>400</c>, with <see cref="SandboxException.ErrorCode"/> naming the field.
    /// </para>
    /// </remarks>
    private static SandboxErrorKind MapGatewayErrorKind(HttpStatusCode status, string? errorCode) =>
        errorCode switch
        {
            "invalid_env" => SandboxErrorKind.InvalidEnv,
            "session_not_found"
            or "mount_not_found"
            or "operation_not_found"
            or "path_not_found"
            or "snapshot_not_found" => SandboxErrorKind.NotFound,
            "idempotency_conflict"
            or "operation_running"
            or "target_locked"
            or "workspace_in_use"
            or "workspace_attached"
            or "only_partial_snapshots" => SandboxErrorKind.Conflict,
            "workspace_required" => SandboxErrorKind.WorkspaceRequired,
            // Leased browsers (relay.rs). A browser id binds implicitly, so no browser code is NotFound.
            "browser_restarted" => SandboxErrorKind.BrowserRestarted,
            "browser_unsupported" => SandboxErrorKind.BrowserUnsupported,
            "browser_capacity" or "browser_launch_failed" or "browser_unreachable" => SandboxErrorKind.Unavailable,
            "invalid_browser_id" or "invalid_cdp_path" or "unknown_browser_mcp" or "body_too_large" =>
                SandboxErrorKind.Protocol,
            // Chrome refused the CDP upgrade with its own status, typically an unknown target id.
            "cdp_upgrade_rejected" => SandboxErrorKind.NotFound,
            // App git marketplaces (api/app_marketplaces.rs). alias_taken means the alias is an operator
            // marketplace's. marketplaces_disabled (404) is a gateway feature switch, never a missing session.
            // The 400 argument rejections (invalid_alias/url/ref, host_not_allowed, ref_not_found,
            // app_id_required) stay Protocol like every other 400, with ErrorCode naming the reason.
            "marketplace_not_registered" => SandboxErrorKind.NotFound,
            "alias_taken" => SandboxErrorKind.Conflict,
            "marketplaces_disabled" or "git_failed" or "store_failed" or "registry_failed" =>
                SandboxErrorKind.Unavailable,
            // Private marketplaces and source preparation (api/plugin_preparation.rs). The 409 family and the 410
            // expiry all mean "prepare again, then create with the new version"; 410 here is not a purged workspace.
            "marketplace_access_denied" => SandboxErrorKind.Authorization,
            "marketplace_broker_unavailable" or "preparation_capacity" => SandboxErrorKind.Unavailable,
            "sources_not_prepared"
            or "sources_changed"
            or "sources_not_fresh"
            or "preparation_in_progress"
            or "source_snapshot_expired"
            or "preparation_expired" => SandboxErrorKind.Conflict,
            "preparation_not_found" or "baseline_not_found" => SandboxErrorKind.NotFound,
            "workspace_purged" => SandboxErrorKind.WorkspacePurged,
            "image_not_allowed" or "image_unsupported_backend" or "image_not_found" or "image_unsupported" =>
                SandboxErrorKind.ImageRejected,
            "operation_api_unavailable"
            or "operation_probe_failed"
            or "operation_concurrency_limit"
            or "operation_capacity_exhausted"
            or "too_many_concurrent_requests"
            or "sandbox_busy"
            or "workspace_restore_failed"
            or "image_pull_failed"
            or "image_pull_timeout"
            or "backup_unavailable"
            or "backup_disabled" => SandboxErrorKind.Unavailable,
            _ => status switch
            {
                HttpStatusCode.NotFound => SandboxErrorKind.NotFound,
                HttpStatusCode.Conflict => SandboxErrorKind.Conflict,
                HttpStatusCode.Gone => SandboxErrorKind.WorkspacePurged,
                HttpStatusCode.ServiceUnavailable => SandboxErrorKind.Unavailable,
                _ => SandboxErrorKind.Protocol,
            },
        };

    /// <summary>
    /// Projects each element of a 2xx-response collection through <paramref name="map"/>, rejecting
    /// any <c>null</c> element as <see cref="SandboxErrorKind.Protocol"/> first. System.Text.Json
    /// deserializes a JSON <c>null</c> array element into a <c>null</c> reference even for a
    /// non-nullable wire DTO, and projecting that <c>null</c> (or handing it to a model constructor)
    /// would otherwise throw a raw <see cref="NullReferenceException"/> that escapes this SDK's
    /// <see cref="SandboxException"/> contract. A <c>null</c> <paramref name="source"/> (absent field)
    /// maps to an empty list, distinct from a present-but-null element.
    /// </summary>
    private static List<TOut> SelectNonNullOrThrow<TIn, TOut>(
        IReadOnlyList<TIn?>? source,
        Func<TIn, TOut> map,
        string operation,
        int statusCode
    )
        where TIn : class
    {
        if (source is null)
        {
            return [];
        }

        var result = new List<TOut>(source.Count);
        foreach (var element in source)
        {
            if (element is null)
            {
                throw new SandboxException(
                    SandboxErrorKind.Protocol,
                    $"Sandbox gateway returned a null collection element for {operation}.",
                    statusCode
                );
            }

            result.Add(map(element));
        }

        return result;
    }

    /// <summary>
    /// Probes <c>GET {ServerAddress}/health</c> withOUT any credential header — the gateway's health
    /// endpoint is unauthenticated, and this method must never attach <see cref="AppIdHeader"/>/
    /// <see cref="AppKeyHeader"/> to prove it. Internal rather than public: it is a transport-readiness
    /// probe, not a control-plane operation this SDK's public contract commits to.
    /// </summary>
    internal async Task<bool> IsHealthyAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        using var request = new HttpRequestMessage(HttpMethod.Get, ResolveRequestUri("health"));
        using var budgetCts = StartTransportBudget();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, budgetCts.Token);
        try
        {
            using var response = await Transport.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }
}
