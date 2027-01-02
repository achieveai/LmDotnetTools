"""Executed only through Gateway; uses the installed review-setup helpers."""
import atexit
import datetime
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import signal
import stat
import subprocess
import sys
import tempfile
import threading
import time
from urllib.parse import quote

phase, encoded = sys.argv[1:]
args = json.loads(encoded)
root = Path.cwd()

# The gateway cannot cancel a running operation, so its timeout is only a backstop. This watchdog stops a step,
# and only once it has been idle for STEP_IDLE seconds and STEP_MIN seconds have passed since it started,
# whichever comes last (Kay9: activity decides, never time alone). Activity is CPU or I/O by the step or any of
# its children, or a fresh mark the client writes while an agent on the conversation is active.
# The watchdog writes a heartbeat on every sample. One STEP_STALE seconds old means the watchdog itself is stuck, and
# then the client asks step-stop to kill the step, never before STEP_MIN either (Kay9: only while no agent on the
# conversation is active).
# Both measure time on the monotonic clock, so a wall-clock step neither ends a live step nor makes its watchdog look
# stuck.
STEP_IDLE, STEP_MIN, STEP_SAMPLE, STEP_STOPPED, STEP_STALE = 600, 3600, 30, 124, 900


def step_should_stop(started, last_active, now):
    return now - last_active >= STEP_IDLE and now - started >= STEP_MIN


def step_processes(parent):
    # Every descendant by parent link: the kit starts its git children in their own sessions.
    links = {}
    for entry in os.listdir('/proc'):
        try:
            links[int(entry)] = int(open(f'/proc/{entry}/stat').read().rsplit(')', 1)[1].split()[1])
        except (OSError, ValueError, IndexError):
            continue
    found, frontier = [], [parent]
    while frontier:
        current = frontier.pop()
        children = [pid for pid, ppid in links.items() if ppid == current]
        found += children
        frontier += children
    return found


def step_activity(step):
    # CPU ticks and I/O bytes so far of the step's main thread (not this watchdog's thread) and its descendants.
    total = 0
    for path in [f'/proc/{step}/task/{step}'] + [f'/proc/{pid}' for pid in step_processes(step)]:
        try:
            fields = open(path + '/stat').read().rsplit(')', 1)[1].split()
            total += int(fields[11]) + int(fields[12])
            total += sum(int(line.split()[1]) for line in open(path + '/io') if line.startswith(('rchar:', 'wchar:')))
        except (OSError, ValueError, IndexError):
            continue
    return total


def process_start(pid):
    # Clock ticks from boot to the process's start: with the PID it names one process, never a later one reusing it.
    return int(open(f'/proc/{pid}/stat').read().rsplit(')', 1)[1].split()[19])


def stop_step(marks, operation, now):
    # Kills the step only if its watchdog stopped beating STEP_STALE seconds ago, the step started at least STEP_MIN
    # seconds ago, and no agent marked it active within STEP_IDLE; and only the process the heartbeat recorded, with its
    # descendants. now is monotonic, like the beat, the start and the agent mark.
    beat = marks / f'{operation}.watchdog'
    try:
        recorded = json.loads(beat.read_text())
        age, ran = now - recorded['beat'], now - recorded['since']
    except (OSError, ValueError, KeyError, TypeError):
        return {'stopped': False, 'reason': 'no watchdog heartbeat'}
    if age < STEP_STALE:
        return {'stopped': False, 'reason': 'watchdog alive'}
    if ran < STEP_MIN:
        return {'stopped': False, 'reason': 'step started less than an hour ago'}
    try:
        if now - json.loads((marks / f'{operation}.agents').read_text())['at'] < STEP_IDLE:
            return {'stopped': False, 'reason': 'agent active'}
    except FileNotFoundError:
        pass
    except (OSError, ValueError, KeyError, TypeError):
        # Unknown counts as active, like an agent read the client could not make.
        return {'stopped': False, 'reason': 'agent mark unreadable'}
    try:
        step = int(recorded['pid'])
        if process_start(step) != recorded['start']:
            raise ValueError('PID reused')
    except (OSError, ValueError, IndexError, KeyError, TypeError):
        return {'stopped': False, 'reason': 'step already ended'}
    # Find the descendants first: once the step dies they are no longer its children.
    tree = step_processes(step) + [step]
    for pid in tree:
        try:
            os.kill(pid, signal.SIGKILL)
        except OSError:
            pass
    beat.unlink(missing_ok=True)
    return {'stopped': True, 'killed': len(tree), 'heartbeatMinutes': round(age / 60)}


def watch_step(mark, beat):
    started = last_active = time.monotonic()
    seen = marked = record = None

    def beat_now():
        # Replaced whole, so step-stop never reads half a heartbeat.
        fresh = beat.with_name(beat.name + '.new')
        fresh.write_text(json.dumps({**record, 'beat': time.monotonic()}))
        os.replace(fresh, beat)

    if beat:
        try:
            beat.parent.mkdir(exist_ok=True)
            record = {'pid': os.getpid(), 'start': process_start(os.getpid()), 'since': started}
            beat_now()
        except (OSError, ValueError, IndexError):
            beat = None
    while True:
        time.sleep(STEP_SAMPLE)
        now = time.monotonic()
        counters = step_activity(os.getpid())
        if counters != seen:
            seen, last_active = counters, now
        # A new agent mark counts when it is seen, not by its wall-clock time.
        try:
            stamp = mark.stat().st_mtime_ns
            if stamp != marked:
                marked, last_active = stamp, now
        except OSError:
            pass
        if step_should_stop(started, last_active, now):
            print(f'Step stopped: no activity for {(now - last_active) / 60:.0f} minutes, '
                  f'{(now - started) / 60:.0f} minutes after it started.', file=sys.stderr, flush=True)
            for pid in step_processes(os.getpid()):
                try:
                    os.kill(pid, signal.SIGKILL)
                except OSError:
                    pass
            os._exit(STEP_STOPPED)
        if beat:
            try:
                beat_now()
            except OSError:
                pass


# Agent marks live beside the kit's state, in the workspace repository's git directory.
common = subprocess.run(['git', 'rev-parse', '--git-common-dir'], cwd=root, capture_output=True, text=True)
marks = (root / common.stdout.strip()).resolve() / 'reviewd-steps'
if phase in ('step-activity', 'step-stop'):
    if not re.fullmatch(r'[0-9a-f]{32}', str(args.get('operation'))) or common.returncode:
        raise SystemExit(f'{phase} needs a step operation id and the workspace repository.')
    if phase == 'step-stop':
        print(json.dumps(stop_step(marks, args['operation'], time.monotonic())))
        raise SystemExit(0)
    marks.mkdir(exist_ok=True)
    # The watchdog sees a new mark by its change; step-stop reads its monotonic time.
    (marks / f"{args['operation']}.agents").write_text(json.dumps({'at': time.monotonic()}))
    print(json.dumps({'marked': args['operation']}))
    raise SystemExit(0)
if phase == 'review-repo-head':
    # The commit the workspace's review repository has checked out: a variant run records its manifest's commit only
    # when it is this one. Read-only, so it runs in a shadow run's read-only session like every other step. Also the
    # commit's KnowledgeBase/ tree, which the receipt records so arms judged with different knowledge can be told
    # apart (null when the commit has none). Replacement refs are ignored, so the tree is the pinned commit's own, and
    # a read that fails refuses rather than recording no knowledge.
    head = subprocess.run(['git', 'rev-parse', 'HEAD'], cwd=root, capture_output=True, text=True)
    if head.returncode:
        raise SystemExit('git rev-parse HEAD failed in the workspace repository: ' + head.stderr.strip())
    tree = subprocess.run(['git', '--no-replace-objects', 'ls-tree', '-z', head.stdout.strip(), '--', 'KnowledgeBase'],
                          cwd=root, capture_output=True, text=True)
    if tree.returncode:
        raise SystemExit('git ls-tree failed reading KnowledgeBase in the workspace repository: ' + tree.stderr.strip())
    # '<mode> <type> <object>\t<path>\0' for the one entry, or nothing when the commit has no KnowledgeBase.
    entry = tree.stdout.split('\0')[0].split('\t')[0].split(' ')
    knowledge = entry[2] if len(entry) == 3 and entry[1] == 'tree' else None
    print(json.dumps({'head': head.stdout.strip(), 'knowledgeBaseTree': knowledge}))
    raise SystemExit(0)
mark = marks / f"{args.get('stepOperation')}.agents"
# Only a step the client can name, in the workspace repository, records a heartbeat a later step-stop can find.
named = re.fullmatch(r'[0-9a-f]{32}', str(args.get('stepOperation'))) and not common.returncode
beat = marks / f"{args['stepOperation']}.watchdog" if named else None
atexit.register(lambda: [path.unlink(missing_ok=True) for path in (mark, beat) if path])
threading.Thread(target=watch_step, args=(mark, beat), daemon=True).start()

scripts = root / '.claude/skills/review-setup/scripts'
sys.path.insert(0, str(scripts))
import review_common
from review_common import ReviewError, ReviewState, SourcePool, repo_slug, safe_path, run_git_read
from review_pool_admin import select_module_by_name

repo, pr, slot = args['repo'], int(args['pr']), int(args['slot'])
state = ReviewState(root, read_only=True)
module = select_module_by_name(root, repo)
repo = module['path'].split('/')[-1]
pool = SourcePool(state, module)
outer = safe_path(root, pool.slot_relative_path(slot))
source = safe_path(outer, module['path'])
directory = f'PRs/{repo_slug(repo)}-{pr}'
github = module['provider'] == 'github'
if github:
    import review_github
    client = review_github.GitHubClient(module['owner'], module['repository'])
else:
    import review_ado
    transport = review_ado.select_transport('https://dev.azure.com/' + args['org'], transport='gateway')


def eligibility():
    # Provider-neutral live state; 'payload' keeps the raw provider response for the phases that need it.
    if github:
        payload = review_github.fetch_pr(client, pr)
        base = (payload.get('base') or {}).get('repo') or {}
        if (base.get('name', '').casefold() != repo.casefold()
                or (base.get('owner') or {}).get('login', '').casefold() != args['org'].casefold()):
            raise ReviewError('PR identity does not match the requested repository.')
        return {**review_github.live_state(payload), 'payload': payload}
    number, payload = review_ado.fetch_pr(transport, pr)
    repository = payload.get('repository') or {}
    project = repository.get('project') or {}
    if (number != pr or repository.get('name', '').casefold() != repo.casefold()
            or project.get('name', '').casefold() != args['project'].casefold()):
        raise ReviewError('PR identity does not match the requested repository.')
    return {'prId': str(pr), 'status': payload.get('status'), 'isDraft': payload.get('isDraft'),
            'createdAt': payload.get('creationDate'),
            'headSha': (payload.get('lastMergeSourceCommit') or {}).get('commitId'),
            'mergeSha': (payload.get('lastMergeCommit') or {}).get('commitId'), 'payload': payload}


