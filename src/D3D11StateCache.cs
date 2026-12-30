using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using Halfling.Geometry;
using Halfling.Graphics;
using Halfling.Graphics.D3D11;
using HarmonyLib;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using D3DBuffer = SharpDX.Direct3D11.Buffer;

namespace UnofficialPatch;

/// <summary>
/// Per-context D3D11 pipeline state cache eliminating redundant COM/driver state binds across shader switches and draws
/// while preserving strictly bit-identical D3D11 device-context state:
/// <list type="bullet">
/// <item><b>VS/PS SRVs &amp; Samplers</b>: defers <c>UnbindTexture</c> / <c>UpdateTexture</c> / <c>UpdateSamplerState</c>
/// to a desired-vs-bound slot table committed before draw (<c>UpdateDirtyStates</c>) and flushed before render-target
/// switches, frame end, swap-chain resize, back-buffer/RT copies, and texture/RT disposal or resize/reload. When a shader
/// switch unbinds and immediately rebinds the exact same SRV/sampler on a slot, zero D3D11 calls are issued. Contiguous
/// dirty runs batch into a single <c>SetShaderResources</c>/<c>SetSamplers</c> call. Exact <c>_bindCount</c> bookkeeping
/// is preserved. <c>SetRenderTarget</c> invalidates all non-null cached SRVs because D3D11 <c>OMSetRenderTargets</c>
/// automatically unbinds any SRV conflicting with a newly bound RTV.</item>
/// <item><b>Shaders &amp; Constant Buffers</b>: caches VS/GS/PS shader handles and VS/GS/PS constant buffer slots in
/// <c>D3D11Shader.BindToContext</c> (skipping empty/unchanged arrays such as null geometry shaders and unchanged buffer
/// slots). Replaces unconditional <c>_dirty |= DirtyFlags.ConstantBuffers</c> in the eight
/// <c>D3D11GraphicsManager.OnCurrent*ConstantChanged</c> overrides with a check on <c>CBufferState.IsDirty</c> (zero
/// conflict with <see cref="ShaderConstantBoxing"/>, which patches <c>D3D11BufferConstant.Update</c>).</item>
/// <item><b>InputAssembler</b>: caches <c>InputLayout</c>, <c>PrimitiveTopology</c>, and <c>IndexBuffer</c> in
/// <c>D3D11GraphicsManager.SetPrimitiveType</c>.</item>
/// </list>
/// Every cached resource compares both managed object identity and native COM pointer so freed/reused COM addresses
/// cannot cause ABA false hits. Fail-closed to vanilla on any IL pin mismatch or foreign Harmony owner. Render-only;
/// strictly zero visual loss. Off: <c>UNOFFICIAL_PATCH_D3D11_STATE_CACHE=0</c>.
/// </summary>
internal static class D3D11StateCache
{
    internal static readonly bool Requested = IsRequested(Environment.GetEnvironmentVariable("UNOFFICIAL_PATCH_D3D11_STATE_CACHE"));
    internal static bool IsRequested(string? value) => value != "0";

    /// <summary>Unused bit in <see cref="D3D11GraphicsManager.DirtyFlags"/> (cleared by <c>_dirty = ~DirtyFlags.All</c>).</summary>
    internal const D3D11GraphicsManager.DirtyFlags PendingBindingsFlag = (D3D11GraphicsManager.DirtyFlags)0x20u;

    private const BindingFlags DeclaredAll = BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    internal const string NativeIl = "3EFFF6D0A56EB89B3BBE3C7D32B49893D0F167474E2AA020E456464948167B85";

    private static readonly MethodInfo BindToContextTarget = Require(typeof(D3D11Shader), "BindToContext");
    private static readonly MethodInfo UnbindTextureTarget = Require(typeof(D3D11Shader.D3D11TextureConstant), "UnbindTexture");
    private static readonly MethodInfo UpdateTextureTarget = Require(typeof(D3D11Shader.D3D11TextureConstant), "UpdateTexture");
    private static readonly MethodInfo UpdateSamplerStateTarget = Require(typeof(D3D11Shader.D3D11TextureConstant), "UpdateSamplerState");
    private static readonly MethodInfo SetPrimitiveTypeTarget = Require(typeof(D3D11GraphicsManager), "SetPrimitiveType");
    private static readonly MethodInfo UpdateDirtyStatesTarget = Require(typeof(D3D11GraphicsManager), "UpdateDirtyStates");

    internal static readonly (MethodInfo Target, string IlSha256)[] ConstantChangedTargets =
    [
        (Require(typeof(D3D11GraphicsManager), "OnCurrentBoolConstantChanged"), "A9BAEADCACCFD71E4632315868F7C2D74057716A3009D33511D752E19AC0B515"),
        (Require(typeof(D3D11GraphicsManager), "OnCurrentIntConstantChanged"), "1E14781C4B81086BABF3AFCA720AA70679F2D04F68C96BC788D50B87CA5ED302"),
        (Require(typeof(D3D11GraphicsManager), "OnCurrentFloatConstantChanged"), "CC2EB5A724DC8B7538C53DD28FF22A5459B964DDFFD0192330C2E795F3FB6BCD"),
        (Require(typeof(D3D11GraphicsManager), "OnCurrentVector2ConstantChanged"), "9B4E9DAEA7463CD9DA747524193A1CB732EA5A5532388DDB863B70EE563BAE0A"),
        (Require(typeof(D3D11GraphicsManager), "OnCurrentVector3ConstantChanged"), "F31169B880BCDCCF840C4697D6453E9D617616041DBE245F76D36B1E8FD03AC6"),
        (Require(typeof(D3D11GraphicsManager), "OnCurrentVector4ConstantChanged"), "F3A41BE51D1F691F7CBD4DEB9467F395AD33125C0604FB7E054C5F59A41D7509"),
        (Require(typeof(D3D11GraphicsManager), "OnCurrentColorConstantChanged"), "BC8F3A8E4F34B56FBAF34C7658A0EB0026AEE05A611F1FE97A72245022EFC1A2"),
        (Require(typeof(D3D11GraphicsManager), "OnCurrentMatrixConstantChanged"), "85842FE486D860219A5246A0EC94C01953939845C2ED6B4BEF2F74A015EEB7FE"),
    ];

