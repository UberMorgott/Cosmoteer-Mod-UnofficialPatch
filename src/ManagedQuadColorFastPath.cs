using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Cosmoteer.Ships.Rendering;
using Halfling.Geometry;
using Halfling.Graphics;
using Halfling.Graphics.D3D11;
using Halfling.Graphics.Null;
using HarmonyLib;

namespace UnofficialPatch;

/// <summary>
/// Color-only updates on live <see cref="ManagedShipQuad"/> instances represent ~87% of idle ship atlas writes, yet
/// vanilla <c>ManagedShipQuad.set_Color</c> rebuilds the full 464-byte <see cref="AtlasQuad"/> via <c>MakeQuad</c>
/// (SinCos, 4 vertex rotations, UV/tangent rotation) and overwrites the entire struct.
/// <para/>
/// Because <c>MakeQuad</c> uses <c>_color</c> solely as <c>sprite.VertexColor * _color</c> for <c>V1..V4.Color</c>,
/// this patch replaces the <c>UpdateQuad</c> call inside <c>set_Color</c> to update only those four <see cref="Color"/>
/// fields in-place when the quad is live on an <see cref="AtlasRangeArray"/> (under its array lock, without marking
/// <c>_escaped</c>), a native <see cref="D3D11DynamicGraphicsArray{T}"/>, or headless
/// <see cref="NullGraphicsManager.NullGraphicsArray{T}"/>, incrementing <c>ChangeCount</c> identically.
/// Any edge case (null/disposed/subclassed quad, null sprite, unknown array, out-of-bounds index, lazily deferred
/// <c>AnimationStartTime</c>/<c>AnimationSpeedFactor</c> mismatch, foreign Harmony owner) falls back to vanilla
/// <c>UpdateQuad</c>. Strictly zero visual loss; render-only. Off: <c>UNOFFICIAL_PATCH_QUAD_COLOR_FAST_PATH=0</c>.
/// </summary>
internal static class ManagedQuadColorFastPath
{
    internal static readonly bool Requested = IsRequested(Environment.GetEnvironmentVariable("UNOFFICIAL_PATCH_QUAD_COLOR_FAST_PATH"));
    internal static bool IsRequested(string? value) => value != "0";

    private const string SetColorIlSha256 = "4A6173498426ACDDE002857F3478E760A57A87CDA43145825040D572BA0C9A3B";
    private const string SetSpriteIlSha256 = "2F1DC25E8960871ABD1BF74C1791529CD7E08D9FDFB51F2A8E1AA36EB804B710";
    private const string SetLocationIlSha256 = "065FC4C0D8AEC52AB76F85F7A52240040966B0C3B7E484AAE996AA62E941D49C";
    private const string SetRotationIlSha256 = "55F16CDD1EAF52E245DD224A16D0A138011BCA12FC14D9BD2A7707DBFE5115C3";
    private const string SetInflationIlSha256 = "F603D7C16A3CFE7157943C6D02EC2D7399944C27701126269C271A8F8D283729";
    private const string SetAnimStartTimeIlSha256 = "7B516832ABD436A024E0C6B1F94D4BB787776DDA3FF7C72D2F0CC4931E864FD5";
    private const string UpdateAnimSpeedIlSha256 = "987D5ACBFC24BA1A01FADB53B806B800E7906B0205DA3948D13841B357E6AE7D";
    private const string UpdateQuadIlSha256 = "A51A1D9220E20AFB2BE42ED974FE35F7C7BF1E3CE19AD47BAA75964B3DD6E12D";
    private const string MakeQuadIlSha256 = "5CB89DCC42920028D7556E2103E9C98F57996D47749DCD4B78950120D92B534D";
    private const string QuadCtor8IlSha256 = "92C7154AD2C25276FF3EDE43CDB39286689EFB5F39F68F8341F00E6BEA05A39C";
    private const string QuadCtor13IlSha256 = "86ECC0E4856F7C1452FB8A2ECD64D3D0071838CB51685CFBE18809DACE229444";
    private const string RotateAroundIlSha256 = "CE9E5FA06590FE4AF6D024FBAFF2D0AF8682C987F21685B4D2DC6D5FA980E7DC";
    private const string RotateUvsIlSha256 = "84C371082DB3269BF875CA56E8619C6B5636D9564429DED9877D321FFC17DCA5";
    private const string SetDataIlSha256 = "0FAD79703B0A80D946CDB21E6F3E7E61DFFC442609C8245E8083D16642BF23A1";
    private const string DynGetRefIlSha256 = "8BA5C590D65EF14B94C7AA8D75CF404B7C26E519EAF903F81BE46FD481BCD4E6";
    private const string NullGetRefIlSha256 = "876CA9F9E5CDBF37E49B618C245902727E4A89F1698E8D751939286D0577CB34";

