using Sandbox;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace UnrealEngine5.Formats;

/// <summary>The renderable part of one cooked static mesh LOD, converted to s&amp;box space.</summary>
internal sealed record StaticMeshLod( Vertex[] Vertices, int[] Indices, StaticMeshLod.Section[] Sections )
{
	public readonly record struct Section( int Material, int FirstIndex, int Triangles, int MinVertex, int MaxVertex, bool Collision, bool CastShadow = true );

	// Count partial reads, not intentionally stripped LODs or the native eight-level cap.
	// Metadata on the first resident level also permits a count by unique source path.
	static int truncatedChains;
	public static int TruncatedChains => truncatedChains;
	public int SourceLevels { get; private set; }
	public int UnreadLevels { get; private set; }
	public float DeviationInches { get; private set; }
	public int CoverageResolution { get; init; }

	// Compact stripped levels. s&box's ModelBuilder accepts levels 0 through 7.
	public static StaticMeshLod[] ReadLods( BinaryReader reader, int minorVersion, BulkSource bulk, int lodCount )
	{
		if ( minorVersion is < 0 or > 5 ) throw new NotSupportedException( $"Unsupported UE5.{minorVersion} LOD header." );
		var result = new List<StaticMeshLod>();
		for ( int i = 0; i < lodCount && result.Count < 8; ++i )
		{
			try
			{
				var lod = ReadLod( reader, minorVersion, bulk, i + 1 < lodCount && result.Count < 7,
					ReadBuffers, out float deviation );
				if ( lod == null ) continue;
				if ( float.IsFinite( deviation ) && deviation > 0 )
					lod.DeviationInches = deviation * UnrealSpace.InchesPerCm;
				result.Add( lod );
			}
			catch ( Exception e ) when ( result.Count > 0 && e is InvalidDataException or NotSupportedException or EndOfStreamException )
			{
				// Keep the complete higher-detail levels already validated.
				result[0].UnreadLevels = lodCount - i;
				Interlocked.Increment( ref truncatedChains );
				break;
			}
		}
		if ( result.Count == 0 ) throw new NotSupportedException( "No resident static mesh LOD." );
		result[0].SourceLevels = lodCount;
		return result.ToArray();
	}

	internal static Section[] ReadSections( BinaryReader reader, int minorVersion )
	{
		ReadStripFlags( reader );
		var sections = new Section[reader.Count( 65536 )];
		for ( int i = 0; i < sections.Length; ++i )
		{
			sections[i] = new( reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(),
				reader.Bool32(), reader.Bool32() );
			reader.Bool32(); // Force opaque
			reader.Bool32(); // Visible in ray tracing
			if ( minorVersion >= 1 ) reader.Bool32(); // Affect distance field lighting
		}
		return sections;
	}

	// Like the visual chain, skip stripped levels and missing optional bulk.
	// Once a resident level is available, no subsequent buffers are needed.
	internal static T ReadFirst<T>( BinaryReader reader, BulkSource bulk, int lodCount,
		Func<BinaryReader, Section[], bool, T> decode ) where T : class
	{
		for ( int i = 0; i < lodCount; ++i )
		{
			var first = ReadLod( reader, 5, bulk, i + 1 < lodCount, decode, out _, firstOnly: true );
			if ( first != null ) return first;
		}
		throw new NotSupportedException( "No resident static mesh LOD." );
	}

	static T ReadLod<T>( BinaryReader reader, int minorVersion, BulkSource bulk, bool advance,
		Func<BinaryReader, Section[], bool, T> decode, out float deviation, bool firstOnly = false ) where T : class
	{
		var sections = ReadSections( reader, minorVersion );
		deviation = reader.ReadSingle(); // MaxDeviation in UE centimetres
		bool cookedOut = reader.Bool32(), inline = reader.Bool32();
		if ( cookedOut ) return null;
		if ( minorVersion >= 5 ) reader.Bool32(); // Has ray tracing geometry
		T lod = null;
		if ( inline )
		{
			lod = decode( reader, sections, advance && !firstOnly );
		}
		else
		{
			var bytes = bulk.Read( reader, 512 * 1024 * 1024 );
			if ( bytes != null )
			{
				using var buffers = new BinaryReader( new MemoryStream( bytes, writable: false ) );
				lod = decode( buffers, sections, false );
			}
		}
		// Streamed levels have another 80 bytes of buffer descriptors before FStaticMeshBuffersSize.
		if ( advance && (!firstOnly || lod == null) ) Skip( reader, inline ? 12 : 92 );
		return lod;
	}

	static void Skip( BinaryReader r, long size )
	{
		r.RequireBytes( size );
		r.BaseStream.Position += size;
	}

