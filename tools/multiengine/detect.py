"""Identify a game's engine, scripting backend, mod loaders and anti-cheat from its install folder.

Read-only: it never modifies or copies game files. Large binaries are scanned with mmap.
"""
from __future__ import annotations

import json
import mmap
import os
import re
import struct
from dataclasses import asdict, dataclass, field
from pathlib import Path

UNITY_VERSION_RE = re.compile(rb"(20[1-9]\d|[56])\.\d{1,2}\.\d{1,3}[abfpx]\d{1,3}")
UE_VERSION_RE = re.compile(rb"\+\+UE([45])\+Release-(\d\.\d{1,2})")
UE_VERSION_UTF16_RE = re.compile(re.escape("++UE".encode("utf-16-le")) + rb"([45])\x00\+\x00R\x00e\x00l\x00e\x00a\x00s\x00e\x00-\x00((?:\d\x00\.\x00)\d\x00(?:\d\x00)?)")

# Folder or file names that indicate kernel or user-mode anti-cheat. Modding these games risks bans and
# breaks their terms, so Multi Engine refuses them outright.
ANTI_CHEAT_MARKERS = {
    "EasyAntiCheat": ["EasyAntiCheat", "EasyAntiCheat_EOS_Setup.exe", "EasyAntiCheat_Setup.exe", "start_protected_game.exe"],
    "BattlEye": ["BattlEye", "BEService.exe", "BEService_x64.exe"],
    "nProtect GameGuard": ["GameGuard", "GameGuard.des"],
    "XIGNCODE3": ["XIGNCODE", "x3.xem"],
    "Denuvo Anti-Cheat": ["denuvo-anti-cheat-update-service.exe", "DenuvoAntiCheat"],
    "Vanguard": ["vgk.sys", "vgc.exe"],
}

# Leave a file out of a scan above this size; nothing we need is that deep in a huge file.
MAX_SCAN_BYTES = 512 * 1024 * 1024


@dataclass
class Detection:
    path: str
    name: str
    engine: str = "unknown"  # unity | unreal | godot | unknown
    engine_version: str | None = None
    backend: str | None = None  # mono | il2cpp (Unity); None elsewhere
    executables: list[str] = field(default_factory=list)
    steam_app_id: str | None = None
    has_steamworks: bool = False
    anti_cheat: list[str] = field(default_factory=list)
    installed_loaders: list[str] = field(default_factory=list)
    recommended_loader: str | None = None
    support: str = "unsupported"  # supported | experimental | planned | blocked | unsupported
    notes: list[str] = field(default_factory=list)
    managed_assembly: str | None = None

    def to_json(self) -> str:
        return json.dumps(asdict(self), indent=2)


def _iter_names(root: Path, max_depth: int = 3):
    """Yield (relative path, is_dir) for entries up to max_depth, without following symlinks."""
    root_depth = len(root.parts)
    for dirpath, dirnames, filenames in os.walk(root, followlinks=False):
        depth = len(Path(dirpath).parts) - root_depth
        if depth >= max_depth:
            dirnames[:] = []
        rel = Path(dirpath).relative_to(root)
        for d in dirnames:
            yield rel / d, True
        for f in filenames:
            yield rel / f, False


def _scan(path: Path, pattern: re.Pattern, limit: int = MAX_SCAN_BYTES) -> tuple[bytes, ...] | None:
    """Search a file without reading it into memory. Returns (whole match, *groups) copied out of the map."""
    try:
        size = path.stat().st_size
        if size == 0:
            return None
        with open(path, "rb") as fh, mmap.mmap(fh.fileno(), 0, access=mmap.ACCESS_READ) as mm:
            m = pattern.search(mm, 0, min(size, limit))
            return None if m is None else tuple(bytes(g) if g is not None else b"" for g in (m.group(0), *m.groups()))
    except (OSError, ValueError):
        return None


def _read_head(path: Path, n: int) -> bytes:
    try:
        with open(path, "rb") as fh:
            return fh.read(n)
    except OSError:
        return b""


def _detect_unity(root: Path, d: Detection) -> bool:
    data_dirs = [p for p in root.iterdir() if p.is_dir() and p.name.endswith("_Data")]
    mac_apps = [p for p in root.iterdir() if p.is_dir() and p.suffix == ".app"]
    for app in mac_apps:
        res = app / "Contents" / "Resources" / "Data"
        if res.is_dir():
            data_dirs.append(res)
    if not data_dirs and not (root / "UnityPlayer.dll").exists():
        return False

    d.engine = "unity"
    data = next((p for p in data_dirs if (p / "globalgamemanagers").exists() or (p / "data.unity3d").exists()), data_dirs[0] if data_dirs else None)

    if data is not None:
        for candidate in ("globalgamemanagers", "data.unity3d", "mainData"):
            f = data / candidate
            if f.exists():
                m = UNITY_VERSION_RE.search(_read_head(f, 64 * 1024))
                if m:
                    d.engine_version = m.group(0).decode()
                    break

    il2cpp = (root / "GameAssembly.dll").exists() or (root / "GameAssembly.so").exists() or any(
        (p / "il2cpp_data").is_dir() for p in data_dirs
    )
    managed = next((p / "Managed" / "Assembly-CSharp.dll" for p in data_dirs if (p / "Managed" / "Assembly-CSharp.dll").exists()), None)

    if managed is not None and not il2cpp:
        d.backend = "mono"
        d.managed_assembly = str(managed)
        d.recommended_loader = "BepInEx 5 (x64 or x86 to match the game)"
        d.support = "supported"
    elif il2cpp:
        d.backend = "il2cpp"
        d.recommended_loader = "BepInEx 6 (IL2CPP, bleeding edge) or MelonLoader"
        d.support = "experimental"
        d.notes.append("IL2CPP: game code is native; adapters work against Il2CppInterop proxy assemblies generated on first launch.")
    else:
        d.backend = "unknown"
        d.notes.append("Unity data folder found but neither Managed/Assembly-CSharp.dll nor GameAssembly was located.")
    return True


