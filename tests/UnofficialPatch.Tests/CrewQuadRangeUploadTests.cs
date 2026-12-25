using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Cosmoteer.Ships;
using Cosmoteer.Ships.Rendering;
using Halfling.Graphics;
using Halfling.Graphics.D3D11;
using Halfling.Windows.D3D11;
using HarmonyLib;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using Xunit;
using D3DBuffer = SharpDX.Direct3D11.Buffer;

namespace UnofficialPatch.Tests;

public sealed class CrewQuadRangeUploadTests : IDisposable
{
    private readonly Warp _warp = new();

    public void Dispose() => _warp.Dispose();

    [Fact]
    public void KillSwitchDisablesOnlyOnZero()
    {
        Assert.False(CrewQuadRangeUpload.IsRequested("0"));
        Assert.True(CrewQuadRangeUpload.IsRequested(null));
        Assert.True(CrewQuadRangeUpload.IsRequested("1"));
    }

    [Fact]
    public unsafe void QuadStructSizesMatchExpectedByteLayouts()
    {
        Assert.Equal(432, sizeof(CrewQuadStatic));
        Assert.Equal(464, sizeof(AtlasQuad));
        Assert.Equal(32, sizeof(IndicatorQuadDynamic));
    }

    private static (int Lo, int Hi)[] Spans(AtomicDirtyBitmap bitmap, int limit)
    {
        Span<int> lo = stackalloc int[AtomicDirtyBitmap.MaxSpans + 1];
        Span<int> hi = stackalloc int[AtomicDirtyBitmap.MaxSpans + 1];
        int count = bitmap.CollectSpans(limit, lo, hi);
        var result = new (int Lo, int Hi)[count];
        for (int i = 0; i < count; i++) result[i] = (lo[i], hi[i]);
        return result;
    }

    [Fact]
    public void BitmapCoalescesWithinMaxGapBlocksAndKeepsLargerGapsSeparate()
    {
        var b = new AtomicDirtyBitmap();
        b.EnsureCapacity(256);
        b.AddAtomic(5, 5);
        Assert.Equal(0, b.Dirty);
        Assert.Empty(Spans(b, 256));

        b.AddAtomic(2, 3);
        b.AddAtomic(41, 42);
        Assert.Equal([(0, 48)], Spans(b, 256));

        b.AddAtomic(82, 83);
        Assert.Equal([(0, 88)], Spans(b, 256));

        b.AddAtomic(130, 131);
        Assert.Equal([(0, 88), (128, 136)], Spans(b, 256));

        Assert.Equal([(0, 88), (128, 133)], Spans(b, 133));

        b.Clear();
        Assert.Equal(0, b.Dirty);
        Assert.Empty(Spans(b, 256));
    }

    [Fact]
    public void BitmapCapMergesSmallestGapWhenExceedingMaxSpans()
    {
        const int stride = 200;
        const int limit = 20_000;
        var b = new AtomicDirtyBitmap();
        b.EnsureCapacity(limit);
        b.AddAtomic(0, 1);
        b.AddAtomic(stride, stride + 1);
        b.AddAtomic(stride + 56, stride + 57);
        for (int k = 3; k <= AtomicDirtyBitmap.MaxSpans; k++)
            b.AddAtomic(k * stride, k * stride + 1);

        (int Lo, int Hi)[] spans = Spans(b, limit);
        Assert.Equal(AtomicDirtyBitmap.MaxSpans, spans.Length);
        Assert.Equal((0, 8), spans[0]);
        Assert.Equal((stride, stride + 64), spans[1]);
        Assert.Equal((3 * stride, 3 * stride + 8), spans[2]);
    }

