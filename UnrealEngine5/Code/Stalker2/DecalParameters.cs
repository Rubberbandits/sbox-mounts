using System;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>Inputs of the cooked decal master, after texture-switch and parent resolution.</summary>
internal static class DecalParameters
{
	internal static void Apply( UnrealMaterial material, MaterialValues values )
	{
		ParameterValue Input( ParameterType type, string name ) => values.All.TryGetValue( new( type, name ), out var entry )
			? entry : default;

		// M_Decal_Fire has a hardwired height texture, no texture parameters.
		// UE 5.5 EMaterialProperty bits 1,5,6,7,8 are opacity, base color and
		// surface response. There is no emissive output. Approximate the
		// missing graph as a static scorch with noise and radial falloff.
		const ulong scorchOutputs = (1UL << 1) | (1UL << 5) | (1UL << 6) | (1UL << 7) | (1UL << 8);
		if ( material.Albedo == null && material.Opacity == null && material.Blend == BlendMode.Translucent &&
			values.Cache?.Get<ulong>( 43 ) == scorchOutputs &&
			values.Cache.Items( 22 ) is [MaterialReference { Path: string noise }] &&
			noise.EndsWith( "/VFX_share/TexturesTiling/T_VFX_Noise_005_H", StringComparison.OrdinalIgnoreCase ) &&
			Input( ParameterType.Scalar, "exp" ).Data is float power && power is > 0 and <= 16 &&
			Input( ParameterType.Scalar, "exp_1" ).Data is float )
		{
			material.Opacity = noise;
			material.Tint = Color.Black;
			material.Decal = new( true, null, 1, RadialPower: power );
			return;
		}

		// Cinematic reveal decals retain the completed image and a separate BC7
		// mask. Its alpha holds the silhouette, RGB is a noisy transition field.
		if ( material.Albedo == null && material.Opacity == null &&
			Input( ParameterType.Texture, "maintexture" ).TexturePath is string main &&
			Input( ParameterType.Texture, "mask" ).TexturePath is string mask &&
			Input( ParameterType.Scalar, "percentage" ).Data is float )
		{
			material.Albedo = main;
			material.Opacity = mask;
			material.Decal = new( false, null, 1, MaskAlpha: true );
			return;
		}

		// The weather-driven puddle master has no diffuse input. Keep the
		// static red mask, roughness and radial boundary without animating rain.
		if ( material.Albedo == null && material.Opacity == null &&
			values.Enabled( "use_radial_fade", false ) && values.Enabled( "use_mask_(cheaper_without)", false ) &&
			Input( ParameterType.Texture, "puddles_mask" ).TexturePath is string puddles &&
			Input( ParameterType.Vector, "puddle_mask_channel" ).Data is Color { r: 1, g: 0, b: 0 } &&
			Input( ParameterType.Vector, "water_color" ).Data is Color water &&
			Input( ParameterType.Scalar, "roughnesspuddles" ).Data is float gloss && float.IsFinite( gloss ) )
		{
			material.Opacity = puddles;
			material.Tint = new Color( water.r, water.g, water.b, 1 );
			material.Decal = new( true, gloss, 1, RadialPower: 1, ColorMix: Math.Clamp( water.a, 0, 1 ) );
			return;
		}

		// Wet marks, fungus and painted symbols can request a constant color with
		// a separate opacity mask. A missing texture alone never enables this.
		bool solid = false;
		if ( Input( ParameterType.Vector, "color" ).Data is Color color &&
			float.IsFinite( color.r ) && float.IsFinite( color.g ) && float.IsFinite( color.b ) )
		{
			material.Tint = new Color( color.r, color.g, color.b, 1 );
			solid = !values.Enabled( "usediffuse" ) && values.Enabled( "usecustomopacity", false ) &&
				(material.Albedo == null || material.Albedo.EndsWith( "/T_white", StringComparison.OrdinalIgnoreCase ));
		}

		// An authored RHO can have a variant suffix, e.g. explosion_gas_RHO_02.
		// The blue channel is coverage, even when unused opacity parameters remain
		// in the parent table. Respect the resolved custom-opacity switch.
		if ( values.Enabled( "userho", false ) && !values.Enabled( "usecustomopacity" ) &&
			material.Packed is string packed && packed.Contains( "_RHO_", StringComparison.OrdinalIgnoreCase ) )
		{
			material.Opacity = null;
			material.PackedOpacity = true;
		}

		float? Scalar( string name ) => Input( ParameterType.Scalar, name ) is { Depth: > 0, Data: float number } &&
			float.IsFinite( number ) ? number : null;
		float? multiplier = Scalar( "roughnessmultiply" );
		float? roughness = Scalar( "roughness" );
		// The default RHO swatch has red = 1. Only emit a uniform RMO texture
		// when an instance actually supplied a roughness value or multiplier.
		if ( !roughness.HasValue && multiplier.HasValue &&
			material.Packed?.EndsWith( "/T_mask_Vt", StringComparison.OrdinalIgnoreCase ) == true )
			roughness = 1;
		material.Decal = new( solid, roughness, multiplier ?? 1 );
	}
}
