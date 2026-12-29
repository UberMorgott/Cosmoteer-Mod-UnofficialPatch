using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Cosmoteer;
using Cosmoteer.Ships;
using Cosmoteer.Ships.Rendering;
using Halfling.Graphics;
using HarmonyLib;
using Xunit;

namespace UnofficialPatch.Tests;

[Collection("Harmony")]
public sealed class RoofSetupSkipTests
{
    [Fact]
    public void KillSwitchDisablesOnlyOnZero()
    {
        Assert.False(RoofSetupSkip.IsRequested("0"));
        Assert.True(RoofSetupSkip.IsRequested(null));
        Assert.True(RoofSetupSkip.IsRequested("1"));
        Assert.Equal(RoofSetupSkip.Requested ? 1 : 0, RoofSetupSkip.Patches.Length);
    }

    [Fact]
    public void TranspilerMatchesPinnedIlAndReplacesSetupRoofRenderingCall()
    {
        List<CodeInstruction> original = PatchProcessor.GetOriginalInstructions(RoofSetupSkip.Target);
        List<CodeInstruction> patched = RoofSetupSkip.Transpiler(original).ToList();
        Assert.Equal(original.Count + 1, patched.Count);
        int idx = patched.FindIndex(ci => ci.operand is MethodInfo { DeclaringType.Name: nameof(RoofSetupSkip), Name: nameof(RoofSetupSkip.MaybeSetupRoofRendering) });
        Assert.True(idx > 0);
        Assert.Equal(OpCodes.Ldarg_1, patched[idx - 1].opcode);
        Assert.DoesNotContain(patched, ci => ci.operand is MethodInfo { Name: "SetupRoofRendering" });

        List<CodeInstruction> changed = PatchProcessor.GetOriginalInstructions(RoofSetupSkip.Target);
        changed.Insert(0, new CodeInstruction(OpCodes.Nop));
        Assert.Throws<InvalidOperationException>(() => RoofSetupSkip.Transpiler(changed).ToList());
    }

    [Fact]
    public void NativeContractsArePinned() => RoofSetupSkip.ValidateNative();

    [Fact]
    public void TerranLowLikeLayersSkipRoofSetup()
    {
        var partsShader = new FakeShader();
        var noNormalsShader = new FakeShader();
        var floors = new ShipRenderLayerRules { Material = new Material(partsShader), NormalsMaterial = new Material(noNormalsShader) };
        var turrets = new ShipRenderLayerRules { Material = new Material(partsShader) };
        var doodadsLow = new ShipRenderLayerRules { Material = new Material(partsShader) };

        var layers = new List<ShipRenderLayerRules> { floors, turrets, doodadsLow };
        var byRules = new Dictionary<ShipRenderLayerRules, AtlasQuadManager>
        {
            [floors] = ManagerWithCount(50),
            [turrets] = ManagerWithCount(12),
            [doodadsLow] = ManagerWithCount(4),
        };

        Assert.False(RoofSetupSkip.NeedsRoofSetup(layers, byRules, static s => s is FakeShader));
    }

    [Fact]
    public void AsteroidLowOrTerranMiddleLayerWithRoofConstantsRunsRoofSetup()
    {
        var roofShader = new FakeShader((ShaderConstantIDs.RoofDecalsTarget, ShaderConstantType.Texture));
        var partsShader = new FakeShader();
        var asteroid = new ShipRenderLayerRules
        {
            Material = new Material(roofShader),
            DiffuseMaterial = new Material(roofShader),
            NormalsMaterial = new Material(partsShader),
        };
        var layers = new List<ShipRenderLayerRules> { asteroid };
        var byRules = new Dictionary<ShipRenderLayerRules, AtlasQuadManager> { [asteroid] = ManagerWithCount(10) };

        Assert.True(RoofSetupSkip.NeedsRoofSetup(layers, byRules, static s => s is FakeShader));
    }

