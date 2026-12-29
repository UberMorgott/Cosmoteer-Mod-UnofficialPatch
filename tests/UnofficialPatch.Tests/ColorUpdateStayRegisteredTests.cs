using System;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Cosmoteer.Ships;
using Cosmoteer.Ships.Networks;
using Cosmoteer.Ships.Parts;
using Cosmoteer.Ships.Parts.Graphics;
using Cosmoteer.Ships.Parts.Logic;
using Cosmoteer.Ships.Rendering;
using Halfling.Graphics;
using Halfling.Scene2D;
using HarmonyLib;
using Xunit;

namespace UnofficialPatch.Tests;

[Collection("Harmony")]
public sealed class ColorUpdateStayRegisteredTests
{
    private const string ForeignId = "performance.tests.foreign-stay-registered";

    [Fact]
    public void DefaultOnKillSwitchAndMetadata()
    {
        Assert.True(ColorUpdateStayRegistered.IsRequested(null));
        Assert.True(ColorUpdateStayRegistered.IsRequested(""));
        Assert.True(ColorUpdateStayRegistered.IsRequested("1"));
        Assert.False(ColorUpdateStayRegistered.IsRequested("0"));
        Assert.Equal(ColorUpdateStayRegistered.Requested ? 1 : 0, ColorUpdateStayRegistered.Patches.Length);
        Assert.True(ColorUpdateStayRegistered.IsDependency(ColorUpdateStayRegistered.Target));
        Assert.False(ColorUpdateStayRegistered.IsDependency(AccessTools.Method(typeof(PartMultiColor), "OnColorChanged")!));
        Assert.Empty(Patcher.FindR2RInliners(ColorUpdateStayRegistered.Target));
    }

    [Fact]
    public void TranspilerOnlyGuardsTheUnsubscribeBranchAndRejectsChangedIl()
    {
        var original = PatchProcessor.GetOriginalInstructions(ColorUpdateStayRegistered.Target);
        var patched = ColorUpdateStayRegistered.Transpiler(original, new DynamicMethod("x", null, null).GetILGenerator()).ToList();
        Assert.Equal(original.Count + 4, patched.Count);
        int keep = patched.FindIndex(c => c.Calls(AccessTools.Method(typeof(ColorUpdateStayRegistered), nameof(ColorUpdateStayRegistered.Keep))));
        int remove = patched.FindIndex(c => c.operand is MethodInfo { Name: "remove_BeforeDraw" });
        Assert.InRange(keep, 1, remove - 1);
        Assert.Equal(OpCodes.Ret, patched[keep + 2].opcode);

        var changed = PatchProcessor.GetOriginalInstructions(ColorUpdateStayRegistered.Target);
        changed.Insert(0, new CodeInstruction(OpCodes.Nop));
        Assert.Throws<InvalidOperationException>(() =>
            ColorUpdateStayRegistered.Transpiler(changed, new DynamicMethod("y", null, null).GetILGenerator()).ToList());
    }

