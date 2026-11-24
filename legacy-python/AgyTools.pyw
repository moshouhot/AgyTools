"""Windowless GUI launcher for AGY Tools (no black console window on Windows)."""

import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent
sys.path.insert(0, str(ROOT / "prototype"))

from app import main

if __name__ == "__main__":
    raise SystemExit(main())
