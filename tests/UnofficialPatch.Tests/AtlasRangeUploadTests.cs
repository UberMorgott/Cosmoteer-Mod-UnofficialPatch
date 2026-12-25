using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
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

public sealed class AtlasRangeUploadTests : IDisposable
{
    private readonly Warp _warp = new();

    public void Dispose() => _warp.Dispose();

    [Fact]
    public void KillSwitchDisablesOnlyOnZero()
    {
        Assert.False(AtlasRangeUpload.IsRequested("0"));
        Assert.True(AtlasRangeUpload.IsRequested(null));
        Assert.True(AtlasRangeUpload.IsRequested("1"));
    }

    private static (int Lo, int Hi)[] Spans(AtlasDirtyBitmap bitmap, int limit)
    {
        Span<int> lo = stackalloc int[AtlasDirtyBitmap.MaxSpans + 1];
        Span<int> hi = stackalloc int[AtlasDirtyBitmap.MaxSpans + 1];
        int count = bitmap.CollectSpans(limit, lo, hi);
        var result = new (int Lo, int Hi)[count];
        for (int i = 0; i < count; i++) result[i] = (lo[i], hi[i]);
        return result;
    }

    [Fact]
    public void BitmapCoalescesWithinMaxGapBlocksAndKeepsLargerGapsSeparate()
    {
        var b = new AtlasDirtyBitmap();
        b.Add(5, 5); // empty
        Assert.Equal(0, b.Dirty);
        Assert.Empty(Spans(b, 256));

        // Block 0 ([0,8)) and Block 5 ([40,48)): gap is 4 blocks == MaxGapBlocks -> coalesced.
        b.Add(2, 3);
        b.Add(41, 42);
        Assert.Equal([(0, 48)], Spans(b, 256));

        // Block 10 ([80,88)): gap from Block 5 is 4 blocks (blocks 6,7,8,9) -> coalesced.
        b.Add(82, 83);
        Assert.Equal([(0, 88)], Spans(b, 256));

        // Block 16 ([128,136)): gap from Block 10 is 5 blocks (11..15) > MaxGapBlocks -> separate span.
        b.Add(130, 131);
        Assert.Equal([(0, 88), (128, 136)], Spans(b, 256));

        // Clamping to limit trims the last span without exceeding limit.
        Assert.Equal([(0, 88), (128, 133)], Spans(b, 133));

        b.Clear();
        Assert.Equal(0, b.Dirty);
        Assert.Empty(Spans(b, 256));
    }

    [Fact]
    public void ScatteredDirtyQuadsEmitTightSpansWithoutBridgingThousandsOfCleanQuads()
    {
        const int totalQuads = 40_000;
        var b = new AtlasDirtyBitmap();
        // 20 scattered single-quad writes spaced 2,000 quads apart across a 40k-quad atlas.
        for (int k = 0; k < 20; k++) b.Add(k * 2000 + 3, k * 2000 + 4);

        (int Lo, int Hi)[] spans = Spans(b, totalQuads);
        Assert.Equal(20, spans.Length);
        int uploadedQuads = spans.Sum(s => s.Hi - s.Lo);
        Assert.Equal(20 * AtlasDirtyBitmap.BlockSize, uploadedQuads); // 160 quads instead of ~38,000
        for (int k = 0; k < 20; k++)
            Assert.Equal((k * 2000, k * 2000 + AtlasDirtyBitmap.BlockSize), spans[k]);
    }

    [Fact]
    public void BitmapCapMergesSmallestGapWhenExceedingMaxSpans()
    {
        const int stride = 200; // 25 blocks >> MaxGapBlocks
        const int limit = 20_000;
        var b = new AtlasDirtyBitmap();
        // Create MaxSpans + 1 separate islands; put a smaller gap between island 1 and island 2.
        b.Add(0, 1); // [0, 8)
        b.Add(stride, stride + 1); // [200, 208)
        b.Add(stride + 56, stride + 57); // [256, 264) -> gap 48 (6 blocks, > MaxGapBlocks, smallest among all gaps)
        for (int k = 3; k <= AtlasDirtyBitmap.MaxSpans; k++)
            b.Add(k * stride, k * stride + 1);

        (int Lo, int Hi)[] spans = Spans(b, limit);
        Assert.Equal(AtlasDirtyBitmap.MaxSpans, spans.Length);
        Assert.Equal((0, 8), spans[0]);
        Assert.Equal((stride, stride + 64), spans[1]); // smallest gap merged
        Assert.Equal((3 * stride, 3 * stride + 8), spans[2]);
    }