    [Fact]
    public void KeepsAnyPartValueColorSubscribedAndUnsubscribesNonValueColor() => Patched(() =>
    {
        // Vanilla receiver-backed PartValueColor stays registered across quiet frames.
        var receiver = (PartNetworkValueReceiver)RuntimeHelpers.GetUninitializedObject(typeof(PartNetworkValueReceiver));
        PartValueColor nativeColor = CreateValueColor(receiver);
        receiver.Value = 0.5f;
        var (graphics, renderer) = CreateGraphics(nativeColor);
        graphics.OnColorChanged(null, EventArgs.Empty);
        Assert.True(Subscribed(renderer, graphics));
        BeforeDraw(renderer); // dirty frame: colour applied
        Assert.False(nativeColor._needsRefresh);
        Assert.Equal(0.5f, nativeColor.Color.A);
        Assert.False(graphics._colorUpdateStatus.HasFlag(PartGraphics.ColorUpdateFlags.Dirty));
        BeforeDraw(renderer); // quiet frame: stays subscribed
        BeforeDraw(renderer);
        Assert.True(Subscribed(renderer, graphics));
        Assert.True(graphics._colorUpdateStatus.HasFlag(PartGraphics.ColorUpdateFlags.Registered));
        graphics.OnPartDetaching();
        Assert.False(Subscribed(renderer, graphics));

        // Custom IComponentValueProvider-backed PartValueColor also stays registered (zero-loss, no provider allowlist).
        var custom = new Source(0.25f);
        PartValueColor customColor = CreateValueColor(custom);
        var (customGfx, customRenderer) = CreateGraphics(customColor);
        customGfx.OnColorChanged(null, EventArgs.Empty);
        BeforeDraw(customRenderer);
        Assert.False(customColor._needsRefresh);
        Assert.Equal(0.25f, customColor.Color.A);
        BeforeDraw(customRenderer);
        Assert.True(Subscribed(customRenderer, customGfx));
        customGfx.OnPartDetaching();
        Assert.False(Subscribed(customRenderer, customGfx));

        // Non-PartValueColor (PartMultiColor) still unsubscribes on clean frame as in vanilla.
        var (other, otherRenderer) = CreateGraphics(new PartMultiColor((PartMultiColorRules)RuntimeHelpers.GetUninitializedObject(typeof(PartMultiColorRules))));
        other._colorUpdateStatus = PartGraphics.ColorUpdateFlags.Registered;
        otherRenderer.BeforeDraw += other.UpdateColor;
        BeforeDraw(otherRenderer);
        Assert.False(Subscribed(otherRenderer, other));
        Assert.False(other._colorUpdateStatus.HasFlag(PartGraphics.ColorUpdateFlags.Registered));

        // Null color source still unsubscribes as in vanilla.
        var (nullColor, nullRenderer) = CreateGraphics(null);
        nullColor._colorUpdateStatus = PartGraphics.ColorUpdateFlags.Registered;
        nullRenderer.BeforeDraw += nullColor.UpdateColor;
        BeforeDraw(nullRenderer);
        Assert.False(Subscribed(nullRenderer, nullColor));
    });

    [Fact]
    public void ForeignHarmonyOwnerPausesAndResumesViaValidatedUpdate() => Patched(() =>
    {
        var foreign = new Harmony(ForeignId);
        try
        {
            var receiver = (PartNetworkValueReceiver)RuntimeHelpers.GetUninitializedObject(typeof(PartNetworkValueReceiver));
            PartValueColor color = CreateValueColor(receiver);
            receiver.Value = 0.5f;
            var (graphics, renderer) = CreateGraphics(color);
            graphics.OnColorChanged(null, EventArgs.Empty);
            BeforeDraw(renderer);
            BeforeDraw(renderer);
            Assert.True(Subscribed(renderer, graphics));

            foreign.Patch(ColorUpdateStayRegistered.Target,
                prefix: new HarmonyMethod(typeof(ColorUpdateStayRegisteredTests), nameof(ForeignPrefix)));
            BlueprintToggleEvaluation.BeginValidatedUpdate();
            BlueprintToggleEvaluation.EndValidatedUpdate();
            Assert.False(ColorUpdateStayRegistered.Active);

            // While paused, clean frame unsubscribes as in vanilla.
            BeforeDraw(renderer);
            Assert.False(Subscribed(renderer, graphics));
            Assert.False(graphics._colorUpdateStatus.HasFlag(PartGraphics.ColorUpdateFlags.Registered));

            foreign.UnpatchAll(ForeignId);
            BlueprintToggleEvaluation.BeginValidatedUpdate();
            BlueprintToggleEvaluation.EndValidatedUpdate();
            Assert.True(ColorUpdateStayRegistered.Active);

            // Resumed: stays subscribed again on quiet frames.
            graphics.OnColorChanged(null, EventArgs.Empty);
            BeforeDraw(renderer);
            BeforeDraw(renderer);
            Assert.True(Subscribed(renderer, graphics));
            graphics.OnPartDetaching();
        }
        finally
        {
            foreign.UnpatchAll(ForeignId);
        }
    });

