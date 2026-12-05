# ADR 0021: Mirrored transcripts may age out, but only where a host opts in

* Status: Accepted
* Date: 2026-12-05
* Related issues, PRs, or commits: transcript retention PR (this change)
* Annotates: property 2 of [ADR 0011](0011-workspace-transcript-files.md) ("The transcript survives
  conversation delete")

## Context

ADR 0011 made each conversation's transcript a durable workspace artifact, and ADR 0013 extended it to
service-to-service conversations. Together they mean a host that runs unattended agents writes every
message of every conversation, reasoning included, into its workspaces, and nothing ever removes it.

On the review host that runs Reviewd this reached 135 GB across 23 workspaces by December 2026, growing
about 6 GB a day, on a disk with 30 GB free. Sub-agent files were 85 GB of it. Nothing on that host reads
the mirror: the review skills ignore `.conversations`, as ADR 0011 requires, and the conversation store
still holds every row.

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

**A host may set `TranscriptMirror:RetentionDays`. When it does, a conversation's transcript files are
deleted once none of them has changed for that many days. A host that does not set it keeps every
transcript forever, exactly as before.**

* **The unit is the conversation.** Every top-level name the writer creates ends in the conversation's
  short thread id, so `WorkspaceTranscriptRetention` groups by that id, retitles included, and deletes a
  group only when nothing in it was written within the period.
* **It never runs on the flush path.** The writer reports each workspace it reaches; one background loop
  sweeps each workspace at most once a day, deleting at most 200 conversations per workspace command. So
  a workspace is swept only after one of its conversations is written.
* **It touches only names with the writer's shape**, through one fixed script with positional parameters.
  The directory is the writer's own, so the shape stands in for ownership. It deletes the exact names it
  listed, and checks each conversation again just before removing it. It refuses a `.conversations` that
  resolves anywhere other than the workspace root's own directory. It removes links rather than following
  them.

ADR 0011's property 2 still holds: deleting a conversation never deletes its transcript. What changes is
that, on an opted-in host, a transcript no longer lives forever. It ages out on its own clock, whether or
not its conversation still exists.

## Consequences

* A workspace that is still written to holds roughly its retention period of writes. A workspace nobody
  writes to again is never swept, so it keeps what it has but no longer grows. On the review host, a
  one-off run of the same rule at 14 days removed 112 GB from 22 workspaces on 2026-12-05.
* A conversation that is idle for longer than the period and then resumes starts a new file. A writer
  still in memory appends only what follows; a cold writer rewrites the whole history from the store. The
  `parent_uid` chain then starts mid-history, which a reader already has to tolerate after a torn splice.
* The writer's "closed set of seven" filesystem calls is unchanged. Retention is the one other component
  that changes `.conversations`, and the writer's remarks name it.
* The first sweep of a large workspace takes many commands. Each command is bounded, and a failed sweep
  retries an hour later rather than a day later. A listing that cannot read an entry fails the sweep
  rather than guess its age; the warning carries the script's error, which names the entry.
* A conversation that resumes while its group is being removed can still lose that write, if it lands
  between the last check and the removal. That is the gap above: the store keeps every row.
