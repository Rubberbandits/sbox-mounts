using Sandbox;
using System;
using System.IO;

namespace UnrealEngine5.Formats;

/// <summary>A desktop Texture2D with resident GPU mip data, smallest mip first.</summary>
internal sealed partial record CookedTexture( int Width, int Height, int MipCount, ImageFormat Format, byte[] Pixels )
{
	public bool Cube { get; init; }
	public int ArraySlices { get; init; }
	ImageFormat? PlatformFormat { get; init; }
	const int MaxBytes = 512 * 1024 * 1024;

	/// <summary>Start immediately after UObject properties and the optional object GUID in a Zen export.</summary>
	public static CookedTexture ReadTexture2D( BinaryReader reader, ZenPackage package, Func<BulkData, byte[]> readExternal = null, bool topMipOnly = false, int maxDimension = 16384, bool cube = false, bool array = false )
	{
		// UTexture and UTexture2D each serialize a pair of strip flags.
		if ( (reader.ReadUInt16() & 3) != 1 || (reader.ReadUInt16() & 2) != 0 )
			throw new NotSupportedException( "Expected a texture without editor data and with render data." );
		if ( !reader.Bool32() || (!cube && !array && !reader.Bool32()) ) throw new NotSupportedException( "Expected cooked mip payloads." );
		string format = package.ReadName( reader );
		if ( format == "None" ) throw new InvalidDataException( "Texture has no platform data." );
		long start = reader.BaseStream.Position;
		long size = reader.ReadInt64();
		if ( size < 8 || size > reader.BaseStream.Length - start ) throw new InvalidDataException( "Invalid texture platform extent." );
		var result = Read( reader, new( package.BulkMap, readExternal ), topMipOnly, maxDimension, cube, array );
		if ( topMipOnly && reader.BaseStream.Position <= start + size ) reader.BaseStream.Position = start + size;
		if ( reader.BaseStream.Position != start + size || (result.PlatformFormat ?? result.Format) != Layout( format ).Format )
			throw new InvalidDataException( "Texture platform data does not match its header." );
		return result;
	}

