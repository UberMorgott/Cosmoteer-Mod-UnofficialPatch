# Unofficial Patch mod: open tasks

Current release: **0.3.0** (`f9e2e77`, Cosmoteer `0.30.5`).
Every shipped optimization is ON by default (except the two explicit opt-in
experiments: `UNOFFICIAL_PATCH_GLOW_QUANTIZE` and
`UNOFFICIAL_PATCH_BEAM_FROZEN`). Diagnostic flags (`FP_STATS`, `FP_THREADS`,
`TOI_VERIFY`, `BEAM_FROZEN_ORACLE`) remain off.

## v0.3.0 benchmark rerun & Workshop refresh

- [ ] Run clean matched A/B benchmarks on a quiet PC (after reboot) comparing
  vanilla vs `0.3.0`: `bench.exe` on `scenarios\fleet-combat.json` (x1 and x8,
  variants `base+fh,perf+fh`, frame-hash capture enabled) plus moving-fleet /
  far-view.
- [ ] Refresh headline performance numbers (currently preliminary pre-0.3.0
  measurements) in `README.md`, `mod.rules`, and all 8 `docs/workshop/*.txt`
  files.
- [ ] Capture fresh same-tick screenshots (`docs/workshop_screens/*`) for
  vanilla vs `0.3.0` at the same sim tick and camera (x1 and x8), labeled with
  tick, instant FPS, and 60 s run average.
- [ ] Publish Workshop update (`-dependency 3577650065`, visibility unchanged,
  `-dry-run` first) with updated content, texts, preview, and refreshed
  screenshots.

## `BEAM_FROZEN` decision & flaky test

- [ ] Root-cause and fix flaky
  `BeamFrozenTests.WorkersMatchOracleBitForBit(workers: 1, seed: 3)` (failed
  2/4 `qgate` runs under load; suspect timing assertion `p.Serial < o.Serial`
  in `BeamFrozenTests.cs`).
- [ ] Re-measure `UNOFFICIAL_PATCH_BEAM_FROZEN=1` on `0.3.0` main (clean
  matched A/B x8 interleaved: tick median, frame p99, alloc/GC, actual sim
  speed; the prior -11% figure predates `BEAM_OWN_SKIP`, `TOI_INCREMENTAL`,
  and Wave 1-3).
- [ ] Decide fate of `BEAM_FROZEN`:
  - If a real gain remains: verify `det-x8` 3000-tick self-determinism, oracle
    vs workers 1/2/8, party-wide MP session contract + `AuditedMode`,
    two-instance `mp-stand` tick-hash parity, and Codex review before enabling
    by default.
  - If no meaningful gain remains: delete the module.

## Multiplayer verification

- [ ] Live MP lobby test with `0.3.0` on all sides (`ModifiesGameplay = true`:
  mixed lobbies are not supported).
- [ ] `InputDelay` (reverted from shipped set, preserved in `fa119fc`;
  `NetTelemetry` remains shipped): only revisit with >=3 clients + a bursty
  latency/loss profile and without `/(1-loss)` inflation on the max-based
  estimate.
- [ ] Mod-only parallel race (content mod wiring a converter trigger in
  parallel bucket -24/-25 into `StatusValueRegulator`,
  `Emitter.OnFireTriggered`, or `TriggeredPartSwap`): revisit only on a
  confirmed report.

## Parked experiments

- [ ] Parked branch `perf/sim-thread`: review, resume, or clean up when ready.
- [ ] `TempHashSet<T>` trim-on-recycle: not shipped; revisit only with
  profiled `(Capacity, Count)` recurrence and real `Clear` time evidence.
- [ ] `UNOFFICIAL_PATCH_GLOW_QUANTIZE`: keep opt-in (off by default) to
  preserve a strictly zero-visual-loss baseline unless visual policy changes.