    [Fact]
    public void BitmapReplaceWithPreservesDirtyFlagAndClearsStaleWords()
    {
        var dst = new AtomicDirtyBitmap();
        var src = new AtomicDirtyBitmap();
        dst.Add(0, 8);
        dst.Add(4096, 4104);
        src.Add(1024, 1032);
        dst.ReplaceWith(src);
        Assert.Equal(1, dst.Dirty);
        Assert.Equal([(1024, 1032)], Spans(dst, 8192));

        src.Clear();
        dst.ReplaceWith(src);
        Assert.Equal(0, dst.Dirty);
        Assert.Empty(Spans(dst, 8192));
    }

    [Fact]
    public async Task ConcurrentAtomicBitmapMarksLoseZeroBitsAcrossWorkers()
    {
        const int workers = 8;
        const int capacity = 8192;
        var bitmap = new AtomicDirtyBitmap();
        bitmap.EnsureCapacity(capacity);
        CancellationToken token = TestContext.Current.CancellationToken;

        for (int round = 0; round < 60; round++)
        {
            bitmap.Clear();
            var expected = new bool[capacity];
            int seedBase = 20261100 + round * 31;
            var workerIndices = new int[workers][];
            for (int w = 0; w < workers; w++)
            {
                var rng = new Random(seedBase + w);
                var list = new int[128];
                for (int i = 0; i < list.Length; i++)
                {
                    int idx = rng.Next(capacity);
                    list[i] = idx;
                    expected[idx] = true;
                }
                workerIndices[w] = list;
            }

            // All workers fire AddAtomic simultaneously on overlapping 64-bit words.
            using var start = new ManualResetEventSlim(false);
            Task[] tasks = new Task[workers];
            for (int w = 0; w < workers; w++)
            {
                int[] indices = workerIndices[w];
                tasks[w] = Task.Run(() =>
                {
                    start.Wait(token);
                    for (int i = 0; i < indices.Length; i++)
                        bitmap.AddAtomic(indices[i], indices[i] + 1);
                }, token);
            }
            start.Set();
            await Task.WhenAll(tasks);

            Assert.Equal(1, Volatile.Read(ref bitmap.Dirty));
            (int Lo, int Hi)[] spans = Spans(bitmap, capacity);
            Assert.InRange(spans.Length, 1, AtomicDirtyBitmap.MaxSpans);
            for (int k = 0; k < spans.Length; k++)
            {
                Assert.True(spans[k].Lo >= 0 && spans[k].Lo < spans[k].Hi && spans[k].Hi <= capacity);
                if (k > 0) Assert.True(spans[k - 1].Hi < spans[k].Lo);
            }
            for (int i = 0; i < capacity; i++)
            {
                if (expected[i]) Assert.Contains(spans, s => s.Lo <= i && i < s.Hi);
            }
        }
    }

    [Fact]
    public void TranspilersMatchPinnedIlAndLeaveCrewQuadsDynamicVanilla()
    {
        foreach ((MethodBase target, _, int expected) in CrewQuadRangeUpload.Targets)
        {
            List<CodeInstruction> code = CrewQuadRangeUpload.Transpiler(PatchProcessor.GetOriginalInstructions(target), target).ToList();
            int ours = code.Count(ci => ci.operand is MethodInfo { DeclaringType.Name: nameof(CrewQuadRangeUpload) });
            Assert.Equal(expected, ours);
        }

        // ShipRenderer..ctor must keep CrewQuadsDynamic on native GraphicsList<CrewQuadDynamic>.
        ConstructorInfo shipCtor = AccessTools.Constructor(typeof(ShipRenderer), [typeof(Ship)]);
        List<CodeInstruction> ctorCode = CrewQuadRangeUpload.Transpiler(PatchProcessor.GetOriginalInstructions(shipCtor), shipCtor).ToList();
        ConstructorInfo dynamicCtor = AccessTools.Constructor(typeof(GraphicsList<CrewQuadDynamic>), [typeof(GraphicsManager), typeof(PerformanceMode)]);
        Assert.Contains(ctorCode, ci => ci.opcode == OpCodes.Newobj && Equals(ci.operand, dynamicCtor));

        // ShipRenderer.ReleaseCrewQuads must keep CrewQuadsDynamic.RemoveRange native.
        MethodInfo release = AccessTools.Method(typeof(ShipRenderer), nameof(ShipRenderer.ReleaseCrewQuads));
        List<CodeInstruction> releaseCode = CrewQuadRangeUpload.Transpiler(PatchProcessor.GetOriginalInstructions(release), release).ToList();
        Assert.Contains(releaseCode, ci => ci.opcode == OpCodes.Callvirt && ci.operand is MethodInfo { Name: "RemoveRange" } m &&
            m.DeclaringType?.GetGenericArguments() is [Type arg] && arg == typeof(CrewQuadDynamic));
    }