    [Fact]
    public void EmptyRoofLayerIsSkippedWhileNonEmptyOneTriggersSetup()
    {
        var partsShader = new FakeShader();
        var roofShader = new FakeShader((ShaderConstantIDs.RoofDecalsTarget, ShaderConstantType.Texture));
        var plain = new ShipRenderLayerRules { Material = new Material(partsShader) };
        var walls = new ShipRenderLayerRules { Material = new Material(roofShader) };
        var layers = new List<ShipRenderLayerRules> { plain, walls };

        // Roof layer absent or Count == 0 -> skipped.
        var emptyMap = new Dictionary<ShipRenderLayerRules, AtlasQuadManager>
        {
            [plain] = ManagerWithCount(8),
            [walls] = ManagerWithCount(0),
        };
        Assert.False(RoofSetupSkip.NeedsRoofSetup(layers, emptyMap, static s => s is FakeShader));

        // Roof layer non-empty -> runs SetupRoofRendering.
        emptyMap[walls] = ManagerWithCount(1);
        Assert.True(RoofSetupSkip.NeedsRoofSetup(layers, emptyMap, static s => s is FakeShader));
    }

    [Fact]
    public void AnySingleRoofConstantForcesVanillaSetup()
    {
        (ShaderConstantID Id, ShaderConstantType Type)[] roofConstants =
        [
            (ShaderConstantIDs.RoofDecalsTarget, ShaderConstantType.Texture),
            (ShaderConstantIDs.RoofBaseTexture, ShaderConstantType.Texture),
            (ShaderConstantIDs.RoofBaseAlpha, ShaderConstantType.Float),
            (ShaderConstantIDs.RoofBaseTextureScale, ShaderConstantType.Vector2),
        ];

        foreach ((ShaderConstantID id, ShaderConstantType type) in roofConstants)
        {
            var shader = new FakeShader((id, type));
            var layer = new ShipRenderLayerRules { DiffuseMaterial = new Material(shader) };
            Assert.True(RoofSetupSkip.LayerNeedsRoofSetup(layer, static s => s is FakeShader));
        }
    }

    [Fact]
    public void UnknownOrModdedMaterialOrShaderFallsBackToVanilla()
    {
        var cleanShader = new FakeShader();

        // Modded Material subclass.
        var customMatLayer = new ShipRenderLayerRules { Material = new CustomMaterial(cleanShader) };
        Assert.True(RoofSetupSkip.LayerNeedsRoofSetup(customMatLayer, static s => s is FakeShader));

        // Material with null Shader.
        var nullShaderLayer = new ShipRenderLayerRules { Material = new Material() };
        Assert.True(RoofSetupSkip.LayerNeedsRoofSetup(nullShaderLayer, static s => s is FakeShader));

        // Unverified Shader subtype (default IsVerifiedShader only trusts exact D3D11Shader).
        var unverifiedShaderLayer = new ShipRenderLayerRules { Material = new Material(cleanShader) };
        Assert.True(RoofSetupSkip.LayerNeedsRoofSetup(unverifiedShaderLayer, RoofSetupSkip.IsVerifiedShader));

        // LightMaterial / StencilMaterial / NormalsMaterial are all inspected too.
        var roofShader = new FakeShader((ShaderConstantIDs.RoofBaseTexture, ShaderConstantType.Texture));
        Assert.True(RoofSetupSkip.LayerNeedsRoofSetup(new ShipRenderLayerRules { StencilMaterial = new Material(roofShader) }, static s => s is FakeShader));
        Assert.True(RoofSetupSkip.LayerNeedsRoofSetup(new ShipRenderLayerRules { NormalsMaterial = new Material(roofShader) }, static s => s is FakeShader));
        Assert.True(RoofSetupSkip.LayerNeedsRoofSetup(new ShipRenderLayerRules { LightMaterial = new Material(roofShader) }, static s => s is FakeShader));

        // GhostMaterial is never used in DrawStage/DrawLayer, so a roof shader there does not require SetupRoofRendering.
        Assert.False(RoofSetupSkip.LayerNeedsRoofSetup(new ShipRenderLayerRules { GhostMaterial = new Material(roofShader) }, static s => s is FakeShader));
    }

