using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Halfling.Geometry;
using Halfling.Graphics;
using Halfling.Graphics.D3D11;
using Halfling.Performance;
using Halfling.Windows.D3D11;
using HarmonyLib;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Xunit;
using D3DBuffer = SharpDX.Direct3D11.Buffer;
using D3DDevice = SharpDX.Direct3D11.Device;

namespace UnofficialPatch.Tests;

[Collection("Harmony")]
public sealed class D3D11StateCacheTests : IDisposable
{
    private const string MinimalHlsl = """
        float _scale;
        Texture2D _texture;
        SamplerState _texture_SS;
        struct VS_IN
        {
            float3 pos : POSITION0;
            float4 color : COLOR0;
            float2 uv : TEXCOORD0;
        };
        struct PS_IN
        {
            float4 pos : SV_POSITION;
            float4 color : COLOR0;
            float2 uv : TEXCOORD0;
        };
        PS_IN vs(VS_IN input)
        {
            PS_IN o;
            o.pos = float4(input.pos * _scale, 1.0);
            o.color = input.color;
            o.uv = input.uv;
            return o;
        }
        float4 ps(PS_IN input) : SV_TARGET
        {
            return _texture.Sample(_texture_SS, input.uv) * input.color;
        }
        """;

    private readonly Warp _warp = new();

    public void Dispose() => _warp.Dispose();

    [Fact]
    public void KillSwitchDisablesOnlyOnZero()
    {
        Assert.False(D3D11StateCache.IsRequested("0"));
        Assert.True(D3D11StateCache.IsRequested(null));
        Assert.True(D3D11StateCache.IsRequested("1"));
        Assert.Equal(D3D11StateCache.Requested ? D3D11StateCache.AllPatches.Length : 0, D3D11StateCache.Patches.Length);
    }

    [Fact]
    public void NativeContractsAndIlPinsMatchHalflingPlatformWdx()
    {
        D3D11StateCache.ValidateNative();

        // Ensure zero target overlap with ShaderConstantBoxing.
        HashSet<(Module, int)> boxingTargets = ShaderConstantBoxing.Targets.Select(m => (m.Module, m.MetadataToken)).ToHashSet();
        foreach ((MethodBase target, _) in D3D11StateCache.AllPatches)
            Assert.DoesNotContain((target.Module, target.MetadataToken), boxingTargets);

        // Verify all 8 OnCurrent*ConstantChanged transpilers match pinned IL and reject mutated IL.
        foreach ((MethodInfo target, _) in D3D11StateCache.ConstantChangedTargets)
        {
            List<CodeInstruction> original = PatchProcessor.GetOriginalInstructions(target);
            List<CodeInstruction> patched = D3D11StateCache.ConstantDirtyTranspiler.Transpiler(original, target).ToList();
            Assert.Single(patched, ci => ci.operand is MethodInfo { DeclaringType.Name: nameof(D3D11StateCache), Name: nameof(D3D11StateCache.MarkConstantBufferDirtyIfNeeded) });
            Assert.DoesNotContain(patched, ci => ci.opcode == OpCodes.Stfld && ci.operand is FieldInfo { Name: "_dirty" });

            List<CodeInstruction> mutated = PatchProcessor.GetOriginalInstructions(target);
            mutated.Insert(0, new CodeInstruction(OpCodes.Nop));
            Assert.Throws<InvalidOperationException>(() => D3D11StateCache.ConstantDirtyTranspiler.Transpiler(mutated, target).ToList());
        }
    }

    [Fact]
    public void ResourceHandleDefeatsAbaPointerReuseAndUnknownMatchesNothing()
    {
        var first = new object();
        var second = new object();
        const nint sameAddress = 0x12340000;

        var bound = new ResourceHandle(first, sameAddress);
        Assert.True(bound.Matches(first, sameAddress));
        Assert.False(bound.Matches(second, sameAddress)); // ABA: distinct managed wrapper at same COM address
        Assert.False(bound.Matches(first, 0)); // disposed in-place (zeroed NativePointer)
        Assert.False(bound.Matches(null, 0));

        Assert.False(ResourceHandle.Unknown.Matches(null, 0));
        Assert.False(ResourceHandle.Unknown.Matches(first, sameAddress));
        Assert.True(ResourceHandle.Null.Matches(null, 0));
        Assert.False(ResourceHandle.Null.Matches(first, 0));
    }

