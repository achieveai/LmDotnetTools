using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AchieveAi.LmDotnetTools.Sandbox.Command;
using AchieveAi.LmDotnetTools.Sandbox.Wire;

namespace AchieveAi.LmDotnetTools.Sandbox;

public sealed partial class SandboxClient
{
    /// <summary>
    /// Reads a workspace file as UTF-8 text via the gateway's direct files API (ADR 0031 / issue #119):
    /// a single <c>GET api/v1/sandboxes/{session_id}/files/{mount_id}?path=...</c> that returns the
    /// file's exact current bytes as <c>application/octet-stream</c>. The gateway is authoritative for
    /// the file's identity and byte content — there is nothing left for the SDK to reassemble or
    /// verify, only a strict UTF-8 decode of what comes back.
    /// </summary>
    /// <remarks>
    /// <paramref name="path"/> is a workspace-relative POSIX path, validated exactly like
    /// <see cref="SandboxCommand.WorkingDirectory"/> (rooted, drive/UNC/device-qualified, backslash-bearing,
    /// <c>..</c>-escaping, or NUL-bearing values are rejected). The gateway remains authoritative for
    /// symlink containment and for what "a file" means (a directory or the mount root is rejected
    /// server-side as <c>not_a_file</c>).
    /// </remarks>
    /// <exception cref="SandboxException">
    /// The path does not exist or does not name a regular file (<see cref="SandboxErrorKind.NotFound"/>);
    /// the returned bytes are not valid UTF-8 (<see cref="SandboxErrorKind.Integrity"/>); the transport
    /// deadline elapsed (<see cref="SandboxErrorKind.TransportTimeout"/>); or the gateway otherwise
    /// rejected or malformed the request (<see cref="SandboxErrorKind.Protocol"/>).
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public async Task<string> ReadTextFileAsync(string sessionId, string path, CancellationToken ct = default)
    {
        // Decode the shared byte-read pipeline so path normalization, mount resolution, URL construction,
        // and the capped-download setup live in ONE place (ReadFileBytesAsync) and can never diverge.
        var bytes = await ReadFileBytesAsync(sessionId, path, maxBytes: null, ct).ConfigureAwait(false);
        return DecodeFileUtf8OrThrow(bytes, "file");
    }