    [Fact]
    public void InactiveOrNullLayersFallBackToVanilla()
    {
        var renderer = (ShipRenderer)RuntimeHelpers.GetUninitializedObject(typeof(ShipRenderer));
        AccessTools.Field(typeof(ShipRenderer), "_layersByRules")!.SetValue(renderer, new Dictionary<ShipRenderLayerRules, AtlasQuadManager>());
        RoofSetupSkip.Disable();
        Assert.True(RoofSetupSkip.NeedsRoofSetup(renderer, []));
        Assert.True(RoofSetupSkip.NeedsRoofSetup(null, renderer._layersByRules, static _ => true));
    }

    [Fact]
    public void BeginValidatedUpdatePausesAndResumesOnForeignDependencyPatch()
    {
        const string foreignId = "performance.tests.foreign-roof-skip";
        var own = new Harmony(Patcher.HarmonyId);
        var foreign = new Harmony(foreignId);
        try
        {
            own.Patch(RoofSetupSkip.Target,
                transpiler: new HarmonyMethod(typeof(RoofSetupSkip), nameof(RoofSetupSkip.Transpiler)));
            Assert.True(RoofSetupSkip.InitializeInstalled());
            Assert.True(RoofSetupSkip.Active);

            foreign.Patch(AccessTools.Method(typeof(ShipRenderer), "SetupRoofRendering", [typeof(RenderTarget)]),
                prefix: new HarmonyMethod(typeof(RoofSetupSkipTests), nameof(NoopPrefix)));
            BlueprintToggleEvaluation.BeginValidatedUpdate();
            BlueprintToggleEvaluation.EndValidatedUpdate();
            Assert.False(RoofSetupSkip.Active);

            foreign.UnpatchAll(foreignId);
            BlueprintToggleEvaluation.BeginValidatedUpdate();
            BlueprintToggleEvaluation.EndValidatedUpdate();
            Assert.True(RoofSetupSkip.Active);
        }
        finally
        {
            RoofSetupSkip.Disable();
            RoofSetupSkip.SetForeign(null);
            foreign.UnpatchAll(foreignId);
            own.Unpatch(RoofSetupSkip.Target, HarmonyPatchType.All, own.Id);
        }
    }

    private static void NoopPrefix() { }

    private static AtlasQuadManager ManagerWithCount(int count)
    {
        var aqm = (AtlasQuadManager)RuntimeHelpers.GetUninitializedObject(typeof(AtlasQuadManager));
        aqm.Count = count;
        return aqm;
    }

    private sealed class CustomMaterial(Shader shader) : Material(shader);

    private sealed class FakeShader : Shader
    {
        private readonly HashSet<(ShaderConstantID, ShaderConstantType)> _constants;

        internal FakeShader(params (ShaderConstantID, ShaderConstantType)[] constants)
            : base(new CreationParameters(null, "vert", "pix", "geom")) =>
            _constants = [.. constants];

        public override IReadOnlyList<ShaderConstant> Constants => [];
        public override string? DebugName { get; set; }
        public override ShaderConstant GetConstant(ShaderConstantID id, ShaderConstantType type) => throw new NotSupportedException();
        public override bool TryGetConstant(ShaderConstantID id, ShaderConstantType type, [MaybeNullWhen(false)] out ShaderConstant sc)
        {
            sc = null;
            return false;
        }
        public override bool DefinesConstant(ShaderConstantID id, ShaderConstantType type) => _constants.Contains((id, type));
        public override GraphicsManager GetGraphicsManager() => throw new NotSupportedException(); // protected at run time (publicized reference)
    }
}
