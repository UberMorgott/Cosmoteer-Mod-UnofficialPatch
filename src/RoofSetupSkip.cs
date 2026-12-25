using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using Cosmoteer;
using Cosmoteer.Ships;
using Cosmoteer.Ships.Rendering;
using Halfling.Graphics;
using Halfling.Graphics.D3D11;
using HarmonyLib;

namespace UnofficialPatch;

/// <summary>
/// Skips <c>ShipRenderer.SetupRoofRendering</c> (render-target switch, full-target clear, decal draws, restore) for any
/// stage call where every non-empty layer in <c>layers</c> uses verified vanilla <see cref="Material"/> and
/// <see cref="D3D11Shader"/> instances that define none of the four roof-paint shader constants
/// (<c>_roofDecalsTarget</c>, <c>_roofBaseTexture</c>, <c>_roofBaseAlpha</c>, <c>_roofBaseTextureScale</c>).
/// In vanilla this skips the redundant roof render-target pass on Terran <c>Low</c> stage (floors/turrets/doodads_low)
/// while keeping Asteroid <c>Low</c> (roof-colored shader), Terran <c>Middle</c> (external_walls), Terran <c>High</c>
/// (roofs), and any modded/unknown material or shader strictly on vanilla. Render-only; strictly zero visual loss.
/// Off: <c>UNOFFICIAL_PATCH_ROOF_SETUP_SKIP=0</c>.
/// </summary>
internal static class RoofSetupSkip
{
    internal static readonly bool Requested = IsRequested(Environment.GetEnvironmentVariable("UNOFFICIAL_PATCH_ROOF_SETUP_SKIP"));
    internal static bool IsRequested(string? value) => value != "0";

    private const string DrawStageIlSha256 = "08729B1D545C5C47AD9B39200E4B433B60A66C646B755B2337347820D6D3E117";
    private const string SetupRoofIlSha256 = "A93BA063C62D0672E111CA4EB9080AC3B70E3EB2CB2A02D5C02DF716C5BA6123";
    private const string DrawLayerIlSha256 = "85CE6A164930EF5B2C69AE6CC8B092C9F81CCB9C09FDADC1DFD77576877E5CD6";
    private const string DefinesConstantIlSha256 = "42958328135E4B484118A01E0B8B2FFB475E02ECCB384DFDF6E4F5AD9604B46A";

    internal static readonly MethodInfo Target = AccessTools.Method(typeof(ShipRenderer), "DrawStage",
        [typeof(List<ShipRenderLayerRules>), typeof(RenderTarget), typeof(RenderTarget), typeof(RenderTarget), typeof(RenderTarget), typeof(RenderTarget), typeof(float), typeof(bool), typeof(Color?)])
        ?? throw new MissingMethodException(nameof(ShipRenderer), "DrawStage(List<ShipRenderLayerRules>, ...)");

    private static readonly MethodInfo SetupRoofMethod = AccessTools.Method(typeof(ShipRenderer), "SetupRoofRendering", [typeof(RenderTarget)])
        ?? throw new MissingMethodException(nameof(ShipRenderer), "SetupRoofRendering");

    private static readonly MethodInfo DrawLayerMethod = AccessTools.Method(typeof(ShipRenderer), "DrawLayer")
        ?? throw new MissingMethodException(nameof(ShipRenderer), "DrawLayer");

    private static readonly MethodInfo DefinesConstantMethod = AccessTools.Method(typeof(D3D11Shader), nameof(D3D11Shader.DefinesConstant),
        [typeof(ShaderConstantID), typeof(ShaderConstantType)])
        ?? throw new MissingMethodException(nameof(D3D11Shader), nameof(D3D11Shader.DefinesConstant));

    private static readonly MethodInfo MaybeSetupRoofMethod = AccessTools.Method(typeof(RoofSetupSkip), nameof(MaybeSetupRoofRendering))
        ?? throw new MissingMethodException(nameof(RoofSetupSkip), nameof(MaybeSetupRoofRendering));

    internal static readonly MethodBase[] Dependencies = [Target, SetupRoofMethod, DrawLayerMethod, DefinesConstantMethod];

    internal static (MethodBase Target, Type Patch)[] Patches => Requested ? [(Target, typeof(RoofSetupSkip))] : [];

    private static readonly ConditionalWeakTable<Shader, StrongBox<bool>> ShaderCache = new();
    private static int _ready;
    private static string? _foreign, _loggedForeign;
    private static HashSet<(Module, int)>? _dependencySet;
    internal static bool Ready => Volatile.Read(ref _ready) != 0;
    internal static bool Active => Ready && Volatile.Read(ref _foreign) == null;

