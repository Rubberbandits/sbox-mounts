namespace UnrealEngine5.Formats;

/// <summary>Resolved Single Layer Water inputs. Tiling and distances use Unreal centimetres.</summary>
internal sealed record UnrealWater
{
	internal string Normal, Layer, Flow, Ripples, RippleMask, Distortion;
	internal Vector3 Albedo, Tint;
	internal Vector2 WorldOrigin;
	internal Vector4 RoughnessMask, OpacityMask, ShimmerScales;
	internal float Opacity, Roughness, RoughnessMultiply, OpacityMultiply;
	internal float LayerScale, ScrollSpeed, Shimmer, FlatPower, Flattening;
	internal float Scattering, ScatteringDistance, Absorption, Phase, BehindWater;
	internal float LayerTiling, FlowTiling, FlowPeriod, FlowBlend;
	internal float RippleScale, RippleStrength, RainNormal;
	internal bool HasLayer => Layer != null || Ripples != null;
}