def live_merge(current, args):
    # The merge this step works on. A finished review (the runner sets reviewFinished once the review turn is over)
    # stays pinned to the head and merge it reviewed: a target branch that moved, or a new push, does not stop its
    # confirmation, verify or archive. A closed PR can still receive a conversation summary for that revision.
    finished = args.get('reviewFinished')
    open_for_review = current['status'] == 'active' and current['isDraft'] is False
    closed = current['status'] in ('completed', 'abandoned')
    closed_after_review = finished and closed
    if not (open_for_review or closed_after_review):
        if closed:
            raise ReviewError('PR_CLOSED: PR is not active in the requested repository.')
        raise ReviewError('PR is not active/non-draft in the requested repository.')
    if finished:
        merge = args.get('merge')
        if not isinstance(merge, str) or len(merge) != 40:
            raise ReviewError('A finished review has no prepared merge to stay on.')
        return merge
    merge = current['mergeSha']
    if current['headSha'] != args['head'] or not isinstance(merge, str) or len(merge) != 40:
        raise ReviewError('PR source changed or merge is unavailable; no submission allowed.')
    if args.get('merge') and merge != args['merge']:
        raise ReviewError('Prepared PR merge changed; inspect before continuing.')
    return merge


def live():
    current = eligibility()
    return current['payload'], live_merge(current, args)


def ado_pr_api(payload):
    return (quote(payload['repository']['project']['id'], safe='') + '/_apis/git/repositories/'
            + quote(payload['repository']['id'], safe='') + '/pullRequests/' + str(pr))


# GitHub comment types a reviewer may post: the PR-scoped list holding them and the per-item read-back.
GITHUB_COMMENTS = {'issue_comment': (f'issues/{pr}/comments', 'issues/comments/{}'),
                   'review': (f'pulls/{pr}/reviews', f'pulls/{pr}/reviews/{{}}'),
                   'review_comment': (f'pulls/{pr}/comments', 'pulls/comments/{}')}


def github_belongs(kind, item):
    # Comment read-backs are repository-scoped, so tie each one back to this PR.
    if kind == 'issue_comment':
        return str(item.get('issue_url', '')).endswith(f'/issues/{pr}')
    return str(item.get('pull_request_url', '')).endswith(f'/pulls/{pr}')


def github_reply_wrapper(comment):
    # GitHub files each reply to a review thread, and each inline comment posted on its own, under an empty
    # COMMENTED review. A publisher may list that wrapper too (AgentWorkBench #83 listed it as kind inline), but
    # it carries no text: the reply or inline comment itself is verified as its review_comment entry. An empty
    # summary review is still refused, because a summary must carry text.
    return (comment.get('commentType') == 'review' and comment.get('kind') in ('reply', 'inline')
            and comment.get('content') == '')


def same_text(posted, recorded):
    return isinstance(posted, str) and posted.replace('\r\n', '\n') == recorded.replace('\r\n', '\n')


def summary_head_matches(content, posted_at, closed_at, head):
    # Provider timestamps decide whether this summary was posted after closure. Equal timestamps can be
    # ambiguous at second resolution. Earlier summaries still follow the open-PR publication contract.
    if not isinstance(posted_at, str) or not isinstance(closed_at, str):
        return True
    try:
        # ADO can supply seven fractional digits. Use a width Python 3.10 accepts.
        def parse(value):
            iso = re.sub(r'\.(\d+)', lambda match: '.' + match[1][:6].ljust(6, '0'), value)
            return datetime.datetime.fromisoformat(iso.replace('Z', '+00:00'))

        late = parse(posted_at) > parse(closed_at)
    except (TypeError, ValueError):
        return True
    return not late or re.search(
        rf'\bReviewed commit\s+`?{re.escape(head)}(?![0-9a-f])', content, re.IGNORECASE) is not None


def github_verify(comments, read, baseline, closed_at=None, head=None, merged=False):
    # A GitHub summary is a top-level PR comment or a review body. Each round posts its own, so there is no
    # reply-in-thread summary to recognise. Returns the verified entries; raises when any cannot be verified.
    verified, seen, summarized, wrappers, holders = [], set(), False, [], set()
    for comment in comments:
        if github_reply_wrapper(comment):
            wrappers.append(comment.get('commentId'))
            continue
        kind, comment_id, content = comment.get('commentType'), comment.get('commentId'), comment.get('content')
        if (not isinstance(kind, str) or kind not in GITHUB_COMMENTS or type(comment_id) is not int or comment_id <= 0
                or (kind, comment_id) in seen or [kind, comment_id] in baseline
                or not isinstance(content, str) or not content.strip()):
            raise ReviewError('Publication IDs invalid, duplicated, or already present before this review.')
        seen.add((kind, comment_id))
        posted = read(GITHUB_COMMENTS[kind][1].format(comment_id))
        if (not isinstance(posted, dict) or posted.get('id') != comment_id or not github_belongs(kind, posted)
                or not same_text(posted.get('body'), content)):
            raise ReviewError('Publication could not be independently verified.')
        if kind == 'review_comment':
            # A top-level inline finding is anchored to its original commit. GitHub can move its
            # display position as the PR changes. A reply inherits its existing thread's anchor.
            if merged and not posted.get('in_reply_to_id') and posted.get('original_commit_id') != head:
                raise ReviewError('An inline finding on a merged PR must be anchored to the reviewed head.')
            holders.add(posted.get('pull_request_review_id'))
        if comment.get('kind') == 'summary' and kind in ('issue_comment', 'review'):
            if closed_at is not None and not summary_head_matches(
                    content, posted.get('created_at') or posted.get('submitted_at'), closed_at, head):
                raise ReviewError('A summary posted after PR closure must name the full reviewed head.')
            summarized = True
        verified.append({'commentType': kind, 'commentId': comment_id, 'kind': comment.get('kind'),
                         'contentSha256': hashlib.sha256(content.encode()).hexdigest()})
    if not summarized:
        # A summary recorded without its kind read back as posted and then failed here, which did not name kind.
        unkinded = sum(1 for comment in comments if 'kind' not in comment)
        raise ReviewError('Publication receipt must include a posted summary: an issue_comment or review entry with '
                          '"kind": "summary"' + (f'; entries without a kind: {unkinded}.' if unkinded else '.'))
    # A skipped wrapper stands in for the comment it holds, so that comment must be in the receipt and verified.
    # GitHub reports the wrapper's id as that comment's pull_request_review_id (seen on #905 replies and the #908
    # inline comment). Without this a lost inline comment passed verify on its empty wrapper alone (#910).
    if any(type(wrapper) is not int or wrapper not in holders for wrapper in wrappers):
        raise ReviewError('An empty review wrapper has no verified review comment of its own in the receipt.')
    return verified


def ado_verify(comments, read_thread, baseline, summary_threads, closed_at, head):
    verified, seen, summarized = [], set(), False
    for comment in comments:
        thread_id, comment_id = comment.get('threadId'), comment.get('commentId')
        if (type(thread_id) is not int or thread_id <= 0 or type(comment_id) is not int or comment_id <= 0
                or (thread_id, comment_id) in seen or [thread_id, comment_id] in baseline):
            raise ReviewError('Publication IDs invalid, duplicated, or already present before this review.')
        seen.add((thread_id, comment_id))
        thread = read_thread(thread_id)
        posted = next((c for c in thread.get('comments', []) if c.get('id') == comment_id), None)
        if (thread.get('id') != thread_id or thread.get('isDeleted') or posted is None
                or posted.get('isDeleted') or posted.get('content') != comment.get('content')
                or not isinstance(comment.get('content'), str) or not comment['content'].strip()):
            raise ReviewError('Publication could not be independently verified.')
        kind = comment.get('kind')
        if kind == 'summary':
            if not summary_head_matches(posted['content'], posted.get('publishedDate'), closed_at, head):
                raise ReviewError('A summary posted after PR closure must name the full reviewed head.')
            summarized = True
        elif kind == 'reply' and not summarized and summary_reply(thread, posted, summary_threads):
            # A reply in an earlier summary thread can count as this round's summary. An additional reply
            # can be a correction, so lacking the full head only disqualifies it as the summary candidate.
            summarized = summary_head_matches(posted['content'], posted.get('publishedDate'), closed_at, head)
        verified.append({'threadId': thread_id, 'commentId': comment_id, 'kind': kind,
                         'contentSha256': hashlib.sha256(posted['content'].encode()).hexdigest()})
    if not summarized:
        raise ReviewError('Publication receipt must include a posted summary.')
    return verified


def verify_would_post(text, pr_id, head, merge):
    # A shadow review's record of what it would have posted. Nothing is on the PR to read back, so this checks only
    # that the record names the prepared revision and that each comment is well formed, with exactly one summary.
    # A record over ARCHIVE_FILE_LIMIT would pass here and then be set aside by commit, so it is refused here.
    if len(text.encode()) > ARCHIVE_FILE_LIMIT:
        raise ReviewError('would_post.json is over 1 MiB, so the review archive would not keep it.')
    record = json.loads(text)
    if (not isinstance(record, dict) or str(record.get('prId')) != str(pr_id) or record.get('headSha') != head
            or record.get('mergeSha') != merge):
        raise ReviewError('would_post.json does not identify the prepared PR revision.')
    comments = record.get('comments')
    if not isinstance(comments, list) or not comments:
        raise ReviewError('would_post.json must list the comments the review would post.')

    def optional_id(value):
        return value is None or (type(value) is int and value > 0)

    checked = []
    for comment in comments:
        if (not isinstance(comment, dict) or comment.get('kind') not in ('summary', 'inline', 'reply')
                or not isinstance(comment.get('content'), str) or not comment['content'].strip()):
            raise ReviewError('would_post.json has a comment without a known kind or text.')
        kind, file_path = comment['kind'], comment.get('filePath')
        if kind == 'inline' and (not isinstance(file_path, str) or not file_path.strip()
                                 or not optional_id(comment.get('line'))):
            raise ReviewError('would_post.json has an inline comment without a file or a valid line.')
        if kind == 'reply' and not optional_id(comment.get('threadId')):
            raise ReviewError('would_post.json has a reply with an invalid thread id.')
        checked.append({'kind': kind, 'filePath': file_path if kind == 'inline' else None,
                        'line': comment.get('line') if kind == 'inline' else None,
                        'threadId': comment.get('threadId') if kind == 'reply' else None,
                        'contentSha256': hashlib.sha256(comment['content'].encode()).hexdigest()})
    if sum(comment['kind'] == 'summary' for comment in checked) != 1:
        raise ReviewError('would_post.json must hold exactly one summary.')
    return {'file': 'would_post.json', 'comments': checked}


def summary_reply(thread, posted, summary_threads):
    # A re-review of an already-summarized PR posts its summary as a reply in the earlier summary thread. Only
    # a thread an earlier verified round of this PR recorded as its summary counts, so a reply in any other
    # general thread the reviewer opened (a PR-level finding, say) is not taken for a summary. It must still be
    # a general (not inline) thread opened by the same author.
    opener = min(thread.get('comments', []), key=lambda c: c.get('id', 0), default={})
    author = (opener.get('author') or {}).get('id')
    return (thread.get('id') in summary_threads and not thread.get('threadContext')
            and opener.get('id') != posted.get('id')
            and author is not None and author == (posted.get('author') or {}).get('id'))


def slot_not_idle(reason):
    # Admission was refused before anything native was written, so the caller may release its own
    # claim and try another slot. Exit 3 plus this status line is the contract the runner checks.
    print(json.dumps({'status': 'slot-not-idle', 'reason': reason}))
    sys.exit(3)