	static void SkipAuxiliary( BinaryReader r, ushort flags, int sections )
	{
		void Indices()
		{
			int width = r.Bool32() ? 4 : 2;
			if ( r.ReadInt32() != 1 ) throw new InvalidDataException( "Invalid auxiliary index stride." );
			int bytes = r.Count( 24000000 * width );
			if ( bytes % width != 0 ) throw new InvalidDataException( "Invalid auxiliary indices." );
			Skip( r, bytes );
			r.Bool32();
		}
		int strip = flags >> 8;
		if ( (strip & 4) == 0 ) Indices(); // reversed
		Indices(); // depth only
		if ( (strip & 4) == 0 ) Indices(); // reversed depth
		if ( (flags & 1) == 0 ) Indices(); // wireframe
		if ( (strip & 8) == 0 )
		{
			int stride = r.Count( 4096 );
			Skip( r, (long)stride * r.Count( 512 * 1024 * 1024 ) ); // ray tracing data
		}
		// One area sampler per section followed by the whole-mesh sampler.
		for ( int i = 0; i <= sections; i++ )
		{
			Skip( r, 4L * r.Count( 8000000 ) );
			Skip( r, 4L * r.Count( 8000000 ) );
			Skip( r, 4 );
		}
	}

	static int PositionCount( BinaryReader reader )
	{
		int stride = reader.ReadInt32(), count = reader.Count( 4_000_000 );
		if ( count == 0 || stride != 12 ) throw new InvalidDataException( "Expected float3 mesh positions." );
		ReadArrayHeader( reader, 12, count );
		return count;
	}

	static Vector3 ReadPosition( BinaryReader reader )
	{
		var position = new Vector3( reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle() );
		if ( !UnrealSpace.Finite( position ) ) throw new InvalidDataException( "Non-finite vertex." );
		return UnrealSpace.Position( position );
	}

	static (int Channels, bool FullUv, bool HighPrecision) AttributeHeader( BinaryReader reader, int count )
	{
		ReadStripFlags( reader );
		int channels = reader.Count( 8 );
		if ( reader.ReadInt32() != count ) throw new InvalidDataException( "Vertex count mismatch." );
		bool fullUv = reader.Bool32(), highPrecision = reader.Bool32();
		ReadArrayHeader( reader, highPrecision ? 16 : 8, count );
		return (channels, fullUv, highPrecision);
	}

	internal static Vertex[] ReadVertices( BinaryReader reader, bool positionStripFlags = true )
	{
		if ( positionStripFlags ) ReadStripFlags( reader );
		int count = PositionCount( reader );
		var vertices = new Vertex[count];
		for ( int i = 0; i < count; ++i ) vertices[i] = new Vertex( ReadPosition( reader ) );
		var (channels, fullUv, highPrecision) = AttributeHeader( reader, count );
		for ( int i = 0; i < count; ++i )
		{
			var tangent = ReadBasis( reader, highPrecision, out _ );
			vertices[i].Normal = ReadBasis( reader, highPrecision, out float sign );
			// The Y reflection changes the sign of the tangent frame.
			vertices[i].Tangent = new( tangent.x, tangent.y, tangent.z, -sign );
		}

		ReadArrayHeader( reader, fullUv ? 8 : 4, count * channels );
		for ( int i = 0; i < count; ++i )
		{
			for ( int channel = 0; channel < channels; ++channel )
			{
				float u = fullUv ? reader.ReadSingle() : (float)reader.ReadHalf();
				float v = fullUv ? reader.ReadSingle() : (float)reader.ReadHalf();
				// Pivot-painted foliage can have a missing secondary channel
				// encoded as half NaNs on its far levels. Only UV0 and UV1
				// reach the native vertex. An absent UV1 falls back to UV0 in the shader.
				if ( channel > 1 ) continue;
				if ( channel == 1 && !fullUv && channels >= 4 && (float.IsNaN( u ) || float.IsNaN( v )) )
				{
					vertices[i].TexCoord1 = default;
					continue;
				}
				// Some cooked building parts overflow individual half-precision UV
				// components. Keep the other coordinate and the rest of the mesh.
				if ( !fullUv && float.IsInfinity( u ) ) u = 0;
				if ( !fullUv && float.IsInfinity( v ) ) v = 0;
				if ( !float.IsFinite( u ) || !float.IsFinite( v ) ) throw new InvalidDataException( $"Non-finite UV{channel} at vertex {i}." );
				if ( channel == 0 ) vertices[i].TexCoord0 = new( u, v, 0, 0 );
				if ( channel == 1 ) vertices[i].TexCoord1 = new( u, v, 0, 0 );
			}
		}

		return vertices;
	}

	static bool ColorHeader( BinaryReader reader, int count )
	{
		ReadStripFlags( reader );
		int colorStride = reader.ReadInt32(), colors = reader.ReadInt32();
		if ( colors == 0 ) return false;
		if ( colors != count || colorStride != 4 ) throw new InvalidDataException( "Invalid vertex color buffer." );
		ReadArrayHeader( reader, 4, count );
		return true;
	}

	public static StaticMeshLod ReadBuffers( BinaryReader reader, Section[] sections, bool advance = false )
	{
		ushort flags = ReadStripFlags( reader );
		var vertices = ReadVertices( reader, false );
		int count = vertices.Length;
		if ( ColorHeader( reader, count ) )
		{
			for ( int i = 0; i < count; ++i )
			{
				byte b = reader.ReadByte(), g = reader.ReadByte(), r = reader.ReadByte(), a = reader.ReadByte();
				vertices[i].Color = new( r, g, b, a );
			}
		}

		var indices = ReadIndices( reader );
		if ( advance ) SkipAuxiliary( reader, flags, sections.Length );
		return FromUnrealIndices( vertices, indices, sections );
	}

