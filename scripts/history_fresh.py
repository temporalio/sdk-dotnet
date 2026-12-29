#!/usr/bin/env python3
"""Validate and strictly replay histories exported by the ordinary PR test run."""

import argparse
import json
import os
from pathlib import Path
import time

from history_artifacts import unique_object
from history_capture_run import POLICY, discover_enrollment, record_capture, replay_capture


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--runner", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    started = time.monotonic()
    runner, output = args.runner.resolve(), args.output.resolve()
    if not (output / "fresh").is_dir():
        parser.error(f"No histories exported by the test run in {output / 'fresh'}")
    policy = json.loads(POLICY.read_text(), object_pairs_hook=unique_object)
    cases = discover_enrollment(runner, output / "discovery.json", dict(os.environ), policy)
    result = record_capture(cases, policy, output / "fresh", runner, POLICY)
    replay_capture(runner, output, result, started)


if __name__ == "__main__":
    main()
