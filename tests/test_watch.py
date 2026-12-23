"""Offline unit tests for scripts/watch.py (no network access)."""

from __future__ import annotations

import importlib.util
import json
from pathlib import Path
import tempfile
import unittest

SCRIPT_PATH = Path(__file__).resolve().parent.parent / "scripts" / "watch.py"
SPEC = importlib.util.spec_from_file_location("watch_script", SCRIPT_PATH)
assert SPEC and SPEC.loader
watch = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(watch)


class WatchScriptTests(unittest.TestCase):
    def _write_lock(self, root: Path, sources: list[dict]) -> Path:
        lock = root / "sources.lock.json"
        lock.write_text(json.dumps({"checked_on": "2026-12-21", "sources": sources}), encoding="utf-8")
        return lock

    def test_watch_changed_fixture_writes_one_dated_file(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            lock = self._write_lock(root, [{"id": "sg-cap", "country": "sg", "source_url": "https://example.test/sg"}])
            watch_dir = root / "watch"
            page_v1 = "<html><body><p>Limit is 12x monthly income</p><script>ignore()</script></body></html>"
            page_v2 = "<html><body><p>Limit is 10x monthly income</p><script>ignore()</script></body></html>"

            watch.run_watch(lock, watch_dir, today="2026-12-22", fetcher=lambda _: page_v1)
            report = watch.run_watch(lock, watch_dir, today="2026-12-23", fetcher=lambda _: page_v2)

            self.assertEqual(report["dated_files"], [str(watch_dir / "sg" / "2026-12-23.json")])
            dated = json.loads((watch_dir / "sg" / "2026-12-23.json").read_text(encoding="utf-8"))
            self.assertEqual(len(dated["changes"]), 1)
            self.assertIn("-Limit is 12x monthly income", dated["changes"][0]["changed_lines"])
            self.assertIn("+Limit is 10x monthly income", dated["changes"][0]["changed_lines"])
            latest = json.loads((watch_dir / "latest.json").read_text(encoding="utf-8"))
            self.assertEqual(latest["sources"]["sg-cap"]["last_changed_on"], "2026-12-23")

    def test_watch_unchanged_fixture_writes_nothing(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            lock = self._write_lock(root, [{"id": "us-cap", "country": "us", "source_url": "https://example.test/us"}])
            watch_dir = root / "watch"
            html = "<html><body><p>Cap 25 percent disposable earnings</p></body></html>"

            watch.run_watch(lock, watch_dir, today="2026-12-22", fetcher=lambda _: html)
            report = watch.run_watch(lock, watch_dir, today="2026-12-23", fetcher=lambda _: html)

            self.assertEqual(report["dated_files"], [])
            self.assertFalse(report["updated_latest"])
            self.assertEqual(list(watch_dir.rglob("2026-12-23.json")), [])

    def test_watch_fetch_error_is_caught_and_exits_zero(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            lock = self._write_lock(root, [{"id": "gb-dro", "country": "gb", "source_url": "https://invalid.local/dro"}])
            watch_dir = root / "watch"

            def boom(_url: str) -> str:
                raise TimeoutError("source timed out")

            report = watch.run_watch(lock, watch_dir, today="2026-12-23", fetcher=boom)
            self.assertEqual(len(report["errors"]), 1)
            self.assertEqual(report["dated_files"], [])
            rc = watch.main(["--lock", str(lock), "--watch-dir", str(watch_dir), "--date", "2026-12-23"])
            self.assertEqual(rc, 0)

    def test_watch_missing_lock_creates_empty_baseline_and_exits_zero(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            lock = root / "missing.lock.json"
            watch_dir = root / "watch"
            rc = watch.main(["--lock", str(lock), "--watch-dir", str(watch_dir), "--date", "2026-12-23"])
            self.assertEqual(rc, 0)
            self.assertTrue(lock.exists())
            self.assertEqual(json.loads(lock.read_text(encoding="utf-8"))["sources"], [])


if __name__ == "__main__":
    unittest.main()
