using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Cosmoteer;
using Cosmoteer.Gui;
using Cosmoteer.News;
using Cosmoteer.Simulation.MediaEffects;
using Halfling.Geometry;
using Halfling.Physics2D.Dynamics;
using HarmonyLib;

namespace UnofficialPatch;

/// <summary>
/// Targeted fixes for vanilla Cosmoteer bugs:
/// <list type="bullet">
/// <item><c>PhysicsExtensions.TestPointFirst</c> / <c>RayCastFirst</c> (both <c>World</c> overloads): clears leaked
/// <c>[ThreadStatic]</c> state in finalizers (<c>s_condition</c>, <c>s_dataCondition</c>, <c>s_hitData</c>,
/// <c>s_hitFixture</c>, <c>s_hitPoint</c>, <c>s_hitNormal</c>), preventing stale hit state on misses after exceptions
/// or data-overload calls and preventing closure retention.</item>
/// <item><c>TitleScreen.Pushed</c>: invokes <c>OnNewsUpdated</c> when news or alerts are already loaded, fixing the news
/// button vanishing after returning to the title screen or switching backgrounds.</item>
/// <item><c>MultiMediaEffectNode.EffectAnchor.Reset</c> / <c>Clear</c>: retains the <c>WeakReference</c> across recycles
/// (clearing only its target) and reuses it via <c>SetTarget</c> instead of allocating a new finalizable weak reference on
/// every effect reuse.</item>
/// </list>
/// Off: <c>UNOFFICIAL_PATCH_VANILLA_BUG_FIXES=0</c>.
/// </summary>
internal static class VanillaBugFixes
{
    internal static readonly bool Requested = IsRequested(Environment.GetEnvironmentVariable("UNOFFICIAL_PATCH_VANILLA_BUG_FIXES"));
    internal static bool IsRequested(string? value) => value != "0";

    private const BindingFlags DeclaredAll = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private const string TestPointFirstIlSha256 = "002ABC3922AA8AECFC558C6EA1C97592EF0171C3D090B95371CF68029725D79C";
    private const string RayCastFirstIlSha256 = "AAA0C303CF42D54E23B4E96BF2444097D0FF3CBBFE6A83D7D96B0CF1586CE603";
    private const string RayCastFirstDataIlSha256 = "1841FB8A1AEA5BCB154B57138F805ABEFA2688161F93EDDBC94C6761B341609A";
    private const string TitleScreenPushedIlSha256 = "E7E3D43D3C0A4E528214A7C52D0091B6CD793C35D520DC5D700C2043D46902CC";
    private const string EffectAnchorResetIlSha256 = "904E1623602A54DDA4452890580B334C7CC7ED9CD049D2DA6BFDA8F479E9CBF5";
    private const string EffectAnchorClearIlSha256 = "6A263AB85B6AB67E3B2CA8AF02CF4F2F7998C316A9861DAF494CE0243E9FE6D0";

    internal static readonly MethodInfo TestPointFirstTarget = AccessTools.Method(typeof(PhysicsExtensions), nameof(PhysicsExtensions.TestPointFirst))
        ?? throw new MissingMethodException(nameof(PhysicsExtensions), nameof(PhysicsExtensions.TestPointFirst));

    internal static readonly MethodInfo RayCastFirstTarget = typeof(PhysicsExtensions).GetMethods(DeclaredAll)
        .SingleOrDefault(m => m.Name == nameof(PhysicsExtensions.RayCastFirst)
            && m.ReturnType == typeof(Fixture)
            && m.GetParameters() is { Length: 8 } p
            && p[0].ParameterType == typeof(World))
        ?? throw new MissingMethodException(nameof(PhysicsExtensions), "RayCastFirst(bool)");

    internal static readonly MethodInfo RayCastFirstDataTarget = typeof(PhysicsExtensions).GetMethods(DeclaredAll)
        .SingleOrDefault(m => m.Name == nameof(PhysicsExtensions.RayCastFirst) && m.ReturnType == typeof((Fixture?, object?)))
        ?? throw new MissingMethodException(nameof(PhysicsExtensions), "RayCastFirst(data)");

    internal static readonly MethodInfo TitleScreenPushedTarget = AccessTools.Method(typeof(TitleScreen), "Pushed")
        ?? throw new MissingMethodException(nameof(TitleScreen), "Pushed");

    internal static readonly MethodInfo EffectAnchorResetTarget = AccessTools.Method(typeof(MultiMediaEffectNode.EffectAnchor), nameof(MultiMediaEffectNode.EffectAnchor.Reset))
        ?? throw new MissingMethodException(nameof(MultiMediaEffectNode.EffectAnchor), nameof(MultiMediaEffectNode.EffectAnchor.Reset));

    internal static readonly MethodInfo EffectAnchorClearTarget = AccessTools.Method(typeof(MultiMediaEffectNode.EffectAnchor), nameof(MultiMediaEffectNode.EffectAnchor.Clear))
        ?? throw new MissingMethodException(nameof(MultiMediaEffectNode.EffectAnchor), nameof(MultiMediaEffectNode.EffectAnchor.Clear));

    private static readonly FieldInfo EffectAnchorField = typeof(MultiMediaEffectNode.EffectAnchor).GetField("_anchor", DeclaredAll)
        ?? throw new MissingFieldException(nameof(MultiMediaEffectNode.EffectAnchor), "_anchor");

    private static readonly ConstructorInfo WeakRefCtor = typeof(WeakReference<IEffectAnchor?>).GetConstructor([typeof(IEffectAnchor)])
        ?? throw new MissingMethodException(nameof(WeakReference<IEffectAnchor?>), ".ctor");

