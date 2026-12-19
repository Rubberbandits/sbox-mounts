using Sandbox;
using System;
using System.IO;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Base;

// A native VTEX with no additional compression. UE and Source 2 both lay out the smallest
// mip first, with all slices of each mip adjacent. Keep GPU blocks intact.
internal static class SourceTexture
{
	internal const int HeaderBytes = 40;
	internal const int PixelStart = SourceResource.DataStart + HeaderBytes;
	internal const int Cube = 0x10, Array = 0x40;

	// VTEX_Format_t, block width and bytes per block.
	static (byte Id, int Block, int Size) Layout( ImageFormat format ) => format switch
	{
		ImageFormat.DXT1 => (1, 4, 8),
		ImageFormat.DXT5 => (2, 4, 16),
		ImageFormat.I8 => (3, 1, 1),
		ImageFormat.RGBA8888 => (4, 1, 4),
		ImageFormat.R16 => (5, 1, 2),
		ImageFormat.R16F => (8, 1, 2),
		ImageFormat.RGBA16161616F => (10, 1, 8),
		ImageFormat.RGBA32323232F => (14, 1, 16),
		ImageFormat.BC6H => (19, 4, 16),
		ImageFormat.BC7 => (20, 4, 16),
		ImageFormat.ATI2N => (21, 4, 16),
		ImageFormat.ATI1N => (27, 4, 8),
		ImageFormat.BGRA8888 => (28, 1, 4),
		_ => default
	};

	internal static int[] Offsets( ImageFormat format, int width, int height, int mips, int faces )
	{
		var (_, block, bytes) = Layout( format );
		if ( bytes == 0 || mips is < 1 or > 15 || width is < 1 or > 16384 || height is < 1 or > 16384 ||
			faces is < 1 or > 2048 || (Math.Max( width, height ) >> (mips - 1)) == 0 ) return null;
		var result = new int[mips + 1];
		result[mips] = PixelStart;
		for ( int i = mips - 1; i >= 0; --i )
		{
			int w = (Math.Max( 1, width >> i ) + block - 1) / block;
			int h = (Math.Max( 1, height >> i ) + block - 1) / block;
			long end = result[i + 1] + (long)w * h * bytes * faces;
			if ( end > int.MaxValue ) return null;
			result[i] = (int)end;
		}
		return result;
	}

	internal static byte[] Compile( CookedTexture t, int maxBytes = int.MaxValue )
	{
		if ( t.Cube && (t.ArraySlices != 0 || t.Width != t.Height) || t.ArraySlices < 0 ) return null;
		int faces = t.Cube ? 6 : Math.Max( 1, t.ArraySlices );
		var format = t.Format == ImageFormat.DXT3 ? ImageFormat.RGBA8888 : t.Format;
		var offsets = Offsets( format, t.Width, t.Height, t.MipCount, faces );
		if ( offsets == null || offsets[0] > maxBytes ) return null;
		var input = t.Format == ImageFormat.DXT3
			? Offsets( ImageFormat.DXT5, t.Width, t.Height, t.MipCount, faces ) : offsets;
		if ( input == null || input[0] - PixelStart != t.Pixels.Length ) return null;
		var bytes = new byte[offsets[0]];
		using var w = new BinaryWriter( new MemoryStream( bytes, true ) );
		SourceResource.Header( w, HeaderBytes );
		w.Write( (ushort)1 );
		w.Write( (ushort)(t.Cube ? Cube : t.ArraySlices > 0 ? Array : 0) );
		for ( int i = 0; i < 4; ++i ) w.Write( 1f );
		w.Write( (ushort)t.Width );
		w.Write( (ushort)t.Height );
		w.Write( (ushort)Math.Max( 1, t.ArraySlices ) );
		w.Write( Layout( format ).Id );
		w.Write( (byte)t.MipCount );
		w.Write( 0 ); // Unused picmip.
		w.Write( 0 ); // No extra data.
		w.Write( 0 );
		if ( t.Format == ImageFormat.DXT3 ) ExpandDxt3( t, faces, bytes.AsSpan( PixelStart ) );
		else w.Write( t.Pixels );
		return bytes;
	}

	// VTEX has no BC2 identifier. Preserve the four-bit alpha and four-color
	// palette, including cropped blocks in small mips, without another lossy pass.
	static void ExpandDxt3( CookedTexture t, int faces, Span<byte> output )
	{
		static void Color( int rgb, Span<byte> dst )
		{
			int r = rgb >> 11, g = rgb >> 5 & 63, b = rgb & 31;
			dst[0] = (byte)(r << 3 | r >> 2);
			dst[1] = (byte)(g << 2 | g >> 4);
			dst[2] = (byte)(b << 3 | b >> 2);
		}

		ReadOnlySpan<byte> src = t.Pixels;
		Span<byte> palette = stackalloc byte[12];
		for ( int mip = t.MipCount - 1; mip >= 0; --mip )
		{
			int w = Math.Max( 1, t.Width >> mip ), h = Math.Max( 1, t.Height >> mip );
			for ( int face = 0; face < faces; ++face )
			{
				for ( int y = 0; y < h; y += 4 )
					for ( int x = 0; x < w; x += 4 )
					{
						Color( src[8] | src[9] << 8, palette );
						Color( src[10] | src[11] << 8, palette[3..] );
						for ( int c = 0; c < 3; ++c )
						{
							palette[6 + c] = (byte)((2 * palette[c] + palette[c + 3]) / 3);
							palette[9 + c] = (byte)((palette[c] + 2 * palette[c + 3]) / 3);
						}
						for ( int v = 0; v < 4 && y + v < h; ++v )
							for ( int u = 0; u < 4 && x + u < w; ++u )
							{
								int index = src[12 + v] >> (2 * u) & 3;
								var pixel = output[(4 * ((y + v) * w + x + u))..];
								palette.Slice( 3 * index, 3 ).CopyTo( pixel );
								pixel[3] = (byte)((src[2 * v + u / 2] >> (4 * (u & 1)) & 15) * 17);
							}
						src = src[16..];
					}
				output = output[(w * h * 4)..];
			}
		}
	}
}