def _detect_unreal(root: Path, d: Detection) -> bool:
    shipping = [p for p, is_dir in _iter_names(root, 5) if not is_dir and re.search(r"-(Win64|WinGDK|Linux)-Shipping(\.exe)?$", p.name)]
    paks = [p for p, is_dir in _iter_names(root, 4) if not is_dir and p.suffix in (".pak", ".utoc")]
    has_engine_dir = (root / "Engine").is_dir()
    if not (shipping or (paks and has_engine_dir)):
        return False
    d.engine = "unreal"
    for exe in shipping[:1]:
        full = root / exe
        m = _scan(full, UE_VERSION_RE)
        if m:
            d.engine_version = m[2].decode()
        else:
            m = _scan(full, UE_VERSION_UTF16_RE)
            if m:
                d.engine_version = m[2].decode("utf-16-le")
        d.executables.append(str(exe))
    d.recommended_loader = "UE4SS (Lua/C++ mods)"
    d.support = "planned"
    d.notes.append("Unreal adapters are on the roadmap: UE4SS hooks UFunctions, but replication needs per-game Blueprint work.")
    return True


def _detect_godot(root: Path, d: Detection) -> bool:
    pcks = [p for p in root.iterdir() if p.is_file() and p.suffix == ".pck"]
    exes = [p for p in root.iterdir() if p.is_file() and p.suffix in (".exe", ".x86_64", "")]
    header = None
    for pck in pcks:
        head = _read_head(pck, 20)
        if head[:4] == b"GDPC":
            header = head
            break
    if header is None:
        for exe in exes:
            if exe.stat().st_size > MAX_SCAN_BYTES:
                continue
            m = _scan(exe, re.compile(rb"GDPC"))
            if m and _scan(exe, re.compile(rb"Godot Engine")):
                header = b"embedded"
                break
    if header is None:
        return False
    d.engine = "godot"
    if len(header) >= 20 and header[:4] == b"GDPC":
        _fmt, major, minor, patch = struct.unpack_from("<IIII", header, 4)
        d.engine_version = f"{major}.{minor}.{patch}"
    d.recommended_loader = "Godot Mod Loader (GDScript) or PCK patching"
    d.support = "planned"
    return True


def detect(path: str | os.PathLike) -> Detection:
    root = Path(path).expanduser().resolve()
    if not root.is_dir():
        raise NotADirectoryError(str(root))
    d = Detection(path=str(root), name=root.name)

    names = list(_iter_names(root, 4))
    lower = {p.name.lower(): p for p, _ in names}

    for product, markers in ANTI_CHEAT_MARKERS.items():
        if any(m.lower() in lower for m in markers):
            d.anti_cheat.append(product)

    if (root / "BepInEx").is_dir() or "doorstop_config.ini" in lower:
        d.installed_loaders.append("BepInEx")
    if (root / "MelonLoader").is_dir():
        d.installed_loaders.append("MelonLoader")
    if "ue4ss.dll" in lower or any(p.name.lower() == "ue4ss" for p, is_dir in names if is_dir):
        d.installed_loaders.append("UE4SS")

    app_id_file = root / "steam_appid.txt"
    if app_id_file.exists():
        d.steam_app_id = app_id_file.read_text(errors="ignore").strip() or None
    d.has_steamworks = any(n in lower for n in ("steam_api64.dll", "steam_api.dll", "libsteam_api.so", "steamworks.net.dll", "facepunch.steamworks.win64.dll"))

    d.executables = sorted(str(p) for p, is_dir in names if not is_dir and p.suffix.lower() == ".exe" and len(p.parts) <= 2
                           and not any(x in p.name.lower() for x in ("unitycrashhandler", "crashreport", "setup", "redist", "vc_redist")))

    _detect_unity(root, d) or _detect_unreal(root, d) or _detect_godot(root, d)

    if d.anti_cheat:
        d.support = "blocked"
        d.recommended_loader = None
        d.notes.insert(0, f"Anti-cheat present ({', '.join(d.anti_cheat)}): Multi Engine will not target this game.")
    if d.engine == "unknown":
        d.notes.append("No Unity, Unreal or Godot signature found (custom engine).")
    return d


def find_steam_libraries(steam_root: str | os.PathLike) -> list[Path]:
    """Read steamapps/libraryfolders.vdf and return every library's steamapps/common folder."""
    root = Path(steam_root).expanduser()
    vdf = root / "steamapps" / "libraryfolders.vdf"
    libs = [root / "steamapps" / "common"]
    if vdf.exists():
        for m in re.finditer(r'"path"\s+"([^"]+)"', vdf.read_text(errors="ignore")):
            p = Path(m.group(1).replace("\\\\", "\\")) / "steamapps" / "common"
            if p not in libs:
                libs.append(p)
    return [p for p in libs if p.is_dir()]


def scan_library(common_dir: str | os.PathLike) -> list[Detection]:
    out = []
    for game in sorted(Path(common_dir).iterdir()):
        if not game.is_dir():
            continue
        try:
            out.append(detect(game))
        except OSError as e:
            d = Detection(path=str(game), name=game.name)
            d.notes.append(f"unreadable: {e}")
            out.append(d)
    return out
