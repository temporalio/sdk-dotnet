#!/usr/bin/env python3
"""Fork-safe local-server capture and strict pre-dedup replay of the PR SDK build."""

import argparse
import json
import os
from pathlib import Path
import time

import history_corpus as corpus
from history_capture_run import capture_full, strict_replay


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--runner", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    started = time.monotonic()
    runner = args.runner.resolve()
    result = capture_full(
        runner, corpus.TESTS / "Temporalio.Tests.csproj", corpus.ROOT,
        args.output, dict(os.environ),
    )
    receipt = strict_replay(
        Path(result["directory"]), runner, runner,
        validation_directory=args.output.resolve() / "validation",
    )
    result.update(
        replayed=sum(item["cases"] for item in receipt["loaded"]),
        replay_failures=sum(item["failures"] for item in receipt["loaded"]),
        total_seconds=time.monotonic() - started,
    )
    (args.output / "summary.json").write_text(json.dumps(result, indent=2) + "\n")
    print(json.dumps({k: v for k, v in result.items() if k != "files"}, indent=2))


if __name__ == "__main__":
    main()
