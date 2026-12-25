using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Cosmoteer.Ships;
using Cosmoteer.Ships.Networks;
using Cosmoteer.Ships.Networks.Queries;
using Cosmoteer.Ships.Parts;
using HarmonyLib;

namespace UnofficialPatch;

/// <summary>
/// Every resource pull/push and every subnetwork change calls <c>SubnetworkQueryCache.IterateAllResults()</c>, a
/// <c>yield return</c> iterator that allocates a state-machine object on every call (including when all five query
/// dictionaries are null or empty; ~42 MB over 40 s in combat).
/// <para/>
/// All seven callers on <c>SubnetworkQueryCache&lt;Part, PartComponent&gt;</c> (shared canonical code covering
/// <c>&lt;BlueprintPart, BlueprintPartComponent&gt;</c> too, kept alive across tier-up by <see cref="SharedGenericRetarget"/>)
/// now walk the five nullable dictionaries' <c>.Values</c> struct enumerators directly in the exact vanilla order
/// (<c>_resourceSourceQueries</c>, <c>_resourceSinkQueries</c>, <c>_valueQueries</c>, <c>_toggleQueries</c>,
/// <c>_triggerQueries</c>) and with exact vanilla field-read timing (each field is read only after the previous
/// dictionary's callbacks finish). Every listener callback (including <c>OnCacheResourceOperationStarted</c>) still runs
/// through <see cref="BaseSubnetworkQueryResult{TPart, TComponent, TDataSource, TData, TComponentDataSource}"/> without
/// <c>ISubnetworkChangeListener&lt;Part, PartComponent&gt;</c> interface dispatch, so blueprint caches sharing the code
/// never hit a type mismatch. Off: <c>UNOFFICIAL_PATCH_SUBNETWORK_QUERY_ITER=0</c>.
/// </summary>
internal static class SubnetworkQueryIter
{
    internal static readonly bool Requested = IsRequested(Environment.GetEnvironmentVariable("UNOFFICIAL_PATCH_SUBNETWORK_QUERY_ITER"));
    internal static bool IsRequested(string? value) => value != "0";

    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    private const string IterateAllResultsSha = "F3653491EB60E25BB9429204C1FF47E611BB74BB1ADAC58B72B25D2E15F2D2B5";
    private const string IterateMoveNextSha = "405D7559F5EDF4918AEC4160BBF7406451731B3D03096A195F85503E52478A24";

    internal readonly record struct Spec(MethodInfo Target, string IlSha256, string HelperName, int ArgCount);

    internal static readonly Spec[] Targets =
    [
        MakeSpec(nameof(SubnetworkQueryCache<Part, PartComponent>.OnResourceOperationStart), "DADF95FFADA68AF4FAF9E632E507AB7361045E6859F526C9ACD75A418ED266D5", nameof(RunOnResourceOperationStart), 0),
        MakeSpec(nameof(SubnetworkQueryCache<Part, PartComponent>.OnResourceOperationEnd), "9E7D6AC474F934FC1FFB70704C0AC033E47340DFFCDE7F5E5E3B67D53261B6BA", nameof(RunOnResourceOperationEnd), 0),
        MakeSpec(nameof(SubnetworkQueryCache<Part, PartComponent>.OnSubnetworkRebuild), "B2CD620C79FFD3C501F542D094F0DBDFD7190525147136C087007E1D54BA739C", nameof(RunOnSubnetworkRebuild), 0),
        MakeSpec(nameof(SubnetworkQueryCache<Part, PartComponent>.OnSubnetworkUpdated), "1E3DE77928709B9DEA5AD5F7E2CCA20EB0AA9EBC865FACD26CC76F7916782073", nameof(RunOnSubnetworkUpdated), 3),
        MakeSpec(nameof(SubnetworkQueryCache<Part, PartComponent>.OnSubnetworkNodeRemoved), "FBDE0E38E2F0CC396EF688A796F4FF48EC70E8502652730BFAAB8953269055B0", nameof(RunOnSubnetworkNodeRemoved), 1),
        MakeSpec(nameof(SubnetworkQueryCache<Part, PartComponent>.OnAccessibleSubnetworkAdded), "F78B76FF1089C8BEDB0633780E2F6F37DDE11EC0A3C40C4F53F8C1B5167C2C26", nameof(RunOnAccessibleSubnetworkAdded), 1),
        MakeSpec(nameof(SubnetworkQueryCache<Part, PartComponent>.OnAccessibleSubnetworkRemoved), "31F841F2397F75436041FE5C2623CE9E5A42CB41ED56F8FC65A25047CA69575A", nameof(RunOnAccessibleSubnetworkRemoved), 1),
    ];