    [Fact]
    public void DetachAndReattachLifecycleCleansUpRegisteredAndUpdatesColor() => Patched(() =>
    {
        // Clean stay -> detach from ship1 -> reattach to ship2 -> color updates on ship2.
        var receiver = (PartNetworkValueReceiver)RuntimeHelpers.GetUninitializedObject(typeof(PartNetworkValueReceiver));
        PartValueColor color = CreateValueColor(receiver);
        var (graphics, renderer1) = CreateGraphics(color);
        color.ColorChanged += graphics.OnColorChanged;

        receiver.Value = 0.4f;
        Assert.True(Subscribed(renderer1, graphics));
        BeforeDraw(renderer1); // applies 0.4f, clears Dirty, keeps Registered
        Assert.False(color._needsRefresh);
        Assert.Equal(0.4f, color.Color.A);
        BeforeDraw(renderer1); // quiet frame: still Registered on ship1
        Assert.True(Subscribed(renderer1, graphics));
        Assert.Equal(PartGraphics.ColorUpdateFlags.Registered, graphics._colorUpdateStatus);

        graphics.OnPartDetaching();
        Assert.False(Subscribed(renderer1, graphics));
        Assert.Equal((PartGraphics.ColorUpdateFlags)0, graphics._colorUpdateStatus);

        // Reattach the same Part/PartGraphics to ship2.
        (Ship ship2, ShipRenderer renderer2) = CreateShip();
        graphics.Part!.p_ship = ship2;
        receiver.Value = 0.8f;
        Assert.False(Subscribed(renderer1, graphics));
        Assert.True(Subscribed(renderer2, graphics));
        Assert.True(graphics._colorUpdateStatus.HasFlag(PartGraphics.ColorUpdateFlags.Dirty));
        Assert.True(graphics._colorUpdateStatus.HasFlag(PartGraphics.ColorUpdateFlags.Registered));

        BeforeDraw(renderer2);
        Assert.False(color._needsRefresh);
        Assert.Equal(0.8f, color.Color.A);
        Assert.False(graphics._colorUpdateStatus.HasFlag(PartGraphics.ColorUpdateFlags.Dirty));
        BeforeDraw(renderer2); // stays registered on ship2
        Assert.True(Subscribed(renderer2, graphics));
        graphics.OnPartDetaching();
        Assert.False(Subscribed(renderer2, graphics));
    });

    [Fact]
    public void DirtyBeforeDetachAndReattachMatchesVanillaState()
    {
        DirtyDetachSnapshot vanilla = RunDirtyBeforeDetachReattach();
        DirtyDetachSnapshot patched = default;
        Patched(() => patched = RunDirtyBeforeDetachReattach());

        Assert.Equal(vanilla, patched);
        Assert.False(patched.AfterDetachSubscribed1);
        Assert.False(patched.AfterDetachStatus.HasFlag(PartGraphics.ColorUpdateFlags.Registered));
        Assert.False(patched.AfterOldBeforeDrawSubscribed1);
        Assert.Equal(0.9f, patched.ColorAtAttach);
        Assert.Equal(0.2f, patched.FinalColorA);
    }

    private readonly record struct DirtyDetachSnapshot(
        bool BeforeDetachSubscribed1,
        PartGraphics.ColorUpdateFlags BeforeDetachStatus,
        bool AfterDetachSubscribed1,
        PartGraphics.ColorUpdateFlags AfterDetachStatus,
        bool AfterOldBeforeDrawSubscribed1,
        PartGraphics.ColorUpdateFlags AfterOldBeforeDrawStatus,
        float ColorAtAttach,
        bool FinalSubscribed1,
        bool FinalSubscribed2,
        PartGraphics.ColorUpdateFlags FinalStatus,
        bool FinalNeedsRefresh,
        float FinalColorA);

