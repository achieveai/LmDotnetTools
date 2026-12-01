# LmDotnetTools Project Context

## Overview
LmDotnetTools is a comprehensive .NET SDK for working with large language models (LLMs) from multiple providers including OpenAI, Anthropic, and OpenRouter. It provides a unified interface with streaming support, middleware pipeline, and type-safe models.

## Review operations policy
- Requested PR review runs may post appropriate inline comments, replies and summaries. The former NOVA collect-only restriction is superseded (2026-10-09).
- On a review-process restart, reset every PR review slot in its configured Gateway workspace/pool. Retain no old slot assignment or interrupted attempt for resumption. Retire active writers, reset through supported cleanup mechanisms, clear stale ownership, verify fresh slots, then refill.
- Exception (operator-approved 2026-11-10): automatic restarts by the Windows runners' watchdog and alarm (`samples/Reviewd.Sample/ops/github`, `ops/ado`) reuse slots and do not run the all-slot reset; the batch's slot reaper frees lapsed leases. The all-slot reset still applies to operator-initiated restarts.
- This reset scope does not include repository roots, shared knowledge, credentials, unrelated workspace data or already-posted PR comments. Protect application/source branches. Review feedback authorization does not authorize source pushes, merges or PR completion.
- Policy does not bypass authentication, capability checks, writer-quiescence checks or native cleanup guards. Do not claim that recording this policy automatically changes the running service or implements all-slot restart cleanup.

## Build Commands
```bash
# Build the solution
dotnet build LmDotnetTools.sln

# Run all tests
dotnet test LmDotnetTools.sln

# Run specific test project
dotnet test tests/LmCore.Tests/LmCore.Tests.csproj
```

## Key Directories
- `src/` - Core source code (LmCore, OpenAIProvider, AnthropicProvider, etc.)
- `tests/` - Unit and integration tests
- `samples/` - Example applications
- `docs/` - Additional documentation
- `McpServers/` - MCP server implementations
- `external/SandboxedOstoolsMcpServer/` - submodule: the sandbox gateway (private repo, Rust), pinned to a gateway master commit for cross-repo work; advance it with `git submodule update --remote` and commit the new pin. Pin only: nothing here builds from it, so a plain clone builds without it. Fetch it with `git submodule update --init`. It may run ahead of `IMAGE_TAG` in `.github/workflows/sandbox-contract.yml`, the released contract CI verifies.

## Coding Conventions
- Use CSharpier for code formatting — config in `.csharpierrc`, version pinned in `.config/dotnet-tools.json`. It is the formatting authority: the pre-commit hook checks staged `.cs` files and CI runs `dotnet csharpier check .` over the whole tree. Run `dotnet csharpier format .` to fix. (Roslyn's own formatter, IDE0055, is off because its wrapping disagrees with CSharpier's.)
- Follow `.editorconfig` rules for style guidelines
- Do not use scripts to fix build errors/warnings - use autofixers or manually fix
- When using Playwright, ALWAYS use `Task` tool to avoid polluting primary context

## Environment Requirements
- **.NET SDK**: 8.0+ (check `Directory.Build.props` for exact version)
- **Optional Environment Variables**:
  - `OPENROUTER_API_KEY` - For OpenRouter provider
  - `ENABLE_USAGE_MIDDLEWARE` - Enable usage tracking (default: true)

## Testing
- Mock utilities available in `src/LmTestUtils/`
- See `src/LmTestUtils/README-SSE.md` for SSE testing docs
- **Client UI testing:** See `samples/LmStreaming.Sample/PlaywrightTestingGuide.md` for Playwright scripts to test the chat client (mode switching, multi-turn conversations, thinking/tool call flows, etc.)

### Test priority inner loop
Every .NET test method family has an explicit P0–P3 priority in `scripts/test-priorities.ndjson`;
`scripts/TEST-PRIORITIES.md` explains the tiers and the guarantees. Use them to shorten the edit
loop, not to decide what is worth running:

