# ADR 0021: Mirrored transcripts may age out, but only where a host opts in

* Status: Accepted
* Date: 2026-12-05
* Related issues, PRs, or commits: [#1037](https://github.com/achieveai/LmDotnetTools/pull/1037)
* Annotates: property 2 of [ADR 0011](0011-workspace-transcript-files.md) ("The transcript survives
  conversation delete")

## Context

ADR 0011 made each conversation's transcript a durable workspace artifact, and ADR 0013 extended it to
service-to-service conversations. Together they mean a host that runs unattended agents writes the
projected transcript of every conversation into its workspaces, and nothing ever removes it. The
projection keeps every stored message, readable reasoning included, except elapsed-time notices and
provider-encrypted reasoning.

On the review host that runs Reviewd this reached 135 GB across 23 workspaces by December 2026, growing
about 6 GB a day, on a disk with under 30 GB free. Sub-agent files were 85 GB of it. Nothing on that host
reads the mirror: the review skills ignore `.conversations`, as ADR 0011 requires, and the conversation
store still holds every row.

Three alternatives were rejected:

* **Turning the mirror off for that host.** ADR 0011 rejected a flag that makes the artifact a
  sometimes-artifact, and a person investigating a recent review still wants it.
* **Deleting file by file by age.** A conversation's files are its main `.jsonl`, its `_agents/`
  directory and its `_blobs/` sidecars, and lines in a live file name sidecars written days earlier. A
  retitle also leaves the old `_blobs/` directory under the old leaf, because lines already written name
  it. Deleting by single-file age can remove a sidecar a growing transcript references.
* **Deleting a transcript when its conversation is deleted.** ADR 0011 decided against this on purpose:
  the person investigating is often the one whose conversation is gone.

## Decision

**A host may set `TranscriptMirror:RetentionDays` to a positive whole number of days. When it does, a
conversation's transcript files are deleted once none of them has changed for that many days. A host
that leaves it unset or sets it to zero keeps every transcript forever, exactly as before.** Any other
value, such as a negative number or a word, also keeps every transcript. The host still starts, and
logs a warning that names the key.

* **The unit is the conversation.** A conversation's transcript and sidecar names (its `.jsonl`,
  `_agents/` and `_blobs/`) all end in its short thread id. `WorkspaceTranscriptRetention` groups by that
  id, retitles included, and deletes a group only when no file or link in it was written within the
  period. Directory times do not count: removing anything inside a directory changes its time, so a
  removal that failed half way would otherwise look fresh. The writer's other names, `.gitignore` and the
  `.tmp/` staging directory, carry no short id and are never touched.
* **It never runs on the flush path.** The writer reports a workspace only after a transcript splice
  commits there. One background loop sweeps each workspace at most once a day. A workspace whose sweep
  is queued or running is not queued again, and its next sweep is due a day after that sweep finished,
  or an hour after if it failed. So a workspace is swept only after one of its conversations is written.
* **Each sweep is bounded.** Each workspace command tries at most 200 conversations, in short-id order,
  starting after the last one the previous command tried. One sweep runs at most 1,000 commands.
* **It touches only names in the writer's own grammar, with the type their suffix implies.** A name is
  an optional slug of `[a-z0-9]` runs joined by single hyphens, at most 80 characters, then the short id
  and a suffix. A `.jsonl` must be a file or a link; an `_agents` or `_blobs` must be a directory or a
  link. The directory is the writer's own, so the grammar stands in for ownership. It runs one fixed
  script with positional parameters, and deletes only the exact names it listed.
* **It checks each conversation again just before removing it.** The check covers every entry that has
  the conversation's short id at that moment, so a file created after the listing keeps the group. It
  refuses a `.conversations` that resolves anywhere other than the workspace root's own directory. It
  removes links rather than following them.
* **A failure keeps its conversation, and the sweep moves on.** A conversation whose check or removal
  fails is kept and stepped over; later conversations are still swept. The sweep then counts as failed
  and is retried an hour after it finished.

ADR 0011's property 2 still holds: deleting a conversation never deletes its transcript. What changes is
that, on an opted-in host, a transcript no longer lives forever. It ages out on its own clock, whether or
not its conversation still exists.

## Consequences

* A workspace that is still written to holds roughly its retention period of writes. A workspace nobody
  writes to again is never swept, so it keeps what it has but no longer grows. On the review host, a
  one-off run of the same rule at 14 days removed 112 GB from 22 workspaces on 2026-12-05.
* A conversation that is idle for longer than the period and then resumes starts a new file. A cold
  writer rewrites the whole history from the store. A writer still in memory appends only what follows,
  so its file's `parent_uid` chain starts mid-history, which a reader already has to tolerate after a
  torn splice.
* The writer's "closed set of seven" filesystem calls is unchanged. Retention is the only other code in
  this host that changes `.conversations` on its own, and the writer's remarks name it. The guarantees
  above cover that automatic cleanup only: workspace file operations, such as an agent's shell or the
  file browser, can still change or remove mirror files.
* The first sweep of a large workspace takes many commands. One sweep tries at most 200,000
  conversations (1,000 commands of 200); a workspace with more is finished by later sweeps.
* A listing that cannot read an entry fails the sweep rather than guess its age. The warning names the
  failed step and the exit code, never the script's error text, which echoes names from the workspace.
  A command that exits cleanly but whose output cannot be read is logged as that, separately.
* A conversation that resumes while its group is being removed can still lose that write, if it lands
  between the last check and the removal. That is the gap above: the store keeps every row.
