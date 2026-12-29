using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Cosmoteer.Ships.Parts.Graphics;
using HarmonyLib;

namespace UnofficialPatch;

/// <summary>
/// <see cref="PartGraphics.UpdateColor"/> leaves <c>Ship.Renderer.BeforeDraw</c> after a single frame without a colour
/// change and rejoins on the next change; each leave copies the ship's whole <c>BeforeDraw</c> invocation list. While
/// active, a part coloured by a <see cref="PartValueColor"/> stays subscribed on clean frames and returns early;
/// <c>PartGraphics.OnPartDetaching</c> still unsubscribes when the part leaves the ship.
/// Strictly zero visual loss; render-only. Off: <c>UNOFFICIAL_PATCH_COLOR_STAY_REGISTERED=0</c>.
/// </summary>
internal static class ColorUpdateStayRegistered
{
    internal static readonly bool Requested = IsRequested(Environment.GetEnvironmentVariable("UNOFFICIAL_PATCH_COLOR_STAY_REGISTERED"));
    internal static bool IsRequested(string? value) => value != "0";

    private const string GraphicsIlSha256 = "BF9FBEEFAF23D1DB434B098A0131596BEE5C64D1C07D8DE6A2BC919B8B10D720";

    internal static readonly MethodInfo Target = AccessTools.Method(typeof(PartGraphics), "UpdateColor")
        ?? throw new MissingMethodException(nameof(PartGraphics), "UpdateColor");

    internal static (MethodBase Target, Type Patch)[] Patches => Requested ? [(Target, typeof(ColorUpdateStayRegistered))] : [];

    private static int _ready;
    private static string? _foreign, _loggedForeign;
    internal static bool Ready => Volatile.Read(ref _ready) != 0;
    internal static bool Active => Ready && Volatile.Read(ref _foreign) == null;

    /// <summary>Guards only the unsubscribe branch inside <c>PartGraphics.UpdateColor</c> with <c>if (Keep(this)) return;</c>.</summary>
    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        List<CodeInstruction> code = Patcher.RequireIl(instructions, GraphicsIlSha256, "PartGraphics.UpdateColor");
        // [0..7) if (HasFlag(Dirty)) goto update; then the unsubscribe branch. Prepend to it: if (Keep(this)) return;
        Label unsubscribe = generator.DefineLabel();
        code[7].labels.Add(unsubscribe);
        code.InsertRange(7,
        [
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(ColorUpdateStayRegistered), nameof(Keep))),
            new CodeInstruction(OpCodes.Brfalse, unsubscribe),
            new CodeInstruction(OpCodes.Ret),
        ]);
        return code;
    }

    /// <summary>Throws when the hook is missing (rolls back every patch).</summary>
    internal static bool Initialize() => !Requested || InitializeInstalled();

    internal static bool InitializeInstalled()
    {
        Patches? patches = Harmony.GetPatchInfo(Target);
        if (patches == null || !patches.Transpilers.Any(p => p.owner == Patcher.HarmonyId && p.PatchMethod.DeclaringType == typeof(ColorUpdateStayRegistered)))
            throw new InvalidOperationException("ColorUpdateStayRegistered hook missing on PartGraphics.UpdateColor");
        SetForeign(ScanForeign());
        Volatile.Write(ref _ready, 1);
        Log.Info("PartGraphics.UpdateColor stay-registered ready");
        return true;
    }

    internal static bool IsDependency(MethodBase method) =>
        BlueprintToggleEvaluation.SameMethodDefinition(Target, method);

    /// <summary>Per-frame result of the shared foreign-owner scan (<see cref="BlueprintToggleEvaluation"/>); null = none.</summary>
    internal static void SetForeign(string? reason)
    {
        Volatile.Write(ref _foreign, reason);
        if (reason != null && Interlocked.Exchange(ref _loggedForeign, reason) == null)
            Log.Info("PartGraphics.UpdateColor stay-registered paused (vanilla unsubscribe): " + reason);
    }

    private static string? ScanForeign()
    {
        Patches? patches = Harmony.GetPatchInfo(Target);
        if (patches == null) return null;
        foreach (string owner in patches.Owners)
            if (owner != Patcher.HarmonyId) return "foreign Harmony owner " + owner + " on " + Target.DeclaringType?.Name + "." + Target.Name;
        return null;
    }

    internal static void Disable() => Volatile.Write(ref _ready, 0);

    /// <summary>Only parts coloured by a <see cref="PartValueColor"/> stay subscribed on clean frames; any other source leaves as in vanilla.</summary>
    internal static bool Keep(PartGraphics graphics) => Active && graphics._getColorFrom is PartValueColor;
}
