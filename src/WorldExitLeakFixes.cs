using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Cosmoteer;
using Cosmoteer.Game.Gui;
using Cosmoteer.Game.Gui.Build;
using Cosmoteer.Game.SelectionStates;
using Cosmoteer.Ships.Doors;
using Cosmoteer.Simulation;
using Halfling;
using Halfling.Application;
using Halfling.Graphics;
using Halfling.Graphics.D3D11;
using HarmonyLib;

namespace UnofficialPatch;

/// <summary>
/// Fixes two leaks when exiting a world or disposing a simulation:
/// <list type="number">
/// <item><see cref="BuildToolbox._ftlOverlayTex"/> VRAM leak: <see cref="GameGui.Dispose"/> never disposed the dynamic
/// FTL overlay texture (whose finalizer passes <c>disposing: false</c> and leaves native D3D11 resources alive). A
/// postfix on <see cref="GameGui.Dispose"/> disposes the texture once on the graphics thread and clears the field to
/// <c>null</c>.</item>
/// <item><see cref="BaseSelectionState.s_flashingDoors"/> leak: <see cref="BaseSelectionState.FlashProhibitingDoor"/>
/// awaits <c>SimOverlayRenderer.UntilAfterDrawOverlays()</c>, which never completes once its <see cref="SimRoot"/> is
/// disposed, pinning the door, ship, and entire simulation graph in the static hash set. A prefix on
/// <see cref="SimRoot.Dispose"/> removes only entries whose <c>door.Sim</c> matches the disposing <see cref="SimRoot"/>
/// before ships are detached, without touching doors from any other live simulation.</item>
/// </list>
/// Off: <c>UNOFFICIAL_PATCH_WORLD_EXIT_LEAK_FIXES=0</c>.
/// </summary>
internal static class WorldExitLeakFixes
{
    internal static readonly bool Requested = IsRequested(Environment.GetEnvironmentVariable("UNOFFICIAL_PATCH_WORLD_EXIT_LEAK_FIXES"));
    internal static bool IsRequested(string? value) => value != "0";

    private const BindingFlags DeclaredAll = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private const string GameGuiDisposeIlSha256 = "ACA52BBD33E31BBD641DBC19872ADD30071C02F85E776DA4B75A3D2BF2E8A85B";
    private const string SimRootDisposeIlSha256 = "8FA9A7FC12EC07C238DA03792108B1AAD6F128607574F705A99857B953BD1725";

    internal static readonly MethodInfo GameGuiDisposeTarget = RequireMethod(typeof(GameGui), nameof(GameGui.Dispose));
    internal static readonly MethodInfo SimRootDisposeTarget = RequireMethod(typeof(SimRoot), nameof(SimRoot.Dispose));

    private static readonly FieldInfo FtlOverlayTexField =
        typeof(BuildToolbox).GetField("_ftlOverlayTex", DeclaredAll)
        ?? throw new MissingFieldException(nameof(BuildToolbox), "_ftlOverlayTex");

    private static readonly FieldInfo FlashingDoorsField =
        typeof(BaseSelectionState).GetField("s_flashingDoors", DeclaredAll)
        ?? throw new MissingFieldException(nameof(BaseSelectionState), "s_flashingDoors");

    private static readonly FieldInfo LabelDefaultField =
        typeof(Halfling.Gui.Label).GetField("<Default>k__BackingField", DeclaredAll)
        ?? throw new MissingFieldException(nameof(Halfling.Gui.Label), "<Default>k__BackingField");

    private static readonly AccessTools.FieldRef<BuildToolbox, Texture?> FtlOverlayTexRef =
        AccessTools.FieldRefAccess<BuildToolbox, Texture?>("_ftlOverlayTex");

    internal static readonly (MethodInfo Target, string IlSha256, string Name)[] PinnedTargets =
    [
        (GameGuiDisposeTarget, GameGuiDisposeIlSha256, "GameGui.Dispose"),
        (SimRootDisposeTarget, SimRootDisposeIlSha256, "SimRoot.Dispose"),
    ];

    internal static readonly (MethodBase Target, Type Patch)[] AllPatches =
    [
        (GameGuiDisposeTarget, typeof(GameGuiDisposeHook)),
        (SimRootDisposeTarget, typeof(SimRootDisposeHook)),
    ];

    internal static (MethodBase Target, Type Patch)[] Patches => Requested ? AllPatches : [];

    private static int _ready;
    internal static bool Ready => Volatile.Read(ref _ready) != 0;
    internal static bool Active => Ready;

    [ThreadStatic]
    private static SimRoot? _disposingSim;

    private static readonly Predicate<CommonBaseDoor> MatchesDisposingSim = IsDoorInDisposingSim;
    private static HashSet<CommonBaseDoor>? _flashingDoorsCache;

    private static MethodInfo RequireMethod(Type type, string name) =>
        type.GetMethod(name, DeclaredAll, null, Type.EmptyTypes, null)
        ?? throw new MissingMethodException(type.FullName, name);