    [Fact]
    public void NativeContractsAndR2RInlinersArePinned()
    {
        CrewQuadRangeUpload.ValidateNative();
        foreach ((MethodBase target, _, _) in CrewQuadRangeUpload.Targets)
        {
            Assert.False(SharedGenericRetarget.IsShared(target));
            Assert.Empty(Patcher.FindR2RInliners(target));
        }
    }

    [Fact]
    public void BypassedRemovalsAreForeignOwnerDependencies()
    {
        var dependencies = CrewQuadRangeUpload.Dependencies.Select(m => (m.Name, m.DeclaringType)).ToList();
        Assert.Contains(("RemoveAt", typeof(GraphicsList<CrewQuadStatic>)), dependencies);
        Assert.Contains(("RemoveRange", typeof(GraphicsList<CrewQuadStatic>)), dependencies);
        Assert.Contains(("RemoveAt", typeof(GraphicsList<AtlasQuad>)), dependencies);
        Assert.Contains(("RemoveRange", typeof(GraphicsList<AtlasQuad>)), dependencies);
        Assert.Contains(("RemoveAt", typeof(GraphicsList<IndicatorQuadDynamic>)), dependencies);
        Assert.Contains(("RemoveRange", typeof(GraphicsList<IndicatorQuadDynamic>)), dependencies);
    }

    [Fact]
    public void PatchesAreEmptyOnlyWhenKilled() =>
        Assert.Equal(CrewQuadRangeUpload.Requested ? CrewQuadRangeUpload.Targets.Length : 0, CrewQuadRangeUpload.Patches.Length);

    // ---- Real D3D11 device (WARP, headless) with staging readback ---------------------------------------------------

    private sealed class Warp : IDisposable
    {
        internal readonly Device Device = new(DriverType.Warp, DeviceCreationFlags.None);
        internal readonly D3D11GraphicsManager Gfx;

        internal Warp()
        {
            var window = (D3D11Window)RuntimeHelpers.GetUninitializedObject(typeof(D3D11Window));
#pragma warning disable CS9216 // stored into the property's backing field, used as a Lock by the manager
            AccessTools.Field(typeof(D3D11Window), "<ContextLock>k__BackingField").SetValue(window, new Lock());
#pragma warning restore CS9216
            Gfx = (D3D11GraphicsManager)RuntimeHelpers.GetUninitializedObject(typeof(D3D11GraphicsManager));
#pragma warning disable CA1816 // the shell manager owns no device of its own
            GC.SuppressFinalize(Gfx);
#pragma warning restore CA1816
            Set("<Window>k__BackingField", window);
            Set("<Device>k__BackingField", Device);
            Set("<Context>k__BackingField", Device.ImmediateContext);
            Set("_ownedDisposables", new ConcurrentDictionary<WeakReference<IDisposable>, object?>());
        }

        internal void SetContext(DeviceContext? context) => Set("<Context>k__BackingField", context);

        private void Set(string field, object? value) =>
            (typeof(D3D11GraphicsManager).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            ?? throw new MissingFieldException(field)).SetValue(Gfx, value);