def admit_baseline(verify):
    # An idle slot off the idle baseline (a commit to the store's main strands every idle slot behind it) is not
    # usable as is, and admission never repairs it. It is refused like a held slot, so an automatic run releases
    # its claim and tries the next slot instead of failing with the claim held until its lease lapses.
    try:
        verify()
    except ReviewError as failure:
        slot_not_idle(f'Native slot is not at the idle baseline: {failure}')


def adoptable(previous, args):
    # An interrupted preparation can leave an orphaned 'owned' marker whose claimToken belongs to a dead attempt
    # (e.g. the batch process was killed between claiming the slot and finishing the fetch). prepare then refuses
    # the slot ('unreleased reviewd owner') and cleanup refused it too ('Native claim changed'), so the slot stayed
    # blocked forever -- violating the slot-never-blocks invariant. A failed-attempt reset may reclaim it.
    orphan_owned = (previous is not None and previous.get('state') == 'owned'
                    and previous.get('claimToken') != args['claimToken'])
    # A 'released' marker means the slot is natively free already, so only the SQLite owner is stale: a preparation
    # failed before claiming (an older claim), or a cleanup released the marker and then died before releasing the
    # SQLite owner (this very claim; seen live after a batch restart, and every later reap refused it). A
    # failed-attempt reset or a reaper discard may adopt it.
    released = previous is not None and previous.get('state') == 'released'
    return bool((args.get('failedPreparation') and (previous is None or orphan_owned))
                or ((args.get('failedPreparation') or args.get('discard')) and released))


# How many earlier claims a slot's marker remembers. A cleanup is never delayed past this many admissions of one slot.
EARLIER_CLAIMS_KEPT = 64


def owned_marker(previous, claim, pr):
    # Every new owner's marker lists the slot's earlier claims, so a cleanup that read its claim before a reset and a
    # new admission can tell that claim is gone (see superseded).
    earlier = list((previous or {}).get('earlierClaims') or [])
    if previous and previous.get('claimToken') and previous.get('claimToken') != claim:
        earlier.append(previous['claimToken'])
    return {'claimToken': claim, 'pr': pr, 'state': 'owned', 'earlierClaims': earlier[-EARLIER_CLAIMS_KEPT:]}


def superseded(previous, args):
    # Two reapers can both read one lapsed claim. Once one resets the slot and a lane admits the next owner, the other's
    # forced cleanup would overwrite that owner's marker and discard its prepared slot; SQLite rejects the stale claim
    # only after that. Admission writes the marker under the slot lock this check runs under, so the check is exact.
    return (previous is not None and previous.get('claimToken') != args['claimToken']
            and args['claimToken'] in (previous.get('earlierClaims') or []))


def forced_overrides(previous, args, pr, prepared_pr):
    # A forced discard (the reaper, once a lease has been lapsed 30 minutes and no host agent is active) resets the
    # slot whatever the native records say: they disagree with ours only through bookkeeping bugs, and Kay9 wants
    # the slot back rather than a jam. Names each disagreement it overrides, for the batch log.
    found = []
    if previous is None:
        found.append('owner marker missing')
    elif previous.get('claimToken') != args['claimToken'] or previous.get('pr') != pr:
        found.append(f"owner marker held by claim {previous.get('claimToken')} for PR {previous.get('pr')}")
    elif previous.get('state') != 'owned':
        found.append(f"owner marker already {previous.get('state')}")
    if prepared_pr is not None and prepared_pr != pr:
        found.append(f'slot prepared for PR {prepared_pr}')
    return found


def inspect_prepared():
    manifest = json.loads(state.prepared_slot_path(pool.repo_key, slot).read_text())
    _, merge = live()
    if (manifest.get('schema') != 1 or manifest.get('repo') != repo
            or manifest.get('slot') != slot or manifest.get('pr') != pr
            or manifest.get('merge_sha') != merge):
        raise ReviewError('Prepared manifest does not match this PR/slot/revision.')
    head = run_git_read(source, ['rev-parse', 'HEAD']).stdout.strip()
    if head != merge:
        raise ReviewError('Source checkout moved from prepared merge.')
    return merge


SOURCE_DROP_SAMPLE = 50


def source_local_data(status, ignored):
    # Every path in the PR source checkout that a reset would delete: changed, untracked and git-ignored files.
    return sorted({path for _, path in status} | set(ignored))



SOURCE_SAVE_KEEP = 20


def legacy_run_pr(legacy):
    # The kit's own decoder decides a schema-2 run (one that says so, or carries a snapshot, even a missing, null or
    # malformed one): it names its PR only in its snapshot, as an integer (never a boolean). Only a schema-1 run is read
    # by its top-level `pr`, under the same rule. A record that names no valid PR never agrees.
    if 'snapshot' in legacy or legacy.get('schema_version', 1) != 1:
        return review_common._pool_run_pr_number(legacy)
    value = legacy.get('pr')
    return value if isinstance(value, int) and not isinstance(value, bool) else None


def save_source_checkout(pool, source, prefix, claim):
    # A forced reset overrides records that disagree with ours, so the checkout it wipes may be a newer preparation's,
    # holding work someone still wants. Before the reset, save it the way `git stash` does, without touching the
    # worktree or its index: a copy of the real index (so force-added and staged entries keep their tracked state) is
    # committed on HEAD as the staged state, then the worktree's changed and untracked files (ignored build output is
    # left out: it can be rebuilt) on top of that. The result goes under a ref in the shared source store, so
    # `git checkout <commit>` in any checkout of it gets the work back. Each slot keeps the newest SOURCE_SAVE_KEEP
    # saves, always including this one. Every Git write, objects included, runs under the shared store's lock and
    # writer journal. Returns None when the checkout holds nothing beyond HEAD.
    def git(*args, cwd=source, env=None, raw=False, stdin=None):
        # Every child is the kit's owned process, journaled as a shared-store mutation, so a crash leaves no Git
        # writing to the store behind the next lock holder.
        result = review_common.run_owned(['git', '-C', str(cwd), '-c', 'commit.gpgSign=false', *args], timeout=300,
                                         env=env or dict(os.environ), input_data=stdin, mutates=True)
        # The kit decodes output with surrogateescape; encoding it back the same way keeps a name that is not UTF-8.
        out = result.stdout if isinstance(result.stdout, bytes) else (result.stdout or '').encode('utf-8', 'surrogateescape')
        if result.returncode:
            raise subprocess.CalledProcessError(result.returncode, ['git', *args], out, result.stderr)
        return out if raw else out.decode('utf-8', 'surrogateescape').strip()

    with pool.store_lock(phase='reviewd-forced-save'), pool.shared_writer(phase='reviewd-forced-save'):
        head = git('rev-parse', '--verify', 'HEAD^{commit}')
        head_tree = git('rev-parse', head + '^{tree}')
        real_index = Path(git('rev-parse', '--path-format=absolute', '--git-path', 'index'))
        message = f'reviewd: source checkout saved before a forced reset (claim {claim})'
        notes = {}
        with tempfile.TemporaryDirectory() as scratch:
            env = {**os.environ, 'GIT_INDEX_FILE': str(Path(scratch) / 'index'),
                   'GIT_AUTHOR_NAME': 'reviewd', 'GIT_AUTHOR_EMAIL': 'reviewd@localhost',
                   'GIT_COMMITTER_NAME': 'reviewd', 'GIT_COMMITTER_EMAIL': 'reviewd@localhost'}
            staged_tree, unmerged = None, []
            if real_index.is_file():
                shutil.copyfile(real_index, env['GIT_INDEX_FILE'])
                unmerged = sorted({line.split(b'\t', 1)[1] for line in git('ls-files', '-u', '-z', env=env,
                                                                           raw=True).split(b'\0') if b'\t' in line})
                if unmerged:
                    # An unmerged entry has no tree: only those entries leave the staged state (their worktree files
                    # are still saved below, and every other staged or force-added entry keeps its place).
                    git('update-index', '--force-remove', '-z', '--stdin', env=env, stdin=b'\0'.join(unmerged) + b'\0')
                    notes['stagedNotSaved'] = f'unmerged entries: {len(unmerged)}'
                staged_tree = git('write-tree', env=env)
            if staged_tree is None:
                git('read-tree', head, env=env)
                staged_tree = head_tree
            # An assume-unchanged entry would hide its worktree edits from `add`; skip-worktree entries stay (their
            # files may be absent on purpose, and must not be saved as deleted).
            hidden = [line[2:] for line in git('ls-files', '-z', '-v', env=env, raw=True).split(b'\0')
                      if line[:1].islower()]
            if hidden:
                git('update-index', '--no-assume-unchanged', '-z', '--stdin', env=env, stdin=b'\0'.join(hidden) + b'\0')
            # A nested repository cannot be saved by the parent (at best a gitlink, and an unborn one fails `add`), so
            # it is left out and named.
            nested = [name[:-1] for name in git('ls-files', '-z', '-o', '--exclude-standard', env=env,
                                                 raw=True).split(b'\0') if name.endswith(b'/')]
            pathspec = b'\0'.join([b'.'] + [b':(exclude,literal)' + name for name in nested]) + b'\0'
            git('add', '-A', '--pathspec-from-file=-', '--pathspec-file-nul', env=env, stdin=pathspec)
            # A repository that replaced a conflicted path is named too, even where an ignore rule hides it from
            # `ls-files` (an ignored path cannot be excluded by pathspec, and `add -A` skips it anyway).
            nested += [name for name in unmerged if name not in nested
                       and not os.path.islink(os.path.join(os.fsencode(source), name))  # a link is saved as a link
                       and os.path.isdir(os.path.join(os.fsencode(source), name))
                       and os.path.lexists(os.path.join(os.fsencode(source), name, b'.git'))]
            if unmerged:
                # A conflicted path that an ignore rule matches is no longer tracked in the temporary index, so `add -A`
                # skips it: add its worktree file by name. Only a file or a link: a directory that replaced it is left
                # to `add -A` and the ignore rules (a repository there is named as nested above).
                def file_or_link(name):
                    try:
                        mode = os.lstat(os.path.join(os.fsencode(source), name)).st_mode
                    except OSError:
                        return False
                    return stat.S_ISREG(mode) or stat.S_ISLNK(mode)
                present = [name for name in unmerged if file_or_link(name)]
                if present:
                    git('add', '-f', '--pathspec-from-file=-', '--pathspec-file-nul', env=env,
                        stdin=b'\0'.join(b':(literal)' + name for name in present) + b'\0')
            tree = git('write-tree', env=env)
            if staged_tree == head_tree and tree == head_tree and not nested and not notes:
                return None
            base = head
            if staged_tree != head_tree:
                base = git('commit-tree', staged_tree, '-p', head, '-m', message + ' [staged]', env=env)
            commit = git('commit-tree', tree, '-p', base, '-m', message, env=env)
        # Paths are counted as bytes: a name that is not UTF-8 must not stop the save. A nested repository already
        # added to the index is saved as a gitlink only, which cannot bring its files back, so it is named as unsaved.
        fields = git('diff-tree', '-r', '-z', '--no-renames', head, commit, raw=True).split(b'\0')
        files = sum(1 for name in fields[1::2] if name)
        nested = nested + [name for meta, name in zip(fields[0::2], fields[1::2])
                           if name and meta.split(b' ')[1:2] == [b'160000'] and name not in nested]
        ref = f"{prefix}/{re.sub(r'[^A-Za-z0-9._-]', '_', claim)}"
        store = Path(pool.store).resolve()
        common = Path(git('rev-parse', '--path-format=absolute', '--git-common-dir')).resolve()
        if common == store:
            git('update-ref', ref, commit)
        else:
            # A checkout that is not of the shared store (a foreign one the reset will repair away) holds the only copy
            # of the objects: bring them into the store before the ref names them.
            transfer = f'refs/reviewd/transfer/{ref.rsplit("/", 1)[-1]}'
            git('update-ref', transfer, commit)
            try:
                git('fetch', '--no-tags', '--quiet', str(source), f'+{transfer}:{ref}', cwd=store)
            finally:
                try:
                    git('update-ref', '-d', transfer)
                except Exception:
                    pass
        saved = {'ref': ref, 'commit': commit, 'files': files, **notes}
        if nested:
            saved['unsavedNested'] = {'count': len(nested), 'paths': [
                json_safe_path(name.decode('utf-8', 'surrogateescape')) for name in sorted(nested)[:SOURCE_DROP_SAMPLE]]}
        try:
            others = [name for name in git('for-each-ref', '--sort=-committerdate', '--format=%(refname)', prefix + '/',
                                           cwd=store).splitlines() if name != ref]
            for old in others[SOURCE_SAVE_KEEP - 1:]:
                git('update-ref', '-d', old, cwd=store)
        except Exception as error:
            saved['pruneError'] = short_error(error)
    return saved


