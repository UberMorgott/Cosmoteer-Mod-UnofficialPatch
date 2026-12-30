# Unofficial Patch mod: open tasks

Current release: **0.5.0** (Cosmoteer `0.30.5`).
Every shipped optimization is ON by default (zero experimental/opt-in features
remain). Diagnostic flags (`FP_STATS`, `FP_THREADS`, `TOI_VERIFY`) remain off.

## Completed in v0.5.0

- [x] Added `BlueprintQueryIndex` (`UNOFFICIAL_PATCH_BLUEPRINT_QUERY_INDEX=0`):
  scoped lazy `O(1)` spatial indices inside `ShipUpdateInfo.CanApplyBlueprints`
  and pooled `TempHashSet<DoorInfo>` door-copy deduplication (`O(D²)` → `O(D)`)
  in `SelectPartsState.CopyParts`.
- [x] Added `PathingBfsPool` (`UNOFFICIAL_PATCH_PATHING_BFS_POOL=0`): pooled
  `TempHashSet` + dual `TempQueue` with guaranteed `finally` disposal in
  `PathManager.BreadthFirstPassabilitySearch` (bit-exact traversal order).
- [x] Added `WorldExitLeakFixes` (`UNOFFICIAL_PATCH_WORLD_EXIT_LEAK_FIXES=0`):
  disposes `BuildToolbox._ftlOverlayTex` VRAM texture in `GameGui.Dispose` and
  clears stale `BaseSelectionState.s_flashingDoors` entries for the disposed
  `SimRoot`.
- [x] Added `RepairOverclockFix` (`UNOFFICIAL_PATCH_REPAIR_OVERCLOCK_FIX=0`):
  fixes `ShipConstructionToggle.OnConstructionChanged` ignoring `IsRepair` so
  Repair All preserves overclocks (leaving `Ship.SaveDesignToTextureData`
  untouched).
- [x] Added per-module Harmony compatibility backoff in `Patcher.cs`: validates
  original vanilla IL before filtering and backs off only the colliding atomic
  patch group with a `WRN` log entry when another Harmony mod patches that
  target (game DLL mismatches still roll back all patches to vanilla).

## Completed in v0.4.0

- [x] Added default-ON, zero-visual-loss huge-sector and per-frame optimizations:
  `ExplorationFastPath`, `LargeMapHudOptimizations`, `IdleShipTickSkip`,
  `SimNuggetManager.Update` empty-tree bypass + zero-closure radar dot scan, and
  zero-alloc `HarmonySharedState` foreign-owner scan cache in
  `BlueprintToggleEvaluation.BeginValidatedUpdate()`.
- [x] Full headless unit test suite passing (`549/549`).
- [x] Verified headless simulation determinism and allocation savings on
  `debris-sector` (headless Career 121×121 revealed sector, 160 asteroids, 60
  wrecks, 4,200 nuggets, 28 ships): `70/70` sampled hashes identical over
  `2,100` ticks; matched-load headless allocations `2,698 → 30.2 KiB/frame`
  (`-98.9%` vs vanilla, `-82.4%` vs `0.3.1`), `8.92 → 0.59 MiB/tick` (`-93.3%`
  vs vanilla, `-78.4%` vs `0.3.1`), GC pause `61.0 → 6.9 ms/s` (`-88.7%` vs
  vanilla, `-72.6%` vs `0.3.1`).
- [x] Verified local RTX 5070 Ti D3D11 visual parity & rendering (single-rep
  with screenshots, `1280×720`) across `debris-sector` (`94.2 → 510.6 FPS`,
  `70/70` hashes), `fleet-combat` (`21.1 → 43.2 FPS`, `40/40` hashes),
  `fleet-move` (`26.6 → 71.6 FPS`, `30/30` hashes), and real 34.7 MB Career
  save (`12/12` hashes, `0` errors/warnings).

## Completed in v0.3.1

- [x] Deleted `BeamFrozen` (`UNOFFICIAL_PATCH_BEAM_FROZEN`) and its flaky test.
- [x] Replaced opt-in `GlowQuantize` (`UNOFFICIAL_PATCH_GLOW_QUANTIZE`) with
  default-ON, zero-visual-loss `ColorUpdateStayRegistered` and
  `ThermalValueCoalesce`.
- [x] Fixed Harmony test flake (full test suite passing 515/515).
- [x] Verified headless simulation determinism (`100` sampled hashes over `3000`
  combat ticks, `3000/3000` nebula ticks) and 40-ship headless ablation (`-67%` to `-77%`
  allocation reduction).
- [x] Deleted parked branch `perf/sim-thread` and its worktree.

## Local D3D11 benchmark & Workshop media refresh

- [ ] Run clean matched A/B D3D11 benchmarks on the local RTX 5070 Ti
  (`bench.exe` on `scenarios\fleet-combat.json` x1 and x8, plus moving-fleet /
  far-view, with frame-hash capture enabled) comparing vanilla vs `0.5.0`.
- [ ] Refresh headline FPS numbers (currently preliminary pre-0.3.0
  measurements) in `README.md`, `mod.rules`, and all 8 `docs/workshop/*.txt`
  files.
- [ ] Capture fresh same-tick screenshots (`docs/workshop_screens/*`) for
  vanilla vs `0.5.0` at the same sim tick and camera (x1 and x8), labeled with
  tick, instant FPS, and 60 s run average.

## Multiplayer verification

- [ ] Live MP lobby check with `0.5.0` on all sides (`ModifiesGameplay = true`:
  mixed lobbies are not supported).
