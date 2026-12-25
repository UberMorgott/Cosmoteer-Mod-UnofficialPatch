using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Cosmoteer.Ships;
using Cosmoteer.Ships.Crew;
using Cosmoteer.Ships.Rendering;
using Halfling.Collections;
using Halfling.Graphics;
using Halfling.Graphics.D3D11;
using HarmonyLib;
using SharpDX.Direct3D11;
using D3DBuffer = SharpDX.Direct3D11.Buffer;

namespace UnofficialPatch;

/// <summary>
/// Incremental D3D11 range uploads for <see cref="ShipRenderer.CrewQuadsStatic"/> (<see cref="CrewQuadStatic"/>, 432 B/quad)
/// and <see cref="ShipIndicatorRenderer"/>'s <see cref="AtlasPrimitiveManager{T1, T2}"/> lists (<see cref="AtlasQuad"/>,
/// 464 B/quad, and <see cref="IndicatorQuadDynamic"/>, 32 B/quad). <see cref="ShipRenderer.CrewQuadsDynamic"/> stays on
/// vanilla <c>WRITE_DISCARD</c> because it is rewritten densely every tick.
/// <para/>
/// <see cref="ShipCrewManager.FixedUpdate"/> writes <see cref="ShipRenderer.CrewQuadsStatic"/> concurrently from
/// <c>FastParallel</c> worker threads, so <see cref="RangeGraphicsArray{T}"/> uses a shared/exclusive state lock
/// (workers hold shared access simultaneously and mark dirty blocks lock-free via <see cref="Interlocked.Or(ref ulong, ulong)"/>;
/// <c>Resize</c>, <c>UpdateDirtyData</c>, and <c>Dispose</c> take exclusive access under strict
/// <c>ContextLock -&gt; array lock</c> order). Tail removals in <see cref="ShipRenderer.ReleaseCrewQuads"/> and
/// <see cref="AtlasPrimitiveManager{T1, T2}"/> shrink <c>_count</c> directly instead of calling native zero-length
/// <c>CopyTo</c> (which marks the whole array dirty). Render-only; zero sim effect. Off:
/// <c>UNOFFICIAL_PATCH_CREW_QUAD_UPLOAD=0</c>.
/// </summary>
internal static class CrewQuadRangeUpload
{
    internal static readonly bool Requested = IsRequested(Environment.GetEnvironmentVariable("UNOFFICIAL_PATCH_CREW_QUAD_UPLOAD"));
    internal static bool IsRequested(string? value) => value != "0";

    private static readonly Type IndicatorManagerType = typeof(AtlasPrimitiveManager<AtlasQuad, IndicatorQuadDynamic>);
    private static readonly Type IndicatorPrimitiveType = (IndicatorManagerType.GetNestedType("InternalManagedAtlasPrimitive", BindingFlags.NonPublic)
        ?? throw new MissingMemberException(IndicatorManagerType.Name, "InternalManagedAtlasPrimitive"))
        .MakeGenericType(typeof(AtlasQuad), typeof(IndicatorQuadDynamic));

    private static readonly MethodInfo EnsureListsMethod = IndicatorManagerType
        .GetMethods(BindingFlags.DeclaredOnly | BindingFlags.NonPublic | BindingFlags.Instance)
        .Single(m => m.Name == "<AddPrimitive>g___EnsureListsAreInitialised|12_0");

    /// <summary>Patch order matters: MoveIndex before Dispose, so Dispose's rebuilt body calls (not inlines) the patched MoveIndex.</summary>
    internal static readonly (MethodBase Target, string IlSha256, int ExpectedReplacements)[] Targets =
    [
        (AccessTools.Constructor(typeof(ShipRenderer), [typeof(Ship)]), "F23839B86800E144E699CE5ACFB044E06083ED3E99F7F6E04A0B3DEBC60CC033", 1),
        (AccessTools.Method(typeof(ShipRenderer), nameof(ShipRenderer.ReleaseCrewQuads)), "92F4DC2D5AEECE5D468B8B5D8B40284C062BF279109B55B62490955ECC8DEE88", 1),
        (AccessTools.Constructor(IndicatorManagerType, [typeof(PerformanceMode), typeof(Action)]), "FEF8FD1C41E142FE114ADA2471BDCA97DF95D3BD0B53B92955DAA518E77C6431", 2),
        (EnsureListsMethod, "FF7BB7E732F84618782ACE558BA61559209F87B576DB3654B8537699C4384DF9", 2),
        (AccessTools.Method(IndicatorPrimitiveType, "MoveIndex"), "595C2B5B573609E3706F86D1BB67766749B27891F0494030D120354BC5D7ED4F", 2),
        (AccessTools.Method(IndicatorPrimitiveType, "Dispose"), "E108F964FD823C80905F88118CBB079248513DDFCE31118E04B7C3F879D22AA6", 2),
    ];

