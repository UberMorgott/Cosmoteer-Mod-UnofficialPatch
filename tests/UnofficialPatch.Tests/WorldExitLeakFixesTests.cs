using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Cosmoteer;
using Cosmoteer.Codex;
using Cosmoteer.Data;
using Cosmoteer.Game.Gui;
using Cosmoteer.Game.Gui.Build;
using Cosmoteer.Game.SelectionStates;
using Cosmoteer.Gui;
using Cosmoteer.Ships;
using Cosmoteer.Ships.Doors;
using Cosmoteer.Simulation;
using Halfling.Audio;
using Halfling.Geometry;
using Halfling.Graphics;
using Halfling.Graphics.D3D11;
using Halfling.Graphics.Text;
using Halfling.Gui.Components.Graphics;
using Halfling.Scene2D;
using HarmonyLib;
using Xunit;

namespace UnofficialPatch.Tests;

[Collection("Harmony")]
public sealed class WorldExitLeakFixesTests
{
    private const string TestId = "morgott.unofficialpatch.tests.worldexitleakfixes";
    private static readonly FieldInfo LabelDefaultField =
        AccessTools.Field(typeof(Halfling.Gui.Label), "<Default>k__BackingField");

    [Fact]
    public void KillSwitchDisablesOnlyOnZero()
    {
        Assert.False(WorldExitLeakFixes.IsRequested("0"));
        Assert.True(WorldExitLeakFixes.IsRequested(null));
        Assert.True(WorldExitLeakFixes.IsRequested("1"));
        Assert.Equal(WorldExitLeakFixes.Requested ? 2 : 0, WorldExitLeakFixes.Patches.Length);
    }

    [Fact]
    public void NativeContractsAndTargetsArePinnedAndFailClosed()
    {
        WorldExitLeakFixes.ValidateNative();

        foreach ((MethodBase target, _) in WorldExitLeakFixes.AllPatches)
        {
            Assert.False(SharedGenericRetarget.IsShared(target));
            Assert.Empty(Patcher.FindR2RInliners(target));
        }

        Assert.NotEmpty(WorldExitLeakFixes.GameGuiDisposeHook.Transpiler(
            PatchProcessor.GetOriginalInstructions(WorldExitLeakFixes.GameGuiDisposeTarget)));
        Assert.NotEmpty(WorldExitLeakFixes.SimRootDisposeHook.Transpiler(
            PatchProcessor.GetOriginalInstructions(WorldExitLeakFixes.SimRootDisposeTarget)));

        List<CodeInstruction> mutatedGui = PatchProcessor.GetOriginalInstructions(WorldExitLeakFixes.GameGuiDisposeTarget);
        mutatedGui.Insert(0, new CodeInstruction(OpCodes.Nop));
        Assert.Throws<InvalidOperationException>(() =>
            WorldExitLeakFixes.GameGuiDisposeHook.Transpiler(mutatedGui).ToList());

        List<CodeInstruction> mutatedSim = PatchProcessor.GetOriginalInstructions(WorldExitLeakFixes.SimRootDisposeTarget);
        mutatedSim.Insert(0, new CodeInstruction(OpCodes.Nop));
        Assert.Throws<InvalidOperationException>(() =>
            WorldExitLeakFixes.SimRootDisposeHook.Transpiler(mutatedSim).ToList());
    }

    [Fact]
    public void InitializeFailsClosedWhenHooksAreMissing()
    {
        WorldExitLeakFixes.Disable();
        Assert.Throws<InvalidOperationException>(() => WorldExitLeakFixes.InitializeInstalled(TestId + ".missing"));
        Assert.False(WorldExitLeakFixes.Ready);
    }