        internal unsafe byte[] Read<T>(GraphicsArray<T> array, int count) where T : unmanaged
        {
            D3DBuffer source = ((D3D11BaseGraphicsArray<T>)array)._vertices!;
            using var staging = new D3DBuffer(Device, new BufferDescription
            {
                SizeInBytes = source.Description.SizeInBytes,
                Usage = ResourceUsage.Staging,
                CpuAccessFlags = CpuAccessFlags.Read,
                BindFlags = BindFlags.None,
            });
            Device.ImmediateContext.CopyResource(source, staging);
            SharpDX.DataBox box = Device.ImmediateContext.MapSubresource(staging, 0, MapMode.Read, MapFlags.None);
            try { return new ReadOnlySpan<byte>((void*)box.DataPointer, count * sizeof(T)).ToArray(); }
            finally { Device.ImmediateContext.UnmapSubresource(staging, 0); }
        }

        public void Dispose() => Device.Dispose();
    }

    private static unsafe T RandomStruct<T>(Random rng) where T : unmanaged
    {
        T value = default;
        rng.NextBytes(new Span<byte>(&value, sizeof(T)));
        return value;
    }

    private static unsafe byte[] Shadow<T>(GraphicsArray<T> array, int count) where T : unmanaged =>
        new ReadOnlySpan<byte>(array.GetUnsafeTempPointer(readOnly: true), count * sizeof(T)).ToArray();

    private static void Upload<T>(GraphicsArray<T> array) where T : unmanaged =>
        ((D3D11BaseGraphicsArray<T>)array).UpdateDirtyData();

    private static AtomicDirtyBitmap Pending<T>(RangeGraphicsArray<T> a) where T : unmanaged =>
        (AtomicDirtyBitmap)AccessTools.Field(typeof(RangeGraphicsArray<T>), "_dirty").GetValue(a)!;

    private static unsafe bool Same<T>(byte[] a, byte[] b, int index) where T : unmanaged =>
        a.AsSpan(index * sizeof(T), sizeof(T)).SequenceEqual(b.AsSpan(index * sizeof(T), sizeof(T)));

    [Fact]
    public unsafe void CrewQuadStaticOffsetUploadsSendOnlyMarkedSpansAndPreserveTheRest()
    {
        var rng = new Random(101);
        using var a = new RangeGraphicsArray<CrewQuadStatic>(_warp.Gfx, 128);
        for (int i = 0; i < 128; i++) a[i] = RandomStruct<CrewQuadStatic>(rng);
        Upload(a);
        Assert.Equal(Shadow(a, 128), _warp.Read(a, 128));
        byte[] before = _warp.Read(a, 128);

        a[4] = RandomStruct<CrewQuadStatic>(rng);   // block 0 [0, 8)
        a[5] = RandomStruct<CrewQuadStatic>(rng);
        a[100] = RandomStruct<CrewQuadStatic>(rng); // block 12 [96, 104)
        a[101] = RandomStruct<CrewQuadStatic>(rng);
        a.GetUnsafeTempPointer(readOnly: true)[50] = RandomStruct<CrewQuadStatic>(rng); // unmarked in clean gap

        Assert.Equal([(0, 8), (96, 104)], Spans(Pending(a), a.Size));
        Upload(a);
        Assert.Equal(0, Pending(a).Dirty);

        byte[] gpu = _warp.Read(a, 128), cpu = Shadow(a, 128);
        for (int i = 0; i < 128; i++)
            Assert.True(i == 50 ? Same<CrewQuadStatic>(gpu, before, i) && !Same<CrewQuadStatic>(gpu, cpu, i) : Same<CrewQuadStatic>(gpu, cpu, i), "element " + i);
    }

