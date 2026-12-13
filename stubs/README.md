# Compile-only stubs (maintainers only)

**Never copy these into a game install.** They contain only the BepInEx, HarmonyX and Il2CppInterop API surface
that the plugins call, with empty bodies. They exist so the plugins can be compiled and cross-checked on a machine
that doesn't have BepInEx: for example, verifying a change against a copy of `BepInEx\interop` alone.

Normal builds don't use them. Normal builds reference the real `BepInEx\core` and `BepInEx\interop` from your game
install.

To use them, compile each `src/*.cs` file into an assembly of the same name (netstandard2.1). The facade
`SystemRuntimeFacade.cs` must be built as `System.Runtime` 6.0.0.0, delay-signed with Microsoft's public key, because the
interop assemblies reference that exact identity. Then build with:

```
dotnet build -c Release -p:UseStubs=true -p:StubDir=<compiled stubs> -p:GameInteropDir=<copy of BepInEx\interop>
```

Each stubbed member mirrors the real API signature. A stub can still be wrong, which is why everything compiled this
way is runtime-tested in the game before release. Afterwards, `tools/check_refs.py` cross-checks every member reference
against the real game interop assemblies.