    [Fact]
    public void BitmapReplaceWithPreservesDirtyFlagAndClearsStaleWords()
    {
        var dst = new AtlasDirtyBitmap();
        var src = new AtlasDirtyBitmap();
        dst.Add(0, 8);       // word 0
        dst.Add(4096, 4104); // word 8
        src.Add(1024, 1032); // word 2
        dst.ReplaceWith(src);
        Assert.Equal(1, dst.Dirty);
        Assert.Equal([(1024, 1032)], Spans(dst, 8192));

        src.Clear();
        dst.ReplaceWith(src);
        Assert.Equal(0, dst.Dirty);
        Assert.Empty(Spans(dst, 8192));
    }

    [Fact]
    public void BitmapFuzzCoversEveryMarkWithinBoundsAndCap()
    {
        var rng = new Random(20261031);
        for (int round = 0; round < 2000; round++)
        {
            int limit = rng.Next(1, 2000);
            var b = new AtlasDirtyBitmap();
            var marked = new bool[limit];
            int min = int.MaxValue, max = int.MinValue;
            for (int m = rng.Next(1, 120); m > 0; m--)
            {
                int lo = rng.Next(0, limit), hi = Math.Min(limit, lo + rng.Next(1, 12));
                b.Add(lo, hi);
                for (int i = lo; i < hi; i++) marked[i] = true;
                min = Math.Min(min, lo);
                max = Math.Max(max, hi);
            }
            (int Lo, int Hi)[] spans = Spans(b, limit);
            Assert.InRange(spans.Length, 1, AtlasDirtyBitmap.MaxSpans);
            for (int k = 0; k < spans.Length; k++)
            {
                Assert.True(spans[k].Lo >= 0 && spans[k].Lo < spans[k].Hi && spans[k].Hi <= limit);
                if (k > 0) Assert.True(spans[k - 1].Hi < spans[k].Lo); // sorted, disjoint, non-adjacent
            }
            Assert.True(spans[0].Lo <= min);
            Assert.True(spans[^1].Hi >= max);
            for (int i = 0; i < marked.Length; i++)
                if (marked[i]) Assert.Contains(spans, s => s.Lo <= i && i < s.Hi);
        }
    }

    [Fact]
    public void TranspilersMatchPinnedIlAndReplaceOneListCall()
    {
        foreach ((MethodBase target, _) in AtlasRangeUpload.Targets)
        {
            List<CodeInstruction> code = AtlasRangeUpload.Transpiler(PatchProcessor.GetOriginalInstructions(target), target).ToList();
            Assert.Single(code, ci => ci.operand is MethodInfo { DeclaringType.Name: nameof(AtlasRangeUpload) });
        }
    }

    [Fact]
    public void NativeContractsArePinned() => AtlasRangeUpload.ValidateNative();

    [Fact]
    public void BypassedRemovalsAreForeignOwnerDependencies()
    {
        var dependencies = AtlasRangeUpload.Dependencies.Select(m => (m.Name, m.DeclaringType)).ToList();
        Assert.Contains(("RemoveAt", typeof(GraphicsList<AtlasQuad>)), dependencies);
        Assert.Contains(("RemoveRange", typeof(GraphicsList<AtlasQuad>)), dependencies);
    }

    [Fact]
    public void PatchesAreEmptyOnlyWhenKilled() =>
        Assert.Equal(AtlasRangeUpload.Requested ? AtlasRangeUpload.Targets.Length : 0, AtlasRangeUpload.Patches.Length);

    // ---- Real D3D11 device (WARP, headless) with staging readback ---------------------------------------------------

    /// <summary>D3D11GraphicsManager over a WARP device; only the members the arrays use are set.</summary>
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

    private static unsafe AtlasQuad Quad(Random rng)
    {
        AtlasQuad q = default;
        rng.NextBytes(new Span<byte>(&q, sizeof(AtlasQuad)));
        return q;
    }

    private static unsafe byte[] Shadow(GraphicsArray<AtlasQuad> array, int count) =>
        new ReadOnlySpan<byte>(array.GetUnsafeTempPointer(readOnly: true), count * sizeof(AtlasQuad)).ToArray();

