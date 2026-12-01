# NOVA code review — how we review now

The live review pipeline is driven by **`Reviewd.Sample`** (the S2S/Gateway operator CLI), not by
running `CodeReviewDaemon.Sample` as a service. `Reviewd.Sample review batch` is the producer: it
drives one review per selected PR through the **S2S review host**, each review runs inside a
**Gateway sandbox**, posts review comments back to the Azure DevOps (ADO) PR, and records the review
under the **NOVA_reviews** cross-repo store (branch `review/{repo}-{pr}`). This file is the operator
map for that flow. It records observed, load-bearing facts; secrets are never included here.

> Posting PR comments and pushing review branches are **external, mutating actions requiring explicit
> user approval** each time. Context gathering (PR/diff/blame/discussion reads) is read-only and does
> not. Approval for one run/scope does not extend to another.

## The three live pieces

1. **Gateway** (Docker compose) — sandbox gateway on `http://127.0.0.1:3000` + the `egress-proxy`
   container. All sandbox→internet traffic (ADO, GitHub) is mediated here; default-deny.
2. **Review host** — the S2S streaming host (`LmStreaming.Sample`) on **`http://0.0.0.0:5000`** (the
   current review-service host port). It hosts the review-agent conversations and exposes the
   freeze / run-state control endpoints used by slot reclaim. Started with
   `--SandboxGateway:AppId codereview-daemon-nova --SandboxGateway:BaseUrl http://127.0.0.1:3000`.
   Only one host may bind :5000 — never start a second host on the same port.
3. **Producer** — `Reviewd.Sample review batch …`. Reads a selection file, claims slots, and for each
   PR runs `review run` against the host + a sandbox session.

Verify what is actually live before acting:

```bash
ss -ltnp | grep -E ':(3000|5000|5206)\b'
docker ps --format '{{.Names}}' | grep -iE 'gateway|egress'
ps -eo pid,etime,cmd | grep -E 'LmStreaming.Sample|Reviewd.Sample.dll' | grep -v grep
```

## Running the batch (the producer)

```bash
dotnet samples/Reviewd.Sample/bin/Debug/net9.0/Reviewd.Sample.dll review batch \
  --selection <selection.json> --db <pending.db> \
  --session <sandbox-session-id> --workspace <host-workspace-id> \
  --provider gpt-6.1-sol --mode code-review-daemon --reasoning-effort xhigh \
  --max-age-hours 72 --config <appsettings.nova.json> --execute
# optional --listen/--callback give the batch its OWN embedded webhook; omit to rely on a
# standalone `auth serve` (see egress). Default embedded listen is 127.0.0.1:5203.
```

- The batch **watches the selection file**; when its digest changes it re-claims and drains the new
  queue. It has **no auto-discovery** — to review newly-opened PRs, regenerate the selection (from a
  fresh `pr check`/`pr pick`) and the running batch picks it up. Failed PRs requeue; ambiguous owners
  hold their slot.
- Per-PR lifecycle (`ReviewRunner.cs`): **prepare** (fetch PR merge ref into the sandbox) →
  **review** (model reviews; stage `review-running` = InProgress) → **confirmation** → **verify**.
  The `code-review-daemon` workflow publishes: `ReviewRunnerSandbox.py` **requires a posted summary +
  new comment IDs and independently verifies publication** — i.e. the review posts to the PR, it is
  not collect-only.
- Env/credentials: the producer and `auth serve` load their config from `--config` and env; the ADO
  OAuth cache + the per-session secret must live in `Auth:TokenStoreDir` (see the token-store note
  below).

### Selection format

```json
{
  "requestId": "…", "maxAgeHours": 72,
  "lanes":        { "O365Exchange/Weve_DA/Nova": [1,2,3,4,5] },
  "repositories": { "O365Exchange/Weve_DA/Nova": [
     { "repository": "O365Exchange/Weve_DA/Nova", "prId": "5762407",
       "headSha": "<LIVE head>" } ] }
}
```

