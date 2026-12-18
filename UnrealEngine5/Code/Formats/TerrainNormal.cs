using Sandbox;
using System;
using System.IO;

namespace UnrealEngine5.Formats;

internal sealed partial record CookedTexture
{
	// The native terrain NHO sampler reads normal XY, height and AO. Preserve
	// the cooked normal mip chain but never expose a DP's colour mask as AO.
	internal CookedTexture TerrainNormal()
	{
		if ( Cube || ArraySlices != 0 || Format is not (ImageFormat.BC7 or ImageFormat.DXT1) ) return null;
		if ( Width <= 0 || Width != Height || Width > 16384 || (Width & (Width - 1)) != 0 ||
			MipCount is < 1 or > 15 || Width >> (MipCount - 1) == 0 )
			throw new InvalidDataException( "Invalid terrain normal mip dimensions." );

		int total = 0;
		for ( int mip = 0; mip < MipCount; ++mip )
		{
			int side = Width >> mip;
			total += side * side * 4;
			if ( total > MaxBytes ) throw new InvalidDataException( "Oversized terrain normal." );
		}
		var pixels = new byte[total];
		int src = Pixels.Length, dst = total;
		for ( int mip = 0; mip < MipCount; ++mip )
		{
			int side = Width >> mip, blocks = (side + 3) / 4;
			int size = blocks * blocks * (Format == ImageFormat.BC7 ? 16 : 8);
			src -= size;
			if ( src < 0 ) throw new InvalidDataException( "Incomplete terrain normal." );
			var level = new CookedTexture( side, side, 1, Format, Pixels.AsSpan( src, size ).ToArray() );
			var rgba = level.DecodeSheet( false ).Pixels;
			dst -= rgba.Length;
			for ( int i = 0; i < rgba.Length; i += 4 )
			{
				// Local XY are the terrain UVs. TransformNormal negates Y after
				// NoTiling rotates both the sample UV and its normal. Flipping
				// here too makes the combined normal rotation the inverse UV rotation.
				pixels[dst + i] = rgba[i];
				pixels[dst + i + 1] = (byte)(255 - rgba[i + 1]);
				pixels[dst + i + 2] = 128;
				pixels[dst + i + 3] = 255;
			}
		}
		return new( Width, Height, MipCount, ImageFormat.RGBA8888, pixels );
	}
}