    internal static (MethodBase Target, Type Patch)[] Patches => Requested
        ? Targets.Select(t => ((MethodBase)t.Target, typeof(SubnetworkQueryIter))).ToArray()
        : [];

    private static Spec MakeSpec(string name, string sha256, string helperName, int argCount)
    {
        MethodInfo target = typeof(SubnetworkQueryCache<Part, PartComponent>).GetMethod(name, All)
            ?? throw new MissingMethodException(nameof(SubnetworkQueryCache<Part, PartComponent>), name);
        return new Spec(target, sha256, helperName, argCount);
    }

    /// <summary>Replaces each caller's body with a direct call to its zero-allocation helper.</summary>
    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        Spec spec = Targets.Single(t => t.Target.Name == original.Name);
        _ = Patcher.RequireIl(instructions, spec.IlSha256, "SubnetworkQueryCache." + spec.Target.Name);
        PinIterateAllResults();
        Type[] args = original.DeclaringType!.GetGenericArguments();
        MethodInfo helper = typeof(SubnetworkQueryIter).GetMethod(spec.HelperName, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!
            .MakeGenericMethod(args);
        var code = new List<CodeInstruction>(spec.ArgCount + 3) { new(OpCodes.Ldarg_0) };
        for (int i = 1; i <= spec.ArgCount; i++)
        {
            code.Add(i switch
            {
                1 => new CodeInstruction(OpCodes.Ldarg_1),
                2 => new CodeInstruction(OpCodes.Ldarg_2),
                3 => new CodeInstruction(OpCodes.Ldarg_3),
                _ => new CodeInstruction(OpCodes.Ldarg_S, (byte)i),
            });
        }
        code.Add(new CodeInstruction(OpCodes.Call, helper));
        code.Add(new CodeInstruction(OpCodes.Ret));
        return code;
    }