    [Fact]
    public unsafe void IndicatorQuadDynamicOffsetUploadsSendOnlyMarkedSpansAndPreserveTheRest()
    {
        var rng = new Random(102);
        using var a = new RangeGraphicsArray<IndicatorQuadDynamic>(_warp.Gfx, 128);
        for (int i = 0; i < 128; i++) a[i] = new IndicatorQuadDynamic(i, 128);
        Upload(a);
        Assert.Equal(Shadow(a, 128), _warp.Read(a, 128));
        byte[] before = _warp.Read(a, 128);

        a[2] = new IndicatorQuadDynamic(1, 3);
        a[97] = new IndicatorQuadDynamic(0, 2);
        a.GetUnsafeTempPointer(readOnly: true)[48] = RandomStruct<IndicatorQuadDynamic>(rng);

        Assert.Equal([(0, 8), (96, 104)], Spans(Pending(a), a.Size));
        Upload(a);
        Assert.Equal(0, Pending(a).Dirty);

        byte[] gpu = _warp.Read(a, 128), cpu = Shadow(a, 128);
        for (int i = 0; i < 128; i++)
            Assert.True(i == 48 ? Same<IndicatorQuadDynamic>(gpu, before, i) && !Same<IndicatorQuadDynamic>(gpu, cpu, i) : Same<IndicatorQuadDynamic>(gpu, cpu, i), "element " + i);
    }

    [Fact]
    public void ResizeGrowShrinkAndZeroKeepsEveryWrittenElement()
    {
        var rng = new Random(103);
        using var a = new RangeGraphicsArray<CrewQuadStatic>(_warp.Gfx, 32);
        for (int i = 0; i < 32; i++) a[i] = RandomStruct<CrewQuadStatic>(rng);
        Upload(a);

        a.Resize(100, keepData: true);
        a[90] = RandomStruct<CrewQuadStatic>(rng);
        Assert.Equal([(0, 32), (88, 96)], Spans(Pending(a), a.Size));
        Upload(a);
        byte[] gpu = _warp.Read(a, 100), cpu = Shadow(a, 100);
        for (int i = 0; i < 100; i++)
            if (i < 32 || i == 90) Assert.True(Same<CrewQuadStatic>(gpu, cpu, i), "grow element " + i);

        a.Resize(20, keepData: true);
        Assert.Equal([(0, 20)], Spans(Pending(a), a.Size));
        Upload(a);
        Assert.Equal(Shadow(a, 20), _warp.Read(a, 20));

        a.Resize(0, keepData: false);
        Assert.Equal(0, a.Size);
        Assert.Equal(0, Pending(a).Dirty);
        Upload(a);

        a.Resize(16, keepData: false);
        a[3] = RandomStruct<CrewQuadStatic>(rng);
        Upload(a);
        Assert.True(Same<CrewQuadStatic>(_warp.Read(a, 16), Shadow(a, 16), 3));
    }

    [Fact]
    public void EscapedRefAndPointerWritesAfterInterleavedUploadReachGpuOnNextUpload()
    {
        var rng = new Random(104);
        using var a = new RangeGraphicsArray<CrewQuadStatic>(_warp.Gfx, 16);
        for (int i = 0; i < 16; i++) a[i] = RandomStruct<CrewQuadStatic>(rng);
        Upload(a);

        ref CrewQuadStatic slot = ref a.GetRef(5);
        Upload(a);
        Assert.Equal(1, Pending(a).Dirty);
        slot = RandomStruct<CrewQuadStatic>(rng);
        Upload(a);
        Assert.Equal(Shadow(a, 16), _warp.Read(a, 16));
        Assert.Equal(0, Pending(a).Dirty);

        unsafe
        {
            CrewQuadStatic* ptr = a.GetUnsafeTempPointer(readOnly: false);
            Upload(a);
            Assert.Equal(1, Pending(a).Dirty);
            ptr[12] = RandomStruct<CrewQuadStatic>(rng);
        }
        Upload(a);
        Assert.Equal(Shadow(a, 16), _warp.Read(a, 16));
        Assert.Equal(0, Pending(a).Dirty);
    }

