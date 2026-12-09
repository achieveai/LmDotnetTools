#!/usr/bin/env python3
"""Reviewd doctor: checks every Reviewd install on this machine, applies the safe fixes, and tells Kay9 only what it
could not fix, plus one daily digest. Run by reviewd-doctor.timer every 15 minutes.

  doctor.py check              read-only: print every problem (exit 1 if any)
  doctor.py tick [--dry-run]   check, fix, alert, and send the daily digest when due
  doctor.py digest [--dry-run] build the digest now; send it unless --dry-run
  doctor.py readmit <store, e.g. viva-glint, or NOVA> <PR id>
                               forget a PR's failures and resets and restart its age clock, so the next pick
                               reviews it again (exit 3 when it had no released attempt to restart the clock on)
  doctor.py throttle [--from <file>]
                               fleet slow mode: when the last 5 min of the gateway's log (or the file) hold 3 or more
                               ADO or Bluebird 429/503 answers, write $ROOT/ADMISSION-SLOW with its end and the count
                               per provider. Run by reviewd-throttle.timer every 2 minutes. Exit 1, leaving the file
                               as it is, when the log cannot be read: docker fails or times out, or even its
                               50,000-line tail starts inside the 5 minutes.

It launches no reviews and keeps no review state. It reads each install's database and logs, and acts only through
that install's own bin/ scripts or systemctl. It never restarts the shared review host. Its memory (what it already
tried or alerted) is data/doctor-state.json in the install it runs from; its log is logs/doctor.log, one JSON line
per fix, alert and cleared problem.
"""
import collections
import contextlib
import datetime
import glob
import json
import os
import re
import select
import shutil
import signal
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path

try:
    import fcntl
except ImportError:  # Windows, where only the tests run
    fcntl = None

HOME = Path(__file__).resolve().parent.parent  # the install this copy runs from (Nova's)
# An empty REVIEWD_ROOT is unset, as in judge-tick.sh, keepalive.sh and ReviewBatch.ResolveSlowFilePath: Path("") is
# the working directory, where no reader looks for ADMISSION-SLOW.
ROOT = Path(os.environ.get("REVIEWD_ROOT") or HOME.parent)
NO_PROGRESS = datetime.timedelta(hours=2)
NO_PICK = datetime.timedelta(minutes=50)
# Keep-alive picks within 10 minutes of a finished selection; give it that long before calling a pick missing.
PICK_GRACE = datetime.timedelta(minutes=15)
RESET_FAILED = datetime.timedelta(minutes=60)
RUNAWAY = datetime.timedelta(hours=3)
LONG_REVIEW = datetime.timedelta(hours=3)
MAX_FIX_ATTEMPTS = 2
ALERT_AFTER = datetime.timedelta(minutes=30)
REALERT = datetime.timedelta(hours=24)
DIGEST_HOUR = 9
MAX_RESTARTS_PER_TICK = 2
# safe-restart-batch.sh's exit when another restart of that install holds its lock: try again next tick.
RESTART_BUSY = 75
# ReviewBatch.QuarantineAfter. The digest lists a quarantine only while it is recent: a failure record is never
# deleted when its head moves on, so an old one says nothing about today.
QUARANTINE_AFTER = 3
QUARANTINE_LISTED = datetime.timedelta(days=7)
# The same lines keepalive.sh reads as scheduling progress, plus quarantines.
SCHEDULING = re.compile(r"^(Batch scheduling finished|\S.* #\d+: (prepare|verify|commit|owner cleanup)|PR \S.* "
                        r"(requeued|held on lane|quarantined)|Lane \S.* held|Review stopped)")
FAILURE = re.compile(r"^PR \S.* (?:requeued|held on lane \d+|quarantined after \d+ identical failures on head \S+): (.*)")
# Reaper lines that mean the slot's conversation still has live agents: the reaper waits on those by design.
ACTIVE = ("still active", "in progress", "did not quiesce")
# Host guard. On 11-02 a Claude supervision session grew to 22 GB and filled swap. The kernel's out-of-memory kill
# then took the machine down for 18 hours. Name the biggest processes while there is still time to act. Below the
# critical line the alert goes out at once, not after ALERT_AFTER.
LOW_MEMORY_GB = 5
CRITICAL_MEMORY_GB = 3
LOW_DISK_GB = 150
# On 11-05 every model call failed for 10 hours ("exceeded your monthly quota"). Every batch kept admitting and
# requeueing, so no per-store check fired; only the fleet-wide lack of finished reviews showed it.
NO_REVIEWS = datetime.timedelta(hours=1)
STALL_KEY = "fleet:no-reviews:"
HOST_LOG_TAIL = 2 * 2**20
# Fleet slow mode. Every store shares one ADO and one Bluebird quota. While they answer 429/503, each batch starts a
# new review only when none of its own runs (ReviewBatch reads this file), and keep-alive does not pick. Both readers
# find it by this rule too (ReviewBatch.ResolveSlowFilePath, keepalive.sh): REVIEWD_SLOW_FILE, else $REVIEWD_ROOT/,
# else the default root's, each read where it runs.
SLOW_FILE = Path(os.environ.get("REVIEWD_SLOW_FILE") or ROOT / "ADMISSION-SLOW")
# A file in a flag's staging directory this old is a run's leftover: see sweep.
STAGING_LEFT = datetime.timedelta(minutes=10)
SLOW_FOR = datetime.timedelta(minutes=30)
THROTTLED = 3
THROTTLE_WINDOW = datetime.timedelta(minutes=5)
GATEWAY = "lmdotnettools-gateway-gateway-1"
# Gateway log tails to read, shortest first; a longer one only when the shorter starts inside the window. At December
# 2026 rates 10,000 lines held about 14 minutes and took about 1.4 s, but a Windows dev gateway peaked at 3,337 lines
# a minute (p99 2,027), and 2 of its 289 five-minute windows held over 10,000. 50,000 took up to 13 s and 600 MB
# buffered; it is streamed now.
GATEWAY_TAILS = (10000, 50000)
# Per read: both reads fit reviewd-throttle.service's TimeoutStartSec=3min.
GATEWAY_TIMEOUT = 60
# The longest gateway line read, in characters. Its rows are short JSON; a longer line is one line that is not a row.
GATEWAY_LINE = 2**20
# What a failed read says of docker's own error, by how the run's last line starts (docker prints it after the log),
# first match wins. Only this fixed text is logged, never the line: a gateway line can name a destination, which can
# carry credentials. A bare "Error:" says nothing, since the gateway's own error starts so too.
DOCKER_ERRORS = (("Error response from daemon: No such container", "docker: no such container"),
                 ("Error response from daemon:", "docker: the daemon refused the request"),
                 ("Cannot connect to the Docker daemon", "docker: cannot connect to the daemon"))