    /// <summary>
    /// Foreign Harmony owners on any dependency pause new range lists and tail-removal shortcuts (existing range arrays
    /// remain valid because every write goes through their virtuals).
    /// </summary>
    internal static readonly MethodBase[] Dependencies =
    [
        .. Array.ConvertAll(Targets, t => t.Target),
        AccessTools.Method(typeof(ShipRenderer), nameof(ShipRenderer.AllocCrewQuads)),
        AccessTools.Method(typeof(ShipCrew), "UpdateQuads"),
        AccessTools.Method(IndicatorManagerType, nameof(AtlasPrimitiveManager<AtlasQuad, IndicatorQuadDynamic>.AddPrimitive)),
        AccessTools.PropertySetter(IndicatorPrimitiveType, "Data1"),
        AccessTools.PropertySetter(IndicatorPrimitiveType, "Data2"),
        AccessTools.Method(typeof(GraphicsList<CrewQuadStatic>), nameof(GraphicsList<CrewQuadStatic>.RemoveAt)),
        AccessTools.Method(typeof(GraphicsList<CrewQuadStatic>), nameof(GraphicsList<CrewQuadStatic>.RemoveRange)),
        AccessTools.Method(typeof(GraphicsList<AtlasQuad>), nameof(GraphicsList<AtlasQuad>.RemoveAt)),
        AccessTools.Method(typeof(GraphicsList<AtlasQuad>), nameof(GraphicsList<AtlasQuad>.RemoveRange)),
        AccessTools.Method(typeof(GraphicsList<IndicatorQuadDynamic>), nameof(GraphicsList<IndicatorQuadDynamic>.RemoveAt)),
        AccessTools.Method(typeof(GraphicsList<IndicatorQuadDynamic>), nameof(GraphicsList<IndicatorQuadDynamic>.RemoveRange)),
    ];

    /// <summary>Exact native WDX/HalflingCore bodies whose contracts the range array and list swap rely on.</summary>
    internal const string NativeIl = "C4FE6FEB3EB90B3A8BA50428EAFFB954827E6A688E353716F64F29DEC2FC4B84";

    internal static (MethodBase Target, Type Patch)[] Patches =>
        Requested ? Array.ConvertAll(Targets, t => (t.Target, typeof(CrewQuadRangeUpload))) : [];

    private static readonly ConstructorInfo CrewStaticListCtor = AccessTools.Constructor(typeof(GraphicsList<CrewQuadStatic>), [typeof(GraphicsManager), typeof(PerformanceMode)]);
    private static readonly ConstructorInfo IndicatorAtlasListCtor = AccessTools.Constructor(typeof(GraphicsList<AtlasQuad>), [typeof(GraphicsManager), typeof(PerformanceMode)]);
    private static readonly ConstructorInfo IndicatorDynamicListCtor = AccessTools.Constructor(typeof(GraphicsList<IndicatorQuadDynamic>), [typeof(GraphicsManager), typeof(PerformanceMode)]);

    private static readonly MethodInfo NewCrewStaticListMethod = AccessTools.Method(typeof(CrewQuadRangeUpload), nameof(NewCrewStaticList));
    private static readonly MethodInfo NewIndicatorAtlasListMethod = AccessTools.Method(typeof(CrewQuadRangeUpload), nameof(NewIndicatorAtlasList));
    private static readonly MethodInfo NewIndicatorDynamicListMethod = AccessTools.Method(typeof(CrewQuadRangeUpload), nameof(NewIndicatorDynamicList));
    private static readonly MethodInfo RemoveCrewStaticRangeMethod = AccessTools.Method(typeof(CrewQuadRangeUpload), nameof(RemoveCrewStaticRange));
    private static readonly MethodInfo RemoveIndicatorAtlasAtMethod = AccessTools.Method(typeof(CrewQuadRangeUpload), nameof(RemoveIndicatorAtlasAt));
    private static readonly MethodInfo RemoveIndicatorDynamicAtMethod = AccessTools.Method(typeof(CrewQuadRangeUpload), nameof(RemoveIndicatorDynamicAt));

    private static int _ready, _created;
    private static string? _foreign, _loggedForeign;
    private static HashSet<(Module, int)>? _dependencySet;

    internal static bool Ready => Volatile.Read(ref _ready) != 0;