    [Fact]
    public void UploadErrorPreservesDirtyBitmapAndSucceedsOnRetry()
    {
        var rng = new Random(105);
        using var a = new RangeGraphicsArray<CrewQuadStatic>(_warp.Gfx, 128);
        for (int i = 0; i < 128; i++) a[i] = RandomStruct<CrewQuadStatic>(rng);
        Upload(a);

        a[5] = RandomStruct<CrewQuadStatic>(rng);
        a[100] = RandomStruct<CrewQuadStatic>(rng);
        Assert.Equal([(0, 8), (96, 104)], Spans(Pending(a), a.Size));

        _warp.SetContext(null);
        try
        {
            Assert.Throws<NullReferenceException>(() => Upload(a));
        }
        finally
        {
            _warp.SetContext(_warp.Device.ImmediateContext);
        }

        // Dirty bitmap must remain intact after the failed upload.
        Assert.Equal(1, Pending(a).Dirty);
        Assert.Equal([(0, 8), (96, 104)], Spans(Pending(a), a.Size));

        Upload(a);
        Assert.Equal(0, Pending(a).Dirty);
        Assert.Equal(Shadow(a, 128), _warp.Read(a, 128));
    }

    [Fact]
    public void CrewSwapRemovalSequenceMatchesNativeDynamicArray()
    {
        var rng = new Random(106);
        var native = new GraphicsList<CrewQuadStatic>(_warp.Gfx, 32, PerformanceMode.Dynamic);
        GraphicsList<CrewQuadStatic> range = CrewQuadRangeUpload.CreateRangeList<CrewQuadStatic>(_warp.Gfx);
        Assert.IsType<D3D11DynamicGraphicsArray<CrewQuadStatic>>(native.InternalArray);
        Assert.IsType<RangeGraphicsArray<CrewQuadStatic>>(range.InternalArray);
        try
        {
            for (int op = 0; op < 4000; op++)
            {
                int roll = rng.Next(10);
                if (native.Count == 0 || roll < 5)
                {
                    // ShipRenderer.AllocCrewQuads adds 2 quads per crew.
                    CrewQuadStatic q0 = RandomStruct<CrewQuadStatic>(rng);
                    CrewQuadStatic q1 = RandomStruct<CrewQuadStatic>(rng);
                    native.Add(q0);
                    native.Add(q1);
                    range.Add(q0);
                    range.Add(q1);
                }
                else if (roll < 8)
                {
                    int crewIdx = rng.Next(native.Count / 2) * 2;
                    CrewQuadStatic q0 = RandomStruct<CrewQuadStatic>(rng);
                    CrewQuadStatic q1 = RandomStruct<CrewQuadStatic>(rng);
                    native[crewIdx] = q0;
                    native[crewIdx + 1] = q1;
                    range[crewIdx] = q0;
                    range[crewIdx + 1] = q1;
                }
                else
                {
                    // ShipRenderer.ReleaseCrewQuads: swap last 2 quads over removed slot, then RemoveRange(last, 2).
                    int last = native.Count - 2;
                    int start = rng.Next(native.Count / 2) * 2;
                    if (start < last)
                    {
                        for (int i = 0; i < 2; i++)
                        {
                            native[start + i] = native[last + i];
                            range[start + i] = range[last + i];
                        }
                    }
                    native.RemoveRange(last, 2);
                    CrewQuadRangeUpload.RemoveCrewStaticRange(range, last, 2);
                }
                if (op % 7 == 0)
                {
                    Upload(native.InternalArray);
                    Upload(range.InternalArray);
                }
            }
            Upload(native.InternalArray);
            Upload(range.InternalArray);
            Assert.Equal(native.Count, range.Count);
            Assert.Equal(_warp.Read(native.InternalArray, native.Count), _warp.Read(range.InternalArray, range.Count));
            Assert.Equal(Shadow(range.InternalArray, range.Count), _warp.Read(range.InternalArray, range.Count));
        }
        finally
        {
            native.Dispose();
            range.Dispose();
        }
    }

