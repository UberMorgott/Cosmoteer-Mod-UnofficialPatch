# Unofficial Patch for Cosmoteer

Found a bug caused by this mod? Please [open an issue][issues] here on GitHub,
not in the Steam comments.

Unofficial Patch is an attempt to speed up Cosmoteer and cure its ailments. It
is made mainly to raise performance in single player and multiplayer. Bugs
found along the way are fixed too, hence "unofficial patch". Ships, parts,
balance and visuals stay vanilla. Current version: **0.3.0** (Cosmoteer
`0.30.5`). Full technical list: [FIXES.md](FIXES.md).

## Install

Requires [Yet Another Mod Loader][yaml]. In multiplayer everyone needs the same
version of the mod.

- Steam Workshop: subscribe to [Unofficial Patch][workshop].
- Manual: download a [release][releases] and copy the zip contents into
  `%USERPROFILE%\Saved Games\Cosmoteer\<steamid>\Mods\UnofficialPatch`.

## Performance

Whole mod vs vanilla, 40-ship battle, 60-second average (preliminary pre-0.3.0
measurements, before the `0.3.0` Wave 1-3 optimizations listed below): normal
speed 18.4 → 28.9 FPS; at x8 speed 7.6 → 21.2 FPS, frame p99 276 → 133 ms.

Standalone FPS numbers below are from preliminary pre-0.3.0 measurements in
the same battle on the test system below and are approximate; `0.3.0` adds
Wave 1-3 rendering, physics and memory optimizations on top.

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

## Optional / experimental (off by default)

- **Heat glow quantization (`UNOFFICIAL_PATCH_GLOW_QUANTIZE=1`):** heat pipes,
  heat exchangers and radiators are recoloured on every tiny heat change
  (~19,000 sprites per frame). Opt in to recolour a glow only when its colour
  changes by at least 1/255 (or reaches fully off/on). Kept off by default to
  preserve a strictly zero-visual-loss baseline; preliminary pre-0.3.0
  standalone measurement: moving fleet 60.5 → 127.3 FPS, frame p99
  36.4 → 21.3 ms.
- **Parallel beam step (`UNOFFICIAL_PATCH_BEAM_FROZEN=1`):** Single-player
  only. Queries run in parallel in Creative, serially elsewhere. Multiplayer
  unchanged. Off by default. Evaluates all beams of a tick against
  start-of-step state, then applies hits in vanilla order; combat results can
  differ from vanilla.

## Test system

- CPU: AMD Ryzen 7 9800X3D, 8 cores / 16 threads, 4.7 GHz base, up to 5.2 GHz
  boost
- RAM: 64 GB DDR5 (2 × 32 GB ADATA AX5U6000C3032G), running at 4800 MT/s
- GPU: NVIDIA GeForce RTX 5070 Ti, 16 GB VRAM, driver 617.14
- Storage: Fanxiang S880 4 TB, M.2 NVMe PCIe 4.0 x4, rated up to 7300 MB/s
  read / 6800 MB/s write
- OS: Windows 11 IoT Enterprise LTSC 2024 (24H2), build 26100.8037
- Cosmoteer 0.30.5 (Steam build 26230688), Unofficial Patch 0.3.0
  (benchmark numbers above are preliminary pre-0.3.0 measurements)

All measurements and development were done on this PC.

## Bug reports

[Open an issue][issues].

## Build and test

Requires the .NET 10 SDK and a local Cosmoteer install (`GameBin` in
`UnofficialPatch.csproj`).

```powershell
dotnet build
dotnet test
qgate -All -Full
```

[issues]: https://github.com/UberMorgott/Cosmoteer-Mod-UnofficialPatch/issues
[releases]: https://github.com/UberMorgott/Cosmoteer-Mod-UnofficialPatch/releases
[workshop]: https://steamcommunity.com/sharedfiles/filedetails/?id=3832853143
[yaml]: https://steamcommunity.com/sharedfiles/filedetails/?id=3577650065