    internal static (MethodBase Target, Type Patch)[] Patches => Requested
        ? [
            (TestPointFirstTarget, typeof(TestPointFirstHook)),
            (RayCastFirstTarget, typeof(RayCastFirstHook)),
            (RayCastFirstDataTarget, typeof(RayCastFirstDataHook)),
            (TitleScreenPushedTarget, typeof(TitleScreenPushedHook)),
            (EffectAnchorResetTarget, typeof(EffectAnchorResetHook)),
            (EffectAnchorClearTarget, typeof(EffectAnchorClearHook)),
        ]
        : [];

    // ---- 1. PhysicsExtensions ThreadStatic leak fixes ----------------------------------------------------------------

    internal static class TestPointFirstHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            Patcher.RequireIl(instructions, TestPointFirstIlSha256, "PhysicsExtensions.TestPointFirst");

        public static void Finalizer()
        {
            PhysicsExtensions.s_condition = null;
            PhysicsExtensions.s_hitFixture = null;
            PhysicsExtensions.s_hitPoint = Vector2.Zero;
        }
    }

    internal static class RayCastFirstHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            Patcher.RequireIl(instructions, RayCastFirstIlSha256, "PhysicsExtensions.RayCastFirst(bool)");

        public static void Finalizer()
        {
            PhysicsExtensions.s_condition = null;
            PhysicsExtensions.s_hitFixture = null;
            PhysicsExtensions.s_hitPoint = Vector2.Zero;
            PhysicsExtensions.s_hitNormal = Vector2.Zero;
        }
    }

    internal static class RayCastFirstDataHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            Patcher.RequireIl(instructions, RayCastFirstDataIlSha256, "PhysicsExtensions.RayCastFirst(data)");

        public static void Finalizer()
        {
            PhysicsExtensions.s_dataCondition = null;
            PhysicsExtensions.s_hitData = null;
            PhysicsExtensions.s_hitFixture = null;
            PhysicsExtensions.s_hitPoint = Vector2.Zero;
            PhysicsExtensions.s_hitNormal = Vector2.Zero;
        }
    }

    // ---- 2. TitleScreen.Pushed news button refresh -------------------------------------------------------------------

    internal static class TitleScreenPushedHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            Patcher.RequireIl(instructions, TitleScreenPushedIlSha256, "TitleScreen.Pushed");

        public static void Postfix(TitleScreen __instance)
        {
            if (ShouldRefreshNews(NewsChecker.Articles.Count, NewsChecker.Alerts.Count))
            {
                __instance.OnNewsUpdated(null, EventArgs.Empty);
            }
        }
    }

    internal static bool ShouldRefreshNews(int articleCount, int alertCount) => articleCount > 0 || alertCount > 0;

    // ---- 3. MultiMediaEffectNode.EffectAnchor WeakReference reuse ----------------------------------------------------

    public static void SetAnchorTarget(MultiMediaEffectNode.EffectAnchor self, IEffectAnchor anchor)
    {
        if (self._anchor == null) self._anchor = new WeakReference<IEffectAnchor?>(anchor);
        else self._anchor.SetTarget(anchor);
    }

    internal static class EffectAnchorResetHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> code = Patcher.RequireIl(instructions, EffectAnchorResetIlSha256, "MultiMediaEffectNode.EffectAnchor.Reset");
            MethodInfo setTarget = AccessTools.Method(typeof(VanillaBugFixes), nameof(SetAnchorTarget));
            int sites = 0;
            for (int i = 0; i + 1 < code.Count; i++)
            {
                if (code[i].opcode != OpCodes.Newobj || !Equals(code[i].operand, WeakRefCtor)) continue;
                if (code[i + 1].opcode != OpCodes.Stfld || !Equals(code[i + 1].operand, EffectAnchorField)
                    || code[i].labels.Count != 0 || code[i].blocks.Count != 0
                    || code[i + 1].labels.Count != 0 || code[i + 1].blocks.Count != 0)
                {
                    throw new InvalidOperationException("MultiMediaEffectNode.EffectAnchor.Reset: unexpected _anchor store");
                }
                code[i].opcode = OpCodes.Call;
                code[i].operand = setTarget;
                code[i + 1].opcode = OpCodes.Nop;
                code[i + 1].operand = null;
                sites++;
            }
            if (sites != 1) throw new InvalidOperationException($"MultiMediaEffectNode.EffectAnchor.Reset: {sites} WeakReference sites, expected 1");
            return code;
        }
    }

    internal static class EffectAnchorClearHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> code = Patcher.RequireIl(instructions, EffectAnchorClearIlSha256, "MultiMediaEffectNode.EffectAnchor.Clear");
            int sites = 0;
            for (int i = 0; i + 2 < code.Count; i++)
            {
                if (code[i].opcode != OpCodes.Ldarg_0 || code[i + 1].opcode != OpCodes.Ldnull
                    || code[i + 2].opcode != OpCodes.Stfld || !Equals(code[i + 2].operand, EffectAnchorField))
                {
                    continue;
                }
                if (code[i + 1].labels.Count != 0 || code[i + 1].blocks.Count != 0
                    || code[i + 2].labels.Count != 0 || code[i + 2].blocks.Count != 0)
                {
                    throw new InvalidOperationException("MultiMediaEffectNode.EffectAnchor.Clear: unexpected _anchor clear");
                }
                // Keep code[i].labels (Label1 from the null-conditional skip) attached to the first nop.
                code[i].opcode = OpCodes.Nop;
                code[i].operand = null;
                code[i + 1].opcode = OpCodes.Nop;
                code[i + 1].operand = null;
                code[i + 2].opcode = OpCodes.Nop;
                code[i + 2].operand = null;
                sites++;
            }
            if (sites != 1) throw new InvalidOperationException($"MultiMediaEffectNode.EffectAnchor.Clear: {sites} _anchor clear sites, expected 1");
            return code;
        }
    }
}