def short_error(error):
    detail = (getattr(error, 'stderr', None) or str(error))
    detail = (detail.decode('utf-8', 'replace') if isinstance(detail, bytes) else detail).strip().splitlines()
    return f"{type(error).__name__}: {detail[-1] if detail else ''}"[:300]


def cleanup_source_decision(left, review_committed):
    # Nothing inside the source checkout is ever preserved: it is a checkout of the PR, not the review's record. Before
    # a review is committed, local data there may still be wanted, so cleanup refuses and keeps the slot. Once the
    # review is committed (posted, verified, archived), what is left there is the reviewer's scratch, most often build
    # output: refusing then only fails a finished run and holds its slot until the lapsed-owner reaper wipes it anyway.
    # The reset goes ahead, and the result names what it dropped.
    if not left:
        return None
    if not review_committed:
        raise ReviewError('Source checkout has local data; no automatic destructive cleanup allowed.')
    return {'count': len(left), 'paths': [json_safe_path(path) for path in left[:SOURCE_DROP_SAMPLE]]}


def json_safe_path(path):
    # Git output is decoded with surrogateescape, so a file name with a byte that is not UTF-8 arrives holding a lone
    # surrogate. json.dumps writes that as a \udcXX escape, which .NET reads but cannot serialize again: the receipt
    # save after the native release would throw and roll the release back. Name such a byte as \xXX instead, and
    # double a real backslash first so the escaped name still maps back to exactly one file.
    return path.replace('\\', '\\\\').encode('utf-8', 'surrogateescape').decode('utf-8', 'backslashreplace')


def clear_stale_index_locks():
    # A canceled agent command can kill Git mid-refresh (a `git status` did) and leave index.lock behind. Git then
    # refuses every later commit or reset in this slot, so the slot never frees. Call only while this attempt owns
    # the slot. Remove only the slot's own per-worktree locks, and only while no process works inside the slot.
    import time
    inside = os.path.realpath(outer) + os.sep
    for entry in Path('/proc').iterdir():
        try:
            if entry.name.isdigit() and (os.readlink(entry / 'cwd') + os.sep).startswith(inside):
                return
        except OSError:
            continue
    for checkout in (outer, source):
        if not (checkout / '.git').exists():
            continue
        lock = Path(run_git_read(checkout, ['rev-parse', '--path-format=absolute', '--git-path', 'index.lock']).stdout.strip())
        try:
            age = time.time() - lock.stat().st_mtime
        except FileNotFoundError:
            continue
        if age >= 60:
            lock.unlink()
            print(f'Removed stale {lock} ({int(age)}s old; no process in the slot).', file=sys.stderr)


def expected_review_branch():
    # The branch that retains this head's review. None means the usual review/<repo>-<pr>, or the branch the slot
    # is already on. Use review/<repo>-<pr>-<head8> instead when review/<repo>-<pr> is taken:
    # - an earlier review of this PR, in any slot, left it in the shared review repository. A detached slot refuses
    #   to switch to or overwrite it.
    # - the store remote has it on history this slot does not share, so the push would be refused. The retired
    #   CodeReviewDaemon left these on older store history (MCQdbDEV #11267).
    # The earlier record is left as it is: nothing is merged into it or force-pushed over it.
    from review_common import read_parent_remote_ref
    branch = f'review/{repo_slug(repo)}-{pr}'
    if not run_git_read(outer, ['symbolic-ref', '-q', 'HEAD'], check=False).returncode:
        return None
    if run_git_read(outer, ['rev-parse', '-q', '--verify', 'refs/heads/' + branch], check=False).returncode:
        tip = read_parent_remote_ref(outer, 'refs/heads/' + branch)
        if tip is None or not run_git_read(outer, ['merge-base', '--is-ancestor', tip, 'HEAD'], check=False).returncode:
            return None
    return f"{branch}-{args['head'][:8]}"


# The archive records what the review did and found, which the reviewer writes as text (Kay9). A binary file, or a
# text file over ARCHIVE_FILE_LIMIT, is data it pulled in: GitHub refuses any file over 100 MB, so one 174 MB dump
# failed the push and parked the whole archive (Polymer #5807049). A link or special file fails review_commit outright
# (ideas-exp #5804611). No file is kept over the limit: the prepared context is written in small pieces
# (context_files), and a receipt over it is kept as several receipts (receipt_files; the largest seen is 74 KB).
ARCHIVE_FILE_LIMIT = 1024 * 1024
# Each prepared-context file stays small enough for a model to read whole. One context of 347 MB (viva-skills
# #5797647) was kept as a single file and blocked its archive push.
CONTEXT_PIECE_LIMIT = 64 * 1024
# A text too big for one piece is cut into parts this long. Escaped as JSON a character takes at most 12 bytes, so a
# part always fits a piece.
CONTEXT_TEXT_PART = 4000


def render_json(value, indent=''):
    # Pretty JSON that keeps short lists and objects on one line: easy to read, and no line per number.
    flat = json.dumps(value, sort_keys=True)
    if len(flat) <= 120 or not isinstance(value, (dict, list)) or not value:
        return flat
    inner = indent + ' '
    rows = ([f'{inner}{json.dumps(key)}: {render_json(item, inner)}' for key, item in sorted(value.items())]
            if isinstance(value, dict) else [inner + render_json(item, inner) for item in value])
    opening, closing = ('{', '}') if isinstance(value, dict) else ('[', ']')
    return opening + '\n' + ',\n'.join(rows) + '\n' + indent + closing


def split_part(stem, name, value, files):
    # Moves a list, object or text into <stem>.<name>-<n>.json pieces within CONTEXT_PIECE_LIMIT and returns what
    # stays in its place. An item too big for one piece is split the same way, so nothing is left out.
    text = isinstance(value, str)
    if text:
        value = [value[start:start + CONTEXT_TEXT_PART] for start in range(0, len(value), CONTEXT_TEXT_PART)]
    items = list(value.items()) if isinstance(value, dict) else list(enumerate(value))
    chunks, current, used = [], [], 0
    for key, item in items:
        row = (f'  {json.dumps(key)}: ' if isinstance(value, dict) else '  ') + render_json(item, '  ')
        if len(row) > CONTEXT_PIECE_LIMIT - 1024:
            item = split_part(stem, f'{name}.{key}', item, files)
            row = (f'  {json.dumps(key)}: ' if isinstance(value, dict) else '  ') + render_json(item, '  ')
        if current and used + len(row) + 2 > CONTEXT_PIECE_LIMIT - 1024:
            chunks.append(current)
            current, used = [], 0
        current.append((key, item))
        used += len(row) + 2
    chunks.append(current)
    # Two keys can read the same once made safe for a file name; the later one takes a suffix.
    label = re.sub(r'[^A-Za-z0-9_.]', '_', name)[:80]
    while f'{stem}.{label}-1.json' in files:
        label += '_'
    names = [f'{stem}.{label}-{number}.json' for number in range(1, len(chunks) + 1)]
    for number, (piece, chunk) in enumerate(zip(names, chunks), 1):
        body = dict(chunk) if isinstance(value, dict) else [item for _, item in chunk]
        header = {'part_of': f'{stem}.json', 'piece': f'{number} of {len(chunks)}'}
        files[piece] = render_json({**header, name: body}) + '\n'
    if text:
        return {'split_into': names, 'count': len(items),
                'note': "Text too large for one file; join the pieces' parts in order."}
    return {'split_into': names, 'count': len(items), 'note': 'Too large for one file; read the pieces.'}


def context_files(report, stem):
    # The prepared report as <stem>.json, with its largest parts moved into pieces until every file is within
    # CONTEXT_PIECE_LIMIT. Returns {file name: text}.
    report, files = dict(report), {}
    # + 1: the file ends with a newline.
    while len(render_json(report)) + 1 > CONTEXT_PIECE_LIMIT:
        parts = [key for key, value in report.items()
                 if (isinstance(value, (dict, list)) and value
                     or isinstance(value, str) and len(value) > CONTEXT_TEXT_PART)
                 and not (isinstance(value, dict) and 'split_into' in value)]
        if not parts:
            break
        largest = max(parts, key=lambda key: len(render_json(report[key])))
        report[largest] = split_part(stem, largest, report[largest], files)
    files[f'{stem}.json'] = render_json(report) + '\n'
    if any(len(text.encode()) > ARCHIVE_FILE_LIMIT for text in files.values()):
        raise ReviewError('Prepared context could not be written in files under 1 MiB.')
    return files


def write_prepared_context(folder, report):
    # Line history and earlier PRs go apart, for the review's history specialist only; the commit leaves them out.
    report = dict(report)
    if 'history' not in report:
        # An older kit keeps line history inline, and the archive would keep it with the context.
        raise ReviewError('The review-setup kit is older than this runner: its report has no history part. '
                          'Install the kit that ships with this runner.')
    pieces = context_files(report.pop('history'), 'setup-history')
    report['history'] = {'file': 'setup-history.json',
                         'note': 'Who last changed the lines this PR changes, and in which earlier PRs. '
                                 'For the history specialist only; not archived.'}
    pieces.update(context_files(report, 'setup-context'))
    # setup-context.json goes last: inspect-prepared finds it only once every file it names is written. Plain \n line
    # ends keep each file the size it was measured at.
    for name in sorted(pieces, key=lambda name: name == 'setup-context.json'):
        with (folder / name).open('x', encoding='utf-8', newline='\n') as stream:
            stream.write(pieces[name])
    return folder / 'setup-context.json'


