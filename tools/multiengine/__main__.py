"""multiengine CLI.

  python -m multiengine detect <game folder> [--json]
  python -m multiengine scan [<steam folder>] [--json]
  python -m multiengine scaffold <game folder> --name "Game Name" [--game-id steam:123] [--out adapters/Game]
"""
from __future__ import annotations

import argparse
import json
import os
import sys
from dataclasses import asdict
from pathlib import Path

from .detect import Detection, detect, find_steam_libraries, scan_library

DEFAULT_STEAM = {
    "win32": r"C:\Program Files (x86)\Steam",
    "darwin": "~/Library/Application Support/Steam",
}.get(sys.platform, "~/.steam/steam")

ICON = {"supported": "OK  ", "experimental": "EXP ", "planned": "SOON", "blocked": "NO  ", "unsupported": "--  "}


def _print(d: Detection) -> None:
    eng = d.engine + (f" {d.engine_version}" if d.engine_version else "") + (f" ({d.backend})" if d.backend else "")
    print(f"[{ICON[d.support]}] {d.name}")
    print(f"       engine:   {eng}")
    if d.recommended_loader:
        print(f"       loader:   {d.recommended_loader}" + (f"  (installed: {', '.join(d.installed_loaders)})" if d.installed_loaders else ""))
    if d.steam_app_id:
        print(f"       steam:    app {d.steam_app_id}")
    for n in d.notes:
        print(f"       note:     {n}")


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(prog="multiengine")
    sub = ap.add_subparsers(dest="cmd", required=True)

    p = sub.add_parser("detect", help="identify one game")
    p.add_argument("path")
    p.add_argument("--json", action="store_true")

    p = sub.add_parser("scan", help="identify every installed Steam game")
    p.add_argument("steam", nargs="?", default=DEFAULT_STEAM)
    p.add_argument("--json", action="store_true")

    p = sub.add_parser("scaffold", help="generate an adapter project for a Unity Mono game")
    p.add_argument("path", help="game install folder")
    p.add_argument("--name", required=True)
    p.add_argument("--game-id", help="defaults to steam:<appid> or unity:<name>")
    p.add_argument("--product-name", help="Application.productName, used to auto-select the adapter")
    p.add_argument("--out", help="output folder (default adapters/<Name>)")

    a = ap.parse_args(argv)

    if a.cmd == "detect":
        d = detect(a.path)
        print(d.to_json()) if a.json else _print(d)
        return 0

    if a.cmd == "scan":
        libs = find_steam_libraries(a.steam)
        if not libs:
            print(f"no Steam library under {os.path.expanduser(a.steam)}", file=sys.stderr)
            return 1
        results = [d for lib in libs for d in scan_library(lib)]
        order = ["supported", "experimental", "planned", "unsupported", "blocked"]
        results.sort(key=lambda d: (order.index(d.support), d.name.lower()))
        if a.json:
            print(json.dumps([asdict(d) for d in results], indent=2))
        else:
            for d in results:
                _print(d)
            counts = {k: sum(d.support == k for d in results) for k in order}
            print("\n" + ", ".join(f"{v} {k}" for k, v in counts.items() if v))
        return 0

    if a.cmd == "scaffold":
        from .scaffold import generate  # needs dnfile; keep detect usable without it

        d = detect(a.path)
        if d.support == "blocked":
            print(f"refusing: {d.notes[0]}", file=sys.stderr)
            return 2
        if d.engine != "unity" or d.backend != "mono" or not d.managed_assembly:
            print(f"scaffold supports Unity Mono games only; this is {d.engine} ({d.backend})", file=sys.stderr)
            return 2
        game_id = a.game_id or (f"steam:{d.steam_app_id}" if d.steam_app_id else f"unity:{a.name}")
        safe = "".join(ch for ch in a.name if ch.isalnum())
        out = Path(a.out or Path("adapters") / safe)
        cs = generate(d.managed_assembly, a.name, game_id, a.product_name or a.name, out)
        print(f"wrote {cs}")
        print(f"wrote {out / 'SCAFFOLD_REPORT.md'}")
        return 0
    return 1


if __name__ == "__main__":
    sys.exit(main())