    private static readonly MethodInfo SetRenderTargetTarget = Require(typeof(D3D11GraphicsManager), "SetRenderTarget");
    private static readonly MethodInfo OnSwapChainResizingTarget = Require(typeof(D3D11GraphicsManager), "OnSwapChainResizing");
    private static readonly MethodInfo OnSwapChainResizedTarget = Require(typeof(D3D11GraphicsManager), "OnSwapChainResized");
    private static readonly MethodInfo EndDrawTarget = Require(typeof(D3D11GraphicsManager), "EndDraw");
    private static readonly MethodInfo UnmapBuffersTarget = Require(typeof(D3D11GraphicsManager), "UnmapBuffers");
    private static readonly MethodInfo CopyBackBufferToTarget = Require(typeof(D3D11GraphicsManager), "CopyBackBufferTo",
        [typeof(RenderTarget), typeof(IntRect), typeof(IntVector2), typeof(bool), typeof(bool)]);
    private static readonly MethodInfo GfxDisposeTarget = Require(typeof(D3D11GraphicsManager), "Dispose", [typeof(bool)]);
    private static readonly MethodInfo ShaderDisposeTarget = Require(typeof(D3D11Shader), "Dispose", [typeof(bool)]);
    private static readonly MethodInfo TextureDisposeTarget = Require(typeof(D3D11Texture), "Dispose", [typeof(bool)]);
    private static readonly MethodInfo TextureResizeTarget = Require(typeof(D3D11Texture), "Resize", [typeof(IntVector2?), typeof(int?), typeof(bool)]);
    private static readonly MethodInfo TextureReloadTarget = Require(typeof(D3D11Texture), "Reload", [typeof(TextureData)]);
    private static readonly MethodInfo RtDisposeTarget = Require(typeof(D3D11RenderTarget), "Dispose", [typeof(bool)]);
    private static readonly MethodInfo RtResizeTarget = Require(typeof(D3D11RenderTarget), "Resize", [typeof(IntVector2?), typeof(int?), typeof(bool)]);
    private static readonly MethodInfo RtCopyToTarget = Require(typeof(D3D11RenderTarget), "CopyTo",
        [typeof(RenderTarget), typeof(IntRect), typeof(IntVector2), typeof(bool), typeof(bool)]);

    // Additional native methods whose contracts are pinned and scanned for foreign Harmony owners.
    private static readonly MethodInfo SetShaderMethod = Require(typeof(D3D11GraphicsManager), "SetShader");
    private static readonly MethodInfo OnStateChangedMethod = Require(typeof(D3D11GraphicsManager), "OnStateChanged");
    private static readonly MethodInfo OnCurrentTextureConstantChangedMethod = Require(typeof(D3D11GraphicsManager), "OnCurrentTextureConstantChanged");
    private static readonly MethodInfo FlushBufferedDynamicPrimitivesMethod = Require(typeof(D3D11GraphicsManager), "FlushBufferedDynamicPrimitives");
    private static readonly MethodInfo UnbindTexturesMethod = Require(typeof(D3D11Shader), "UnbindTextures");
    private static readonly MethodInfo UpdateSamplerStatesMethod = Require(typeof(D3D11Shader), "UpdateSamplerStates");
    private static readonly MethodInfo UpdateDirtyBuffersMethod = Require(typeof(D3D11Shader), "UpdateDirtyBuffers");
    private static readonly MethodInfo UpdateDirtyStateMethod = Require(typeof(D3D11Shader.CBufferState), "UpdateDirtyState");
    private static readonly MethodInfo GetInputLayoutMethod = Require(typeof(D3D11Shader), "GetInputLayout");
    private static readonly MethodInfo GetIndexBufferMethod = Require(typeof(D3D11GraphicsManager), "GetIndexBuffer");

    private static readonly FieldInfo DirtyField = AccessTools.Field(typeof(D3D11GraphicsManager), "_dirty")
        ?? throw new MissingFieldException(nameof(D3D11GraphicsManager), "_dirty");
    private static readonly MethodInfo MarkConstantBufferDirtyMethod = AccessTools.Method(typeof(D3D11StateCache), nameof(MarkConstantBufferDirtyIfNeeded))
        ?? throw new MissingMethodException(nameof(D3D11StateCache), nameof(MarkConstantBufferDirtyIfNeeded));

    private static readonly MethodInfo[] NonVirtualNoInlineTargets =
    [
        BindToContextTarget,
        UnbindTextureTarget,
        UpdateTextureTarget,
        UpdateSamplerStateTarget,
        SetPrimitiveTypeTarget,
        UpdateDirtyStatesTarget,
        SetRenderTargetTarget,
    ];

    internal static readonly (MethodBase Target, Type Patch)[] AllPatches =
    [
        (BindToContextTarget, typeof(BindToContextPatch)),
        (UnbindTextureTarget, typeof(UnbindTexturePatch)),
        (UpdateTextureTarget, typeof(UpdateTexturePatch)),
        (UpdateSamplerStateTarget, typeof(UpdateSamplerStatePatch)),
        (SetPrimitiveTypeTarget, typeof(SetPrimitiveTypePatch)),
        (UpdateDirtyStatesTarget, typeof(UpdateDirtyStatesPatch)),
        .. ConstantChangedTargets.Select(t => ((MethodBase)t.Target, typeof(ConstantDirtyTranspiler))),
        (SetRenderTargetTarget, typeof(SetRenderTargetPatch)),
        (OnSwapChainResizingTarget, typeof(SwapChainResetPatch)),
        (OnSwapChainResizedTarget, typeof(SwapChainResetPatch)),
        (EndDrawTarget, typeof(EndDrawPatch)),
        (UnmapBuffersTarget, typeof(UnmapBuffersPatch)),
        (CopyBackBufferToTarget, typeof(CopyBackBufferPatch)),
        (GfxDisposeTarget, typeof(GraphicsManagerDisposePatch)),
        (ShaderDisposeTarget, typeof(ShaderDisposePatch)),
        (TextureDisposeTarget, typeof(TextureDisposePatch)),
        (TextureResizeTarget, typeof(TextureMutatePatch)),
        (TextureReloadTarget, typeof(TextureMutatePatch)),
        (RtDisposeTarget, typeof(RenderTargetDisposePatch)),
        (RtResizeTarget, typeof(RenderTargetMutatePatch)),
        (RtCopyToTarget, typeof(RenderTargetCopyPatch)),
    ];

    /// <summary>Exact deterministic order matching <see cref="NativeIl"/>.</summary>
    internal static MethodBase[] PinnedNativeMethods() =>
    [
        BindToContextTarget,
        UnbindTextureTarget,
        UpdateTextureTarget,
        UpdateSamplerStateTarget,
        SetPrimitiveTypeTarget,
        UpdateDirtyStatesTarget,
        .. ConstantChangedTargets.Select(t => (MethodBase)t.Target),
        SetRenderTargetTarget,
        OnSwapChainResizingTarget,
        OnSwapChainResizedTarget,
        EndDrawTarget,
        UnmapBuffersTarget,
        CopyBackBufferToTarget,
        GfxDisposeTarget,
        ShaderDisposeTarget,
        TextureDisposeTarget,
        TextureResizeTarget,
        TextureReloadTarget,
        RtDisposeTarget,
        RtResizeTarget,
        RtCopyToTarget,
        SetShaderMethod,
        OnStateChangedMethod,
        OnCurrentTextureConstantChangedMethod,
        FlushBufferedDynamicPrimitivesMethod,
        UnbindTexturesMethod,
        UpdateSamplerStatesMethod,
        UpdateDirtyBuffersMethod,
        UpdateDirtyStateMethod,
        GetInputLayoutMethod,
        GetIndexBufferMethod,
    ];

    internal static readonly MethodBase[] Dependencies =
    [
        .. PinnedNativeMethods(),
        .. ShaderConstantBoxing.Targets,
        .. ShaderConstantBoxing.Dependencies(),
    ];

    internal static (MethodBase Target, Type Patch)[] Patches => Requested ? AllPatches : [];

    private static readonly ConditionalWeakTable<D3D11GraphicsManager, D3D11ContextState> States = new();

    private static int _ready;
    private static string? _foreign, _loggedForeign;
    private static HashSet<(Module, int)>? _dependencySet;

    internal static bool Ready => Volatile.Read(ref _ready) != 0;
    internal static bool Active => Ready && Volatile.Read(ref _foreign) == null;