- `lanes` = the slots (0–5) the batch may use for that repo; `repositories` = the PR queue. **The
  `headSha` must be the current live head** — the batch refuses a PR whose head moved ("Selected PR
  head changed"). Build selections from a fresh `pr check` snapshot, not stale data.
- `--repo` / repository is `org/project/repo` (3 segments). Casing of the trailing repo segment must
  be canonical (`Nova`, `NovaClient`, `Astra`, `WeveNova`, `MODISService`) — the sandbox pool matches
  the source module **case-sensitively**.

## ADO / GitHub egress and the `502 policy_evaluation_failed` you will hit

Sandbox→ADO and sandbox→GitHub egress is default-deny at `egress-proxy`; managed `ado`/`github` rules
exist (`OAuthProviderHosts.cs`). For each allowed request the proxy calls an **auth webhook** to
inject the credential first. The webhook endpoint is **baked into each sandbox session at creation**
from the creating process's `--callback`, e.g. `http://host.docker.internal:<port>/api/auth/webhook/ado`
(`host.docker.internal` → the docker bridge `172.17.0.1` inside the gateway containers).

**Symptom:** sandbox ADO calls fail `502 … policy_evaluation_failed`; egress-proxy / gateway logs show
`auth webhook failed: error sending request for url (http://host.docker.internal:<port>/api/auth/webhook/ado)`.

**Root cause:** nothing is serving the webhook on `<port>` — the producer that embeds it, or a
standalone `auth serve`, is **down**. NOT an ADO outage, NOT temporary (a non-ADO host still cleanly
403-default-denies, proving proxy+policy healthy).

```bash
docker logs --since 5m egress-proxy 2>&1 | grep -iE 'dev.azure|webhook|Deny|502'
ss -ltnp | grep ':<port>'
docker exec egress-proxy getent hosts host.docker.internal   # -> 172.17.0.1
```

**Fix — serve the webhook on the exact baked port:**

```bash
dotnet samples/Reviewd.Sample/bin/Debug/net9.0/Reviewd.Sample.dll auth serve \
  --listen http://172.17.0.1:<port> --callback http://host.docker.internal:<port> \
  --config <appsettings with Auth:TokenStoreDir + Auth:Ado (+ Auth:Github)>
```

`auth serve` (`AuthCommands.cs`) hosts only `AuthWebhookController` and registers whichever OAuth
providers are configured (ADO from `<TokenStoreDir>/msal-ado.bin`; GitHub if `Auth:Github:ClientId`
set) — so one `auth serve` can answer both `/api/auth/webhook/ado` and `/.../github`. `--listen` must
bind loopback or a real local interface (use `172.17.0.1`, not `0.0.0.0`); `--callback` may use
`host.docker.internal` over http. Healthy webhook: `GET→405`, unauth `POST→401`, the gateway's real
`POST→200`, and the egress decision flips to `Allow { reason: "allowed by rule ado",
auth_cache_key: "<session>:ado-auth:…" }`.

Keep `auth serve` **independent of the batch** so the batch can be stopped/restarted to drain or fix
without taking the webhook down (the egress policy is pinned to the baked port, not to the batch).

## Token store

The ADO MSAL cache (`msal-ado.bin`), `github.json`, and `session-secrets/<sha256(session)>.secret`
live in a shared `Auth:TokenStoreDir`. A review on session `<S>` needs that session's secret present
in the store being used — env files may point at a different store than the one holding the secret,
so set `Auth__TokenStoreDir` explicitly to the store that has both `msal-ado.bin` and the session
secret (the live NOVA store is `/home/gautamb/repos/LmDotnetTools/.run/nova/oauth-tokens`).

## Slots and reclaiming stuck owners

Each repo/slot has a native owner marker; **one owner per slot**. A slot held by a dead/idle admitted
conversation blocks new prepares. Reclaim (freeze the conversation → confirm quiescence → discard the
native slot → release the SQLite owner):

```bash
dotnet samples/Reviewd.Sample/bin/Debug/net9.0/Reviewd.Sample.dll review reclaim-slot \
  --repo <org/project/repo> --pr <id> --slot <0-5> --db <db> --workspace <ws> --session <sess> --execute
```

- An **actively generating** review will not quiesce inside reclaim's 20s window — reclaim only after
  its model turn finishes (or it is idle). A dry run (no `--execute`) freezes, checks quiescence, then
  unfreezes.
- "Native claim changed; no cleanup allowed" means the native marker's claim token no longer matches
  the DB attempt — the slot is out of sync; do not force it, exclude that slot and investigate.

## NOVA_reviews cross-repo store

`CrossRepoStoreUrl`/`ReviewBotRepoUrl` → `https://github.com/gautamb_microsoft/NOVA_reviews.git`, a
**superproject whose submodules are the 5 source repos** (`.gitmodules`:
`repos/{Nova,NovaClient,Astra,WeveNova,MODISService}`). Host-side checkouts live under the Gateway
workspaces, e.g. `~/Gateway/workspaces/review-host-60daa51f5caf4e3e/nova-reviews` and
`~/Gateway/workspaces/codereview-daemon-nova-383c13b649323497/nova-reviews` (`store -> /workspace`
symlink; `PRs/`, `DeveloperLearnings/`, `KnowledgeBase/`, `Memory/`, `.conversations/`). Review
branches are named **`review/{repoSlug}-{prNumber}`** (lowercased slug); a re-review of an updated PR
reuses the **same** branch; many `review/*` branches already exist there. In-store slot operations
(prepare / inspect / reset / archive / merge) go through the **`review-setup` skill**
(`.claude/skills/review-setup/`), never raw git — never hand-edit `.git/review-setup/` manifests/locks
or `rm -rf`/`git clean`/`reset --hard` a managed slot; always check `review_pool_admin.py status`
first. Push auth to github.com is the GitHub **OAuth** token (`github.json`, scopes `repo`,`read:org`),
never a PAT/SSH.

## Config knobs (values redacted)

`appsettings.nova.json` → `CodeReviewDaemon`: `EnabledRepos` (allow-list, also enforced by the posting
policy), `EnableCommentPosting`, `UseS2SReviewAgent=true` (review runs via the S2S host; the hosted
agent publishes), `CrossRepoStoreUrl`/`ReviewBotRepoUrl`, `ReviewPoolSizesByRepository` (`Nova`:6),
`LmStreamingBaseUrl` (the host, :5000). ADO identity `Auth:Ado` (ClientId `0d50963b-…`, tenant
`72f988bf-…`); GitHub `Auth:Github` (scopes `repo`,`read:org`).

Packaged form (older publish, reference only): manual-start systemd **user** units
`codereview-stack.target` → `gateway-compose` + `codereview-host.service` + `codereview-daemon.service`
under `~/.local/share/lmdotnettools-review-daemon/{publish,env}` (that host pins :5051). The current
live flow uses the `Reviewd.Sample` producer against the :5000 host instead.

## Preconditions checklist

**Any review:** gateway (3000) up; review host up on :5000; sandbox session prepared; the ADO auth
**webhook alive on the session's baked port**; signed-in ADO OAuth (`msal-ado.bin`) + the session
secret in `Auth:TokenStoreDir`; canonical repo casing; the selection `headSha` = current live head.

**Post a comment / record the review branch:** `EnableCommentPosting=true`; target repo in
`EnabledRepos`; signed-in ADO OAuth; GitHub OAuth token with push rights on NOVA_reviews; **explicit
user approval**.

## Review Daemon working rules

These instructions supplement the repository's root `CLAUDE.md`. They apply to the Review Daemon sample and its operator tooling.

### Lessons from slot recovery

#### Keep the goal concrete

- Keep reviews moving with as many independent slots as configured capacity permits. One active review per slot. Do not dispatch an already-active PR for another review.
- If a slot's review goes wrong, reset that selected slot. Reset means fresh, usable state—not merely a clean Git status or a reset receipt.
- **All older review files inside any slot being reset will be deleted**, including tracked, untracked and ignored output. Their age or existence is not a preservation obstacle. This applies to every slot, not just Astra-4.
- Retain or regenerate only necessary operational inputs: Git administration, tooling, instructions and the selected source checkout. Protect sibling slots, canonical workspace data and shared Git stores.
- A damaged disposable checkout is normally repairable or recreatable. Do not treat recoverable slot-local damage as permanent data loss. Check actual disk, permissions and shared-store failures separately.

#### User-clarified finish-or-reset contract (2026-10-01)

These are required behavior and development constraints, not claims that every current host API already implements them.

- **Disposable artifacts are not a preservation blocker.** Establish the exact repository/PR/slot from recorded ownership, then delete its old review output on reset. Do not build historical-artifact repair machinery merely to avoid losing disposable work.
- **Use an actionable activity contract.** No executing subagents is the basic completion observation. Reset safety also requires an inactive parent and no running tool calls, accepted/queued inputs, scheduled continuations or registered notifications that can resume this conversation or its recursive descendants. The host's safe-to-reset result must be false when such work exists or cannot be determined. A dormant session or generic ability to accept future requests is not itself pending work.
- **Stop, then confirm inactivity.** If existing activity APIs cannot establish that contract, make the smallest necessary change in `LmStreaming.Sample`: expose the missing activity and a daemon-callable conversation stop mechanism. Stop must prevent further owned continuation/notification dispatch, stop or drain parent/descendant/tool work, and report when inactivity is actually confirmed. A stop request or cancellation acknowledgement alone is not completion proof. Keep PR ownership through stop, verification and reset; do not expand this into a new recovery framework.
- **Review output belongs in its assigned slot.** Carry the slot-local PR artifact root through every delegation, including scratch and temporary output. Review-created artifacts remain disposable; a misplaced artifact does not become protected merely because it escaped the root. Attribute and contain any out-of-slot cleanup before deleting: this is not permission to wipe unknown paths, other slots, canonical knowledge, shared stores or unrelated user files. Prompt instructions alone are not proof of filesystem enforcement.
- **Refresh the PR discussion before posting.** Read the current threads/comments, compare existing published content and stable action identities, and post only what is missing. Repeat the read/reconciliation after an uncertain response, while retaining one PR owner. This is the intended duplicate-comment defense, not authority to blindly repost. A thread snapshot is not atomic with posting and says nothing about a Git push: retain the small publication/retention receipts and check remote refs/content for already-completed external effects.
- **Optimize the short live loop.** Make the smallest bug-specific change, perform the essential build and focused scenario/safety checks, then use the authorized live run and structured logs to find the next issue. Broad CI, coverage, priority escalation and unrelated cleanup belong before source PR publication, not repeatedly on the live iteration path unless a demonstrated risk requires them. Keep independent review and exact approval for destructive, security-sensitive and outward-facing actions. Record per-PR failures as pending and continue healthy unrelated reviews; do not turn one disposable failure into a global intake hold without a concrete shared-safety dependency.

#### Separate cleanup from orchestration

- Filesystem cleanup, review-round disposition and future review admission are three separate operations. Do not require a round migration before deleting disposable slot content.
- Conversely, a clean slot does not prove the daemon can resume. Verify assignment/round handling and the next review's installed tooling before admission.
- Never mark an unperformed review succeeded to remove it from a pending queue. Preserve historical errors and record explicit operator-reset acceptance separately from the original operation's outcome.
- Keep the smallest independently testable repair moving. Do not expand a selected-slot reset into a redesign of scheduling, persistence, Gateway or publication unless a demonstrated dependency requires it.

#### Distinguish evidence from possibility

- An unacknowledged write has an unknown outcome. That is not proof its writer is still running.
- A dormant session, surviving mount or writable mount record is not evidence of active writing. A caller must issue a request. State exactly what was observed.
- Verify relevant current processes, ownership and operations. Use coordinator and selected-slot locks where supported. Account for known writers that do not participate in those locks.
- Seek bounded exclusion of conflicting work during reset and verification—not an impossible guarantee that no authorized client can ever write there again.
- Process exit can establish that process is no longer executing; it does not reconstruct the original write result or exclude unrelated writers. Preserve that distinction.
- Do not invent an active-writer blocker from an unexcluded possibility. Equally, do not ignore an observed active writer or unresolved destructive operation. Resolve concrete evidence with the narrowest suitable check.

#### Use established access and authorization

- Inspect existing operator transport and configured authentication early. An unauthenticated HTTP 401 does not establish that the authorized application cannot access its own session.
- Use the correct configured app identity and exact recorded session through Gateway/S2S. Do not guess credentials, print secrets, switch identities to bypass a denial, or blindly run tooling that creates sessions or deletes branches.
- Read-only Gateway host inspection, when explicitly authorized, is not authority for daemon-side host filesystem mutation. Use logical workspace IDs and the supported remote transport for operations.
- Track approvals by exact action and scope. Honor a later explicit reset instruction without repeatedly reopening the settled deletion policy. A reset request does not authorize unrelated deployment, security changes, publication or migrations.
- Deadline pressure does not waive real containment checks, independent review before destructive work, or honest verification. Keep those checks proportionate to the actual operation.

#### Test the actual reset path early

- Start with the smallest disposable fixture that invokes the actual script, not repeated standalone Git experiments. Use linked outer and nested source worktrees and a dirty sibling.
- Exercise old tracked/untracked/ignored output, empty directories, dirty source, exact identity checks, reset receipt verification and new output after reset. Add relevant failure cases for containment and interruption.
- A normal `git clean` does not delete tracked output. A normal `git reset --hard` restores tracked historical output from the baseline. Prove physical absence after cleanup and after the next supported prepare/reset.
- If sparse checkout is used, keep it selected-worktree-local. Test its effects on required knowledge reads, preparation, checkpointing and retention. Do not mistake absent files for deleted shared history.
- Sparse-aware staging must name validated explicit paths. Do not replace it with broad `git add -A` or directory staging that could capture unrelated changes or historical deletions.
- Distinguish two scenarios: a second reset should remove the preceding review's output; a new review must be able to write and save new output afterward. Label the observations clearly.
- Test with realistic inventory sizes. Receipts written successfully must fit their readers and transport limits. A successful deletion followed by a receipt-read failure is a verification defect, not a reason to repeat deletion blindly.
- An interrupted reset must remain distinguishable from success. Reconcile its intent and physical state; do not manufacture a receipt or clear ownership simply to unblock scheduling.

#### Preserve caller and deployment contracts

- Search every caller before changing inventory shape, helper names, signatures or receipt format. Generated remote Python snippets are callers too.
- Inventory entries that include directories cannot be handed to file-only exporters. Do not silently broaden an archive to source/tooling or other PR content when fixing that contract.
- Verify the installed helper separately from the local helper. A fixture using updated local code does not prove the installed workflow is compatible.
- The vendored `skills/review-setup` directory is not a complete replacement distribution. Preserve unrelated installed assets; use an independently reviewed, exact-file update with expected-content checks, validation and rollback.
- Test the changed Python behavior and generated scripts directly. A passing .NET suite does not prove Python contracts, live deployment or review throughput. Report skipped tests and environment workarounds.

#### Work and communicate efficiently

- Translate an agreed rule into executable postconditions promptly. Repeated affirmations, plans and blocker explanations are not delivery.
- Use one current execution ledger with verified state at the top. Keep detailed evidence there, not in repeated user-facing summaries. Update requested progress reporting at meaningful milestones.
- Delegate precise read-heavy or independent review work. Name the primary checkout when reviewing uncommitted changes; isolated worktrees can contain stale code or database copies. Agent reports are evidence to verify, never user approval.
- Explain blockers as: observed fact, remaining unknown, next concrete action. Avoid vague claims about “permission” or permanent writer exclusion.
- Report filesystem reset, daemon readiness and completed-review count separately. Do not count cleanup or a passing test as a completed review.
- Respect an explicit stop instruction. Automated goal hooks do not authorize restarting work. Resume only on renewed user direction, without a loop of repetitive failure messages.
