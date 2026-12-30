using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using Cosmoteer.Ships.Parts;
using Cosmoteer.Ships.Parts.Weapons;
using Cosmoteer.Ships.Statuses;
using Cosmoteer.Ships.Statuses.Subhandlers;
using Halfling.Geometry;
using Halfling.Scene2D;
using Halfling.Timing;
using HarmonyLib;

namespace UnofficialPatch;

/// <summary>
/// Eliminates two idle per-ship / per-weapon tick costs on ships and wrecks without changing simulation results:
/// <list type="number">
/// <item><see cref="ShipStatusManager.FixedUpdate"/> stays registered in bucket 6 and preserves pending-handler merging
/// and exact handler order, but returns immediately when both handler lists are empty and skips empty exact
/// <see cref="TileStatusHandler"/> / <see cref="PartStatusHandler"/> instances whose <c>StatusCount == 0</c> and that
/// have no pending expiry/ticker entries, custom-shape effect node, continuous effects, tile transfers, or diffusion
/// bounds. Coexists with <see cref="StatusTempDispose"/> (no shared target) and keeps <c>GetIntegrityHash</c> identical.</item>
/// <item><see cref="BulletEmitter"/> registers its bucket <c>-1</c> <c>UpdateBulletOffsetsBeforeUpdate</c> callback
/// lazily when <c>_bulletOffsets</c> becomes non-empty and unregisters when it drains to empty, tracking exact
/// per-emitter registration state so <see cref="PartsManager.UnregisterUpdateCallback"/> never throws on unmatched
/// unregister and detach/reattach with outstanding offsets stays identical to vanilla.</item>
/// </list>
/// Off: <c>UNOFFICIAL_PATCH_IDLE_SHIP_TICK_SKIP=0</c>.
/// </summary>
internal static class IdleShipTickSkip
{
    internal static readonly bool Requested = IsRequested(Environment.GetEnvironmentVariable("UNOFFICIAL_PATCH_IDLE_SHIP_TICK_SKIP"));
    internal static bool IsRequested(string? value) => value != "0";

    private const BindingFlags DeclaredAll = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private const string ShipStatusManagerFixedUpdateIlSha256 = "5AB4459449EA2153100169FD03FAD004A136A3B0502B9F5EFB3DC4FE58882A1B";
    private const string BulletEmitterOnPartAttachedIlSha256 = "BAC7FBDE96815528F85F522A15E7CA0FE1D09000C33A4DB51A6CD018CC4B5470";
    private const string BulletEmitterOnPartDetachingIlSha256 = "D3AD641B1C39E52180AB177679AEB5F52A462C7C15700660562C14759BE48FFA";
    private const string BulletEmitterEmitIlSha256 = "4733E0265D587DCA9E3C0CD3FB21028C386F8EB52FAE3AB608C77E47B1F09C3C";
    private const string BulletEmitterUpdateOffsetsIlSha256 = "9EF15ABABE3BDF074CFE56BA7333BBEE228A0B6CE12F160621A7DDB45E1901E8";

    internal static readonly MethodInfo ShipStatusManagerFixedUpdateTarget = RequireMethod(typeof(ShipStatusManager), "FixedUpdate");
    internal static readonly MethodInfo BulletEmitterOnPartAttachedTarget = RequireMethod(typeof(BulletEmitter), "OnPartAttached");
    internal static readonly MethodInfo BulletEmitterOnPartDetachingTarget = RequireMethod(typeof(BulletEmitter), "OnPartDetaching");
    internal static readonly MethodInfo BulletEmitterEmitTarget = RequireMethod(typeof(BulletEmitter), "Emit");
    internal static readonly MethodInfo BulletEmitterUpdateOffsetsTarget = RequireMethod(typeof(BulletEmitter), "UpdateBulletOffsetsBeforeUpdate");

    private static readonly MethodInfo InterfaceFixedUpdateMethod = RequireMethod(typeof(IFixedUpdateableSceneObject), nameof(IFixedUpdateableSceneObject.FixedUpdate));
    private static readonly MethodInfo ShouldSkipEmptyManagerMethod = RequireMethod(typeof(IdleShipTickSkip), nameof(ShouldSkipEmptyManager));
    private static readonly MethodInfo DispatchHandlerFixedUpdateMethod = RequireMethod(typeof(IdleShipTickSkip), nameof(DispatchHandlerFixedUpdate));