def ts(value):
    if not value:
        return None
    text = re.sub(r"\.(\d{6})\d+", r".\1", str(value).replace("Z", "+00:00"))
    try:
        stamp = datetime.datetime.fromisoformat(text)
    except ValueError:
        return None
    return stamp if stamp.tzinfo else stamp.replace(tzinfo=datetime.timezone.utc)


def signature(message):
    # ReviewBatch.FailureSignature's normalization, so one kind of failure is one signature.
    return re.sub(r"[0-9]+", "N", re.sub(r"[0-9a-fA-F]{8,}", "#", message)).strip()


class Install:
    def __init__(self, path):
        self.path = Path(path)
        group = self.path.name[len("reviewd-"):] if self.path.name.startswith("reviewd-") else ""
        self.name = group or "NOVA"
        self.timer = f"reviewd-keepalive@{group}.timer" if group else "reviewd-keepalive.timer"
        self.service = self.timer.replace(".timer", ".service")
        self.db = self.path / "data" / "reviews.db"
        self.batch_log = self.path / "logs" / "review-batch.log"
        self.keepalive_log = self.path / "logs" / "keepalive.log"


def installs(root=None):
    root = Path(root or ROOT)
    return [Install(p) for p in sorted(glob.glob(str(root / "reviewd*"))) if (Path(p) / "bin" / "env.sh").exists()]


class Probe:
    """Every read of the live system that is not a file, so tests can replace it."""

    def batch_pids(self, install):
        out = subprocess.run(["bash", "-c", 'source "$1/bin/env.sh" >/dev/null 2>&1; install_batch_pids', "_",
                              str(install.path)], capture_output=True, text=True, timeout=60).stdout
        return out.split()

    def batch_release(self, pid):
        try:
            found = re.search(r"releases/cli/([^/]+)/", Path(f"/proc/{pid}/maps").read_text())
        except OSError:
            return None
        return found and found.group(1)

    def linked_release(self, install):
        target = os.path.realpath(install.path / "cli")
        return os.path.basename(target) if "/releases/cli/" in target else None

    def timer_active(self, name):
        return subprocess.run(["systemctl", "--user", "is-active", "--quiet", name]).returncode == 0

    def http_status(self, url):
        return subprocess.run(["curl", "-s", "-o", "/dev/null", "-m", "10", "-w", "%{http_code}", url],
                              capture_output=True, text=True).stdout.strip()

    def memory_available_gb(self):
        for line in Path("/proc/meminfo").read_text().splitlines():
            if line.startswith("MemAvailable:"):
                return int(line.split()[1]) / 2**20
        return None

    def disk_free_gb(self):
        return shutil.disk_usage("/").free / 2**30

    def top_memory(self, count=3):
        """The biggest processes by resident memory, as (name, pid, GB)."""
        rows = []
        for status in glob.glob("/proc/[0-9]*/status"):
            try:
                fields = dict(line.split(":", 1) for line in Path(status).read_text().splitlines() if ":" in line)
                rows.append((fields["Name"].strip(), int(fields["Pid"]), int(fields["VmRSS"].split()[0]) / 2**20))
            except (OSError, KeyError, ValueError):
                continue  # gone since the listing, or a kernel thread or zombie with no VmRSS
        return sorted(rows, key=lambda row: -row[2])[:count]

    def quota_errors(self):
        """HTTP 402 answers in the end of the review host's log: the model quota or budget is used up."""
        path = HOME / "logs" / "host-console.log"
        try:
            with open(path, "rb") as source:
                source.seek(max(0, path.stat().st_size - HOST_LOG_TAIL))
                return source.read().count(b"PaymentRequired")
        except OSError:
            return 0

    def gateway_log(self, tail, read):
        """read(lines) over the gateway's last tail log lines as docker prints them, so no tail is held in memory.
        `docker logs --since` reads the whole unrotated log from its start (over a minute). Docker's stderr shares the
        pipe: --tail counts the lines of both streams, so both are read and counted, and nothing is spooled. (The
        gateway has no TTY and wrote no stderr in 24 h in December 2026; with a TTY docker prints one stream.) A line
        longer than GATEWAY_LINE reaches read as one blank line, and the rest of it is skipped unread, so a stream with
        no newline is never held whole. A run that times out or exits nonzero raises, whatever it printed first: part of
        a log is no evidence either way. Its error names the exit status and, when the last line starts as one of
        docker's own errors does, that error's fixed text (DOCKER_ERRORS). It never carries a line it read: Nova's
        gateway prints lines that are not JSON, and one can name a destination, which can carry credentials."""
        command = ["docker", "logs", "--tail", str(tail), GATEWAY]
        expired, said = threading.Event(), [None]
        with subprocess.Popen(command, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, encoding="utf-8",
                              errors="replace") as proc:

            def lines():
                while line := proc.stdout.readline(GATEWAY_LINE):
                    if not line.isspace():
                        said[0] = next((text for start, text in DOCKER_ERRORS if line.startswith(start)), None)
                    if len(line) == GATEWAY_LINE and not line.endswith("\n"):
                        line = "\n"
                        while (rest := proc.stdout.readline(GATEWAY_LINE)) and not rest.endswith("\n"):
                            pass
                    yield line

            def kill():
                expired.set()
                proc.kill()
            timer = None
            try:
                # Built inside the try: a SIGTERM (a SystemExit) while it is built still kills docker. Outside it,
                # Popen's exit would wait on a hung docker with no watchdog.
                timer = threading.Timer(GATEWAY_TIMEOUT, kill)
                timer.start()
                result = read(lines())
                proc.wait()
            except BaseException:
                proc.kill()
                raise
            finally:
                if timer is not None:
                    timer.cancel()
            if expired.is_set():
                raise subprocess.TimeoutExpired(command, GATEWAY_TIMEOUT)
            if proc.returncode != 0:
                raise subprocess.CalledProcessError(proc.returncode, command, stderr=said[0])
            return result


