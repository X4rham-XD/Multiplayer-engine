import json
import shutil
import struct
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tools"))

from multiengine.__main__ import main  # noqa: E402
from multiengine.detect import detect, find_steam_libraries, scan_library  # noqa: E402

FIXTURE_DLL = Path(__file__).parent / "fixtures" / "FakeHorrorGame" / "out" / "Assembly-CSharp.dll"


def touch(p: Path, data: bytes = b"") -> Path:
    p.parent.mkdir(parents=True, exist_ok=True)
    p.write_bytes(data)
    return p


def make_unity_mono(root: Path, name="Hollow Night", version=b"2021.3.33f1", appid="1234560") -> Path:
    g = root / name
    touch(g / f"{name}.exe", b"MZ")
    touch(g / "UnityPlayer.dll", b"MZ")
    touch(g / "UnityCrashHandler64.exe", b"MZ")
    touch(g / f"{name}_Data" / "globalgamemanagers", b"\x00" * 20 + version + b"\x00" * 64)
    dll = g / f"{name}_Data" / "Managed" / "Assembly-CSharp.dll"
    dll.parent.mkdir(parents=True, exist_ok=True)
    if FIXTURE_DLL.exists():
        shutil.copy(FIXTURE_DLL, dll)
    else:
        dll.write_bytes(b"MZ")
    touch(g / "steam_appid.txt", appid.encode())
    touch(g / f"{name}_Data" / "Plugins" / "x86_64" / "steam_api64.dll", b"MZ")
    return g


class DetectTests(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp())

    def tearDown(self):
        shutil.rmtree(self.tmp, ignore_errors=True)

    def test_unity_mono_is_supported(self):
        d = detect(make_unity_mono(self.tmp))
        self.assertEqual((d.engine, d.backend, d.engine_version, d.support), ("unity", "mono", "2021.3.33f1", "supported"))
        self.assertEqual(d.steam_app_id, "1234560")
        self.assertTrue(d.has_steamworks)
        self.assertTrue(d.managed_assembly.endswith("Assembly-CSharp.dll"))
        self.assertIn("BepInEx 5", d.recommended_loader)
        self.assertEqual(d.executables, ["Hollow Night.exe"])  # crash handler filtered

    def test_old_unity5_version_string(self):
        d = detect(make_unity_mono(self.tmp, version=b"5.6.7f1"))
        self.assertEqual(d.engine_version, "5.6.7f1")

    def test_unity_il2cpp_is_experimental(self):
        g = self.tmp / "Signal"
        touch(g / "Signal.exe", b"MZ")
        touch(g / "GameAssembly.dll", b"MZ")
        touch(g / "UnityPlayer.dll", b"MZ")
        touch(g / "Signal_Data" / "il2cpp_data" / "Metadata" / "global-metadata.dat", b"\xaf\x1b\xb1\xfa")
        touch(g / "Signal_Data" / "globalgamemanagers", b"2022.3.10f1")
        d = detect(g)
        self.assertEqual((d.engine, d.backend, d.support), ("unity", "il2cpp", "experimental"))

    def test_existing_bepinex_is_reported(self):
        g = make_unity_mono(self.tmp)
        (g / "BepInEx" / "plugins").mkdir(parents=True)
        touch(g / "doorstop_config.ini", b"[General]")
        self.assertEqual(detect(g).installed_loaders, ["BepInEx"])

    def test_anti_cheat_blocks(self):
        g = make_unity_mono(self.tmp)
        touch(g / "EasyAntiCheat" / "Settings.json", b"{}")
        d = detect(g)
        self.assertEqual(d.support, "blocked")
        self.assertEqual(d.anti_cheat, ["EasyAntiCheat"])
        self.assertIsNone(d.recommended_loader)

    def test_unreal_version_from_shipping_exe(self):
        g = self.tmp / "Asylum"
        touch(g / "Asylum.exe", b"MZ")
        touch(g / "Engine" / "Binaries" / "ThirdParty" / "x.dll", b"MZ")
        touch(g / "Asylum" / "Binaries" / "Win64" / "Asylum-Win64-Shipping.exe", b"MZ" + b"\x00" * 1000 + b"++UE5+Release-5.3" + b"\x00" * 100)
        touch(g / "Asylum" / "Content" / "Paks" / "Asylum-Windows.pak", b"\x00")
        d = detect(g)
        self.assertEqual((d.engine, d.engine_version, d.support), ("unreal", "5.3", "planned"))
        self.assertIn("UE4SS", d.recommended_loader)

    def test_unreal_utf16_version(self):
        g = self.tmp / "Basement"
        touch(g / "Basement" / "Binaries" / "Win64" / "Basement-Win64-Shipping.exe", b"MZ" + "++UE4+Release-4.27".encode("utf-16-le"))
        self.assertEqual(detect(g).engine_version, "4.27")

    def test_godot_pck_header(self):
        g = self.tmp / "Cabin"
        touch(g / "Cabin.exe", b"MZ")
        touch(g / "Cabin.pck", b"GDPC" + struct.pack("<IIII", 2, 4, 2, 1) + b"\x00" * 64)
        d = detect(g)
        self.assertEqual((d.engine, d.engine_version), ("godot", "4.2.1"))

    def test_unknown_engine(self):
        g = self.tmp / "Custom"
        touch(g / "game.exe", b"MZ")
        d = detect(g)
        self.assertEqual((d.engine, d.support), ("unknown", "unsupported"))

    def test_steam_library_scan(self):
        steam = self.tmp / "Steam"
        common = steam / "steamapps" / "common"
        make_unity_mono(common)
        touch(common / "Other" / "other.exe", b"MZ")
        extra = self.tmp / "D" / "SteamLibrary"
        make_unity_mono(extra / "steamapps" / "common", name="Second")
        touch(steam / "steamapps" / "libraryfolders.vdf",
              ('"libraryfolders"\n{\n "0" { "path" "%s" }\n "1" { "path" "%s" }\n}' % (steam, extra)).encode())
        libs = find_steam_libraries(steam)
        self.assertEqual(len(libs), 2)
        names = sorted(d.name for lib in libs for d in scan_library(lib))
        self.assertEqual(names, ["Hollow Night", "Other", "Second"])

    def test_cli_detect_json(self):
        g = make_unity_mono(self.tmp)
        from io import StringIO
        from contextlib import redirect_stdout
        buf = StringIO()
        with redirect_stdout(buf):
            self.assertEqual(main(["detect", str(g), "--json"]), 0)
        self.assertEqual(json.loads(buf.getvalue())["support"], "supported")