    private static readonly Type QuadType = typeof(AtlasQuadManager.InternalManagedAtlasQuad);
    private static readonly Type NullArrayType = typeof(NullGraphicsManager.NullGraphicsArray<AtlasQuad>);

    internal static readonly MethodInfo Target = AccessTools.PropertySetter(typeof(ManagedShipQuad), nameof(ManagedShipQuad.Color))
        ?? throw new MissingMethodException(nameof(ManagedShipQuad), "set_Color");

    private static readonly MethodInfo SetSpriteMethod = AccessTools.PropertySetter(typeof(ManagedShipQuad), nameof(ManagedShipQuad.Sprite))
        ?? throw new MissingMethodException(nameof(ManagedShipQuad), "set_Sprite");

    private static readonly MethodInfo SetLocationMethod = AccessTools.PropertySetter(typeof(ManagedShipQuad), nameof(ManagedShipQuad.Location))
        ?? throw new MissingMethodException(nameof(ManagedShipQuad), "set_Location");

    private static readonly MethodInfo SetRotationMethod = AccessTools.PropertySetter(typeof(ManagedShipQuad), nameof(ManagedShipQuad.Rotation))
        ?? throw new MissingMethodException(nameof(ManagedShipQuad), "set_Rotation");

    private static readonly MethodInfo SetInflationMethod = AccessTools.PropertySetter(typeof(ManagedShipQuad), nameof(ManagedShipQuad.Inflation))
        ?? throw new MissingMethodException(nameof(ManagedShipQuad), "set_Inflation");

    private static readonly MethodInfo SetAnimStartTimeMethod = AccessTools.PropertySetter(typeof(ManagedShipQuad), nameof(ManagedShipQuad.AnimationStartTime))
        ?? throw new MissingMethodException(nameof(ManagedShipQuad), "set_AnimationStartTime");

    private static readonly MethodInfo UpdateAnimSpeedMethod = AccessTools.Method(typeof(ManagedShipQuad), nameof(ManagedShipQuad.UpdateAnimationSpeedFactor))
        ?? throw new MissingMethodException(nameof(ManagedShipQuad), nameof(ManagedShipQuad.UpdateAnimationSpeedFactor));

    private static readonly MethodInfo UpdateQuadMethod = AccessTools.Method(typeof(ManagedShipQuad), "UpdateQuad")
        ?? throw new MissingMethodException(nameof(ManagedShipQuad), "UpdateQuad");

    private static readonly MethodInfo MakeQuadMethod = AccessTools.Method(typeof(ManagedShipQuad), "MakeQuad")
        ?? throw new MissingMethodException(nameof(ManagedShipQuad), "MakeQuad");

    private static readonly ConstructorInfo QuadCtor8 = AccessTools.Constructor(typeof(AtlasQuad),
        [typeof(Rect), typeof(Color), typeof(float), typeof(float), typeof(AtlasSprite), typeof(float), typeof(int), typeof(bool)])
        ?? throw new MissingMethodException(nameof(AtlasQuad), ".ctor(Rect, Color, ...)");

    private static readonly ConstructorInfo QuadCtor13 = AccessTools.Constructor(typeof(AtlasQuad),
        [typeof(Rect), typeof(Vector2), typeof(float), typeof(Vector4), typeof(Color), typeof(Rect), typeof(Vector2), typeof(float), typeof(float), typeof(int), typeof(int), typeof(bool), typeof(float)])
        ?? throw new MissingMethodException(nameof(AtlasQuad), ".ctor(Rect, Vector2, ...)");

    private static readonly MethodInfo RotateAroundMethod = AccessTools.Method(typeof(AtlasQuad), nameof(AtlasQuad.RotateAround))
        ?? throw new MissingMethodException(nameof(AtlasQuad), nameof(AtlasQuad.RotateAround));

    private static readonly MethodInfo RotateUvsMethod = AccessTools.Method(typeof(AtlasSprite), nameof(AtlasSprite.RotateQuadUVsAndTangents),
        [typeof(AtlasQuad).MakeByRefType(), typeof(bool), typeof(bool), typeof(int)])
        ?? throw new MissingMethodException(nameof(AtlasSprite), nameof(AtlasSprite.RotateQuadUVsAndTangents));

    private static readonly MethodInfo SetDataMethod = AccessTools.PropertySetter(QuadType, "Data")
        ?? throw new MissingMethodException(QuadType.Name, "set_Data");

    private static readonly MethodInfo DynGetRefMethod = AccessTools.Method(typeof(D3D11DynamicGraphicsArray<AtlasQuad>), nameof(D3D11DynamicGraphicsArray<AtlasQuad>.GetRef))
        ?? throw new MissingMethodException(nameof(D3D11DynamicGraphicsArray<AtlasQuad>), "GetRef");

