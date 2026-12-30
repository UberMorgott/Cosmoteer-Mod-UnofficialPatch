# Unofficial Patch — Agent & Contributor Rules

Single source of truth for all contributors and AI agents (Claude Code, Codex, Gemini/Antigravity, etc.).

## Product contract
- **100% vanilla-faithful by default:** ships, parts, balance, mechanics, visuals unchanged. Rule/balance/visual-changing features require a GitHub Issue OK first.
- **No opt-in player features:** every shipped fix/optimization is default-ON (`!= "0"` kill-switch env var) with proven gain or confirmed vanilla bug fix. Diagnostics stay off.
- **MP lockstep determinism (mandatory):** sim/physics/pathing/AI/construction/money/stasis/nuggets may read ONLY synced sim state (never local player, camera, wall clock, non-synced order). Pure optimizations must match vanilla sim hashes & `GetIntegrityHash` bit-for-bit; bug fixes must be identically deterministic across all peers. All MP peers require identical effective mod/patch sets.
- **Fail-closed on game updates:** vanilla IL SHA-256 mismatch → roll back ALL patches and run vanilla.
- **Release gate:** publish to GitHub/Workshop only after Bench A/B proves measurable gain (fewer GC pauses / lower frame p99 / higher FPS / lower allocs) with no regressions on the exact release DLL SHA-256.

## Code culture & zero-alloc discipline
- **Root cause only, smallest complete change:** one universal chokepoint over per-call-site hacks; deletion beats addition; no dead code, unused wrappers, or speculative knobs; match `.editorconfig`.
- **Grounded on real source:** verify exact Cosmoteer types, fields, IL, callers, and `GetIntegrityHash` in decompiled code — never guess APIs or numbers.
- **Done = shown evidence:** cite exact commands, test counts, DLL SHA-256, A/B metrics, and explicitly state anything untested/risky.
- **Zero-alloc new hot-path work (`Update`/`FixedUpdate`/`BeforeDraw`/`Draw`/physics/pathing):** 0 B steady-state allocs (prove with `GC.GetAllocatedBytesForCurrentThread()` where feasible; note existing `PathingBfsPool` keeps vanilla's outer iterator). No LINQ, closures, `yield return`, `Delegate.Method`, per-frame `Harmony.GetPatchInfo`, or `IEnumerable<T>` boxing on `List`/`Dictionary.Keys` (use concrete struct enumerators). Reuse `TempList`/`TempHashSet`/`TempDictionary`/`TempQueue` with `try`/`finally` disposal, `AccessTools.FieldRefAccess`, and leak-free `ConditionalWeakTable`. No new heap allocation analyzer or InspectCode advisories.
- **No extra deps:** reuse Cosmoteer & `.NET 10` BCL primitives. Never commit secrets, local paths, `.pdb`/`.log`, or `TestResults/`.

## Harmony architecture
- Pin every target & critical dependency via `Patcher.RequireIl` (normalized original IL SHA-256 via `PatchProcessor.GetOriginalInstructions`).
- Register every module as an explicit atomic `PatchGroup` in `src/Patcher.cs` (`Patches`, full `Dependencies` incl. iterator `MoveNext` & generic instantiations, `RequiresGroups`, `Initialize`/`Disable`). Keep `RollBack()` independent of target resolution.
- Startup preflights original vanilla IL across ALL groups before filtering; if another C# Harmony mod owns a target/dep at startup, back off that group and its transitive dependents with `Log.Warn(...)`.

## Build & tests
- Prerequisites: `.NET 10` SDK (`net10.0`, `LangVersion 12`), xUnit v3 (`xunit.v3.mtp-off`), `dotnet tool install -g BepInEx.AssemblyPublicizer.Cli`, local Cosmoteer install + Yet Another Mod Loader (`3577650065`).
- Portable paths via env vars: `COSMOTEER_GAME_BIN` (default `D:\Steam\steamapps\common\Cosmoteer\Bin`), `COSMOTEER_MODLOADER_DIR` (default `D:\Steam\steamapps\workshop\content\799600\3577650065`).
- Harmony tests MUST use `[Collection("Harmony")]` (`DisableParallelization = true`), clean up `Patcher.HarmonyId` via `Patcher.RollBack(...)` (scoped `UnpatchAll(testOwnerId)` allowed only for isolated foreign fixtures), and call `GC.SuppressFinalize(obj)` on `GetUninitializedObject` shells.
- Include differential vanilla-vs-patched, rollback/foreign-owner, and hot-path alloc tests.
- Pre-PR checks: `dotnet build UnofficialPatch.sln -c Release`, `dotnet test UnofficialPatch.sln`, `dotnet format UnofficialPatch.sln --verify-no-changes` (maintainers also run `qgate -All -Full`).

## Multi-agent PR workflow
- **Branch & PR only:** branch `feat/<slug>` or `fix/<slug>`, one logical change per PR; never push directly to `main`.
- **Claim scope first:** post exact target classes/methods in an Issue or Draft PR before coding to avoid multi-agent collisions.
- **Maintainer merge gate (`UberMorgott`):** every PR undergoes full lint/gate (`qgate -All -Full`, tests, Harmony/IL) + 3-family AI audit (Claude, Codex/GPT, Gemini) → maintainer requests revisions or applies final fixes and merges. **Optional fast-track:** collaborators who install and run `UberMorgott/quality-gate` (`qgate -All -Full`) locally and attach a green log can skip the maintainer's lint pass to speed up review (note: `qgate` is very CPU/RAM-heavy). **Fallback:** if `UberMorgott` is unreachable for >7 consecutive days after a documented review request, trusted collaborators may merge via PR into `main` (no direct pushes) only after the same 3-family audit, all findings resolved, and all checks + in-game/MP verifications pass on the final PR HEAD.
- **Required per PR:**
  - **Real in-game test proof:** clean `UnofficialPatch.log` (0 errors/unexpected rollbacks; only expected compatibility warnings), exact tested commit/DLL SHA-256 & game build, A/B metrics (FPS, p99, alloc, GC) or bug repro, visual check if render/UI touched.
  - **MP determinism proof:** sim hash / `GetIntegrityHash` parity vs vanilla (or all-peer deterministic parity for bug fixes), identical effective MP patch sets.
  - Add `(unreleased)` English bullet in `FIXES.md`; fill `.github/pull_request_template.md`.
  - **Do NOT touch** `mod.rules` version or `docs/workshop/*.txt` (maintainer updates on release).
- **Conventions:** English code/comments/Conventional Commits; UTF-8 no BOM; keep all 8 `strings/<lang>.rules` keys in sync if UI text added. Open work: `TASKS.md`; community bugs: `BACKLOG.md`.