    /// <summary>New lists and tail removals use the range path: ready and no foreign owner on a dependency.</summary>
    internal static bool Active => Ready && Volatile.Read(ref _foreign) == null;

    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        int idx = Array.FindIndex(Targets, t => t.Target.Module == original.Module && t.Target.MetadataToken == original.MetadataToken);
        if (idx < 0) throw new InvalidOperationException("Unknown crew/indicator range target " + original);
        (_, string pin, int expected) = Targets[idx];
        List<CodeInstruction> code = Patcher.RequireIl(instructions, pin, original.DeclaringType!.Name + "." + original.Name);
        if (!Patcher.TryDisableInlining(original, out string? error)) throw new NotSupportedException(error);

        int replaced = 0;
        foreach (CodeInstruction ci in code)
        {
            if (ci.opcode == OpCodes.Newobj)
            {
                if (Equals(ci.operand, CrewStaticListCtor))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = NewCrewStaticListMethod;
                    replaced++;
                }
                else if (Equals(ci.operand, IndicatorAtlasListCtor))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = NewIndicatorAtlasListMethod;
                    replaced++;
                }
                else if (Equals(ci.operand, IndicatorDynamicListCtor))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = NewIndicatorDynamicListMethod;
                    replaced++;
                }
            }
            else if (ci.opcode == OpCodes.Callvirt && ci.operand is MethodInfo m)
            {
                if (m.Name == "RemoveRange" &&
                    (m.DeclaringType == typeof(GraphicsList<CrewQuadStatic>) || m.DeclaringType == typeof(ListBase<CrewQuadStatic>)))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = RemoveCrewStaticRangeMethod;
                    replaced++;
                }
                else if (m.Name == "RemoveAt" &&
                    (m.DeclaringType == typeof(GraphicsList<AtlasQuad>) || m.DeclaringType == typeof(ListBase<AtlasQuad>)))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = RemoveIndicatorAtlasAtMethod;
                    replaced++;
                }
                else if (m.Name == "RemoveAt" &&
                    (m.DeclaringType == typeof(GraphicsList<IndicatorQuadDynamic>) || m.DeclaringType == typeof(ListBase<IndicatorQuadDynamic>)))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = RemoveIndicatorDynamicAtMethod;
                    replaced++;
                }
            }
        }
        if (replaced != expected)
            throw new InvalidOperationException($"{original.Name}: expected {expected} crew/indicator list call(s), found {replaced}");
        return code;
    }

    /// <summary>Throws when the game changed (rolls back every patch).</summary>
    internal static bool Initialize()
    {
        if (!Requested) return true;
        ValidateNative();
        foreach ((MethodBase target, _, _) in Targets)
        {
            Patches? patches = Harmony.GetPatchInfo(target);
            if (patches == null || !patches.Transpilers.Exists(p => p.owner == Patcher.HarmonyId && p.PatchMethod.DeclaringType == typeof(CrewQuadRangeUpload)))
                throw new InvalidOperationException("Crew/indicator range upload hook missing on " + target.DeclaringType?.Name + "." + target.Name);
        }
        _dependencySet = Dependencies.Select(m => (m.Module, m.MetadataToken)).ToHashSet();
        SetForeign(ScanForeign());
        Volatile.Write(ref _ready, 1);
        Log.Info("Crew/indicator range uploads ready");
        return true;
    }

    /// <summary>Bodies of every native member the swap depends on, plus field and abstract-member layout.</summary>
    internal static List<MethodBase> NativeDependencies()
    {
        const BindingFlags all = BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        static IEnumerable<MethodBase> Bodies(Type type) =>
            type.GetMethods(all).Cast<MethodBase>().Concat(type.GetConstructors(all)).Where(m => m.GetMethodBody() != null).OrderBy(m => m.MetadataToken);
        static MethodInfo DrawInterleaved2(Type t1, Type t2) => typeof(D3D11GraphicsManager).GetMethods(all)
            .Single(m => m.Name == "DrawInterleaved" && m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 2 && m.GetParameters().Length == 4)
            .MakeGenericMethod(t1, t2);
        static MethodInfo CreateArray(Type t) => typeof(D3D11GraphicsManager).GetMethods(all)
            .Single(m => m.Name == "CreateGraphicsArray" && m.GetParameters()[0].ParameterType == typeof(int))
            .MakeGenericMethod(t);
        return
        [
            .. Bodies(typeof(GraphicsArray<CrewQuadStatic>)),
            .. Bodies(typeof(D3D11BaseGraphicsArray<CrewQuadStatic>)),
            .. Bodies(typeof(D3D11DynamicGraphicsArray<CrewQuadStatic>)),
            .. Bodies(typeof(GraphicsList<CrewQuadStatic>)),
            .. Bodies(typeof(GraphicsArray<IndicatorQuadDynamic>)),
            .. Bodies(typeof(D3D11BaseGraphicsArray<IndicatorQuadDynamic>)),
            .. Bodies(typeof(D3D11DynamicGraphicsArray<IndicatorQuadDynamic>)),
            .. Bodies(typeof(GraphicsList<IndicatorQuadDynamic>)),
            .. Bodies(typeof(GraphicsArray<AtlasQuad>)),
            .. Bodies(typeof(D3D11BaseGraphicsArray<AtlasQuad>)),
            .. Bodies(typeof(D3D11DynamicGraphicsArray<AtlasQuad>)),
            .. Bodies(typeof(GraphicsList<AtlasQuad>)),
            DrawInterleaved2(typeof(CrewQuadStatic), typeof(CrewQuadDynamic)),
            DrawInterleaved2(typeof(AtlasQuad), typeof(IndicatorQuadDynamic)),
            CreateArray(typeof(CrewQuadStatic)),
            CreateArray(typeof(IndicatorQuadDynamic)),
            CreateArray(typeof(AtlasQuad)),
            AccessTools.Method(typeof(D3D11GraphicsManager), "AddOwnedDisposable"),
            AccessTools.Method(typeof(D3D11GraphicsManager), "RemoveOwnedDisposable"),
            AccessTools.PropertyGetter(typeof(D3D11GraphicsManager), "ContextLock"),
        ];
    }

    internal static void ValidateNative()
    {
        Patcher.RequireIl(NativeDependencies().SelectMany(m => PatchProcessor.GetOriginalInstructions(m)), NativeIl, "Crew/indicator range upload native dependencies");
        static string Abstracts(Type type) => string.Join(",", type.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Where(m => m.IsAbstract).Select(m => m.Name).Order(StringComparer.Ordinal));
        static void CheckType<T>() where T : unmanaged
        {
            if (Abstracts(typeof(GraphicsArray<T>)) != "GetRef,GetUnsafeTempPointer,Resize,get_DebugName,get_Item,get_Size,set_DebugName,set_Item" ||
                Abstracts(typeof(D3D11BaseGraphicsArray<T>)) != "UpdateDirtyData")
            {
                throw new NotSupportedException($"Graphics array abstract members changed for {typeof(T).Name}: " +
                    Abstracts(typeof(GraphicsArray<T>)) + " / " + Abstracts(typeof(D3D11BaseGraphicsArray<T>)));
            }
            string fields = string.Join(",", typeof(GraphicsList<T>).GetFields(BindingFlags.DeclaredOnly | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)
                .Select(f => f.FieldType.Name + " " + f.Name));
            if (fields != "GraphicsArray`1 _array,Int32 _count,Boolean _disposed")
                throw new NotSupportedException($"GraphicsList<{typeof(T).Name}> layout changed: " + fields);
        }
        CheckType<CrewQuadStatic>();
        CheckType<IndicatorQuadDynamic>();
        CheckType<AtlasQuad>();
    }

    internal static bool IsDependency(MethodBase method) => _dependencySet != null && _dependencySet.Contains((method.Module, method.MetadataToken));

    internal static void SetForeign(string? reason)
    {
        Volatile.Write(ref _foreign, reason);
        if (reason != null && Interlocked.Exchange(ref _loggedForeign, reason) == null)
            Log.Info("Crew/indicator range uploads paused (native lists and removals): " + reason);
    }

    private static string? ScanForeign()
    {
        foreach (MethodBase method in Dependencies)
        {
            Patches? patches = Harmony.GetPatchInfo(method);
            if (patches == null) continue;
            foreach (string owner in patches.Owners)
                if (owner != Patcher.HarmonyId) return "foreign Harmony owner " + owner + " on " + method.DeclaringType?.Name + "." + method.Name;
        }
        return null;
    }

    internal static void Disable() => Volatile.Write(ref _ready, 0);

    internal static GraphicsList<CrewQuadStatic> NewCrewStaticList(GraphicsManager gfx, PerformanceMode perfMode) => NewList<CrewQuadStatic>(gfx, perfMode);
    internal static GraphicsList<AtlasQuad> NewIndicatorAtlasList(GraphicsManager gfx, PerformanceMode perfMode) => NewList<AtlasQuad>(gfx, perfMode);
    internal static GraphicsList<IndicatorQuadDynamic> NewIndicatorDynamicList(GraphicsManager gfx, PerformanceMode perfMode) => NewList<IndicatorQuadDynamic>(gfx, perfMode);

    private static GraphicsList<T> NewList<T>(GraphicsManager gfx, PerformanceMode perfMode) where T : unmanaged
    {
        if (perfMode != PerformanceMode.Dynamic || gfx is not D3D11GraphicsManager device || !Active)
            return new GraphicsList<T>(gfx, perfMode);
        GraphicsList<T> list = CreateRangeList<T>(device);
        if (Interlocked.Exchange(ref _created, 1) == 0) Log.Info("Crew/indicator range uploads active");
        return list;
    }

    internal static GraphicsList<T> CreateRangeList<T>(D3D11GraphicsManager device) where T : unmanaged
    {
        // Zero capacity: the native placeholder owns no buffer or memory; swap in ours before anything can use it.
        var list = new GraphicsList<T>(device, 0, PerformanceMode.Dynamic);
        GraphicsArray<T> placeholder = list._array;
        Unsafe.AsRef(in list._array) = new RangeGraphicsArray<T>(device, 32);
        placeholder.Dispose();
        return list;
    }

    /// <summary>Replaces <c>CrewQuadsStatic.RemoveRange(num, 2)</c> in <see cref="ShipRenderer.ReleaseCrewQuads"/>.</summary>
    internal static void RemoveCrewStaticRange(GraphicsList<CrewQuadStatic> list, int index, int count)
    {
        // Native: zero-length CopyTo (marks the whole array dirty), then _count -= count. Bytes past Count are never drawn.
        if (index >= 0 && count > 0 && count <= list._count && index == list._count - count &&
            list._array is RangeGraphicsArray<CrewQuadStatic> && Volatile.Read(ref _foreign) == null)
        {
            list._count = index;
        }
        else
        {
            list.RemoveRange(index, count);
        }
    }

    internal static void RemoveIndicatorAtlasAt(GraphicsList<AtlasQuad> list, int index) => RemoveTailAt(list, index);
    internal static void RemoveIndicatorDynamicAt(GraphicsList<IndicatorQuadDynamic> list, int index) => RemoveTailAt(list, index);

    internal static void RemoveTailAt<T>(GraphicsList<T> list, int index) where T : unmanaged
    {
        if (index >= 0 && index == list._count - 1 && list._array is RangeGraphicsArray<T> && Volatile.Read(ref _foreign) == null)
            list._count = index;
        else
            list.RemoveAt(index);
    }
}

