# Unofficial Patch for Cosmoteer

Found a bug caused by this mod? Please [open an issue][issues] here on GitHub,
not in the Steam comments.

Unofficial Patch is an attempt to speed up Cosmoteer and cure its ailments. It
is made mainly to raise performance in single player and multiplayer. Bugs
found along the way are fixed too, hence "unofficial patch". Ships, parts,
balance and visuals stay vanilla. Every optimization is enabled by default with
zero visual loss. Current version: **0.5.0** (Cosmoteer `0.30.5`). Full
technical list: [FIXES.md](FIXES.md).

## Install

Requires [Yet Another Mod Loader][yaml]. In multiplayer everyone needs the same
version of the mod.

- Steam Workshop: subscribe to [Unofficial Patch][workshop].
- Manual: download a [release][releases] and copy the zip contents into
  `%USERPROFILE%\Saved Games\Cosmoteer\<steamid>\Mods\UnofficialPatch`.

## Performance

Whole mod vs vanilla, 40-ship battle, 60-second average (preliminary pre-0.3.0
measurements, before the `0.3.0`–`0.5.0` optimizations listed below): normal
speed 18.4 → 28.9 FPS; at x8 speed 7.6 → 21.2 FPS, frame p99 276 → 133 ms.

Standalone FPS numbers below are from preliminary pre-0.3.0 measurements in
the same battle on the test system below and are approximate; `0.3.0`–`0.5.0`
add the rendering, physics, thermal-glow, large-sector, blueprint, pathing and
memory optimizations below on top. Headless verification on `0.3.1` confirmed bit-exact simulation
determinism (`100` sampled hashes over `3000` combat ticks, `3000/3000` nebula
ticks) and `-67%` to `-77%` allocation reduction in 40-ship headless
benchmarks. Headless verification on `0.4.0` confirmed bit-exact simulation
determinism (`70/70` sampled hashes identical over `2,100` ticks in headless
`debris-sector`: Career 121×121 revealed sector, 160 asteroids, 60 wrecks,
4,200 nuggets, 28 ships) and matched-load headless allocations
`2,698 → 30.2 KiB/frame` (`-98.9%` vs vanilla, `-82.4%` vs `0.3.1`),
`8.92 → 0.59 MiB/tick` (`-93.3%` vs vanilla, `-78.4%` vs `0.3.1`), and GC
pause `61.0 → 6.9 ms/s` (`-88.7%` vs vanilla, `-72.6%` vs `0.3.1`). Local
D3D11 visual & parity runs on RTX 5070 Ti (`1280×720`, `0.4.0` vs vanilla,
single-rep with screenshots) confirmed intact rendering and bit-exact sim
hashes across `debris-sector` (`94.2 → 510.6 FPS`, `2,842 → 32.2 KiB/fr`,
`70/70` hashes), 40-ship `fleet-combat` (`21.1 → 43.2 FPS`, p99
`121.6 → 72.6 ms`, `40/40` hashes), 40-ship `fleet-move` (`26.6 → 71.6 FPS`,
p99 `68.8 → 26.5 ms`, `30/30` hashes), and a real 34.7 MB Career save
(`261 → 58 KiB/fr`, `12/12` hashes).

- **Huge blueprints & crew-pathing BFS (`0.5.0`, default-ON, zero
  visual/gameplay loss):**
  - **Huge-blueprint query index (`BlueprintQueryIndex`):** builds scoped,
    lazily populated `O(1)` spatial indices inside
    `ShipUpdateInfo.CanApplyBlueprints` and replaces `O(D²)` door-copy lookups
    in `SelectPartsState.CopyParts` with a pooled `TempHashSet<DoorInfo>`
    (`O(D)`).
  - **Pooled crew-pathing BFS (`PathingBfsPool`):** reuses a pooled
    `TempHashSet` and dual `TempQueue` with guaranteed `finally` disposal in
    `PathManager.BreadthFirstPassabilitySearch`, preserving bit-exact traversal
    order.

- **Large explored sectors, asteroid fields, wrecks & scattered loot (`0.4.0`,
  default-ON, zero visual/gameplay loss):**
  - **Zero-alloc Harmony patch-state cache (`BlueprintToggleEvaluation`):**
    caches the per-frame `HarmonySharedState` foreign-owner scan in
    `BeginValidatedUpdate()` until Harmony's patch table actually mutates,
    skipping `Harmony.GetPatchInfo` deserialization and LINQ owner scans across
    ~65 patched methods every frame (~150+ KiB/frame saved, cutting GC pauses).
  - **Fully-explored sectors (`ExplorationFastPath`):** tracks the unexplored
    cell count in `ExplorationManager` so revealed maps skip `O(W*H)` grid
    scans in `O(1)` while preserving radar refresh, breadcrumbs, texture
    transitions and outside-grid queries.
  - **Minimap & HUD indicators (`LargeMapHudOptimizations`):** replaces `O(M²)`
    minimap indicator removals with `O(M)` `TempHashSet` lookups, guards empty
    seen-indicator pruning, caches `ObjectIndicator` distance strings by exact
    float bits/format/locale, and skips mission association cache expiry scans
    until the earliest expiry time.
  - **Idle asteroids, wrecks & weapons (`IdleShipTickSkip`):** skips empty
    tile/part status ticks on idle asteroids and wrecks and lazily registers
    `BulletEmitter` `UpdateCallback(-1)` only while active offsets exist.
  - **Scattered loot radar dots (`NonSimUpdateAlloc`):** `SimNuggetManager.Update`
    bypasses empty trees and runs a zero-closure radar dot scan while retaining
    deterministic radar refresh and `UniqueID` sort order.

