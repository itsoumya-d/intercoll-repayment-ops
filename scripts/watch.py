#!/usr/bin/env python3
"""Daily watcher for official source URLs listed in sources.lock.json.

Always exits 0 so transient network/block errors never turn scheduled CI red.
Never edits packs/*/rules.json automatically; a human reviews every issue.
"""

from __future__ import annotations

import argparse
from datetime import date, datetime, timezone
import difflib
import hashlib
from html.parser import HTMLParser
import json
import os
from pathlib import Path
import re
from typing import Callable, Optional
import urllib.request


class _TextExtractor(HTMLParser):
    _SKIP_TAGS = {"script", "style", "noscript"}

    def __init__(self) -> None:
        super().__init__()
        self._skip_depth = 0
        self._chunks: list[str] = []

    def handle_starttag(self, tag: str, attrs: list[tuple[str, Optional[str]]]) -> None:
        if tag.lower() in self._SKIP_TAGS:
            self._skip_depth += 1

    def handle_endtag(self, tag: str) -> None:
        if tag.lower() in self._SKIP_TAGS and self._skip_depth > 0:
            self._skip_depth -= 1

    def handle_data(self, data: str) -> None:
        if self._skip_depth == 0:
            cleaned = re.sub(r"\s+", " ", data).strip()
            if cleaned:
                self._chunks.append(cleaned)

    def text(self) -> str:
        return "\n".join(self._chunks)


def strip_html(raw: str) -> str:
    parser = _TextExtractor()
    parser.feed(raw or "")
    parser.close()
    return parser.text()


def hash_text(text: str) -> str:
    return hashlib.sha256(text.encode("utf-8")).hexdigest()


def _default_fetch(url: str, timeout: int = 15) -> str:
    req = urllib.request.Request(url, headers={"User-Agent": "intercoll-source-watch/1.0"})
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        charset = resp.headers.get_content_charset() or "utf-8"
        return resp.read().decode(charset, errors="replace")


def _load_json(path: Path, default: dict) -> dict:
    if not path.exists():
        return dict(default)
    return json.loads(path.read_text(encoding="utf-8"))


def _write_json(path: Path, data: dict) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data, indent=2, sort_keys=True) + "\n", encoding="utf-8")


def _diff_lines(old_text: str, new_text: str, limit: int = 40) -> list[str]:
    diff = list(
        difflib.unified_diff(
            old_text.splitlines(),
            new_text.splitlines(),
            fromfile="before",
            tofile="after",
            n=0,
            lineterm="",
        )
    )
    changed = [line for line in diff if line.startswith(("+", "-")) and not line.startswith(("+++", "---"))]
    return changed[:limit]


def run_watch(
    lock_path: Path,
    watch_dir: Path,
    today: Optional[str] = None,
    fetcher: Optional[Callable[[str], str]] = None,
) -> dict:
    run_date = today or date.today().isoformat()
    fetch = fetcher or _default_fetch

    if not lock_path.exists():
        _write_json(lock_path, {"checked_on": run_date, "sources": []})

    lock = _load_json(lock_path, {"checked_on": run_date, "sources": []})
    latest_path = watch_dir / "latest.json"
    latest = _load_json(latest_path, {"updated_on": run_date, "sources": {}})
    prev_sources = latest.get("sources", {})
    if not isinstance(prev_sources, dict):
        prev_sources = {}

    changes_by_country: dict[str, list[dict]] = {}
    errors: list[dict] = []
    updated = False

    for entry in lock.get("sources", []):
        sid = str(entry.get("id", "")).strip()
        country = str(entry.get("country", "general")).strip().lower() or "general"
        url = str(entry.get("source_url", "")).strip()
        if not sid or not url:
            continue
        try:
            raw = fetch(url)
            normalized = strip_html(raw)
            new_hash = hash_text(normalized)
        except Exception as exc:
            errors.append({"id": sid, "country": country, "url": url, "error": f"{type(exc).__name__}: {exc}"})
            continue

        prev = prev_sources.get(sid)
        if prev is None:
            prev_sources[sid] = {
                "country": country,
                "url": url,
                "hash": new_hash,
                "last_changed_on": run_date,
                "snapshot_text": normalized,
            }
            updated = True
            continue

        old_hash = str(prev.get("hash", ""))
        if old_hash != new_hash:
            old_text = str(prev.get("snapshot_text", ""))
            change = {
                "id": sid,
                "url": url,
                "old_hash": old_hash,
                "new_hash": new_hash,
                "changed_lines": _diff_lines(old_text, normalized),
            }
            changes_by_country.setdefault(country, []).append(change)
            prev_sources[sid] = {
                "country": country,
                "url": url,
                "hash": new_hash,
                "last_changed_on": run_date,
                "snapshot_text": normalized,
            }
            updated = True

    dated_files: list[str] = []
    for country, changes in sorted(changes_by_country.items()):
        out_path = watch_dir / country / f"{run_date}.json"
        _write_json(out_path, {"country": country, "checked_on": run_date, "changes": changes})
        dated_files.append(str(out_path))

    if updated:
        _write_json(latest_path, {"updated_on": run_date, "sources": prev_sources})

    return {
        "checked_on": run_date,
        "changed_countries": sorted(changes_by_country.keys()),
        "dated_files": dated_files,
        "errors": errors,
        "updated_latest": updated,
    }


def _write_summary(report: dict) -> None:
    lines = [
        f"Source watch checked on {report['checked_on']} (UTC {datetime.now(timezone.utc).strftime('%H:%M')})",
        f"- Changed countries: {', '.join(report['changed_countries']) or 'none'}",
        f"- Dated diff files written: {len(report['dated_files'])}",
        f"- Unreachable sources (retried tomorrow): {len(report['errors'])}",
    ]
    for err in report["errors"]:
        lines.append(f"  - {err['id']} ({err['url']}): {err['error']}")
    text = "\n".join(lines) + "\n"
    print(text, end="")
    summary_path = os.environ.get("GITHUB_STEP_SUMMARY")
    if summary_path:
        with open(summary_path, "a", encoding="utf-8") as fh:
            fh.write(text)


def main(argv: Optional[list[str]] = None) -> int:
    parser = argparse.ArgumentParser(description="Check sources.lock.json URLs for text changes.")
    parser.add_argument("--lock", default="sources.lock.json")
    parser.add_argument("--watch-dir", default="watch")
    parser.add_argument("--date", default=None)
    args = parser.parse_args(argv)
    try:
        report = run_watch(Path(args.lock), Path(args.watch_dir), today=args.date)
    except Exception as exc:
        report = {
            "checked_on": args.date or date.today().isoformat(),
            "changed_countries": [],
            "dated_files": [],
            "errors": [{"id": "watch", "country": "all", "url": args.lock, "error": f"{type(exc).__name__}: {exc}"}],
            "updated_latest": False,
        }
    _write_summary(report)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