1. **P0 on every change** — the small critical baseline for the affected components.
2. **P1 once P0 is green** — the primary supported contracts.
3. **P2 before committing** — broader regressions and variations.
4. **Full `scripts/ci-test.ps1` stays authoritative.** The priority runner never replaces it, and
   CI runs the whole solution unfiltered regardless of any tier passing.

```powershell
# Preview first; this never loads or runs test code.
./scripts/run-priority-tests.ps1 -Escalate P0,P1,P2 -ChangedPath src/LmCore/Messages.cs

# Run the tiers in order, stopping at the first failure. Build separately first.
dotnet build LmDotnetTools.sln
./scripts/run-priority-tests.ps1 -Escalate P0,P1,P2 -Kind dotnet-project `
  -ChangedPath src/LmCore/Messages.cs -Execute -ApproveSelectedProjects
```

Notes that matter:
- Scope by `-ChangedPath` (or `-Project`). Unscoped tiers select the whole repository.
- `-Escalate` runs one plan per tier in order and stops at the first failing tier, so a broken
  baseline is never buried under a longer run. It is not a merged selection.
- Execution needs `--no-build` binaries, so **build before running** or you test the last commit.
- `-ApproveSelectedProjects` approves exactly the surfaces the run already selected and prints
  each one with its outstanding requirements. It is an acknowledgement shortcut, **not** a
  prerequisite audit — priority is unrelated to whether a test needs credentials, a host, or
  network. Read the printed list; P1 can contain live or credential-reading cases.
- A tier passing proves only that each selected **method family** was reported, not that every
  dynamic data row ran.
- `-Kind dotnet-project` is needed locally because P1 also selects the 94 client Vitest files and
  `samples/LmStreaming.Sample/ClientApp/node_modules` is not provisioned. Drop the flag once the
  client dependencies are installed. The client's own CI gate is unaffected either way.

`.husky/pre-commit` runs this escalation over the staged paths after the formatting check. Set
`SKIP_PRIORITY_TESTS=1` to bypass it when you are committing work in progress.

## Important Files
- `Directory.Build.props` - Central build configuration
- `FORMATTING.md` - Detailed formatting guidelines
- `CHANGELOG.md` - Version history

## Build & Test Logging
Logs are stored in `.logs/` directory (git-ignored).

```bash
# Build with binary log
dotnet build LmDotnetTools.sln -bl:.logs/build.binlog

# Test with TRX output
dotnet test LmDotnetTools.sln --logger "trx;LogFileName=results.trx" --results-directory .logs/test-results
```

### Structured Test Logs
Tests that use `LoggingTestBase` output structured JSON logs to `.logs/tests/tests.jsonl`. Projects
that do not reference `LmTestUtils.Xunit` produce no rows there.

Current logging stack:
- `Serilog` via `Serilog.Extensions.Logging`
- JSON sink: `CompactJsonFormatter` in `src/LmTestUtils.Xunit/Logging/TestLoggingConfiguration.cs`
- Ambient test context: Serilog `LogContext` properties

Each log line includes:
- `testClassName` - test class name
- `testCaseName` - test method/case name
- `TestRunId` - unique test run identifier (timestamp-based)
- Standard Serilog fields (`@t`, `@mt`, `@l`, `SourceContext`, etc.)

Previous test logs are automatically archived to `.logs/tests/tests-{timestamp}.jsonl.gz` and old archives (>7 days) are deleted.

### Using LoggingTestBase
`LoggingTestBase` lives in `AchieveAi.LmDotnetTools.LmTestUtils.Xunit`, so the test project needs a
reference to `src/LmTestUtils.Xunit/LmTestUtils.Xunit.csproj` — `LmTestUtils` alone is not enough and
gives a "type or namespace not found" despite the `using` below being correct.

Inherit from `LoggingTestBase` to get automatic test correlation in logs:

```csharp
using AchieveAi.LmDotnetTools.LmTestUtils.Logging;

public class MyTests : LoggingTestBase
{
    public MyTests(ITestOutputHelper output) : base(output) { }

