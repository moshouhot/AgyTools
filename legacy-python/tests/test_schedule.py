"""Deterministic timing tests; no network, user login or real 15-second sleeps."""
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "prototype"))
from core import DomainError, State, status_snapshot
from profiles import Library, refresh_many
from usage import QueryInterval
from test_profiles import A, B, C, sample


class Clock:
    def __init__(self):
        self.now = 100.0
        self.stopped = False
        self.waits = []
        self.cancel_on_wait = False

    def is_set(self):
        return self.stopped

    def wait(self, seconds):
        self.waits.append(seconds)
        if self.cancel_on_wait:
            self.stopped = True
            return True
        self.now += seconds
        return False


class ScheduleTests(unittest.TestCase):
    def test_gap_measured_from_completion_and_shared_across_calls(self):
        clock = Clock()
        with patch("usage.monotonic", side_effect=lambda: clock.now):
            interval = QueryInterval()
            with interval.slot(clock):
                clock.now += 8
            clock.now += 4
            waits = []
            with interval.slot(clock, waits.append):
                self.assertEqual(clock.now, 123)
            self.assertEqual(waits, [11])
            self.assertEqual(interval.ready, 138)

    def test_failed_queries_also_leave_full_gap(self):
        clock = Clock()
        with patch("usage.monotonic", side_effect=lambda: clock.now):
            interval = QueryInterval()
            with self.assertRaises(RuntimeError), interval.slot(clock):
                clock.now += 2
                raise RuntimeError("offline fixture")
            with interval.slot(clock):
                self.assertEqual(clock.now, 117)
            self.assertEqual(clock.waits, [15])

    def test_cancel_before_and_during_wait_does_not_enter_or_extend_gap(self):
        for during_wait in (False, True):
            clock = Clock()
            clock.stopped = not during_wait
            clock.cancel_on_wait = during_wait
            with self.subTest(during_wait=during_wait), patch("usage.monotonic", side_effect=lambda: clock.now):
                interval = QueryInterval()
                interval.ready = 115
                with self.assertRaises(DomainError) as error:
                    with interval.slot(clock):
                        self.fail("Cancelled work must not start")
                self.assertEqual(error.exception.code, "usage_cancelled")
                self.assertEqual(interval.ready, 115)

    def test_batch_spaces_failures_skips_missing_and_never_duplicates(self):
        clock = Clock()
        started, waits = [], []
        with tempfile.TemporaryDirectory() as directory:
            state = State(directory)
            library = Library(state)
            for email in (A, B):
                library.save(sample(email))
            state.add_account(C, "missing")
            def query(payload, agy):
                email = payload["email"]
                started.append((email, clock.now))
                clock.now += 2
                if email == A:
                    raise DomainError("usage_timeout", "offline")
                return {"email": email, "quota_ready": True,
                        "snapshot": status_snapshot({"product": "antigravity", "quota": {"g": {"remaining_fraction": .42}}})}, payload
            with patch("usage.monotonic", side_effect=lambda: clock.now), patch("profiles.query_profile", side_effect=query):
                report = refresh_many(library, [A, C, B, B], cancel=clock,
                                      on_wait=lambda email, seconds: waits.append((email, seconds)))
            self.assertEqual(started, [(A, 100), (B, 117)])
            self.assertEqual(waits, [(B, 15)])
            self.assertEqual((report["updated"], report["failed"], report["skipped"]), (1, 1, 1))

    def test_batch_cancel_during_gap_starts_no_second_query(self):
        clock = Clock()
        clock.cancel_on_wait = True
        with tempfile.TemporaryDirectory() as directory:
            library = Library(State(directory))
            for email in (A, B):
                library.save(sample(email))
            def query(payload, agy):
                return {"email": payload["email"], "quota_ready": True,
                        "snapshot": status_snapshot({"product": "antigravity", "quota": {"g": {"remaining_fraction": 1}}})}, payload
            with patch("usage.monotonic", side_effect=lambda: clock.now), patch("profiles.query_profile", side_effect=query) as q:
                report = refresh_many(library, [A, B], cancel=clock)
            self.assertEqual(q.call_count, 1)
            self.assertEqual(report["updated"], 1)
            self.assertTrue(report["cancelled"])
            self.assertEqual(len(report["results"]), 1)
