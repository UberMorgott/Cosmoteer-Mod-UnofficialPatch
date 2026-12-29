# Unofficial Patch mod: open tasks

Current release: **0.3.1** (Cosmoteer `0.30.5`).
Every shipped optimization is ON by default (zero experimental/opt-in features
remain). Diagnostic flags (`FP_STATS`, `FP_THREADS`, `TOI_VERIFY`) remain off.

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
  far-view, with frame-hash capture enabled) comparing vanilla vs `0.3.1`.
- [ ] Refresh headline FPS numbers (currently preliminary pre-0.3.0
  measurements) in `README.md`, `mod.rules`, and all 8 `docs/workshop/*.txt`
  files.
- [ ] Capture fresh same-tick screenshots (`docs/workshop_screens/*`) for
  vanilla vs `0.3.1` at the same sim tick and camera (x1 and x8), labeled with
  tick, instant FPS, and 60 s run average.

## Multiplayer verification

- [ ] Live MP lobby check with `0.3.1` on all sides (`ModifiesGameplay = true`:
  mixed lobbies are not supported).