/// <summary>
/// Dirty-block bitmap (<see cref="BlockSize"/>-element blocks) supporting lock-free concurrent marking via
/// <see cref="Interlocked.Or(ref ulong, ulong)"/> while shared workers run, and exclusive span collection / clearing /
/// resizing during GPU uploads or buffer reallocation.
/// </summary>
internal sealed class AtomicDirtyBitmap
{
    internal const int BlockShift = 3;
    internal const int BlockSize = 1 << BlockShift; // 8 elements (3,456 B CrewQuadStatic; 3,712 B AtlasQuad; 256 B IndicatorQuadDynamic)
    internal const int MaxGapBlocks = 4; // coalesce clean gaps <= 32 elements
    internal const int MaxSpans = 64;

    private ulong[] _words = [];
    internal int Dirty; // 0 = clean, 1 = dirty; fast-checked with Volatile.Read

    /// <summary>Exclusive-only capacity ensure (must cover all valid indices before concurrent <see cref="AddAtomic"/> calls).</summary>
    internal void EnsureCapacity(int elementCount)
    {
        if (elementCount <= 0) return;
        int blocks = (elementCount + BlockSize - 1) >> BlockShift;
        int words = (blocks + 63) >> 6;
        if (_words.Length < words) Array.Resize(ref _words, words);
    }