    [Fact]
    public void WarpSrvAndSamplerRedundantBindsAreSkippedAndDifferingApplied()
    {
        DeviceContext dc = _warp.Device.ImmediateContext;
        var state = new D3D11ContextState();
        using Texture2D texA = _warp.CreateTexture(BindFlags.ShaderResource);
        using Texture2D texB = _warp.CreateTexture(BindFlags.ShaderResource);
        using Texture2D texC = _warp.CreateTexture(BindFlags.ShaderResource);
        using var srvA = new ShaderResourceView(_warp.Device, texA);
        using var srvB = new ShaderResourceView(_warp.Device, texB);
        using var srvC = new ShaderResourceView(_warp.Device, texC);
        using SamplerState sampA = _warp.CreateSampler(Filter.MinMagMipLinear);
        using SamplerState sampB = _warp.CreateSampler(Filter.MinMagPointMipLinear);

        // Initial bind across contiguous slots 0..1 batches into 1 SRV call + 1 sampler call.
        state.SetDesiredPsSrv(dc, 0, srvA);
        state.SetDesiredPsSrv(dc, 1, srvB);
        state.SetDesiredPsSampler(dc, 0, sampA);
        state.SetDesiredPsSampler(dc, 1, sampB);
        Assert.True(state.HasPendingBindings);
        state.CommitPendingBindings(dc);
        Assert.False(state.HasPendingBindings);
        Assert.Equal(1, state.PsSrvCalls);
        Assert.Equal(1, state.PsSamplerCalls);
        AssertPsSrvs(dc, 0, [srvA, srvB]);
        AssertPsSamplers(dc, 0, [sampA, sampB]);

        // Shader switch pattern: UnbindTexture sets null, RefreshShaderConstants rebinds identical SRVs/samplers -> 0 D3D11 calls.
        state.SetDesiredPsSrv(dc, 0, null);
        state.SetDesiredPsSrv(dc, 1, null);
        state.SetDesiredPsSampler(dc, 0, null);
        state.SetDesiredPsSampler(dc, 1, null);
        Assert.True(state.HasPendingBindings);
        state.SetDesiredPsSrv(dc, 0, srvA);
        state.SetDesiredPsSrv(dc, 1, srvB);
        state.SetDesiredPsSampler(dc, 0, sampA);
        state.SetDesiredPsSampler(dc, 1, sampB);
        Assert.False(state.HasPendingBindings);
        state.CommitPendingBindings(dc);
        Assert.Equal(1, state.PsSrvCalls);
        Assert.Equal(1, state.PsSamplerCalls);
        AssertPsSrvs(dc, 0, [srvA, srvB]);
        AssertPsSamplers(dc, 0, [sampA, sampB]);

        // Differing bind on slot 1 only -> exactly 1 SRV call + 1 sampler call, slot 0 untouched.
        state.SetDesiredPsSrv(dc, 1, srvC);
        state.SetDesiredPsSampler(dc, 1, sampA);
        state.CommitPendingBindings(dc);
        Assert.Equal(2, state.PsSrvCalls);
        Assert.Equal(2, state.PsSamplerCalls);
        AssertPsSrvs(dc, 0, [srvA, srvC]);
        AssertPsSamplers(dc, 0, [sampA, sampA]);

        // VS stage including high SRV slots (>= 64, exercising dirtyHi bitmask).
        state.SetDesiredVsSrv(dc, 65, srvA);
        state.SetDesiredVsSrv(dc, 66, srvB);
        state.SetDesiredVsSampler(dc, 3, sampB);
        state.CommitPendingBindings(dc);
        Assert.Equal(1, state.VsSrvCalls);
        Assert.Equal(1, state.VsSamplerCalls);
        AssertVsSrvs(dc, 65, [srvA, srvB]);
        AssertVsSamplers(dc, 3, [sampB]);

        // Redundant VS high-slot rebind skipped.
        state.SetDesiredVsSrv(dc, 65, null);
        state.SetDesiredVsSrv(dc, 65, srvA);
        state.CommitPendingBindings(dc);
        Assert.Equal(1, state.VsSrvCalls);
    }

    [Fact]
    public void WarpOmSetRenderTargetsInvalidatesConflictingSrvsAndFlushesDeferredUnbinds()
    {
        DeviceContext dc = _warp.Device.ImmediateContext;
        var state = new D3D11ContextState();
        using Texture2D rtTex = _warp.CreateTexture(BindFlags.ShaderResource | BindFlags.RenderTarget);
        using Texture2D backTex = _warp.CreateTexture(BindFlags.RenderTarget);
        using Texture2D otherTex = _warp.CreateTexture(BindFlags.ShaderResource);
        using var rtSrv = new ShaderResourceView(_warp.Device, rtTex);
        using var rtRtv = new RenderTargetView(_warp.Device, rtTex);
        using var backRtv = new RenderTargetView(_warp.Device, backTex);
        using var otherSrv = new ShaderResourceView(_warp.Device, otherTex);

        // Bind rtSrv (slot 0) and otherSrv (slot 1) on PS.
        dc.OutputMerger.SetTargets(backRtv);
        state.SetDesiredPsSrv(dc, 0, rtSrv);
        state.SetDesiredPsSrv(dc, 1, otherSrv);
        state.CommitPendingBindings(dc);
        Assert.Equal(1, state.PsSrvCalls);
        AssertPsSrvs(dc, 0, [rtSrv, otherSrv]);

        // OMSetRenderTargets binds rtRtv: D3D11 runtime automatically unbinds conflicting PS slot 0 to null!
        state.FlushPendingSrvs(dc);
        dc.OutputMerger.SetTargets(rtRtv);
        state.InvalidateBoundSrvs();
        AssertPsSrvs(dc, 0, [null, otherSrv]); // proves WARP D3D11 really unbound slot 0

        // Switch back to backRtv and rebind rtSrv on slot 0: must NOT be falsely skipped by cache!
        dc.OutputMerger.SetTargets(backRtv);
        state.InvalidateBoundSrvs();
        state.SetDesiredPsSrv(dc, 0, rtSrv);
        state.CommitPendingBindings(dc);
        Assert.Equal(2, state.PsSrvCalls);
        AssertPsSrvs(dc, 0, [rtSrv, otherSrv]);

        // Deferred unbind before OMSetRenderTargets: FlushPendingSrvs must clear slot 0 BEFORE SetTargets runs.
        state.SetDesiredPsSrv(dc, 0, null);
        Assert.True(state.HasPendingSrvs);
        state.FlushPendingSrvs(dc);
        Assert.False(state.HasPendingSrvs);
        AssertPsSrvs(dc, 0, [null, otherSrv]);
        dc.OutputMerger.SetTargets(rtRtv);
        state.InvalidateBoundSrvs();
        AssertPsSrvs(dc, 0, [null, otherSrv]);
    }