	// CPU collision needs only float3 positions and the indexed section ranges.
	// Validate stream sizes but skip the tangent, UV and color payloads.
	internal sealed record Geometry( Vector3[] Positions, int[] Indices, Section[] Sections );
	internal static Geometry ReadGeometry( BinaryReader reader, Section[] sections, bool advance )
	{
		ushort flags = ReadStripFlags( reader );
		int count = PositionCount( reader );
		var positions = new Vector3[count];
		for ( int i = 0; i < count; ++i ) positions[i] = ReadPosition( reader );
		var (channels, fullUv, highPrecision) = AttributeHeader( reader, count );
		Skip( reader, count * (highPrecision ? 16L : 8L) );
		int uvWidth = fullUv ? 8 : 4;
		ReadArrayHeader( reader, uvWidth, count * channels );
		Skip( reader, (long)uvWidth * count * channels );
		if ( ColorHeader( reader, count ) ) Skip( reader, count * 4L );
		var indices = ReadIndices( reader );
		if ( advance ) SkipAuxiliary( reader, flags, sections.Length );
		ValidateIndices( count, indices, sections );
		return new( positions, indices, sections );
	}

	static int[] ReadIndices( BinaryReader reader )
	{
		int width = reader.Bool32() ? 4 : 2;
		if ( reader.ReadInt32() != 1 ) throw new InvalidDataException( "Expected a byte array for static mesh indices." );
		int size = reader.Count( 24_000_000 * width );
		if ( size == 0 || size % (width * 3) != 0 ) throw new InvalidDataException( "Invalid triangle buffer size." );
		reader.RequireBytes( size );
		var indices = new int[size / width];
		for ( int i = 0; i < indices.Length; ++i )
			indices[i] = width == 4 ? reader.ReadInt32() : reader.ReadUInt16();
		reader.Bool32(); // Should expand to 32 bit on the target GPU
		return indices;
	}

	internal static StaticMeshLod FromUnrealIndices( Vertex[] vertices, int[] indices, Section[] sections )
	{
		ValidateIndices( vertices.Length, indices, sections );
		return new( vertices, indices, sections );
	}

	static void ValidateIndices( int count, int[] indices, Section[] sections )
	{
		// UE's cooked face order is opposite to the native s&box order. The Y
		// reflection in ReadVertices already corrects it. A second reversal
		// would cull the outside of both static and skinned meshes.
		bool hasGeometry = false;
		foreach ( var section in sections )
		{
			if ( section.Triangles == 0 ) continue;
			if ( section.FirstIndex < 0 || section.FirstIndex % 3 != 0 || section.Triangles < 0 ||
				section.FirstIndex + 3L * section.Triangles > indices.Length || section.MinVertex < 0 ||
				section.MaxVertex >= count || section.MinVertex > section.MaxVertex )
				throw new InvalidDataException( "Invalid mesh section range." );
			foreach ( int index in indices.AsSpan( section.FirstIndex, section.Triangles * 3 ) )
				if ( index < section.MinVertex || index > section.MaxVertex ) throw new InvalidDataException( "Index outside section." );
			hasGeometry = true;
		}
		if ( !hasGeometry ) throw new InvalidDataException( "No drawable mesh sections." );
	}

	public StaticMeshLod Mirrored()
	{
		var vertices = Vertices.AsSpan().ToArray();
		for ( int i = 0; i < vertices.Length; ++i )
		{
			ref var vertex = ref vertices[i];
			vertex.Position.x *= -1;
			vertex.Normal.x *= -1;
			vertex.Tangent.x *= -1;
			vertex.Tangent.w *= -1;
		}
		var indices = Indices.AsSpan().ToArray();
		FlipWinding( indices );
		return this with { Vertices = vertices, Indices = indices };
	}

	internal static void FlipWinding( int[] indices )
	{
		for ( int i = 0; i < indices.Length; i += 3 )
			(indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);
	}

	static ushort ReadStripFlags( BinaryReader reader )
	{
		ushort flags = reader.ReadUInt16();
		if ( (flags & 2) != 0 ) throw new NotSupportedException( "Render data was stripped." );
		return flags;
	}

	static void ReadArrayHeader( BinaryReader reader, int stride, int count )
	{
		if ( reader.ReadInt32() != stride || reader.ReadInt32() != count )
			throw new InvalidDataException( $"Expected {count} elements of {stride} bytes." );
		reader.RequireBytes( (long)stride * count );
	}

	static Vector3 ReadBasis( BinaryReader reader, bool wide, out float sign )
	{
		float Component() => wide ? reader.ReadInt16() / 32767f : reader.ReadSByte() / 127f;
		var axis = new Vector3( Component(), -Component(), Component() );
		sign = Component() < 0 ? -1 : 1;
		return axis.Normal;
	}
}