	// FTexturePlatformData begins after the platform FName and skip offset.
	public static CookedTexture Read( BinaryReader reader, BulkSource bulk = default, bool topMipOnly = false, int maxDimension = 16384, bool cube = false, bool array = false )
	{
		if ( reader.ReadByte() != 0 ) throw new NotSupportedException( "Texture references derived data." );
		reader.RequireBytes( 15 );
		reader.BaseStream.Position += 15;
		int width = reader.Count( 65536 ), height = reader.Count( 65536 );
		uint packed = reader.ReadUInt32();
		bool cpuCopy = !cube && !array && (packed & (1u << 29)) != 0;
		if ( cpuCopy ) packed &= ~(1u << 29);
		int slices = array ? (int)(packed & 0x1fffffff) : cube ? 6 : 1;
		if ( slices is < 1 or > 2048 || (packed & ~(1u << 30)) != (cube ? 0x80000006u : (uint)slices) ||
			cube && (array || width != height) )
			throw new NotSupportedException( "Unexpected texture slice layout." );
		var layout = Layout( reader.FString( 64 ) );
		if ( (packed & (1u << 30)) != 0 )
		{
			uint extData = reader.ReadUInt32();
			uint tail = reader.ReadUInt32();
			if ( extData != 0 || tail > 1 ) throw new NotSupportedException( "Platform-specific texture packing." );
		}

		// Engine lighting LUTs carry their actual linear FImage in the CPU copy.
		// The serialized GPU payload after it is only a four-pixel-wide proxy.
		CookedTexture image = null;
		if ( cpuCopy )
		{
			int w = reader.Count( 16384 ), h = reader.Count( 16384 );
			if ( w == 0 || h == 0 || reader.ReadInt32() != 1 ) throw new InvalidDataException( "Invalid CPU texture dimensions." );
			var (format, stride) = reader.ReadByte() switch
			{
				4 => (ImageFormat.RGBA16161616F, 8),
				5 => (ImageFormat.RGBA32323232F, 16),
				_ => throw new NotSupportedException( "Unsupported raw CPU image." )
			};
			if ( reader.ReadByte() != 0 ) throw new NotSupportedException( "Expected linear CPU image." );
			long length = reader.ReadInt64();
			if ( length != (long)w * h * stride || length > MaxBytes ) throw new InvalidDataException( "Invalid CPU texture payload." );
			reader.RequireBytes( length );
			image = new( w, h, 1, format, reader.ReadBytes( (int)length ) ) { PlatformFormat = layout.Format };
		}

		reader.Count( 31 ); // FirstMipToSerialize, the mip array already excludes stripped levels.
		int count = reader.Count( 15 );
		var levels = new byte[count][];
		int total = 0, first = 0;
		for ( int i = 0; i < count; ++i )
		{
			bool skip = !topMipOnly && i + 1 < count && (Math.Max( width, height ) >> i) > maxDimension;
			var pixels = bulk.Read( reader, MaxBytes - total, skip );
			int w = reader.Count( 16384 ), h = reader.Count( 16384 );
			int depth = reader.ReadInt32();
			if ( w == 0 || h == 0 || depth != slices && !(cube && depth == 1) ) throw new InvalidDataException( "Invalid 2D mip dimensions." );
			if ( i == 0 )
			{
				// A cook may have removed high resolution levels. Use the actual first mip.
				if ( w > width || h > height ) throw new InvalidDataException( "Mip exceeds texture dimensions." );
				width = w;
				height = h;
			}
			else if ( w != Math.Max( 1, width >> i ) || h != Math.Max( 1, height >> i ) || (Math.Max( width, height ) >> i) == 0 )
				throw new InvalidDataException( "Invalid texture mip chain." );

			if ( pixels is null )
			{
				if ( i != first ) throw new InvalidDataException( "Missing mip inside resident chain." );
				++first;
				continue;
			}
			long expected = (long)((w + layout.Block - 1) / layout.Block) * ((h + layout.Block - 1) / layout.Block) * layout.Bytes * slices;
			if ( pixels.Length != expected ) throw new InvalidDataException( $"Expected {expected} bytes for mip {i}, got {pixels.Length}." );
			if ( topMipOnly ) return image ?? new( w, h, 1, layout.Format, pixels ) { Cube = cube, ArraySlices = array ? slices : 0 };
			levels[i] = pixels;
			total += pixels.Length;
		}
		if ( reader.Bool32() )
		{
			if ( cube || array || count != 0 ) throw new NotSupportedException( "Mixed conventional and virtual mips." );
			return ReadVirtual( reader, bulk, layout, maxDimension );
		}
		if ( first == count ) throw new InvalidDataException( "Texture has no resident mips." );

		if ( image != null ) return image;
		var result = levels[first];
		if ( count - first > 1 )
		{
			result = new byte[total];
			for ( int i = first; i < count; ++i )
			{
				total -= levels[i].Length;
				levels[i].CopyTo( result, total );
			}
		}
		return new( Math.Max( 1, width >> first ), Math.Max( 1, height >> first ), count - first, layout.Format, result )
			{ Cube = cube, ArraySlices = array ? slices : 0 };
	}

	static (ImageFormat Format, int Block, int Bytes) Layout( string format ) => format switch
	{
		"PF_DXT1" => (ImageFormat.DXT1, 4, 8),
		"PF_DXT3" => (ImageFormat.DXT3, 4, 16),
		"PF_DXT5" => (ImageFormat.DXT5, 4, 16),
		"PF_BC4" => (ImageFormat.ATI1N, 4, 8),
		"PF_BC5" => (ImageFormat.ATI2N, 4, 16),
		"PF_BC6H" => (ImageFormat.BC6H, 4, 16),
		"PF_BC7" => (ImageFormat.BC7, 4, 16),
		"PF_G16" => (ImageFormat.R16, 1, 2),
		"PF_R16F" => (ImageFormat.R16F, 1, 2),
		"PF_G8" or "PF_R8" => (ImageFormat.I8, 1, 1),
		"PF_R8G8B8A8" => (ImageFormat.RGBA8888, 1, 4),
		"PF_B8G8R8A8" => (ImageFormat.BGRA8888, 1, 4),
		"PF_FloatRGBA" => (ImageFormat.RGBA16161616F, 1, 8),
		"PF_A32B32G32R32F" => (ImageFormat.RGBA32323232F, 1, 16),
		_ => throw new NotSupportedException( $"Unsupported UE pixel format {format}." )
	};
}