    [Fact]
    public void IndicatorSwapRemovalSequenceMatchesNativeDynamicArrays()
    {
        var rng = new Random(107);
        var native1 = new GraphicsList<AtlasQuad>(_warp.Gfx, 32, PerformanceMode.Dynamic);
        var native2 = new GraphicsList<IndicatorQuadDynamic>(_warp.Gfx, 32, PerformanceMode.Dynamic);
        GraphicsList<AtlasQuad> range1 = CrewQuadRangeUpload.CreateRangeList<AtlasQuad>(_warp.Gfx);
        GraphicsList<IndicatorQuadDynamic> range2 = CrewQuadRangeUpload.CreateRangeList<IndicatorQuadDynamic>(_warp.Gfx);
        try
        {
            for (int op = 0; op < 4000; op++)
            {
                int roll = rng.Next(10);
                if (native1.Count == 0 || roll < 5)
                {
                    AtlasQuad q1 = RandomStruct<AtlasQuad>(rng);
                    var q2 = new IndicatorQuadDynamic(op & 7, 8);
                    native1.Add(q1);
                    native2.Add(q2);
                    range1.Add(q1);
                    range2.Add(q2);
                }
                else if (roll < 8)
                {
                    int i = rng.Next(native1.Count);
                    var q2 = new IndicatorQuadDynamic(rng.Next(4), 4);
                    native2[i] = q2;
                    range2[i] = q2;
                }
                else
                {
                    int i = rng.Next(native1.Count), last = native1.Count - 1;
                    if (i < last)
                    {
                        native1[i] = native1[last];
                        native2[i] = native2[last];
                        range1[i] = range1[last];
                        range2[i] = range2[last];
                    }
                    native1.RemoveAt(last);
                    native2.RemoveAt(last);
                    CrewQuadRangeUpload.RemoveIndicatorAtlasAt(range1, last);
                    CrewQuadRangeUpload.RemoveIndicatorDynamicAt(range2, last);
                }
                if (op % 7 == 0)
                {
                    Upload(native1.InternalArray);
                    Upload(native2.InternalArray);
                    Upload(range1.InternalArray);
                    Upload(range2.InternalArray);
                }
            }
            Upload(native1.InternalArray);
            Upload(native2.InternalArray);
            Upload(range1.InternalArray);
            Upload(range2.InternalArray);
            Assert.Equal(native1.Count, range1.Count);
            Assert.Equal(_warp.Read(native1.InternalArray, native1.Count), _warp.Read(range1.InternalArray, range1.Count));
            Assert.Equal(_warp.Read(native2.InternalArray, native2.Count), _warp.Read(range2.InternalArray, range2.Count));
        }
        finally
        {
            native1.Dispose();
            native2.Dispose();
            range1.Dispose();
            range2.Dispose();
        }
    }