    [Fact]
    public void MyTest()
    {
        Logger.LogInformation("Starting test with value {Value}", 42);
        
        // Production code logs include testClassName/testCaseName automatically
        var service = new MyService(LoggerFactory.CreateLogger<MyService>());
        service.DoWork(); // Logs from here will include test context
        
        LogData("result", myResult); // Log structured data for debugging
    }
}
```

### Using TestContextLogger in LmCore.Tests
For `LmCore.Tests`, use `TestContextLogger` for test diagnostics:

```csharp
TestContextLogger.LogDebug(
    "Response received: {MessageType}, Role: {Role}",
    response.GetType().Name,
    response.Role
);
```

Important:
- Prefer message templates with named properties.
- Avoid string interpolation for variable data.
- Use `LogDebugMessage("constant text")` for constant diagnostics.

### Querying Logs with DuckDB
Use DuckDB CLI or the DuckDB MCP server to query structured test logs:

```sql
-- NOTE: When using in-memory DuckDB server, use ABSOLUTE paths to log files
-- Find all logs for a specific test
SELECT "@t" as Time, "@l" as Level, SourceContext, "@mt" as MessageTemplate
FROM read_json('/Users/gautambhakar/Sources/LmDotnetTools/.logs/tests/tests.jsonl')
WHERE testClassName = 'FunctionCallMiddlewareTests'
  AND testCaseName = 'FunctionCallMiddleware_ShouldReturnToolAggregateMessage_Streaming_WithJoin'
ORDER BY "@t";

-- Find errors across all tests in a run
SELECT testClassName, testCaseName, "@mt" as MessageTemplate, "@x" as Exception
FROM read_json('/Users/gautambhakar/Sources/LmDotnetTools/.logs/tests/tests.jsonl')
WHERE "@l" = 'Error'
  AND TestRunId = '2026-02-01_12-00-00';

-- Trace control flow and inspect structured fields captured in logs
SELECT "@t" as Time, SourceContext, "@mt" as MessageTemplate, MessageType, Role, ResponseCount
FROM read_json('/Users/gautambhakar/Sources/LmDotnetTools/.logs/tests/tests.jsonl')
WHERE testCaseName = 'FunctionCallMiddleware_ShouldReturnToolAggregateMessage_Streaming_WithJoin'
ORDER BY "@t";

-- Count logs per test
SELECT testClassName, testCaseName, COUNT(*) as LogCount
FROM read_json('/Users/gautambhakar/Sources/LmDotnetTools/.logs/tests/tests.jsonl')
GROUP BY testClassName, testCaseName
ORDER BY LogCount DESC;
```

### Test Logging Philosophy

**Key Principles:**

1. **Use structured properties, not string interpolation**
   ```csharp
   // ✅ Good - queryable properties
   Logger.LogDebug("Processing item {ItemId} with status {Status}", itemId, status);
   
   // ❌ Bad - not queryable
   Logger.LogDebug($"Processing item {itemId} with status {status}");
   ```

2. **Log at boundaries** - Entry/exit of methods, before/after external calls

3. **Use `LogData()` for complex objects** - Automatically destructures objects:
   ```csharp
   LogData("request", chatRequest);
   LogData("response", apiResponse);
   ```

4. **Trace control flow** - Use `Trace()` for detailed flow analysis:
   ```csharp
   Trace("Entering middleware {MiddlewareName}", GetType().Name);
   Trace("Stream chunk received: {ChunkLength} bytes", chunk.Length);
   ```

5. **Correlate with test context** - Logs should include `testClassName` and `testCaseName`, enabling:
   - Filter logs for a failing test
   - Trace exactly what production code did during a specific test
   - Debug intermittent failures by comparing log patterns



## Review Daemon

1. Review Daemon's primary goal is to keep reviews going
2. If any reveiw slot is stuck, it reset's it
3. When caretaking Review Daemon, you can also check the staus of slots and everything in ~/Gateway/workspaces/codereview-daemon-nova-383c13b649323497/nova-reviews
4. Where ever possible all review slots should be full
5. Only final set of git operations should be in a lock, these are merging branch after PR complete, everything else is independent.