def receipt_files(receipt, stem='publication_receipts', linked=True):
    # A receipt over ARCHIVE_FILE_LIMIT as receipts within CONTEXT_PIECE_LIMIT, each naming the PR revision and
    # holding some of the comments. Returns {file name: text}. The judge reads every publication_receipts*.json on
    # its own; verify reads publication_receipts.json back (read_receipt), which needs the others listed under
    # continued_in (linked). An earlier round's recovered receipt is never verified, so its pieces stand alone and a
    # long list of long names cannot push the first one over the limit.
    head = {key: value for key, value in receipt.items() if key != 'comments'}
    budget = CONTEXT_PIECE_LIMIT - 1024 - len(render_json(head))
    chunks, used = [[]], 0
    for comment in receipt['comments']:
        # Each comment is a row of the comments list: two spaces of indent before it and a comma and newline after.
        size = len(render_json(comment, '  ')) + 4
        if chunks[-1] and used + size > budget:
            chunks.append([])
            used = 0
        chunks[-1].append(comment)
        used += size
    names = [f'{stem}.json'] + [f'{stem}-{n}.json' for n in range(2, len(chunks) + 1)]
    files = {name: {**head, 'comments': chunk} for name, chunk in zip(names, chunks)}
    if linked:
        files[names[0]]['continued_in'] = names[1:]
    return {name: render_json(value) + '\n' for name, value in files.items()}


def receipt_part(name, text, github):
    # One receipt file: an object with a comments list, or a refusal that names the file and the schema to write. A
    # file of another shape stopped verify with a Python traceback, or (SandboxedOstoolsMcpServer #436 wrote review,
    # summary, summary_reply and inline_comments) as having no posted summary; neither said what to fix.
    try:
        part = json.loads(text)
    except ValueError:
        raise ReviewError(f'{name} is not JSON. Write it as {receipt_schema(github)}.') from None
    if not isinstance(part, dict) or not isinstance(part.get('comments'), list):
        found = (f'it has {", ".join(sorted(part)) or "no keys"}' if isinstance(part, dict)
                 else 'it is not a JSON object')
        raise ReviewError(f'{name} has no comments list ({found}). '
                          f'Write it as {receipt_schema(github)}, one flat entry per comment this run posted.')
    return part


def read_receipt(read, github, revision):
    # The receipt that read(name) returns the text of, with the comments of any receipts it continues in after its own.
    # Each file is checked for its shape before anything is taken from it, and read with revision in place of its own.
    def part(name):
        return {**receipt_part(name, read(name), github), **revision}

    receipt = part('publication_receipts.json')
    # Only an absent field means no other files. The judge drops a receipt whose continued_in is present but not a list
    # (JudgeSandbox primary_receipt_names), so passing a null here would archive a receipt without its comment ids.
    continued = receipt.pop('continued_in', [])
    if not isinstance(continued, list):
        raise ReviewError('publication_receipts.json has a continued_in that is not a list. Leave it out, or list the '
                          'publication_receipts-<n>.json files the receipt continues in.')
    for name in continued:
        if not re.fullmatch(r'publication_receipts-\d+\.json', str(name)):
            raise ReviewError('Publication receipt continues in an unexpected file.')
        more = part(name)
        if ({key: value for key, value in more.items() if key != 'comments'}
                != {key: value for key, value in receipt.items() if key != 'comments'}):
            raise ReviewError('Publication receipt continues in a receipt for another revision.')
        receipt['comments'] = receipt['comments'] + more['comments']
    return receipt


def stamp_receipt(read, pr_id, head, merge, github):
    # The receipt read_receipt(read) returns, with this run's prepared revision in place of the one the review copied
    # into each file. The review writes the receipt but the runner owns its revision: a long-lived conversation copied
    # an earlier round's mergeSha into it (AWB#188, #1006), and verify refused the posted review on every retry. Nothing
    # is written, so the archive keeps the review's text. The comments are what tie a receipt to this round: verify
    # reads each back from the PR and refuses one in this round's baseline, so an earlier round's receipt still fails.
    return read_receipt(read, github, {'prId': str(pr_id), 'headSha': head, 'mergeSha': merge})


# The entry keys verify reads on GitHub, each with the GitHub field name a publisher has written in its place. The
# receipts of LmDotnetTools #1055 (rounds 2 and 3) recorded type, id and body, and verify refused the posted review on
# every requeue until the slot's lease lapsed and the whole review ran, and posted, again.
RECEIPT_ALIASES = {'commentType': 'type', 'commentId': 'id', 'content': 'body'}


def receipt_schema(github):
    ids = '"commentType": "issue_comment|review|review_comment", ' if github else '"threadId": <int>, '
    return ('{"prId", "headSha", "mergeSha", "comments": [{' + ids
            + '"commentId": <int>, "kind": "summary|inline|reply", "content": "<exact posted text>"}]}')


def receipt_entry(comment, github):
    # One receipt entry with the keys verify reads. On GitHub an alias stands for a key the entry lacks. It is renamed,
    # never derived: content is the recorded body, which verify still compares with GitHub's read-back.
    if not github or not isinstance(comment, dict):
        return comment
    entry = dict(comment)
    for key, alias in RECEIPT_ALIASES.items():
        if key not in entry and alias in entry:
            entry[key] = entry.pop(alias)
    return entry


def receipt_comments(receipt, github):
    # The comments of a receipt read_receipt returned, each with the keys verify reads, or a refusal that says what to
    # fix. An entry without those keys failed as invalid IDs, and a type that was an object as a Python traceback.
    comments = [receipt_entry(comment, github) for comment in receipt['comments']]
    if not comments:
        raise ReviewError('Publication receipt must include a posted summary.')
    keys = ('commentType' if github else 'threadId', 'commentId', 'content')
    for number, comment in enumerate(comments, 1):
        missing = [key for key in keys if not isinstance(comment, dict) or key not in comment]
        mistyped = github and not missing and not isinstance(comment['commentType'], str)
        problem = (f'has no {", ".join(missing)}' if missing
                   else 'has a commentType that is not a string' if mistyped else None)
        if problem:
            raise ReviewError(f'publication_receipts.json comment {number} {problem}. '
                              f'Write each entry as in {receipt_schema(github)}.')
    return comments


def recorded_summary_correction(comments, path, head):
    # The publisher saves the intended edit before PATCH. Readback decides whether it landed even if
    # the original receipt was never updated. A rejected edit cannot verify as the previous approval.
    if not path.exists():
        return None
    change = json.loads(path.read_text())
    if not isinstance(change, dict) or str(change.get('prId')) != str(pr) or change.get('headSha') != head:
        raise ReviewError('Publication summary correction does not identify the prepared PR revision.')
    old, intended = change.get('oldContent'), change.get('content')
    if (not isinstance(old, str) or not isinstance(intended, str)
            or not intended.strip() or same_text(old, intended)):
        raise ReviewError('Publication summary correction must record its old and intended content.')
    keys = ('commentType', 'commentId') if github else ('threadId', 'commentId')
    matches = [c for c in comments if c.get('kind') == 'summary'
               and all(key in change and c.get(key) == change[key] for key in keys)]
    if len(matches) != 1 or not any(same_text(matches[0].get('content'), body) for body in (old, intended)):
        raise ReviewError('Publication summary correction does not match this review summary.')
    return matches[0], {**matches[0], 'content': intended}


def publication_comments(folder, head, merge, *, materialize=False):
    parts = {}

    def read(name):
        text = safe_path(folder, name).read_text()
        if materialize:
            parts[name] = text
        return text

    comments = receipt_comments(stamp_receipt(read, pr, head, merge, github), github)
    correction = recorded_summary_correction(comments, safe_path(folder, 'publication-summary-correction.json'), head)
    if correction is None:
        return comments
    old, intended = correction
    if materialize and old != intended:
        # The runner verified the intended edit before committing. Preserve it in the canonical
        # receipt even if the publisher was interrupted. Leave every other receipt field intact.
        for name, text in parts.items():
            part = json.loads(text)
            entries = [receipt_entry(comment, github) for comment in part['comments']]
            if old in entries:
                part['comments'][entries.index(old)] = intended
                replace_file(folder, name, json.dumps(part) + '\n')
                break
    return [intended if comment is old else comment for comment in comments]


def merged_follow_up(folder, head):
    # Do not let missing or malformed model-written evidence prevent the verified review from releasing.
    try:
        with safe_path(folder, 'merged-follow-up.json').open() as stream:
            result = json.loads(stream.read(4096))
    except FileNotFoundError:
        return {'status': 'unrecorded'}
    except (OSError, ValueError, ReviewError):
        return {'status': 'invalid'}
    if not isinstance(result, dict) or result.get('marker') != f'Reviewd source: PR #{pr}, reviewed head {head}':
        return {'status': 'invalid'}
    status = result.get('status')
    if status in ('not-needed', 'pending', 'denied', 'deferred', 'failed'):
        return {'status': status}
    identifier = result.get('issueId')
    if status in ('created', 'reused') and type(identifier) is int and identifier > 0:
        return {'status': status, 'issueId': identifier}
    return {'status': 'invalid'}


def replace_file(folder, name, text):
    # Replaces folder/name whole with text. The staging file is created new in the folder, never opened by a name that
    # may already hold a file or a link, so nothing outside the folder is written through. Its short fixed prefix fits
    # beside any name that fits (a recovered receipt's can be 245 bytes); keep_receipts_under_limit sweeps it up.
    handle, staging = tempfile.mkstemp(dir=folder, prefix=STAGING_PREFIX, suffix='.part')
    try:
        with os.fdopen(handle, 'w', encoding='utf-8', newline='\n') as stream:
            stream.write(text)
        os.replace(staging, Path(folder) / name)
    finally:
        Path(staging).unlink(missing_ok=True)


STAGING_PREFIX = '.rcpt-'


def keep_receipts_under_limit(folder):
    # A receipt over the limit is kept as several, before set_aside_unarchivable would move it out: when the push
    # fails, the attempt resumes by verifying it again. Each file is replaced whole, the first one last. An earlier
    # round's receipts the review recovered (publication_receipts-<head>-recovered.json) are split the same way, so
    # the judge still counts those comments as ours; one that is not a receipt is left to be set aside. A commit
    # stopped hard can leave a staging file, which is no part of the review, so it goes first. Returns
    # [(receipt name, files kept as)].
    for leftover in folder.glob(f'{STAGING_PREFIX}*.part'):
        # CPython mkstemp adds eight lowercase letters, digits or underscores to the prefix.
        if not re.fullmatch(rf'{re.escape(STAGING_PREFIX)}[a-z0-9_]{{8}}[.]part', leftover.name):
            continue
        if not leftover.is_dir() or leftover.is_symlink():
            leftover.unlink()
    kept = []
    for receipt in [folder / 'publication_receipts.json'] + sorted(folder.glob('publication_receipts-*-recovered.json')):
        if not receipt.is_file() or receipt.is_symlink() or receipt.stat().st_size <= ARCHIVE_FILE_LIMIT:
            continue
        try:
            parts = receipt_files(json.loads(receipt.read_text()), receipt.stem,
                                  linked=receipt.name == 'publication_receipts.json')
        except (ValueError, TypeError, KeyError, AttributeError):
            if receipt.name == 'publication_receipts.json':
                raise
            continue
        for name in sorted(parts, key=lambda name: name == receipt.name):
            replace_file(folder, name, parts[name])
        kept.append((receipt.name, len(parts)))
    return kept


