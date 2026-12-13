r"""Cross-check every member a built plugin DLL references against the game's interop assemblies.

Usage:
  set GAMEDIR=<game>\BepInEx\interop          (folder with the interop DLLs)
  set ILDUMP=tools\ildump\bin\Release\net8.0\ildump.dll   (build tools/ildump first)
  python tools/check_refs.py <plugin.dll> [<older plugin.dll whose references are known to work>]

Output: one line per member reference: OK game-def (defined in the game), OK in old refs, OK in game DLL refs,
or NEW (not cross-verified; typically BepInEx/Harmony API, checked at runtime instead).
"""
import re, subprocess, sys, os
D = ["dotnet", os.environ.get("ILDUMP", os.path.join(os.path.dirname(os.path.abspath(__file__)), "ildump", "bin", "Release", "net8.0", "ildump.dll"))]
def run(*a): return subprocess.run(D + list(a), capture_output=True, text=True).stdout
NEW = sys.argv[1]
OLD = sys.argv[2] if len(sys.argv) > 2 else None
GAMEDIR = os.environ["GAMEDIR"]
GAME = {f[:-4]: os.path.join(GAMEDIR, f) for f in os.listdir(GAMEDIR) if f.endswith(".dll")}
for k in ("Il2Cppmscorlib",):  # mscorlib generics resolve by name; checked via 1.0 refs / game refs instead
    GAME.pop(k, None)
strip = lambda s: re.sub(r"\[[^\]]+\]", "", s).replace("netstandard", "").strip()
def memberrefs(path):
    out = run("refs", path); sec = out.split("== MemberRefs")[1].split("== MethodSpecs")[0]
    return [l.strip() for l in sec.splitlines() if l.strip()]
def parent_asm(ref):
    m = re.search(r"\[([^\]]+)\][^\[]*::", ref)  # assembly of the declaring type (last [..] before ::)
    hits = re.findall(r"\[([^\]]+)\]([\w.`/<>,\[\] ]*?)::", ref)
    # declaring type is the token immediately before '::'
    pre = ref.split("::")[0]
    toks = re.findall(r"\[([^\]]+)\]", pre.split(" ")[-1] if " " in pre else pre)
    return toks[0] if toks else None
old = {strip(r) for r in memberrefs(OLD)} if OLD else set()
# game definitions: normalized "RET Type::Name(params)" from find over each member name
defs = {}
def game_has(asm, ref):
    norm = strip(ref)
    name = norm.split("::")[1].split("(")[0].split("<")[0]
    key = (asm, name)
    if key not in defs:
        out = run("find", GAME[asm], "^" + re.escape(name) + "$")
        defs[key] = {re.sub(r" \w+(?=[,)])", "", strip(l.split(" ", 1)[1])) for l in out.splitlines() if l.startswith(("METHOD", "FIELD"))}
    if norm.startswith("field "):
        return any(norm.split("::")[1] in d for d in defs[key])
    if norm in defs[key]: return True
    gen = re.sub(r"(`\d+)<[^:]*?>::", r"\1::", norm)
    return any(re.sub(r"^\S+ ", "", d) == re.sub(r"^\S+ ", "", gen) for d in defs[key])
game_iref = set()
for g in [GAME[k] for k in ("KingArt.BattleLib.Public","KingArt.CommandStream.Public","Assembly-CSharp") if k in GAME]: game_iref |= {strip(r) for r in memberrefs(g)}
fails = 0
for r in memberrefs(NEW):
    asm = parent_asm(r)
    n = strip(r)
    if asm in ("netstandard", None) or "Dow4Fix.Responsive" in r:
        status = "BCL/own"
    elif asm in GAME:
        status = "OK game-def" if game_has(asm, r) else "MISSING in game DLL"
    elif n in old:
        status = "OK in 1.0 refs"
    elif n in game_iref:
        status = "OK in game DLL refs"
    else:
        status = "NEW (not cross-verified)"
    if not status.startswith(("OK", "BCL")): fails += 1
    if status != "BCL/own": print(f"{status:28s} {r}")
print("UNVERIFIED/MISSING:", fails)