    [Fact]
    public void WarpTextureDisposalOrResizeUnbindsDeferredSrvAndInvalidatesCache()
    {
        DeviceContext dc = _warp.Device.ImmediateContext;
        var state = new D3D11ContextState();
        using Texture2D texA = _warp.CreateTexture(BindFlags.ShaderResource);
        using Texture2D texB = _warp.CreateTexture(BindFlags.ShaderResource);
        using var srvA = new ShaderResourceView(_warp.Device, texA);
        using var srvB = new ShaderResourceView(_warp.Device, texB);

        // Bind srvA, then defer unbind (srvA is still attached to D3D11 context until commit/flush).
        state.SetDesiredPsSrv(dc, 0, srvA);
        state.CommitPendingBindings(dc);
        state.SetDesiredPsSrv(dc, 0, null);
        AssertPsSrvs(dc, 0, [srvA]); // still deferred on context

        // InvalidateSrv (called by D3D11Texture/D3D11RenderTarget Dispose/Resize/Reload) immediately unbinds it.
        state.InvalidateSrv(dc, srvA);
        Assert.False(state.HasPendingSrvs);
        AssertPsSrvs(dc, 0, [null]);

        // Rebind srvB, then invalidate while still desired (e.g. Reload while bound) -> next bind must not skip.
        state.SetDesiredPsSrv(dc, 0, srvB);
        state.CommitPendingBindings(dc);
        int callsBefore = state.PsSrvCalls;
        state.InvalidateSrv(dc, srvB);
        state.SetDesiredPsSrv(dc, 0, srvB);
        state.CommitPendingBindings(dc);
        Assert.Equal(callsBefore + 1, state.PsSrvCalls);
        AssertPsSrvs(dc, 0, [srvB]);
    }

    [Fact]
    public void WarpShadersConstantBuffersAndInputAssemblerCacheAndInvalidate()
    {
        DeviceContext dc = _warp.Device.ImmediateContext;
        var state = new D3D11ContextState();
        using var shaderA = new D3D11Shader(_warp.Gfx, Encoding.ASCII.GetBytes(MinimalHlsl), "vs", "ps", "gs", null);
        using var shaderB = new D3D11Shader(_warp.Gfx, Encoding.ASCII.GetBytes(MinimalHlsl), "vs", "ps", "gs", null);
        using D3DBuffer cbExtra = _warp.CreateConstantBuffer(16);
        using D3DBuffer ib0 = _warp.CreateIndexBuffer(16);
        using D3DBuffer ib1 = _warp.CreateIndexBuffer(16);

        // Shaders + null GS + constant buffers.
        state.SetVertexShader(dc, shaderA._vertShader);
        state.SetPixelShader(dc, shaderA._pixShader);
        state.SetGeometryShader(dc, null);
        state.SetGeometryConstantBuffers(dc, null); // empty -> 0 calls
        state.SetVertexConstantBuffers(dc, [shaderA._vertBuffers[0], cbExtra]);
        Assert.Equal(1, state.VsSetCalls);
        Assert.Equal(1, state.PsSetCalls);
        Assert.Equal(1, state.GsSetCalls);
        Assert.Equal(0, state.GsCbCalls);
        Assert.Equal(1, state.VsCbCalls);

        // Redundant binds skipped.
        state.SetVertexShader(dc, shaderA._vertShader);
        state.SetPixelShader(dc, shaderA._pixShader);
        state.SetGeometryShader(dc, null);
        state.SetVertexConstantBuffers(dc, [shaderA._vertBuffers[0], cbExtra]);
        state.SetVertexConstantBuffers(dc, [shaderA._vertBuffers[0]]); // shorter prefix matching slot 0
        Assert.Equal(1, state.VsSetCalls);
        Assert.Equal(1, state.PsSetCalls);
        Assert.Equal(1, state.GsSetCalls);
        Assert.Equal(1, state.VsCbCalls);
        AssertVsCbs(dc, 0, [shaderA._vertBuffers[0], cbExtra]);

        // Differing slot 0 only -> 1 call, slot 1 preserved.
        state.SetVertexConstantBuffers(dc, [shaderB._vertBuffers[0], cbExtra]);
        Assert.Equal(2, state.VsCbCalls);
        AssertVsCbs(dc, 0, [shaderB._vertBuffers[0], cbExtra]);

        // InputLayout, PrimitiveTopology, IndexBuffer.
        MultiPrimitiveInfo mpi = MultiPrimitiveInfo.Instances<Quad>.Instance;
        InputLayout layoutA = shaderA.GetInputLayout(_warp.Device, mpi);
        InputLayout layoutB = shaderB.GetInputLayout(_warp.Device, mpi);
        state.SetInputLayout(dc, layoutA);
        state.SetInputLayout(dc, layoutA);
        state.SetPrimitiveTopology(dc, PrimitiveTopology.TriangleList);
        state.SetPrimitiveTopology(dc, PrimitiveTopology.TriangleList);
        state.SetIndexBuffer(dc, ib0);
        state.SetIndexBuffer(dc, ib0);
        Assert.Equal(1, state.InputLayoutCalls);
        Assert.Equal(1, state.TopologyCalls);
        Assert.Equal(1, state.IndexBufferCalls);

        state.SetInputLayout(dc, layoutB);
        state.SetPrimitiveTopology(dc, PrimitiveTopology.LineList);
        state.SetIndexBuffer(dc, ib1);
        Assert.Equal(2, state.InputLayoutCalls);
        Assert.Equal(2, state.TopologyCalls);
        Assert.Equal(2, state.IndexBufferCalls);
        using (InputLayout? gotLayout = dc.InputAssembler.InputLayout)
            Assert.Equal(layoutB.NativePointer, gotLayout?.NativePointer ?? 0);
        Assert.Equal(PrimitiveTopology.LineList, dc.InputAssembler.PrimitiveTopology);
        dc.InputAssembler.GetIndexBuffer(out D3DBuffer? gotIb, out Format gotFmt, out int gotOff);
        using (gotIb)
        {
            Assert.Equal(ib1.NativePointer, gotIb?.NativePointer ?? 0);
            Assert.Equal(Format.R16_UInt, gotFmt);
            Assert.Equal(0, gotOff);
        }

        // Shader disposal invalidation forces shader/CB/InputLayout rebind while keeping topology/IB.
        state.InvalidateShaderState();
        state.SetInputLayout(dc, layoutB);
        state.SetPrimitiveTopology(dc, PrimitiveTopology.LineList);
        state.SetIndexBuffer(dc, ib1);
        Assert.Equal(3, state.InputLayoutCalls);
        Assert.Equal(2, state.TopologyCalls);
        Assert.Equal(2, state.IndexBufferCalls);
    }

