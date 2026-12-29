using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Cosmoteer.Ships.Rendering;
using Halfling.Geometry;
using Halfling.Graphics;
using Halfling.Graphics.D3D11;
using Halfling.Graphics.Null;
using Halfling.IO;
using Halfling.Timing;
using Halfling.Windows.D3D11;
using HarmonyLib;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using Xunit;
using D3DBuffer = SharpDX.Direct3D11.Buffer;

namespace UnofficialPatch.Tests;

[Collection("Harmony")]
public sealed class ManagedQuadColorFastPathTests : IDisposable
{
    private readonly Warp _warp = new();

    public void Dispose() => _warp.Dispose();

    [Fact]
    public void KillSwitchDisablesOnlyOnZero()
    {
        Assert.False(ManagedQuadColorFastPath.IsRequested("0"));
        Assert.True(ManagedQuadColorFastPath.IsRequested(null));
        Assert.True(ManagedQuadColorFastPath.IsRequested("1"));
        Assert.Equal(ManagedQuadColorFastPath.Requested ? 1 : 0, ManagedQuadColorFastPath.Patches.Length);
    }

    [Fact]
    public void TranspilerMatchesPinnedIlAndReplacesSingleUpdateQuadCall()
    {
        List<CodeInstruction> original = PatchProcessor.GetOriginalInstructions(ManagedQuadColorFastPath.Target);
        List<CodeInstruction> patched = ManagedQuadColorFastPath.Transpiler(original).ToList();
        Assert.Equal(original.Count, patched.Count);
        Assert.Single(patched, ci => ci.operand is MethodInfo { DeclaringType.Name: nameof(ManagedQuadColorFastPath), Name: nameof(ManagedQuadColorFastPath.UpdateColor) });
        List<CodeInstruction> changed = PatchProcessor.GetOriginalInstructions(ManagedQuadColorFastPath.Target);
        changed.Insert(0, new CodeInstruction(System.Reflection.Emit.OpCodes.Nop));
        Assert.Throws<InvalidOperationException>(() => ManagedQuadColorFastPath.Transpiler(changed).ToList());
    }

    [Fact]
    public void NativeContractsArePinned() => ManagedQuadColorFastPath.ValidateNative();

    [Fact]
    public void FastPathMatchesVanillaMakeQuadBitForBitOnAtlasRangeArray() => Patched(() =>
    {
        GraphicsList<AtlasQuad> rangeList = AtlasRangeUpload.CreateRangeList(_warp.Gfx);
        var vanillaList = new GraphicsList<AtlasQuad>(_warp.Gfx, 32, PerformanceMode.Dynamic);
        try
        {
            AtlasQuadManager rangeManager = CreateManager(rangeList);
            AtlasQuadManager vanillaManager = CreateManager(vanillaList);
            AtlasSprite sprite = MakeSprite(new Color(0.875f, 0.33333334f, 0.125f, 0.9f), mirrorU: true, mirrorV: false, uvRot: 1);

            var fast = new ManagedShipQuad(rangeManager, sprite, extraUVRot: 2, flipU: true,
                new Vector2(3.25f, -7.5f), new Vector2(0.5f, -0.25f), Direction.FromDegrees(37.5f),
                shipScale: 1.5f, color: Color.White, inflation: 0.01f, animSpeedFactor: 1.25f, gameClock: null);
            var reference = new ManagedShipQuad(vanillaManager, sprite, extraUVRot: 2, flipU: true,
                new Vector2(3.25f, -7.5f), new Vector2(0.5f, -0.25f), Direction.FromDegrees(37.5f),
                shipScale: 1.5f, color: Color.White, inflation: 0.01f, animSpeedFactor: 1.25f, gameClock: null);

            var rangeArray = (AtlasRangeArray)rangeList.InternalArray;
            rangeArray.UpdateDirtyData();
            Assert.Equal(0, Pending(rangeArray).Dirty);
            Assert.Equal(vanillaManager.ChangeCount, rangeManager.ChangeCount);

            Color[] colors =
            [
                new(0.25f, 0.5f, 0.75f, 0.125f),
                new(0f, 1f, 0.33333334f, 0.003921569f),
                new(1.5f, -0.0f, 0.9999999f, 1f),
                new(float.NaN, 0.5f, 0.25f, 0.75f),
                Color.White,
            ];

            foreach (Color next in colors)
            {
                uint beforeChange = rangeManager.ChangeCount;
                fast.Color = next;
                // Compute vanilla reference directly via unpatched MakeQuad + set_Data.
                reference._color = next;
                reference.UpdateQuad();

                Assert.Equal(beforeChange + 1, rangeManager.ChangeCount);
                Assert.Equal(vanillaManager.ChangeCount, rangeManager.ChangeCount);
                Assert.Equal(1, Pending(rangeArray).Dirty);
                Assert.Equal(0, Escaped(rangeArray).Dirty); // in-place color write must NOT mark _escaped

                AtlasQuad actualQuad = rangeList[0];
                AtlasQuad expectedQuad = vanillaList[0];
                byte[] actualBytes = ToBytes(actualQuad);
                byte[] expectedBytes = ToBytes(expectedQuad);
                Assert.Equal(expectedBytes, actualBytes);

                // GPU upload succeeds and clears dirty in a single pass (no double-upload from _escaped).
                rangeArray.UpdateDirtyData();
                Assert.Equal(0, Pending(rangeArray).Dirty);
                Assert.Equal(expectedBytes, _warp.Read(rangeArray, 1));
            }

            // Assigning identical color is a no-op (no dirty mark, no ChangeCount bump).
            uint stableCount = rangeManager.ChangeCount;
            fast.Color = Color.White;
            Assert.Equal(stableCount, rangeManager.ChangeCount);
            Assert.Equal(0, Pending(rangeArray).Dirty);
        }
        finally
        {
            rangeList.Dispose();
            vanillaList.Dispose();
        }
    });

