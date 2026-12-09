# ADR 0021: Mirrored transcripts may age out, but only where a host opts in

* Status: Accepted
* Date: 2026-12-05
* Related issues, PRs, or commits: [#1037](https://github.com/achieveai/LmDotnetTools/pull/1037),
  [#1044](https://github.com/achieveai/LmDotnetTools/issues/1044) (follow-ups)
* Annotates: property 2 of [`0011-workspace-transcript-files`](0011-workspace-transcript-files.md) ("The
  transcript survives conversation delete")

## Context

ADR `0011-workspace-transcript-files` made each conversation's transcript a durable workspace artifact,
and ADR [`0013-background-transcript-flush-has-no-caller`](0013-background-transcript-flush-has-no-caller.md)
extended it to service-to-service conversations. Together they mean a host that runs unattended agents
writes the projected transcript of every conversation into its workspaces, and nothing ever removes it. The
projection keeps every stored message, readable reasoning included, except elapsed-time notices and
provider-encrypted reasoning.

On the review host that runs Reviewd this reached 135 GB across 23 workspaces by December 2026, growing
about 6 GB a day, on a disk with under 30 GB free. Sub-agent files were 85 GB of it. Nothing on that host
reads the mirror: the review skills ignore `.conversations`, as `0011-workspace-transcript-files` requires,
and the conversation store still holds every row.

Three alternatives were rejected:

* **Turning the mirror off for that host.** `0011-workspace-transcript-files` rejected a flag that makes
  the artifact a sometimes-artifact, and a person investigating a recent review still wants it.
* **Deleting file by file by age.** A conversation's files are its main `.jsonl`, its `_agents/`
  directory and its `_blobs/` sidecars, and lines in a live file name sidecars written days earlier. A
  retitle also leaves the old `_blobs/` directory under the old leaf, because lines already written name
  it. Deleting by single-file age can remove a sidecar a growing transcript references.
* **Deleting a transcript when its conversation is deleted.** `0011-workspace-transcript-files` decided
  against this on purpose: the person investigating is often the one whose conversation is gone.

## Decision

**A host may set `TranscriptMirror:RetentionDays` to a positive whole number of days. When it does, a
conversation's transcript files are deleted once none of them has changed for that many days. A host
that leaves it unset or sets it to zero keeps every transcript forever, exactly as before.** Any other
value, such as a negative number, a word or a value holding a control character, also keeps every
transcript. The host still starts, and logs a warning that names the key and the accepted range.

* **The unit is the conversation.** A conversation's transcript and sidecar names (its `.jsonl`,
  `_agents/` and `_blobs/`) all end in its short thread id. `WorkspaceTranscriptRetention` groups by that
  id, retitles included, and deletes a group only when no file or link in it was written within the
  period. Directory times do not count: removing anything inside a directory changes its time, so a
  removal that failed half way would otherwise look fresh. The writer's other names, `.gitignore` and the
  `.tmp/` staging directory, carry no short id and are never touched.
* **It never runs on the flush path.** The writer reports a workspace only after a transcript splice
  commits there, and one background loop sweeps the workspaces reported. A workspace whose sweep is
  queued or running is not queued again. Its next sweep is due a day after that sweep finished, or an
  hour after if it failed. Both are elapsed time, so a step of the system clock moves neither. No timer
  runs: a sweep that has come due waits for the next committed splice in that workspace. So a workspace
  is swept only after one of its conversations is written.
* **Each sweep is bounded.** Each workspace command tries at most 200 conversations, in short-id order,
  starting after the last one the previous command tried, in this sweep or the workspace's last one. A
  command that reaches the last stale short id sends the next back to the first. One sweep runs at most
  1,000 commands.
* **It touches only names in the writer's own grammar, with the type their suffix implies.** A name is
  an optional slug of `[a-z0-9]` runs joined by single hyphens, at most 80 characters, then the short id
  and a suffix. A `.jsonl` must be a file or a link; an `_agents` or `_blobs` must be a directory or a
  link. The directory is the writer's own, so the grammar stands in for ownership. It runs one fixed
  script with positional parameters, and deletes only the exact names it listed.
* **It checks each conversation again just before removing it.** The check covers every entry that has
  the conversation's short id at that moment, so a file created after the listing keeps the group. It
  refuses a `.conversations` that resolves anywhere other than the workspace root's own directory. Just
  before removal it checks each listed name's type again: a file or a link is removed with `rm -f`,
  which removes the link itself and never follows it, and only a real `_agents` or `_blobs` directory is
  removed recursively. A name whose type changed since the listing, such as a `.jsonl` that is now a
  directory, is kept. A conversation with nothing of those types left is skipped, and counts as neither
  deleted nor failed.
* **A replacement after that last type check stays at the writer's name.** Between the check and `rm`, a
  swap can only make `rm -f` unlink one entry that is not a directory (`rm -f` refuses a directory, and
  the conversation then counts as failed), or make `rm -rf` remove a regular file, a link's own name
  (`rm -rf` never follows a link operand) or a directory someone moved to that name. Each of these sits
  at a name in the writer's grammar inside the writer's directory, which this decision already treats as
  the writer's own. Nothing is reached through a link.
* **Removal is best effort, and the sweep moves on.** A conversation whose check fails is kept. A
  removal that fails part way can leave part of a group behind; what is left keeps its old file times,
  so a later sweep finds it and tries again. Either way the conversation is stepped over and later
  conversations are still swept. The sweep then counts as failed and is retried an hour after it
  finished.
* **It does not let the gateway's operation records pile up.** The SDK releases the gateway's record of
  each command once it has read the output. A sweep stops, and counts as failed, at the first command
  whose release could not be confirmed, so each sweep leaves at most one unconfirmed record. That one
  record can still take the last free slot of the session's record cap: the check can only run after
  the command has taken it.

Property 2 of `0011-workspace-transcript-files` still holds: deleting a conversation never deletes its
transcript. What changes is that, on an opted-in host, a transcript no longer lives forever. It ages out
on its own clock, whether or not its conversation still exists.

## Consequences

* A workspace that is still written to holds roughly its retention period of writes. A workspace nobody
  writes to again is never swept, so it keeps what it has but no longer grows. On the review host, a
  one-off run of the same rule at 14 days removed 112 GB from 22 workspaces on 2026-12-05.
* A conversation that is idle for longer than the period and then resumes starts a new file, and what
  that file holds depends on the writer. A writer that still holds its watermark, and finds that row in
  the projection, appends only the rows after it; only in that case does the file's `parent_uid` chain
  start mid-history, which a reader already has to tolerate after a torn splice. If the projection no
  longer holds the watermark's row, the writer starts at the first projected row of the history, as a
  cold write, such as the first after a restart, does.
* The sweeps' state lives in the host process: the queue, which workspaces have a sweep queued or
  running, when each is next due and where each one's next sweep starts. A restart forgets it, so a
  workspace may be swept again at its first committed splice after the restart, from the first short id.
* Once the host starts stopping, the sweep's token is cancelled and then intake closes: no further
  command starts, no sweep is queued, and the wait for the command in flight is abandoned. Cancelling
  first means a command cannot pass the check before it and start with a live token in between. What
  becomes of the command in flight depends on the gateway. A gateway that
  outlives the host, one this host found already running, runs it to its end, which removes at most one
  batch. A gateway this host spawned (`SandboxGateway:AutoSpawn`) is stopped with the host and can end
  the batch part way; what is left keeps its old file times, so a later sweep removes it.
* The writer's "closed set of seven" filesystem calls is unchanged. Retention is the only other code in
  this host that changes `.conversations` on its own, and the writer's remarks name it. The guarantees
  above cover that automatic cleanup only: workspace file operations, such as an agent's shell or the
  file browser, can still change or remove mirror files.
* The first sweep of a large workspace takes many commands. One sweep tries at most 200,000
  conversations (1,000 commands of 200); a workspace with more is finished by later sweeps. A later sweep
  resumes after the last conversation the one before it tried, also when that one stopped at a failed
  command or an unconfirmed release, and starts again from the first short id once a command has reached
  the last. So a stale conversation that cannot be removed is tried once per pass over the workspace, not
  ahead of the rest on every sweep. Each sweep with a command that completes moves on by at least one
  batch, so every stale conversation is reached within a bounded number of them. A conversation that
  keeps failing is still tried on every pass: removal fails only on a filesystem error, and each failed
  sweep logs it. A restart starts the next pass from the first short id.
* A listing that cannot read an entry fails the sweep rather than guess its age. The warning names the
  failed step and the exit code, never the script's error text, which echoes names from the workspace.
  A command that exits cleanly but whose output cannot be read is logged as that, separately.
* A conversation that resumes while its group is being removed can still lose that write, if it lands
  between the last check and the removal. That is the gap above: the store keeps every row.