    [Fact]
    public void WarpDirtyConstantBufferUpdatesPropagateImmediatelyWhileUnchangedSkipDirtyFlag() => WithActive(() =>
    {
        using var shader = new D3D11Shader(_warp.Gfx, Encoding.ASCII.GetBytes(MinimalHlsl), "vs", "ps", "gs", null);
        var scaleConst = (D3D11Shader.D3D11BufferConstant)shader.GetConstant(
            ShaderConstantID.Allocate("_scale", ShaderConstantType.Float), ShaderConstantType.Float);
        D3D11Shader.CBufferState cbuf = scaleConst._bufState;

        Action<D3D11GraphicsManager, ShaderConstant, float> onFloatChanged = CompileFloatConstantChanged();

        // Establish a guaranteed clean GPU baseline (write two distinct values so uninitialized CBuffer memory cannot match both).
        onFloatChanged(_warp.Gfx, scaleConst, 2.0f);
        onFloatChanged(_warp.Gfx, scaleConst, 1.5f);
        shader.UpdateDirtyBuffers(_warp.Gfx.Context);
        _warp.Gfx._dirty = 0;
        Assert.False(cbuf.IsDirty);
        Assert.Equal(1.5f, _warp.ReadFloat(cbuf.Buffer));

        // Writing the EXACT SAME value must NOT set DirtyFlags.ConstantBuffers!
        onFloatChanged(_warp.Gfx, scaleConst, 1.5f);
        Assert.False(cbuf.IsDirty);
        Assert.Equal((D3D11GraphicsManager.DirtyFlags)0, _warp.Gfx._dirty & D3D11GraphicsManager.DirtyFlags.ConstantBuffers);

        // Writing a DIFFERENT value MUST mark cbuf dirty and set DirtyFlags.ConstantBuffers immediately!
        onFloatChanged(_warp.Gfx, scaleConst, 3.25f);
        Assert.True(cbuf.IsDirty);
        Assert.NotEqual((D3D11GraphicsManager.DirtyFlags)0, _warp.Gfx._dirty & D3D11GraphicsManager.DirtyFlags.ConstantBuffers);
        shader.UpdateDirtyBuffers(_warp.Gfx.Context);
        Assert.False(cbuf.IsDirty);
        Assert.Equal(3.25f, _warp.ReadFloat(cbuf.Buffer));

        // Switching to a shader whose CBuffer is already dirty must restore DirtyFlags.ConstantBuffers in BindToContextPatch.
        onFloatChanged(_warp.Gfx, scaleConst, 7.5f);
        Assert.True(cbuf.IsDirty);
        _warp.Gfx._dirty = 0;
        Assert.False(D3D11StateCache.BindToContextPatch.Prefix(shader, _warp.Gfx.Context));
        Assert.NotEqual((D3D11GraphicsManager.DirtyFlags)0, _warp.Gfx._dirty & D3D11GraphicsManager.DirtyFlags.ConstantBuffers);
        shader.UpdateDirtyBuffers(_warp.Gfx.Context);
        Assert.Equal(7.5f, _warp.ReadFloat(cbuf.Buffer));
    });

    [Fact]
    public void WarpShaderSwitchPreservesBindCountAndForeignOwnerFallsBackToVanilla() => WithActive(() =>
    {
        DeviceContext dc = _warp.Gfx.Context;
        using var shaderA = new D3D11Shader(_warp.Gfx, Encoding.ASCII.GetBytes(MinimalHlsl), "vs", "ps", "gs", null);
        using var shaderB = new D3D11Shader(_warp.Gfx, Encoding.ASCII.GetBytes(MinimalHlsl), "vs", "ps", "gs", null);
        var tcA = (D3D11Shader.D3D11TextureConstant)shaderA.GetConstant(
            ShaderConstantID.Allocate("_texture", ShaderConstantType.Texture), ShaderConstantType.Texture);
        var tcB = (D3D11Shader.D3D11TextureConstant)shaderB.GetConstant(
            ShaderConstantID.Allocate("_texture", ShaderConstantType.Texture), ShaderConstantType.Texture);

        using Texture2D tex = _warp.CreateTexture(BindFlags.ShaderResource);
        using var srv = new ShaderResourceView(_warp.Device, tex);
        using SamplerState samp = _warp.CreateSampler(Filter.MinMagMipLinear);
        var fakeTex = new TestTexture(srv, samp);

        // Bind on shader A and commit via UpdateDirtyStatesPatch.
        Assert.False(D3D11StateCache.UpdateTexturePatch.Prefix(tcA, _warp.Gfx, dc, fakeTex));
        Assert.Equal(1, fakeTex.BindCount);
        Assert.NotEqual((D3D11GraphicsManager.DirtyFlags)0, _warp.Gfx._dirty & D3D11StateCache.PendingBindingsFlag);
        D3D11StateCache.UpdateDirtyStatesPatch.Postfix(_warp.Gfx);
        D3D11ContextState state = D3D11StateCache.GetState(_warp.Gfx);
        Assert.Equal(1, state.PsSrvCalls);
        Assert.Equal(1, state.PsSamplerCalls);
        AssertPsSrvs(dc, 0, [srv]);

        // Switch from shader A to shader B with the SAME texture: bindCount decrements then increments, 0 new D3D11 calls!
        Assert.False(D3D11StateCache.UnbindTexturePatch.Prefix(tcA, _warp.Gfx, dc));
        Assert.Equal(0, fakeTex.BindCount);
        Assert.False(D3D11StateCache.UpdateTexturePatch.Prefix(tcB, _warp.Gfx, dc, fakeTex));
        Assert.Equal(1, fakeTex.BindCount);
        D3D11StateCache.UpdateDirtyStatesPatch.Postfix(_warp.Gfx);
        Assert.Equal(1, state.PsSrvCalls);
        Assert.Equal(1, state.PsSamplerCalls);
        AssertPsSrvs(dc, 0, [srv]);

        // Foreign Harmony owner pauses cache: Prefix drains pending unbinds, invalidates state, and returns true (vanilla).
        Assert.False(D3D11StateCache.UnbindTexturePatch.Prefix(tcB, _warp.Gfx, dc));
        Assert.Equal(0, fakeTex.BindCount);
        Assert.True(state.HasPendingSrvs);
        D3D11StateCache.SetForeign("test foreign owner");
        try
        {
            Assert.False(D3D11StateCache.Active);
            Assert.True(D3D11StateCache.UpdateTexturePatch.Prefix(tcA, _warp.Gfx, dc, fakeTex));
            Assert.False(state.HasPendingBindings);
            AssertPsSrvs(dc, 0, [null]); // pending unbind was flushed cleanly before falling back to vanilla!
        }
        finally
        {
            D3D11StateCache.SetForeign(null);
        }

        // Cleanup state entry for this manager.
        D3D11StateCache.RemoveState(_warp.Gfx);
        Assert.False(D3D11StateCache.TryGetState(_warp.Gfx, out _));
    });

