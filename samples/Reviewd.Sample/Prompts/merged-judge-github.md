## 13. A GitHub PR

`packet.identity.provider` is `"github"`: this PR lives on GitHub, not Azure DevOps. This section overrides sections
1–11 wherever they name ADO, its files, threads, statuses or iterations.

**Never write to GitHub.** Section 2's ADO rule applies to GitHub: GET only, never POST, PATCH, PUT or DELETE. Never
comment, reply, review, react, resolve or unresolve a thread, or edit anything. The launcher compares every comment,
review and review thread before and after your run, including ones that disappear, and fails loudly on any change.

**Inputs** (replacing the `ado-*.json` files of section 4):

- `github-pr.json`: the PR. `github-commits.json`: its commits, oldest first (GitHub lists at most 250).
- `github-issue-comments.json` (the PR conversation), `github-reviews.json` (each review's text and decision:
  `APPROVED`, `CHANGES_REQUESTED`, `COMMENTED`, `DISMISSED`) and `github-review-comments.json` (inline comments; a
  reply names the comment it answers in `in_reply_to_id`). Quote or validate a comment only from its full `body`
  there.
- `github-review-threads.json`: every review thread, with `isResolved`, `isOutdated`, `resolvedBy` and the ids of its
  comments (`commentIds`).
- `github-changes-<head>-to-<final>.json`: the commits and files (no patches) between a reviewed head and the final
  head. `github-linked-issues.json`: the issues the PR text names.
- `packet.github` replaces `packet.ado`: the file names, the commit list, the thread list, and one row per comment and
  review (type, id, author, `bot`, dates, state, path, line, commit, reply target, thread and its resolved state,
  `beforeFirstReview`, `ours`, `operatorAuthored`).
- `threads.md` has the conversation in time order, then each review thread's comments together:
  `type/id | author class | state | file:line | commit | published | author | text`.

**Comment ids.** A GitHub comment is named by its type and id, as `review_comment/4851067836`: one number can name an
issue comment, a review and a review comment. `packet.ours.posted[]` holds `commentType` and `commentId` instead of
`threadId`. Use that `type/id` form wherever a step or field asks for a thread/comment reference (`sources[].ref`,
`threadIds`, `evidence`). A review with no text that holds our inline comments or replies is GitHub's wrapper, not a
comment: the comments it holds are ours on their own.

**No iterations.** GitHub has commits, not iterations. A round's `commit` is its reviewed head's position among the
PR's commits (`packet.review.rounds[].commit`, of `review.commitCount`). Where a step says iteration, use that commit
position; write it into `reviewedHeads[].iteration` and `sources[].iteration`. `review.commitsAfterReview` (commit
SHAs) replaces `iterationsAfterReview`, and the `github-changes-*.json` files replace `ado-changes-*.json`.

**Source paths** have no leading `/` on GitHub. Post-review code at the final head, when it is not in
`inputs/final/` or the local source store (section 5), comes from the contents API (base64 `content`; GET only):

```
python3 /marketplaces/sandbox-plugins/sandbox-auth/scripts/sandbox-auth-fetch.py --method GET --url \
 "https://api.github.com/repos/<owner>/<repo>/contents/<url-encoded path>?ref=<sha>"
python3 /marketplaces/sandbox-plugins/sandbox-auth/scripts/sandbox-auth-fetch.py --method GET --url \
 "https://api.github.com/repos/<owner>/<repo>/commits/<sha>"
```

`<owner>` is `packet.identity.org`, `<repo>` is `packet.identity.repo`. Comments, reviews, threads, commits and changes
are already in your inputs; do not re-fetch them.

**No thread status.** GitHub has no fixed, won't-fix or by-design status. In step 3, the fix rate and the developer
habits, the evidence of what people decided is: the thread's `isResolved` and `resolvedBy`, replies in the thread, a
review's decision, and the commits after the review. Code evidence still decides "fixed". Count as disputed a reply
that rejects the point; as ignored a thread left unresolved, or resolved with no reply and no change. A resolved
thread is not proof of a fix, the same as an ADO `fixed` status is not.

**Failing checks.** CI results are not in your inputs. For `testFailureHelp`, use bot comments (such as
`github-actions[bot]`), author replies that mention a failure, and fix commits. You may GET
`https://api.github.com/repos/<owner>/<repo>/commits/<sha>/check-runs` for a reviewed head.

**Developer habits.** `closed-without-reply` is a review thread the PR author resolved (`resolvedBy` is the author)
with no reply and no change. Evidence comes from `github-review-threads.json`, the comment files and the commits,
never `ado-threads.json`.

**Knowledge.** `sourcePr` is `github/<owner>/<repo>/<pr>`, lowercase.