    internal static readonly (MethodInfo Target, string IlSha256, string Name)[] PinnedTargets =
    [
        (ShipStatusManagerFixedUpdateTarget, ShipStatusManagerFixedUpdateIlSha256, "ShipStatusManager.FixedUpdate"),
        (BulletEmitterOnPartAttachedTarget, BulletEmitterOnPartAttachedIlSha256, "BulletEmitter.OnPartAttached"),
        (BulletEmitterOnPartDetachingTarget, BulletEmitterOnPartDetachingIlSha256, "BulletEmitter.OnPartDetaching"),
        (BulletEmitterEmitTarget, BulletEmitterEmitIlSha256, "BulletEmitter.Emit"),
        (BulletEmitterUpdateOffsetsTarget, BulletEmitterUpdateOffsetsIlSha256, "BulletEmitter.UpdateBulletOffsetsBeforeUpdate"),
    ];

    internal static readonly (MethodInfo Method, string IlSha256, string Name)[] NativeDependencies =
    [
        (RequireMethod(typeof(BulletEmitter), "<Emit>g___AddFakeEmissionTimeOffset|7_0"), "85A4CFA5641DB9AA570B24D91A45D979F1E2DE4F162817B2A7667CEE159898C6", "BulletEmitter._AddFakeEmissionTimeOffset"),
        (RequireMethod(typeof(StatusHandler<IntVector2>), "Halfling.Scene2D.IFixedUpdateableSceneObject.FixedUpdate"), "A37DB0983EFD591A259E826A73730810E96B2EB8D162E39AB24E37DFEC0EAC1F", "StatusHandler<IntVector2>.FixedUpdate"),
        (RequireMethod(typeof(StatusHandler<Part>), "Halfling.Scene2D.IFixedUpdateableSceneObject.FixedUpdate"), "42E04876AD8387D5032310E9F5535C33275C2BF1ACFF01C4273C98540B906EA1", "StatusHandler<Part>.FixedUpdate"),
        (RequireMethod(typeof(TileStatusHandler), "OnFixedUpdate"), "95CE2E533DB8B24F75783AEA988F5317EEEE513228FA99A7A232F0CE2ADB6C37", "TileStatusHandler.OnFixedUpdate"),
        (RequireMethod(typeof(StatusHandler<Part>), "OnFixedUpdate"), "09D57512E5069D2030B26572EBD072793E34C353AF8FFACD6323F1680DA0311E", "StatusHandler<Part>.OnFixedUpdate"),
        (RequireMethod(typeof(StatusCustomShapeEffectHandler<IntVector2>), nameof(StatusCustomShapeEffectHandler<IntVector2>.UpdateIntensity)), "021CDABE26B9F6B0BEDA8E857E761C25EFA25C2813B73ED2C0D4CD59887AE18D", "StatusCustomShapeEffectHandler<IntVector2>.UpdateIntensity"),
        (RequireMethod(typeof(StatusCustomShapeEffectHandler<Part>), nameof(StatusCustomShapeEffectHandler<Part>.UpdateIntensity)), "B5939B3FFE921D8952888A02CCD119C4CF3A1E05700CBBD6B6DFB665245F1CCF", "StatusCustomShapeEffectHandler<Part>.UpdateIntensity"),
        (RequireMethod(typeof(StatusEffectApplicator<IntVector2>), nameof(StatusEffectApplicator<IntVector2>.UpdateContinuousEffects)), "93C419647B78389F0802B01FFC586E82355FE3A1F7CE941C7119222C7F403E7B", "StatusEffectApplicator<IntVector2>.UpdateContinuousEffects"),
        (RequireMethod(typeof(StatusEffectApplicator<Part>), nameof(StatusEffectApplicator<Part>.UpdateContinuousEffects)), "092BFEEE946717938615B40BBEA37D034CD0893E34B4254660CD010AE910F841", "StatusEffectApplicator<Part>.UpdateContinuousEffects"),
        (RequireMethod(typeof(StatusExpiryTracker<IntVector2>), nameof(StatusExpiryTracker<IntVector2>.Update)), "D1D83EAEB6642C7AD443E57780969B7F5C46DA5D3BB3F779C5B6572025AA35B7", "StatusExpiryTracker<IntVector2>.Update"),
        (RequireMethod(typeof(StatusExpiryTracker<Part>), nameof(StatusExpiryTracker<Part>.Update)), "0D95942E721363CE8D61297B88BBF40240BD72791B2FC351DE57462E4807F87C", "StatusExpiryTracker<Part>.Update"),
        (RequireMethod(typeof(StatusTicker<IntVector2>), nameof(StatusTicker<IntVector2>.Update)), "0328CCEC3F15A1842DD4EC31C3737E5A3008BD1D22387657C48F1D8D8F5F8AB2", "StatusTicker<IntVector2>.Update"),
        (RequireMethod(typeof(StatusTicker<Part>), nameof(StatusTicker<Part>.Update)), "ED531C598ECA9EF1B81D939BCE393F70306AA77CD829BCABE7EE0AE41279ECE9", "StatusTicker<Part>.Update"),
        (RequireMethod(typeof(StatusDiffuser), nameof(StatusDiffuser.PerformDiffusion)), "C470D98C11C94300B100FEF66623C5AB6458DB988F18720465981DA00CE6DFDE", "StatusDiffuser.PerformDiffusion"),
        (RequireMethod(typeof(PartsManager), nameof(PartsManager.RegisterUpdateCallback)), "311B0B0347394370D810BB83530FD5856CE4DBB8BC7A5B814C8D6F39E70F30EC", "PartsManager.RegisterUpdateCallback"),
        (RequireMethod(typeof(PartsManager), nameof(PartsManager.UnregisterUpdateCallback)), "2A156DF1272A6424C7851A6CD6A438AF347A9D9CF4754F2ECD119932C035AF07", "PartsManager.UnregisterUpdateCallback"),
        (RequireMethod(typeof(PartsManager).GetNestedType("UpdateCallbacks", BindingFlags.NonPublic) ?? throw new MissingMemberException(nameof(PartsManager), "UpdateCallbacks"), "Update"), "B5DAB1E8EB9D186FBF60ED31D91AFD186248D03A7585CF116FC863A5BB185B58", "PartsManager.UpdateCallbacks.Update"),
    ];