    /// <summary>Replaces <c>this.SetupRoofRendering(roofDecalsTarget)</c> with <see cref="MaybeSetupRoofRendering"/>.</summary>
    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        ValidateNative();
        List<CodeInstruction> code = Patcher.RequireIl(instructions, DrawStageIlSha256, "ShipRenderer.DrawStage");
        int idx = -1;
        for (int i = 0; i < code.Count; i++)
        {
            if (code[i].opcode == OpCodes.Call && Equals(code[i].operand, SetupRoofMethod))
            {
                if (idx >= 0) throw new InvalidOperationException("ShipRenderer.DrawStage: found multiple SetupRoofRendering calls");
                idx = i;
            }
        }
        if (idx < 0) throw new InvalidOperationException("ShipRenderer.DrawStage: SetupRoofRendering call not found");
        // Stack entering code[idx] is [this (ShipRenderer), roofDecalsTarget (RenderTarget)].
        // Keep labels/blocks on code[idx] while pushing layers (arg 1), then call MaybeSetupRoofRendering.
        code[idx].opcode = OpCodes.Ldarg_1;
        code[idx].operand = null;
        code.Insert(idx + 1, new CodeInstruction(OpCodes.Call, MaybeSetupRoofMethod));
        return code;
    }

    internal static void ValidateNative()
    {
        Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(SetupRoofMethod), SetupRoofIlSha256, "ShipRenderer.SetupRoofRendering");
        Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(DrawLayerMethod), DrawLayerIlSha256, "ShipRenderer.DrawLayer");
        Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(DefinesConstantMethod), DefinesConstantIlSha256, "D3D11Shader.DefinesConstant");
    }

    /// <summary>Throws when the game changed or the hook is missing (rolls back every patch).</summary>
    internal static bool Initialize() => !Requested || InitializeInstalled();

    internal static bool InitializeInstalled()
    {
        ValidateNative();
        Patches? patches = Harmony.GetPatchInfo(Target);
        if (patches == null || !patches.Transpilers.Any(p => p.owner == Patcher.HarmonyId && p.PatchMethod.DeclaringType == typeof(RoofSetupSkip)))
            throw new InvalidOperationException("RoofSetupSkip hook missing on ShipRenderer.DrawStage");
        _dependencySet = Dependencies.Select(m => (m.Module, m.MetadataToken)).ToHashSet();
        SetForeign(ScanForeign());
        Volatile.Write(ref _ready, 1);
        Log.Info("Roof setup skip ready");
        return true;
    }

    internal static bool IsDependency(MethodBase method) => _dependencySet != null && _dependencySet.Contains((method.Module, method.MetadataToken));

    internal static void SetForeign(string? reason)
    {
        Volatile.Write(ref _foreign, reason);
        if (reason != null && Interlocked.Exchange(ref _loggedForeign, reason) == null)
            Log.Info("Roof setup skip paused (vanilla SetupRoofRendering): " + reason);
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

    internal static void MaybeSetupRoofRendering(ShipRenderer renderer, RenderTarget roofDecalsTarget, List<ShipRenderLayerRules>? layers)
    {
        if (!NeedsRoofSetup(renderer, layers)) return;
        renderer.SetupRoofRendering(roofDecalsTarget);
    }

    internal static bool NeedsRoofSetup(ShipRenderer renderer, List<ShipRenderLayerRules>? layers) =>
        !Active || NeedsRoofSetup(layers, renderer._layersByRules, IsVerifiedShader);

    internal static bool NeedsRoofSetup(
        IReadOnlyList<ShipRenderLayerRules>? layers,
        IReadOnlyDictionary<ShipRenderLayerRules, AtlasQuadManager>? layersByRules,
        Func<Shader, bool> isVerifiedShader)
    {
        if (layers == null || layersByRules == null) return true;
        for (int i = 0; i < layers.Count; i++)
        {
            ShipRenderLayerRules? layer = layers[i];
            if (layer == null) continue;
            if (!layersByRules.TryGetValue(layer, out AtlasQuadManager? aqm) || aqm.Count <= 0) continue;
            if (LayerNeedsRoofSetup(layer, isVerifiedShader)) return true;
        }
        return false;
    }

    internal static bool LayerNeedsRoofSetup(ShipRenderLayerRules layer, Func<Shader, bool> isVerifiedShader) =>
        MaterialNeedsRoofSetup(layer.Material, isVerifiedShader)
        || MaterialNeedsRoofSetup(layer.StencilMaterial, isVerifiedShader)
        || MaterialNeedsRoofSetup(layer.DiffuseMaterial, isVerifiedShader)
        || MaterialNeedsRoofSetup(layer.NormalsMaterial, isVerifiedShader)
        || MaterialNeedsRoofSetup(layer.LightMaterial, isVerifiedShader);

    internal static bool MaterialNeedsRoofSetup(Material? material, Func<Shader, bool> isVerifiedShader)
    {
        if (material == null) return false;
        if (material.GetType() != typeof(Material)) return true; // modded/unknown Material subclass -> vanilla
        Shader? shader = material.Shader;
        if (shader == null || !isVerifiedShader(shader)) return true; // null or unverified Shader -> vanilla
        return ShaderUsesRoofConstants(shader);
    }

    internal static bool IsVerifiedShader(Shader shader) => shader.GetType() == typeof(D3D11Shader);

    internal static bool ShaderUsesRoofConstants(Shader shader) =>
        ShaderCache.GetValue(shader, static s => new StrongBox<bool>(CheckShaderConstants(s))).Value;

    internal static bool CheckShaderConstants(Shader shader) =>
        shader.DefinesConstant(ShaderConstantIDs.RoofDecalsTarget, ShaderConstantType.Texture)
        || shader.DefinesConstant(ShaderConstantIDs.RoofBaseTexture, ShaderConstantType.Texture)
        || shader.DefinesConstant(ShaderConstantIDs.RoofBaseAlpha, ShaderConstantType.Float)
        || shader.DefinesConstant(ShaderConstantIDs.RoofBaseTextureScale, ShaderConstantType.Vector2);
}