    [Fact]
    public void TailRemoveRangeOnlyShrinksCountAndForeignOwnerKeepsNative()
    {
        GraphicsList<CrewQuadStatic> list = CrewQuadRangeUpload.CreateRangeList<CrewQuadStatic>(_warp.Gfx);
        var a = (RangeGraphicsArray<CrewQuadStatic>)list.InternalArray;
        try
        {
            var rng = new Random(108);
            for (int i = 0; i < 6; i++) list.Add(RandomStruct<CrewQuadStatic>(rng));
            Upload(a);
            Assert.Equal(0, Pending(a).Dirty);

            CrewQuadRangeUpload.RemoveCrewStaticRange(list, 4, 2);
            Assert.Equal(4, list.Count);
            Assert.Equal(0, Pending(a).Dirty);

            // Non-tail removal falls back to native CopyTo (uses GetUnsafeTempPointer(false) -> escaped mark needs 2 uploads to clear).
            CrewQuadStatic kept = list[3];
            CrewQuadRangeUpload.RemoveCrewStaticRange(list, 1, 2);
            Assert.Equal(2, list.Count);
            Assert.Equal(kept, list[1]);
            Upload(a);
            Assert.Equal(1, Pending(a).Dirty);
            Upload(a);
            Assert.Equal(0, Pending(a).Dirty);

            // Foreign owner disables shortcut and falls back to native RemoveRange (marks whole array).
            CrewQuadRangeUpload.SetForeign("test owner");
            try
            {
                CrewQuadRangeUpload.RemoveCrewStaticRange(list, 0, 2);
                Assert.Equal(0, list.Count);
                Assert.Equal([(0, a.Size)], Spans(Pending(a), a.Size));
            }
            finally { CrewQuadRangeUpload.SetForeign(null); }

            Assert.Throws<ArgumentOutOfRangeException>(() => CrewQuadRangeUpload.RemoveCrewStaticRange(list, -1, 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => CrewQuadRangeUpload.RemoveCrewStaticRange(list, 0, 0));
            Assert.Throws<ArgumentException>(() => CrewQuadRangeUpload.RemoveCrewStaticRange(list, 0, 2));
        }
        finally { list.Dispose(); }
    }

    [Fact]
    public async Task ParallelCrewWorkersAndResizesDuringUploadsLoseZeroWrites()
    {
        const int workers = 8;
        const int slotsPerWorker = 64; // 512 total disjoint crew slots (like ShipCrewManager.UpdateCrewQuadsAsync)
        const int totalSlots = workers * slotsPerWorker;
        var a = new RangeGraphicsArray<CrewQuadStatic>(_warp.Gfx, totalSlots);
        CancellationToken token = TestContext.Current.CancellationToken;

        Task[] writers = new Task[workers];
        for (int w = 0; w < workers; w++)
        {
            int workerId = w;
            writers[w] = Task.Run(() =>
            {
                var rng = new Random(200 + workerId);
                int baseSlot = workerId * slotsPerWorker;
                for (int n = 0; n < 25_000; n++)
                {
                    int idx = baseSlot + rng.Next(slotsPerWorker);
                    a[idx] = RandomStruct<CrewQuadStatic>(rng);
                }
            }, token);
        }

        Task resizer = Task.Run(() =>
        {
            for (int k = 1; k <= 32; k++)
            {
                a.Resize(totalSlots + k * 16);
                Thread.Yield();
            }
        }, token);

        while (writers.Any(t => !t.IsCompleted) || !resizer.IsCompleted) Upload(a);
        await Task.WhenAll([.. writers, resizer]);
        Upload(a);

        Assert.Equal(Shadow(a, totalSlots), _warp.Read(a, totalSlots));
        Assert.Equal(0, Pending(a).Dirty);
        a.Dispose();
    }

    private static void RenderWrite(Lock context, TaskCompletionSource held, RangeGraphicsArray<CrewQuadStatic> array, int index, CrewQuadStatic quad)
    {
        using (context.EnterScope())
        {
            held.SetResult();
            Thread.Sleep(5);
            array[index] = quad;
        }
    }

    [Fact]
    public async Task UploadHintWhileRenderHoldsContextLockDoesNotDeadlock()
    {
        var a = new RangeGraphicsArray<CrewQuadStatic>(_warp.Gfx, 64);
        var rng = new Random(109);
        CancellationToken token = TestContext.Current.CancellationToken;
        Lock context = _warp.Gfx.ContextLock;
        for (int round = 0; round < 20; round++)
        {
            a[round] = RandomStruct<CrewQuadStatic>(rng);
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int index = 63 - round;
            CrewQuadStatic quad = RandomStruct<CrewQuadStatic>(rng);
            RangeGraphicsArray<CrewQuadStatic> target = a;
            Task render = Task.Run(() => RenderWrite(context, held, target, index, quad), token);
            await held.Task.WaitAsync(token);
            Task hint = Task.Run(target.UploadHint, token);
            await Task.WhenAll(render, hint).WaitAsync(TimeSpan.FromSeconds(10), token);
        }
        a.UploadHint();
        byte[] gpu = _warp.Read(a, 64), cpu = Shadow(a, 64);
        for (int i = 0; i < 64; i++)
            if (i < 20 || i >= 44) Assert.True(Same<CrewQuadStatic>(gpu, cpu, i), "element " + i);
        a.Dispose();
    }
}