    /// <summary>Validates pinned target IL hashes and field contracts; throws on any game mismatch.</summary>
    internal static void ValidateNative()
    {
        if (FtlOverlayTexField.IsStatic || FtlOverlayTexField.FieldType != typeof(Texture))
        {
            throw new InvalidOperationException("BuildToolbox._ftlOverlayTex field signature changed");
        }
        if (!FlashingDoorsField.IsStatic || FlashingDoorsField.FieldType != typeof(HashSet<CommonBaseDoor>))
        {
            throw new InvalidOperationException("BaseSelectionState.s_flashingDoors field signature changed");
        }
        foreach ((MethodInfo target, string sha256, string name) in PinnedTargets)
        {
            _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(target), sha256, name);
        }
    }

    /// <summary>Throws when the game changed or any hook is missing (rolls back every patch).</summary>
    internal static bool Initialize() => !Requested || InitializeInstalled(Patcher.HarmonyId);

    internal static bool InitializeInstalled(string owner)
    {
        ValidateNative();

        Patches? guiInfo = Harmony.GetPatchInfo(GameGuiDisposeTarget);
        if (guiInfo == null
            || !guiInfo.Transpilers.Any(p => p.owner == owner && p.PatchMethod.DeclaringType == typeof(GameGuiDisposeHook))
            || !guiInfo.Postfixes.Any(p => p.owner == owner && p.PatchMethod.DeclaringType == typeof(GameGuiDisposeHook)))
        {
            throw new InvalidOperationException("WorldExitLeakFixes hook missing on GameGui.Dispose");
        }

        Patches? simInfo = Harmony.GetPatchInfo(SimRootDisposeTarget);
        if (simInfo == null
            || !simInfo.Transpilers.Any(p => p.owner == owner && p.PatchMethod.DeclaringType == typeof(SimRootDisposeHook))
            || !simInfo.Prefixes.Any(p => p.owner == owner && p.PatchMethod.DeclaringType == typeof(SimRootDisposeHook)))
        {
            throw new InvalidOperationException("WorldExitLeakFixes hook missing on SimRoot.Dispose");
        }

        Volatile.Write(ref _ready, 1);
        Log.Info("World exit leak fixes ready");
        return true;
    }

    /// <summary>Renders hooks inert during rollback or test teardown.</summary>
    internal static void Disable() => Volatile.Write(ref _ready, 0);

    // ---- 1. BuildToolbox._ftlOverlayTex VRAM leak -------------------------------------------------------------------

    internal static void DisposeBuildToolboxFtlOverlay(GameGui? gui)
    {
        if (gui is null || (object?)gui.ShipGui is not ShipGui shipGui || (object?)shipGui.BuildToolbox is not BuildToolbox toolbox)
        {
            return;
        }
        Texture? tex = Interlocked.Exchange(ref FtlOverlayTexRef(toolbox), null);
        if (tex == null)
        {
            return;
        }
        DisposeTextureOnGraphicsThread(tex);
    }

    private static void DisposeTextureOnGraphicsThread(Texture tex)
    {
        Director? director = App.Director;
        if (director is { MainThread: { } mainThread } && mainThread != Thread.CurrentThread)
        {
            director.ExecuteOnMainThread(() => DisposeTextureSafe(tex));
            return;
        }
        DisposeTextureSafe(tex);
    }

    private static void DisposeTextureSafe(Texture tex)
    {
        if (tex is D3D11Texture texture && (texture._disposed || texture._gfx is null or { _disposed: true }))
        {
            return;
        }
        tex.Dispose();
    }

    internal static class GameGuiDisposeHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            Patcher.RequireIl(instructions, GameGuiDisposeIlSha256, "GameGui.Dispose");

        public static void Postfix(GameGui __instance)
        {
            if (Active)
            {
                DisposeBuildToolboxFtlOverlay(__instance);
            }
        }
    }

    // ---- 2. BaseSelectionState.s_flashingDoors leak -----------------------------------------------------------------

    private static HashSet<CommonBaseDoor>? TryGetFlashingDoors()
    {
        HashSet<CommonBaseDoor>? cached = Volatile.Read(ref _flashingDoorsCache);
        if (cached != null)
        {
            return cached;
        }
        // Avoid triggering BaseSelectionState's .cctor (which reads WidgetRules.Instance.ShadowFont and Label.Default)
        // in headless runs before UI assets/input exist; if UI never initialized, s_flashingDoors cannot have entries.
        if (GameApp.s_assets is not { Rules.Widgets.ShadowFont: not null }
            || (LabelDefaultField.GetValue(null) == null && App.Input is not { Mouse: not null }))
        {
            return null;
        }
        HashSet<CommonBaseDoor> doors = BaseSelectionState.s_flashingDoors;
        Volatile.Write(ref _flashingDoorsCache, doors);
        return doors;
    }

    private static bool IsDoorInDisposingSim(CommonBaseDoor? door) =>
        ReferenceEquals(door?.Sim, _disposingSim);

    internal static void CleanupFlashingDoors(SimRoot? sim)
    {
        if (sim == null)
        {
            return;
        }
        HashSet<CommonBaseDoor>? flashingDoors = TryGetFlashingDoors();
        if (flashingDoors == null || flashingDoors.Count == 0)
        {
            return;
        }
        SimRoot? previous = _disposingSim;
        _disposingSim = sim;
        try
        {
            _ = flashingDoors.RemoveWhere(MatchesDisposingSim);
        }
        finally
        {
            _disposingSim = previous;
        }
    }

    internal static class SimRootDisposeHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            Patcher.RequireIl(instructions, SimRootDisposeIlSha256, "SimRoot.Dispose");

        public static void Prefix(SimRoot __instance)
        {
            if (Active)
            {
                CleanupFlashingDoors(__instance);
            }
        }
    }
}