    [Fact]
    public void FastPathAlsoWorksOnNativeDynamicArray() => Patched(() =>
    {
        var nativeList = new GraphicsList<AtlasQuad>(_warp.Gfx, 32, PerformanceMode.Dynamic);
        try
        {
            AtlasQuadManager manager = CreateManager(nativeList);
            AtlasSprite sprite = MakeSprite(new Color(0.5f, 0.75f, 0.25f, 1f), mirrorU: false, mirrorV: true, uvRot: 3);
            var quad = new ManagedShipQuad(manager, sprite, extraUVRot: 1, flipU: false,
                new Vector2(1f, 2f), Vector2.Zero, Direction.FromDegrees(90f),
                shipScale: 1f, color: Color.White, inflation: 0f, animSpeedFactor: 1f, gameClock: null);

            var dynArray = (D3D11DynamicGraphicsArray<AtlasQuad>)nativeList.InternalArray;
            dynArray.UpdateDirtyData();
            Assert.False(dynArray._dirty);

            uint before = manager.ChangeCount;
            var next = new Color(0.2f, 0.4f, 0.6f, 0.8f);
            quad.Color = next;

            Assert.Equal(before + 1, manager.ChangeCount);
            Assert.True(dynArray._dirty);
            Color expected = sprite.VertexColor * next;
            AtlasQuad stored = nativeList[0];
            Assert.Equal(expected, stored.V1.Color);
            Assert.Equal(expected, stored.V2.Color);
            Assert.Equal(expected, stored.V3.Color);
            Assert.Equal(expected, stored.V4.Color);
        }
        finally
        {
            nativeList.Dispose();
        }
    });

