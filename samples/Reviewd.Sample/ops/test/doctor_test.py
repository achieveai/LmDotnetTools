#!/usr/bin/env python3
"""Tests for ops/doctor.py over fixture installs (temp dirs with a cache-table database and logs).
  python3 samples/Reviewd.Sample/ops/test/doctor_test.py"""
import collections
import contextlib
import datetime
import importlib.util
import io
import json
import os
import shutil
import signal
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time
import tracemalloc
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
import doctor  # noqa: E402

NOW = datetime.datetime(2026, 10, 21, 12, 0, tzinfo=datetime.timezone.utc)
FINISHED = "Batch scheduling finished. OAuth callback remains running.\n"
POPEN = subprocess.Popen


def minutes(n):
    return datetime.timedelta(minutes=n)


def utcnow():
    return datetime.datetime.now(datetime.timezone.utc)


class FakeProbe(doctor.Probe):
    def __init__(self):
        self.pids, self.release, self.linked, self.timers, self.status = ["42"], "r2", "r2", True, {}
        self.hung = set()
        self.memory, self.disk, self.biggest = 20.0, 500.0, [("claude", 64709, 16.5), ("dotnet", 811, 2.3)]
        self.quota = 0

    def batch_pids(self, install):
        if install.name in self.hung:
            raise subprocess.TimeoutExpired("bash", 60)
        return self.pids

    def batch_release(self, pid):
        return self.release

    def linked_release(self, install):
        return self.linked

    def timer_active(self, name):
        return self.timers

    def http_status(self, url):
        return self.status.get(url, "200" if ":5000" in url else "405")

    def memory_available_gb(self):
        return self.memory

    def disk_free_gb(self):
        return self.disk

    def top_memory(self, count=3):
        return self.biggest[:count]

    def quota_errors(self):
        return self.quota


def make_install(root, name="reviewd-alpha", rows=(), batch_log="", keepalive_log=""):
    path = Path(root) / name
    for sub in ("bin", "data", "logs"):
        (path / sub).mkdir(parents=True, exist_ok=True)
    (path / "bin" / "env.sh").write_text("")
    db = sqlite3.connect(path / "data" / "reviews.db")
    db.execute("create table if not exists cache(key text primary key, value text)")
    db.executemany("insert or replace into cache values(?, ?)", [(k, json.dumps(v)) for k, v in rows])
    db.commit()
    db.close()
    (path / "logs" / "review-batch.log").write_text(batch_log)
    (path / "logs" / "keepalive.log").write_text(keepalive_log)
    return doctor.Install(path)


def picked(at, status=0):
    # What keep-alive's log holds for one pick: pick.sh's own status line for pr pick, then keep-alive's line.
    return f"pick exit={status}\n[{at.isoformat()}] pick.sh exit 0\n"


def kinds(found):
    return sorted(p["kind"] for p in found)


def owner(lapsed_minutes):
    return ("reviewd/slot-owner/X", {"state": "owned", "repository": "Org/P/R", "prId": "5", "slot": 1,
                                     "leaseExpiresAt": (NOW - minutes(lapsed_minutes)).isoformat()})