    internal static readonly (MethodBase Target, Type Patch)[] AllPatches =
    [
        (ShipStatusManagerFixedUpdateTarget, typeof(ShipStatusManagerFixedUpdateHook)),
        (BulletEmitterOnPartAttachedTarget, typeof(BulletEmitterOnPartAttachedHook)),
        (BulletEmitterOnPartDetachingTarget, typeof(BulletEmitterOnPartDetachingHook)),
        (BulletEmitterEmitTarget, typeof(BulletEmitterEmitHook)),
        (BulletEmitterUpdateOffsetsTarget, typeof(BulletEmitterUpdateOffsetsHook)),
    ];

    internal static (MethodBase Target, Type Patch)[] Patches => Requested ? AllPatches : [];

    private static int _ready;
    internal static bool Ready => Volatile.Read(ref _ready) != 0;
    internal static bool Active => Ready;

    private sealed class EmitterState
    {
        public readonly SceneComponent.UpdateCallback Callback;
        public PartsManager? RegisteredParts;
        public bool Attached;

        public EmitterState(BulletEmitter emitter)
        {
            Callback = emitter.UpdateBulletOffsetsBeforeUpdate;
        }
    }

    private static readonly ConditionalWeakTable<BulletEmitter, EmitterState> EmitterStates = new();

    private static MethodInfo RequireMethod(Type type, string name) =>
        type.GetMethod(name, DeclaredAll) ?? throw new MissingMethodException(type.FullName, name);