def fitting_name(name, ending, key):
    # One file name holds at most 255 bytes, and a deep path flattened into one, or a long name with an ending added,
    # can need more: the move or the note then failed every commit. Keeps name + ending while it leaves room for a
    # collision suffix; otherwise a short hash of key (the relative path), the end of name, and ending.
    if len(os.fsencode(name + ending)) <= 240:
        return name + ending
    return f'{hashlib.sha256(os.fsencode(key)).hexdigest()[:16]}-{name[-50:]}{ending}'


def note_name(name, tag, key, number):
    # The names an omission note may take, by number: x.omitted.json, then x.1.omitted.json and on. A note never goes
    # over another entry, so it takes the first the folder does not hold.
    return fitting_name(name, f'{tag}.{number}.omitted.json' if number else f'{tag}.omitted.json', key)


def read_note(path):
    # The note at path as set_aside_unarchivable writes one: a plain file, not a link, holding one JSON object.
    # Anything else at a note's name is not a note.
    try:
        if path.is_symlink() or not path.is_file() or path.stat().st_size > ARCHIVE_FILE_LIMIT:
            return None
        note = json.loads(path.read_bytes())
    except (OSError, ValueError):
        return None
    return note if isinstance(note, dict) else None


def find_note(directory, name, relative):
    # The note an earlier commit try left for relative, or None. The same commit may have gone on to set aside what
    # held an earlier name, so a gap does not end the search: every number in the folder's note names is looked at.
    try:
        entries = set(os.listdir(directory))
    except OSError:
        return None
    numbers = {0} | {int(found[1]) for found in map(re.compile(r'\.(\d+)\.omitted\.json$').search, entries) if found}
    for number in sorted(numbers):
        candidate = note_name(name, '', relative, number)
        note = read_note(directory / candidate) if candidate in entries else None
        if note is not None and note.get('omitted') == relative:
            return directory / candidate


def set_aside(path, folder, quarantine):
    # Moves one path out of the review folder, never over an earlier one, and returns where it went.
    relative = path.relative_to(folder).as_posix()
    flat, suffix = fitting_name(relative.replace('/', '__'), '', relative), 0
    target = quarantine / flat
    while target.exists() or target.is_symlink():
        suffix += 1
        target = quarantine / f'{flat}.{suffix}'
    target.parent.mkdir(parents=True, exist_ok=True)

    def copy_data(source, destination):
        # When the quarantine is on another disk, the move copies. A pipe or socket holds no data and cannot be copied,
        # which failed every commit of its review (Experimentation #6016739), so the copy leaves it out. A file it
        # cannot even look at still fails the move, before anything is removed.
        import stat
        if stat.S_ISREG(os.lstat(source).st_mode):
            shutil.copy2(source, destination)

    shutil.move(str(path), str(target), copy_function=copy_data)
    return target


def source_copies(folder, source, head):
    # The files in folder that are exact copies of a file the source repository keeps, as ({relative path: blob id},
    # [the commits that keep them]). A reviewer copies the base or head tree to build or test it, and that copy is not
    # what the review wrote. It also made the archive push too big: the gateway's egress proxy refuses a request body
    # over 10 MiB, so VGui #6087531 (202 of its 204 MiB were copies) and four ideas-exp reviews failed every push. The
    # bytes on disk are hashed as they are, so a copy a checkout changed (line endings) is no exact copy and stays.
    # Only a blob in the tree of the reviewed head, or of the target tip the prepared merge took (its first parent),
    # counts: the target's history keeps the tip, and the provider keeps the PR's pushed heads, though nothing here
    # pins one (a head force-pushed away lasts only as long as the provider keeps it). The merge itself, a save ref or
    # a loose object may be pruned, and the copy would then be gone for good.
    names = []
    for current, dirs, files in os.walk(folder):
        dirs[:] = [d for d in dirs if not (Path(current) / d).is_symlink()]
        # A copy in a folder the commit cannot write stays, as it did before: its move would not get through
        # (Blackstone #6080174, a test's read-only tree).
        if not os.access(current, os.W_OK | os.X_OK):
            continue
        for name in files:
            path = Path(current) / name
            relative = path.relative_to(folder).as_posix()
            # Git reads one path a line, and set_aside_unarchivable notes a name the kit refuses by itself, and
            # .gitattributes by its own rule. The commit's own notes and lists are never copies. An empty file costs
            # the push nothing.
            if (any(c == '\\' or ord(c) < 32 for c in relative) or name == '.gitattributes'
                    or name.endswith('.omitted.json') or path.is_symlink() or not path.is_file()):
                continue
            if path.stat().st_size:
                names.append(relative)
    if not names:
        return {}, []
    # Only the source repository itself is asked. When the source is not one, git would otherwise look up into the
    # review repository, and take a file an earlier round archived for a copy of the source.
    env = {**os.environ, 'GIT_CEILING_DIRECTORIES': str(Path(source).resolve().parent)}

    def git(*args, lines=(), check=True):
        stdin = b''.join(os.fsencode(line) + b'\n' for line in lines)
        return subprocess.run(['git', '-C', str(source), *args], input=stdin, capture_output=True, check=check, env=env)

    git('rev-parse', '--verify', 'HEAD')  # fails when the source is no repository
    commits = []
    for revision in ('HEAD^1', head):
        found = git('rev-parse', '--verify', '--quiet', f'{revision}^{{commit}}', check=False)
        if found.returncode == 0 and found.stdout.decode().strip() not in commits:
            commits.append(found.stdout.decode().strip())
    kept = set()
    for commit in commits:
        for entry in git('ls-tree', '-r', '-z', commit).stdout.split(b'\0'):
            mode_type_id = entry.split(b'\t', 1)[0].split()
            if len(mode_type_id) == 3 and mode_type_id[1] == b'blob':
                kept.add(mode_type_id[2].decode())
    if not kept:
        return {}, commits
    blobs = git('hash-object', '--no-filters', '--stdin-paths',
                lines=[os.path.abspath(folder / n) for n in names]).stdout.decode().splitlines()
    if len(names) != len(blobs):
        raise ValueError('git answered for a different number of files')
    return {name: blob for name, blob in zip(names, blobs) if blob in kept}, commits


# The exact copies of the source a commit sets aside, named in a list at the top of the review folder rather than a note
# each: VGagent #6072279 held 114k copies, and a note each made a 16 MB pack, past the same 10 MiB limit (the list packs
# to 4 MB). Like every archived file each list file stays under ARCHIVE_FILE_LIMIT: source-copies.omitted.json, then
# source-copies-2.omitted.json and on.
SOURCE_COPIES = re.compile(r'source-copies(-\d+)?\.omitted\.json')


def list_source_copies(folder, copies, commits):
    # Adds to the list each (path, blob) entry it does not name yet, before any copy moves: the copies ({relative path:
    # blob}) the source commits keep, and the entries of an earlier list the archive sets aside (binary, UTF-16 say,
    # or over the limit), which would otherwise leave with it. Each addition goes in a new file and a list file is
    # never rewritten, so a commit stopped at any point keeps every entry an earlier try wrote. One path can be named
    # twice, with different blobs (a copy written where an earlier round's was), so no file names a path twice, and an
    # earlier list's entries stay under its own commits: an entry counts as listed only under the same commits, as
    # those are what locate its blob. A list name something else holds (a file or folder of the review's) stays as it
    # is; the list takes the next free one. Returns the names written.
    listed, groups, taken = {}, {tuple(commits): set(copies.items())}, set()
    for path in sorted(folder.iterdir()):
        if not SOURCE_COPIES.fullmatch(path.name):
            continue
        taken.add(path.name)
        try:
            # Read whole at any size up to LIST_READ_LIMIT: an earlier list over ARCHIVE_FILE_LIMIT leaves too.
            data = (path.read_bytes() if path.is_file() and not path.is_symlink()
                    and path.stat().st_size <= LIST_READ_LIMIT else b'')
            note = json.loads(data) if data else None
        except ValueError:
            # Not a list. A list that cannot be read stops the commit instead (OSError): skipped, it would leave with
            # its entries.
            continue
        if not (isinstance(note, dict) and note.get('kind') == 'source-copies' and isinstance(note.get('files'), dict)):
            continue
        entries = {(name, blob) for name, blob in note['files'].items() if isinstance(blob, str)}
        earlier = note.get('commits')
        key = tuple(earlier) if isinstance(earlier, list) and all(isinstance(c, str) for c in earlier) else ()
        # The same test set_aside_unarchivable applies: what it keeps lists its entries; what it sets aside, a new
        # file lists again.
        if b'\0' not in data[:8000] and len(data) <= ARCHIVE_FILE_LIMIT:
            listed.setdefault(key, set()).update(entries)
        else:
            groups.setdefault(key, set()).update(entries)
    pieces = []
    for key, entries in groups.items():
        head = {'kind': 'source-copies', 'commits': list(key),
                'reason': 'Exact copies of files these source commits keep, by path in this folder; git cat-file -p '
                          '<blob> in a clone holding them gives one back.'}
        room, piece, used = ARCHIVE_FILE_LIMIT - 1024 - len(json.dumps(head)), {}, 0
        for path, blob in sorted(entries - listed.get(key, set())):
            size = len(json.dumps({path: blob})) + 4
            if piece and (used + size > room or path in piece):
                pieces.append((head, piece))
                piece, used = {}, 0
            piece[path] = blob
            used += size
        if piece:
            pieces.append((head, piece))
    written, number = [], 1
    for head, piece in pieces:
        while (name := 'source-copies.omitted.json' if number == 1 else f'source-copies-{number}.omitted.json') in taken:
            number += 1
        replace_file(folder, name, json.dumps({**head, 'files': piece}, indent=1) + '\n')
        taken.add(name)
        written.append(name)
    return written


# The most list_source_copies reads of one list. It writes each under ARCHIVE_FILE_LIMIT; 64 MiB holds some 700,000
# entries, six times the most copies one review has held (VGagent #6072279, 114k).
LIST_READ_LIMIT = 64 * 1024 * 1024


