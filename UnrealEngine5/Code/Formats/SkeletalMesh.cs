using Sandbox;
using System;
using System.IO;

namespace UnrealEngine5.Formats;

internal readonly record struct Bone( string Name, int Parent, Transform Local );

internal sealed record SkeletalMesh( Bone[] Bones, StaticMeshLod Lod, SkeletalMesh.Skin[] Weights, string[] Materials )
{
	public readonly record struct Skin( Color32 Indices, Color32 Weights );

	// FSkeletalMeshLODRenderData. Material ranges and bone palettes belong to the section.
	public static SkeletalMesh Read( BinaryReader r, Bone[] bones, string[] materials, BulkSource bulk )
	{
		if ( !r.Bool32() ) throw new NotSupportedException( "Uncooked skeletal mesh." );
		int count = r.Count( 32 );
		for ( int lod = 0; lod < count; ++lod )
		{
			int flags = r.ReadUInt16();
			bool stripped = r.Bool32(), inline = r.Bool32();
			SkipArray( r, 2 ); // RequiredBones
			if ( stripped || (flags & 2) != 0 ) continue;
			var sections = new StaticMeshLod.Section[r.Count( 65536 )];
			var maps = new ushort[sections.Length][];
			for ( int i = 0; i < sections.Length; ++i )
			{
				int strip = r.ReadUInt16();
				int material = r.ReadInt16(), first = r.ReadInt32(), triangles = r.Count( 8_000_000 );
				r.Bool32(); r.ReadByte(); r.Bool32(); r.Bool32(); // Tangents, mask, shadow, ray tracing
				int start = r.Count( 4_000_000 );
				int cloth = r.Count( 64 );
				for ( int j = 0; j < cloth; ++j ) SkipArray( r, 64 );
				var palette = maps[i] = new ushort[r.Count( bones.Length )];
				for ( int j = 0; j < palette.Length; ++j )
				{
					palette[j] = r.ReadUInt16();
					if ( palette[j] >= bones.Length ) throw new InvalidDataException( "Invalid section bone." );
				}
				int vertices = r.Count( 4_000_000 );
				r.BaseStream.Position += 26; // Max influences, cloth asset, GUID and LOD
				if ( (strip & 256) == 0 ) { SkipArray( r, 4 ); SkipArray( r, 8 ); }
				bool disabled = r.Bool32();
				sections[i] = new( material, first, disabled ? 0 : triangles, start, start + vertices - 1, false );
			}
			SkipArray( r, 2 ); // ActiveBoneIndices
			int size = r.Count( 512 << 20 );
			byte[] bytes = inline ? ReadInline( r, size ) : bulk.Read( r, 512 << 20 );
			if ( bytes == null ) throw new InvalidDataException( "Missing skeletal LOD." );
			using var data = new BinaryReader( new MemoryStream( bytes, false ) );
			data.ReadUInt16();
			int width = data.ReadByte();
			if ( width is not (2 or 4) || data.ReadInt32() != width ) throw new InvalidDataException( "Invalid skeletal index stride." );
			int length = data.Count( 24_000_000 );
			if ( length % 3 != 0 ) throw new InvalidDataException( "Invalid triangle count." );
			data.RequireBytes( width * length );
			var indices = new int[length];
			for ( int j = 0; j < length; ++j ) indices[j] = width == 2 ? data.ReadUInt16() : data.ReadInt32();
			var geometry = StaticMeshLod.FromUnrealIndices( StaticMeshLod.ReadVertices( data, false ), indices, sections );
			return new( bones, geometry, ReadWeights( data, geometry, maps ), materials );
		}
		throw new NotSupportedException( "No skeletal render LOD." );
	}

	static void SkipArray( BinaryReader r, int stride )
	{
		long size = (long)stride * r.Count( 32_000_000 );
		r.RequireBytes( size );
		r.BaseStream.Position += size;
	}

	static byte[] ReadInline( BinaryReader r, int size )
	{
		r.RequireBytes( size );
		return r.ReadBytes( size );
	}

	static Skin[] ReadWeights( BinaryReader r, StaticMeshLod lod, ushort[][] maps )
	{
		r.ReadUInt16();
		bool variable = r.Bool32();
		int max = r.Count( 32 ), influences = r.Count( 128_000_000 ), count = r.Count( 4_000_000 );
		int indexBytes = r.Bool32() ? 2 : 1, weightBytes = r.Bool32() ? 2 : 1;
		int size = influences * (indexBytes + weightBytes);
		if ( count != lod.Vertices.Length || max == 0 || (!variable && influences != count * max) ||
			r.ReadInt32() != 1 || r.ReadInt32() != size ) throw new InvalidDataException( "Invalid skin weight header." );
		var raw = ReadInline( r, size );
		var result = new Skin[count];
		var lookup = new uint[variable ? count : 0];
		if ( variable )
		{
			r.ReadUInt16();
			if ( r.ReadInt32() != count || r.ReadInt32() != 4 || r.ReadInt32() != count )
				throw new InvalidDataException( "Invalid skin weight lookup." );
			for ( int i = 0; i < count; ++i ) lookup[i] = r.ReadUInt32();
		}
		for ( int s = 0; s < maps.Length; ++s )
		{
			var section = lod.Sections[s];
			if ( section.Triangles == 0 ) continue;
			for ( int i = section.MinVertex; i <= section.MaxVertex; ++i )
			{
				int start = variable ? (int)(lookup[i] >> 8) : i * max * (indexBytes + weightBytes);
				int n = variable ? (byte)lookup[i] : max;
				if ( n > max || start > raw.Length - n * (indexBytes + weightBytes) ) throw new InvalidDataException( "Invalid skin range." );
				result[i] = Pack( maps[s], raw.AsSpan( start, n * indexBytes ), raw.AsSpan( start + n * indexBytes, n * weightBytes ), n );
			}
		}
		return result;
	}

	// Retain the four strongest influences. Round cumulative weights so the packed bytes sum to 255.
	internal static Skin Pack( ushort[] palette, ReadOnlySpan<byte> indices, ReadOnlySpan<byte> weights, int count )
	{
		Span<byte> ids = stackalloc byte[4];
		Span<int> top = stackalloc int[4];
		ids.Clear(); top.Clear();
		for ( int i = 0; i < count; ++i )
		{
			int weight = weights.Length == count ? weights[i] : BitConverter.ToUInt16( weights[(i * 2)..] );
			if ( weight <= top[3] ) continue;
			int id = indices.Length == count ? indices[i] : BitConverter.ToUInt16( indices[(i * 2)..] );
			if ( id >= palette.Length || palette[id] > 255 ) throw new InvalidDataException( "Bone outside skin palette." );
			int at = 3;
			while ( at > 0 && weight > top[at - 1] )
			{
				ids[at] = ids[at - 1];
				top[at] = top[at - 1];
				--at;
			}
			ids[at] = (byte)palette[id];
			top[at] = weight;
		}
		int sum = top[0] + top[1] + top[2] + top[3];
		if ( sum == 0 ) throw new InvalidDataException( "Vertex has no skin weights." );
		int total = 0, used = 0;
		for ( int i = 0; i < 4; ++i )
		{
			total += top[i];
			int target = (total * 255 + sum / 2) / sum;
			top[i] = target - used;
			used = target;
		}
		return new( new( ids[0], ids[1], ids[2], ids[3] ), new( (byte)top[0], (byte)top[1], (byte)top[2], (byte)top[3] ) );
	}
}