    [Fact]
    public void WarpRenderTargetResizePreservesPendingSrvOnNoOpAndInvalidatesOnRealResize() => WithHarmonyPatches(
        [
            (typeof(D3D11Shader.D3D11TextureConstant), "UpdateTexture", null, typeof(D3D11StateCache.UpdateTexturePatch)),
            (typeof(D3D11Shader.D3D11TextureConstant), "UnbindTexture", null, typeof(D3D11StateCache.UnbindTexturePatch)),
            (typeof(D3D11RenderTarget), "Resize", [typeof(IntVector2?), typeof(int?), typeof(bool)], typeof(D3D11StateCache.RenderTargetMutatePatch)),
        ],
        () =>
        {
            DeviceContext dc = _warp.Gfx.Context;
            using var shader = new D3D11Shader(_warp.Gfx, Encoding.ASCII.GetBytes(MinimalHlsl), "vs", "ps", "gs", null);
            var tc = (D3D11Shader.D3D11TextureConstant)shader.GetConstant(
                ShaderConstantID.Allocate("_texture", ShaderConstantType.Texture), ShaderConstantType.Texture);
            using var rt = new D3D11RenderTarget(_warp.Gfx, new IntVector2(4, 4), depthStencil: false, mipLevels: 1);

            // Queue pending RT SRV + sampler bind (not yet committed to D3D11).
            tc.UpdateTexture(_warp.Gfx, dc, rt);
            D3D11ContextState state = D3D11StateCache.GetState(_warp.Gfx);
            Assert.True(state.HasPendingBindings);
            AssertPsSrvs(dc, 0, [null]);
            ShaderResourceView srvBefore = rt._resourceView;
            nint ptrBefore = srvBefore.NativePointer;

            // No-op Resize(null, null, false): SRV is unchanged and D3D11 slot MUST hold that SRV (identical to vanilla).
            rt.Resize(null, null, false);
            Assert.True(ReferenceEquals(rt._resourceView, srvBefore));
            Assert.Equal(ptrBefore, rt._resourceView.NativePointer);
            Assert.False(state.HasPendingBindings);
            AssertPsSrvs(dc, 0, [srvBefore]);
            AssertPsSamplers(dc, 0, [((ID3D11Texture)rt).GetSamplerState()]);

            // Deferred unbind followed by real Resize(8x8): stale SRV is unbound from D3D11 before disposal.
            tc.UnbindTexture(_warp.Gfx, dc);
            Assert.True(state.HasPendingSrvs);
            AssertPsSrvs(dc, 0, [srvBefore]);
            rt.Resize(new IntVector2(8, 8), null, false);
            Assert.False(ReferenceEquals(rt._resourceView, srvBefore));
            AssertPsSrvs(dc, 0, [null]);

            // Rebind new 8x8 SRV, then perform real Resize(16x16) while still bound: stale cache entry is invalidated.
            tc.UpdateTexture(_warp.Gfx, dc, rt);
            ShaderResourceView srv8 = rt._resourceView;
            rt.Resize(new IntVector2(16, 16), null, false);
            Assert.False(ReferenceEquals(rt._resourceView, srv8));
            int callsBeforeUnbind = state.PsSrvCalls;
            tc.UnbindTexture(_warp.Gfx, dc);
            D3D11StateCache.UpdateDirtyStatesPatch.Postfix(_warp.Gfx);
            Assert.Equal(callsBeforeUnbind + 1, state.PsSrvCalls);
            AssertPsSrvs(dc, 0, [null]);

            // Rebinding binds the new 16x16 SRV cleanly.
            tc.UpdateTexture(_warp.Gfx, dc, rt);
            D3D11StateCache.UpdateDirtyStatesPatch.Postfix(_warp.Gfx);
            AssertPsSrvs(dc, 0, [rt._resourceView]);
        });

