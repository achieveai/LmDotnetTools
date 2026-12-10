# ADR 0022: Transcript retention resumes where the last sweep stopped

* Status: Accepted
* Date: 2026-12-09
* Related issues, PRs, or commits: [#1044](https://github.com/achieveai/LmDotnetTools/issues/1044),
  [#1049](https://github.com/achieveai/LmDotnetTools/pull/1049)
* Supersedes: part of [`0021-transcript-retention-is-opt-in`](0021-transcript-retention-is-opt-in.md):
  where each sweep starts, the clock its cooldowns use, the order in which it stops, and the
  large-workspace consequence. It also corrects two statements there.

## Context

ADR `0021-transcript-retention-is-opt-in` lets a host opt in to deleting mirrored transcripts. Each
workspace command tries at most 200 conversations in short-id order, and each sweep started again at the
first short id. That ADR accepted the cost: a stale conversation that cannot be removed is tried again by
every sweep, ahead of the rest.

The review of #1037 (issue #1044) showed that cost was larger than stated, and found three more gaps:

* **Progress.** A sweep that stops early, at an unconfirmed release or at the 1,000-command cap, started
  over next time. Two sweeps that each stop at an unconfirmed release after their first command try the
  same first 200 conversations, and a removable 201st waits. In general a stale conversation past the
  first 200,000 was reached only if every one before it cleared.
* **Clock.** The day between sweeps and the hour before a retry were measured in UTC wall time, so a step
  of the system clock hurried or delayed a sweep.
* **Stop order.** Stopping closed intake before it cancelled the sweep's token, so one more command could
  start in between.
* **Count.** A removal pass left with no names ran `rm -f` with nothing to remove, which succeeds, so a
  conversation whose every pass found nothing counted as deleted. ADR 0021 already said such a
  conversation counts as neither deleted nor failed; the code did not match it.

Two statements in ADR 0021 were also wrong. They are corrected under Consequences.

## Decision

**Each workspace keeps, in host memory, the short id after which its next command starts: its cursor. A
sweep resumes at the cursor instead of at the first short id.**

* **Only a summary that is read moves the cursor.** Each command prints one summary line: its counts and
  the last short id it tried. The cursor moves to that short id only when the command exits 0 and the
  line parses. A command that reaches the last stale short id sets the cursor back to the start, so the
  next command, in this sweep or a later one, begins a new pass from the first.
* **A failed command leaves the cursor where it was.** A gateway error, a nonzero exit or output that
  cannot be read ends the sweep with the cursor unchanged, so the next sweep tries the same batch again.
  An unconfirmed release still ends the sweep, but only after the cursor has moved, so the next sweep
  resumes after that batch. A sweep that reaches the command cap resumes the same way.
* **Cooldowns are elapsed time.** The day after a sweep and the hour after a failed one are measured with
  `TimeProvider.GetTimestamp`, so a step of the system clock moves neither.
* **Stopping cancels first.** When the host starts stopping, the sweep's token is cancelled, and then
  intake closes. No command can pass the check before it and start with a live token in between.
  Cancelling abandons only the wait for the command in flight. It does not stop that command at the
  gateway, which ADR 0021 already describes.
* **A conversation counts as deleted only when `rm` received at least one of its names and every `rm`
  call for it succeeded.** A removal pass left with no names runs no `rm`.

Everything else in ADR 0021 stands: the opt-in, the conversation as the unit, the name grammar, the check
just before removal, and the bounds of 200 conversations per command and 1,000 commands per sweep.

## Consequences

* A stale conversation that cannot be removed is tried once per pass over the workspace, not ahead of the
  rest on every sweep. It is still tried on every pass: it fails only when its check or its removal
  fails, such as on a filesystem error. A sweep that runs to its end logs how many failed; one that stops
  early because a command's operation record release could not be confirmed logs that instead.
* Progress is bounded only while commands return a summary that can be read. Each sweep whose first
  command does so moves on by at least one batch, so every stale conversation is reached within a bounded
  number of such sweeps. A workspace whose command keeps failing before its summary, such as at a listing
  that cannot read an entry, makes no progress. Each such sweep logs a warning.
* The cursor is in-process state, like the rest of the sweep state ADR 0021 lists. A restart forgets it,
  and the workspace's next sweep starts a new pass from the first short id.
* The cursor need not name a conversation that still exists. The next command starts at the first stale
  short id that sorts after it, so conversations removed or written between sweeps do not matter.
* Corrections to ADR 0021, which change no decision there:
  * **Release cap.** A sweep leaves at most one unconfirmed operation record, but that one record can
    still take the last free slot of the session's record cap. The release check can only run after the
    command has taken its slot. ADR 0021 said one record is not enough to fill the cap.
  * **Watermark.** A resumed conversation's writer appends only the rows after its watermark when it
    still holds that watermark and finds that row in the projection. If the projection no longer holds
    that row, the writer starts at the first projected row, as a cold write does. ADR 0021 said holding
    the watermark was enough.
