#!/usr/bin/env python3
"""Fork-safe local-server capture and strict pre-dedup replay of the PR SDK build."""

import argparse
import os
from pathlib import Path

import history_corpus as corpus
from history_capture_run import capture_and_replay


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--runner", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    capture_and_replay(
        args.runner, corpus.TESTS / "Temporalio.Tests.csproj", corpus.ROOT,
        args.output, dict(os.environ),
    )


if __name__ == "__main__":
    main()
