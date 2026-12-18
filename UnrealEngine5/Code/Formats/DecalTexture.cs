using Sandbox;
using System;

namespace UnrealEngine5.Formats;

internal sealed partial record CookedTexture
{
	internal CookedTexture DecalRmo { get; init; }

	internal CookedTexture DecalColor( CookedTexture mask, bool packed ) =>
		ProjectDecal( this, mask, packed, null, 0 );

	// Native decals read color and coverage together. Keep the original mask
	// resolution even if the base color is smaller or supplied by a vector.
	internal static CookedTexture ProjectDecal( CookedTexture color, CookedTexture mask, bool packed,
		DecalInputs? inputs, float metallic )
	{
		if ( mask is not { Cube: false, ArraySlices: 0 } ||
			mask.Format is not (ImageFormat.DXT1 or ImageFormat.BC7 or ImageFormat.I8 or ImageFormat.R16 or ImageFormat.ATI1N) )
			return null;
		if ( color == null && inputs?.ConstantColor != true ||
			color != null && (color.Cube || color.ArraySlices != 0 || color.Format is not (ImageFormat.DXT1 or ImageFormat.BC7)) )
			return null;
		bool grayscale = mask.Format is not (ImageFormat.DXT1 or ImageFormat.BC7);
		if ( grayscale && packed ) return null;
		int width = Math.Max( color?.Width ?? 0, mask.Width ), height = Math.Max( color?.Height ?? 0, mask.Height );
		if ( width <= 0 || height <= 0 || (long)width * height * 4 > MaxBytes ) return null;
		var opacity = mask.DecodeSheet( false );
		var source = color?.DecodeSheet( false );
		var pixels = new byte[width * height * 4];
		int channel = grayscale || inputs?.MaskAlpha == true ? 3 : packed ? 2 : 0;
		float radialPower = inputs?.RadialPower ?? 0;
		byte min = 255, max = 0;
		for ( int y = 0; y < height; y++ )
			for ( int x = 0; x < width; x++ )
			{
				int dst = 4 * (y * width + x);
				if ( source != null )
				{
					int rgb = 4 * ((y * source.Height / height) * source.Width + x * source.Width / width);
					pixels[dst] = source.Pixels[rgb];
					pixels[dst + 1] = source.Pixels[rgb + 1];
					pixels[dst + 2] = source.Pixels[rgb + 2];
				}
				else pixels[dst] = pixels[dst + 1] = pixels[dst + 2] = 255; // DecalDefinition.Tint carries the color.
				int alpha = 4 * ((y * mask.Height / height) * mask.Width + x * mask.Width / width);
				byte coverage = opacity.Pixels[alpha + channel];
				if ( radialPower > 0 )
				{
					float u = (2 * x + 1f) / width - 1, v = (2 * y + 1f) / height - 1;
					float fade = Math.Clamp( 1 - u * u - v * v, 0, 1 );
					coverage = (byte)(coverage * (radialPower == 1 ? fade : MathF.Pow( fade, radialPower )));
				}
				pixels[dst + 3] = coverage;
				min = Math.Min( min, coverage );
				max = Math.Max( max, coverage );
			}
		// Reject a constant coverage swatch on a tint-only mark. Rendering it
		// would project a billboard-sized solid rectangle onto nearby surfaces.
		if ( max == 0 || source == null && min == max ) return null;
		return new( width, height, 1, ImageFormat.RGBA8888, pixels )
		{
			DecalRmo = DecalRoughness( packed ? opacity : null, inputs, metallic )
		};
	}

	static CookedTexture DecalRoughness( CookedTexture rho, DecalInputs? inputs, float metallic )
	{
		if ( rho == null && inputs?.Roughness == null ) return null;
		static byte Pack( float value ) => (byte)MathF.Round( Math.Clamp( value, 0, 1 ) * 255 );
		float scale = inputs?.RoughnessMultiplier ?? 1;
		byte metal = Pack( metallic );
		var data = new byte[rho?.Pixels.Length ?? 4];
		for ( int i = 0; i < data.Length; i += 4 )
		{
			float roughness = rho != null ? rho.Pixels[i] / 255f : inputs.Value.Roughness.Value;
			data[i] = Pack( roughness * scale );
			data[i + 1] = metal;
			data[i + 2] = data[i + 3] = 255; // Blue is opacity in RHO, never AO.
		}
		return new( rho?.Width ?? 1, rho?.Height ?? 1, 1, ImageFormat.RGBA8888, data );
	}
}