    /// <summary>Validates every pinned target and native dependency IL hash; throws on any game mismatch.</summary>
    internal static void ValidateNative()
    {
        if (typeof(PartStatusHandler).GetMethods(DeclaredAll).Any(m => m.Name == "OnFixedUpdate"))
        {
            throw new InvalidOperationException("PartStatusHandler unexpectedly declares OnFixedUpdate");
        }
        foreach ((MethodInfo target, string sha256, string name) in PinnedTargets)
        {
            _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(target), sha256, name);
        }
        foreach ((MethodInfo method, string sha256, string name) in NativeDependencies)
        {
            _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(method), sha256, name);
        }
    }

    /// <summary>Throws when the game changed or any hook is missing (rolls back every patch).</summary>
    internal static bool Initialize() => !Requested || InitializeInstalled(Patcher.HarmonyId);

    internal static bool InitializeInstalled(string owner)
    {
        ValidateNative();
        foreach ((MethodBase target, Type patch) in AllPatches)
        {
            Patches? info = Harmony.GetPatchInfo(target);
            if (info == null || !info.Transpilers.Any(p => p.owner == owner && p.PatchMethod.DeclaringType == patch))
            {
                throw new InvalidOperationException($"IdleShipTickSkip hook missing on {target.DeclaringType?.Name}.{target.Name}");
            }
        }
        Volatile.Write(ref _ready, 1);
        Log.Info("Idle ship tick skip ready");
        return true;
    }

    /// <summary>Disables fast paths and restores vanilla registration for any still-attached lazy emitters.</summary>
    internal static void Disable()
    {
        Volatile.Write(ref _ready, 0);
        foreach (KeyValuePair<BulletEmitter, EmitterState> pair in EmitterStates)
        {
            BulletEmitter emitter = pair.Key;
            EmitterState state = pair.Value;
            lock (state)
            {
                if (state.Attached && state.RegisteredParts == null && emitter.Ship is { Parts: { } parts }
                    && (emitter.Sim == null || !emitter.Sim._disposed))
                {
                    parts.RegisterUpdateCallback(-1, state.Callback);
                    state.RegisteredParts = parts;
                }
            }
        }
        EmitterStates.Clear();
    }

    // ---- Part 1: ShipStatusManager / StatusHandler / TileStatusHandler fast-path ------------------------------------

    internal static bool ShouldSkipEmptyManager(ShipStatusManager manager) =>
        Active && manager._pendingUpdateableHandlers.Count == 0 && manager._updateableHandlers.Count == 0;

    internal static void DispatchHandlerFixedUpdate(IFixedUpdateableSceneObject handler, FixedUpdater fixedUpdater, SceneRoot root)
    {
        if (Active && CanSkipHandler(handler))
        {
            return;
        }
        handler.FixedUpdate(fixedUpdater, root);
    }

    internal static bool CanSkipHandler(IFixedUpdateableSceneObject handler)
    {
        Type type = handler.GetType();
        if (type == typeof(TileStatusHandler))
        {
            var tile = (TileStatusHandler)handler;
            return CanSkipStatusHandler(tile)
                && tile._statusesToTransfer is { Count: 0 }
                && (tile._diffuser == null || tile.BoundsTracker.Bounds.Area == 0);
        }
        if (type == typeof(PartStatusHandler))
        {
            return CanSkipStatusHandler((PartStatusHandler)handler);
        }
        return false;
    }

    private static bool CanSkipStatusHandler<TLocation>(StatusHandler<TLocation> handler)
        where TLocation : notnull
    {
        if (handler.StatusCount != 0)
        {
            return false;
        }
        if (handler._expiryTracker._expiryQueue.Count != 0)
        {
            return false;
        }
        if (handler._ticker is { Count: > 0 })
        {
            return false;
        }
        if (handler._customShapeEffectHandler is { _effectNode: not null })
        {
            return false;
        }
        if (handler._effectApplicator._continuousEffects is { Count: > 0 })
        {
            return false;
        }
        return true;
    }

    internal static class ShipStatusManagerFixedUpdateHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            ValidateNative();
            List<CodeInstruction> code = Patcher.RequireIl(instructions, ShipStatusManagerFixedUpdateIlSha256, "ShipStatusManager.FixedUpdate");
            int callIndex = -1;
            for (int i = 0; i < code.Count; i++)
            {
                if (code[i].opcode == OpCodes.Callvirt && Equals(code[i].operand, InterfaceFixedUpdateMethod))
                {
                    if (callIndex >= 0)
                    {
                        throw new InvalidOperationException("ShipStatusManager.FixedUpdate: multiple IFixedUpdateableSceneObject.FixedUpdate calls");
                    }
                    callIndex = i;
                }
            }
            if (callIndex < 0)
            {
                throw new InvalidOperationException("ShipStatusManager.FixedUpdate: IFixedUpdateableSceneObject.FixedUpdate call not found");
            }
            code[callIndex].opcode = OpCodes.Call;
            code[callIndex].operand = DispatchHandlerFixedUpdateMethod;

            Label runVanilla = generator.DefineLabel();
            code[0].labels.Add(runVanilla);
            code.InsertRange(0,
            [
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Call, ShouldSkipEmptyManagerMethod),
                new CodeInstruction(OpCodes.Brfalse, runVanilla),
                new CodeInstruction(OpCodes.Ret),
            ]);
            return code;
        }
    }

    // ---- Part 2: Lazy BulletEmitter UpdateCallback(-1) registration -------------------------------------------------

    internal static bool HasPendingOffsets(BulletEmitter emitter) => emitter._bulletOffsets is { Count: > 0 };

    internal static bool IsEmitterRegistered(BulletEmitter emitter) =>
        EmitterStates.TryGetValue(emitter, out EmitterState? state) && state.RegisteredParts != null;

    internal static void HandlePartAttached(BulletEmitter emitter)
    {
        EmitterState state = EmitterStates.GetValue(emitter, static e => new EmitterState(e));
        lock (state)
        {
            state.Attached = true;
            if (!Active || emitter.GetType() != typeof(BulletEmitter) || HasPendingOffsets(emitter))
            {
                RegisterLocked(emitter, state);
            }
        }
    }

    internal static bool HandlePartDetaching(BulletEmitter emitter)
    {
        if (!EmitterStates.TryGetValue(emitter, out EmitterState? state))
        {
            return true;
        }
        lock (state)
        {
            state.Attached = false;
            UnregisterLocked(state);
        }
        return false;
    }

    internal static void EnsureRegistered(BulletEmitter emitter)
    {
        if (!EmitterStates.TryGetValue(emitter, out EmitterState? state))
        {
            return;
        }
        lock (state)
        {
            if (state.Attached && state.RegisteredParts == null && HasPendingOffsets(emitter))
            {
                RegisterLocked(emitter, state);
            }
        }
    }

    internal static void UnregisterIfDrained(BulletEmitter emitter)
    {
        if (!EmitterStates.TryGetValue(emitter, out EmitterState? state))
        {
            return;
        }
        lock (state)
        {
            if (!HasPendingOffsets(emitter))
            {
                UnregisterLocked(state);
            }
        }
    }

    private static void RegisterLocked(BulletEmitter emitter, EmitterState state)
    {
        PartsManager? parts = emitter.Ship?.Parts;
        if (parts == null)
        {
            return;
        }
        if (ReferenceEquals(state.RegisteredParts, parts))
        {
            return;
        }
        if (state.RegisteredParts != null)
        {
            UnregisterLocked(state);
        }
        parts.RegisterUpdateCallback(-1, state.Callback);
        state.RegisteredParts = parts;
    }

    private static void UnregisterLocked(EmitterState state)
    {
        PartsManager? parts = state.RegisteredParts;
        if (parts == null)
        {
            return;
        }
        state.RegisteredParts = null;
        parts.UnregisterUpdateCallback(-1, state.Callback);
    }

    internal static class BulletEmitterOnPartAttachedHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            Patcher.RequireIl(instructions, BulletEmitterOnPartAttachedIlSha256, "BulletEmitter.OnPartAttached");

        public static bool Prefix(BulletEmitter __instance)
        {
            HandlePartAttached(__instance);
            return false;
        }
    }

    internal static class BulletEmitterOnPartDetachingHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            Patcher.RequireIl(instructions, BulletEmitterOnPartDetachingIlSha256, "BulletEmitter.OnPartDetaching");

        public static bool Prefix(BulletEmitter __instance) => HandlePartDetaching(__instance);
    }

    internal static class BulletEmitterEmitHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            Patcher.RequireIl(instructions, BulletEmitterEmitIlSha256, "BulletEmitter.Emit");

        public static void Finalizer(BulletEmitter __instance)
        {
            if (Active && HasPendingOffsets(__instance))
            {
                EnsureRegistered(__instance);
            }
        }
    }

    internal static class BulletEmitterUpdateOffsetsHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            Patcher.RequireIl(instructions, BulletEmitterUpdateOffsetsIlSha256, "BulletEmitter.UpdateBulletOffsetsBeforeUpdate");

        public static void Finalizer(BulletEmitter __instance)
        {
            if (Active && __instance.GetType() == typeof(BulletEmitter) && !HasPendingOffsets(__instance))
            {
                UnregisterIfDrained(__instance);
            }
        }
    }
}
