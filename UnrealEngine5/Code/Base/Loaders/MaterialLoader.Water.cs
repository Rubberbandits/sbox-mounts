using System;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Base;

internal enum WaterPass { Mesh, Body, Layer }

internal sealed partial class MaterialLoader
{
	internal const string BodyName = "water_body.vmat";
	internal const string LayerName = "water_layer.vmat";
	internal const string BodyShader = "shaders/water.shader";
	internal const string WaterShader = "shaders/ue5/water.shader";

	// Single Layer Water has separate absorption and scattering. The finite
	// s&box body exposes one fog range. Approximate the transport distance
	// using one optical depth, capped at the authored scattering distance.
	internal static float WaterDepth( UnrealWater w )
	{
		float distance = Math.Max( w.ScatteringDistance, 1 );
		float scattering = Math.Max( w.Scattering, 0 ) * (1 - Math.Clamp( w.Phase, -1, 1 )) / distance;
		float extinction = Math.Max( 1 / distance, w.Absorption + scattering );
		return Math.Clamp( UnrealSpace.InchesPerCm / extinction, 1, 4096 );
	}

	static SurfaceParameters<T> WaterParameters<T>( UnrealWater w, WorldProfile profile, WaterPass pass,
		Func<string, int, T> load, T white ) where T : class
	{
		T Map( string path ) => path == null ? white : load( path, profile.Color ) ?? white;
		var normal = Map( w.Normal );
		float strength = Math.Clamp( w.Shimmer * (1 - 0.5f * w.FlatPower) / Math.Max( 1, w.Flattening ), 0, 4 );
		if ( pass == WaterPass.Body )
		{
			// WaterBody accepts only the engine water shader. Its normal field
			// measures a repeat in inches and scrolls by DetailTime / sqrt(scale).
			var body = new SurfaceParameters<T>( BodyShader );
			float scale = Math.Clamp( 1000 * UnrealSpace.InchesPerCm / Math.Max( w.LayerScale, 0.001f ), 1, 4096 );
			body.SetTexture( "g_tDetailNormal", normal );
			body.Set( "DetailScale", scale );
			body.Set( "DetailSpeed", Math.Clamp( w.ScrollSpeed * MathF.Sqrt( scale ), 0, 10 ) );
			body.Set( "DetailStrength", strength );
			body.Set( "SurfaceColor", w.Albedo );
			body.Set( "UndersideColor", w.Albedo );
			// An albedo layer already applies the instance opacity. Rain alone
			// covers just the rings and leaves the base water visible underneath.
			body.Set( "Opacity", w.Layer == null ? w.Opacity : 0f );
			body.Set( "UndersideOpacity", w.Opacity );
			body.Set( "g_fRoughness", w.Roughness );
			body.Set( "WaterFogColor", w.Albedo * Math.Clamp( w.BehindWater, 0, 1 ) );
			body.Set( "WaterFogDepthRange", new Vector2( 0, WaterDepth( w ) ) );
			body.Set( "WaterFogDepthCurve", 1f );
			body.Set( "RefractionStrength", 1f );
			return body;
		}

		// The standalone mesh and the extra film on finite water share the
		// same material expression inputs. Only the mesh needs the base colour.
		var surface = new SurfaceParameters<T>( WaterShader );
		surface.SetFeature( "F_TRANSLUCENT", 1 );
		surface.SetFeature( "F_RENDER_BACKFACES", pass == WaterPass.Mesh ? 1 : 0 );
		surface.Set( "g_bLayerOnly", pass == WaterPass.Layer );
		surface.Set( "g_bHasLayer", w.Layer != null );
		surface.Set( "g_bHasFlow", w.Flow != null );
		surface.Set( "g_bHasRain", w.Ripples != null );
		surface.SetTexture( "g_tNormal", normal );
		surface.SetTexture( "g_tColor", Map( w.Layer ) );
		surface.SetTexture( "g_tFlow", Map( w.Flow ) );
		surface.SetTexture( "g_tRipples", Map( w.Ripples ) );
		surface.SetTexture( "g_tRippleMask", Map( w.RippleMask ) );
		surface.SetTexture( "g_tDistortion", Map( w.Distortion ) );
		surface.Set( "g_vBaseColor", w.Albedo );
		surface.Set( "g_vLayerTint", w.Tint );
		surface.Set( "g_vWorldOrigin", w.WorldOrigin );
		surface.Set( "g_vRoughnessMask", w.RoughnessMask );
		surface.Set( "g_vOpacityMask", w.OpacityMask );
		surface.Set( "g_vShimmerScales", w.ShimmerScales );
		surface.Set( "g_vSurface", new Vector4( w.Opacity, w.OpacityMultiply, w.Roughness, w.RoughnessMultiply ) );
		surface.Set( "g_vFlowSettings", new Vector4( w.LayerTiling, w.FlowTiling, w.FlowPeriod, w.FlowBlend ) );
		surface.Set( "g_vWaves", new Vector3( w.LayerScale, w.ScrollSpeed, strength ) );
		surface.Set( "g_vRain", new Vector3( w.RippleScale, w.RippleStrength, w.RainNormal ) );
		return surface;
	}
}