    internal static void ValidateNative()
    {
        Patcher.RequireIl(PinnedNativeMethods().SelectMany(m => PatchProcessor.GetOriginalInstructions(m)), NativeIl, "D3D11 state cache native dependencies");
    }

    /// <summary>Throws when the game changed or any hook is missing (rolls back every patch).</summary>
    internal static bool Initialize() => !Requested || InitializeInstalled();

    internal static bool InitializeInstalled()
    {
        ValidateNative();
        foreach (MethodInfo method in NonVirtualNoInlineTargets)
        {
            if (!Patcher.TryDisableInlining(method, out string? error))
                throw new NotSupportedException(error);
        }
        foreach ((MethodBase target, Type patch) in AllPatches)
        {
            Patches? info = Harmony.GetPatchInfo(target);
            if (info == null || !HasOurPatch(info, patch))
                throw new InvalidOperationException("D3D11StateCache hook missing on " + target.DeclaringType?.Name + "." + target.Name);
        }
        _dependencySet = Dependencies.Select(m => (m.Module, m.MetadataToken)).ToHashSet();
        SetForeign(ScanForeign());
        Volatile.Write(ref _ready, 1);
        Log.Info("D3D11 state cache ready");
        return true;
    }

    private static bool HasOurPatch(Patches info, Type patch) =>
        info.Prefixes.Any(p => p.owner == Patcher.HarmonyId && p.PatchMethod.DeclaringType == patch)
        || info.Postfixes.Any(p => p.owner == Patcher.HarmonyId && p.PatchMethod.DeclaringType == patch)
        || info.Transpilers.Any(p => p.owner == Patcher.HarmonyId && p.PatchMethod.DeclaringType == patch)
        || info.Finalizers.Any(p => p.owner == Patcher.HarmonyId && p.PatchMethod.DeclaringType == patch);

    internal static bool IsDependency(MethodBase method) => _dependencySet != null && _dependencySet.Contains((method.Module, method.MetadataToken));

    /// <summary>Per-frame result of the shared foreign-owner scan (<see cref="BlueprintToggleEvaluation"/>); null = none.</summary>
    internal static void SetForeign(string? reason)
    {
        Volatile.Write(ref _foreign, reason);
        if (reason != null && Interlocked.Exchange(ref _loggedForeign, reason) == null)
            Log.Info("D3D11 state cache paused (vanilla binds): " + reason);
    }

    private static string? ScanForeign()
    {
        foreach (MethodBase method in Dependencies)
        {
            Patches? patches = Harmony.GetPatchInfo(method);
            if (patches == null) continue;
            foreach (string owner in patches.Owners)
            {
                if (owner != Patcher.HarmonyId)
                    return "foreign Harmony owner " + owner + " on " + method.DeclaringType?.Name + "." + method.Name;
            }
        }
        return null;
    }

    internal static void Disable() => Volatile.Write(ref _ready, 0);

    internal static D3D11ContextState GetState(D3D11GraphicsManager gfx) =>
        States.GetValue(gfx, static _ => new D3D11ContextState());

    internal static bool TryGetState(D3D11GraphicsManager gfx, out D3D11ContextState? state) =>
        States.TryGetValue(gfx, out state);

    internal static void RemoveState(D3D11GraphicsManager gfx)
    {
        if (States.TryGetValue(gfx, out D3D11ContextState? state))
        {
            if (gfx.Context != null && state.HasPendingBindings) state.CommitPendingBindings(gfx.Context);
            state.InvalidateAll();
            States.Remove(gfx);
        }
    }

    /// <summary>Fallback path when paused/disabled or called with a non-manager context: drains pending state and invalidates.</summary>
    private static void FallbackFlushAndInvalidate(D3D11GraphicsManager gfx, DeviceContext? dc)
    {
        if (!States.TryGetValue(gfx, out D3D11ContextState? state)) return;
        DeviceContext? target = dc ?? gfx.Context;
        if (target != null && state.HasPendingBindings)
            state.CommitPendingBindings(target);
        state.InvalidateAll();
    }

    /// <summary>
    /// Replaces unconditional <c>_dirty |= DirtyFlags.ConstantBuffers</c> in <c>OnCurrent*ConstantChanged</c>.
    /// Preserves vanilla behavior whenever the feature is inactive or the underlying <see cref="D3D11Shader.CBufferState"/> is dirty.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void MarkConstantBufferDirtyIfNeeded(D3D11GraphicsManager gfx, ShaderConstant curConstant)
    {
        if (!Active || ((D3D11Shader.D3D11BufferConstant)curConstant)._bufState.IsDirty)
            gfx._dirty |= D3D11GraphicsManager.DirtyFlags.ConstantBuffers;
    }

    private static void FlushPendingSrvs(D3D11GraphicsManager gfx)
    {
        if (gfx.Context != null && States.TryGetValue(gfx, out D3D11ContextState? state))
            state.FlushPendingSrvs(gfx.Context);
    }

    private static void CommitPendingBindings(D3D11GraphicsManager gfx)
    {
        if (gfx.Context != null && States.TryGetValue(gfx, out D3D11ContextState? state))
            CommitPendingBindingsCore(gfx, state);
    }

    private static void CommitPendingBindingsLocked(D3D11GraphicsManager? gfx)
    {
        if (gfx == null || gfx.Context == null || !States.TryGetValue(gfx, out D3D11ContextState? state)) return;
        Lock? contextLock = gfx.Window?.ContextLock;
        if (contextLock != null)
        {
            using (contextLock.EnterScope())
                CommitPendingBindingsCore(gfx, state);
        }
        else
        {
            CommitPendingBindingsCore(gfx, state);
        }
    }

    private static void CommitPendingBindingsCore(D3D11GraphicsManager gfx, D3D11ContextState state)
    {
        if (state.HasPendingBindings) state.CommitPendingBindings(gfx.Context);
        if (!Active) state.InvalidateAll();
    }

    private static void InvalidateBoundSrvs(D3D11GraphicsManager gfx)
    {
        if (States.TryGetValue(gfx, out D3D11ContextState? state))
            state.InvalidateBoundSrvs();
    }

    private static void InvalidateAllLocked(D3D11GraphicsManager? gfx)
    {
        if (gfx == null || !States.TryGetValue(gfx, out D3D11ContextState? state)) return;
        Lock? contextLock = gfx.Window?.ContextLock;
        if (contextLock != null)
        {
            using (contextLock.EnterScope())
                state.InvalidateAll();
        }
        else
        {
            state.InvalidateAll();
        }
    }

    internal readonly struct SrvSnapshot(ShaderResourceView? srv, nint ptr)
    {
        internal readonly ShaderResourceView? Srv = srv;
        internal readonly nint Ptr = ptr;
    }

    private static SrvSnapshot PrepareSrvMutation(D3D11GraphicsManager? gfx, ShaderResourceView? srv)
    {
        if (gfx == null) return default;
        CommitPendingBindingsLocked(gfx);
        return srv != null ? new SrvSnapshot(srv, srv.NativePointer) : default;
    }

    private static void CompleteSrvMutation(D3D11GraphicsManager? gfx, SrvSnapshot before, ShaderResourceView? current)
    {
        if (gfx == null || before.Srv == null) return;
        // No-op Resize or early throw before disposal: committed D3D11 bindings remain valid.
        if (ReferenceEquals(current, before.Srv) && current.NativePointer == before.Ptr && before.Ptr != 0)
            return;
        InvalidateTextureSrv(gfx, before.Srv, before.Ptr);
    }