ATTEMPTS = ("reviewd/review-run/", "reviewd/review-attempt/", "reviewd/attempt-history/")


def read_db(install):
    if not install.db.exists():
        return []
    db = sqlite3.connect(f"file:{install.db}?mode=ro", uri=True, timeout=5)
    try:
        rows = db.execute("select key, value from cache where key like 'reviewd/review-attempt/%' or key like "
                          "'reviewd/slot-owner/%' or key like 'reviewd/failure/%' or key like 'reviewd/review-run/%' "
                          "or key like 'reviewd/attempt-history/%'").fetchall()
    finally:
        db.close()
    out = []
    for key, value in rows:
        try:
            row = json.loads(value)
        except ValueError:
            continue
        if isinstance(row, dict):
            out.append((key, row))
    return out


def log_lines(path):
    # The newest rotated copy too: a daily copytruncate empties the live log.
    lines = []
    rotated = sorted((p for p in glob.glob(str(path) + "-*") if not p.endswith(".gz")), key=os.path.getmtime)
    for p in rotated[-1:] + [str(path)]:
        if os.path.exists(p):
            with open(p, errors="replace") as source:
                lines.extend(source.read().splitlines())
    return lines


def facts(install, now, probe):
    rows = read_db(install)
    lines = log_lines(install.batch_log)
    scheduling = [line for line in lines if SCHEDULING.match(line)]
    picks, picked = [], None
    for line in log_lines(install.keepalive_log):
        # pick.sh exits 0 even when its pr pick failed, so a pick counts only when pick.sh's own "pick exit=0" came
        # before keep-alive's "pick.sh exit 0". Otherwise a batch whose picks keep failing never reads as unpicked.
        if (status := re.match(r"^pick exit=(\d+)$", line)) is not None:
            picked = status.group(1) == "0"
        elif (done := re.match(r"^\[(\S+)\] pick.sh exit (\d+)", line)) is not None:
            if picked and done.group(2) == "0" and ts(done.group(1)):
                picks.append(ts(done.group(1)))
            picked = None
    pids = probe.batch_pids(install)
    owners, in_flight = [], []
    for key, row in rows:
        if key.startswith("reviewd/slot-owner/") and row.get("state") == "owned" and ts(row.get("leaseExpiresAt")):
            subject = f"{row.get('repository')}#{row.get('prId')}/slot{row.get('slot')}"
            reaper = [line for line in lines if line.startswith("Reaper ") and f" {subject}: " in line]
            owners.append({"subject": subject, "lapsed": now - ts(row["leaseExpiresAt"]),
                           "reaper": reaper[-1] if reaper else ""})
        elif (key.startswith("reviewd/review-attempt/") and row.get("cleanupState") != "released"
              and row.get("stage") != "completed-verified" and ts(row.get("startedAt"))):
            in_flight.append({"subject": f"{row.get('repository')}#{row.get('prId')}", "stage": row.get("stage"),
                              "age": now - ts(row["startedAt"])})
    return {
        "install": install.name,
        "timer_active": probe.timer_active(install.timer),
        "pids": pids,
        "release": probe.batch_release(pids[0]) if len(pids) == 1 else None,
        "linked": probe.linked_release(install),
        "last_line": scheduling[-1] if scheduling else "",
        "lines": len(scheduling),
        "finished": bool(scheduling) and scheduling[-1].startswith("Batch scheduling finished"),
        "last_pick": max(picks) if picks else None,
        "owners": owners,
        "in_flight": in_flight,
        "failures": [m.group(1) for m in map(FAILURE.match, lines) if m],
        "rows": rows,
        "posted": [ts(row["finishedAt"]) for key, row in rows if row.get("stage") == "completed-verified"
                   and ts(row.get("finishedAt"))],
        # A resumed attempt has an archived copy and a live row for the same claim: count it once, as the digest does.
        "started": list({(row.get("repository"), str(row.get("prId")), row.get("claimToken") or row["startedAt"]):
                         ts(row["startedAt"]) for key, row in rows
                         if key.startswith(ATTEMPTS) and ts(row.get("startedAt"))}.values()),
    }