- **Blueprint toggles:** every frame, every ship re-checked the toggles of its
  parts, even when nothing had changed. Now this happens only after a change.
  Close view 152 → 552 FPS, far view 31.6 → 44.3 FPS, far view at x8
  21.2 → 23.9 FPS.
- **Fast speed in single player (x2-x8):** when the computer could not keep
  up, the game squeezed up to 8 game steps into each frame and the picture
  nearly froze. Now each frame runs only as many steps as fit, so the game
  runs slower than the chosen speed but stays smooth. Multiplayer is not
  affected. At x8: 7.7 → 17.6 FPS, frame p99 363 → 148 ms.
- **Ship, crew and indicator drawing:** when one sprite of a ship changed, the
  whole ship layer was sent to the graphics card again (about 7 ms per frame
  with 40 ships in view; far view 44.8 → 65.0 FPS, far view at x8
  23.3 → 26.7 FPS). Now only changed ranges are uploaded for ship parts,
  static crew sprite lists and ship indicator quad lists, and tail removals
  shrink lists directly.
- **Direct3D 11 state caching:** rendering repeatedly rebound unchanged
  shaders, constant buffers, textures, samplers and input-assembler state, and
  dirtied constant buffers when values had not changed. A per-context state
  cache now skips redundant binds and batches deferred texture/sampler updates
  while keeping graphics state bit-identical.
- **Exact in-place sprite colour updates:** colour-only updates on ship
  sprites (heat glows, indicator lights, damage flashes) rebuilt the whole
  464-byte sprite quad with trigonometry and four vertex rotations. Colour-only
  updates now overwrite only the four vertex colours in place, bit-identical.
- **Thermal glow fan-out coalescing:** during render smoothing, every moving
  radiator notified all downstream thermal-glow pipes and exchangers
  (`O(R*P)`), even though sprite colour updates wait until draw time. Audited
  thermal subnetworks now coalesce that fan-out to once per query, reducing
  notification fan-out from `O(R*P)` to `O(P)` (with cached reference checks
  per radiator), bit-exact with zero visual loss.
- **Persistent colour-update subscriptions:** sprites coloured by
  `PartValueColor` unsubscribed from `BeforeDraw` after a single quiet frame
  and resubscribed on the next change, churning delegate arrays. They now stay
  subscribed while attached and return early on clean frames, with zero visual
  loss.
- **Unused roof decal passes:** every ship render stage switched to, cleared
  and redrew the roof decal render target, even on stages whose layers never
  read roof textures (floors, turrets, low doodads). Those stages now skip the
  pass; asteroids, walls, roofs and modded shaders keep the original pass.
- **Idle helper threads:** the game's helper threads kept the processor busy
  while waiting for work. Now they sleep and wake up the moment work arrives,
  leaving more processor power for the real work. The game runs a few percent
  faster.
- **Heat effect values:** radiator and heat exchanger effects were re-checked
  every frame, although most had already settled. Now settled values rest
  until something changes. Close view 441 → 542 FPS, frame p99
  15.0 → 6.7 ms.
- **Collisions of fast objects and physics broadphase:** after every bullet
  hit the game re-checked all ~4,900 contacts on one processor core. Now
  checks run on all cores, and repeat checks cover only the ~300 contacts that
  changed. Removing and moving physics fixtures also uses O(1) broadphase
  unbuffering with deduplication instead of linear scans. Collision results
  are identical.
- **Ship outline:** after any destroyed part the ship's outline was rebuilt
  from scratch. Now it is kept when the destroyed part cannot change it, and
  the rebuild itself does less repeated work.
- **Starting and stopping effects:** when a sound, effect, beam or crew member
  started or stopped, the game searched a list of thousands of objects the
  slow way. Now it uses a much faster lookup.
- **Beams:** every beam tested hundreds of its own ship's parts that it can
  never hit. These parts are now skipped. Hits and damage are unchanged.
- **Construction refresh:** every destroyed part triggered a walk through the
  whole ship to refresh construction work, even with nothing queued. Now
  skipped when nothing is queued (about 1 ms per game step in a 40-ship
  battle).