    /// <summary>
    /// Reads a workspace file as UTF-8 text, refusing to buffer more than <paramref name="maxBytes"/> — the
    /// bounded counterpart to <see cref="ReadTextFileAsync(string, string, CancellationToken)"/> for a caller
    /// whose own budget is far below the 64&#160;MiB direct-read ceiling.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Additive: the unbounded overload is unchanged, and this one adds no second decode or download rule —
    /// it forwards to the same <see cref="ReadFileBytesAsync"/> pipeline so path normalization, mount
    /// resolution and the capped download continue to live in ONE place.
    /// </para>
    /// <para>
    /// Refused, never truncated. The gateway's files API has no range read, so a prefix cannot be requested;
    /// what an over-cap read yields is a <see cref="SandboxException"/> with
    /// <see cref="SandboxException.IsDirectReadCapExceeded"/> set, which a caller can map to "too large"
    /// without parsing message text. That is deliberate for the text overload in particular: a prefix of a
    /// UTF-8 document is a document with its last record, link or fence cut in half, and a caller that cannot
    /// tell it apart from a whole one will use it as though it were whole.
    /// </para>
    /// </remarks>
    /// <exception cref="SandboxException">
    /// As <see cref="ReadTextFileAsync(string, string, CancellationToken)"/>, plus
    /// <see cref="SandboxErrorKind.Protocol"/> with <see cref="SandboxException.IsDirectReadCapExceeded"/>
    /// when the body declares or streams past <paramref name="maxBytes"/>.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public async Task<string> ReadTextFileAsync(
        string sessionId,
        string path,
        long maxBytes,
        CancellationToken ct = default
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        var bytes = await ReadFileBytesAsync(sessionId, path, maxBytes, ct).ConfigureAwait(false);
        return DecodeFileUtf8OrThrow(bytes, "file");
    }

    /// <summary>
    /// Reads a workspace file's exact current bytes via the gateway's direct files API — the binary-safe,
    /// no-decode counterpart to <see cref="ReadTextFileAsync(string, string, CancellationToken)"/>. Returns
    /// the raw bytes without any UTF-8 decode, so a caller can download an arbitrary (possibly binary) file,
    /// or read a bounded prefix for a text preview by passing a tighter <paramref name="maxBytes"/>.
    /// </summary>
    /// <remarks>
    /// <paramref name="path"/> is a workspace-relative POSIX path validated exactly like
    /// <see cref="ReadTextFileAsync(string, string, CancellationToken)"/> (the workspace root is rejected).
    /// <paramref name="maxBytes"/> caps
    /// how many bytes will be buffered: <c>null</c> uses the default 64&#160;MiB direct-read ceiling, and a
    /// supplied value is additionally clamped to that ceiling so it can only ever be TIGHTER. A body that
    /// declares or streams past the effective cap is refused with <see cref="SandboxErrorKind.Protocol"/>
    /// rather than truncated.
    /// </remarks>
    /// <exception cref="SandboxException">
    /// The path does not exist or does not name a regular file (<see cref="SandboxErrorKind.NotFound"/>);
    /// the body exceeds the effective cap (<see cref="SandboxErrorKind.Protocol"/>); the transport deadline
    /// elapsed (<see cref="SandboxErrorKind.TransportTimeout"/>); or the gateway otherwise rejected or
    /// malformed the request (<see cref="SandboxErrorKind.Protocol"/>).
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public async Task<byte[]> ReadFileBytesAsync(
        string sessionId,
        string path,
        long? maxBytes = null,
        CancellationToken ct = default
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var relativePath = NormalizeFilePath(path);

        var mountId = await ResolveWorkspaceMountIdAsync(sessionId, ct).ConfigureAwait(false);
        return await DownloadCappedBytesAsync(
                $"api/v1/sandboxes/{Uri.EscapeDataString(sessionId)}/files/{mountId}?path={Uri.EscapeDataString(relativePath)}",
                sessionId,
                $"reading file '{path}'",
                operationId: null,
                maxBytes: maxBytes,
                ct
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Writes <paramref name="content"/> as UTF-8 to a workspace file via the gateway's direct files API
    /// (ADR 0031 / issue #119): a single <c>PUT api/v1/sandboxes/{session_id}/files/{mount_id}?path=...</c>
    /// carrying the exact new bytes as the request body. The gateway performs the atomic replace itself
    /// (a temp write plus same-directory rename), so the SDK no longer streams chunks, verifies a temp's
    /// digest, or issues a separate finalize/rename step.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The direct files API does NOT create the target's parent directory (and the direct API exposes no
    /// directory-create endpoint), so a nested write whose parent does not yet exist is answered
    /// <c>404 path_not_found</c>. To preserve the surface-compatible "a write creates its parents"
    /// contract the removed MCP shell path provided (it ran <c>mkdir -p</c> before the write), this method
    /// self-heals that one case: on a <c>path_not_found</c> for a path WITH a parent component it runs a
    /// single <c>mkdir -p</c> operation for the parent, then retries the PUT exactly once. A top-level
    /// (parentless) write is always a single PUT and never issues an operation.
    /// </para>
    /// <para>
    /// Each PUT is a single request: either the gateway reports the new byte count and the target is
    /// atomically replaced, or the request fails and the target is left untouched (the gateway never
    /// exposes a partially-written file).
    /// </para>
    /// </remarks>
    /// <exception cref="SandboxException">
    /// The gateway reported writing a different number of bytes than were sent
    /// (<see cref="SandboxErrorKind.Protocol"/>); the target is held by a concurrent writer
    /// (<see cref="SandboxErrorKind.Conflict"/>); the parent-directory self-heal (<c>mkdir -p</c>) did not
    /// succeed (<see cref="SandboxErrorKind.Protocol"/>); the transport deadline elapsed
    /// (<see cref="SandboxErrorKind.TransportTimeout"/>); or the gateway otherwise rejected or malformed
    /// the request (<see cref="SandboxErrorKind.Protocol"/>).
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="content"/> is not encodable as UTF-8 because it contains an unpaired surrogate.
    /// Refused locally, before anything is sent: the target file is left untouched.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public async Task WriteTextFileAsync(string sessionId, string path, string content, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(content);

        byte[] bytes;
        try
        {
            bytes = S_strictUtf8.GetBytes(content);
        }
        catch (EncoderFallbackException ex)
        {
            // A lone (unpaired) surrogate has no UTF-8 encoding, and the strict encoder refuses it rather
            // than substituting U+FFFD — the write-side mirror of DecodeFileUtf8OrThrow. Surface it as a
            // NAMED argument failure: the raw EncoderFallbackException carries a null ParamName and a
            // message that names only a character index, so a caller cannot tell which argument was at
            // fault. This is bad CALLER input (nothing has been sent, and no sandbox state is involved),
            // which is why it is an ArgumentException and not a SandboxException(Integrity) — that kind
            // means the REMOTE bytes were malformed, and claiming it here would misdirect the reader.
            throw new ArgumentException(
                "Content is not encodable as UTF-8: it contains an unpaired surrogate.",
                nameof(content),
                ex
            );
        }

        await WriteFileBytesAsync(sessionId, path, bytes, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes the exact <paramref name="bytes"/> to a workspace file via the gateway's direct files API
    /// (ADR 0031 / issue #119) — the binary-safe counterpart to <see cref="WriteTextFileAsync"/> (which is
    /// now a strict-UTF-8 encode over this). Same single-<c>PUT</c> atomic replace and same one-shot
    /// parent-directory self-heal: on a definite <c>path_not_found</c> for a nested path it runs a single
    /// <c>mkdir -p</c> for the parent and retries the PUT exactly once.
    /// </summary>
    /// <remarks>
    /// <paramref name="path"/> is a workspace-relative POSIX path, validated exactly like
    /// <see cref="ReadTextFileAsync(string, string, CancellationToken)"/> (the workspace root is rejected — it
    /// cannot name a file).
    /// </remarks>
    /// <exception cref="SandboxException">
    /// The gateway reported a different byte count than was sent (<see cref="SandboxErrorKind.Protocol"/>);
    /// the target is held by a concurrent writer (<see cref="SandboxErrorKind.Conflict"/>); the parent-
    /// directory self-heal did not succeed (<see cref="SandboxErrorKind.OperationFailed"/>); the transport
    /// deadline elapsed (<see cref="SandboxErrorKind.TransportTimeout"/>); or the gateway otherwise rejected
    /// or malformed the request (<see cref="SandboxErrorKind.Protocol"/>).
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public async Task WriteFileBytesAsync(string sessionId, string path, byte[] bytes, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(bytes);
        var relativePath = NormalizeFilePath(path);

        var mountId = await ResolveWorkspaceMountIdAsync(sessionId, ct).ConfigureAwait(false);

        try
        {
            await PutFileBytesAsync(sessionId, mountId, relativePath, path, bytes, ct).ConfigureAwait(false);
        }
        catch (SandboxException ex) when (ex.IsDefiniteMissingPath)
        {
            // The direct files PUT does not create the target's parent (there is no directory-create
            // endpoint), so a nested write whose parent is missing is answered with an explicit
            // path_not_found — the shared SandboxException.IsDefiniteMissingPath signal the adapter degrade
            // paths also use. A code-less or eviction 404 is deliberately NOT self-healed (it is ambiguous
            // with a dead session and would fire an unwanted mkdir + retry). A top-level file has no parent
            // to create — surface the original failure unchanged. Otherwise self-heal the parent with a
            // single `mkdir -p` operation and retry the PUT exactly once.
            var parentDirectory = GetWorkspaceParentDirectory(relativePath);
            if (parentDirectory is null)
            {
                throw;
            }

            await CreateDirectoryAsync(sessionId, mountId, parentDirectory, ct).ConfigureAwait(false);
            await PutFileBytesAsync(sessionId, mountId, relativePath, path, bytes, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Issues one <c>PUT .../files/{mount_id}?path=...</c> with the exact <paramref name="bytes"/> and
    /// validates the gateway's reported byte count. Extracted so <see cref="WriteTextFileAsync"/> can send
    /// it twice (the retry after a parent-directory self-heal needs a fresh <see cref="HttpContent"/>, since
    /// a sent one cannot be re-sent). <paramref name="displayPath"/> is the caller's original path, used only
    /// for messages.
    /// </summary>
    private async Task PutFileBytesAsync(
        string sessionId,
        long mountId,
        string relativePath,
        string displayPath,
        byte[] bytes,
        CancellationToken ct
    )
    {
        using var body = new ByteArrayContent(bytes);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        using var response = await SendDirectAsync(
                HttpMethod.Put,
                $"api/v1/sandboxes/{Uri.EscapeDataString(sessionId)}/files/{mountId}?path={Uri.EscapeDataString(relativePath)}",
                body,
                sessionId,
                ct
            )
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw await MapDirectErrorAsync(response, $"writing file '{displayPath}'", sessionId, ct)
                .ConfigureAwait(false);
        }

        WriteFileResponseDto? written;
        try
        {
            written = await response
                .Content.ReadFromJsonAsync<WriteFileResponseDto>(SandboxJson.RestOptions, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
        {
            ct.ThrowIfCancellationRequested(); // A cancel as the body ends is the caller's, not a malformed reply.
            throw new SandboxException(
                SandboxErrorKind.Protocol,
                $"Sandbox gateway returned a malformed write response for '{displayPath}'.",
                (int)response.StatusCode,
                ex
            );
        }

        // A cheap end-to-end integrity check: the gateway's own reported byte count should always match
        // what was actually sent (a mismatch means the request or response was corrupted in transit).
        if (written is null || written.BytesWritten != bytes.Length)
        {
            throw new SandboxException(
                SandboxErrorKind.Protocol,
                $"Sandbox gateway reported an unexpected byte count writing '{displayPath}'."
            );
        }
    }

    /// <summary>
    /// Creates <paramref name="relativeDirectory"/> (and any missing ancestors) under the workspace via a
    /// single <c>mkdir -p</c> operation, reusing the operations submit/poll path. Used only to self-heal a
    /// nested <see cref="WriteTextFileAsync"/> whose parent does not exist. <c>mkdir -p</c> is idempotent,
    /// so a directory another writer created concurrently still exits 0. A terminal non-zero exit (e.g. a
    /// read-only or non-directory parent) surfaces as <see cref="SandboxErrorKind.OperationFailed"/>
    /// carrying the exit code + a bounded stderr snippet + the operation id; only a malformed/unrecognized
    /// operation status stays <see cref="SandboxErrorKind.Protocol"/>.
    /// </summary>
    private async Task CreateDirectoryAsync(
        string sessionId,
        long mountId,
        string relativeDirectory,
        CancellationToken ct
    )
    {
        var operationId = CommandOperation.ResolveOperationId(null);
        // `--` terminates option parsing so a parent whose first component begins with `-` (e.g. "-m",
        // which WorkspaceRelativePath.Normalize accepts) is treated as an operand, never a mkdir option.
        var requestDto = new CreateOperationRequestDto(
            operationId,
            "mkdir",
            ["-p", "--", relativeDirectory],
            null,
            new OperationCwdDto(mountId, string.Empty),
            GatewayExecutionTimeoutSeconds(),
            null
        );

        var status = await SubmitOperationAsync(sessionId, operationId, requestDto, ct).ConfigureAwait(false);
        if (IsRunning(status.Status))
        {
            status = await PollOperationAsync(sessionId, operationId, _options.ExecutionTimeout, ct)
                .ConfigureAwait(false);
        }

        // Happy path: an EXPLICIT exit-0 mkdir -p needs no artifact download — proceed straight to the
        // retry PUT. A succeeded status with a NULL exit code is malformed and falls through to
        // ResolveResultAsync, which now surfaces it as Protocol rather than being read as a false exit 0.
        if (string.Equals(status.Status, "succeeded", StringComparison.Ordinal) && status.ExitCode == 0)
        {
            return;
        }

        // Resolve through the shared result path: it classifies a malformed/unknown status as Protocol and
        // a timed_out/output_limit/internal_failure terminal precisely, and otherwise returns the real exit
        // code + downloaded stderr for a genuine non-zero mkdir. Reaching past it means an operational
        // failure (a ran-fine-but-failed mkdir), NOT a malformed response — so it is OperationFailed, not
        // Protocol.
        var result = await ResolveResultAsync(sessionId, operationId, status, ct).ConfigureAwait(false);
        var stderr = result.StandardError.Trim();
        var stderrSuffix =
            stderr.Length == 0 ? string.Empty : $" stderr: {(stderr.Length > 500 ? stderr[..500] : stderr)}";
        throw new SandboxException(
            SandboxErrorKind.OperationFailed,
            $"Sandbox gateway could not create the parent directory '{relativeDirectory}' before a nested "
                + $"write: mkdir -p exited {result.ExitCode}.{stderrSuffix}",
            operationId: operationId
        );
    }

    /// <summary>
    /// The workspace-relative parent directory of a normalized workspace-relative FILE path, or
    /// <c>null</c> when the file is top-level (has no directory component). The input is already clean
    /// (forward slashes, no leading slash, non-empty), so the parent is simply everything before the last
    /// <c>/</c>.
    /// </summary>
    private static string? GetWorkspaceParentDirectory(string relativeFilePath)
    {
        var lastSlash = relativeFilePath.LastIndexOf('/');
        return lastSlash < 0 ? null : relativeFilePath[..lastSlash];
    }

    /// <summary>
    /// Lists the NON-RECURSIVE entry names of a workspace directory — names only, not full paths,
    /// excluding <c>.</c> and <c>..</c> but INCLUDING dotfiles — via the gateway's direct directories
    /// API (ADR 0031 / issue #119): one or more <c>GET api/v1/sandboxes/{session_id}/directories/{mount_id}?path=...</c>
    /// pages, threading the gateway's opaque <c>next_cursor</c> token verbatim into each subsequent
    /// request until no cursor remains.
    /// </summary>
    /// <remarks>
    /// <paramref name="path"/> is a workspace-relative POSIX path (the empty/normalized-empty value lists
    /// the workspace root), validated like <see cref="SandboxCommand.WorkingDirectory"/>. The gateway
    /// remains authoritative for symlink containment.
    /// </remarks>
    /// <exception cref="SandboxException">
    /// The directory does not exist or is not a directory (<see cref="SandboxErrorKind.NotFound"/>); the
    /// directory exceeds the gateway's scan cap (<see cref="SandboxErrorKind.Protocol"/>); a malformed
    /// gateway reply (<see cref="SandboxErrorKind.Protocol"/>); or the transport deadline elapsed
    /// (<see cref="SandboxErrorKind.TransportTimeout"/>).
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public async Task<IReadOnlyList<string>> ListDirectoryAsync(
        string sessionId,
        string path,
        CancellationToken ct = default
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var relativePath = WorkspaceRelativePath.Normalize(path, nameof(path));

        var mountId = await ResolveWorkspaceMountIdAsync(sessionId, ct).ConfigureAwait(false);
        var operation = $"listing directory '{path}'";
        var entries = await ListDirectoryEntryDtosAsync(sessionId, mountId, relativePath, operation, ct)
            .ConfigureAwait(false);

        var names = new List<string>(entries.Count);
        foreach (var entry in entries)
        {
            names.Add(
                entry.Name
                    ?? throw new SandboxException(
                        SandboxErrorKind.Protocol,
                        $"Sandbox gateway returned a directory entry with no name for {operation}."
                    )
            );
        }

        return names;
    }

    /// <summary>
    /// Lists a workspace directory's NON-RECURSIVE entries with full metadata (name, kind, size, and the
    /// lossy-name flag) — the rich counterpart to <see cref="ListDirectoryAsync"/>, which projects names
    /// only. Shares the exact same paginated, bounded gateway read; the two differ only in what each keeps
    /// from every returned entry.
    /// </summary>
    /// <remarks>
    /// <paramref name="path"/> is a workspace-relative POSIX path (the empty/normalized-empty value lists
    /// the workspace root), validated like <see cref="SandboxCommand.WorkingDirectory"/>. The gateway
    /// remains authoritative for symlink containment and for the reported <see cref="SandboxEntryType"/>.
    /// </remarks>
    /// <exception cref="SandboxException">
    /// The directory does not exist or is not a directory (<see cref="SandboxErrorKind.NotFound"/>); an
    /// entry has no name or an absent/unrecognized type (<see cref="SandboxErrorKind.Protocol"/>); a
    /// malformed or over-paginated gateway reply (<see cref="SandboxErrorKind.Protocol"/>); or the transport
    /// deadline elapsed (<see cref="SandboxErrorKind.TransportTimeout"/>).
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public async Task<IReadOnlyList<SandboxDirectoryEntry>> ListDirectoryEntriesAsync(
        string sessionId,
        string path,
        CancellationToken ct = default
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var relativePath = WorkspaceRelativePath.Normalize(path, nameof(path));

        var mountId = await ResolveWorkspaceMountIdAsync(sessionId, ct).ConfigureAwait(false);
        var operation = $"listing directory '{path}'";
        var entries = await ListDirectoryEntryDtosAsync(sessionId, mountId, relativePath, operation, ct)
            .ConfigureAwait(false);

        var result = new List<SandboxDirectoryEntry>(entries.Count);
        foreach (var entry in entries)
        {
            var name =
                entry.Name
                ?? throw new SandboxException(
                    SandboxErrorKind.Protocol,
                    $"Sandbox gateway returned a directory entry with no name for {operation}."
                );
            result.Add(
                new SandboxDirectoryEntry(
                    name,
                    MapEntryType(entry.Type, operation),
                    entry.Size,
                    entry.NameLossy ?? false
                )
            );
        }

        return result;
    }

    /// <summary>
    /// Reads every page of a workspace directory listing into a single flat list of raw entry DTOs, shared
    /// by <see cref="ListDirectoryAsync"/> (names) and <see cref="ListDirectoryEntriesAsync"/> (full
    /// metadata). Threads the gateway's opaque <c>next_cursor</c> verbatim into each subsequent request and
    /// bounds the loop two ways so a buggy/hostile gateway cannot loop unbounded: it rejects a REPEATED
    /// cursor (the realistic infinite loop) and caps the total page count (distinct-forever cursors). Both
    /// surface as <see cref="SandboxErrorKind.Protocol"/> rather than silently truncating the listing. A
    /// null array element is rejected as <c>Protocol</c>; per-entry <c>name</c>/<c>type</c> validation is
    /// left to each caller's projection.
    /// </summary>
    private async Task<List<DirectoryEntryDto>> ListDirectoryEntryDtosAsync(
        string sessionId,
        long mountId,
        string relativePath,
        string operation,
        CancellationToken ct
    )
    {
        var entries = new List<DirectoryEntryDto>();
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        var pageCount = 0;
        do
        {
            if (++pageCount > MaxDirectoryListingPages)
            {
                throw new SandboxException(
                    SandboxErrorKind.Protocol,
                    $"Sandbox gateway paginated {operation} past the {MaxDirectoryListingPages}-page cap; refusing to loop unbounded."
                );
            }

            var relativeUri =
                $"api/v1/sandboxes/{Uri.EscapeDataString(sessionId)}/directories/{mountId}?path={Uri.EscapeDataString(relativePath)}";
            if (cursor is not null)
            {
                relativeUri += $"&cursor={Uri.EscapeDataString(cursor)}";
            }

            using var response = await SendDirectAsync(HttpMethod.Get, relativeUri, content: null, sessionId, ct)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw await MapDirectErrorAsync(response, operation, sessionId, ct).ConfigureAwait(false);
            }

            ListDirectoryResponseDto page;
            try
            {
                page =
                    await response
                        .Content.ReadFromJsonAsync<ListDirectoryResponseDto>(SandboxJson.RestOptions, ct)
                        .ConfigureAwait(false)
                    ?? throw new SandboxException(
                        SandboxErrorKind.Protocol,
                        $"Sandbox gateway returned an empty response for {operation}."
                    );
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
            {
                ct.ThrowIfCancellationRequested(); // A cancel as the body ends is the caller's, not a malformed reply.
                throw new SandboxException(
                    SandboxErrorKind.Protocol,
                    $"Sandbox gateway returned a malformed directory listing for {operation}.",
                    (int)response.StatusCode,
                    ex
                );
            }

            entries.AddRange(
                SelectNonNullOrThrow(page.Entries, static entry => entry, operation, (int)response.StatusCode)
            );

            cursor = string.IsNullOrEmpty(page.NextCursor) ? null : page.NextCursor;
            if (cursor is not null && !seenCursors.Add(cursor))
            {
                throw new SandboxException(
                    SandboxErrorKind.Protocol,
                    $"Sandbox gateway returned a repeated pagination cursor for {operation}; refusing to loop."
                );
            }
        } while (cursor is not null);

        return entries;
    }

    /// <summary>
    /// Maps the gateway's directory-entry <c>type</c> string to a <see cref="SandboxEntryType"/>. The
    /// gateway's vocabulary is the closed set <c>file</c>/<c>directory</c>/<c>symlink</c>; an absent or
    /// unrecognized value is a protocol violation (the SDK never guesses a kind), so it surfaces as
    /// <see cref="SandboxErrorKind.Protocol"/> rather than being silently classified.
    /// </summary>
    private static SandboxEntryType MapEntryType(string? wireType, string operation) =>
        wireType switch
        {
            "file" => SandboxEntryType.File,
            "directory" => SandboxEntryType.Directory,
            "symlink" => SandboxEntryType.Symlink,
            _ => throw new SandboxException(
                SandboxErrorKind.Protocol,
                $"Sandbox gateway returned a directory entry with an unrecognized type '{wireType ?? "(null)"}' for {operation}."
            ),
        };

    /// <summary>
    /// Defensive upper bound on directory-listing pages. The seen-cursor guard already catches a repeated
    /// cursor; this caps a gateway that emits fresh cursors forever. Generous — a directory needing more
    /// than this many pages far exceeds the gateway's own directory scan cap.
    /// </summary>
    private const int MaxDirectoryListingPages = 4096;

    /// <summary>Normalizes a workspace-relative FILE path, additionally rejecting the empty (workspace-root) form that cannot name a file.</summary>
    private static string NormalizeFilePath(string path)
    {
        var relativePath = WorkspaceRelativePath.Normalize(path, nameof(path));
        if (relativePath.Length == 0)
        {
            throw new ArgumentException("Path must reference a file, not the workspace root.", nameof(path));
        }

        return relativePath;
    }

    /// <summary>
    /// Decodes a file's exact bytes (as returned by the gateway's direct files API) as STRICT UTF-8. If
    /// they are not well-formed UTF-8 this raises <see cref="SandboxErrorKind.Integrity"/> rather than
    /// silently substituting U+FFFD replacement characters.
    /// </summary>
    private static string DecodeFileUtf8OrThrow(byte[] bytes, string description)
    {
        try
        {
            return S_strictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new SandboxException(
                SandboxErrorKind.Integrity,
                $"Sandbox {description} is not valid UTF-8; file reads expose UTF-8 text only."
            );
        }
    }
}