    /// <summary>Exclusive-only clear.</summary>
    internal void Clear()
    {
        if (Dirty == 0) return;
        Array.Clear(_words);
        Volatile.Write(ref Dirty, 0);
    }

    /// <summary>Exclusive-only add (grows backing array if needed).</summary>
    internal void Add(int lo, int hi)
    {
        if (lo >= hi) return;
        if (lo < 0) lo = 0;
        int firstBlock = lo >> BlockShift;
        int lastBlock = (hi - 1) >> BlockShift;
        int firstWord = firstBlock >> 6;
        int lastWord = lastBlock >> 6;
        if (lastWord >= _words.Length) Array.Resize(ref _words, lastWord + 1);
        if (firstWord == lastWord)
        {
            ulong mask = (~0UL << (firstBlock & 63)) & (~0UL >> (63 - (lastBlock & 63)));
            _words[firstWord] |= mask;
        }
        else
        {
            _words[firstWord] |= ~0UL << (firstBlock & 63);
            for (int w = firstWord + 1; w < lastWord; w++) _words[w] = ~0UL;
            _words[lastWord] |= ~0UL >> (63 - (lastBlock & 63));
        }
        Volatile.Write(ref Dirty, 1);
    }

    /// <summary>
    /// Lock-free atomic mark safe for concurrent worker threads holding shared access.
    /// Caller must have ensured capacity &gt;= <paramref name="hi"/> under exclusive access beforehand.
    /// </summary>
    internal void AddAtomic(int lo, int hi)
    {
        if (lo >= hi) return;
        if (lo < 0) lo = 0;
        int firstBlock = lo >> BlockShift;
        int lastBlock = (hi - 1) >> BlockShift;
        int firstWord = firstBlock >> 6;
        int lastWord = lastBlock >> 6;
        ulong[] words = _words;
        if (firstWord == lastWord)
        {
            ulong mask = (~0UL << (firstBlock & 63)) & (~0UL >> (63 - (lastBlock & 63)));
            if ((Volatile.Read(ref words[firstWord]) & mask) != mask)
                Interlocked.Or(ref words[firstWord], mask);
        }
        else
        {
            ulong firstMask = ~0UL << (firstBlock & 63);
            if ((Volatile.Read(ref words[firstWord]) & firstMask) != firstMask)
                Interlocked.Or(ref words[firstWord], firstMask);
            for (int w = firstWord + 1; w < lastWord; w++)
            {
                if (Volatile.Read(ref words[w]) != ~0UL)
                    Interlocked.Or(ref words[w], ~0UL);
            }
            ulong lastMask = ~0UL >> (63 - (lastBlock & 63));
            if ((Volatile.Read(ref words[lastWord]) & lastMask) != lastMask)
                Interlocked.Or(ref words[lastWord], lastMask);
        }
        if (Volatile.Read(ref Dirty) == 0) Volatile.Write(ref Dirty, 1);
    }