- **Decals on broken ships:** when a ship broke apart, each decal was looked
  up by its name, letter by letter. Now a ready table is used (about 0.5 ms
  per game step in a 40-ship battle).
- **Fewer short stutters:** the game briefly pauses to clean up memory it no
  longer needs. Many hot paths that kept creating throwaway data or leaking
  pooled collections every frame or step — subnetwork queries, weapon sights
  and secondary beam raycasts, ship splits, ship contiguity and bounding
  circles, non-sim per-frame updates, six pooled-collection leak sites (team
  sight refresh, ship selection underlays, area/grid status hit effects), part
  toggles, galaxy map labels, muted music layers, thrusters, minimap
  particles, nebula checks, status effects, sounds and drawing — now reuse
  memory and return pooled collections, so GC pauses come far less often.
  Music sounds exactly the same.

## Bug fixes

- **Repair All overclock preservation (`0.5.0`):**
  `ShipConstructionToggle.OnConstructionChanged` ignored `IsRepair`, causing
  Repair All to trip `OverclockConstructionOverride` and reset or lose
  overclocks. Pure repair additions now preserve overclocks, while queued
  removals (including underlying part replacements) still count as non-repairs
  and `Ship.SaveDesignToTextureData` stays untouched.
- **World-exit VRAM & flashing-door leaks (`0.5.0`):** disposes
  `BuildToolbox._ftlOverlayTex` in `GameGui.Dispose` and removes stale
  `BaseSelectionState.s_flashingDoors` entries for the disposed `SimRoot`.
- **Multiplayer desyncs:** player money, station delivery missions and crew
  working on another ship's job could be changed from two places at once, so
  players' games could drift apart. These changes are now applied one by one
  in a fixed order.
- **RGB Max colour blend** picked the smallest colour value instead of the
  largest and produced broken colours. Fixed.
- **Physics thread-static leaks:** `PhysicsExtensions.TestPointFirst` and both
  `RayCastFirst` overloads left thread-local hit data and callback references
  set after returning, risking stale hit data on misses and retained closures.
  Now cleared in a `finally` block.
- **Title-screen news button:** returning to the title screen or switching
  title backgrounds could hide the news button when news or alerts were
  already loaded (`TitleScreen.Pushed`). Now refreshed on return.
- **Pooled effect anchor reuse:** pooled multi-media effect anchors allocated
  a new finalizable `WeakReference` on every reuse instead of reusing the
  existing one via `SetTarget`. Fixed.
- The mod log writes a short network summary every 10 seconds (freezes, ping
  per player) to help find the cause of multiplayer lag.

## Mod compatibility

- **Per-module Harmony backoff (`0.5.0`):** `Patcher` validates original
  vanilla IL before filtering and backs off only the colliding atomic patch
  group (`PlayerMoney` + `PlayerMoneyFlush`, `ShaderConstantBoxing` +
  `D3D11StateCache`, `RoofSetupSkip`, etc.) when another C# Harmony mod loads
  before `UnofficialPatch` and patches a target or dependency at startup
  (plus per-frame runtime guards for D3D11, Roof, Blueprints, Smoothed and
  Exploration), logging a `WRN` entry instead of disabling the entire mod.
  Game DLL updates that change vanilla IL still roll back everything to
  vanilla. In multiplayer, all peers still need identical effective mod sets.

## Test system

- CPU: AMD Ryzen 7 9800X3D, 8 cores / 16 threads, 4.7 GHz base, up to 5.2 GHz
  boost
- RAM: 64 GB DDR5 (2 × 32 GB ADATA AX5U6000C3032G), running at 4800 MT/s
- GPU: NVIDIA GeForce RTX 5070 Ti, 16 GB VRAM, driver 617.14
- Storage: Fanxiang S880 4 TB, M.2 NVMe PCIe 4.0 x4, rated up to 7300 MB/s
  read / 6800 MB/s write
- OS: Windows 11 IoT Enterprise LTSC 2024 (24H2), build 26100.8037
- Cosmoteer 0.30.5 (Steam build 26230688), Unofficial Patch 0.5.0
  (benchmark numbers above are preliminary pre-0.3.0 measurements; headless
  allocation and determinism figures are from `0.3.1`–`0.4.0`)

All measurements and development were done on this PC.

## Bug reports

[Open an issue][issues].

## Build and test

Requires the .NET 10 SDK and a local Cosmoteer install (`GameBin` in
`UnofficialPatch.csproj`). Headless unit tests run via xUnit v3 without a game
instance.

```powershell
dotnet build
dotnet test
qgate -All -Full
```

[issues]: https://github.com/UberMorgott/Cosmoteer-Mod-UnofficialPatch/issues
[releases]: https://github.com/UberMorgott/Cosmoteer-Mod-UnofficialPatch/releases
[workshop]: https://steamcommunity.com/sharedfiles/filedetails/?id=3832853143
[yaml]: https://steamcommunity.com/sharedfiles/filedetails/?id=3577650065