    [Fact]
    public void WarpTextureResizeAndReloadPreservePendingSrvOnNoOpAndInvalidateOnMutation() => WithHarmonyPatches(
        [
            (typeof(D3D11Shader.D3D11TextureConstant), "UpdateTexture", null, typeof(D3D11StateCache.UpdateTexturePatch)),
            (typeof(D3D11Shader.D3D11TextureConstant), "UnbindTexture", null, typeof(D3D11StateCache.UnbindTexturePatch)),
            (typeof(D3D11Texture), "Resize", [typeof(IntVector2?), typeof(int?), typeof(bool)], typeof(D3D11StateCache.TextureMutatePatch)),
            (typeof(D3D11Texture), "Reload", [typeof(TextureData)], typeof(D3D11StateCache.TextureMutatePatch)),
        ],
        () =>
        {
            DeviceContext dc = _warp.Gfx.Context;
            using var shader = new D3D11Shader(_warp.Gfx, Encoding.ASCII.GetBytes(MinimalHlsl), "vs", "ps", "gs", null);
            var tc = (D3D11Shader.D3D11TextureConstant)shader.GetConstant(
                ShaderConstantID.Allocate("_texture", ShaderConstantType.Texture), ShaderConstantType.Texture);
            var createParams = new Texture.CreationParameters(null, IntColor.Zero, false, false, CompressionFormat.None);
            using var tex = new D3D11Texture(_warp.Gfx, new TextureData(4, 4), ownsData: true, createParams, PerformanceMode.Static, new IntVector2(4, 4));

            // Pending bind + Resize while bound throws before disposal: SRV unchanged and slot STILL holds it (vanilla).
            tc.UpdateTexture(_warp.Gfx, dc, tex);
            D3D11ContextState state = D3D11StateCache.GetState(_warp.Gfx);
            ShaderResourceView srv0 = tex._resourceView;
            Assert.Throws<InvalidOperationException>(() => tex.Resize(null, null, true));
            Assert.True(ReferenceEquals(tex._resourceView, srv0));
            AssertPsSrvs(dc, 0, [srv0]);

            // Deferred unbind + no-op Resize(null, null, keepData: true): commits unbind, keeps SRV intact.
            tc.UnbindTexture(_warp.Gfx, dc);
            AssertPsSrvs(dc, 0, [srv0]);
            tex.Resize(null, null, true);
            Assert.True(ReferenceEquals(tex._resourceView, srv0));
            AssertPsSrvs(dc, 0, [null]);

            // Deferred unbind + real Resize(8x8, keepData: true): commits unbind before disposal and creates new SRV.
            tc.UpdateTexture(_warp.Gfx, dc, tex);
            D3D11StateCache.UpdateDirtyStatesPatch.Postfix(_warp.Gfx);
            tc.UnbindTexture(_warp.Gfx, dc);
            AssertPsSrvs(dc, 0, [srv0]);
            tex.Resize(new IntVector2(8, 8), null, true);
            ShaderResourceView srv8 = tex._resourceView;
            Assert.False(ReferenceEquals(srv8, srv0));
            AssertPsSrvs(dc, 0, [null]);

            // Pending bind + throwing Reload(null!) preserves SRV in D3D11 slot (identical to vanilla).
            tc.UpdateTexture(_warp.Gfx, dc, tex);
            Assert.True(state.HasPendingBindings);
            Assert.Throws<NullReferenceException>(() => tex.Reload(null!));
            Assert.True(ReferenceEquals(tex._resourceView, srv8));
            AssertPsSrvs(dc, 0, [srv8]);

            // Real Reload while bound invalidates stale SRV so subsequent unbind/rebind updates D3D11 cleanly.
            using var newData = new TextureData(8, 8);
            tex.Reload(newData);
            ShaderResourceView srvReloaded = tex._resourceView;
            Assert.False(ReferenceEquals(srvReloaded, srv8));
            int callsBeforeUnbind = state.PsSrvCalls;
            tc.UnbindTexture(_warp.Gfx, dc);
            D3D11StateCache.UpdateDirtyStatesPatch.Postfix(_warp.Gfx);
            Assert.Equal(callsBeforeUnbind + 1, state.PsSrvCalls);
            AssertPsSrvs(dc, 0, [null]);

            tc.UpdateTexture(_warp.Gfx, dc, tex);
            D3D11StateCache.UpdateDirtyStatesPatch.Postfix(_warp.Gfx);
            AssertPsSrvs(dc, 0, [srvReloaded]);
        });

    [Fact]
    public void WarpSwapChainResetCommitsPendingSamplersAndSrvsBeforeInvalidating() => WithHarmonyPatches(
        [
            (typeof(D3D11GraphicsManager), "OnSwapChainResizing", Type.EmptyTypes, typeof(D3D11StateCache.SwapChainResetPatch)),
        ],
        () =>
        {
            DeviceContext dc = _warp.Gfx.Context;
            D3D11ContextState state = D3D11StateCache.GetState(_warp.Gfx);
            using Texture2D texPs = _warp.CreateTexture(BindFlags.ShaderResource);
            using Texture2D texVs = _warp.CreateTexture(BindFlags.ShaderResource);
            using var srvPs = new ShaderResourceView(_warp.Device, texPs);
            using var srvVs = new ShaderResourceView(_warp.Device, texVs);
            using SamplerState sampPs = _warp.CreateSampler(Filter.MinMagMipPoint);
            using SamplerState sampVs = _warp.CreateSampler(Filter.MinMagPointMipLinear);

            // Prepare dummy backbuffer views consumed by OnSwapChainResizing().
            using Texture2D backTex = _warp.CreateTexture(BindFlags.RenderTarget);
            var dsTex = new Texture2D(_warp.Device, new Texture2DDescription
            {
                Width = 4,
                Height = 4,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.D24_UNorm_S8_UInt,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.DepthStencil,
            });
            _warp.SetField("_rtView", new RenderTargetView(_warp.Device, backTex));
            _warp.SetField("_depthStencil", dsTex);
            _warp.SetField("_dsView", new DepthStencilView(_warp.Device, dsTex));

            // Queue pending SRVs and pending samplers without committing.
            state.SetDesiredPsSrv(dc, 0, srvPs);
            state.SetDesiredVsSrv(dc, 0, srvVs);
            state.SetDesiredPsSampler(dc, 0, sampPs);
            state.SetDesiredVsSampler(dc, 0, sampVs);
            Assert.True(state.HasPendingBindings);
            AssertPsSamplers(dc, 0, [null]);
            AssertVsSamplers(dc, 0, [null]);

            // Run real OnSwapChainResizing (patched with SwapChainResetPatch): must commit BOTH SRVs and samplers before invalidating!
            MethodInfo onResizing = typeof(D3D11GraphicsManager).GetMethod("OnSwapChainResizing", BindingFlags.Instance | BindingFlags.NonPublic)!;
            onResizing.Invoke(_warp.Gfx, null);

            Assert.False(state.HasPendingBindings);
            AssertPsSrvs(dc, 0, [srvPs]);
            AssertVsSrvs(dc, 0, [srvVs]);
            AssertPsSamplers(dc, 0, [sampPs]);
            AssertVsSamplers(dc, 0, [sampVs]);

            // Cache was invalidated by Finalizer: rebinding the same sampler must not be skipped.
            int samplerCallsBefore = state.PsSamplerCalls;
            state.SetDesiredPsSampler(dc, 0, sampPs);
            state.CommitPendingBindings(dc);
            Assert.Equal(samplerCallsBefore + 1, state.PsSamplerCalls);
            AssertPsSamplers(dc, 0, [sampPs]);
        });