    private static void Upload(GraphicsArray<AtlasQuad> array) => ((D3D11BaseGraphicsArray<AtlasQuad>)array).UpdateDirtyData();

    private static AtlasDirtyBitmap Pending(AtlasRangeArray a) => (AtlasDirtyBitmap)AccessTools.Field(typeof(AtlasRangeArray), "_dirty").GetValue(a)!;

    private static unsafe bool Same(byte[] a, byte[] b, int index) =>
        a.AsSpan(index * sizeof(AtlasQuad), sizeof(AtlasQuad)).SequenceEqual(b.AsSpan(index * sizeof(AtlasQuad), sizeof(AtlasQuad)));

    [Fact]
    public unsafe void OffsetUploadsSendOnlyMarkedSpansAndPreserveTheRest()
    {
        var rng = new Random(1);
        using var a = new AtlasRangeArray(_warp.Gfx, 128);
        for (int i = 0; i < 128; i++) a[i] = Quad(rng);
        Upload(a);
        Assert.Equal(Shadow(a, 128), _warp.Read(a, 128));
        byte[] before = _warp.Read(a, 128);
        a[5] = Quad(rng);    // block 0 [0, 8)
        a[100] = Quad(rng);  // block 12 [96, 104) -> gap 11 blocks > MaxGapBlocks
        a[101] = Quad(rng);
        a.GetUnsafeTempPointer(readOnly: true)[50] = Quad(rng); // unmarked in clean gap: must not reach the GPU
        Assert.Equal([(0, 8), (96, 104)], Spans(Pending(a), a.Size));
        Upload(a);
        Assert.Equal(0, Pending(a).Dirty);
        byte[] gpu = _warp.Read(a, 128), cpu = Shadow(a, 128);
        for (int i = 0; i < 128; i++)
            Assert.True(i == 50 ? Same(gpu, before, i) && !Same(gpu, cpu, i) : Same(gpu, cpu, i), "element " + i);
    }

    [Fact]
    public void ResizeKeepsEveryWrittenElement()
    {
        var rng = new Random(2);
        using var a = new AtlasRangeArray(_warp.Gfx, 32);
        for (int i = 0; i < 32; i++) a[i] = Quad(rng);
        Upload(a);
        a.Resize(100);
        a[90] = Quad(rng); // block 11 [88, 96); gap from [0, 32) (blocks 0..3) is 7 blocks > MaxGapBlocks
        Assert.Equal([(0, 32), (88, 96)], Spans(Pending(a), a.Size));
        Upload(a);
        byte[] gpu = _warp.Read(a, 100), cpu = Shadow(a, 100);
        for (int i = 0; i < 100; i++)
            if (i < 32 || i == 90) Assert.True(Same(gpu, cpu, i), "element " + i);
    }

    [Fact]
    public void RefWriteAfterUploadIsSentByTheNextUpload()
    {
        var rng = new Random(3);
        using var a = new AtlasRangeArray(_warp.Gfx, 8);
        for (int i = 0; i < 8; i++) a[i] = Quad(rng);
        Upload(a);
        ref AtlasQuad slot = ref a.GetRef(3);
        Upload(a); // runs between the mark and the caller's write
        Assert.Equal(1, Pending(a).Dirty); // escaped mark stays pending for one more upload
        slot = Quad(rng);
        Upload(a);
        Assert.Equal(Shadow(a, 8), _warp.Read(a, 8));
        Assert.Equal(0, Pending(a).Dirty);
    }

