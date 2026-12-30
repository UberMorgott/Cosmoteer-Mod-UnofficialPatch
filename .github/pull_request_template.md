## Summary
- Problem & fix:
- Scope claim (Issue / Draft PR):

## PatchGroup & Targets
- Group / kill-switch (`!= "0"`):
- Targets & `Dependencies` / `RequiresGroups`:

## Author Checklist
- [ ] 100% vanilla-faithful gameplay/visuals; zero-alloc new hot-path work
- [ ] MP lockstep deterministic (`GetIntegrityHash` / sim hashes verified; identical effective MP mod sets)
- [ ] Vanilla IL SHA-256 pinned (`Patcher.RequireIl`), atomic `PatchGroup` + `Disable()` rollback
- [ ] `dotnet build UnofficialPatch.sln -c Release`, `dotnet test UnofficialPatch.sln`, `dotnet format UnofficialPatch.sln --verify-no-changes` pass (`[Collection("Harmony")]`, `Patcher.RollBack`, `GC.SuppressFinalize`)
- [ ] Tested in real Cosmoteer (`UnofficialPatch.log` clean — 0 errors/unexpected rollbacks; visual check if render/UI)
- [ ] `(unreleased)` line in `FIXES.md`; `mod.rules` version & `docs/workshop/*` untouched

## In-Game, Determinism & Benchmark Evidence
- Tested commit & Release DLL SHA-256:
- Cosmoteer build:
- In-game log / determinism hashes / A/B metrics (FPS, p99, alloc, GC) or repro:

## Maintainer Audit Gate
- [ ] `qgate -All -Full` green on final PR HEAD
- [ ] 3-family AI audit complete & findings resolved (Claude / Codex / Gemini)