@unittest.skipUnless(FIXTURE_DLL.exists(), "build tools/tests/fixtures/FakeHorrorGame first")
class ScaffoldTests(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp())

    def tearDown(self):
        shutil.rmtree(self.tmp, ignore_errors=True)

    def test_classifies_fixture_types(self):
        from multiengine.scaffold import classify, hookable, read_assembly
        types = {t.name: t for t in classify(read_assembly(FIXTURE_DLL))}
        self.assertEqual(types["PlayerController"].category, "player")
        self.assertEqual(types["Door"].category, "interactable")
        self.assertEqual(types["StalkerAI"].category, "enemy")
        self.assertEqual(types["StalkerAI"].base_chain, ["EnemyBase", "MonoBehaviour"])
        self.assertEqual(types["Flashlight"].category, "equipment")
        self.assertEqual(types["SaveManager"].category, "progression")
        self.assertNotIn("MathUtil", types)  # not a component
        self.assertEqual([m.name for m in hookable(types["Door"])], ["Open", "Close", "Unlock"])
        self.assertEqual(hookable(types["Door"])[2].params, ["keyId"])

    def test_cli_scaffold_writes_adapter(self):
        g = make_unity_mono(self.tmp)
        out = self.tmp / "adapter"
        self.assertEqual(main(["scaffold", str(g), "--name", "Hollow Night", "--out", str(out)]), 0)
        cs = (out / "HollowNightAdapter.cs").read_text()
        self.assertIn('GameId => "steam:1234560"', cs)
        self.assertIn('AccessTools.TypeByName("PlayerController")', cs)
        self.assertIn('AccessTools.Method("Door:Open")', cs)
        self.assertIn('events.On("Door.Open", ev => Replay(ev, "Door:Open"));', cs)
        self.assertIn("TODO: decode keyId", cs)
        self.assertNotIn('Replay(ev, "PlayerController:Die")', cs)  # never replay a peer's death on our own player
        self.assertIn('AccessTools.Method("Horror.AI.StalkerAI:Update")', cs)
        self.assertIn("NoClientAI_StalkerAI_FixedUpdate", cs)
        self.assertTrue((out / "SCAFFOLD_REPORT.md").exists())

    def test_scaffold_refuses_anti_cheat(self):
        g = make_unity_mono(self.tmp)
        touch(g / "BattlEye" / "BEClient_x64.dll", b"MZ")
        self.assertEqual(main(["scaffold", str(g), "--name", "X", "--out", str(self.tmp / "o")]), 2)

    @unittest.skipUnless(shutil.which("dotnet") and (ROOT / "src/MultiEngine.BepInEx/bin/Release/net472/MultiEngine.BepInEx.dll").exists(),
                         "needs dotnet and a Release build of MultiEngine.BepInEx")
    def test_generated_adapter_compiles(self):
        g = make_unity_mono(self.tmp)
        out = ROOT / "adapters" / "_TestHollowNight"
        try:
            main(["scaffold", str(g), "--name", "Hollow Night", "--out", str(out)])
            r = subprocess.run(["dotnet", "build", "-c", "Release", "-nologo", "-v", "q"], cwd=out, capture_output=True, text=True, timeout=300)
            self.assertEqual(r.returncode, 0, r.stdout[-3000:] + r.stderr[-2000:])
        finally:
            shutil.rmtree(out, ignore_errors=True)


if __name__ == "__main__":
    unittest.main()