    private static void WithHarmonyPatches((Type TargetType, string MethodName, Type[]? Args, Type PatchType)[] patches, Action body) => WithActive(() =>
    {
        const BindingFlags flags = BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        string id = "UnofficialPatch.Tests.D3D11StateCache." + Guid.NewGuid().ToString("N");
        var harmony = new Harmony(id);
        try
        {
            foreach ((Type targetType, string methodName, Type[]? args, Type patchType) in patches)
            {
                MethodInfo target = args == null
                    ? targetType.GetMethod(methodName, flags) ?? throw new MissingMethodException(targetType.FullName, methodName)
                    : targetType.GetMethod(methodName, flags, null, args, null) ?? throw new MissingMethodException(targetType.FullName, methodName);
                MethodInfo? prefix = patchType.GetMethod("Prefix", BindingFlags.Public | BindingFlags.Static);
                MethodInfo? postfix = patchType.GetMethod("Postfix", BindingFlags.Public | BindingFlags.Static);
                MethodInfo? finalizer = patchType.GetMethod("Finalizer", BindingFlags.Public | BindingFlags.Static);
                harmony.Patch(
                    target,
                    prefix == null ? null : new HarmonyMethod(prefix),
                    postfix == null ? null : new HarmonyMethod(postfix),
                    finalizer: finalizer == null ? null : new HarmonyMethod(finalizer));
            }
            body();
        }
        finally
        {
            harmony.UnpatchAll(id);
        }
    });

    private static void WithActive(Action body)
    {
        FieldInfo readyField = typeof(D3D11StateCache).GetField("_ready", BindingFlags.NonPublic | BindingFlags.Static)!;
        int prevReady = (int)readyField.GetValue(null)!;
        readyField.SetValue(null, 1);
        D3D11StateCache.SetForeign(null);
        try
        {
            body();
        }
        finally
        {
            D3D11StateCache.SetForeign(null);
            readyField.SetValue(null, prevReady);
        }
    }