    private static readonly MethodInfo NullGetRefMethod = AccessTools.Method(NullArrayType, nameof(GraphicsArray<AtlasQuad>.GetRef))
        ?? throw new MissingMethodException(NullArrayType.Name, "GetRef");

    private static readonly MethodInfo UpdateColorMethod = AccessTools.Method(typeof(ManagedQuadColorFastPath), nameof(UpdateColor))
        ?? throw new MissingMethodException(nameof(ManagedQuadColorFastPath), nameof(UpdateColor));

    internal static readonly MethodBase[] Dependencies =
    [
        Target,
        UpdateQuadMethod,
        MakeQuadMethod,
        SetDataMethod,
        AccessTools.PropertySetter(typeof(GraphicsList<AtlasQuad>), "Item"),
        AccessTools.PropertySetter(typeof(D3D11DynamicGraphicsArray<AtlasQuad>), "Item"),
        DynGetRefMethod,
        AccessTools.PropertySetter(NullArrayType, "Item"),
        NullGetRefMethod,
    ];

    internal static (MethodBase Target, Type Patch)[] Patches => Requested ? [(Target, typeof(ManagedQuadColorFastPath))] : [];

    private static int _ready;
    private static string? _foreign, _loggedForeign;
    private static HashSet<(Module, int)>? _dependencySet;
    internal static bool Ready => Volatile.Read(ref _ready) != 0;
    internal static bool Active => Ready && Volatile.Read(ref _foreign) == null;