    [Fact]
    public void GameGuiDisposeDisposesFtlOverlayTexOnceAndIsSafeOnRepeatOrNull()
    {
        var harmony = new Harmony(TestId + ".gamegui");
        var spy = new Harmony(TestId + ".gamegui.spy");
        Assets? prevAssets = GameApp.s_assets;
        object? prevLabelDefault = LabelDefaultField.GetValue(null);
        try
        {
            EnsureMinimalGameAssets();
            // Skip heavyweight UI template static constructors (require full game data + input/graphics).
            var skip = new HarmonyMethod(typeof(WorldExitLeakFixesTests), nameof(SkipMethod));
            if (typeof(ShipGui).TypeInitializer is { } shipGuiCctor)
            {
                spy.Patch(shipGuiCctor, prefix: skip);
            }
            if (typeof(BuildToolbox).TypeInitializer is { } toolboxCctor)
            {
                spy.Patch(toolboxCctor, prefix: skip);
            }

            InstallAll(harmony, TestId + ".gamegui");

            // 1. Live texture is disposed once, field is nulled, and a second Dispose is a safe no-op.
            var fakeTex = new CountingTexture();
            GameGui gui = CreateMinimalGameGui(fakeTex, out BuildToolbox toolbox);

            gui.Dispose();
            Assert.Equal(1, fakeTex.DisposeCount);
            Assert.Null(toolbox._ftlOverlayTex);

            gui.Dispose();
            Assert.Equal(1, fakeTex.DisposeCount);
            Assert.Null(toolbox._ftlOverlayTex);

            // 2. Safe when _ftlOverlayTex is already null.
            GameGui nullTexGui = CreateMinimalGameGui(null, out BuildToolbox nullTexToolbox);
            nullTexGui.Dispose();
            Assert.Null(nullTexToolbox._ftlOverlayTex);

            // 3. Safe when ShipGui or BuildToolbox is null.
            GameGui bareGui = CreateMinimalGameGui(null, out _);
            AccessTools.Field(typeof(GameGui), "<ShipGui>k__BackingField").SetValue(bareGui, null);
            bareGui.Dispose();

            GameGui noToolboxGui = CreateMinimalGameGui(null, out _);
            AccessTools.Field(typeof(ShipGui), "<BuildToolbox>k__BackingField").SetValue(noToolboxGui.ShipGui, null);
            noToolboxGui.Dispose();

            // 4. Already-disposed D3D11Texture or disposed graphics manager does not throw.
            D3D11Texture alreadyDisposedTexture = Shell<D3D11Texture>();
            alreadyDisposedTexture._disposed = true;
            GameGui disposedTextureGui = CreateMinimalGameGui(alreadyDisposedTexture, out BuildToolbox disposedTextureToolbox);
            disposedTextureGui.Dispose();
            Assert.Null(disposedTextureToolbox._ftlOverlayTex);

            D3D11GraphicsManager disposedGfx = Shell<D3D11GraphicsManager>();
            disposedGfx._disposed = true;
            D3D11Texture textureWithDisposedGfx = Shell<D3D11Texture>();
            AccessTools.Field(typeof(D3D11Texture), "_gfx").SetValue(textureWithDisposedGfx, disposedGfx);
            GameGui disposedGfxGui = CreateMinimalGameGui(textureWithDisposedGfx, out BuildToolbox disposedGfxToolbox);
            disposedGfxGui.Dispose();
            Assert.Null(disposedGfxToolbox._ftlOverlayTex);

            // 5. Disable() renders the postfix inert.
            WorldExitLeakFixes.Disable();
            var inactiveTex = new CountingTexture();
            GameGui inactiveGui = CreateMinimalGameGui(inactiveTex, out BuildToolbox inactiveToolbox);
            inactiveGui.Dispose();
            Assert.Equal(0, inactiveTex.DisposeCount);
            Assert.Same(inactiveTex, inactiveToolbox._ftlOverlayTex);
        }
        finally
        {
            WorldExitLeakFixes.Disable();
            spy.UnpatchAll(TestId + ".gamegui.spy");
            harmony.UnpatchAll(TestId + ".gamegui");
            GameApp.s_assets = prevAssets;
            LabelDefaultField.SetValue(null, prevLabelDefault);
        }
    }