def problems(f, now, memory):
    """Problems for one install. memory[install] records when the doctor first saw the current newest scheduling line
    (the no-progress clock); this function updates it."""
    found, name = [], f["install"]

    def add(kind, detail, fix=None, subject=""):
        found.append({"key": f"{name}:{kind}:{subject}", "install": name, "kind": kind, "detail": detail, "fix": fix})

    if not f["timer_active"]:
        add("timer-inactive", "keep-alive timer is not active", "start-timer")
    if len(f["pids"]) != 1:
        add("batch-down", f"expected 1 batch process, found {len(f['pids'])} (keep-alive starts a missing one)")
    elif f["release"] and f["linked"] and f["release"] != f["linked"]:
        add("stale-release", f"batch runs {f['release']}, installed CLI is {f['linked']}", "restart-batch")
    seen = memory.setdefault(name, {})
    # A lane renews its slot's lease every 5 minutes for as long as it works, including while it waits on a long
    # review that prints nothing. A live lease is a working batch; long-review reports it at 3 h instead.
    working = any(owner["lapsed"] < datetime.timedelta(0) for owner in f["owners"])
    # A batch that never logged a scheduling line counts too: one whose selection could not be read at start stops
    # scheduling for good but keeps its process alive. The clock starts when the doctor first sees it, so a starting
    # batch gets the same two hours.
    if seen.get("line") != [f["last_line"], f["lines"]] or not ts(seen.get("since")):
        seen["line"], seen["since"] = [f["last_line"], f["lines"]], now.isoformat()
    elif not f["finished"] and not working and now - ts(seen["since"]) >= NO_PROGRESS:
        add("no-progress", f"no scheduling progress since {seen['since'][:16]}Z; last: "
            f"{f['last_line'][:160] or 'no scheduling line yet'}", "restart-batch")
    # In fleet slow mode keep-alive picks nothing on purpose.
    if (f["finished"] and now - ts(seen["since"]) >= PICK_GRACE
            and (f["last_pick"] is None or now - f["last_pick"] >= NO_PICK) and (slow_until() or now) <= now):
        add("no-pick", "selection finished but no new pick for over 50 min", "run-keepalive")
    for owner in f["owners"]:
        active = any(word in owner["reaper"] for word in ACTIVE)
        minutes = int(owner["lapsed"].total_seconds() // 60)
        if active and owner["lapsed"] >= RUNAWAY:
            add("runaway-agents", f"{owner['subject']}: agents still active {minutes} min after the lease lapsed",
                subject=owner["subject"])
        elif not active and owner["lapsed"] >= RESET_FAILED:
            add("slot-not-reset", f"{owner['subject']}: lease lapsed {minutes} min, not reset. Last reaper line: "
                f"{owner['reaper'][:200] or 'none'}", subject=owner["subject"])
    for attempt in f["in_flight"]:
        if attempt["age"] >= LONG_REVIEW:
            add("long-review", f"{attempt['subject']} at {attempt['stage']} for "
                f"{int(attempt['age'].total_seconds() // 60)} min", subject=attempt["subject"])
    return found


def inspect(install, now, probe, memory):
    """Problems, failure lines and review activity (finish and start times) for one install. Not being able to read it
    (a locked database, a hung probe) is a problem of its own, so one bad install never stops the tick for the others;
    its activity is then None, not known."""
    try:
        f = facts(install, now, probe)
        return problems(f, now, memory), f["failures"], (f["posted"], f["started"])
    except Exception as error:
        return [{"key": f"{install.name}:doctor-error:", "install": install.name, "kind": "doctor-error",
                 "detail": f"could not check this store: {type(error).__name__}: {str(error)[:200]}",
                 "fix": None}], [], None


def survey(now, probe, memory, root=None):
    """Every install's problems and (install, failure line) pairs, and the fleet stall check. The stall is None when a
    store could not be read: its latest finish may be the one that shows the fleet is working."""
    found, failures, posted, started, complete = [], [], [], [], True
    for install in installs(root):
        install_found, install_failures, activity = inspect(install, now, probe, memory)
        found += install_found
        failures += [(install.name, reason) for reason in install_failures]
        if activity is None:
            complete = False
        else:
            posted += activity[0]
            started += activity[1]
    return found, failures, stall_problems(now, posted, started, probe) if complete else None


def stall_problems(now, posted, started, probe):
    """Reviews keep starting but none has finished in any store for NO_REVIEWS. A fleet that never finished one counts
    from its first start."""
    last = max(posted) if posted else None
    tried = [at for at in started if last is None or at > last]
    if not tried or now - (last or min(tried)) < NO_REVIEWS:
        return []
    if last:
        stalled = (f"no review finished in any store since {last:%Y-%m-%d %H:%M}Z, though {len(tried)} attempt(s) "
                   "started after it")
    else:
        stalled = (f"no review has finished in any store yet, though {len(tried)} attempt(s) started since "
                   f"{min(tried):%Y-%m-%d %H:%M}Z")
    quota = probe.quota_errors()
    cause = f"; the host log ends with {quota} HTTP 402 errors (model quota or budget used up)" if quota else ""
    return [{"key": STALL_KEY, "install": "fleet", "kind": "no-reviews", "detail": stalled + cause, "fix": None}]


def fleet_problems(probe):
    try:
        return host_problems(probe)
    except Exception as error:
        return [{"key": "fleet:doctor-error:", "install": "fleet", "kind": "doctor-error",
                 "detail": f"could not check the host: {type(error).__name__}: {str(error)[:200]}", "fix": None}]


def host_problems(probe):
    found = []
    if probe.http_status("http://127.0.0.1:5000/") != "200":
        found.append({"key": "fleet:host-down:", "install": "fleet", "kind": "host-down",
                      "detail": "review host :5000 is not answering 200 (Nova's keep-alive restarts it)", "fix": None})
    if probe.http_status("http://172.17.0.1:5206/api/auth/webhook/ado") != "405":
        found.append({"key": "fleet:auth-down:", "install": "fleet", "kind": "auth-down",
                      "detail": "auth serve :5206 is not answering", "fix": "start-auth"})
    available = probe.memory_available_gb()
    if available is not None and available < LOW_MEMORY_GB:
        kind = "memory-critical" if available < CRITICAL_MEMORY_GB else "low-memory"
        biggest = ", ".join(f"{name} pid {pid} {gb:.1f} GB" for name, pid, gb in probe.top_memory())
        found.append({"key": f"fleet:{kind}:", "install": "fleet", "kind": kind,
                      "detail": f"memory available {available:.1f} GB (alert below {LOW_MEMORY_GB} GB); "
                                f"biggest: {biggest}", "fix": None})
    free = probe.disk_free_gb()
    if free < LOW_DISK_GB:
        found.append({"key": "fleet:low-disk:", "install": "fleet", "kind": "low-disk",
                      "detail": f"free disk {free:.0f} GB (alert below {LOW_DISK_GB} GB)", "fix": None})
    return found


def load_state(path=None):
    path = Path(path or HOME / "data" / "doctor-state.json")
    try:
        state = json.loads(path.read_text())
    except (OSError, ValueError):
        state = {}
    state.setdefault("memory", {})
    state.setdefault("problems", {})
    state.setdefault("signatures", None)
    state.setdefault("lastDigest", "")
    return state


def save_state(state, path=None):
    path = Path(path or HOME / "data" / "doctor-state.json")
    tmp = path.with_suffix(".tmp")
    tmp.write_text(json.dumps(state, indent=1, default=str))
    tmp.replace(path)


def record(entry, dry_run=False):
    entry = {"t": datetime.datetime.now(datetime.timezone.utc).isoformat(), "dryRun": dry_run, **entry}
    with open(HOME / "logs" / "doctor.log", "a") as out:
        out.write(json.dumps(entry) + "\n")


def apply_fix(problem, root=None):
    """Runs the one allowed fix for a problem. The shared host is never restarted here."""
    every = installs(root)
    install = next((i for i in every if i.name == problem["install"]), None)
    nova = next((i for i in every if i.name == "NOVA"), None)
    commands = {
        "start-timer": lambda: ["systemctl", "--user", "start", install.timer],
        "run-keepalive": lambda: ["systemctl", "--user", "start", "--no-block", install.service],
        "restart-batch": lambda: [str(install.path / "bin" / "safe-restart-batch.sh")],
        "start-auth": lambda: [str(nova.path / "bin" / "start-auth.sh")],
    }
    if (nova if problem["fix"] == "start-auth" else install) is None:
        return 1, f"no install found for {problem['fix']}"
    try:
        result = subprocess.run(commands[problem["fix"]](), capture_output=True, text=True, timeout=1800,
                                stdin=subprocess.DEVNULL)
    except (OSError, subprocess.TimeoutExpired) as error:
        return 1, str(error)
    return result.returncode, (result.stdout + result.stderr).strip()[-400:]


def notify(title, body):
    """Sends one HITL Notify through the HITL MCP server's stdio protocol, the same server Claude Code starts. Its
    command comes from ~/.claude.json and is never logged. On any failure the alert goes to logs/doctor-alerts.log
    and the caller tries again next tick."""
    try:
        server = json.loads((Path.home() / ".claude.json").read_text())["mcpServers"]["hitl"]
        env = dict(os.environ, **(server.get("env") or {}))
        proc = subprocess.Popen([server["command"], *server.get("args", [])], stdin=subprocess.PIPE,
                                stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, env=env, text=True)
        try:
            def send(message):
                proc.stdin.write(json.dumps(message) + "\n")
                proc.stdin.flush()

            def reply(want):
                end = time.time() + 30
                while time.time() < end:
                    ready, _, _ = select.select([proc.stdout], [], [], 1)
                    if ready:
                        line = proc.stdout.readline()
                        if not line:
                            return None
                        try:
                            message = json.loads(line)
                        except ValueError:
                            continue
                        if message.get("id") == want:
                            return message
                return None

            send({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {
                "protocolVersion": "2025-06-18", "capabilities": {},
                "clientInfo": {"name": "reviewd-doctor", "version": "1"}}})
            if not reply(1):
                raise RuntimeError("HITL server did not initialize")
            send({"jsonrpc": "2.0", "method": "notifications/initialized"})
            send({"jsonrpc": "2.0", "id": 2, "method": "tools/call", "params": {"name": "NameSession", "arguments": {
                "name": "Reviewd doctor",
                "objective": "Keep all Reviewd stores reviewing; alert only on what it cannot fix."}}})
            reply(2)
            send({"jsonrpc": "2.0", "id": 3, "method": "tools/call", "params": {"name": "Notify", "arguments": {
                "title": title, "body": body, "context": "Reviewd doctor (automatic, every 15 min)"}}})
            answer = reply(3)
            if not answer or answer.get("error") or (answer.get("result") or {}).get("isError"):
                raise RuntimeError("Notify was not accepted")
            return True
        finally:
            proc.terminate()
            try:
                proc.wait(timeout=10)
            except subprocess.TimeoutExpired:
                proc.kill()
    except Exception as error:  # an alert must never be lost silently
        with open(HOME / "logs" / "doctor-alerts.log", "a") as out:
            out.write(json.dumps({"t": datetime.datetime.now(datetime.timezone.utc).isoformat(), "title": title,
                                  "body": body, "error": str(error)}) + "\n")
        return False


def tick(now, probe, dry_run=False, root=None, state_path=None, notifier=None, fixer=None):
    notifier = notifier or notify
    fixer = fixer or (lambda problem: apply_fix(problem, root))
    state = load_state(state_path)
    found = fleet_problems(probe)
    install_found, failures, stall = survey(now, probe, state["memory"], root)
    found += install_found + (stall or [])
    seen_failures = [(name, signature(reason)) for name, reason in failures]
    # New kinds of failure: the first tick only learns what exists; later ticks alert once per new signature. A
    # signature is learned only once its alert went out, so a failed Notify is tried again next tick.
    if state["signatures"] is None:
        state["signatures"] = sorted({sig for _, sig in seen_failures})
    else:
        for name, sig in dict.fromkeys(seen_failures):
            if sig not in state["signatures"]:
                found.append({"key": f"{name}:new-failure:{sig[:80]}", "install": name, "kind": "new-failure",
                              "detail": f"new kind of review failure: {sig[:300]}", "fix": None, "signature": sig})
    restarts, restarted, alerts = 0, set(), []
    current = {p["key"] for p in found}
    # An install this tick could not inspect may still have its problems: unknown is not clear, so they and their attempt
    # counts are kept. Otherwise ticks alternating with a probe error would restart it forever without an alert.
    unknown = {p["install"] for p in found if p["kind"] == "doctor-error"}
    # The same for the fleet stall: a tick that could not read every store neither finds it nor clears it.
    kept = {STALL_KEY} if stall is None else set()
    for key in [k for k in state["problems"]
                if k not in current and k.split(":", 1)[0] not in unknown and k not in kept]:
        record({"key": key, "result": "cleared"}, dry_run)
        del state["problems"][key]
    for p in found:
        entry = state["problems"].setdefault(p["key"], {"first": now.isoformat(), "attempts": 0, "alerted": None})
        entry["detail"] = p["detail"]
        if p["fix"] and entry["attempts"] < MAX_FIX_ATTEMPTS:
            if p["fix"] == "restart-batch" and (p["install"] in restarted or restarts >= MAX_RESTARTS_PER_TICK):
                continue  # one restart per install per tick covers every problem it fixes; the rest wait a tick
            code, output = (0, "dry run") if dry_run else fixer(p)
            busy = p["fix"] == "restart-batch" and code == RESTART_BUSY
            entry["attempts"] += 0 if busy else 1
            if p["fix"] == "restart-batch":
                restarts += 1
                restarted.add(p["install"])
            record({"key": p["key"], "fix": p["fix"], "exit": code, "output": output, "busy": busy}, dry_run)
            continue
        age = now - (ts(entry["first"]) or now)
        due = (p["kind"] in ("new-failure", "memory-critical") or (p["fix"] is None and age >= ALERT_AFTER)
               or entry["attempts"] >= MAX_FIX_ATTEMPTS)
        if due and (not ts(entry["alerted"]) or now - ts(entry["alerted"]) >= REALERT):
            alerts.append((p, entry))
    if alerts:
        body = "\n".join(f"- **{p['install']}** {p['kind']}: {p['detail']}" for p, _ in alerts)
        body += "\n\nThe doctor already tried its safe fix where it has one. These need a person."
        sent = True if dry_run else notifier(f"Reviewd: {len(alerts)} problem(s) need you", body)
        for p, entry in alerts:
            record({"key": p["key"], "alert": sent}, dry_run)
            if sent and not dry_run:
                entry["alerted"] = now.isoformat()
    for p in found:
        if p.get("signature") and state["problems"][p["key"]]["alerted"] and p["signature"] not in state["signatures"]:
            state["signatures"].append(p["signature"])
    today = now.strftime("%Y-%m-%d")
    if now.hour >= DIGEST_HOUR and state["lastDigest"] != today:
        text = digest(now, probe, root)
        if dry_run:
            print(text)
        elif notifier("Reviewd daily digest", text):
            state["lastDigest"] = today
    if not dry_run:
        save_state(state, state_path)
    for p in found:
        print(f"{p['install']:34} {p['kind']:16} {p['detail']}")
    return 0


def digest(now, probe, root=None):
    since = now - datetime.timedelta(hours=24)
    lines, total, every, quarantined = [], 0, installs(root), False
    listed_after = now - QUARANTINE_LISTED
    for install in every:
        try:
            rows, best = read_db(install), {}
        except Exception as error:
            lines.append(f"- **{install.name}**: could not read its database ({type(error).__name__})")
            continue
        for key, row in rows:
            if key.startswith(ATTEMPTS) and row.get("startedAt"):
                k = (row.get("repository"), str(row.get("prId")), row.get("claimToken") or row.get("startedAt"))
                rank = (bool(row.get("finishedAt")), row.get("cleanupState") == "released")
                if k not in best or rank > best[k][0]:
                    best[k] = (rank, row)
        attempts = [row for _, row in best.values()]
        posted = sum(1 for r in attempts if r.get("stage") == "completed-verified"
                     and (ts(r.get("finishedAt")) or since) > since)
        failed = sum(1 for r in attempts if r.get("stage") == "failed-released"
                     and (ts(r.get("startedAt")) or since) > since)
        skipped = [f"{key.split('/')[-2]}#{key.split('/')[-1]} (head {str(row.get('head'))[:8]})"
                   for key, row in rows if key.startswith("reviewd/failure/")
                   and (row.get("count") or 0) >= QUARANTINE_AFTER
                   and (ts(row.get("at")) or listed_after) > listed_after]
        quarantined = quarantined or bool(skipped)
        total += posted
        if posted or failed or skipped:
            line = f"- **{install.name}**: {posted} posted"
            line += f", {failed} failed" if failed else ""
            line += f", skipped until next push: {', '.join(skipped)}" if skipped else ""
            lines.append(line)
    actions = []
    log = HOME / "logs" / "doctor.log"
    if log.exists():
        for raw in log.read_text().splitlines():
            try:
                entry = json.loads(raw)
            except ValueError:
                continue
            if (entry.get("fix") and not entry.get("dryRun") and not entry.get("busy")
                    and (ts(entry.get("t")) or since) > since):
                actions.append(f"{entry['key']} → {entry['fix']} (exit {entry.get('exit')})")
    text = f"**{total} reviews posted in the last 24 h** across {len(every)} stores.\n\n"
    text += "\n".join(lines) or "- no activity"
    if quarantined:
        text += ("\n\nA PR skipped until its next push failed the same way 3 times. To review it again anyway: "
                 "`doctor.py readmit <store> <PR id>`.")
    if actions:
        text += "\n\n**Fixes the doctor made:**\n" + "\n".join(f"- {a}" for a in actions[-10:])
    return text


def readmit(store, pr, now, root=None):
    """Lets the next pick review one PR again: deletes its failure records (the quarantine), and on a released
    attempt clears the head's reset count and stamps readmittedHead/readmittedAt, which pick and batch count like a
    push of that head. On 11-06, deleting failure records alone released 95 PRs the 11-05 quota outage had failed,
    and only 19 were reviewed: a head reset 3 times stays out, and so does a PR older than the age limit. An attempt
    still owned by a review is left alone. Returns one line per change."""
    install = next((i for i in installs(root) if store in (i.name, i.path.name)), None)
    if install is None:
        raise ValueError(f"no install named {store}")
    db = sqlite3.connect(install.db, timeout=30, isolation_level=None)
    changes = []
    try:
        db.execute("begin immediate")  # the batch writes these rows too
        for key, value in db.execute("select key, value from cache where key like 'reviewd/failure/%' "
                                     "or key like 'reviewd/review-attempt/%'").fetchall():
            if key.rsplit("/", 1)[-1] != pr:
                continue
            if key.startswith("reviewd/failure/"):
                db.execute("delete from cache where key = ?", (key,))
                changes.append(f"deleted {key}")
                continue
            attempt = json.loads(value)
            if attempt.get("stage") != "failed-released" or attempt.get("cleanupState") != "released":
                changes.append(f"left {key}: stage {attempt.get('stage')}, {attempt.get('cleanupState')}")
                continue
            resets = attempt.pop("resetCount", 0)
            if resets:
                attempt["resetCountBeforeReadmit"] = resets
            attempt["readmittedHead"] = attempt.get("headSha")
            attempt["readmittedAt"] = now.isoformat()
            db.execute("update cache set value = ? where key = ?", (json.dumps(attempt), key))
            changes.append(f"readmitted {key} (head {str(attempt.get('headSha'))[:8]}, resets {resets} -> 0)")
        db.execute("commit")
    except BaseException:
        if db.in_transaction:
            db.execute("rollback")
        raise
    finally:
        db.close()
    return changes


def report_readmit(store, pr, now, root=None):
    """Runs readmit and prints what it did. Exits 0 only when it stamped an attempt: deleting failure records alone
    leaves a PR older than the age limit out (what unquarantine reported as success on 11-06), so that exits 3."""
    changes = readmit(store, pr, now, root)
    for change in changes:
        print(change)
    if any(change.startswith("readmitted ") for change in changes):
        print("the next pick includes the PR again")
        return 0
    if changes:
        print("no released attempt to stamp, so its age clock was not restarted: "
              "the next pick still leaves it out while it is older than the age limit")
        return 3
    print("nothing to readmit")
    return 1


Scan = collections.namedtuple("Scan", "answers first lines")


class ShortTail(Exception):
    """Even the longest gateway tail starts inside the window: answers before it went unread."""


def provider(dest):
    """ADO or Bluebird: the shared quota a destination draws on, or None for any other. ADO's telemetry host
    (dc.services.visualstudio.com) is not ADO's quota, so it does not count."""
    dest = str(dest).lower()
    if dest == "agency.internal":
        return "Bluebird"
    if dest != "dc.services.visualstudio.com" and (dest == "dev.azure.com"
                                                   or dest.endswith((".dev.azure.com", ".visualstudio.com"))):
        return "ADO"
    return None


def scan(lines, since, now):
    """One pass over gateway log lines, each parsed once: the ADO and Bluebird 429/503 answers stamped from since to
    now by provider, the earliest stamp read, and how many lines were read. A line stamped after now (a skewed clock
    or a file from elsewhere) is no evidence of now, so it does not count."""
    answers, first, count = collections.Counter(), None, 0
    for line in lines:
        count += 1
        try:
            row = json.loads(line)
        except ValueError:
            continue
        stamp = ts(row.get("timestamp")) if isinstance(row, dict) else None
        if stamp is None:
            continue
        first = stamp if first is None else min(first, stamp)
        fields = row.get("fields")
        if (since <= stamp <= now and isinstance(fields, dict)
                and fields.get("message") == "proxy_response_evaluation" and fields.get("status") in (429, 503)
                and (name := provider(fields.get("dest")))):
            answers[name] += 1
    return Scan(answers, first, count)


def gateway_window(probe, since, now):
    """The scan of the shortest gateway tail that covers since to now: it holds the whole log (fewer lines than
    asked), reaches back before since, or already holds THROTTLED answers (the whole window holds at least as many).
    A tail whose oldest line is stamped exactly since does not cover it: lines with the same stamp may precede it.
    Raises ShortTail when even the last of GATEWAY_TAILS does none of these."""
    for tail in GATEWAY_TAILS:
        found = probe.gateway_log(tail, lambda lines: scan(lines, since, now))
        if found.lines < tail or (found.first and found.first < since) or sum(found.answers.values()) >= THROTTLED:
            return found
    reached = (f"its oldest line is stamped {found.first.astimezone(datetime.timezone.utc):%Y-%m-%dT%H:%M:%SZ}"
               if found.first else "none of its lines is stamped")
    raise ShortTail(f"the gateway's last {tail:,} log lines start inside the "
                    f"{int(THROTTLE_WINDOW.total_seconds() // 60)}-minute window ({reached}), so earlier answers "
                    "went unread")


def slow_until(path=None):
    """The end ADMISSION-SLOW names, or None when it is missing or unreadable. A byte order mark is allowed; a file
    that is not UTF-8 reads as no slow mode, so throttle replaces it."""
    try:
        return ts(Path(path or SLOW_FILE).read_text(encoding="utf-8-sig").split("\t", 1)[0].strip())
    except (OSError, ValueError):
        return None


def staging_dir(path):
    """Where publish stages path's new text: a directory of that flag's own, beside it so the replace stays on one
    filesystem. Only publish writes in it, so sweep can clear it without touching any other file, another store's flag
    beside this one included."""
    return path.with_name(f".{path.name}.staging")


def publish(path, text):
    """Replaces path with text in one step, through a staging file of this run's own in staging_dir(path): a reader
    sees the old file or the new one, and two runs never write the same staging file."""
    staging_dir(path).mkdir(exist_ok=True)
    handle, staging = tempfile.mkstemp(prefix=path.name + ".", suffix=".tmp", dir=staging_dir(path))
    try:
        with os.fdopen(handle, "w", encoding="utf-8") as out:
            out.write(text)
        os.chmod(staging, 0o644)
        os.replace(staging, path)
    except BaseException:
        with contextlib.suppress(OSError):
            os.unlink(staging)
        raise


def sweep(path):
    """Removes the files in staging_dir(path) older than STAGING_LEFT. A run stopped between mkstemp and the try that
    removes its file leaves one behind: a SIGTERM (a SystemExit) can land there, and a SIGKILL anywhere. Throttle sweeps
    under the lock, so no run is staging; the age spares a file a writer without the lock (no flock) is still writing.
    Blocking SIGTERM around mkstemp instead would be Linux-only (signal.pthread_sigmask) and miss a SIGKILL's file. A
    sweep that fails only warns: a leftover file is no reason to leave slow mode off."""
    try:
        with os.scandir(staging_dir(path)) as entries:
            for entry in entries:
                if time.time() - entry.stat(follow_symlinks=False).st_mtime > STAGING_LEFT.total_seconds():
                    os.unlink(entry.path)
    except FileNotFoundError:
        pass  # nothing staged yet, or a leftover already gone
    except OSError as error:
        print(f"slow mode's leftover staging files could not be swept: {error}", file=sys.stderr)


def throttle(now, answers, path=None):
    """Fleet slow mode: THROTTLED or more ADO and Bluebird 429/503 answers (counts by provider) set ADMISSION-SLOW to
    "<UTC until><tab><why>", until now + SLOW_FOR. The end only ever moves later. Fewer answers change nothing: the file
    simply expires. The why names providers, never a destination, which can carry credentials."""
    path = Path(path or SLOW_FILE)
    total = sum(answers.values())
    if total < THROTTLED:
        return None
    why = f"{total} upstream 429/503 ({', '.join(f'{name} {n}' for name, n in sorted(answers.items()))})"
    # The timer's run and a manual one must not both read the old end and let the earlier end win the replace. The lock
    # file is never deleted: a run that deleted it could lock a file the next run no longer finds.
    with open(path.with_name(path.name + ".lock"), "a") as lock:
        if fcntl:
            fcntl.flock(lock, fcntl.LOCK_EX)
        sweep(path)
        until = max(now + SLOW_FOR, slow_until(path) or now).astimezone(datetime.timezone.utc)
        publish(path, f"{until:%Y-%m-%dT%H:%M:%SZ}\t{why}\n")
    try:
        record({"key": "fleet:slow-mode:", "until": f"{until:%Y-%m-%dT%H:%M:%SZ}", "detail": why})
    except OSError as error:
        # Slow mode is already on; failing the run now would only report that it is not.
        print(f"slow mode is on, but doctor.log could not record it: {error}", file=sys.stderr)
    print(f"slow mode until {until:%Y-%m-%dT%H:%M:%SZ}: {why}")
    return until


def check(now, probe, root=None):
    """Read-only: prints every problem; exit 1 if any."""
    install_found, _, stall = survey(now, probe, load_state()["memory"], root)
    found = fleet_problems(probe) + install_found + (stall or [])
    for p in found:
        print(f"{p['install']:34} {p['kind']:16} {p['detail']}")
    print(f"problems: {len(found)}")
    return 1 if found else 0


def stopped(signum, frame):
    raise SystemExit(128 + signum)


def throttle_run(argv, now, probe):
    """doctor.py throttle [--from <file>]: reads the window, then sets slow mode when it is due."""
    source = argv[argv.index("--from") + 1] if "--from" in argv[:-1] else None
    since = now - THROTTLE_WINDOW
    try:
        if source:
            # A file counts only its last 5 minutes too, so a saved old log cannot start slow mode on stale evidence.
            # It is the whole log, so it needs no longer tail.
            with open(source, encoding="utf-8", errors="replace") as lines:
                found = scan(lines, since, now)
        else:
            found = gateway_window(probe, since, now)
    except (OSError, subprocess.SubprocessError, ShortTail, RuntimeError) as error:
        # ADMISSION-SLOW stays as it is: a held end still runs out, and no new one starts on no evidence. A
        # RuntimeError is a watchdog thread that could not start.
        why = f"{type(error).__name__}: {error}" + (f" {error.stderr}" if getattr(error, "stderr", None) else "")
        try:
            record({"key": "fleet:slow-mode:", "error": why[:600]})
        except OSError as failed:
            print(f"doctor.log could not record this: {failed}", file=sys.stderr)
        print(f"could not read the gateway log: {why}", file=sys.stderr)
        return 1
    throttle(now, found.answers)
    return 0


def main(argv):
    command = argv[1] if len(argv) > 1 else "check"
    now = datetime.datetime.now(datetime.timezone.utc)
    probe = Probe()
    if command == "readmit" and len(argv) == 4:
        return report_readmit(argv[2], argv[3], now)
    if command == "check":
        return check(now, probe)
    if command == "throttle":
        # systemd stops a run with SIGTERM. As SystemExit it unwinds through publish, which removes its staging file
        # (a later run's sweep removes one the signal left before publish's try).
        previous = signal.signal(signal.SIGTERM, stopped)
        try:
            return throttle_run(argv, now, probe)
        finally:
            signal.signal(signal.SIGTERM, previous)
    if command == "tick":
        return tick(now, probe, dry_run="--dry-run" in argv)
    if command == "digest":
        text = digest(now, probe)
        print(text)
        if "--dry-run" not in argv:
            notify("Reviewd daily digest", text)
        return 0
    print(__doc__)
    return 2


if __name__ == "__main__":
    sys.exit(main(sys.argv))