class Checks(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.root = self.tmp.name
        self.probe = FakeProbe()

    def tearDown(self):
        self.tmp.cleanup()

    def check(self, install, memory=None, now=NOW):
        return doctor.problems(doctor.facts(install, now, self.probe), now, {} if memory is None else memory)

    def test_a_healthy_install_has_no_problems(self):
        install = make_install(self.root, batch_log=FINISHED, keepalive_log=picked(NOW - minutes(10)))
        memory = {}
        self.assertEqual(self.check(install, memory), [])
        self.assertEqual(self.check(install, memory, NOW + minutes(30)), [])

    def test_a_finished_selection_with_no_pick_for_50_minutes_runs_keepalive_after_a_grace(self):
        install = make_install(self.root, batch_log=FINISHED, keepalive_log=picked(NOW - minutes(70)))
        memory = {}
        self.assertEqual(self.check(install, memory), [], "keep-alive gets 15 minutes to pick")
        found = self.check(install, memory, NOW + minutes(15))
        self.assertEqual(kinds(found), ["no-pick"])
        self.assertEqual(found[0]["fix"], "run-keepalive")

    def test_no_pick_during_slow_mode_is_not_a_missing_pick(self):
        install = make_install(self.root, batch_log=FINISHED, keepalive_log=picked(NOW - minutes(70)))
        memory, slow, file = {}, doctor.SLOW_FILE, Path(self.root) / "ADMISSION-SLOW"
        doctor.SLOW_FILE = file
        try:
            file.write_text("2026-10-21T12:20:00Z\t3 upstream 429/503 (ADO 3)\n")
            self.check(install, memory)
            self.assertEqual(self.check(install, memory, NOW + minutes(15)), [], "keep-alive picks nothing on purpose")
            self.assertEqual(kinds(self.check(install, memory, NOW + minutes(20))), ["no-pick"])
        finally:
            doctor.SLOW_FILE = slow

    def test_a_slow_mode_file_that_is_not_utf8_does_not_hide_a_missing_pick(self):
        install = make_install(self.root, batch_log=FINISHED, keepalive_log=picked(NOW - minutes(70)))
        memory, slow, file = {}, doctor.SLOW_FILE, Path(self.root) / "ADMISSION-SLOW"
        doctor.SLOW_FILE = file
        try:
            file.write_bytes(b"\xff\xfe garbage\n")
            self.check(install, memory)
            self.assertEqual(kinds(self.check(install, memory, NOW + minutes(15))), ["no-pick"])
        finally:
            doctor.SLOW_FILE = slow

    def test_a_pick_whose_pr_pick_failed_does_not_count_as_a_pick(self):
        # pick.sh exits 0 even when pr pick fails; only its "pick exit=0" line makes a pick.
        install = make_install(self.root, batch_log=FINISHED,
                               keepalive_log=picked(NOW - minutes(70)) + picked(NOW - minutes(10), status=1))
        memory = {}
        self.assertEqual(self.check(install, memory), [])
        self.assertEqual(kinds(self.check(install, memory, NOW + minutes(15))), ["no-pick"])

    def test_an_idle_queue_counts_as_finished_while_the_batch_keeps_running(self):
        # The batch never exits between selections: its idle line, not a shutdown, ends the selection. Hours of it
        # are never "no progress", so the doctor asks keep-alive to pick instead of restarting idle work.
        idle = ("Org/P/R #1: prepare, operation abc\n"
                "Batch scheduling finished: nothing left to start for this selection; polling for the next one. "
                "OAuth callback remains running.\n")
        install = make_install(self.root, batch_log=idle, keepalive_log=picked(NOW - minutes(10)))
        memory = {}
        self.assertEqual(self.check(install, memory, NOW), [])
        self.assertEqual(self.check(install, memory, NOW + minutes(30)), [])
        self.assertEqual(kinds(self.check(install, memory, NOW + minutes(180))), ["no-pick"])

    def test_no_progress_needs_two_hours_on_the_same_line_while_unfinished(self):
        install = make_install(self.root, batch_log="Org/P/R #1: prepare, operation abc\n")
        memory = {}
        self.assertEqual(self.check(install, memory, NOW), [])
        self.assertEqual(self.check(install, memory, NOW + minutes(119)), [])
        found = self.check(install, memory, NOW + minutes(121))
        self.assertEqual(kinds(found), ["no-progress"])
        self.assertEqual(found[0]["fix"], "restart-batch")

    def test_a_batch_that_stopped_before_its_first_scheduling_line_is_no_progress_after_two_hours(self):
        # The selection could not be read at start: scheduling stopped for good, but the process stays alive.
        stopped = ("OAuth webhook only; callback http://x. No daemon workers or sign-in routes.\n"
                   "Batch stopped: Could not find file 'selection.json'. OAuth callback remains running; no replay.\n"
                   "Scheduling stopped. OAuth callback remains running until explicit process shutdown.\n")
        install = make_install(self.root, batch_log=stopped)
        memory = {}
        self.assertEqual(self.check(install, memory, NOW), [])
        self.assertEqual(self.check(install, memory, NOW + minutes(119)), [], "a starting batch gets two hours")
        found = self.check(install, memory, NOW + minutes(121))
        self.assertEqual(kinds(found), ["no-progress"])
        self.assertEqual(found[0]["fix"], "restart-batch")
        self.assertIn("no scheduling line yet", found[0]["detail"])
        leased = make_install(self.root, "reviewd-leased", batch_log=stopped, rows=[owner(-130)])
        memory = {}
        self.assertEqual(self.check(leased, memory, NOW), [])
        self.assertEqual(self.check(leased, memory, NOW + minutes(121)), [], "a live lease is a working batch")

    def test_a_long_review_whose_lane_renews_its_lease_is_not_called_no_progress(self):
        # The review prints nothing while it runs, but its lane renews the slot's lease every 5 minutes.
        install = make_install(self.root, batch_log="Org/P/R #1: prepare, operation abc\n", rows=[owner(-130)])
        memory = {}
        self.assertEqual(self.check(install, memory, NOW), [])
        self.assertEqual(self.check(install, memory, NOW + minutes(121)), [])

    def test_an_unreadable_keepalive_time_is_ignored(self):
        install = make_install(self.root, batch_log=FINISHED,
                               keepalive_log="[garbage] pick.sh exit 0\n" + picked(NOW - minutes(10)))
        self.assertEqual(self.check(install, {}, NOW + minutes(30)), [])

    def test_a_store_that_cannot_be_read_is_its_own_problem(self):
        broken = make_install(self.root, "reviewd-broken")
        broken.db.write_text("not a database")
        hung = make_install(self.root, "reviewd-hung", batch_log=FINISHED)
        self.probe.hung.add("hung")
        healthy = make_install(self.root, "reviewd-ok", batch_log=FINISHED, keepalive_log=picked(NOW))
        found = [p for i in (broken, hung, healthy) for p in doctor.inspect(i, NOW, self.probe, {})[0]]
        self.assertEqual([(p["install"], p["kind"], p["fix"]) for p in found],
                         [("broken", "doctor-error", None), ("hung", "doctor-error", None)])
        self.assertIn("DatabaseError", found[0]["detail"])

    def test_a_slot_waiting_on_active_agents_is_only_flagged_as_runaway_after_three_hours(self):
        waiting = ("Reaper waiting on lapsed-lease slot Org/P/R#5/slot1: 1 descendant(s) still active "
                   "(agent-2=Running); left untouched (not frozen).\n")
        self.assertEqual(self.check(make_install(self.root, "reviewd-a", [owner(90)], waiting)), [])
        self.assertEqual(kinds(self.check(make_install(self.root, "reviewd-b", [owner(200)], waiting))),
                         ["runaway-agents"])

    def test_a_long_lapsed_slot_with_no_active_agents_is_a_failed_reset(self):
        busy = ("Reaper waiting on lapsed-lease slot Org/P/R#5/slot1: Host hierarchy is busy, so descendants are "
                "unknown; left untouched (not frozen).\n")
        self.assertEqual(self.check(make_install(self.root, "reviewd-a", [owner(59)], busy)), [])
        found = self.check(make_install(self.root, "reviewd-b", [owner(61)], busy))
        self.assertEqual(kinds(found), ["slot-not-reset"])
        self.assertIn("hierarchy is busy", found[0]["detail"])

    def test_a_review_in_flight_for_three_hours_is_reported(self):
        attempt = ("reviewd/review-attempt/x/7", {"repository": "Org/P/R", "prId": "7", "stage": "review-running",
                                                  "cleanupState": "owned",
                                                  "startedAt": (NOW - minutes(181)).isoformat()})
        self.assertEqual(kinds(self.check(make_install(self.root, rows=[attempt]))), ["long-review"])

    def test_a_batch_on_an_older_release_is_restarted(self):
        self.probe.release = "r1"
        found = self.check(make_install(self.root))
        self.assertEqual(kinds(found), ["stale-release"])
        self.assertEqual(found[0]["fix"], "restart-batch")

    def test_a_stopped_timer_is_started(self):
        self.probe.timers = False
        self.assertEqual([p["fix"] for p in self.check(make_install(self.root))], ["start-timer"])

    def test_auth_down_is_fixable_but_host_down_is_alert_only(self):
        self.probe.status = {"http://127.0.0.1:5000/": "000", "http://172.17.0.1:5206/api/auth/webhook/ado": "000"}
        found = {p["kind"]: p["fix"] for p in doctor.fleet_problems(self.probe)}
        self.assertEqual(found, {"host-down": None, "auth-down": "start-auth"})

    def test_low_memory_and_low_disk_are_alert_only_and_name_the_biggest_process(self):
        self.probe.memory, self.probe.disk = 4.2, 120.0
        found = {p["kind"]: p for p in doctor.fleet_problems(self.probe)}
        self.assertEqual({kind: p["fix"] for kind, p in found.items()}, {"low-memory": None, "low-disk": None})
        self.assertIn("4.2 GB", found["low-memory"]["detail"])
        self.assertIn("claude pid 64709 16.5 GB, dotnet pid 811 2.3 GB", found["low-memory"]["detail"])
        self.assertIn("120 GB", found["low-disk"]["detail"])

    def test_memory_below_three_gb_is_critical(self):
        self.probe.memory = 2.9
        self.assertEqual([p["kind"] for p in doctor.fleet_problems(self.probe)], ["memory-critical"])

    def test_reviews_that_start_but_never_finish_for_an_hour_are_a_fleet_problem_naming_quota_errors(self):
        self.probe.quota = 3
        found = doctor.stall_problems(NOW, [NOW - minutes(70)], [NOW - minutes(10), NOW - minutes(90)], self.probe)
        self.assertEqual([(p["kind"], p["fix"]) for p in found], [("no-reviews", None)])
        self.assertIn("since 2026-10-21 10:50Z, though 1 attempt(s) started after it", found[0]["detail"])
        self.assertIn("3 HTTP 402 errors", found[0]["detail"])

    def test_a_resumed_attempt_counts_as_one_start(self):
        row = {"repository": "R", "prId": "9", "claimToken": "t", "stage": "review-running",
               "startedAt": (NOW - minutes(20)).isoformat()}
        install = make_install(self.root, rows=[("reviewd/review-attempt/x/9", row),
                                                ("reviewd/attempt-history/x/9/t", row)])
        self.assertEqual(len(doctor.facts(install, NOW, self.probe)["started"]), 1)

    def test_the_newest_finish_in_any_store_counts(self):
        self.assertEqual(doctor.stall_problems(NOW, [NOW - minutes(120), NOW - minutes(10)], [NOW - minutes(20)],
                                               self.probe), [])

    def test_a_fleet_that_never_finished_a_review_counts_from_its_first_start(self):
        found = doctor.stall_problems(NOW, [], [NOW - minutes(70), NOW - minutes(5)], self.probe)
        self.assertEqual([p["kind"] for p in found], ["no-reviews"])
        self.assertIn("no review has finished in any store yet, though 2 attempt(s) started since 2026-10-21 10:50Z",
                      found[0]["detail"])
        self.assertEqual(doctor.stall_problems(NOW, [], [NOW - minutes(10)], self.probe), [])

    def test_quota_errors_counts_402_lines_only_in_the_end_of_the_host_log(self):
        home = doctor.HOME
        try:
            doctor.HOME = Path(self.root)
            self.assertEqual(doctor.Probe().quota_errors(), 0, "no host log yet")
            log = Path(self.root) / "logs" / "host-console.log"
            log.parent.mkdir()
            log.write_text("status PaymentRequired (Payment Required)\nok\nstatus PaymentRequired\n")
            self.assertEqual(doctor.Probe().quota_errors(), 2)
            log.write_text("status PaymentRequired\n" + "x" * (doctor.HOST_LOG_TAIL + 10))
            self.assertEqual(doctor.Probe().quota_errors(), 0, "an old 402 before the tail does not count")
            log.unlink()
            log.mkdir()
            self.assertEqual(doctor.Probe().quota_errors(), 0, "an unreadable path is not an error")
        finally:
            doctor.HOME = home

    def test_a_short_gap_or_an_idle_fleet_is_not_a_stall(self):
        self.assertEqual(doctor.stall_problems(NOW, [NOW - minutes(50)], [NOW - minutes(10)], self.probe), [])
        self.assertEqual(doctor.stall_problems(NOW, [NOW - minutes(70)], [NOW - minutes(80)], self.probe), [],
                         "nothing started since the last finished review: there is no work, not a stall")
        self.assertEqual(doctor.stall_problems(NOW, [], [], self.probe), [], "an empty fleet is not a stall")

    def test_enough_memory_and_disk_raise_nothing(self):
        self.probe.memory, self.probe.disk = 5.0, 150.0
        self.assertEqual(doctor.fleet_problems(self.probe), [])

    def test_start_auth_without_a_nova_install_fails_instead_of_crashing(self):
        make_install(self.root, "reviewd-alpha")
        code, output = doctor.apply_fix({"install": "fleet", "fix": "start-auth"}, self.root)
        self.assertEqual((code, output), (1, "no install found for start-auth"))

    def test_readmit_deletes_only_that_prs_failure_records(self):
        make_install(self.root, "reviewd-alpha", rows=[
            ("reviewd/failure/azure-devops/o/p/r/5", {"head": "h", "count": 3}),
            ("reviewd/failure/azure-devops/o/p/other/5", {"head": "h", "count": 1}),
            ("reviewd/failure/azure-devops/o/p/r/55", {"head": "h", "count": 3})])
        self.assertEqual(len(doctor.readmit("alpha", "5", NOW, self.root)), 2)
        self.assertEqual([key for key, _ in doctor.read_db(doctor.installs(self.root)[0])],
                         ["reviewd/failure/azure-devops/o/p/r/55"])
        with self.assertRaises(ValueError):
            doctor.readmit("missing", "5", NOW, self.root)

    def test_readmit_clears_the_resets_of_a_released_attempt_and_restarts_its_age_clock(self):
        released = {"stage": "failed-released", "cleanupState": "released", "headSha": "a" * 40, "resetCount": 3}
        install = make_install(self.root, "reviewd-alpha", rows=[
            ("reviewd/review-attempt/azure-devops/o/p/r/5", released),
            ("reviewd/review-attempt/azure-devops/o/p/r/55", released)])
        changes = doctor.readmit("alpha", "5", NOW, self.root)
        self.assertEqual(len(changes), 1)
        rows = dict(doctor.read_db(install))
        attempt = rows["reviewd/review-attempt/azure-devops/o/p/r/5"]
        self.assertNotIn("resetCount", attempt)
        self.assertEqual((attempt["resetCountBeforeReadmit"], attempt["readmittedHead"], attempt["readmittedAt"]),
                         (3, "a" * 40, NOW.isoformat()))
        self.assertEqual(rows["reviewd/review-attempt/azure-devops/o/p/r/55"], released, "another PR is untouched")

    def test_readmit_leaves_an_attempt_a_review_still_owns(self):
        # Only a released attempt is stamped: each half of the release alone is still a review's attempt.
        for name, stage, cleanup in [("running", "review-running", "owned"), ("releasing", "failed-released", "owned"),
                                     ("stage-only", "review-running", "released")]:
            with self.subTest(name):
                owned = {"stage": stage, "cleanupState": cleanup, "headSha": "a" * 40, "resetCount": 1}
                install = make_install(self.root, f"reviewd-{name}",
                                       rows=[("reviewd/review-attempt/azure-devops/o/p/r/5", owned)])
                changes = doctor.readmit(name, "5", NOW, self.root)
                self.assertEqual(changes,
                                 [f"left reviewd/review-attempt/azure-devops/o/p/r/5: stage {stage}, {cleanup}"])
                self.assertEqual(dict(doctor.read_db(install))["reviewd/review-attempt/azure-devops/o/p/r/5"], owned)

    def test_readmit_reports_success_only_when_it_restarted_the_age_clock(self):
        # 11-06: deleting failure records alone was reported as success, yet PRs older than the limit stayed out.
        failure = ("reviewd/failure/azure-devops/o/p/r/5", {"head": "a" * 40, "count": 3})
        attempt = {"stage": "failed-released", "cleanupState": "released", "headSha": "a" * 40}
        reviewed = {"stage": "completed-verified", "cleanupState": "released", "headSha": "b" * 40}
        for name, rows, code, said in [
                ("released", [failure, ("reviewd/review-attempt/azure-devops/o/p/r/5", attempt)], 0,
                 "the next pick includes the PR again"),
                ("verified", [failure, ("reviewd/review-attempt/azure-devops/o/p/r/5", reviewed)], 3,
                 "age clock was not restarted"),
                ("no-attempt", [failure], 3, "age clock was not restarted"),
                ("nothing", [], 1, "nothing to readmit")]:
            with self.subTest(name):
                make_install(self.root, f"reviewd-{name}", rows=rows)
                out = io.StringIO()
                with contextlib.redirect_stdout(out):
                    self.assertEqual(doctor.report_readmit(name, "5", NOW, self.root), code)
                self.assertIn(said, out.getvalue())


class Ticks(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.root = Path(self.tmp.name)
        self.probe = FakeProbe()
        make_install(self.root, "reviewd", batch_log=FINISHED, keepalive_log=picked(NOW))
        self.home = doctor.HOME
        doctor.HOME = self.root / "reviewd"
        self.state = self.root / "state.json"
        self.sent, self.fixed = [], []

    def tearDown(self):
        doctor.HOME = self.home
        self.tmp.cleanup()

    def tick(self, now):
        return doctor.tick(now, self.probe, root=self.root, state_path=self.state,
                           notifier=lambda title, body: self.sent.append((title, body)) or True,
                           fixer=lambda p: self.fixed.append(p["fix"]) or (0, "ok"))

    def test_a_fixable_problem_gets_two_fixes_then_one_alert_then_quiet_for_a_day(self):
        self.probe.timers = False
        early = NOW.replace(hour=1)
        for m in (0, 15, 30, 45):
            self.tick(early + minutes(m))
        self.assertEqual(self.fixed, ["start-timer", "start-timer"])
        self.assertEqual(len(self.sent), 1)
        self.assertIn("timer-inactive", self.sent[0][1])

    def test_an_unfixable_problem_alerts_after_thirty_minutes(self):
        self.probe.status = {"http://127.0.0.1:5000/": "000"}
        early = NOW.replace(hour=1)
        self.tick(early)
        self.tick(early + minutes(15))
        self.assertEqual(self.sent, [])
        self.tick(early + minutes(30))
        self.assertEqual(len(self.sent), 1)
        self.assertIn("host-down", self.sent[0][1])
        self.assertEqual(self.fixed, [], "the shared host is never restarted by the doctor")

    def test_low_memory_alerts_after_thirty_minutes_but_critical_memory_alerts_at_once(self):
        self.probe.memory = 4.0
        early = NOW.replace(hour=1)
        self.tick(early)
        self.assertEqual(self.sent, [])
        self.probe.memory = 2.5
        self.tick(early + minutes(15))
        self.assertEqual(len(self.sent), 1)
        self.assertIn("memory-critical", self.sent[0][1])
        self.assertIn("claude pid 64709", self.sent[0][1])
        self.assertEqual(self.fixed, [], "the doctor never kills a process to free memory")

    def test_a_fleet_wide_stall_alerts_after_thirty_minutes(self):
        early = NOW.replace(hour=1)
        self.stalled_nova(early)
        self.tick(early)
        self.assertEqual(self.sent, [])
        self.tick(early + minutes(30))
        self.assertEqual(len(self.sent), 1)
        self.assertIn("no-reviews", self.sent[0][1])

    def stalled_nova(self, at):
        make_install(self.root, "reviewd", batch_log=FINISHED, keepalive_log=picked(NOW), rows=[
            ("reviewd/attempt-history/x/1", {"repository": "R", "prId": "1", "stage": "completed-verified",
                                             "startedAt": (at - minutes(150)).isoformat(),
                                             "finishedAt": (at - minutes(120)).isoformat()}),
            ("reviewd/attempt-history/x/2", {"repository": "R", "prId": "2", "stage": "failed-released",
                                             "startedAt": (at - minutes(20)).isoformat()})])

    def test_a_store_that_cannot_be_read_neither_asserts_nor_clears_a_stall(self):
        early = NOW.replace(hour=1)
        self.stalled_nova(early)
        make_install(self.root, "reviewd-alpha", batch_log=FINISHED, keepalive_log=picked(NOW), rows=[
            ("reviewd/attempt-history/y/3", {"repository": "S", "prId": "3", "stage": "completed-verified",
                                             "startedAt": (early - minutes(30)).isoformat(),
                                             "finishedAt": (early - minutes(5)).isoformat()})])
        self.probe.hung.add("alpha")
        self.tick(early)
        self.assertNotIn(doctor.STALL_KEY, json.loads(self.state.read_text())["problems"],
                         "alpha's finish 5 minutes ago may be the one that shows the fleet works")
        (self.root / "reviewd-alpha" / "data" / "reviews.db").unlink()
        make_install(self.root, "reviewd-alpha", batch_log=FINISHED, keepalive_log=picked(NOW))
        self.probe.hung.clear()
        self.tick(early + minutes(15))
        self.probe.hung.add("alpha")
        self.tick(early + minutes(30))
        self.assertIn(doctor.STALL_KEY, json.loads(self.state.read_text())["problems"], "an unknown tick keeps it")
        self.assertEqual(self.sent, [])
        self.probe.hung.clear()
        self.tick(early + minutes(45))
        self.assertEqual(len(self.sent), 1, "30 minutes after the stall was first seen, despite the unknown tick")
        self.assertIn("no-reviews", self.sent[0][1])

    def test_check_prints_the_stall_and_its_quota_cause(self):
        self.stalled_nova(NOW)
        self.probe.quota = 7
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            code = doctor.check(NOW, self.probe, self.root)
        self.assertEqual(code, 1)
        self.assertIn("no-reviews", out.getvalue())
        self.assertIn("7 HTTP 402 errors", out.getvalue())

    def test_a_cleared_problem_is_forgotten(self):
        self.probe.timers = False
        early = NOW.replace(hour=1)
        self.tick(early)
        self.probe.timers = True
        self.tick(early + minutes(15))
        self.assertEqual(json.loads(self.state.read_text())["problems"], {})

    def test_the_first_tick_learns_failure_kinds_and_later_ones_alert_on_new_kinds(self):
        log = self.root / "reviewd" / "logs" / "review-batch.log"
        log.write_text("PR Org/P/R/1 requeued: Sandbox prepare failed (exit 1, operation aaaaaaaa11). "
                       "Existing ownership retained.\n" + FINISHED)
        early = NOW.replace(hour=1)
        self.tick(early)
        with open(log, "a") as out:
            out.write("PR Org/P/R/9 requeued: Sandbox prepare failed (exit 1, operation bbbbbbbb22). "
                      "Existing ownership retained.\n")
        self.tick(early + minutes(15))
        self.assertEqual(self.sent, [], "the same kind of failure on another PR is not new")
        with open(log, "a") as out:
            out.write("PR Org/P/R/2 held on lane 0: Gateway answered 401 for marketplace. Skipped.\n")
        self.tick(early + minutes(30))
        self.assertEqual(len(self.sent), 1)
        self.assertIn("Gateway answered N for marketplace", self.sent[0][1])

    def test_two_restart_problems_on_one_install_restart_it_once_per_tick(self):
        log = self.root / "reviewd" / "logs" / "review-batch.log"
        log.write_text("Org/P/R #1: prepare, operation abc\n")
        early = NOW.replace(hour=1)
        self.tick(early)
        self.probe.release = "r1"
        self.tick(early + minutes(121))
        self.assertEqual(self.fixed, ["restart-batch"], "stale-release and no-progress share one restart")
        attempts = {key.split(":")[1]: entry["attempts"]
                    for key, entry in json.loads(self.state.read_text())["problems"].items()}
        self.assertEqual(attempts, {"stale-release": 1, "no-progress": 0})

    def test_a_tick_that_cannot_inspect_an_install_keeps_its_restart_attempts(self):
        # A probe error is not a cleared problem. Ticks alternating with one must still reach the alert after two
        # restarts, not restart forever.
        log = self.root / "reviewd" / "logs" / "review-batch.log"
        log.write_text("Org/P/R #1: prepare, operation abc\n")
        early = NOW.replace(hour=1)
        self.tick(early)
        for m in (121, 136, 151, 166, 181):
            self.probe.hung = {"NOVA"} if m in (136, 166) else set()
            self.tick(early + minutes(m))
        self.assertEqual(self.fixed, ["restart-batch", "restart-batch"])
        self.assertTrue(any("no-progress" in body for _, body in self.sent))

    def test_a_restart_refused_because_another_one_runs_spends_no_attempt(self):
        self.probe.release = "r1"
        early = NOW.replace(hour=1)
        codes = []

        def fixer(problem):
            codes.append(problem["fix"])
            return (doctor.RESTART_BUSY, "another restart of this install is in progress") if len(codes) <= 3 \
                else (0, "ok")
        for m in (0, 15, 30, 45):
            doctor.tick(early + minutes(m), self.probe, root=self.root, state_path=self.state,
                        notifier=lambda title, body: self.sent.append(title) or True, fixer=fixer)
        self.assertEqual(len(codes), 4, "a busy restart is tried again next tick")
        self.assertEqual(self.sent, [], "and is never alerted as a failed fix")

    def test_a_new_failure_alert_that_could_not_be_sent_is_sent_next_tick(self):
        log = self.root / "reviewd" / "logs" / "review-batch.log"
        early = NOW.replace(hour=1)
        self.tick(early)
        with open(log, "a") as out:
            out.write("PR Org/P/R/2 held on lane 0: Gateway answered 401 for marketplace. Skipped.\n")
        results, titles = [False, True], []

        def notifier(title, body):
            titles.append(title)
            return results.pop(0) if results else True
        for m in (15, 30, 45):
            doctor.tick(early + minutes(m), self.probe, root=self.root, state_path=self.state, notifier=notifier,
                        fixer=lambda p: (0, "ok"))
        self.assertEqual(len(titles), 2, "failed at 15, sent at 30, learned by 45")

    def test_a_store_that_cannot_be_read_does_not_stop_the_tick(self):
        make_install(self.root, "reviewd-broken").db.write_text("not a database")
        early = NOW.replace(hour=1)
        self.tick(early)
        self.tick(early + minutes(30))
        self.assertEqual(len(self.sent), 1)
        self.assertIn("broken** doctor-error", self.sent[0][1])

    def test_a_failed_alert_is_retried_next_tick(self):
        self.probe.status = {"http://127.0.0.1:5000/": "000"}
        early = NOW.replace(hour=1)
        attempts = []
        notifier = lambda title, body: attempts.append(title) and False  # noqa: E731
        for m in (0, 30, 45):
            doctor.tick(early + minutes(m), self.probe, root=self.root, state_path=self.state, notifier=notifier,
                        fixer=lambda p: (0, "ok"))
        self.assertEqual(len(attempts), 2)

    def test_the_digest_is_sent_once_a_day_after_nine(self):
        self.tick(NOW.replace(hour=8, minute=50))
        self.tick(NOW.replace(hour=9, minute=5))
        self.tick(NOW.replace(hour=9, minute=20))
        self.assertEqual([title for title, _ in self.sent], ["Reviewd daily digest"])

    def test_the_digest_counts_reviews_posted_in_the_last_day_and_lists_skipped_prs(self):
        finished = (NOW - datetime.timedelta(hours=2)).isoformat()
        older = (NOW - datetime.timedelta(hours=30)).isoformat()
        make_install(self.root, "reviewd-alpha", rows=[
            ("reviewd/review-run/x/1", {"repository": "R", "prId": "1", "claimToken": "a", "startedAt": finished,
                                        "finishedAt": finished, "stage": "completed-verified"}),
            ("reviewd/review-attempt/x/1", {"repository": "R", "prId": "1", "claimToken": "a",
                                            "startedAt": finished, "finishedAt": finished,
                                            "stage": "completed-verified", "cleanupState": "released"}),
            ("reviewd/review-run/x/2", {"repository": "R", "prId": "2", "claimToken": "b", "startedAt": older,
                                        "finishedAt": older, "stage": "completed-verified"}),
            ("reviewd/failure/org/p/vgbackend/5787379", {"head": "abcdef1234", "count": 3, "signature": "s",
                                                         "at": finished}),
            ("reviewd/failure/org/p/vgbackend/5700000", {"head": "h", "count": 3, "signature": "s",
                                                         "at": (NOW - datetime.timedelta(days=8)).isoformat()})])
        text = doctor.digest(NOW, self.probe, self.root)
        self.assertIn("**1 reviews posted in the last 24 h**", text)
        self.assertIn("vgbackend#5787379 (head abcdef12)", text)
        self.assertNotIn("5700000", text, "a quarantine older than a week is not listed")
        self.assertIn("doctor.py readmit", text)


def gateway_line(at, dest=None, status=429):
    """One gateway log line stamped at; with a dest, a proxied answer with that status."""
    fields = {"message": "proxy_response_evaluation", "dest": dest, "port": 443, "status": status} if dest else {}
    return json.dumps({"timestamp": f"{at:%Y-%m-%dT%H:%M:%S.%fZ}", "level": "INFO", "fields": fields})


class Gateway:
    """Stands in for docker in Probe.gateway_log: `docker logs --tail N` becomes a Python child that prints text (or
    text(N)), pause seconds later more, then stderr on its stderr, then sleeps and exits with code. A text can be
    (line, repeat) pairs the child repeats, so a long log needs no long literal. Every other Popen argument passes
    through, so the probe's real streaming, watchdog and exit-code paths run. Each child is kept in procs."""

    def __init__(self, text, code=0, stderr="", sleep=0, more="", pause=0):
        self.text, self.code, self.stderr, self.sleep, self.tails = text, code, stderr, sleep, []
        self.more, self.pause, self.procs = more, pause, []

    def __call__(self, args, **kwargs):
        self.tails.append(int(args[args.index("--tail") + 1]))
        text = self.text(self.tails[-1]) if callable(self.text) else self.text
        parts = [(text, 1)] if isinstance(text, str) else text
        script = (f"import sys, time; out = sys.stdout; [out.write(line * n) for line, n in {parts!r}]; out.flush(); "
                  f"time.sleep({self.pause}); out.write({self.more!r}); out.flush(); err = sys.stderr; "
                  f"err.write({self.stderr!r}); err.flush(); time.sleep({self.sleep}); sys.exit({self.code})")
        # -S: no site, a third of the startup
        self.procs.append(POPEN([sys.executable, "-I", "-S", "-c", script], **kwargs))
        return self.procs[-1]


class Throttle(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.root = Path(self.tmp.name)
        (self.root / "logs").mkdir()
        self.slow = self.root / "ADMISSION-SLOW"
        self.saved = doctor.HOME, doctor.SLOW_FILE, doctor.Probe
        doctor.HOME, doctor.SLOW_FILE = self.root, self.slow

    def tearDown(self):
        doctor.HOME, doctor.SLOW_FILE, doctor.Probe = self.saved
        self.tmp.cleanup()

    def throttle(self, now, *answers):
        # Answers stamped at now, counted by the same scan the gateway's log goes through.
        lines = [gateway_line(now, dest, status) for dest, status in answers] + ["not json"]
        with contextlib.redirect_stdout(io.StringIO()):
            return doctor.throttle(now, doctor.scan(lines, now - doctor.THROTTLE_WINDOW, now).answers, self.slow)

    def main(self, *args, gateway=None):
        """doctor.py throttle with the real Probe, docker replaced by gateway. Returns the exit code and stderr; keeps
        stdout in self.out."""
        out, err = io.StringIO(), io.StringIO()
        try:
            with mock.patch.object(doctor.subprocess, "Popen", gateway or Gateway("")), \
                    contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
                code = doctor.main(["doctor.py", "throttle", *args])
        finally:
            self.out = out.getvalue()
        return code, err.getvalue()

    def logged(self):
        """The last line doctor.log recorded."""
        return json.loads((self.root / "logs" / "doctor.log").read_text().splitlines()[-1])

    def staged(self):
        """Every name beside the flag but its lock and the test's own: a staging file left behind would be one."""
        return sorted(p.name for p in self.root.iterdir()
                      if p.name not in ("ADMISSION-SLOW", "ADMISSION-SLOW.lock", "logs", "gateway.log"))

    def test_three_ado_or_bluebird_429_or_503_set_slow_mode_whose_end_only_moves_later(self):
        # Two, a 500 and ADO's telemetry host are not throttling.
        telemetry = [("dc.services.visualstudio.com", 429)] * 5
        self.assertIsNone(self.throttle(NOW, ("dev.azure.com", 429), ("agency.internal", 503),
                                        ("dev.azure.com", 500), *telemetry))
        self.assertFalse(self.slow.exists())
        three = [("dev.azure.com", 429), ("o365exchange.visualstudio.com", 429), ("agency.internal", 503)]
        self.assertEqual(self.throttle(NOW, *three), NOW + doctor.SLOW_FOR)
        self.assertEqual(self.slow.read_text(), "2026-10-21T12:30:00Z\t3 upstream 429/503 (ADO 2, Bluebird 1)\n")
        self.assertNotIn("visualstudio", (self.root / "logs" / "doctor.log").read_text(),
                         "a destination can carry credentials, so only provider counts are written")
        # A run that would end sooner keeps the later end; an unreadable file is replaced.
        self.assertEqual(self.throttle(NOW - minutes(10), *three), NOW + doctor.SLOW_FOR)
        self.slow.write_text("garbage\n")
        self.assertEqual(self.throttle(NOW - minutes(10), *three), NOW + minutes(20))

    def test_only_answers_stamped_in_the_last_five_minutes_count(self):
        def line(minutes_ago):
            return gateway_line(NOW - minutes(minutes_ago), "agency.internal", 503)
        found = doctor.scan([line(6), line(5), line(1), line(0), "not json", "[]", "{}", '{"timestamp": "x"}',
                             json.dumps({"timestamp": NOW.isoformat(), "fields": ["dev.azure.com", 429]})],
                            NOW - doctor.THROTTLE_WINDOW, NOW)
        self.assertEqual(found, (collections.Counter(Bluebird=3), NOW - minutes(6), 9))

    def test_an_answer_stamped_after_now_does_not_count(self):
        future = [gateway_line(NOW + minutes(1), "dev.azure.com", 429)] * 3
        self.assertEqual(doctor.scan(future, NOW - doctor.THROTTLE_WINDOW, NOW).answers, {})

    def test_a_from_file_counts_only_its_last_five_minutes_and_reads_past_bytes_that_are_not_utf8(self):
        def file(minutes_ago):
            lines = "".join(gateway_line(utcnow() - minutes(minutes_ago), "agency.internal", 503) + "\n"
                            for _ in range(3))
            path = self.root / f"gateway-{minutes_ago}.log"
            path.write_bytes(b"\x81\xff not UTF-8\n" + lines.encode())
            return str(path)
        self.assertEqual(self.main("--from", file(10)), (0, ""))
        self.assertFalse(self.slow.exists())
        self.assertEqual(self.main("--from", file(1)), (0, ""))
        self.assertTrue(self.slow.read_text().endswith("\t3 upstream 429/503 (Bluebird 3)\n"))
        self.assertEqual(self.main("--from", str(self.root / "missing.log"))[0], 1)

    def test_a_gateway_read_that_fails_exits_1_and_leaves_slow_mode_as_it_is(self):
        class Hung(FakeProbe):
            def gateway_log(self, tail, read):
                raise subprocess.TimeoutExpired("docker", 60)
        self.slow.write_text("2026-10-21T12:30:00Z\tearlier\n")
        doctor.Probe = Hung
        code, err = self.main()
        self.assertEqual(code, 1)
        self.assertIn("TimeoutExpired", err)
        self.assertEqual(self.slow.read_text(), "2026-10-21T12:30:00Z\tearlier\n")

    def throttled_log(self, noise="docker noise"):
        now = utcnow()
        lines = [gateway_line(now - minutes(10), "dev.azure.com", 429), *([noise] if noise else []),
                 gateway_line(now - minutes(1), "dc.services.visualstudio.com", 429),
                 gateway_line(now - minutes(1), "dev.azure.com", 500), gateway_line(now - minutes(1), "dev.azure.com"),
                 gateway_line(now - minutes(1), "Org.VisualStudio.com", 503),
                 gateway_line(now - minutes(1), "agency.internal", 429)]
        return "\n".join(lines) + "\n"

    def test_the_real_probe_streams_the_gateway_log_into_slow_mode(self):
        before, gateway = utcnow(), Gateway(self.throttled_log())
        self.assertEqual(self.main(gateway=gateway), (0, ""))
        after = utcnow()
        self.assertEqual(gateway.tails, [10000], "a log shorter than the tail is the whole log")
        end, why = self.slow.read_text().split("\t")
        self.assertEqual(why, "3 upstream 429/503 (ADO 2, Bluebird 1)\n")
        self.assertTrue(before + doctor.SLOW_FOR - datetime.timedelta(seconds=1) <= doctor.ts(end)
                        <= after + doctor.SLOW_FOR, end)
        self.assertIn("ADO 2, Bluebird 1", self.out)
        for host in ("azure", "visualstudio", "agency.internal"):
            self.assertNotIn(host, self.out.lower(), "a destination can carry credentials, so stdout names none")

    def test_slow_mode_is_recorded_in_doctor_log_with_the_files_end_and_the_counts_by_provider(self):
        self.assertEqual(self.main(gateway=Gateway(self.throttled_log())), (0, ""))
        line = (self.root / "logs" / "doctor.log").read_text().splitlines()[-1]
        entry = json.loads(line)
        self.assertIsNotNone(doctor.ts(entry.pop("t")))
        self.assertEqual(entry, {"dryRun": False, "key": "fleet:slow-mode:",
                                 "until": self.slow.read_text().split("\t")[0],
                                 "detail": "3 upstream 429/503 (ADO 2, Bluebird 1)"})
        for host in ("azure", "visualstudio", "agency.internal"):
            self.assertNotIn(host, line.lower(), "a destination can carry credentials, so doctor.log names none")

    def test_a_docker_run_that_exits_nonzero_is_a_failed_read_whatever_it_printed(self):
        self.slow.write_text("2026-10-21T12:30:00Z\tearlier\n")
        code, err = self.main(gateway=Gateway(self.throttled_log(noise=None), code=1,
                                              stderr="Error response from daemon: x\n"))
        self.assertEqual(code, 1)
        self.assertIn("CalledProcessError", err)
        self.assertTrue(err.rstrip().endswith("exit status 1. docker: the daemon refused the request"), err[-200:])
        self.assertEqual(self.slow.read_text(), "2026-10-21T12:30:00Z\tearlier\n")
        self.assertIn("CalledProcessError", (self.root / "logs" / "doctor.log").read_text())

    def test_a_failed_read_names_its_exit_status_and_a_fixed_diagnostic_never_a_line_it_read(self):
        # Nova's gateway prints lines that are not JSON, one can name a destination, and the gateway's own error starts
        # "Error:". Only the start of docker's last line picks a fixed text; the line itself goes nowhere.
        failed = ("CalledProcessError: Command '['docker', 'logs', '--tail', '10000', "
                  "'lmdotnettools-gateway-gateway-1']' returned non-zero exit status 1.")
        banner = "gateway banner dev.azure.com\n"
        for name, text, stderr, said in [
                ("no such container", banner,
                 "Error response from daemon: No such container: lmdotnettools-gateway-gateway-1\n",
                 " docker: no such container"),
                ("another daemon error", banner, "Error response from daemon: dev.azure.com x\n",
                 " docker: the daemon refused the request"),
                ("no daemon", banner,
                 "Cannot connect to the Docker daemon at unix:///var/run/docker.sock. dev.azure.com?\n",
                 " docker: cannot connect to the daemon"),
                ("a banner and no error of docker's", banner, "", ""),
                ("the gateway's own error, last", gateway_line(NOW) + "\n",
                 "Error: dev.azure.com/org refused: 401\n", ""),
                ("the gateway's own error, then a row", "Error: dev.azure.com refused\n" + gateway_line(NOW) + "\n",
                 "", "")]:
            with self.subTest(name):
                self.slow.write_text("2026-10-21T12:30:00Z\tearlier\n")
                code, err = self.main(gateway=Gateway(text, code=1, stderr=stderr))
                self.assertEqual(code, 1)
                self.assertEqual(self.logged()["error"], failed + said)
                self.assertEqual(err, f"could not read the gateway log: {failed}{said}\n")
                for sink in ((self.root / "logs" / "doctor.log").read_text(), err):
                    for gateway_text in ("banner", "azure", "refused:", "401", "docker.sock", "No such"):
                        self.assertNotIn(gateway_text, sink)
                self.assertEqual(self.slow.read_text(), "2026-10-21T12:30:00Z\tearlier\n")

    def test_docker_stderr_lines_are_read_and_counted_with_its_stdout(self):
        # --tail counts the lines of both streams, so 3 lines on stdout and 1 on stderr are a full tail of 4.
        def lines(*dests):
            return "".join(gateway_line(utcnow() - minutes(0.5), dest, 503) + "\n" for dest in dests)
        for name, stderr, tails, why in [
                ("an answer on stderr counts", lines("dev.azure.com"), [4], "3 upstream 429/503 (ADO 1, Bluebird 2)"),
                ("a full tail is read again", lines(None), [4, 8], None)]:
            with self.subTest(name):
                self.slow.write_text("2026-10-21T12:30:00Z\tearlier\n")
                gateway = Gateway(lines("agency.internal", "agency.internal", None), stderr=stderr)
                with mock.patch.object(doctor, "GATEWAY_TAILS", (4, 8)):
                    self.assertEqual(self.main(gateway=gateway), (0, ""))
                self.assertEqual(gateway.tails, tails)
                self.assertTrue(self.slow.read_text().endswith(f"\t{why or 'earlier'}\n"))

    def test_a_watchdog_that_cannot_start_kills_docker_and_is_a_failed_read(self):
        # Docker hangs before it prints: no closed pipe ends it, only a kill.
        self.slow.write_text("2026-10-21T12:30:00Z\tearlier\n")
        started = time.monotonic()
        with mock.patch.object(doctor.threading.Timer, "start", side_effect=RuntimeError("can't start new thread")):
            code, err = self.main(gateway=Gateway("", sleep=10))
        self.assertLess(time.monotonic() - started, 5, "docker was killed, not waited for")
        self.assertEqual(code, 1)
        self.assertIn("could not read the gateway log: RuntimeError: can't start new thread", err)
        self.assertEqual(self.logged()["error"], "RuntimeError: can't start new thread")
        self.assertEqual(self.slow.read_text(), "2026-10-21T12:30:00Z\tearlier\n")

    def test_a_sigterm_while_the_watchdog_is_built_kills_a_hung_docker(self):
        # The signal arrives as the throttle's SystemExit. Raised outside the guard, Popen's exit would wait on docker.
        gateway = Gateway("", sleep=10)
        started = time.monotonic()
        with mock.patch.object(doctor.subprocess, "Popen", gateway), \
                mock.patch.object(doctor.threading, "Timer", side_effect=SystemExit(143)), \
                self.assertRaises(SystemExit) as stopped:
            doctor.Probe().gateway_log(4, lambda lines: sum(1 for _ in lines))
        self.assertLess(time.monotonic() - started, 2, "docker was killed, not waited for")
        self.assertEqual(stopped.exception.code, 143)
        self.assertIsNotNone(gateway.procs[0].poll(), "docker is gone")

    def test_the_probe_reads_each_line_as_docker_prints_it(self):
        # A probe that buffered docker's output would hand over the first line only when docker exits.
        arrived = []

        def read(lines):
            for _ in lines:
                arrived.append(time.monotonic())
            return len(arrived)
        gateway = Gateway(gateway_line(NOW, "agency.internal", 503) + "\n", more=gateway_line(NOW) + "\n", pause=0.5)
        with mock.patch.object(doctor.subprocess, "Popen", gateway):
            self.assertEqual(doctor.Probe().gateway_log(4, read), 2)
        self.assertGreaterEqual(time.monotonic() - arrived[0], 0.3)

    def test_a_32_mib_line_with_no_newline_is_never_held_whole(self):
        # It is read GATEWAY_LINE characters at a time: one line that is no row, the rest of it skipped unread.
        since, long = NOW - doctor.THROTTLE_WINDOW, 3 * doctor.GATEWAY_LINE

        def read(gateway):
            """The scan or the error of one read, and the most memory it held at once."""
            found = error = None
            tracemalloc.start()
            try:
                with mock.patch.object(doctor.subprocess, "Popen", gateway):
                    found = doctor.Probe().gateway_log(4, lambda lines: doctor.scan(lines, since, NOW))
            except subprocess.CalledProcessError as failed:
                error = failed
            finally:
                peak = tracemalloc.get_traced_memory()[1]
                tracemalloc.stop()
            return found, error, peak
        found, error, peak = read(Gateway([("x", 32 * 2**20)], code=1))
        # About 3 MiB on Python 3.11 and 3.12; read whole, the line alone is 32 MiB.
        self.assertLess(peak, 5 * 2**20)
        self.assertIsNone(error.stderr, "not docker's error")
        with self.subTest("a long last line of docker's is named by its start alone"):
            error = read(Gateway([("Error response from daemon: ", 1), ("x", long)], code=1))[1]
            self.assertEqual(error.stderr, "docker: the daemon refused the request")
        with self.subTest("the line after it is a line of its own"):
            found = read(Gateway([("x", long), ("\n" + gateway_line(NOW, "agency.internal", 503) + "\n", 1)]))[0]
            self.assertEqual(found, (collections.Counter(Bluebird=1), NOW, 2))

    def test_a_full_tail_whose_oldest_line_is_stamped_at_the_window_start_is_read_again(self):
        # Another line stamped exactly at the start can precede the tail.
        since = NOW - doctor.THROTTLE_WINDOW
        log = [gateway_line(since, "agency.internal", 503), gateway_line(since),
               *[gateway_line(since + minutes(1), "agency.internal", 503)] * 2, gateway_line(NOW)]
        gateway = Gateway(lambda tail: "".join(line + "\n" for line in log[-tail:]))
        with mock.patch.object(doctor.subprocess, "Popen", gateway), \
                mock.patch.object(doctor, "GATEWAY_TAILS", (4, 8)):
            found = doctor.gateway_window(doctor.Probe(), since, NOW)
        self.assertEqual(gateway.tails, [4, 8])
        self.assertEqual(found, (collections.Counter(Bluebird=3), since, 5))

    def test_a_10000_line_tail_inside_the_window_is_read_again_as_50000_lines(self):
        # At the production tails: the first tail is all in the last minute and holds 2 answers; the longer one is the
        # whole log, 50 older lines more, and they hold the third.
        now = utcnow()
        recent, older = now - minutes(0.5), now - minutes(3)
        tail = [(gateway_line(recent) + "\n", 9998), (gateway_line(recent, "dev.azure.com") + "\n", 2)]
        before = [(gateway_line(older) + "\n", 49), (gateway_line(older, "agency.internal", 503) + "\n", 1)]
        gateway = Gateway(lambda n: tail if n == 10000 else before + tail)
        started = time.monotonic()
        self.assertEqual(self.main(gateway=gateway), (0, ""))
        self.assertLess(time.monotonic() - started, 5)
        self.assertEqual(gateway.tails, [10000, 50000])
        self.assertTrue(self.slow.read_text().endswith("\t3 upstream 429/503 (ADO 2, Bluebird 1)\n"))

    def test_a_docker_run_that_hangs_is_killed_and_is_a_failed_read(self):
        self.slow.write_text("2026-10-21T12:30:00Z\tearlier\n")
        started = time.monotonic()
        with mock.patch.object(doctor, "GATEWAY_TIMEOUT", 1):
            code, err = self.main(gateway=Gateway(self.throttled_log(), sleep=30))
        self.assertLess(time.monotonic() - started, 5)
        self.assertEqual(code, 1)
        self.assertIn("TimeoutExpired", err)
        self.assertEqual(self.slow.read_text(), "2026-10-21T12:30:00Z\tearlier\n")

    def test_a_tail_that_starts_inside_the_window_is_read_again_longer_and_fails_if_that_does_too(self):
        def log(answers, lines=None, oldest=0.5):
            # tail lines (or lines), the first stamped oldest minutes ago, the rest 30 s ago; the first answers of
            # them are Bluebird 503s.
            def text(tail):
                now = utcnow()
                return "".join(gateway_line(now - minutes(oldest if i == 0 else 0.5),
                                            "agency.internal" if i < answers else None, 503) + "\n"
                               for i in range(tail if lines is None else lines))
            return text
        for name, gateway, code, tails, why in [
                ("short", Gateway(log(2)), 1, [4, 8], None),
                ("enough answers", Gateway(log(3)), 0, [4], "3 upstream 429/503 (Bluebird 3)"),
                ("whole log", Gateway(log(2, lines=3)), 0, [4], None),
                ("reaches the window start", Gateway(log(2, oldest=6)), 0, [4], None)]:
            with self.subTest(name):
                self.slow.write_text("2026-10-21T12:30:00Z\tearlier\n")
                with mock.patch.object(doctor, "GATEWAY_TAILS", (4, 8)):
                    result, err = self.main(gateway=gateway)
                self.assertEqual((result, gateway.tails), (code, tails))
                if code:
                    self.assertIn("ShortTail: the gateway's last 8 log lines start inside the 5-minute window", err)
                    self.assertTrue(self.logged()["error"].startswith("ShortTail: the gateway's last 8 log lines"),
                                    "doctor.log records the failed read")
                self.assertTrue(self.slow.read_text().endswith(f"\t{why or 'earlier'}\n"))

    def test_a_full_tail_with_no_stamped_line_is_read_again_and_fails_if_that_is_too(self):
        # A tail that names no time says nothing of where the window starts, so it never covers it.
        self.slow.write_text("2026-10-21T12:30:00Z\tearlier\n")
        unstamped = [(json.dumps({"level": "INFO", "fields": {"message": "x"}}) + "\n", 1), ("not json\n", 1),
                     ('{"timestamp": "x"}\n', 1)]
        gateway = Gateway(lambda tail: unstamped + [("{}\n", tail - 3)])
        with mock.patch.object(doctor, "GATEWAY_TAILS", (4, 8)):
            code, err = self.main(gateway=gateway)
        self.assertEqual((code, gateway.tails), (1, [4, 8]))
        self.assertEqual(self.logged(), {"t": self.logged()["t"], "dryRun": False, "key": "fleet:slow-mode:",
                                         "error": "ShortTail: the gateway's last 8 log lines start inside the 5-minute "
                                                  "window (none of its lines is stamped), so earlier answers went "
                                                  "unread"})
        self.assertEqual(self.slow.read_text(), "2026-10-21T12:30:00Z\tearlier\n")

    def test_a_slow_mode_file_that_is_not_utf8_is_no_slow_mode_and_is_replaced(self):
        self.slow.write_bytes(b"\xff\xfe garbage\n")
        self.assertIsNone(doctor.slow_until(self.slow))
        self.assertEqual(self.throttle(NOW, *[("dev.azure.com", 429)] * 3), NOW + doctor.SLOW_FOR)
        self.assertEqual(doctor.slow_until(self.slow), NOW + doctor.SLOW_FOR)

    def test_a_slow_mode_file_with_a_byte_order_mark_is_read(self):
        self.slow.write_bytes(b"\xef\xbb\xbf2026-10-21T12:20:00Z\tx\n")
        self.assertEqual(doctor.slow_until(self.slow), NOW + minutes(20))

    def test_each_run_stages_its_own_file_and_leaves_none_behind(self):
        self.throttle(NOW, *[("agency.internal", 503)] * 3)
        self.assertEqual(self.staged(), [])
        for error in (OSError("disk full"), KeyboardInterrupt()):
            with self.subTest(type(error).__name__), mock.patch.object(doctor.os, "replace", side_effect=error), \
                    self.assertRaises(type(error)):
                self.throttle(NOW, *[("agency.internal", 503)] * 3)
            self.assertEqual(self.staged(), [], "a failed or interrupted publish removes its staging file")

    def test_a_staging_file_a_failed_publish_cannot_remove_stays_and_the_next_run_still_publishes(self):
        # Cleanup is best effort: its own failure is ignored, so the replace's error is the one raised.
        self.slow.write_text("2026-10-21T12:10:00Z\tearlier\n")
        full = OSError(28, "No space left on device")
        with mock.patch.object(doctor.os, "replace", side_effect=full), \
                mock.patch.object(doctor.os, "unlink", side_effect=PermissionError(13, "Permission denied")), \
                self.assertRaises(OSError) as raised:
            self.throttle(NOW, *[("agency.internal", 503)] * 3)
        self.assertIs(raised.exception, full)
        self.assertEqual(self.slow.read_text(), "2026-10-21T12:10:00Z\tearlier\n")
        [left] = self.staged()
        self.assertRegex(left, r"^ADMISSION-SLOW\.\w{8}\.tmp$")
        # The next run publishes beside it and leaves it: nothing deletes a file by its name.
        self.assertEqual(self.throttle(NOW, *[("agency.internal", 503)] * 3), NOW + doctor.SLOW_FOR)
        self.assertEqual(self.slow.read_text(), "2026-10-21T12:30:00Z\t3 upstream 429/503 (Bluebird 3)\n")
        self.assertEqual(self.staged(), [left])

    def test_a_mkstemp_that_fails_raises_its_error_keeps_the_flag_and_holds_no_later_stop(self):
        # No staging name exists yet, so there is nothing to remove, and the hold must not outlive the call.
        self.slow.write_text("2026-10-21T12:10:00Z\tearlier\n")
        full = OSError(28, "No space left on device")
        with mock.patch.object(doctor.tempfile, "mkstemp", side_effect=full), self.assertRaises(OSError) as raised:
            self.throttle(NOW, *[("agency.internal", 503)] * 3)
        self.assertIs(raised.exception, full)
        self.assertEqual(self.slow.read_text(), "2026-10-21T12:10:00Z\tearlier\n")
        self.assertEqual(self.staged(), [])
        self.assertIsNone(doctor.held)
        with self.assertRaises(SystemExit) as stopped:
            doctor.stopped(signal.SIGTERM, None)
        self.assertEqual(stopped.exception.code, 128 + signal.SIGTERM, "a later stop exits at once")
        self.assertEqual(self.throttle(NOW, *[("agency.internal", 503)] * 3), NOW + doctor.SLOW_FOR)
        self.assertEqual(self.slow.read_text(), "2026-10-21T12:30:00Z\t3 upstream 429/503 (Bluebird 3)\n")

    def test_two_flags_in_one_folder_both_publish_whichever_runs_first(self):
        # REVIEWD_SLOW_FILE can name any file beside another store's flag, a name publish once staged under included.
        for other in (".ADMISSION-SLOW.staging", "ADMISSION-SLOW.abcdefgh.tmp"):
            for first in ("this store", "the other"):
                with self.subTest(other=other, first=first):
                    folder = Path(tempfile.mkdtemp(dir=self.root))
                    flags = [folder / "ADMISSION-SLOW", folder / other][::1 if first == "this store" else -1]
                    published = []
                    for flag in flags:
                        try:
                            with contextlib.redirect_stdout(io.StringIO()):
                                doctor.throttle(NOW, collections.Counter(Bluebird=3), flag)
                            published.append(flag.name)
                        except OSError as error:
                            published.append(f"{flag.name}: {error!r}")
                    self.assertEqual(published, [flag.name for flag in flags])
                    self.assertEqual([doctor.slow_until(flag) for flag in flags], [NOW + doctor.SLOW_FOR] * 2)

    def test_a_run_deletes_no_file_but_its_own_another_stores_aged_flag_included(self):
        # Another store's flag can sit beside this one or in any folder, under any name, a staging file's shape
        # included. A 30-minute flag is old while it is still on.
        aged = time.time() - 3600
        (self.root / ".ADMISSION-SLOW.staging").mkdir()
        others = [self.root / name for name in ("ADMISSION-SLOW.nova.tmp", "ADMISSION-SLOW.abcdefgh.tmp", "OTHER-SLOW",
                                                ".ADMISSION-SLOW.staging/ADMISSION-SLOW.qwertyui.tmp",
                                                ".ADMISSION-SLOW.staging/OTHER-SLOW")]
        for other in others:
            other.write_text("2026-10-21T12:40:00Z\tanother store's\n")
            os.utime(other, (aged, aged))
        self.assertEqual(self.throttle(NOW, *[("agency.internal", 503)] * 3), NOW + doctor.SLOW_FOR)
        self.assertEqual([other.name for other in others if not other.exists()], [], "none was deleted")
        for other in others:
            self.assertEqual(other.read_text(), "2026-10-21T12:40:00Z\tanother store's\n", other.name)

    def test_a_link_beside_the_flag_is_never_followed_and_what_it_names_is_kept(self):
        # Neither a folder link at the name publish once staged under nor a file link shaped like a staging file.
        outside = self.root / "outside"
        outside.mkdir()
        aged = time.time() - 3600
        kept = {outside / "ADMISSION-SLOW.qwertyui.tmp": "kept\n", outside / "other": "kept\n"}
        for file, text in kept.items():
            file.write_text(text)
            os.utime(file, (aged, aged))
        links = [self.root / ".ADMISSION-SLOW.staging", self.root / "ADMISSION-SLOW.abcdefgh.tmp"]
        try:
            os.symlink(outside, links[0], target_is_directory=True)
            os.symlink(outside / "other", links[1])
        except (OSError, NotImplementedError) as error:
            self.skipTest(f"this account cannot make symlinks: {error}")
        self.assertEqual(self.throttle(NOW, *[("agency.internal", 503)] * 3), NOW + doctor.SLOW_FOR)
        self.assertEqual({file: file.read_text() for file in kept if file.exists()}, kept)
        self.assertEqual([link.name for link in links if not link.is_symlink()], [], "both links are still there")

    @unittest.skipUnless(hasattr(signal, "raise_signal"), "Python 3.8+")
    def test_a_sigterm_while_publishing_exits_143_removes_the_staging_file_and_restores_the_handler(self):
        log = self.root / "gateway.log"
        log.write_text("".join(gateway_line(utcnow() - minutes(1), "agency.internal", 503) + "\n" for _ in range(3)))
        received = []
        saved = signal.signal(signal.SIGTERM, lambda signum, frame: received.append(signum))
        try:
            before = signal.getsignal(signal.SIGTERM)
            with mock.patch.object(doctor.os, "replace", side_effect=lambda *_: signal.raise_signal(signal.SIGTERM)), \
                    self.assertRaises(SystemExit) as stopped:
                self.main("--from", str(log))
            self.assertEqual(stopped.exception.code, 143)
            self.assertEqual(received, [], "the throttle's own handler took the signal")
            self.assertIs(signal.getsignal(signal.SIGTERM), before, "and the earlier one is back")
        finally:
            signal.signal(signal.SIGTERM, saved)
        self.assertEqual(self.staged(), [])
        self.assertFalse(self.slow.exists())

    @unittest.skipUnless(hasattr(signal, "raise_signal"), "Python 3.8+")
    def test_a_sigterm_while_mkstemp_makes_the_staging_file_waits_until_publish_can_remove_it(self):
        # The file exists before mkstemp returns its name. Raised there, the stop would leave a file nothing removes.
        log = self.root / "gateway.log"
        log.write_text("".join(gateway_line(utcnow() - minutes(1), "agency.internal", 503) + "\n" for _ in range(3)))
        mkstemp = tempfile.mkstemp

        def signalled(*args, **kwargs):
            made = mkstemp(*args, **kwargs)
            signal.raise_signal(signal.SIGTERM)
            return made
        saved = signal.getsignal(signal.SIGTERM)
        try:
            with mock.patch.object(doctor.tempfile, "mkstemp", signalled), self.assertRaises(SystemExit) as stopped:
                self.main("--from", str(log))
        finally:
            signal.signal(signal.SIGTERM, saved)
        self.assertEqual(self.staged(), [])
        self.assertEqual(stopped.exception.code, 143)
        self.assertFalse(self.slow.exists())
        self.assertIsNone(doctor.held, "a later stop exits at once")

    @unittest.skipUnless(doctor.fcntl, "flock exists on Linux, where the timer runs")
    def test_a_run_waits_for_another_runs_lock_before_it_reads_the_end(self):
        # The waiting run would end at 12:30. The holder writes 12:40 before it releases: a run that read the end
        # before it took the lock would replace 12:40 with 12:30.
        with open(self.root / "ADMISSION-SLOW.lock", "a") as held:
            doctor.fcntl.flock(held, doctor.fcntl.LOCK_EX)
            run = threading.Thread(target=self.throttle, args=(NOW, *[("agency.internal", 503)] * 3))
            run.start()
            run.join(0.3)
            self.assertTrue(run.is_alive(), "the run waits for the lock")
            self.assertFalse(self.slow.exists())
            self.slow.write_text("2026-10-21T12:40:00Z\tthe holder's\n")
        run.join(5)
        self.assertFalse(run.is_alive())
        self.assertEqual(doctor.slow_until(self.slow), NOW + minutes(40))

    def test_slow_mode_that_doctor_log_cannot_record_still_starts(self):
        doctor.HOME = self.root / "no-install"  # no logs/ to append doctor.log to
        log = self.root / "gateway.log"
        log.write_text("".join(gateway_line(utcnow() - minutes(1), "agency.internal", 503) + "\n" for _ in range(3)))
        code, err = self.main("--from", str(log))
        self.assertEqual(code, 0)
        self.assertIn("slow mode is on, but doctor.log could not record it", err)
        self.assertTrue(self.slow.read_text().endswith("\t3 upstream 429/503 (Bluebird 3)\n"))
        code, err = self.main("--from", str(self.root / "missing.log"))
        self.assertEqual(code, 1, "an unrecordable read error still exits 1, without a traceback")
        self.assertIn("could not read the gateway log: FileNotFoundError", err)

    def test_throttle_writes_slow_mode_under_reviewd_root_else_beside_its_install(self):
        # doctor.py as the timer runs it from an install's bin/, loaded afresh under each environment, since it reads
        # the variables once. keepalive.sh and the batch read the file by the same rule (ops-scripts.test.sh,
        # ReviewdBatchLogTests), and an empty variable is unset in all three.
        install = self.root / "reviewd"
        (install / "bin").mkdir(parents=True)
        (install / "logs").mkdir()
        shutil.copy(Path(doctor.__file__), install / "bin")
        for folder in ("root", "cwd"):
            (self.root / folder).mkdir()
        log = self.root / "gateway.log"
        log.write_text("".join(gateway_line(utcnow() - minutes(1), "agency.internal", 503) + "\n" for _ in range(3)))
        root = str(self.root / "root")
        flags = [self.root / "root" / "ADMISSION-SLOW", self.slow, self.root / "own",
                 self.root / "cwd" / "ADMISSION-SLOW"]
        for name, env, flag in [
                ("REVIEWD_ROOT", {"REVIEWD_ROOT": root}, flags[0]),
                ("no REVIEWD_ROOT: beside the install", {}, flags[1]),
                ("an empty REVIEWD_ROOT is unset, not the working directory", {"REVIEWD_ROOT": ""}, flags[1]),
                ("REVIEWD_SLOW_FILE first", {"REVIEWD_SLOW_FILE": str(flags[2]), "REVIEWD_ROOT": root}, flags[2])]:
            with self.subTest(name):
                for each in flags:
                    each.unlink(missing_ok=True)
                spec = importlib.util.spec_from_file_location("installed_doctor", install / "bin" / "doctor.py")
                installed = importlib.util.module_from_spec(spec)
                with mock.patch.dict(os.environ, env):
                    for unset in {"REVIEWD_ROOT", "REVIEWD_SLOW_FILE"} - set(env):
                        os.environ.pop(unset, None)
                    spec.loader.exec_module(installed)
                cwd = os.getcwd()
                os.chdir(self.root / "cwd")
                try:
                    with contextlib.redirect_stdout(io.StringIO()):
                        self.assertEqual(installed.main(["doctor.py", "throttle", "--from", str(log)]), 0)
                finally:
                    os.chdir(cwd)
                self.assertEqual([each for each in flags if each.exists()], [flag])
                self.assertTrue(flag.read_text().endswith("\t3 upstream 429/503 (Bluebird 3)\n"))


if __name__ == "__main__":
    unittest.main()