    [Fact]
    public void SimRootDisposeRemovesOnlyMatchingSimFlashingDoorsBeforeShipDetachment()
    {
        var harmony = new Harmony(TestId + ".simroot");
        var spy = new Harmony(TestId + ".simroot.spy");
        Assets? prevAssets = GameApp.s_assets;
        object? prevLabelDefault = LabelDefaultField.GetValue(null);
        HashSet<CommonBaseDoor>? flashingDoors = null;

        try
        {
            EnsureMinimalGameAssets();
            flashingDoors = BaseSelectionState.s_flashingDoors;
            flashingDoors.Clear();

            InstallAll(harmony, TestId + ".simroot");
            spy.Patch(
                AccessTools.Method(typeof(SimShipsManager), nameof(SimShipsManager.Remove), [typeof(Ship), typeof(bool), typeof(bool), typeof(bool)]),
                prefix: new HarmonyMethod(typeof(WorldExitLeakFixesTests), nameof(SpyShipsRemovePrefix)));
            spy.Patch(
                AccessTools.Method(typeof(SimRenderManager), nameof(SimRenderManager.Dispose), Type.EmptyTypes),
                prefix: new HarmonyMethod(typeof(WorldExitLeakFixesTests), nameof(SkipMethod)));

            SimRoot sim1 = CreateMinimalSimRoot(out Ship ship1);
            SimRoot sim2 = CreateMinimalSimRoot(out Ship ship2);
            Ship detachedShip = Shell<Ship>();

            CommonBaseDoor door1A = CreateDoor(ship1);
            CommonBaseDoor door1B = CreateDoor(ship1);
            CommonBaseDoor door2 = CreateDoor(ship2);
            CommonBaseDoor detachedShipDoor = CreateDoor(detachedShip);
            CommonBaseDoor noShipDoor = CreateDoor(null);

            Assert.True(flashingDoors.Add(door1A));
            Assert.True(flashingDoors.Add(door1B));
            Assert.True(flashingDoors.Add(door2));
            Assert.True(flashingDoors.Add(detachedShipDoor));
            Assert.True(flashingDoors.Add(noShipDoor));
            Assert.True(flashingDoors.Add(null!));

            _spyFlashingDoors = flashingDoors;
            _spyDoor1A = door1A;
            _spySawRemovedBeforeShipDetach = false;

            sim1.Dispose();

            // Prefix must have cleaned sim1 doors BEFORE SimShipsManager.Remove detached ship1.
            Assert.True(_spySawRemovedBeforeShipDetach);
            Assert.True(sim1._disposed);
            Assert.DoesNotContain(door1A, flashingDoors);
            Assert.DoesNotContain(door1B, flashingDoors);

            // Doors belonging to another live SimRoot or without a matching SimRoot must stay untouched.
            Assert.Contains(door2, flashingDoors);
            Assert.Contains(detachedShipDoor, flashingDoors);
            Assert.Contains(noShipDoor, flashingDoors);
            Assert.Contains(null!, flashingDoors);

            // Disposing sim2 now removes door2 without disturbing detached/null entries, with zero heap allocation.
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            WorldExitLeakFixes.CleanupFlashingDoors(sim2);
            long allocAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0, allocAfter - allocBefore);
            Assert.DoesNotContain(door2, flashingDoors);
            Assert.Contains(detachedShipDoor, flashingDoors);
            Assert.Contains(noShipDoor, flashingDoors);
            Assert.Contains(null!, flashingDoors);

            // Re-add door2 and verify full SimRoot.Dispose cleans it as well.
            Assert.True(flashingDoors.Add(door2));
            sim2.Dispose();
            Assert.DoesNotContain(door2, flashingDoors);
            Assert.Contains(detachedShipDoor, flashingDoors);
            Assert.Contains(noShipDoor, flashingDoors);
            Assert.Contains(null!, flashingDoors);
        }
        finally
        {
            _spyFlashingDoors = null;
            _spyDoor1A = null;
            _spySawRemovedBeforeShipDetach = false;
            flashingDoors?.Clear();
            WorldExitLeakFixes.Disable();
            spy.UnpatchAll(TestId + ".simroot.spy");
            harmony.UnpatchAll(TestId + ".simroot");
            GameApp.s_assets = prevAssets;
            LabelDefaultField.SetValue(null, prevLabelDefault);
        }
    }

    private static void InstallAll(Harmony harmony, string owner)
    {
        foreach ((MethodBase target, Type patch) in WorldExitLeakFixes.AllPatches)
        {
            HarmonyMethod? prefix = Hook(patch, "Prefix");
            HarmonyMethod? postfix = Hook(patch, "Postfix");
            HarmonyMethod? transpiler = Hook(patch, "Transpiler");
            harmony.Patch(target, prefix, postfix, transpiler);
        }
        Assert.True(WorldExitLeakFixes.InitializeInstalled(owner));
    }

    private static HarmonyMethod? Hook(Type patch, string name) =>
        patch.GetMethod(name, BindingFlags.Public | BindingFlags.Static) is { } m ? new HarmonyMethod(m) : null;

    private static T Shell<T>() where T : class
    {
        var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        // Uninitialized shells have null native/manager fields; never let a base finalizer run on them.
        GC.SuppressFinalize(obj);
        return obj;
    }

    private static GameGui CreateMinimalGameGui(Texture? ftlOverlayTex, out BuildToolbox toolbox)
    {
        GameGui gui = Shell<GameGui>();
        AudioGroup audioGroup = CreateMinimalAudioGroup();
        CodexHudGui codex = Shell<CodexHudGui>();

        ShipGui shipGui = Shell<ShipGui>();
        toolbox = Shell<BuildToolbox>();
        AccessTools.Field(typeof(BuildToolbox), "_ftlOverlayTex").SetValue(toolbox, ftlOverlayTex);
        AccessTools.Field(typeof(ShipGui), "<BuildToolbox>k__BackingField").SetValue(shipGui, toolbox);
        AccessTools.Field(typeof(GameGui), "<ShipGui>k__BackingField").SetValue(gui, shipGui);
        AccessTools.Field(typeof(GameGui), "<InterfaceAudioGroup>k__BackingField").SetValue(gui, audioGroup);
        AccessTools.Field(typeof(GameGui), "<CodexHudGui>k__BackingField").SetValue(gui, codex);
        return gui;
    }

    private static AudioGroup CreateMinimalAudioGroup() => new StubAudioGroup();

    private static SimRoot CreateMinimalSimRoot(out Ship ship)
    {
        SimRoot sim = Shell<SimRoot>();
        SimShipsManager ships = Shell<SimShipsManager>();
        ship = Shell<Ship>();
        AccessTools.Field(typeof(SceneNode), "_root").SetValue(ship, sim);

        var shipList = new List<Ship> { ship };
        AccessTools.Field(typeof(SimShipsManager), "_ships").SetValue(ships, shipList);
        AccessTools.Field(typeof(SimRoot), "<Ships>k__BackingField").SetValue(sim, ships);
        AccessTools.Field(typeof(SceneNode), "_children").SetValue(sim, new List<SceneNode>());
        AccessTools.Field(typeof(SceneNode), "_components").SetValue(sim, new List<SceneComponent>());
        AccessTools.Field(typeof(SceneNode), "<Children>k__BackingField").SetValue(sim, new SceneNode.NodeChildren(sim));
        AccessTools.Field(typeof(SceneNode), "<Components>k__BackingField").SetValue(sim, new SceneNode.NodeComponents(sim));
        AccessTools.Field(typeof(SceneRoot), "<DefaultAudioGroup>k__BackingField").SetValue(sim, CreateMinimalAudioGroup());
        AccessTools.Field(typeof(SimRoot), "<Rendering>k__BackingField").SetValue(sim, Shell<SimRenderManager>());
        return sim;
    }

    private static CommonBaseDoor CreateDoor(Ship? ship)
    {
        Door door = Shell<Door>();
        door.p_ship = ship;
        return door;
    }

    private static void EnsureMinimalGameAssets()
    {
        Halfling.Gui.Label label = Shell<Halfling.Gui.Label>();
        WidgetTextRenderer widgetTextRenderer = Shell<WidgetTextRenderer>();
        AccessTools.Field(typeof(WidgetTextRenderer), "_textBuilder").SetValue(widgetTextRenderer, new TextBuilder("", IntRect.Zero));
        AccessTools.Field(typeof(Halfling.Gui.Label), "<TextRenderer>k__BackingField").SetValue(label, widgetTextRenderer);
        LabelDefaultField.SetValue(null, label);

        WidgetRules widgets = Shell<WidgetRules>();
        widgets.ShadowFont = new StubFont();
        CodexRules codex = Shell<CodexRules>();
        codex.CodexPages = [];

        Rules rules = Shell<Rules>();
        rules.Widgets = widgets;
        rules.Codex = codex;

        Assets assets = Shell<Assets>();
        assets.Rules = rules;
        GameApp.s_assets = assets;
    }

    [ThreadStatic] private static HashSet<CommonBaseDoor>? _spyFlashingDoors;
    [ThreadStatic] private static CommonBaseDoor? _spyDoor1A;
    [ThreadStatic] private static bool _spySawRemovedBeforeShipDetach;

    public static bool SpyShipsRemovePrefix(SimShipsManager __instance, Ship ship)
    {
        if (_spyFlashingDoors != null && _spyDoor1A != null && !_spyFlashingDoors.Contains(_spyDoor1A))
        {
            _spySawRemovedBeforeShipDetach = true;
        }
        // Emulate detachment clearing Ship.Root (and removing from _ships) so loop terminates.
        AccessTools.Field(typeof(SceneNode), "_root").SetValue(ship, null);
        __instance._ships.Remove(ship);
        return false;
    }

    public static bool SkipMethod() => false;

    private sealed class CountingTexture : Texture
    {
        public int DisposeCount { get; private set; }

        public CountingTexture()
            : base(new CreationParameters(null, IntColor.Zero, false, false, CompressionFormat.None), PerformanceMode.Dynamic, new IntVector2(1, 1))
        {
            GC.SuppressFinalize(this);
        }

        public override IntColor this[int x, int y, int mipLevel = 0]
        {
            get => IntColor.Zero;
            set { }
        }

        public override IntVector2 ActualSize => new(1, 1);
        public override int MipLevels => 1;
        public override TextureSampleMode SampleMode { get; set; }
        public override TextureUVMode UMode { get; set; }
        public override TextureUVMode VMode { get; set; }
        public override string? DebugName { get; set; }

        public override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DisposeCount++;
            }
        }

        public override Texture Clone(PerformanceMode perfMode) => throw new NotSupportedException();
        public override void Resize(IntVector2? newSize, int? newMipLevels, bool keepData) => throw new NotSupportedException();
        public override void Reload(TextureData data) => throw new NotSupportedException();
        public override IntVector2 GetMipLevelSize(int mipLevel) => new(1, 1);
        public override nint GetUnsafeTempPointer(int mipLevel, out int strideBytes, bool readOnly) => throw new NotSupportedException();
        public override GraphicsManager GetGraphicsManager() => throw new NotSupportedException();
    }

    private sealed class StubFont : Font
    {
        public StubFont() => GC.SuppressFinalize(this);

        public override Texture Texture => throw new NotSupportedException();
        public override void Dispose(bool disposing) { }
        public override void PreloadCharacters(IEnumerable<char> chars, int pixelSize, FontStyle style) { }
        public override void GetCharacterInfo(int pass, char c, out Rect uvRect, out IntVector2 baseSize, out GlyphPadding effectPadding, out IntVector2 offset, int pixelSize = 16, FontStyle style = FontStyle.Regular)
        {
            uvRect = Rect.Zero;
            baseSize = IntVector2.Zero;
            effectPadding = default;
            offset = IntVector2.Zero;
        }
        public override int GetKerningValue(int pass, char? c1, char c2, int pixelSize = 16, FontStyle style = FontStyle.Regular) => 0;
        public override int GetLineHeight(int pixelSize = 16, FontStyle style = FontStyle.Regular) => 16;
    }

    private sealed class StubAudioGroup : AudioGroup
    {
        public StubAudioGroup() : base("test", null) => GC.SuppressFinalize(this);

        public override float Volume { get; set; }
        public override float Speed { get; set; }
        public override FilterParams? Filter { get; set; }
    }
}