    private static Action<D3D11GraphicsManager, ShaderConstant, float> CompileFloatConstantChanged()
    {
        MethodInfo target = D3D11StateCache.ConstantChangedTargets.Single(t => t.Target.Name == "OnCurrentFloatConstantChanged").Target;
        var dm = new DynamicMethod(
            "PatchedOnCurrentFloatConstantChanged",
            typeof(void),
            [typeof(D3D11GraphicsManager), typeof(ShaderConstant), typeof(float)],
            typeof(D3D11StateCacheTests).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        List<CodeInstruction> source = PatchProcessor.GetOriginalInstructions(target, il);
        foreach (CodeInstruction c in D3D11StateCache.ConstantDirtyTranspiler.Transpiler(source, target))
        {
            Assert.Empty(c.blocks);
            foreach (Label label in c.labels) il.MarkLabel(label);
            switch (c.operand)
            {
                case null: il.Emit(c.opcode); break;
                case MethodInfo m: il.Emit(c.opcode, m); break;
                case FieldInfo f: il.Emit(c.opcode, f); break;
                case Type t: il.Emit(c.opcode, t); break;
                case Label l: il.Emit(c.opcode, l); break;
                default: throw new InvalidOperationException("Unexpected IL operand: " + c);
            }
        }
        return dm.CreateDelegate<Action<D3D11GraphicsManager, ShaderConstant, float>>();
    }

    private static void AssertPsSrvs(DeviceContext dc, int startSlot, ShaderResourceView?[] expected)
    {
        ShaderResourceView?[] actual = dc.PixelShader.GetShaderResources(startSlot, expected.Length);
        try
        {
            for (int i = 0; i < expected.Length; i++)
                Assert.Equal(expected[i]?.NativePointer ?? 0, actual[i]?.NativePointer ?? 0);
        }
        finally
        {
            foreach (ShaderResourceView? v in actual) v?.Dispose();
        }
    }

    private static void AssertVsSrvs(DeviceContext dc, int startSlot, ShaderResourceView?[] expected)
    {
        ShaderResourceView?[] actual = dc.VertexShader.GetShaderResources(startSlot, expected.Length);
        try
        {
            for (int i = 0; i < expected.Length; i++)
                Assert.Equal(expected[i]?.NativePointer ?? 0, actual[i]?.NativePointer ?? 0);
        }
        finally
        {
            foreach (ShaderResourceView? v in actual) v?.Dispose();
        }
    }

    private static void AssertPsSamplers(DeviceContext dc, int startSlot, SamplerState?[] expected)
    {
        SamplerState?[] actual = dc.PixelShader.GetSamplers(startSlot, expected.Length);
        try
        {
            for (int i = 0; i < expected.Length; i++)
                Assert.Equal(expected[i]?.NativePointer ?? 0, actual[i]?.NativePointer ?? 0);
        }
        finally
        {
            foreach (SamplerState? s in actual) s?.Dispose();
        }
    }

    private static void AssertVsSamplers(DeviceContext dc, int startSlot, SamplerState?[] expected)
    {
        SamplerState?[] actual = dc.VertexShader.GetSamplers(startSlot, expected.Length);
        try
        {
            for (int i = 0; i < expected.Length; i++)
                Assert.Equal(expected[i]?.NativePointer ?? 0, actual[i]?.NativePointer ?? 0);
        }
        finally
        {
            foreach (SamplerState? s in actual) s?.Dispose();
        }
    }

    private static void AssertVsCbs(DeviceContext dc, int startSlot, D3DBuffer?[] expected)
    {
        D3DBuffer?[] actual = dc.VertexShader.GetConstantBuffers(startSlot, expected.Length);
        try
        {
            for (int i = 0; i < expected.Length; i++)
                Assert.Equal(expected[i]?.NativePointer ?? 0, actual[i]?.NativePointer ?? 0);
        }
        finally
        {
            foreach (D3DBuffer? b in actual) b?.Dispose();
        }
    }

    private sealed class TestTexture(ShaderResourceView srv, SamplerState sampler) : ID3D11Texture
    {
        internal int BindCount;
        public ShaderResourceView ResourceView => srv;
        public void IncrementBindCount() => BindCount++;
        public void DecrementBindCount() => BindCount--;
        public void UpdateDirtyData() { }
        public SamplerState GetSamplerState() => sampler;
    }

    private sealed class Warp : IDisposable
    {
        private const string NoTexHlsl = """
            struct VS_IN { float3 pos : POSITION0; float4 color : COLOR0; };
            struct PS_IN { float4 pos : SV_POSITION; float4 color : COLOR0; };
            PS_IN vs(VS_IN input) { PS_IN o; o.pos = float4(input.pos, 1.0); o.color = input.color; return o; }
            float4 ps(PS_IN input) : SV_TARGET { return input.color; }
            """;

        internal readonly D3DDevice Device = new(DriverType.Warp, DeviceCreationFlags.None);
        internal readonly D3D11GraphicsManager Gfx;
        private readonly SamplerState _defaultSampler;
        private readonly D3D11Shader _defaultShader;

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
            _defaultSampler = CreateSampler(Filter.MinMagMipLinear);
            int sampleCount = Enum.GetValues<TextureSampleMode>().Length;
            int uvCount = Enum.GetValues<TextureUVMode>().Length;
            var samplers = new Fast3DArray<SamplerState>(sampleCount, uvCount, uvCount);
            for (int s = 0; s < sampleCount; s++)
                for (int u = 0; u < uvCount; u++)
                    for (int v = 0; v < uvCount; v++)
                        samplers[s, u, v] = _defaultSampler;
            SetField("<Window>k__BackingField", window);
            SetField("<Device>k__BackingField", Device);
            SetField("<Context>k__BackingField", Device.ImmediateContext);
            SetField("_ownedDisposables", new ConcurrentDictionary<WeakReference<IDisposable>, object?>());
            SetField("_indexBuffers", new Dictionary<PrimitiveInfo, D3DBuffer>());
            SetField("_samplerStates", samplers);
            _defaultShader = new D3D11Shader(Gfx, Encoding.ASCII.GetBytes(NoTexHlsl), "vs", "ps", "gs", null);
            AccessTools.Field(typeof(GraphicsManager), "<DefaultShader>k__BackingField").SetValue(Gfx, _defaultShader);
        }

        internal void SetField(string field, object value) =>
            (typeof(D3D11GraphicsManager).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            ?? throw new MissingFieldException(field)).SetValue(Gfx, value);

        internal Texture2D CreateTexture(BindFlags bindFlags) => new(Device, new Texture2DDescription
        {
            Width = 4,
            Height = 4,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = bindFlags,
            CpuAccessFlags = CpuAccessFlags.None,
            OptionFlags = ResourceOptionFlags.None,
        });

        internal SamplerState CreateSampler(Filter filter)
        {
            SamplerStateDescription desc = SamplerStateDescription.Default();
            desc.Filter = filter;
            return new SamplerState(Device, desc);
        }

        internal D3DBuffer CreateConstantBuffer(int bytes) => new(Device, new BufferDescription
        {
            SizeInBytes = bytes,
            Usage = ResourceUsage.Dynamic,
            BindFlags = BindFlags.ConstantBuffer,
            CpuAccessFlags = CpuAccessFlags.Write,
            OptionFlags = ResourceOptionFlags.None,
            StructureByteStride = 0,
        });

        internal D3DBuffer CreateIndexBuffer(int bytes)
        {
            nint data = Marshal.AllocHGlobal(bytes);
            try
            {
                return new D3DBuffer(Device, data, new BufferDescription
                {
                    SizeInBytes = bytes,
                    Usage = ResourceUsage.Immutable,
                    BindFlags = BindFlags.IndexBuffer,
                    CpuAccessFlags = CpuAccessFlags.None,
                    OptionFlags = ResourceOptionFlags.None,
                    StructureByteStride = 0,
                });
            }
            finally
            {
                Marshal.FreeHGlobal(data);
            }
        }

        internal unsafe float ReadFloat(D3DBuffer constantBuffer)
        {
            using var staging = new D3DBuffer(Device, new BufferDescription
            {
                SizeInBytes = constantBuffer.Description.SizeInBytes,
                Usage = ResourceUsage.Staging,
                CpuAccessFlags = CpuAccessFlags.Read,
                BindFlags = BindFlags.None,
            });
            Device.ImmediateContext.CopyResource(constantBuffer, staging);
            SharpDX.DataBox box = Device.ImmediateContext.MapSubresource(staging, 0, MapMode.Read, SharpDX.Direct3D11.MapFlags.None);
            try { return *(float*)box.DataPointer; }
            finally { Device.ImmediateContext.UnmapSubresource(staging, 0); }
        }

        public void Dispose()
        {
            D3D11StateCache.RemoveState(Gfx);
            _defaultShader.Dispose();
            _defaultSampler.Dispose();
            Device.Dispose();
        }
    }
}
