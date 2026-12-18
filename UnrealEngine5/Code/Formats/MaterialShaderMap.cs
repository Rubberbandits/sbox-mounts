using System;
using System.Collections.Generic;
using System.IO;

namespace UnrealEngine5.Formats;

/// <summary>Inline shader metadata. The UE memory image is never executed or copied to the GPU.</summary>
internal sealed record MaterialShaderMap( byte Quality, bool Present, bool Valid, byte[] Hash = null,
	int ImageSize = 0, string[] Parameters = null, string Platform = null, byte[] LibraryHash = null )
{
	public MaterialUniformSet Uniforms { get; init; }
	public uint[] SortKeys { get; init; } = [];
	public byte[] Frequencies { get; init; } = [];

	internal static MaterialShaderMap[] Read( BinaryReader r, bool shaderDetails = false )
	{
		int count = r.Count( 256 );
		if ( count == 0 ) return [];
		var table = new string[r.Count( 65536 )];
		for ( int i = 0; i < table.Length; ++i )
		{
			table[i] = r.FString( 65536 );
			r.ReadUInt32(); // Name metadata
		}
		if ( r.ReadInt32() != count ) throw new InvalidDataException( "Shader map directory size mismatch." );
		var offsets = new int[count + 1];
		var quality = new byte[count];
		for ( int i = 0; i < count; ++i )
		{
			offsets[i] = r.ReadInt32();
			if ( (i == 0 ? offsets[i] != 0 : offsets[i] <= offsets[i - 1]) || r.ReadByte() != 4 )
				throw new InvalidDataException( "Invalid shader map directory." );
			quality[i] = r.ReadByte();
			if ( quality[i] > 4 ) throw new InvalidDataException( "Invalid shader quality." );
		}
		int size = offsets[count] = r.Count( int.MaxValue );
		r.RequireBytes( size );
		long start = r.BaseStream.Position;
		var result = new MaterialShaderMap[count];
		for ( int i = 0; i < count; ++i )
		{
			long end = start + offsets[i + 1];
			if ( end > start + size || end - r.BaseStream.Position < 4 )
				throw new InvalidDataException( "Shader record outside block." );
			result[i] = Record( table, r, quality[i], end, shaderDetails );
			if ( r.BaseStream.Position != end ) throw new InvalidDataException( "Unexpected shader record extent." );
		}
		return result;
	}

	static MaterialShaderMap Record( string[] table, BinaryReader r, byte quality, long end, bool shaderDetails )
	{
		// The map has its own FName table, including names absent from the Zen package.
		string Name()
		{
			uint index = r.ReadUInt32(), number = r.ReadUInt32();
			if ( index >= table.Length ) throw new InvalidDataException( "Unknown shader name." );
			return number == 0 ? table[index] : $"{table[index]}_{number - 1}";
		}
		if ( !r.Bool32() ) return new( quality, false, false );
		if ( !r.Bool32() ) return new( quality, true, false );
		if ( r.ReadByte() != quality || r.ReadInt32() != 4 )
			throw new InvalidDataException( "Shader map quality mismatch." );
		var hash = r.ReadBytes( 20 );
		for ( int i = 0; i < 2; ++i )
			if ( r.ReadInt32() != 8 || r.ReadInt32() != 5 ) throw new NotSupportedException( "Unknown material shader map version." );

		void Skip( long bytes )
		{
			if ( bytes > end - r.BaseStream.Position ) throw new InvalidDataException( "Shader data exceeds record." );
			r.BaseStream.Position += bytes;
		}
		int image = r.Count( int.MaxValue );
		long start = r.BaseStream.Position;
		Skip( image );
		int types = r.Count( 65536 );
		Dictionary<int, string> patches = null;
		for ( int i = 0; i < types; ++i )
		{
			var type = Name();
			int size = r.Count( int.MaxValue );
			if ( i == 0 && type == "FMaterialShaderMapContent" && size == MaterialUniformImage.RootSize )
				patches = [];
			Skip( 20 );
		}
		Skip( 8L * (r.Count( 1048576 ) + r.Count( 1048576 )) );
		int pointers = r.Count( 65536 ), parameters = r.Count( 65536 ), platforms = r.Count( 65536 );
		var names = new string[parameters];
		void Fixups( int width, bool pair, string parameter = null )
		{
			int count = r.Count( 1048576 );
			if ( count * (pair ? 8L : 4L) > end - r.BaseStream.Position ) throw new InvalidDataException( "Truncated fixups." );
			for ( int j = 0; j < count; ++j )
			{
				if ( pair ) r.ReadInt32();
				int dst = r.ReadInt32();
				if ( dst < 0 || dst > image - width ) throw new InvalidDataException( "Shader fixup outside image." );
				if ( patches != null && parameter != null && (patches.Count >= 65536 || !patches.TryAdd( dst, parameter )) )
					throw new InvalidDataException( "Invalid uniform name fixup table." );
			}
		}
		for ( int i = 0; i < pointers; ++i ) { r.ReadUInt64(); Fixups( 8, true ); }
		for ( int i = 0; i < parameters; ++i ) { names[i] = Name(); Fixups( 12, false, names[i] ); }
		for ( int i = 0; i < platforms; ++i ) { Name(); Fixups( 8, false ); }
		bool library = r.Bool32();
		string platform = Name();
		if ( r.BaseStream.Position + (library ? 20 : 0) != end )
			throw new InvalidDataException( "Unexpected shader record extent." );
		var map = new MaterialShaderMap( quality, true, true, hash, image, names, platform, library ? r.ReadBytes( 20 ) : null );
		// Keep unknown image layouts as opaque metadata. Read only verified
		// fields in place so a cached parent never retains a package or image.
		if ( patches == null || platform != "PCD3D_SM6" ) return map;
		var source = new MaterialUniformImage( r, start, image, patches );
		var uniforms = source.Uniforms( shaderDetails );
		var (keys, frequencies) = shaderDetails ? source.Shaders() : (Array.Empty<uint>(), Array.Empty<byte>());
		r.BaseStream.Position = end;
		return map with { Uniforms = uniforms, SortKeys = keys, Frequencies = frequencies };
	}
}