def set_aside_unarchivable(folder, quarantine, copies=None):
    # Moves each file the archive does not keep out of the folder, and leaves <name>.omitted.json naming what it was
    # (see fitting_name for a name too long to take that ending, and write_note for a name already taken). copies maps
    # the files that are exact copies of the source to their blob (see source_copies).
    copies = copies or {}

    def unsafe(name):
        # review_commit refuses a path with a backslash or control character in it (VGbackend #5948720).
        return any(c == '\\' or ord(c) < 32 for c in name)

    def write_note(directory, name, tag, relative, note):
        # Never over another entry: a name the folder already holds, a different note included, stays as it is and the
        # note takes the next (see note_name). A commit stopped before the move left this same note, so a retry keeps
        # it as it is rather than adding a second.
        data, number = (json.dumps(note, indent=2) + '\n').encode('utf-8'), 0
        while True:
            target = directory / note_name(name, tag, relative, number)
            try:
                with open(target, 'xb') as stream:
                    stream.write(data)
                return
            except FileExistsError:
                if read_note(target) == note:
                    return
            number += 1

    notes = []
    for current, dirs, files in os.walk(folder):
        for name in [d for d in dirs if (Path(current) / d).is_symlink() or unsafe(d)] + files:
            path = Path(current) / name
            relative = path.relative_to(folder).as_posix()
            if path.is_symlink():
                note = {'kind': 'symlink', 'target': os.readlink(path)}
            elif unsafe(name):
                note = {'kind': 'unsafe-name'}
            elif not path.is_file():
                note = {'kind': 'special'}
            elif name == '.gitattributes':
                # A copy of the source brings its attributes, and git then stores the files beside it changed (line
                # endings), so the commit no longer matches the disk (Blackstone #6022740).
                note = {'kind': 'git-attributes'}
            elif relative in copies:
                # Named in the list of source copies (list_source_copies) before this walk, so it needs no note.
                size = path.stat().st_size
                set_aside(path, folder, quarantine)
                notes.append({'omitted': relative, 'kind': 'source-copy', 'bytes': size})
                continue
            else:
                with path.open('rb') as stream:
                    binary = b'\0' in stream.read(8000)
                size = path.stat().st_size
                if not binary and size <= ARCHIVE_FILE_LIMIT:
                    continue
                digest = hashlib.sha256()
                with path.open('rb') as stream:
                    for block in iter(lambda: stream.read(1 << 20), b''):
                        digest.update(block)
                note = {'kind': 'binary' if binary else 'large', 'bytes': size, 'sha256': digest.hexdigest()}
            note = {'omitted': relative, **note}
            note.setdefault('reason', 'The review archive keeps what the review wrote; not binary, over 1 MiB, links, '
                                      'special files, unsafe names or git attributes.')
            # The note goes first, so a commit stopped between the two steps never drops a file without a note. A name
            # the kit refuses gets a note named without those characters, plus a short hash of its path, so its note
            # never takes another file's (a\b beside a_b).
            clean, tag = ''.join('_' if unsafe(c) else c for c in name), ''
            if clean != name:
                tag = f'.{hashlib.sha256(os.fsencode(relative)).hexdigest()[:8]}'
            write_note(path.parent, clean, tag, relative, note)
            set_aside(path, folder, quarantine)
            notes.append(note)
        dirs[:] = [d for d in dirs if (Path(current) / d).is_dir() and not (Path(current) / d).is_symlink()]
    return notes


if phase == 'eligibility':
    current = eligibility()
    print(json.dumps({key: current[key] for key in ('prId', 'status', 'isDraft', 'createdAt', 'headSha', 'mergeSha')}))
elif phase == 'inspect':
    _, merge = live()
    print(json.dumps({'headSha': args['head'], 'mergeSha': merge}))
elif phase == 'inspect-prepared':
    merge = inspect_prepared()
    # A context prepared before it was written in pieces may have been set aside by an earlier commit try; the note it
    # left shows it was there (see find_note).
    if not (safe_path(outer, f'{directory}/setup-context.json').is_file()
            or find_note(safe_path(outer, directory), 'setup-context.json', 'setup-context.json')):
        raise ReviewError('Retained prepared context is unavailable.')
    print(json.dumps({'headSha': args['head'], 'mergeSha': merge}))
elif phase == 'prepare':
    live()
    from review_common import atomic_json, lock_session
    from review_git_prepare import _verify_postconditions
    writable = ReviewState(root)
    pool = SourcePool(writable, module)
    marker = writable.directory / 'reviewd-owners' / f'{pool.repo_key}-{slot}.json'
    # Native prepare can clean destructively. Admit only an already idle slot; never repair a predecessor.
    with lock_session(120), writable.lock(shared=True, phase='reviewd-admit'), writable.slot_lock(pool.repo_key, slot, phase='reviewd-admit'):
        previous = json.loads(marker.read_text()) if marker.exists() else None
        if previous and previous.get('state') != 'released':
            slot_not_idle('Native slot has an unreleased reviewd owner.')
        if state.prepared_slot_path(pool.repo_key, slot).exists() or writable.load_pool_run(pool.repo_key, slot, dry_run=True) is not None:
            slot_not_idle('Native slot retains an owner; explicit owner cleanup is required.')
        if outer.exists():
            admit_baseline(lambda: _verify_postconditions(writable, pool, outer, source,
                                                          run_git_read(root, ['rev-parse', 'HEAD']).stdout.strip(),
                                                          pool._verified_baseline()))
        atomic_json(marker, owned_marker(previous, args['claimToken'], pr))
        clear_stale_index_locks()
    # The CLI does not expose prepare's lock_timeout. Use its existing route with a bounded
    # native-lock wait so overlapping source fetches contend locally, not at a batch gate.
    driver = """import sys
from pathlib import Path
sys.path.insert(0, sys.argv[1])
import review_setup
from review_git_prepare import prepare
from review_github import select_provider
review_setup.prepare = lambda **kwargs: prepare(**kwargs, lock_timeout=120)
provider = select_provider(Path.cwd(), sys.argv[4], org=sys.argv[2] or None, transport='gateway')
raise SystemExit(review_setup.route(provider=provider, pr=int(sys.argv[3]), repo=sys.argv[4], slot=int(sys.argv[5]), root=Path.cwd()))
"""
    setup = subprocess.run([sys.executable, '-c', driver, str(scripts),
                            '' if github else 'https://dev.azure.com/' + args['org'], str(pr), repo, str(slot)],
                           capture_output=True, text=True)
    if setup.returncode != 0:
        # Setup's stderr names the failed step and its report names any context warnings; keep both.
        try:
            warnings = json.loads(setup.stdout).get('warnings') or []
        except (ValueError, AttributeError):
            warnings = []
        raise ReviewError(f'Setup stopped with exit {setup.returncode}; preserve the slot and inspect it.\n'
                          + setup.stderr[-4000:] + ''.join(f'\nWarning: {w}' for w in warnings[:20]))
    report = json.loads(setup.stdout)
    snapshot = report.get('snapshot') or {}
    if report.get('complete') is not True or snapshot.get('head_sha') != args['head']:
        raise ReviewError('Prepared context is incomplete or belongs to a different revision.')
    merge = inspect_prepared()
    folder = safe_path(outer, directory)
    folder.mkdir(parents=True, exist_ok=True)
    context = write_prepared_context(folder, report)
    payload, _ = live()
    if github:
        baseline = [[kind, item['id']] for kind, (listing, _) in GITHUB_COMMENTS.items()
                    for item in client.get_pages(listing)]
    else:
        threads = transport.request('GET', ado_pr_api(payload) + '/threads?api-version=7.1')
        values = threads.get('value') if isinstance(threads, dict) else None
        if not isinstance(values, list) or threads.get('count') != len(values):
            raise ReviewError('Incomplete baseline discussions.')
        baseline = [[thread['id'], comment['id']] for thread in values for comment in thread.get('comments', [])]
    print(json.dumps({'mergeSha': merge, 'contextPath': str(context.relative_to(root)),
                      'reviewDirectory': str(folder.relative_to(root)), 'baselineComments': baseline}))
