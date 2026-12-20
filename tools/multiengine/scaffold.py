"""Generate a Multi Engine adapter project from a Unity Mono game's Assembly-CSharp.dll.

It reads .NET metadata only (type and method names), never IL bodies, and writes C# that targets game
methods by name through Harmony's AccessTools. The generated adapter compiles without the game's DLLs
and nothing from the game is copied into it.
"""
from __future__ import annotations

import re
from dataclasses import dataclass, field
from pathlib import Path

import dnfile

# Category -> (type-name keywords, method-name keywords worth hooking). Ordered by priority.
CATEGORIES: dict[str, tuple[list[str], list[str]]] = {
    "player": (
        ["playercontroller", "playermovement", "firstperson", "fpscontroller", "fpcontroller", "player", "character"],
        ["takedamage", "damage", "die", "kill", "respawn", "heal"],
    ),
    "enemy": (
        ["enemy", "monster", "stalker", "creature", "ghost", "killer", "hunter", "zombie", "beast", "entity", "ai"],
        ["startchase", "chase", "attack", "kill", "die", "stun", "spawn", "settarget", "alert", "hear"],
    ),
    "interactable": (
        ["door", "drawer", "locker", "gate", "lever", "switch", "button", "interact", "pickup", "item", "key", "lock", "valve", "generator"],
        ["open", "close", "toggle", "interact", "use", "pickup", "collect", "unlock", "lock", "activate", "deactivate", "press"],
    ),
    "equipment": (
        ["flashlight", "lantern", "torch", "inventory", "battery", "camera", "lighter"],
        ["toggle", "turnon", "turnoff", "equip", "unequip", "add", "remove", "use"],
    ),
    "progression": (
        ["save", "checkpoint", "objective", "quest", "gamemanager", "levelmanager", "cutscene", "trigger", "chapter", "story"],
        ["save", "load", "complete", "trigger", "play", "start", "advance", "setobjective", "nextchapter", "loadlevel", "loadscene"],
    ),
}

AI_TICK_METHODS = ("Update", "FixedUpdate", "LateUpdate")
UNITY_BASES = {"MonoBehaviour", "NetworkBehaviour"}


@dataclass
class MethodInfo:
    name: str
    params: list[str]
    is_static: bool
    is_public: bool


@dataclass
class TypeInfo:
    namespace: str
    name: str
    base_chain: list[str]
    methods: list[MethodInfo] = field(default_factory=list)
    category: str | None = None
    score: int = 0

    @property
    def full_name(self) -> str:
        return f"{self.namespace}.{self.name}" if self.namespace else self.name

    @property
    def is_component(self) -> bool:
        return any(b in UNITY_BASES for b in self.base_chain)


def _s(x) -> str:
    return str(x) if x is not None else ""


def read_assembly(path: str | Path) -> list[TypeInfo]:
    pe = dnfile.dnPE(str(path))
    try:
        tables = pe.net.mdtables
        rows = tables.TypeDef.rows
        by_row = {id(r): r for r in rows}

        def base_chain(r) -> list[str]:
            chain, seen = [], set()
            ext = r.Extends
            while ext is not None and ext.row is not None and id(ext.row) not in seen:
                seen.add(id(ext.row))
                target = ext.row
                name = _s(getattr(target, "TypeName", None))
                if not name:
                    break  # TypeSpec (generic base) - stop here
                chain.append(name)
                if id(target) in by_row:
                    ext = target.Extends
                else:
                    break  # external type: we know its name, not its parents
            return chain

        out = []
        for r in rows:
            name = _s(r.TypeName)
            if name == "<Module>" or name.startswith("<"):
                continue
            ti = TypeInfo(namespace=_s(r.TypeNamespace), name=name, base_chain=base_chain(r))
            for ref in r.MethodList:
                m = ref.row
                mname = _s(m.Name)
                if m.Flags.mdSpecialName or mname.startswith("<"):
                    continue  # constructors, property accessors, compiler-generated
                params = [_s(p.row.Name) for p in m.ParamList if p.row is not None and p.row.Sequence > 0]
                ti.methods.append(MethodInfo(mname, params, bool(m.Flags.mdStatic), bool(m.Flags.mdPublic)))
            out.append(ti)
        return out
    finally:
        pe.close()


def classify(types: list[TypeInfo]) -> list[TypeInfo]:
    for t in types:
        if not t.is_component:
            continue
        lname = t.name.lower()
        for cat, (kws, _) in CATEGORIES.items():
            hits = [k for k in kws if (k == "ai" and (t.name.endswith("AI") or "_AI" in t.name or lname == "ai")) or (k != "ai" and k in lname)]
            if hits:
                t.category = cat
                t.score = max(len(k) for k in hits)
                break
        if t.category is None and any(b.lower().startswith(("enemy", "monster")) for b in t.base_chain[:-1]):
            t.category, t.score = "enemy", 5
    return [t for t in types if t.category]