    /// <summary>Exclusive-only replacement without dropping <see cref="Dirty"/> to 0 when <paramref name="other"/> is dirty.</summary>
    internal void ReplaceWith(AtomicDirtyBitmap other)
    {
        if (other.Dirty == 0)
        {
            Clear();
            return;
        }
        int len = other._words.Length;
        if (_words.Length < len) Array.Resize(ref _words, len);
        Array.Copy(other._words, _words, len);
        if (_words.Length > len) Array.Clear(_words, len, _words.Length - len);
        Volatile.Write(ref Dirty, 1);
    }

    /// <summary>
    /// Exclusive-only span collector: emits sorted, disjoint half-open element spans clamped to <paramref name="limit"/>
    /// into <paramref name="lo"/> and <paramref name="hi"/> (length &gt;= <c>MaxSpans + 1</c>).
    /// </summary>
    internal int CollectSpans(int limit, Span<int> lo, Span<int> hi)
    {
        if (Dirty == 0 || limit <= 0 || _words.Length == 0) return 0;
        int maxBlock = (limit - 1) >> BlockShift;
        int limitWord = maxBlock >> 6;
        int maxWord = Math.Min(_words.Length - 1, limitWord);

        int count = 0, curLo = -1, curHi = -1;
        for (int w = 0; w <= maxWord; w++)
        {
            ulong word = _words[w];
            if (word == 0) continue;
            if (w == limitWord)
            {
                word &= ~0UL >> (63 - (maxBlock & 63));
                if (word == 0) break;
            }
            int wordBase = w << 6;
            while (word != 0)
            {
                int bit = BitOperations.TrailingZeroCount(word);
                int runLen = BitOperations.TrailingZeroCount(~(word >> bit));
                int nextBit = bit + runLen;
                word = nextBit < 64 ? word & (~0UL << nextBit) : 0UL;

                int bLo = wordBase + bit;
                int bHi = bLo + runLen;
                if (curLo < 0)
                {
                    curLo = bLo;
                    curHi = bHi;
                }
                else if (bLo - curHi <= MaxGapBlocks)
                {
                    curHi = bHi;
                }
                else
                {
                    Emit(curLo << BlockShift, (int)Math.Min((long)curHi << BlockShift, limit), lo, hi, ref count);
                    curLo = bLo;
                    curHi = bHi;
                }
            }
        }
        if (curLo >= 0) Emit(curLo << BlockShift, (int)Math.Min((long)curHi << BlockShift, limit), lo, hi, ref count);
        return count;
    }

    private static void Emit(int elemLo, int elemHi, Span<int> lo, Span<int> hi, ref int count)
    {
        if (elemLo >= elemHi) return;
        lo[count] = elemLo;
        hi[count] = elemHi;
        count++;
        if (count > MaxSpans)
        {
            int best = 0;
            int bestGap = lo[1] - hi[0];
            for (int k = 1; k < count - 1; k++)
            {
                int gap = lo[k + 1] - hi[k];
                if (gap < bestGap)
                {
                    best = k;
                    bestGap = gap;
                }
            }
            hi[best] = hi[best + 1];
            for (int k = best + 1; k < count - 1; k++)
            {
                lo[k] = lo[k + 1];
                hi[k] = hi[k + 1];
            }
            count--;
        }
    }
}