elif phase == 'cleanup':
    from review_common import (atomic_json, lock_session, inspect_checkout_preservation,
                               preserve_checkout_generation, verify_preservation_archive,
                               preservation_generation, file_hash)
    from review_git_prepare import _verify_postconditions
    from review_reset import _discard_prepared_slot, reset_pool_run_locked
    from review_common import slot_writer_scope, git_status, git_ignored_paths
    writable = ReviewState(root)
    pool = SourcePool(writable, module)
    marker = writable.directory / 'reviewd-owners' / f'{pool.repo_key}-{slot}.json'
    with lock_session(120), writable.lock(shared=True, phase='reviewd-cleanup'), writable.slot_lock(pool.repo_key, slot, phase='reviewd-cleanup'):
        previous = json.loads(marker.read_text()) if marker.exists() else None
        if superseded(previous, args):
            raise ReviewError('Native slot was reset and admitted again since this claim; no cleanup allowed.')
        # A committed review may reset a source checkout it left files in, but only when this very claim already holds
        # the native marker, so the prepared checkout is this attempt's own. An adopted slot (legacy, failed attempt,
        # forced) may hold a newer preparation of the same PR whose local work is still wanted, so it stays clean-only.
        review_committed = bool(args.get('reviewCommitted') and previous is not None
                                and previous.get('claimToken') == args['claimToken'] and previous.get('pr') == pr
                                and previous.get('state') == 'owned')
        if previous is None and args.get('adopt'):
            # Refuse local data before writing the adopted marker: a marker left behind by a refused adoption would let
            # the lapsed-owner reaper's discard (no dirt check, no preservation) reset a newer same-PR preparation.
            if not args.get('discard') and source_local_data(git_status(source, read_only=True),
                                                             git_ignored_paths(source, read_only=True)):
                raise ReviewError('Source checkout has local data; no automatic destructive cleanup allowed.')
            prepared_path = state.prepared_slot_path(pool.repo_key, slot)
            if prepared_path.exists():
                prepared = json.loads(prepared_path.read_text())
                if prepared.get('pr') != pr:
                    raise ReviewError('Legacy native owner does not match the explicit adoption.')
            else:
                _verify_postconditions(writable, pool, outer, source,
                                       run_git_read(root, ['rev-parse', 'HEAD']).stdout.strip(), pool._verified_baseline())
            previous = {'claimToken': args['claimToken'], 'pr': pr, 'state': 'owned'}
            atomic_json(marker, previous)
        # Under slot_lock (serialised against any live prepare), a marker with no prepared slot and no pool
        # run is a provable orphan. The prepared_slot/pool_run guard below still refuses to steal a genuinely
        # prepared predecessor, and lock serialisation guarantees we never race a live in-progress prepare.
        force = bool(args.get('force') and args.get('discard'))
        overrides = []
        if force:
            forced_path = state.prepared_slot_path(pool.repo_key, slot)
            prepared_pr = json.loads(forced_path.read_text()).get('pr') if forced_path.exists() else None
            overrides = forced_overrides(previous, args, pr, prepared_pr)
            disagreed = bool(overrides)
            # The disagreement is gone once this marker is written, so the pending save (and later its outcome) is
            # written with it: a retry of this claim, after a stop before the save or after a failed reset, still saves
            # first or reports the save it made.
            forced_save = (previous or {}).get('forcedSave') if (previous or {}).get('claimToken') == args['claimToken'] else None
            previous = owned_marker(previous, args['claimToken'], pr)
            if disagreed or forced_save:
                previous['forcedSave'] = forced_save or {'state': 'pending'}
            atomic_json(marker, previous)
        elif adoptable(previous, args):
            if state.prepared_slot_path(pool.repo_key, slot).exists() or writable.load_pool_run(pool.repo_key, slot, dry_run=True) is not None:
                raise ReviewError('Unclaimed native predecessor remains; no failed-attempt reset allowed.')
            # A discard resets the slot to baseline below, so only a non-discarding adoption must
            # already be clean.
            if not args.get('discard'):
                _verify_postconditions(writable, pool, outer, source,
                                       run_git_read(root, ['rev-parse', 'HEAD']).stdout.strip(), pool._verified_baseline())
            previous = owned_marker(previous, args['claimToken'], pr)
            atomic_json(marker, previous)
        if not previous or previous.get('claimToken') != args['claimToken'] or previous.get('pr') != pr or previous.get('state') != 'owned':
            raise ReviewError('Native claim changed; no cleanup allowed.')
        clear_stale_index_locks()
        prepared_path = state.prepared_slot_path(pool.repo_key, slot)
        if not force and prepared_path.exists() and json.loads(prepared_path.read_text()).get('pr') != pr:
            raise ReviewError('Native prepared owner changed; no reset allowed.')
        discard = bool(args.get('discard'))
        left_in_source = [] if discard else source_local_data(
            git_status(source, read_only=True), git_ignored_paths(source, read_only=True))
        dropped_from_source = cleanup_source_decision(left_in_source, review_committed)
        # Preserve all outside-source attempt artifacts with native hash/fsync verification before reset.
        # A discard reset (a dead conversation its owner has frozen, being thrown away to reclaim the slot)
        # keeps nothing: skip preservation and the clean-source guard, exactly like the post-checkout reset.
        preserved = None
        if not discard:
            inspection = inspect_checkout_preservation(outer, protected=source)
            preserved = preserve_checkout_generation(writable, inspection,
                                                    operation_id='reviewd-' + args['claimToken'], repository=outer)
            binding = {'schema_version': 1, 'workspace_identity': writable.identity, 'outer': inspection}
            verify_preservation_archive(Path(preserved['path']), expected_manifest_sha256=preserved['manifest_sha256'],
                                        expected_generation=preservation_generation(binding), expected_binding=binding)
        # A discard runs only once the owning conversation is frozen and quiet, so it reaps a slot-writer journal the
        # kit classes as stale: unreadable, or never launched or from another PID namespace and over 30 minutes old
        # (a killed cleanup). A writer still alive in this namespace always blocks.
        if discard:
            from review_common import _slot_writer_assert_quiescent
            reaped = _slot_writer_assert_quiescent(writable, pool.repo_key, slot, reap_stale=True, dry_run=True)
            if reaped:
                overrides.append(f'slot-writer journal ({reaped})')
        # Invoke native already-locked entry points; the exact token fence stays held through reset.
        with slot_writer_scope(writable, pool.repo_key, slot, phase='pooled-reset', reap_stale=discard):
            legacy = writable.load_pool_run(pool.repo_key, slot, dry_run=True)
            if legacy is not None and legacy_run_pr(legacy) != pr:
                if not force:
                    raise ReviewError('Legacy native owner differs; no automatic reset allowed.')
                legacy_pr = legacy_run_pr(legacy)
                overrides.append(f"legacy pool run for PR {legacy_pr}" if legacy_pr is not None
                                 else 'legacy pool run naming no valid PR')
                if 'forcedSave' not in previous:
                    previous['forcedSave'] = {'state': 'pending'}
                    atomic_json(marker, previous)
            # A forced reset that overrides a disagreement saves the source checkout first. The pending save on the
            # marker is honoured by any later cleanup of this claim, forced or not (the lease may have been renewed
            # since). A save that fails never holds the slot (the reset still runs, as before), but the result says so.
            saved_source = None
            record = previous.get('forcedSave')
            if record and record.get('ref'):
                saved_source = {key: value for key, value in record.items() if key != 'state'}
            elif record:
                try:
                    saved_source = save_source_checkout(pool, source, f'refs/reviewd/preserved/{pool.repo_key}/{slot}',
                                                        args['claimToken'])
                except Exception as error:
                    saved_source = {'error': short_error(error)}
                if saved_source and 'ref' in saved_source:
                    previous['forcedSave'] = {'state': 'saved', **saved_source}
                    atomic_json(marker, previous)
            if saved_source and 'ref' in saved_source:
                overrides.append(f"source checkout saved at {saved_source['ref']} "
                                 f"({saved_source['commit'][:12]}, {saved_source['files']} file(s))")
                if saved_source.get('unsavedNested'):
                    nested = saved_source['unsavedNested']
                    if isinstance(nested, list):  # recorded by an earlier build of this save as a plain list
                        nested = {'count': len(nested), 'paths': nested}
                    shown = ', '.join(nested['paths'])
                    more = f" (first {len(nested['paths'])})" if nested['count'] > len(nested['paths']) else ''
                    overrides.append(f"{nested['count']} nested repositories not saved: {shown}{more}")
                if saved_source.get('stagedNotSaved'):
                    overrides.append(f"staged state not saved ({saved_source['stagedNotSaved']})")
                if saved_source.get('pruneError'):
                    overrides.append(f"old source saves not pruned ({saved_source['pruneError']})")
            elif saved_source:
                overrides.append(f"source checkout save failed ({saved_source['error']})")
            if prepared_path.exists():
                result = _discard_prepared_slot(writable, pool, slot, confirm='YES')
            elif legacy is not None:
                result = reset_pool_run_locked(writable, repo, slot, mode='discard', confirm='YES', run_maintenance=False)
            elif discard or args.get('failedPreparation'):
                # No manifest to replay: hard-reset this slot's outer and source worktrees to the idle
                # baseline, exactly as a prepared-slot discard does, so a parked or half-prepared slot
                # can always be thrown away.
                from review_git_prepare import _prepare_outer, _prepare_nested
                pool._ensure_store()
                _prepare_outer(writable, outer, run_git_read(root, ['rev-parse', 'HEAD']).stdout.strip())
                _prepare_nested(writable, pool, source, pool._verified_baseline())
                result = {'status': 'reset-to-baseline'}
            elif args.get('adopt'):
                result = {'status': 'already-idle'}
            else:
                raise ReviewError('Native owner disappeared; inspect before release.')
            _verify_postconditions(writable, pool, outer, source,
                                   run_git_read(root, ['rev-parse', 'HEAD']).stdout.strip(), pool._verified_baseline())
            previous['state'] = 'released'
            atomic_json(marker, previous)
            print(json.dumps({'claimToken': args['claimToken'], 'cleanBaselineVerified': True,
                              'evidencePreserved': preserved is not None, 'preservation': preserved, 'reset': result,
                              'forced': overrides, 'droppedFromSource': dropped_from_source,
                              'savedSource': saved_source}))
elif phase == 'verify' and args.get('shadow'):
    # A shadow review posts nothing (its conversation had read-only egress), so there is nothing on the PR to verify.
    # Its record is would_post.json: check it names the prepared revision and holds well-formed would-post comments.
    inspect_prepared()
    print(json.dumps(verify_would_post(safe_path(outer, f'{directory}/would_post.json').read_bytes().decode(), pr,
                                       args['head'], args['merge'])))
elif phase == 'verify':
    inspect_prepared()
    folder = safe_path(outer, directory)
    comments = publication_comments(folder, args['head'], args['merge'])
    payload, _ = live()
    if github:
        closed_at = payload.get('closed_at') if payload.get('state') == 'closed' else None
        merged = payload.get('merged') is True
        verified = github_verify(comments, client.request, args['baselineComments'], closed_at, args['head'], merged)
    else:
        api = ado_pr_api(payload)
        summary_threads = set(args.get('summaryThreads') or [])
        closed_at = payload.get('closedDate') if payload.get('status') in ('completed', 'abandoned') else None
        merged = payload.get('status') == 'completed'
        verified = ado_verify(comments, lambda tid: transport.request('GET', api + f'/threads/{tid}?api-version=7.1'),
                              args['baselineComments'], summary_threads, closed_at, args['head'])
    result = {'comments': verified}
    if merged:
        result['mergedFollowUp'] = merged_follow_up(folder, args['head'])
    print(json.dumps(result))
elif phase == 'commit':
    inspect_prepared()
    clear_stale_index_locks()
    from review_commit import commit_review
    # A reviewer that runs git inside its evidence leaves a .git there, and review_commit refuses any .git path
    # part, so the finished review could never commit. Move the whole nested repository out, not just its .git:
    # its working tree may be a clone of the source, and commit_review adds everything left in the folder.
    folder = safe_path(outer, directory)
    quarantine = Path('/tmp/review-quarantine') / f"{repo_slug(repo)}-{pr}-{args['head'][:8]}"
    # Everything below changes the folder, so it runs under the locks commit_review takes, in the kit's order: a
    # replayed commit on the same slot waits for this one, and then finds what it moved already gone.
    from review_common import lock_session
    writable = ReviewState(root)
    with lock_session(120), writable.lock(shared=True, phase='reviewd-commit'), writable.slot_lock(pool.repo_key, slot, phase='reviewd-commit'):
        if not args.get('shadow') and safe_path(folder, 'publication-summary-correction.json').exists():
            publication_comments(folder, args['head'], args['merge'], materialize=True)
        for current, dirs, files in os.walk(folder):
            if '.git' not in dirs + files:
                continue
            nested = Path(current) if Path(current) != folder else Path(current) / '.git'
            target = set_aside(nested, folder, quarantine)
            print(f'Quarantined {directory}/{nested.relative_to(folder).as_posix()} to {target}', file=sys.stderr)
            dirs[:] = [] if nested == Path(current) else [d for d in dirs if d != '.git']
        for path in sorted(folder.glob('setup-history*.json')):
            target = set_aside(path, folder, quarantine)
            print(f'Left out {directory}/{path.name}, prepared history the archive does not keep; moved to {target}',
                  file=sys.stderr)
        for name, count in keep_receipts_under_limit(folder):
            print(f'Kept {directory}/{name} as {count} receipts under the archive limit', file=sys.stderr)
        try:
            copies, commits = source_copies(folder, source, args['head'])
        except (OSError, subprocess.CalledProcessError, ValueError) as error:
            # A failed look never stops the commit: the archive then keeps the copies, as it did before.
            print(f'Could not look for copies of the source ({short_error(error)}); the archive keeps them',
                  file=sys.stderr)
            copies, commits = {}, []
        try:
            # Runs with no copies too: an earlier list the archive sets aside still has its entries listed again.
            list_source_copies(folder, copies, commits)
        except OSError as error:
            # A list file that did not get read or written stops the commit before anything moves: every copy it would
            # name, and an earlier list whose entries it would carry, stays in the folder for the retry.
            raise ReviewError(f'Could not read or write the list of source copies ({short_error(error)}); nothing '
                              'was moved.') from error
        notes = set_aside_unarchivable(folder, quarantine, copies)
        for note in notes:
            if note['kind'] != 'source-copy':
                print(f"Set aside {directory}/{note['omitted']} ({note['kind']}); kept a note", file=sys.stderr)
        copied = [note for note in notes if note['kind'] == 'source-copy']
        if copied:
            print(f"Set aside {len(copied)} copies of source files ({sum(note['bytes'] for note in copied)} "
                  f'bytes) from {directory}; listed in source-copies*.omitted.json', file=sys.stderr)
        # Looked up while this commit holds the slot: another commit's commit_review may be taking the branch, and a
        # look between its steps would name another.
        branch = expected_review_branch()
    # commit_review takes the same locks itself, and cannot run inside them: the kit refuses its compatibility lock
    # under a held slot lock, even one this process holds already. A commit that takes the slot in between finds the
    # folder as this one left it, and commit_review does not wait for the slot (lock_timeout 0).
    # A shadow review commits to the local review branch only: its store is an experiment clone whose origin may be the
    # live store, and a push would land beside (or on) the live review's branch.
    print(json.dumps(commit_review(root, repo, pr, slot, source_sha=args['head'], expected_branch=branch,
                                   push=not args.get('shadow'))))
else:
    raise ReviewError('Unknown review-runner sandbox phase.')