    private static void PinIterateAllResults()
    {
        MethodInfo iterate = typeof(SubnetworkQueryCache<Part, PartComponent>).GetMethod("IterateAllResults", All)
            ?? throw new MissingMethodException(nameof(SubnetworkQueryCache<Part, PartComponent>), "IterateAllResults");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(iterate), IterateAllResultsSha, "SubnetworkQueryCache.IterateAllResults");
        Type stateMachineDef = typeof(SubnetworkQueryCache<,>).GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)
            .Single(t => t.Name.StartsWith("<IterateAllResults>d__", StringComparison.Ordinal));
        MethodInfo moveNext = stateMachineDef.MakeGenericType(typeof(Part), typeof(PartComponent)).GetMethod("MoveNext", All)
            ?? throw new MissingMethodException(stateMachineDef.Name, "MoveNext");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(moveNext), IterateMoveNextSha, "SubnetworkQueryCache.<IterateAllResults>.MoveNext");
    }

    internal static void RunOnResourceOperationStart<TPart, TComponent>(SubnetworkQueryCache<TPart, TComponent> cache)
        where TPart : CommonBasePart
        where TComponent : class, IPartComponent<TPart>
    {
        cache.ResourceOperationOngoing = true;
        ForEachResult(cache, new StartVisitor<TPart, TComponent>(cache));
    }

    internal static void RunOnResourceOperationEnd<TPart, TComponent>(SubnetworkQueryCache<TPart, TComponent> cache)
        where TPart : CommonBasePart
        where TComponent : class, IPartComponent<TPart>
    {
        cache.ResourceOperationOngoing = false;
        ForEachResult(cache, new EndVisitor<TPart, TComponent>(cache));
    }

    internal static void RunOnSubnetworkRebuild<TPart, TComponent>(SubnetworkQueryCache<TPart, TComponent> cache)
        where TPart : CommonBasePart
        where TComponent : class, IPartComponent<TPart>
    {
        ForEachResult(cache, new RebuildVisitor<TPart, TComponent>(cache.Subnetwork));
    }

    internal static void RunOnSubnetworkUpdated<TPart, TComponent>(
        SubnetworkQueryCache<TPart, TComponent> cache,
        IList<ComponentNode<TPart, TComponent>>? addedNodes,
        IList<ComponentNode<TPart, TComponent>>? removedNodes,
        IDictionary<PartSubnetwork<TPart, TComponent>, bool> subnetAccessChanges)
        where TPart : CommonBasePart
        where TComponent : class, IPartComponent<TPart>
    {
        ForEachResult(cache, new UpdateVisitor<TPart, TComponent>(cache.Subnetwork, addedNodes, removedNodes, subnetAccessChanges));
    }

    internal static void RunOnSubnetworkNodeRemoved<TPart, TComponent>(
        SubnetworkQueryCache<TPart, TComponent> cache,
        ComponentNode<TPart, TComponent> removedNode)
        where TPart : CommonBasePart
        where TComponent : class, IPartComponent<TPart>
    {
        ForEachResult(cache, new NodeRemovedVisitor<TPart, TComponent>(cache.Subnetwork, removedNode));
    }

    internal static void RunOnAccessibleSubnetworkAdded<TPart, TComponent>(
        SubnetworkQueryCache<TPart, TComponent> cache,
        PartSubnetwork<TPart, TComponent> accessibleSubnet)
        where TPart : CommonBasePart
        where TComponent : class, IPartComponent<TPart>
    {
        ForEachResult(cache, new SubnetAddedVisitor<TPart, TComponent>(cache.Subnetwork, accessibleSubnet));
    }

    internal static void RunOnAccessibleSubnetworkRemoved<TPart, TComponent>(
        SubnetworkQueryCache<TPart, TComponent> cache,
        PartSubnetwork<TPart, TComponent> accessibleSubnet)
        where TPart : CommonBasePart
        where TComponent : class, IPartComponent<TPart>
    {
        ForEachResult(cache, new SubnetRemovedVisitor<TPart, TComponent>(cache.Subnetwork, accessibleSubnet));
    }

    /// <summary>
    /// Exact vanilla <c>IterateAllResults()</c> order and lazy field-read timing: each dictionary field is read only
    /// after the previous dictionary's loop finishes, using <c>Dictionary&lt;,&gt;.ValueCollection</c>'s struct enumerator.
    /// </summary>
    private static void ForEachResult<TPart, TComponent, TVisitor>(SubnetworkQueryCache<TPart, TComponent> cache, TVisitor visitor)
        where TPart : CommonBasePart
        where TComponent : class, IPartComponent<TPart>
        where TVisitor : struct, IResultVisitor<TPart, TComponent>
    {
        if (cache._resourceSourceQueries is { } sources)
        {
            foreach (SubnetworkResourceSourceQueryResult<TPart, TComponent> item in sources.Values)
                visitor.Visit(item);
        }
        if (cache._resourceSinkQueries is { } sinks)
        {
            foreach (SubnetworkResourceSinkQueryResult<TPart, TComponent> item in sinks.Values)
                visitor.Visit(item);
        }
        if (cache._valueQueries is { } values)
        {
            foreach (SubnetworkValueQueryResult<TPart, TComponent> item in values.Values)
                visitor.Visit(item);
        }
        if (cache._toggleQueries is { } toggles)
        {
            foreach (SubnetworkToggleQueryResult<TPart, TComponent> item in toggles.Values)
                visitor.Visit(item);
        }
        if (cache._triggerQueries is { } triggers)
        {
            foreach (SubnetworkTriggerQueryResult<TPart, TComponent> item in triggers.Values)
                visitor.Visit(item);
        }
    }

    private interface IResultVisitor<TPart, TComponent>
        where TPart : CommonBasePart
        where TComponent : class, IPartComponent<TPart>
    {
        void Visit<TDataSource, TData, TComponentDataSource>(BaseSubnetworkQueryResult<TPart, TComponent, TDataSource, TData, TComponentDataSource> item)
            where TDataSource : notnull
            where TData : struct, ISubnetworkQueryDataEntry<TDataSource>
            where TComponentDataSource : TDataSource;
    }

    private readonly struct StartVisitor<TPart, TComponent>(SubnetworkQueryCache<TPart, TComponent> cache) : IResultVisitor<TPart, TComponent>
        where TPart : CommonBasePart
        where TComponent : class, IPartComponent<TPart>
    {
        public void Visit<TDataSource, TData, TComponentDataSource>(BaseSubnetworkQueryResult<TPart, TComponent, TDataSource, TData, TComponentDataSource> item)
            where TDataSource : notnull
            where TData : struct, ISubnetworkQueryDataEntry<TDataSource>
            where TComponentDataSource : TDataSource =>
            item.OnCacheResourceOperationStarted(cache);
    }

    private readonly struct EndVisitor<TPart, TComponent>(SubnetworkQueryCache<TPart, TComponent> cache) : IResultVisitor<TPart, TComponent>
        where TPart : CommonBasePart
        where TComponent : class, IPartComponent<TPart>
    {
        public void Visit<TDataSource, TData, TComponentDataSource>(BaseSubnetworkQueryResult<TPart, TComponent, TDataSource, TData, TComponentDataSource> item)
            where TDataSource : notnull
            where TData : struct, ISubnetworkQueryDataEntry<TDataSource>
            where TComponentDataSource : TDataSource =>
            item.OnCacheResourceOperationEnded(cache);
    }

    private readonly struct RebuildVisitor<TPart, TComponent>(PartSubnetwork<TPart, TComponent> subnet) : IResultVisitor<TPart, TComponent>
        where TPart : CommonBasePart
        where TComponent : class, IPartComponent<TPart>
    {
        public void Visit<TDataSource, TData, TComponentDataSource>(BaseSubnetworkQueryResult<TPart, TComponent, TDataSource, TData, TComponentDataSource> item)
            where TDataSource : notnull
            where TData : struct, ISubnetworkQueryDataEntry<TDataSource>
            where TComponentDataSource : TDataSource =>
            item.Rebuild(subnet);
    }

    private readonly struct UpdateVisitor<TPart, TComponent>(
        PartSubnetwork<TPart, TComponent> subnet,
        IList<ComponentNode<TPart, TComponent>>? addedNodes,
        IList<ComponentNode<TPart, TComponent>>? removedNodes,
        IDictionary<PartSubnetwork<TPart, TComponent>, bool> subnetAccessChanges) : IResultVisitor<TPart, TComponent>
        where TPart : CommonBasePart
        where TComponent : class, IPartComponent<TPart>
    {
        public void Visit<TDataSource, TData, TComponentDataSource>(BaseSubnetworkQueryResult<TPart, TComponent, TDataSource, TData, TComponentDataSource> item)
            where TDataSource : notnull
            where TData : struct, ISubnetworkQueryDataEntry<TDataSource>
            where TComponentDataSource : TDataSource
        {
            if (item.DataCount == 0) item.Rebuild(subnet);
            else item.Update(addedNodes, removedNodes, subnetAccessChanges);
        }
    }

    private readonly struct NodeRemovedVisitor<TPart, TComponent>(
        PartSubnetwork<TPart, TComponent> subnet,
        ComponentNode<TPart, TComponent> removedNode) : IResultVisitor<TPart, TComponent>
        where TPart : CommonBasePart
        where TComponent : class, IPartComponent<TPart>
    {
        public void Visit<TDataSource, TData, TComponentDataSource>(BaseSubnetworkQueryResult<TPart, TComponent, TDataSource, TData, TComponentDataSource> item)
            where TDataSource : notnull
            where TData : struct, ISubnetworkQueryDataEntry<TDataSource>
            where TComponentDataSource : TDataSource
        {
            if (item.DataCount == 0) item.Rebuild(subnet);
            else item.OnNodeRemoved(removedNode);
        }
    }

    private readonly struct SubnetAddedVisitor<TPart, TComponent>(
        PartSubnetwork<TPart, TComponent> subnet,
        PartSubnetwork<TPart, TComponent> accessibleSubnet) : IResultVisitor<TPart, TComponent>
        where TPart : CommonBasePart
        where TComponent : class, IPartComponent<TPart>
    {
        public void Visit<TDataSource, TData, TComponentDataSource>(BaseSubnetworkQueryResult<TPart, TComponent, TDataSource, TData, TComponentDataSource> item)
            where TDataSource : notnull
            where TData : struct, ISubnetworkQueryDataEntry<TDataSource>
            where TComponentDataSource : TDataSource
        {
            if (item.DataCount == 0) item.Rebuild(subnet);
            else item.OnSubnetAdded(accessibleSubnet);
        }
    }

    private readonly struct SubnetRemovedVisitor<TPart, TComponent>(
        PartSubnetwork<TPart, TComponent> subnet,
        PartSubnetwork<TPart, TComponent> accessibleSubnet) : IResultVisitor<TPart, TComponent>
        where TPart : CommonBasePart
        where TComponent : class, IPartComponent<TPart>
    {
        public void Visit<TDataSource, TData, TComponentDataSource>(BaseSubnetworkQueryResult<TPart, TComponent, TDataSource, TData, TComponentDataSource> item)
            where TDataSource : notnull
            where TData : struct, ISubnetworkQueryDataEntry<TDataSource>
            where TComponentDataSource : TDataSource
        {
            if (item.DataCount == 0) item.Rebuild(subnet);
            else item.OnSubnetRemoved(accessibleSubnet);
        }
    }
}