def hookable(t: TypeInfo) -> list[MethodInfo]:
    verbs = CATEGORIES[t.category][1]
    picked, seen = [], set()
    for m in t.methods:
        if m.is_static or m.name in seen:
            continue
        ln = m.name.lower()
        if any(ln == v or ln.startswith(v) for v in verbs):
            picked.append(m)
            seen.add(m.name)
    return picked


def _ident(s: str) -> str:
    s = re.sub(r"\W", "_", s)
    return s if s and not s[0].isdigit() else "_" + s


def _cs_string(s: str) -> str:
    return s.replace("\\", "\\\\").replace('"', '\\"')


def generate(assembly: str | Path, game_name: str, game_id: str, product_name: str | None, out_dir: str | Path,
             core_dll_dir: str = "../../src/MultiEngine.BepInEx/bin/Release/net472") -> Path:
    types = classify(read_assembly(assembly))
    cls = _ident(game_name.replace(" ", "")) + "Adapter"
    ns = "MultiEngine.Adapters." + _ident(game_name.replace(" ", ""))
    out = Path(out_dir)
    out.mkdir(parents=True, exist_ok=True)

    players = sorted((t for t in types if t.category == "player"), key=lambda t: -t.score)
    enemies = [t for t in types if t.category == "enemy"]
    player = players[0] if players else None

    lines: list[str] = []
    w = lines.append
    w("// Generated by `multiengine scaffold`. Review every hook: names were matched by keyword, not by reading game code.")
    w(f"// Source: {Path(assembly).name} ({len(types)} candidate components)")
    w("using System;")
    w("using System.Reflection;")
    w("using BepInEx;")
    w("using HarmonyLib;")
    w("using MultiEngine.BepInEx;")
    w("using MultiEngine.Core;")
    w("using UnityEngine;")
    w("")
    w(f"namespace {ns}")
    w("{")
    w(f'    [BepInPlugin("dev.multiengine.adapter.{_ident(game_name.lower())}", "Multi Engine adapter: {_cs_string(game_name)}", "0.1.0")]')
    w(f'    [BepInDependency("{"dev.multiengine.core"}")]')
    w(f"    public sealed class {cls}Plugin : BaseUnityPlugin {{ }} // lets BepInEx load this assembly; the adapter class does the work")
    w("")
    w(f"    public sealed class {cls} : GameAdapterBase")
    w("    {")
    w("        internal static NetSession Session;")
    w("        internal static NetEvents Events;")
    w("        internal static bool IsClient => Session != null && Session.IsActive && !Session.IsHost;")
    w("        internal static bool ShouldBroadcast => Session != null && Session.IsActive && Events != null && !Events.IsApplyingRemote;")
    w("")
    w("        readonly SceneReplicator _world = new SceneReplicator();")
    w("        Harmony _harmony;")
    w("        float _nextEnemyScan;")
    w("")
    w(f'        public override string GameId => "{_cs_string(game_id)}";')
    if product_name:
        w(f'        protected override string ProductName => "{_cs_string(product_name)}";')
    w("")
    if player:
        w(f"        static readonly Type PlayerType = AccessTools.TypeByName(\"{player.full_name}\");")
        w("")
        w("        public override Transform FindLocalPlayer()")
        w("        {")
        w("            var c = PlayerType != null ? UnityEngine.Object.FindObjectOfType(PlayerType) as Component : null;")
        w("            return c != null ? c.transform : base.FindLocalPlayer();")
        w("        }")
        w("")
    if enemies:
        w("        static readonly Type[] EnemyTypes =")
        w("        {")
        for e in enemies:
            w(f'            AccessTools.TypeByName("{e.full_name}"),')
        w("        };")
        w("")
    w("        public override void OnSessionStarted(NetSession session, NetEvents events)")
    w("        {")
    w("            Session = session;")
    w("            Events = events;")
    w("            _harmony = new Harmony(\"dev.multiengine.adapter.patches\");")
    w("            _harmony.PatchAll(typeof(" + cls + ").Assembly);")
    w("")
    w("            // Replay peers' actions locally. Handlers run with Events.IsApplyingRemote set, so the hooks below don't echo them.")
    for t in types:
        if t.category == "enemy":
            continue
        for m in hookable(t):
            ev = f"{t.name}.{m.name}"
            if t.category == "player":
                # the sender's own avatar: replaying by path would hit *this* machine's player, so just surface it
                w(f'            events.On("{ev}", ev => Debug.Log($"[MultiEngine] player {{ev.SenderId}}: {ev}"));')
            elif m.params:
                w(f'            events.On("{ev}", ev => {{ /* TODO: decode {", ".join(m.params)} from ev.Payload, then call {t.name}.{m.name} */ }});')
            else:
                w(f'            events.On("{ev}", ev => Replay(ev, "{t.full_name}:{m.name}"));')
    w("        }")
    w("")
    w("        public override void OnSessionEnded()")
    w("        {")
    w("            _harmony?.UnpatchSelf();")
    w("            _world.Clear();")
    w("            Session = null;")
    w("            Events = null;")
    w("        }")
    w("")
    w("        public override void Tick(NetSession session)")
    w("        {")
    if enemies:
        w("            // Host runs the monsters; clients see the host's copy (their own AI is switched off by the patches below).")
        w("            if (session.IsHost && Time.unscaledTime >= _nextEnemyScan)")
        w("            {")
        w("                _nextEnemyScan = Time.unscaledTime + 1f;")
        w("                foreach (var t in EnemyTypes)")
        w("                    if (t != null)")
        w("                        foreach (var o in UnityEngine.Object.FindObjectsOfType(t))")
        w("                            _world.Track(session, (Component)o);")
        w("            }")
    w("            _world.Tick(session);")
    w("        }")
    w("")
    w("        /// <summary>Find the same object on this machine by its level path and call the method on it.</summary>")
    w("        static void Replay(GameEvent ev, string method)")
    w("        {")
    w("            var go = WorldIds.FromPayload(ev.Payload);")
    w("            var mi = AccessTools.Method(method);")
    w("            if (go == null || mi == null) return;")
    w("            var target = go.GetComponent(mi.DeclaringType);")
    w("            if (target != null) mi.Invoke(target, null);")
    w("        }")
    w("    }")
    w("")

    # Harmony hooks
    for t in types:
        for m in hookable(t) if t.category != "enemy" else []:
            pid = _ident(f"{t.name}_{m.name}")
            w("    [HarmonyPatch]")
            w(f"    static class Hook_{pid}")
            w("    {")
            w(f'        static MethodBase TargetMethod() => AccessTools.Method("{t.full_name}:{m.name}");')
            w("        static bool Prepare() => TargetMethod() != null;")
            w("        static void Postfix(Component __instance)")
            w("        {")
            w(f"            if ({cls}.ShouldBroadcast) {cls}.Events.Send(\"{t.name}.{m.name}\", 0, WorldIds.Payload(__instance));")
            if m.params:
                w(f"            // TODO: append {', '.join(m.params)} to the payload so peers can replay with the same arguments")
            w("        }")
            w("    }")
            w("")
    for t in enemies:
        for tick in AI_TICK_METHODS:
            if not any(m.name == tick for m in t.methods):
                continue
            pid = _ident(f"{t.name}_{tick}")
            w("    /// <summary>Clients skip this enemy's own AI; its pose comes from the host.</summary>")
            w("    [HarmonyPatch]")
            w(f"    static class NoClientAI_{pid}")
            w("    {")
            w(f'        static MethodBase TargetMethod() => AccessTools.Method("{t.full_name}:{tick}");')
            w("        static bool Prepare() => TargetMethod() != null;")
            w(f"        static bool Prefix() => !{cls}.IsClient;")
            w("    }")
            w("")
    w("}")

    (out / f"{cls}.cs").write_text("\n".join(lines) + "\n", encoding="utf-8")
    (out / f"MultiEngine.Adapters.{_ident(game_name.replace(' ', ''))}.csproj").write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net472</TargetFramework>
    <LangVersion>9.0</LangVersion>
    <BepInExCore Condition="'$(BepInExCore)' == ''">$(MSBuildThisFileDirectory)../../lib/BepInEx/core</BepInExCore>
    <MultiEngineDir Condition="'$(MultiEngineDir)' == ''">$(MSBuildThisFileDirectory){core_dll_dir}</MultiEngineDir>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="UnityEngine.Modules" Version="2021.3.33" IncludeAssets="compile" PrivateAssets="all" />
    <Reference Include="BepInEx"><HintPath>$(BepInExCore)/BepInEx.dll</HintPath><Private>false</Private></Reference>
    <Reference Include="0Harmony"><HintPath>$(BepInExCore)/0Harmony.dll</HintPath><Private>false</Private></Reference>
    <Reference Include="MultiEngine.Core"><HintPath>$(MultiEngineDir)/MultiEngine.Core.dll</HintPath><Private>false</Private></Reference>
    <Reference Include="MultiEngine.BepInEx"><HintPath>$(MultiEngineDir)/MultiEngine.BepInEx.dll</HintPath><Private>false</Private></Reference>
    <PackageReference Include="Microsoft.NETFramework.ReferenceAssemblies" Version="1.0.3" PrivateAssets="all" />
  </ItemGroup>
</Project>
""", encoding="utf-8")

    report = [f"# {game_name}: scaffold report", "", f"Assembly: `{Path(assembly).name}`", ""]
    for cat in CATEGORIES:
        hits = [t for t in types if t.category == cat]
        if not hits:
            continue
        report.append(f"## {cat}")
        for t in hits:
            hooks = ", ".join(m.name for m in hookable(t)) if cat != "enemy" else "AI tick suppressed on clients: " + ", ".join(m.name for m in t.methods if m.name in AI_TICK_METHODS)
            report.append(f"- `{t.full_name}` ({' > '.join(t.base_chain)}): {hooks or 'no hookable methods matched'}")
        report.append("")
    (out / "SCAFFOLD_REPORT.md").write_text("\n".join(report), encoding="utf-8")
    return out / f"{cls}.cs"