    [Fact]
    public void FastPathAlsoWorksOnNullGraphicsArray() => Patched(() =>
    {
        var nullGfx = CreateNullGraphicsManager();
        var nullList = new GraphicsList<AtlasQuad>(nullGfx, 32, PerformanceMode.Dynamic);
        var vanillaList = new GraphicsList<AtlasQuad>(_warp.Gfx, 32, PerformanceMode.Dynamic);
        try
        {
            Assert.Equal(typeof(NullGraphicsManager.NullGraphicsArray<AtlasQuad>), nullList.InternalArray.GetType());
            AtlasQuadManager nullManager = CreateManager(nullList);
            AtlasQuadManager vanillaManager = CreateManager(vanillaList);
            AtlasSprite sprite = MakeSprite(new Color(0.875f, 0.33333334f, 0.125f, 0.9f), mirrorU: true, mirrorV: false, uvRot: 1);

            var fast = new ManagedShipQuad(nullManager, sprite, extraUVRot: 2, flipU: true,
                new Vector2(3.25f, -7.5f), new Vector2(0.5f, -0.25f), Direction.FromDegrees(37.5f),
                shipScale: 1.5f, color: Color.White, inflation: 0.01f, animSpeedFactor: 1.25f, gameClock: null);
            var reference = new ManagedShipQuad(vanillaManager, sprite, extraUVRot: 2, flipU: true,
                new Vector2(3.25f, -7.5f), new Vector2(0.5f, -0.25f), Direction.FromDegrees(37.5f),
                shipScale: 1.5f, color: Color.White, inflation: 0.01f, animSpeedFactor: 1.25f, gameClock: null);

            Color[] colors =
            [
                new(0.25f, 0.5f, 0.75f, 0.125f),
                new(0f, 1f, 0.33333334f, 0.003921569f),
                new(1.5f, -0.0f, 0.9999999f, 1f),
                new(float.NaN, 0.5f, 0.25f, 0.75f),
                Color.White,
            ];

            foreach (Color next in colors)
            {
                uint beforeChange = nullManager.ChangeCount;
                fast.Color = next;
                reference._color = next;
                reference.UpdateQuad();

                Assert.Equal(beforeChange + 1, nullManager.ChangeCount);
                Assert.Equal(vanillaManager.ChangeCount, nullManager.ChangeCount);
                Assert.Equal(ToBytes(vanillaList[0]), ToBytes(nullList[0]));
            }

            // Direct fast-path verification (proves NullGraphicsArray takes the fast path rather than falling back).
            var directColor = new Color(0.1f, 0.2f, 0.3f, 0.4f);
            fast._color = directColor;
            Assert.True(ManagedQuadColorFastPath.TryFastUpdateColor(fast));
            reference._color = directColor;
            reference.UpdateQuad();
            Assert.Equal(ToBytes(vanillaList[0]), ToBytes(nullList[0]));

            // Assigning identical color is a no-op.
            uint stableCount = nullManager.ChangeCount;
            fast.Color = directColor;
            Assert.Equal(stableCount, nullManager.ChangeCount);

            // Disposed NullGraphicsArray (Size == 0) falls back cleanly.
            nullList.InternalArray.Dispose();
            Assert.False(ManagedQuadColorFastPath.TryFastUpdateColor(fast));
        }
        finally
        {
            nullList.Dispose();
            vanillaList.Dispose();
        }
    });

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void DeferredAnimFieldsOnNonAnimatedSpriteFallBackToVanilla(int arrayKind) => Patched(() =>
    {
        bool useRangeArray = arrayKind == 0;
        GraphicsList<AtlasQuad> testList = arrayKind switch
        {
            0 => AtlasRangeUpload.CreateRangeList(_warp.Gfx),
            1 => new GraphicsList<AtlasQuad>(_warp.Gfx, 32, PerformanceMode.Dynamic),
            _ => new GraphicsList<AtlasQuad>(CreateNullGraphicsManager(), 32, PerformanceMode.Dynamic),
        };
        var vanillaList = new GraphicsList<AtlasQuad>(_warp.Gfx, 32, PerformanceMode.Dynamic);
        try
        {
            AtlasQuadManager testManager = CreateManager(testList);
            AtlasQuadManager vanillaManager = CreateManager(vanillaList);
            // Non-animated single-frame rotating sprite (FrameCount == 1, RotSpeed == 0.25):
            // vanilla set_AnimationStartTime / UpdateAnimationSpeedFactor skip UpdateQuad until a later rebuild.
            AtlasSprite sprite = MakeSprite(new Color(0.875f, 0.5f, 0.25f, 1f), mirrorU: false, mirrorV: false, uvRot: 0,
                files: [new FilePath("dummy.png")]);
            Assert.Equal(1, sprite.FrameCount);
            Assert.False(sprite.IsAnimated);
            Assert.Equal(0.25f, (float)sprite.RotSpeed);

            var fast = new ManagedShipQuad(testManager, sprite, extraUVRot: 0, flipU: false,
                new Vector2(2f, -3f), Vector2.Zero, Direction.Zero,
                shipScale: 1f, color: Color.White, inflation: 0f, animSpeedFactor: 1f, gameClock: null);
            var reference = new ManagedShipQuad(vanillaManager, sprite, extraUVRot: 0, flipU: false,
                new Vector2(2f, -3f), Vector2.Zero, Direction.Zero,
                shipScale: 1f, color: Color.White, inflation: 0f, animSpeedFactor: 1f, gameClock: null);

            Assert.Equal(0f, testList[0].V1.AnimStartTime);

            // Defer AnimationStartTime = 1 (vanilla skips UpdateQuad because FrameCount == 1).
            fast.AnimationStartTime = 1f;
            reference.AnimationStartTime = 1f;
            Assert.Equal(0f, testList[0].V1.AnimStartTime);

            // Color change must fall back to vanilla UpdateQuad so V1..V4.AnimStartTime becomes 1 (used for rotation).
            var color1 = new Color(0.25f, 0.5f, 0.75f, 1f);
            fast.Color = color1;
            reference._color = color1;
            reference.UpdateQuad();

            AtlasQuad actual1 = testList[0];
            Assert.Equal(1f, actual1.V1.AnimStartTime);
            Assert.Equal(1f, actual1.V2.AnimStartTime);
            Assert.Equal(1f, actual1.V3.AnimStartTime);
            Assert.Equal(1f, actual1.V4.AnimStartTime);
            Assert.Equal(ToBytes(vanillaList[0]), ToBytes(actual1));
            Assert.Equal(vanillaManager.ChangeCount, testManager.ChangeCount);
            if (useRangeArray)
            {
                var rangeArray = (AtlasRangeArray)testList.InternalArray;
                Assert.Equal(0, Escaped(rangeArray).Dirty);
                rangeArray.UpdateDirtyData();
                Assert.Equal(ToBytes(vanillaList[0]), _warp.Read(rangeArray, 1));
            }

            // Defer UpdateAnimationSpeedFactor = 2, then 0 (PositiveInfinity), each followed by Color change.
            foreach ((float speed, Color nextColor) in new[] { (2f, new Color(0.5f, 0.25f, 0.125f, 1f)), (0f, new Color(0.1f, 0.9f, 0.3f, 1f)) })
            {
                fast.UpdateAnimationSpeedFactor(speed, null);
                reference.UpdateAnimationSpeedFactor(speed, null);
                fast.Color = nextColor;
                reference._color = nextColor;
                reference.UpdateQuad();

                AtlasQuad actual = testList[0];
                float expectedInterval = speed == 0f ? float.PositiveInfinity : sprite.AnimationInterval / speed;
                Assert.Equal(expectedInterval, actual.V1.AnimInterval);
                Assert.Equal(expectedInterval, actual.V2.AnimInterval);
                Assert.Equal(expectedInterval, actual.V3.AnimInterval);
                Assert.Equal(expectedInterval, actual.V4.AnimInterval);
                Assert.Equal(ToBytes(vanillaList[0]), ToBytes(actual));
                Assert.Equal(vanillaManager.ChangeCount, testManager.ChangeCount);
            }

            // Once deferred fields match, a subsequent Color change takes the fast path cleanly.
            var colorFinal = new Color(0.8f, 0.6f, 0.4f, 1f);
            fast.Color = colorFinal;
            reference._color = colorFinal;
            reference.UpdateQuad();
            Assert.Equal(ToBytes(vanillaList[0]), ToBytes(testList[0]));
            Assert.Equal(vanillaManager.ChangeCount, testManager.ChangeCount);
        }
        finally
        {
            testList.Dispose();
            vanillaList.Dispose();
        }
    });