/// <summary>
/// Generic D3D11 DEFAULT-buffer graphics array with lock-free concurrent worker marking and coalesced
/// <c>UpdateSubresource</c> uploads.
/// <para/>
/// Synchronization:
/// - Element reads/writes (<c>this[i]</c>, <c>GetRef</c>, <c>GetUnsafeTempPointer</c>) acquire shared access so parallel
///   <c>FastParallel</c> crew-quad workers write disjoint slots concurrently and mark dirty blocks lock-free via
///   <see cref="AtomicDirtyBitmap.AddAtomic"/>.
/// - Structural/GPU operations (<c>Resize</c>, <c>UpdateDirtyData</c>, <c>Dispose</c>) acquire exclusive access so shadow
///   memory, D3D11 buffers, and bitmaps never race a worker write or tear a multi-hundred-byte struct.
/// - Lock order everywhere: <c>ContextLock</c> before the array lock; array-lock holders never take <c>ContextLock</c>.
/// - Escaped refs/pointers mark both <c>_dirty</c> and <c>_escaped</c> so writes following an interleaved upload still
///   reach the GPU on the next upload. On upload error, <c>_dirty</c> is preserved for retry.
/// </summary>
internal sealed unsafe class RangeGraphicsArray<T> : D3D11BaseGraphicsArray<T> where T : unmanaged
{
    private const int Exclusive = -1;
    private const int WriterWaitingBit = 0x4000_0000;

    private readonly D3D11GraphicsManager _gfx;
    private readonly AtomicDirtyBitmap _dirty = new(), _escaped = new();
    private T* _data;
    private int _size, _extent, _rw; // _extent: elements ever marked (<= _size); _rw: 0=free, >0=shared, -1=exclusive
    private bool _disposed;
    private WeakReference<IDisposable>? _wr;

    internal RangeGraphicsArray(D3D11GraphicsManager gfx, int size) : base(PerformanceMode.Dynamic)
    {
        _gfx = gfx;
        _gfx.AddOwnedDisposable(this, out _wr);
        EnterExclusive();
        try { ResizeImpl(size, keepData: false); }
        finally { ExitExclusive(); }
    }

#pragma warning disable MA0055 // native arrays free their CPU shadow and ownership entry the same way
    ~RangeGraphicsArray() => Dispose(false);
#pragma warning restore MA0055

    public override T this[int i]
    {
        get
        {
            EnterShared();
            try
            {
                Check(i);
                return _data[i];
            }
            finally { ExitShared(); }
        }
        set
        {
            EnterShared();
            try
            {
                Check(i);
                _data[i] = value;
                MarkConcurrent(i, i + 1);
            }
            finally { ExitShared(); }
        }
    }

    public override int Size => Volatile.Read(ref _size);

    public override ref T GetRef(int index, bool readOnly = false)
    {
        EnterShared();
        try
        {
            Check(index);
            if (!readOnly) MarkEscapedConcurrent(index, index + 1);
            return ref _data[index];
        }
        finally { ExitShared(); }
    }

    public override T* GetUnsafeTempPointer(bool readOnly)
    {
        EnterShared();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!readOnly) MarkEscapedConcurrent(0, _size);
            return _data;
        }
        finally { ExitShared(); }
    }

    public override void Resize(int size, bool keepData = true)
    {
        EnterExclusive();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentOutOfRangeException.ThrowIfNegative(size);
            ResizeImpl(size, keepData);
        }
        finally { ExitExclusive(); }
    }

    public override void UploadHint()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        UpdateDirtyData();
    }

    public override void UpdateDirtyData()
    {
        if (Volatile.Read(ref _dirty.Dirty) == 0) return;
        // Lock order: ContextLock, then array exclusive lock (native BeginDraw/Draw hold ContextLock first;
        // no array-lock holder ever waits for ContextLock). ContextLock is reentrant for the render thread.
        using (_gfx.ContextLock.EnterScope())
        {
            EnterExclusive();
            try
            {
                if (_disposed || _dirty.Dirty == 0) return;
                if (_size > 0 && _vertices != null)
                {
                    Span<int> lo = stackalloc int[AtomicDirtyBitmap.MaxSpans + 1];
                    Span<int> hi = stackalloc int[AtomicDirtyBitmap.MaxSpans + 1];
                    int count = _dirty.CollectSpans(_size, lo, hi);
                    for (int k = 0; k < count; k++)
                    {
                        var box = new ResourceRegion(lo[k] * sizeof(T), 0, 0, hi[k] * sizeof(T), 1, 1);
                        _gfx.Context.UpdateSubresource(_vertices, 0, box, (IntPtr)(_data + lo[k]), 0, 0);
                    }
                }
                // Only after every copy succeeded; escaped marks get one more upload (their write may follow this one).
                _dirty.ReplaceWith(_escaped);
                _escaped.Clear();
            }
            finally { ExitExclusive(); }
        }
    }