    private static void InvalidateTextureSrv(D3D11GraphicsManager? gfx, ShaderResourceView? srv)
    {
        if (srv != null) InvalidateTextureSrv(gfx, srv, srv.NativePointer);
    }

    private static void InvalidateTextureSrv(D3D11GraphicsManager? gfx, ShaderResourceView? srv, nint ptr)
    {
        if (gfx == null || srv == null || !States.TryGetValue(gfx, out D3D11ContextState? state)) return;
        Lock? contextLock = gfx.Window?.ContextLock;
        if (contextLock != null)
        {
            using (contextLock.EnterScope())
                state.InvalidateSrv(gfx.Context, srv, ptr);
        }
        else
        {
            state.InvalidateSrv(gfx.Context, srv, ptr);
        }
    }

    private static void InvalidateShaderResources(D3D11Shader shader)
    {
        D3D11GraphicsManager? gfx = shader._gfx;
        if (gfx == null || !States.TryGetValue(gfx, out D3D11ContextState? state)) return;
        Lock? contextLock = gfx.Window?.ContextLock;
        if (contextLock != null)
        {
            using (contextLock.EnterScope())
            {
                if (gfx.Context != null) state.FlushPendingSrvs(gfx.Context);
                state.InvalidateShaderState();
            }
        }
        else
        {
            if (gfx.Context != null) state.FlushPendingSrvs(gfx.Context);
            state.InvalidateShaderState();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void UpdateSamplerStateCore(D3D11Shader.D3D11TextureConstant tc, D3D11ContextState state, DeviceContext dc)
    {
        SamplerState samplerState = tc._boundTexture!.GetSamplerState();
        if (tc._boundSampler != samplerState)
        {
            tc._boundSampler = samplerState;
            if (tc._hasVert && tc._vertSamplerSlot >= 0)
                state.SetDesiredVsSampler(dc, tc._vertSamplerSlot, samplerState);
            if (tc._hasPix && tc._pixSamplerSlot >= 0)
                state.SetDesiredPsSampler(dc, tc._pixSamplerSlot, samplerState);
        }
    }

    private static MethodInfo Require(Type type, string name) =>
        type.GetMethod(name, DeclaredAll) ?? throw new MissingMethodException(type.FullName, name);

    private static MethodInfo Require(Type type, string name, Type[] parameters) =>
        type.GetMethod(name, DeclaredAll, null, parameters, null) ?? throw new MissingMethodException(type.FullName, name);

    // ---- Harmony patch hooks ----------------------------------------------------------------------------------------

    internal static class BindToContextPatch
    {
        public static bool Prefix(D3D11Shader __instance, DeviceContext dc)
        {
            D3D11GraphicsManager gfx = __instance._gfx;
            if (!Active || !ReferenceEquals(dc, gfx.Context))
            {
                FallbackFlushAndInvalidate(gfx, dc);
                return true;
            }
            D3D11ContextState state = GetState(gfx);
            state.SetVertexShader(dc, __instance._vertShader);
            state.SetVertexConstantBuffers(dc, __instance._vertBuffers);
            state.SetGeometryShader(dc, __instance._geomShader);
            state.SetGeometryConstantBuffers(dc, __instance._geomBuffers);
            state.SetPixelShader(dc, __instance._pixShader);
            state.SetPixelConstantBuffers(dc, __instance._pixBuffers);
            // Preserve the dirty-CBuffer invariant if a buffer was dirtied before a prior shader switch and never drawn.
            List<D3D11Shader.CBufferState> buffers = __instance._bufferStates;
            for (int i = 0; i < buffers.Count; i++)
            {
                if (buffers[i].IsDirty)
                {
                    gfx._dirty |= D3D11GraphicsManager.DirtyFlags.ConstantBuffers;
                    break;
                }
            }
            return false;
        }
    }

    internal static class UnbindTexturePatch
    {
        public static bool Prefix(D3D11Shader.D3D11TextureConstant __instance, D3D11GraphicsManager gfx, DeviceContext dc)
        {
            if (!Active || !ReferenceEquals(dc, gfx.Context))
            {
                FallbackFlushAndInvalidate(gfx, dc);
                return true;
            }
            D3D11ContextState state = GetState(gfx);
            if (__instance._boundTexture != null)
            {
                __instance._boundTexture.DecrementBindCount();
                __instance._boundTexture = null;
                if (__instance._hasVert) state.SetDesiredVsSrv(dc, __instance._vertTexSlot, null);
                if (__instance._hasPix) state.SetDesiredPsSrv(dc, __instance._pixTexSlot, null);
            }
            if (__instance._boundSampler != null)
            {
                __instance._boundSampler = null;
                if (__instance._hasVert && __instance._vertSamplerSlot >= 0)
                    state.SetDesiredVsSampler(dc, __instance._vertSamplerSlot, null);
                if (__instance._hasPix && __instance._pixSamplerSlot >= 0)
                    state.SetDesiredPsSampler(dc, __instance._pixSamplerSlot, null);
            }
            if (state.HasPendingBindings) gfx._dirty |= PendingBindingsFlag;
            return false;
        }
    }

    internal static class UpdateTexturePatch
    {
        public static bool Prefix(D3D11Shader.D3D11TextureConstant __instance, D3D11GraphicsManager gfx, DeviceContext dc, ID3D11Texture tex)
        {
            if (!Active || !ReferenceEquals(dc, gfx.Context))
            {
                FallbackFlushAndInvalidate(gfx, dc);
                return true;
            }
            if (__instance._boundTexture != tex)
            {
                D3D11ContextState state = GetState(gfx);
                __instance._boundTexture?.DecrementBindCount();
                __instance._boundTexture = tex;
                tex.IncrementBindCount();
                ShaderResourceView srv = tex.ResourceView;
                if (__instance._hasVert) state.SetDesiredVsSrv(dc, __instance._vertTexSlot, srv);
                if (__instance._hasPix) state.SetDesiredPsSrv(dc, __instance._pixTexSlot, srv);
                UpdateSamplerStateCore(__instance, state, dc);
                if (state.HasPendingBindings) gfx._dirty |= PendingBindingsFlag;
            }
            return false;
        }
    }

    internal static class UpdateSamplerStatePatch
    {
        public static bool Prefix(D3D11Shader.D3D11TextureConstant __instance, D3D11GraphicsManager gfx, DeviceContext dc)
        {
            if (!Active || !ReferenceEquals(dc, gfx.Context))
            {
                FallbackFlushAndInvalidate(gfx, dc);
                return true;
            }
            D3D11ContextState state = GetState(gfx);
            UpdateSamplerStateCore(__instance, state, dc);
            if (state.HasPendingBindings) gfx._dirty |= PendingBindingsFlag;
            return false;
        }
    }

    internal static class SetPrimitiveTypePatch
    {
        public static bool Prefix(D3D11GraphicsManager __instance, MultiPrimitiveInfo primInfo)
        {
            if (!Active)
            {
                FallbackFlushAndInvalidate(__instance, __instance.Context);
                return true;
            }
            D3D11ContextState state = GetState(__instance);
            DeviceContext dc = __instance.Context;
            InputLayout layout = __instance._curShader.GetInputLayout(__instance.Device, primInfo);
            state.SetInputLayout(dc, layout);
            state.SetPrimitiveTopology(dc, primInfo.Prim0.UnderlyingTopology);
            state.SetIndexBuffer(dc, __instance.GetIndexBuffer(primInfo.Prim0));
            __instance._curMpi = primInfo;
            return false;
        }
    }

    internal static class UpdateDirtyStatesPatch
    {
        public static void Postfix(D3D11GraphicsManager __instance) => CommitPendingBindings(__instance);
    }

    internal static class ConstantDirtyTranspiler
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            (MethodInfo target, string sha) = ConstantChangedTargets.Single(t =>
                t.Target.Module == original.Module && t.Target.MetadataToken == original.MetadataToken);
            List<CodeInstruction> code = Patcher.RequireIl(instructions, sha, target.DeclaringType!.Name + "." + target.Name);
            int n = code.Count;
            // Tail: [n-7] ldarg.0; [n-6] ldarg.0; [n-5] ldfld _dirty; [n-4] ldc.i4.1; [n-3] or; [n-2] stfld _dirty; [n-1] ret.
            if (n < 8
                || code[n - 7].opcode != OpCodes.Ldarg_0
                || code[n - 6].opcode != OpCodes.Ldarg_0
                || code[n - 5].opcode != OpCodes.Ldfld || !Equals(code[n - 5].operand, DirtyField)
                || code[n - 4].opcode != OpCodes.Ldc_I4_1
                || code[n - 3].opcode != OpCodes.Or
                || code[n - 2].opcode != OpCodes.Stfld || !Equals(code[n - 2].operand, DirtyField)
                || code[n - 1].opcode != OpCodes.Ret
                || code.Skip(n - 6).Take(5).Any(c => c.labels.Count != 0 || c.blocks.Count != 0))
            {
                throw new InvalidOperationException("Unexpected OnCurrent*ConstantChanged IL tail on " + target.Name);
            }
            var first = new CodeInstruction(OpCodes.Ldarg_0);
            first.labels.AddRange(code[n - 7].labels);
            first.blocks.AddRange(code[n - 7].blocks);
            code.RemoveRange(n - 7, 6);
            code.InsertRange(n - 7,
            [
                first,
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Call, MarkConstantBufferDirtyMethod),
            ]);
            return code;
        }
    }

    internal static class SetRenderTargetPatch
    {
        public static void Prefix(D3D11GraphicsManager __instance) => FlushPendingSrvs(__instance);
        public static void Finalizer(D3D11GraphicsManager __instance) => InvalidateBoundSrvs(__instance);
    }

    internal static class SwapChainResetPatch
    {
        public static void Prefix(D3D11GraphicsManager __instance) => CommitPendingBindingsLocked(__instance);
        public static void Finalizer(D3D11GraphicsManager __instance) => InvalidateAllLocked(__instance);
    }

    internal static class EndDrawPatch
    {
        public static void Prefix(D3D11GraphicsManager __instance)
        {
            if (__instance._dynamicBytesQueued == 0) CommitPendingBindings(__instance);
        }
    }

    internal static class UnmapBuffersPatch
    {
        public static void Prefix(D3D11GraphicsManager __instance) => FlushPendingSrvs(__instance);
    }

    internal static class CopyBackBufferPatch
    {
        public static void Prefix(D3D11GraphicsManager __instance) => FlushPendingSrvs(__instance);
        public static void Finalizer(D3D11GraphicsManager __instance) => InvalidateBoundSrvs(__instance);
    }

    internal static class GraphicsManagerDisposePatch
    {
        public static void Prefix(D3D11GraphicsManager __instance, bool disposing)
        {
            if (disposing) RemoveState(__instance);
        }
    }

    internal static class ShaderDisposePatch
    {
        public static void Prefix(D3D11Shader __instance, bool disposing)
        {
            if (disposing && !__instance._disposed) InvalidateShaderResources(__instance);
        }
    }

    internal static class TextureDisposePatch
    {
        public static void Prefix(D3D11Texture __instance, bool disposing)
        {
            if (disposing && !__instance._disposed) InvalidateTextureSrv(__instance._gfx, __instance._resourceView);
        }
    }

    internal static class TextureMutatePatch
    {
        public static void Prefix(D3D11Texture __instance, out SrvSnapshot __state) =>
            __state = __instance._disposed ? default : PrepareSrvMutation(__instance._gfx, __instance._resourceView);

        public static void Finalizer(D3D11Texture __instance, SrvSnapshot __state) =>
            CompleteSrvMutation(__instance._gfx, __state, __instance._disposed ? null : __instance._resourceView);
    }

    internal static class RenderTargetDisposePatch
    {
        public static void Prefix(D3D11RenderTarget __instance, bool disposing)
        {
            if (disposing && !__instance._disposed) InvalidateTextureSrv(__instance._gfx, __instance._resourceView);
        }
    }

    internal static class RenderTargetMutatePatch
    {
        public static void Prefix(D3D11RenderTarget __instance, out SrvSnapshot __state) =>
            __state = __instance._disposed ? default : PrepareSrvMutation(__instance._gfx, __instance._resourceView);

        public static void Finalizer(D3D11RenderTarget __instance, SrvSnapshot __state) =>
            CompleteSrvMutation(__instance._gfx, __state, __instance._disposed ? null : __instance._resourceView);
    }

    internal static class RenderTargetCopyPatch
    {
        public static void Prefix(D3D11RenderTarget __instance) => FlushPendingSrvs(__instance._gfx);
        public static void Finalizer(D3D11RenderTarget __instance) => InvalidateBoundSrvs(__instance._gfx);
    }
}