    [Fact]
    public void EdgeCasesFallBackToVanillaCleanly() => Patched(() =>
    {
        GraphicsList<AtlasQuad> list = AtlasRangeUpload.CreateRangeList(_warp.Gfx);
        try
        {
            AtlasQuadManager manager = CreateManager(list);
            AtlasSprite sprite = MakeSprite(Color.White, mirrorU: false, mirrorV: false, uvRot: 0);

            // Null _quad (sprite == null): no-op, no throw, no ChangeCount bump.
            var empty = new ManagedShipQuad(manager, null, 0, false, Vector2.Zero, Vector2.Zero, Direction.Zero, 1f, Color.White, 0f, 1f, null);
            uint countBefore = manager.ChangeCount;
            empty.Color = Color.Red;
            Assert.Equal(Color.Red, empty.Color);
            Assert.Equal(countBefore, manager.ChangeCount);

            // Custom ManagedAtlasQuad subclass: falls back to vanilla UpdateQuad -> virtual set_Data.
            var custom = new CustomManagedAtlasQuad();
            var customQuad = new ManagedShipQuad(manager, null, 0, false, Vector2.Zero, Vector2.Zero, Direction.Zero, 1f, Color.White, 0f, 1f, null);
            customQuad._sprite = sprite;
            customQuad._quad = custom;
            customQuad.Color = Color.Blue;
            Assert.Equal(1, custom.Writes);
            Assert.Equal(Color.Blue, custom.Last.V1.Color);

            // Inactive / foreign owner: falls back to vanilla UpdateQuad.
            var live = new ManagedShipQuad(manager, sprite, 0, false, Vector2.Zero, Vector2.Zero, Direction.Zero, 1f, Color.White, 0f, 1f, null);
            ManagedQuadColorFastPath.SetForeign("test foreign owner");
            try
            {
                Assert.False(ManagedQuadColorFastPath.Active);
                Assert.False(ManagedQuadColorFastPath.TryFastUpdateColor(live));
                live.Color = Color.Green;
                Assert.Equal(Color.Green, list[0].V1.Color);
            }
            finally { ManagedQuadColorFastPath.SetForeign(null); }

            // Disposed quad (_pm == null): falls back to vanilla UpdateQuad (throws NullReferenceException as vanilla).
            live._quad!.Dispose();
            Assert.False(ManagedQuadColorFastPath.TryFastUpdateColor(live));
            Assert.Throws<NullReferenceException>(() => live.Color = Color.Yellow);
        }
        finally
        {
            list.Dispose();
        }
    });