    [Fact]
    public void SwapRemovalSequenceMatchesNativeDynamicArray()
    {
        var rng = new Random(4);
        var native = new GraphicsList<AtlasQuad>(_warp.Gfx, 32, PerformanceMode.Dynamic);
        GraphicsList<AtlasQuad> range = AtlasRangeUpload.CreateRangeList(_warp.Gfx);
        Assert.IsType<D3D11DynamicGraphicsArray<AtlasQuad>>(native.InternalArray);
        Assert.IsType<AtlasRangeArray>(range.InternalArray);
        try
        {
            for (int op = 0; op < 4000; op++)
            {
                int roll = rng.Next(10);
                if (native.Count == 0 || roll < 5)
                {
                    AtlasQuad q = Quad(rng);
                    native.Add(q);
                    range.Add(q);
                }
                else if (roll < 8)
                {
                    int i = rng.Next(native.Count);
                    AtlasQuad q = Quad(rng);
                    native[i] = q;
                    range[i] = q;
                }
                else
                {
                    // InternalManagedAtlasQuad.Dispose/MoveIndex: move the last quad over the removed one, remove the last.
                    int i = rng.Next(native.Count), last = native.Count - 1;
                    native[i] = native[last];
                    native.RemoveAt(last);
                    range[i] = range[last];
                    AtlasRangeUpload.RemoveAt(range, last);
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
    public async Task ConcurrentWritesAndResizesDuringUploadsAreNotLost()
    {
        var a = new AtlasRangeArray(_warp.Gfx, 256);
        CancellationToken token = TestContext.Current.CancellationToken;
        Task writer = Task.Run(() =>
        {
            var rng = new Random(5);
            for (int n = 0; n < 200_000; n++) a[rng.Next(256)] = Quad(rng);
        }, token);
        Task resizer = Task.Run(() =>
        {
            for (int k = 1; k <= 40; k++) { a.Resize(256 + k * 16); Thread.Yield(); }
        }, token);
        while (!writer.IsCompleted || !resizer.IsCompleted) Upload(a);
        await Task.WhenAll(writer, resizer);
        Upload(a);
        Assert.Equal(Shadow(a, 256), _warp.Read(a, 256));
        await DisposeAfter(writer, resizer, a);
    }

    /// <summary>The workers are finished (awaited above); disposal must not race them.</summary>
    private static async Task DisposeAfter(Task writer, Task resizer, AtlasRangeArray array)
    {
        await Task.WhenAll(writer, resizer).ConfigureAwait(false);
        array.Dispose();
    }

    /// <summary>Render thread: ContextLock first (as native BeginDraw), then a write to the array a worker is uploading.</summary>
    private static void RenderWrite(Lock context, TaskCompletionSource held, AtlasRangeArray array, int index, AtlasQuad quad)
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
        var a = new AtlasRangeArray(_warp.Gfx, 64);
        var rng = new Random(7);
        CancellationToken token = TestContext.Current.CancellationToken;
        Lock context = _warp.Gfx.ContextLock;
        for (int round = 0; round < 20; round++)
        {
            a[round] = Quad(rng);
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int index = 63 - round;
            AtlasQuad quad = Quad(rng);
            AtlasRangeArray target = a;
            Task render = Task.Run(() => RenderWrite(context, held, target, index, quad), token);
            await held.Task.WaitAsync(token);
            Task hint = Task.Run(target.UploadHint, token);
            await Task.WhenAll(render, hint).WaitAsync(TimeSpan.FromSeconds(10), token);
        }
        a.UploadHint();
        byte[] gpu = _warp.Read(a, 64), cpu = Shadow(a, 64);
        for (int i = 0; i < 64; i++)
            if (i < 20 || i >= 44) Assert.True(Same(gpu, cpu, i), "element " + i);
        a.Dispose();
    }

    [Fact]
    public void LastRemovalOnlyShrinksCountAndForeignOwnerKeepsNative()
    {
        GraphicsList<AtlasQuad> list = AtlasRangeUpload.CreateRangeList(_warp.Gfx);
        var a = (AtlasRangeArray)list.InternalArray;
        try
        {
            var rng = new Random(6);
            for (int i = 0; i < 4; i++) list.Add(Quad(rng));
            Upload(a);
            AtlasRangeUpload.RemoveAt(list, 3);
            Assert.Equal(3, list.Count);
            Assert.Equal(0, Pending(a).Dirty); // nothing copied, nothing to upload
            AtlasRangeUpload.SetForeign("test owner");
            try
            {
                AtlasRangeUpload.RemoveAt(list, 2); // native: zero-length CopyTo marks the whole array
                Assert.Equal(2, list.Count);
                Assert.Equal([(0, a.Size)], Spans(Pending(a), a.Size));
            }
            finally { AtlasRangeUpload.SetForeign(null); }
            list.Clear();
            Assert.Throws<ArgumentOutOfRangeException>(() => AtlasRangeUpload.RemoveAt(list, -1));
        }
        finally { list.Dispose(); }
    }
}