/// <summary>Managed wrapper + native COM pointer pair preventing ABA false hits on reused COM addresses.</summary>
internal readonly struct ResourceHandle
{
    internal const nint UnknownPtr = -1;

    internal readonly object? Obj;
    internal readonly nint Ptr;

    internal static ResourceHandle Null => default;
    internal static ResourceHandle Unknown => new(null, UnknownPtr);

    internal ResourceHandle(object? obj, nint ptr)
    {
        Obj = obj;
        Ptr = ptr;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool Matches(object? obj, nint ptr) => ReferenceEquals(Obj, obj) && Ptr == ptr;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool MatchesResource(object targetObj, nint targetPtr) =>
        ReferenceEquals(Obj, targetObj) || (targetPtr != 0 && Ptr == targetPtr);
}

/// <summary>Per-<see cref="D3D11GraphicsManager"/> D3D11 device-context pipeline state shadow.</summary>
internal sealed class D3D11ContextState
{
    internal const int SrvSlotCount = CommonShaderStage.InputResourceSlotCount; // 128
    internal const int SamplerSlotCount = CommonShaderStage.SamplerSlotCount; // 16
    internal const int CbSlotCount = CommonShaderStage.ConstantBufferApiSlotCount; // 14

    private static readonly Action<InputAssemblerStage, D3DBuffer?> SetIndexBufferR16 = BuildSetIndexBufferR16();

    // Bound shader & IA state (initialized to Unknown because the manager/context already exists before patching).
    private ResourceHandle _boundVs = ResourceHandle.Unknown;
    private ResourceHandle _boundGs = ResourceHandle.Unknown;
    private ResourceHandle _boundPs = ResourceHandle.Unknown;
    private ResourceHandle _boundInputLayout = ResourceHandle.Unknown;
    private ResourceHandle _boundIndexBuffer = ResourceHandle.Unknown;
    private int _boundTopology = -1;

    private readonly ResourceHandle[] _boundVsCb = CreateUnknown(CbSlotCount);
    private readonly ResourceHandle[] _boundGsCb = CreateUnknown(CbSlotCount);
    private readonly ResourceHandle[] _boundPsCb = CreateUnknown(CbSlotCount);

    // Desired vs bound SRVs & samplers (deferred commit collapses UnbindTexture + same UpdateTexture to zero calls).
    private readonly ResourceHandle[] _desiredVsSrv = new ResourceHandle[SrvSlotCount];
    private readonly ResourceHandle[] _boundVsSrv = CreateUnknown(SrvSlotCount);
    private ulong _vsSrvDirtyLo, _vsSrvDirtyHi;
    private ulong _vsSrvNonNullLo, _vsSrvNonNullHi;

    private readonly ResourceHandle[] _desiredPsSrv = new ResourceHandle[SrvSlotCount];
    private readonly ResourceHandle[] _boundPsSrv = CreateUnknown(SrvSlotCount);
    private ulong _psSrvDirtyLo, _psSrvDirtyHi;
    private ulong _psSrvNonNullLo, _psSrvNonNullHi;

    private readonly ResourceHandle[] _desiredVsSampler = new ResourceHandle[SamplerSlotCount];
    private readonly ResourceHandle[] _boundVsSampler = CreateUnknown(SamplerSlotCount);
    private uint _vsSamplerDirty;

    private readonly ResourceHandle[] _desiredPsSampler = new ResourceHandle[SamplerSlotCount];
    private readonly ResourceHandle[] _boundPsSampler = CreateUnknown(SamplerSlotCount);
    private uint _psSamplerDirty;

    // Reusable per-context scratch arrays for zero-allocation batched binds (always cleared in finally).
    private readonly ShaderResourceView?[] _srvScratch = new ShaderResourceView?[SrvSlotCount];
    private readonly SamplerState?[] _samplerScratch = new SamplerState?[SamplerSlotCount];
    private readonly D3DBuffer?[] _cbScratch = new D3DBuffer?[CbSlotCount];

    // Actual D3D11 DeviceContext call counters (incremented only on cache miss; verified by headless WARP tests).
    internal int VsSetCalls;
    internal int GsSetCalls;
    internal int PsSetCalls;
    internal int VsCbCalls;
    internal int GsCbCalls;
    internal int PsCbCalls;
    internal int VsSrvCalls;
    internal int PsSrvCalls;
    internal int VsSamplerCalls;
    internal int PsSamplerCalls;
    internal int InputLayoutCalls;
    internal int TopologyCalls;
    internal int IndexBufferCalls;

    internal bool HasPendingSrvs => (_vsSrvDirtyLo | _vsSrvDirtyHi | _psSrvDirtyLo | _psSrvDirtyHi) != 0;
    internal bool HasPendingBindings => HasPendingSrvs || (_vsSamplerDirty | _psSamplerDirty) != 0;

    internal void SetVertexShader(DeviceContext dc, VertexShader? shader)
    {
        nint ptr = shader?.NativePointer ?? 0;
        if (_boundVs.Matches(shader, ptr)) return;
        dc.VertexShader.Set(shader);
        _boundVs = new ResourceHandle(shader, ptr);
        VsSetCalls++;
    }

    internal void SetGeometryShader(DeviceContext dc, GeometryShader? shader)
    {
        nint ptr = shader?.NativePointer ?? 0;
        if (_boundGs.Matches(shader, ptr)) return;
        dc.GeometryShader.Set(shader);
        _boundGs = new ResourceHandle(shader, ptr);
        GsSetCalls++;
    }

    internal void SetPixelShader(DeviceContext dc, PixelShader? shader)
    {
        nint ptr = shader?.NativePointer ?? 0;
        if (_boundPs.Matches(shader, ptr)) return;
        dc.PixelShader.Set(shader);
        _boundPs = new ResourceHandle(shader, ptr);
        PsSetCalls++;
    }

    internal void SetVertexConstantBuffers(DeviceContext dc, D3DBuffer[]? buffers) =>
        SetConstantBuffers(dc.VertexShader, _boundVsCb, buffers, ref VsCbCalls);

    internal void SetGeometryConstantBuffers(DeviceContext dc, D3DBuffer[]? buffers) =>
        SetConstantBuffers(dc.GeometryShader, _boundGsCb, buffers, ref GsCbCalls);

    internal void SetPixelConstantBuffers(DeviceContext dc, D3DBuffer[]? buffers) =>
        SetConstantBuffers(dc.PixelShader, _boundPsCb, buffers, ref PsCbCalls);

    internal void SetInputLayout(DeviceContext dc, InputLayout? layout)
    {
        nint ptr = layout?.NativePointer ?? 0;
        if (_boundInputLayout.Matches(layout, ptr)) return;
        dc.InputAssembler.InputLayout = layout;
        _boundInputLayout = new ResourceHandle(layout, ptr);
        InputLayoutCalls++;
    }

    internal void SetPrimitiveTopology(DeviceContext dc, PrimitiveTopology topology)
    {
        int value = (int)topology;
        if (_boundTopology == value) return;
        dc.InputAssembler.PrimitiveTopology = topology;
        _boundTopology = value;
        TopologyCalls++;
    }

    internal void SetIndexBuffer(DeviceContext dc, D3DBuffer? buffer)
    {
        nint ptr = buffer?.NativePointer ?? 0;
        if (_boundIndexBuffer.Matches(buffer, ptr)) return;
        SetIndexBufferR16(dc.InputAssembler, buffer);
        _boundIndexBuffer = new ResourceHandle(buffer, ptr);
        IndexBufferCalls++;
    }

    internal void SetDesiredVsSrv(DeviceContext dc, int slot, ShaderResourceView? srv)
    {
        if ((uint)slot >= SrvSlotCount)
        {
            dc.VertexShader.SetShaderResource(slot, srv);
            VsSrvCalls++;
            return;
        }
        nint ptr = srv?.NativePointer ?? 0;
        _desiredVsSrv[slot] = new ResourceHandle(srv, ptr);
        SetSrvBit(ref _vsSrvDirtyLo, ref _vsSrvDirtyHi, slot, !_boundVsSrv[slot].Matches(srv, ptr));
    }

    internal void SetDesiredPsSrv(DeviceContext dc, int slot, ShaderResourceView? srv)
    {
        if ((uint)slot >= SrvSlotCount)
        {
            dc.PixelShader.SetShaderResource(slot, srv);
            PsSrvCalls++;
            return;
        }
        nint ptr = srv?.NativePointer ?? 0;
        _desiredPsSrv[slot] = new ResourceHandle(srv, ptr);
        SetSrvBit(ref _psSrvDirtyLo, ref _psSrvDirtyHi, slot, !_boundPsSrv[slot].Matches(srv, ptr));
    }

    internal void SetDesiredVsSampler(DeviceContext dc, int slot, SamplerState? sampler)
    {
        if ((uint)slot >= SamplerSlotCount)
        {
            dc.VertexShader.SetSampler(slot, sampler);
            VsSamplerCalls++;
            return;
        }
        nint ptr = sampler?.NativePointer ?? 0;
        _desiredVsSampler[slot] = new ResourceHandle(sampler, ptr);
        SetSamplerBit(ref _vsSamplerDirty, slot, !_boundVsSampler[slot].Matches(sampler, ptr));
    }

    internal void SetDesiredPsSampler(DeviceContext dc, int slot, SamplerState? sampler)
    {
        if ((uint)slot >= SamplerSlotCount)
        {
            dc.PixelShader.SetSampler(slot, sampler);
            PsSamplerCalls++;
            return;
        }
        nint ptr = sampler?.NativePointer ?? 0;
        _desiredPsSampler[slot] = new ResourceHandle(sampler, ptr);
        SetSamplerBit(ref _psSamplerDirty, slot, !_boundPsSampler[slot].Matches(sampler, ptr));
    }

    internal void FlushPendingSrvs(DeviceContext dc)
    {
        if (!HasPendingSrvs) return;
        if (_vsSrvDirtyLo != 0)
            CommitSrvWord(dc.VertexShader, 0, ref _vsSrvDirtyLo, ref _vsSrvNonNullLo, _desiredVsSrv, _boundVsSrv, ref VsSrvCalls);
        if (_vsSrvDirtyHi != 0)
            CommitSrvWord(dc.VertexShader, 64, ref _vsSrvDirtyHi, ref _vsSrvNonNullHi, _desiredVsSrv, _boundVsSrv, ref VsSrvCalls);
        if (_psSrvDirtyLo != 0)
            CommitSrvWord(dc.PixelShader, 0, ref _psSrvDirtyLo, ref _psSrvNonNullLo, _desiredPsSrv, _boundPsSrv, ref PsSrvCalls);
        if (_psSrvDirtyHi != 0)
            CommitSrvWord(dc.PixelShader, 64, ref _psSrvDirtyHi, ref _psSrvNonNullHi, _desiredPsSrv, _boundPsSrv, ref PsSrvCalls);
    }

    internal void CommitPendingBindings(DeviceContext dc)
    {
        if (!HasPendingBindings) return;
        FlushPendingSrvs(dc);
        if (_vsSamplerDirty != 0)
            CommitSamplers(dc.VertexShader, ref _vsSamplerDirty, _desiredVsSampler, _boundVsSampler, ref VsSamplerCalls);
        if (_psSamplerDirty != 0)
            CommitSamplers(dc.PixelShader, ref _psSamplerDirty, _desiredPsSampler, _boundPsSampler, ref PsSamplerCalls);
    }

    /// <summary>
    /// Invalidates all non-null bound SRV slots after <c>OMSetRenderTargets</c> or GPU copy: D3D11 can only unbind
    /// conflicting non-null SRVs to null, never bind a non-null SRV into an already-null slot.
    /// </summary>
    internal void InvalidateBoundSrvs()
    {
        InvalidateSrvWord(0, ref _vsSrvNonNullLo, _boundVsSrv);
        InvalidateSrvWord(64, ref _vsSrvNonNullHi, _boundVsSrv);
        InvalidateSrvWord(0, ref _psSrvNonNullLo, _boundPsSrv);
        InvalidateSrvWord(64, ref _psSrvNonNullHi, _boundPsSrv);
    }

    internal void InvalidateSrv(DeviceContext? dc, ShaderResourceView srv) =>
        InvalidateSrv(dc, srv, srv.NativePointer);

    internal void InvalidateSrv(DeviceContext? dc, ShaderResourceView srv, nint ptr)
    {
        InvalidateMatchingSrvWord(dc?.VertexShader, 0, ref _vsSrvDirtyLo, ref _vsSrvNonNullLo, _desiredVsSrv, _boundVsSrv, srv, ptr, ref VsSrvCalls);
        InvalidateMatchingSrvWord(dc?.VertexShader, 64, ref _vsSrvDirtyHi, ref _vsSrvNonNullHi, _desiredVsSrv, _boundVsSrv, srv, ptr, ref VsSrvCalls);
        InvalidateMatchingSrvWord(dc?.PixelShader, 0, ref _psSrvDirtyLo, ref _psSrvNonNullLo, _desiredPsSrv, _boundPsSrv, srv, ptr, ref PsSrvCalls);
        InvalidateMatchingSrvWord(dc?.PixelShader, 64, ref _psSrvDirtyHi, ref _psSrvNonNullHi, _desiredPsSrv, _boundPsSrv, srv, ptr, ref PsSrvCalls);
    }

    internal void InvalidateShaderState()
    {
        _boundVs = ResourceHandle.Unknown;
        _boundGs = ResourceHandle.Unknown;
        _boundPs = ResourceHandle.Unknown;
        _boundInputLayout = ResourceHandle.Unknown;
        FillUnknown(_boundVsCb);
        FillUnknown(_boundGsCb);
        FillUnknown(_boundPsCb);
    }

    internal void InvalidateAll()
    {
        InvalidateShaderState();
        _boundIndexBuffer = ResourceHandle.Unknown;
        _boundTopology = -1;
        FillUnknown(_boundVsSrv);
        FillUnknown(_boundPsSrv);
        FillUnknown(_boundVsSampler);
        FillUnknown(_boundPsSampler);
        Array.Clear(_desiredVsSrv);
        Array.Clear(_desiredPsSrv);
        Array.Clear(_desiredVsSampler);
        Array.Clear(_desiredPsSampler);
        _vsSrvDirtyLo = 0;
        _vsSrvDirtyHi = 0;
        _vsSrvNonNullLo = 0;
        _vsSrvNonNullHi = 0;
        _psSrvDirtyLo = 0;
        _psSrvDirtyHi = 0;
        _psSrvNonNullLo = 0;
        _psSrvNonNullHi = 0;
        _vsSamplerDirty = 0;
        _psSamplerDirty = 0;
    }

    private void SetConstantBuffers(CommonShaderStage stage, ResourceHandle[] bound, D3DBuffer[]? buffers, ref int callCounter)
    {
        if (buffers == null || buffers.Length == 0) return;
        int count = buffers.Length;
        if (count > CbSlotCount)
        {
            stage.SetConstantBuffers(0, buffers);
            for (int i = 0; i < CbSlotCount; i++)
            {
                D3DBuffer? b = buffers[i];
                bound[i] = new ResourceHandle(b, b?.NativePointer ?? 0);
            }
            callCounter++;
            return;
        }

        int first = -1, last = -1;
        for (int i = 0; i < count; i++)
        {
            D3DBuffer? b = buffers[i];
            nint ptr = b?.NativePointer ?? 0;
            if (!bound[i].Matches(b, ptr))
            {
                if (first < 0) first = i;
                last = i;
            }
        }
        if (first < 0) return;

        int span = last - first + 1;
        if (span == 1)
        {
            D3DBuffer? b = buffers[first];
            stage.SetConstantBuffer(first, b);
            bound[first] = new ResourceHandle(b, b?.NativePointer ?? 0);
        }
        else if (first == 0 && span == count)
        {
            stage.SetConstantBuffers(0, count, buffers);
            for (int i = 0; i < count; i++)
            {
                D3DBuffer? b = buffers[i];
                bound[i] = new ResourceHandle(b, b?.NativePointer ?? 0);
            }
        }
        else
        {
            for (int i = 0; i < span; i++) _cbScratch[i] = buffers[first + i];
            try
            {
                stage.SetConstantBuffers(first, span, _cbScratch);
            }
            finally
            {
                Array.Clear(_cbScratch, 0, span);
            }
            for (int i = first; i <= last; i++)
            {
                D3DBuffer? b = buffers[i];
                bound[i] = new ResourceHandle(b, b?.NativePointer ?? 0);
            }
        }
        callCounter++;
    }

    private void CommitSrvWord(
        CommonShaderStage stage,
        int slotBase,
        ref ulong dirtyWord,
        ref ulong nonNullWord,
        ResourceHandle[] desired,
        ResourceHandle[] bound,
        ref int callCounter)
    {
        ulong pending = dirtyWord;
        while (pending != 0)
        {
            int bit = System.Numerics.BitOperations.TrailingZeroCount(pending);
            int runLen = System.Numerics.BitOperations.TrailingZeroCount(~(pending >> bit));
            int nextBit = bit + runLen;
            pending = nextBit < 64 ? pending & (~0UL << nextBit) : 0UL;

            int startSlot = slotBase + bit;
            if (runLen == 1)
            {
                ResourceHandle target = desired[startSlot];
                stage.SetShaderResource(startSlot, (ShaderResourceView?)target.Obj);
                bound[startSlot] = target;
                SetBit(ref nonNullWord, bit, target.Ptr != 0);
                dirtyWord &= ~(1UL << bit);
            }
            else
            {
                for (int i = 0; i < runLen; i++)
                    _srvScratch[i] = (ShaderResourceView?)desired[startSlot + i].Obj;
                try
                {
                    stage.SetShaderResources(startSlot, runLen, _srvScratch);
                }
                finally
                {
                    Array.Clear(_srvScratch, 0, runLen);
                }
                for (int i = 0; i < runLen; i++)
                {
                    ResourceHandle target = desired[startSlot + i];
                    bound[startSlot + i] = target;
                    SetBit(ref nonNullWord, bit + i, target.Ptr != 0);
                }
                ulong runMask = runLen == 64 ? ~0UL : ((1UL << runLen) - 1UL) << bit;
                dirtyWord &= ~runMask;
            }
            callCounter++;
        }
    }

    private void CommitSamplers(
        CommonShaderStage stage,
        ref uint dirtyWord,
        ResourceHandle[] desired,
        ResourceHandle[] bound,
        ref int callCounter)
    {
        uint pending = dirtyWord;
        while (pending != 0)
        {
            int bit = System.Numerics.BitOperations.TrailingZeroCount(pending);
            int runLen = System.Numerics.BitOperations.TrailingZeroCount(~(pending >> bit));
            int nextBit = bit + runLen;
            pending = nextBit < 32 ? pending & (~0u << nextBit) : 0u;

            if (runLen == 1)
            {
                ResourceHandle target = desired[bit];
                stage.SetSampler(bit, (SamplerState?)target.Obj);
                bound[bit] = target;
                dirtyWord &= ~(1u << bit);
            }
            else
            {
                for (int i = 0; i < runLen; i++)
                    _samplerScratch[i] = (SamplerState?)desired[bit + i].Obj;
                try
                {
                    stage.SetSamplers(bit, runLen, _samplerScratch);
                }
                finally
                {
                    Array.Clear(_samplerScratch, 0, runLen);
                }
                for (int i = 0; i < runLen; i++)
                    bound[bit + i] = desired[bit + i];
                uint runMask = ((1u << runLen) - 1u) << bit;
                dirtyWord &= ~runMask;
            }
            callCounter++;
        }
    }

    private static void InvalidateSrvWord(int slotBase, ref ulong nonNullWord, ResourceHandle[] bound)
    {
        ulong mask = nonNullWord;
        if (mask == 0) return;
        nonNullWord = 0;
        while (mask != 0)
        {
            int bit = System.Numerics.BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;
            bound[slotBase + bit] = ResourceHandle.Unknown;
        }
    }

    private static void InvalidateMatchingSrvWord(
        CommonShaderStage? stage,
        int slotBase,
        ref ulong dirtyWord,
        ref ulong nonNullWord,
        ResourceHandle[] desired,
        ResourceHandle[] bound,
        ShaderResourceView srv,
        nint ptr,
        ref int callCounter)
    {
        ulong active = nonNullWord | dirtyWord;
        while (active != 0)
        {
            int bit = System.Numerics.BitOperations.TrailingZeroCount(active);
            active &= active - 1;
            int slot = slotBase + bit;
            bool boundMatches = bound[slot].MatchesResource(srv, ptr);
            bool desiredMatches = desired[slot].MatchesResource(srv, ptr);
            if (!boundMatches && !desiredMatches) continue;

            if (boundMatches && desired[slot].Ptr == 0 && stage != null)
            {
                // Deferred unbind was still keeping this SRV attached to D3D11; release it before disposal/resize.
                stage.SetShaderResource(slot, null);
                bound[slot] = ResourceHandle.Null;
                nonNullWord &= ~(1UL << bit);
                dirtyWord &= ~(1UL << bit);
                callCounter++;
            }
            else
            {
                if (boundMatches)
                {
                    bound[slot] = ResourceHandle.Unknown;
                    nonNullWord &= ~(1UL << bit);
                }
                if (desiredMatches)
                {
                    desired[slot] = ResourceHandle.Null;
                    dirtyWord &= ~(1UL << bit);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetSrvBit(ref ulong lo, ref ulong hi, int slot, bool value)
    {
        if (slot < 64) SetBit(ref lo, slot, value);
        else SetBit(ref hi, slot - 64, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetBit(ref ulong word, int bit, bool value)
    {
        ulong mask = 1UL << bit;
        if (value) word |= mask;
        else word &= ~mask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetSamplerBit(ref uint word, int slot, bool value)
    {
        uint mask = 1u << slot;
        if (value) word |= mask;
        else word &= ~mask;
    }

    private static ResourceHandle[] CreateUnknown(int count)
    {
        var arr = new ResourceHandle[count];
        FillUnknown(arr);
        return arr;
    }

    private static void FillUnknown(ResourceHandle[] arr) => Array.Fill(arr, ResourceHandle.Unknown);

    /// <summary>
    /// Binds <c>InputAssemblerStage.SetIndexBuffer(buffer, Format.R16_UInt, 0)</c> without requiring a compile-time
    /// reference to <c>SharpDX.DXGI.dll</c> in <c>UnofficialPatch.csproj</c>.
    /// </summary>
    private static Action<InputAssemblerStage, D3DBuffer?> BuildSetIndexBufferR16()
    {
        MethodInfo method = typeof(InputAssemblerStage).GetMethod("SetIndexBuffer", BindingFlags.Public | BindingFlags.Instance)
            ?? throw new MissingMethodException(nameof(InputAssemblerStage), "SetIndexBuffer");
        Type formatType = method.GetParameters()[1].ParameterType;
        int r16UInt = Convert.ToInt32(Enum.Parse(formatType, "R16_UInt"), CultureInfo.InvariantCulture);
        var dm = new DynamicMethod("SetIndexBufferR16", typeof(void), [typeof(InputAssemblerStage), typeof(D3DBuffer)], typeof(D3D11ContextState).Module, skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4, r16UInt);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Callvirt, method);
        il.Emit(OpCodes.Ret);
        return dm.CreateDelegate<Action<InputAssemblerStage, D3DBuffer?>>();
    }
}