    [Fact]
    public void BeginValidatedUpdatePausesAndResumesOnForeignDependencyPatch() => Patched(() =>
    {
        const string foreignId = "performance.tests.foreign-quad-color";
        var foreign = new Harmony(foreignId);
        try
        {
            foreign.Patch(AccessTools.Method(typeof(ManagedShipQuad), "UpdateQuad"),
                prefix: new HarmonyMethod(typeof(ManagedQuadColorFastPathTests), nameof(NoopPrefix)));
            BlueprintToggleEvaluation.BeginValidatedUpdate();
            BlueprintToggleEvaluation.EndValidatedUpdate();
            Assert.False(ManagedQuadColorFastPath.Active);

            foreign.UnpatchAll(foreignId);
            BlueprintToggleEvaluation.BeginValidatedUpdate();
            BlueprintToggleEvaluation.EndValidatedUpdate();
            Assert.True(ManagedQuadColorFastPath.Active);
        }
        finally
        {
            foreign.UnpatchAll(foreignId);
        }
    });

    private static void NoopPrefix() { }

    private static void Patched(Action body)
    {
        var own = new Harmony(Patcher.HarmonyId);
        try
        {
            own.Patch(ManagedQuadColorFastPath.Target,
                transpiler: new HarmonyMethod(typeof(ManagedQuadColorFastPath), nameof(ManagedQuadColorFastPath.Transpiler)));
            Assert.True(ManagedQuadColorFastPath.InitializeInstalled());
            Assert.True(ManagedQuadColorFastPath.Active);
            body();
        }
        finally
        {
            ManagedQuadColorFastPath.Disable();
            ManagedQuadColorFastPath.SetForeign(null);
            own.Unpatch(ManagedQuadColorFastPath.Target, HarmonyPatchType.All, own.Id);
        }
    }

    private static NullGraphicsManager CreateNullGraphicsManager()
    {
        var gfx = (NullGraphicsManager)RuntimeHelpers.GetUninitializedObject(typeof(NullGraphicsManager));
#pragma warning disable CA1816
        GC.SuppressFinalize(gfx);
#pragma warning restore CA1816
        return gfx;
    }