    private static DirtyDetachSnapshot RunDirtyBeforeDetachReattach()
    {
        var receiver = (PartNetworkValueReceiver)RuntimeHelpers.GetUninitializedObject(typeof(PartNetworkValueReceiver));
        PartValueColor color = CreateValueColor(receiver);
        var (graphics, renderer1) = CreateGraphics(color);
        color.ColorChanged += graphics.OnColorChanged;

        receiver.Value = 0.4f;
        BeforeDraw(renderer1); // applies 0.4f, clears Dirty
        BeforeDraw(renderer1); // quiet frame: vanilla unsubscribes, patched stays registered

        // Become dirty again, then detach before BeforeDraw runs.
        receiver.Value = 0.9f;
        bool beforeDetachSub1 = Subscribed(renderer1, graphics);
        PartGraphics.ColorUpdateFlags beforeDetachStatus = graphics._colorUpdateStatus;

        graphics.OnPartDetaching();
        bool afterDetachSub1 = Subscribed(renderer1, graphics);
        PartGraphics.ColorUpdateFlags afterDetachStatus = graphics._colorUpdateStatus;

        BeforeDraw(renderer1);
        bool afterOldSub1 = Subscribed(renderer1, graphics);
        PartGraphics.ColorUpdateFlags afterOldStatus = graphics._colorUpdateStatus;

        // Reattach to ship2 without manually mutating _colorUpdateStatus.
        (Ship ship2, ShipRenderer renderer2) = CreateShip();
        graphics.Part!.p_ship = ship2;
        float colorAtAttach = color.Color.A; // CreateQuads() reads _getColorFrom.Color on OnPartAttached
        receiver.Value = 0.2f;
        BeforeDraw(renderer2);

        return new DirtyDetachSnapshot(
            beforeDetachSub1,
            beforeDetachStatus,
            afterDetachSub1,
            afterDetachStatus,
            afterOldSub1,
            afterOldStatus,
            colorAtAttach,
            Subscribed(renderer1, graphics),
            Subscribed(renderer2, graphics),
            graphics._colorUpdateStatus,
            color._needsRefresh,
            color.Color.A);
    }

    private static void ForeignPrefix() { }

    private static void Patched(Action body)
    {
        var own = new Harmony(Patcher.HarmonyId);
        try
        {
            own.Patch(ColorUpdateStayRegistered.Target,
                transpiler: new HarmonyMethod(typeof(ColorUpdateStayRegistered), nameof(ColorUpdateStayRegistered.Transpiler)));
            Assert.True(ColorUpdateStayRegistered.InitializeInstalled());
            Assert.True(ColorUpdateStayRegistered.Active);
            body();
        }
        finally
        {
            ColorUpdateStayRegistered.Disable();
            ColorUpdateStayRegistered.SetForeign(null);
            own.Unpatch(ColorUpdateStayRegistered.Target, HarmonyPatchType.All, own.Id);
        }
    }

    private static PartValueColor CreateValueColor(IComponentValueProvider alpha)
    {
        var rules = (PartValueColorRules)RuntimeHelpers.GetUninitializedObject(typeof(PartValueColorRules));
        rules.Default = Color.White;
        var color = new PartValueColor(rules) { _alphaValue = alpha, _needsRefresh = true };
        alpha.ValueChanged += color.OnValueChanged;
        return color;
    }

    private static (Ship, ShipRenderer) CreateShip()
    {
        var renderer = (ShipRenderer)RuntimeHelpers.GetUninitializedObject(typeof(ShipRenderer));
        renderer._drawFields = new SceneComponent.DrawFields(false);
        var ship = (Ship)RuntimeHelpers.GetUninitializedObject(typeof(Ship));
        AccessTools.Field(typeof(Ship), "<Renderer>k__BackingField").SetValue(ship, renderer);
        return (ship, renderer);
    }

    private static (PartGraphics, ShipRenderer) CreateGraphics(IPartComponentColor? source)
    {
        (Ship ship, ShipRenderer renderer) = CreateShip();
        var part = (Part)RuntimeHelpers.GetUninitializedObject(typeof(Part));
        part.p_ship = ship;
        var graphics = (PartGraphics)RuntimeHelpers.GetUninitializedObject(typeof(PartGraphics));
        AccessTools.Field(typeof(PartComponent), "<Part>k__BackingField").SetValue(graphics, part);
        graphics._getColorFrom = source;
        return (graphics, renderer);
    }

    private static EventHandler<DrawEventArgs>? Handlers(ShipRenderer renderer) =>
        renderer._events.Get<EventHandler<DrawEventArgs>>(SceneComponent.E_BEFORE_DRAW);

    private static void BeforeDraw(ShipRenderer renderer) => Handlers(renderer)?.Invoke(renderer, null!);

    private static bool Subscribed(ShipRenderer renderer, PartGraphics graphics) =>
        Handlers(renderer)?.GetInvocationList().Any(d => d.Target == graphics) == true;

    private sealed class Source(float value) : IComponentValueProvider
    {
        public float Value { get; private set; } = value;
        public event EventHandler<EventArgs> ValueChanged = delegate { };
    }
}