#pragma warning disable CA1816 // native Dispose(bool) pattern: GraphicsArray.Dispose() is non-virtual
    public override void Dispose(bool disposing) // protected at run time (publicized reference)
    {
        EnterExclusive();
        try
        {
            if (!_disposed)
            {
                if (disposing)
                {
                    GC.SuppressFinalize(this);
                    _vertices?.Dispose();
                }
                if (_data != null)
                {
                    NativeMemory.AlignedFree(_data);
                    _data = null;
                }
                _gfx.RemoveOwnedDisposable(ref _wr);
                Volatile.Write(ref _disposed, true);
            }
        }
        finally { ExitExclusive(); }
        base.Dispose(disposing);
    }
#pragma warning restore CA1816

    private void Check(int index)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (index < 0 || index >= _size) throw new ArgumentOutOfRangeException(nameof(index));
    }

    // Callers hold shared access; capacity is guaranteed >= _size from ResizeImpl.
    private void MarkConcurrent(int lo, int hi)
    {
        _dirty.AddAtomic(lo, hi);
        MarkExtent(hi);
    }

    private void MarkEscapedConcurrent(int lo, int hi)
    {
        _dirty.AddAtomic(lo, hi);
        _escaped.AddAtomic(lo, hi);
        MarkExtent(hi);
    }

    private void MarkExtent(int hi)
    {
        int cur = Volatile.Read(ref _extent);
        while (hi > cur)
        {
            int prev = Interlocked.CompareExchange(ref _extent, hi, cur);
            if (prev == cur) return;
            cur = prev;
        }
    }

    private void EnterShared()
    {
        int s = Volatile.Read(ref _rw);
        if ((uint)s < WriterWaitingBit - 1 && Interlocked.CompareExchange(ref _rw, s + 1, s) == s) return;
        EnterSharedSlow();
    }

    private void EnterSharedSlow()
    {
        var spin = new SpinWait();
        while (true)
        {
            int s = Volatile.Read(ref _rw);
            if ((uint)s < WriterWaitingBit - 1 && Interlocked.CompareExchange(ref _rw, s + 1, s) == s) return;
            spin.SpinOnce();
        }
    }

    private void ExitShared() => Interlocked.Decrement(ref _rw);

    private void EnterExclusive()
    {
        if (Interlocked.CompareExchange(ref _rw, Exclusive, 0) == 0) return;
        EnterExclusiveSlow();
    }

    private void EnterExclusiveSlow()
    {
        var spin = new SpinWait();
        while (true)
        {
            int s = Volatile.Read(ref _rw);
            if (s == 0 || s == WriterWaitingBit)
            {
                if (Interlocked.CompareExchange(ref _rw, Exclusive, s) == s) return;
            }
            else if (s > 0 && (s & WriterWaitingBit) == 0)
            {
                Interlocked.CompareExchange(ref _rw, s | WriterWaitingBit, s);
            }
            spin.SpinOnce();
        }
    }

    private void ExitExclusive() => Volatile.Write(ref _rw, 0);

    /// <summary>Native ResizeImpl with a DEFAULT buffer; kept data (every element ever marked) uploads at the next draw. Exclusive lock held.</summary>
    private void ResizeImpl(int size, bool keepData)
    {
        int byteSize = size > 0 ? checked(size * sizeof(T)) : 0;
        _vertices?.Dispose();
        _vertices = null;
        if (size > 0)
        {
            nuint bytes = (nuint)byteSize;
            if (keepData) _data = (T*)NativeMemory.AlignedRealloc(_data, bytes, 16u);
            else
            {
                NativeMemory.AlignedFree(_data);
                _data = (T*)NativeMemory.AlignedAlloc(bytes, 16u);
            }
            var description = new BufferDescription
            {
                BindFlags = BindFlags.VertexBuffer,
                CpuAccessFlags = CpuAccessFlags.None,
                OptionFlags = ResourceOptionFlags.None,
                SizeInBytes = byteSize,
                StructureByteStride = 0,
                Usage = ResourceUsage.Default,
            };
            _vertices = new D3DBuffer(_gfx.Device, description);
        }
        else
        {
            NativeMemory.AlignedFree(_data);
            _data = null;
        }
        _size = size;
        _extent = keepData ? Math.Min(_extent, size) : 0;
        _dirty.Clear();
        _escaped.Clear();
        _dirty.EnsureCapacity(size);
        _escaped.EnsureCapacity(size);
        _dirty.Add(0, _extent);
    }
}