    private static AtlasQuadManager CreateManager(GraphicsList<AtlasQuad> list)
    {
        var manager = (AtlasQuadManager)RuntimeHelpers.GetUninitializedObject(typeof(AtlasQuadManager));
        manager._lists = [list];
        manager._managedAtlasQuads = [[]];
        return manager;
    }

    private static AtlasSprite MakeSprite(Color vertexColor, bool mirrorU, bool mirrorV, int uvRot, FilePath[]? files = null) =>
        new(
            files: files,
            normalsFiles: null,
            size: new Vector2(2f, 3f),
            offset: new Vector2(0.125f, -0.25f),
            z: 0.5f,
            vertexColor: vertexColor,
            uvRect: new Rect(0.1f, 0.2f, 0.3f, 0.4f),
            subLayerIndex: 0,
            uvOffsetPerFrame: new Vector2(0.05f, 0.05f),
            framesPerRow: 2,
            uvRot: uvRot,
            mirrorU: mirrorU,
            mirrorV: mirrorV,
            animationInterval: Time.FromSeconds(0.5),
            clampAnimation: true,
            rotSpeed: 0.25f);

    private static unsafe byte[] ToBytes(AtlasQuad quad)
    {
        var bytes = new byte[sizeof(AtlasQuad)];
        MemoryMarshal.Write(bytes, in quad);
        return bytes;
    }

    private static AtlasDirtyBitmap Pending(AtlasRangeArray a) => (AtlasDirtyBitmap)AccessTools.Field(typeof(AtlasRangeArray), "_dirty").GetValue(a)!;
    private static AtlasDirtyBitmap Escaped(AtlasRangeArray a) => (AtlasDirtyBitmap)AccessTools.Field(typeof(AtlasRangeArray), "_escaped").GetValue(a)!;

    private sealed class CustomManagedAtlasQuad : ManagedAtlasQuad
    {
        internal int Writes;
        internal AtlasQuad Last;
        public override AtlasQuadManager? Manager => null;
        public override AtlasQuad Data
        {
            get => Last;
            set
            {
                Last = value;
                Writes++;
            }
        }
        public override void Dispose() { }
    }

    private sealed class Warp : IDisposable
    {
        internal readonly Device Device = new(DriverType.Warp, DeviceCreationFlags.None);
        internal readonly D3D11GraphicsManager Gfx;

        internal Warp()
        {
            var window = (D3D11Window)RuntimeHelpers.GetUninitializedObject(typeof(D3D11Window));
#pragma warning disable CS9216
            AccessTools.Field(typeof(D3D11Window), "<ContextLock>k__BackingField").SetValue(window, new Lock());
#pragma warning restore CS9216
            Gfx = (D3D11GraphicsManager)RuntimeHelpers.GetUninitializedObject(typeof(D3D11GraphicsManager));
#pragma warning disable CA1816
            GC.SuppressFinalize(Gfx);
#pragma warning restore CA1816
            Set("<Window>k__BackingField", window);
            Set("<Device>k__BackingField", Device);
            Set("<Context>k__BackingField", Device.ImmediateContext);
            Set("_ownedDisposables", new ConcurrentDictionary<WeakReference<IDisposable>, object?>());
        }

        private void Set(string field, object value) =>
            (typeof(D3D11GraphicsManager).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            ?? throw new MissingFieldException(field)).SetValue(Gfx, value);

        internal unsafe byte[] Read(GraphicsArray<AtlasQuad> array, int count)
        {
            D3DBuffer source = ((D3D11BaseGraphicsArray<AtlasQuad>)array)._vertices!;
            using var staging = new D3DBuffer(Device, new BufferDescription
            {
                SizeInBytes = source.Description.SizeInBytes,
                Usage = ResourceUsage.Staging,
                CpuAccessFlags = CpuAccessFlags.Read,
                BindFlags = BindFlags.None,
            });
            Device.ImmediateContext.CopyResource(source, staging);
            SharpDX.DataBox box = Device.ImmediateContext.MapSubresource(staging, 0, MapMode.Read, MapFlags.None);
            try { return new ReadOnlySpan<byte>((void*)box.DataPointer, count * sizeof(AtlasQuad)).ToArray(); }
            finally { Device.ImmediateContext.UnmapSubresource(staging, 0); }
        }

        public void Dispose() => Device.Dispose();
    }
}