    /// <summary>Replaces <c>this.UpdateQuad()</c> inside <c>ManagedShipQuad.set_Color</c> with <see cref="UpdateColor"/>.</summary>
    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        ValidateNative();
        List<CodeInstruction> code = Patcher.RequireIl(instructions, SetColorIlSha256, "ManagedShipQuad.set_Color");
        int replaced = 0;
        foreach (CodeInstruction ci in code)
        {
            if (ci.opcode == OpCodes.Call && Equals(ci.operand, UpdateQuadMethod))
            {
                ci.operand = UpdateColorMethod;
                replaced++;
            }
        }
        if (replaced != 1) throw new InvalidOperationException($"ManagedShipQuad.set_Color: expected one UpdateQuad call, found {replaced}");
        return code;
    }

    internal static void ValidateNative()
    {
        Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(SetSpriteMethod), SetSpriteIlSha256, "ManagedShipQuad.set_Sprite");
        Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(SetLocationMethod), SetLocationIlSha256, "ManagedShipQuad.set_Location");
        Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(SetRotationMethod), SetRotationIlSha256, "ManagedShipQuad.set_Rotation");
        Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(SetInflationMethod), SetInflationIlSha256, "ManagedShipQuad.set_Inflation");
        Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(SetAnimStartTimeMethod), SetAnimStartTimeIlSha256, "ManagedShipQuad.set_AnimationStartTime");
        Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(UpdateAnimSpeedMethod), UpdateAnimSpeedIlSha256, "ManagedShipQuad.UpdateAnimationSpeedFactor");
        Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(UpdateQuadMethod), UpdateQuadIlSha256, "ManagedShipQuad.UpdateQuad");
        Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(MakeQuadMethod), MakeQuadIlSha256, "ManagedShipQuad.MakeQuad");
        Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(QuadCtor8), QuadCtor8IlSha256, "AtlasQuad..ctor(8)");
        Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(QuadCtor13), QuadCtor13IlSha256, "AtlasQuad..ctor(13)");
        Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(RotateAroundMethod), RotateAroundIlSha256, "AtlasQuad.RotateAround");
        Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(RotateUvsMethod), RotateUvsIlSha256, "AtlasSprite.RotateQuadUVsAndTangents");
        Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(SetDataMethod), SetDataIlSha256, "InternalManagedAtlasQuad.set_Data");
        Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(DynGetRefMethod), DynGetRefIlSha256, "D3D11DynamicGraphicsArray<AtlasQuad>.GetRef");
        Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(NullGetRefMethod), NullGetRefIlSha256, "NullGraphicsArray<AtlasQuad>.GetRef");
    }

    /// <summary>Throws when the game changed or the hook is missing (rolls back every patch).</summary>
    internal static bool Initialize() => !Requested || InitializeInstalled();

    internal static bool InitializeInstalled()
    {
        ValidateNative();
        Patches? patches = Harmony.GetPatchInfo(Target);
        if (patches == null || !patches.Transpilers.Any(p => p.owner == Patcher.HarmonyId && p.PatchMethod.DeclaringType == typeof(ManagedQuadColorFastPath)))
            throw new InvalidOperationException("ManagedQuadColorFastPath hook missing on ManagedShipQuad.set_Color");
        _dependencySet = Dependencies.Select(m => (m.Module, m.MetadataToken)).ToHashSet();
        SetForeign(ScanForeign());
        Volatile.Write(ref _ready, 1);
        Log.Info("ManagedShipQuad color fast-path ready");
        return true;
    }

    internal static bool IsDependency(MethodBase method) => _dependencySet != null && _dependencySet.Contains((method.Module, method.MetadataToken));

    internal static void SetForeign(string? reason)
    {
        Volatile.Write(ref _foreign, reason);
        if (reason != null && Interlocked.Exchange(ref _loggedForeign, reason) == null)
            Log.Info("ManagedShipQuad color fast-path paused (vanilla UpdateQuad): " + reason);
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

    /// <summary>Bit-exact vertex color computation matching <c>AtlasQuad(Rect, Color, ..., AtlasSprite, ...)</c>.</summary>
    internal static Color ComputeVertexColor(AtlasSprite sprite, Color color) => sprite.VertexColor * color;

    /// <summary>Replaces <c>this.UpdateQuad()</c> after <c>_color = value</c> inside <c>ManagedShipQuad.set_Color</c>.</summary>
    internal static void UpdateColor(ManagedShipQuad quad)
    {
        if (quad._quad == null) return;
        if (TryFastUpdateColor(quad)) return;
        quad.UpdateQuad();
    }

    /// <summary>
    /// Verifies that lazily deferred quad fields (<c>AnimationStartTime</c> and <c>AnimationSpeedFactor</c>, which
    /// vanilla skips rebuilding when <c>!_sprite.IsAnimated</c> even though <c>base_atlas.shader</c> reads
    /// <c>AnimStartTime</c> for rotation) already match what <c>MakeQuad</c> would write, bit for bit.
    /// </summary>
    internal static bool MatchesDeferredFields(in AtlasQuad slot, float animStartTime, float animInterval)
    {
        int startBits = BitConverter.SingleToInt32Bits(animStartTime);
        int intervalBits = BitConverter.SingleToInt32Bits(animInterval);
        return BitConverter.SingleToInt32Bits(slot.V1.AnimStartTime) == startBits
            && BitConverter.SingleToInt32Bits(slot.V2.AnimStartTime) == startBits
            && BitConverter.SingleToInt32Bits(slot.V3.AnimStartTime) == startBits
            && BitConverter.SingleToInt32Bits(slot.V4.AnimStartTime) == startBits
            && BitConverter.SingleToInt32Bits(slot.V1.AnimInterval) == intervalBits
            && BitConverter.SingleToInt32Bits(slot.V2.AnimInterval) == intervalBits
            && BitConverter.SingleToInt32Bits(slot.V3.AnimInterval) == intervalBits
            && BitConverter.SingleToInt32Bits(slot.V4.AnimInterval) == intervalBits;
    }

    internal static bool TryFastUpdateColor(ManagedShipQuad quad)
    {
        if (!Active) return false;
        AtlasSprite? sprite = quad._sprite;
        if (sprite == null) return false;
        if (quad._quad is not AtlasQuadManager.InternalManagedAtlasQuad imq || imq.GetType() != QuadType) return false;
        AtlasQuadManager? pm = imq._pm;
        if (pm == null) return false;
        int subIndex = imq._subIndex;
        int index = imq._index;
        GraphicsList<AtlasQuad>?[]? lists = pm._lists;
        if (lists == null || (uint)subIndex >= (uint)lists.Length) return false;
        GraphicsList<AtlasQuad>? list = lists[subIndex];
        if (list == null || (uint)index >= (uint)list._count) return false;

        float expectedAnimStartTime = quad._animationStartTime;
        float expectedAnimInterval = !quad._animationSpeedFactor.Equals(0f)
            ? sprite.AnimationInterval / quad._animationSpeedFactor
            : float.PositiveInfinity;

        GraphicsArray<AtlasQuad> array = list._array;
        if (array is AtlasRangeArray rangeArray)
        {
            if (!rangeArray.TrySetQuadColor(index, ComputeVertexColor(sprite, quad._color), expectedAnimStartTime, expectedAnimInterval))
                return false;
            pm.ChangeCount++;
            return true;
        }
        Type arrayType = array.GetType();
        if (arrayType == typeof(D3D11DynamicGraphicsArray<AtlasQuad>) || arrayType == NullArrayType)
        {
            if ((uint)index >= (uint)array.Size) return false;
            ref readonly AtlasQuad existing = ref array.GetRef(index, readOnly: true);
            if (!MatchesDeferredFields(in existing, expectedAnimStartTime, expectedAnimInterval)) return false;
            Color vertexColor = ComputeVertexColor(sprite, quad._color);
            ref AtlasQuad slot = ref array.GetRef(index, readOnly: false);
            slot.V1.Color = vertexColor;
            slot.V2.Color = vertexColor;
            slot.V3.Color = vertexColor;
            slot.V4.Color = vertexColor;
            pm.ChangeCount++;
            return true;
        }
        return false;
    }
}
