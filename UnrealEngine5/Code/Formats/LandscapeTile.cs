using Sandbox;
using System;
using System.IO;

namespace UnrealEngine5.Formats;

/// <summary>A top mip in UE's native BGRA byte order. Each layer has its own channel allocation.</summary>
internal sealed record LandscapeComponent( byte[] Heights, LandscapeComponent.Paint[] Layers )
{
	public readonly record struct Paint( int Layer, byte[] Map, int Channel )
	{
		public const int Visibility = -1;
		public int ByteOffset => Channel switch { 0 => 2, 1 => 1, 2 => 0, 3 => 3, _ => throw new InvalidDataException( "Invalid landscape channel." ) };
	}

	// Neighbouring subsections duplicate a row and column in the cooked texture.
	internal static int Texel( int vertex, int subsectionQuads ) => vertex == 0 ? 0 : vertex + (vertex - 1) / subsectionQuads;

	internal void Validate( int width )
	{
		int length = checked(width * width * 4);
		if ( Heights.Length != length ) throw new InvalidDataException( "Invalid heightmap size." );
		foreach ( var layer in Layers )
			if ( layer.Map.Length != length || layer.Channel is < 0 or > 3 || layer.Layer is < -1 or > 31 )
				throw new InvalidDataException( "Invalid weightmap allocation." );
	}
}

/// <summary>Native s&amp;box terrain maps. Origin denotes the component transform, including its height datum.</summary>
internal sealed record LandscapeTile( int Resolution, float Size, float Height, Vector3 Origin, ushort[] Heights, uint[] Controls )
{
	// A tile owns the shared edges at its minimum UE X and Y. The latter is the last
	// row after reflection. Cache just these strips, never the full maps or GPU data.
	internal readonly record struct EdgeSample( ushort Height, uint Control );
	internal sealed record Edges( EdgeSample[] MinX, EdgeSample[] MinY );

	internal Edges GetEdges()
	{
		var x = new EdgeSample[Resolution];
		var y = new EdgeSample[Resolution];
		for ( int i = 0; i < Resolution; ++i )
		{
			int left = i * Resolution, bottom = Heights.Length - Resolution + i;
			x[i] = new( Heights[left], Controls[left] );
			y[i] = new( Heights[bottom], Controls[bottom] );
		}
		return new( x, y );
	}

	internal void Join( Edges east, Edges north, Edges diagonal )
	{
		void Set( int at, EdgeSample value ) => (Heights[at], Controls[at]) = (value.Height, value.Control);
		for ( int i = 0; i < Resolution; ++i )
		{
			if ( east != null ) Set( (i + 1) * Resolution - 1, east.MinX[i] );
			if ( north != null ) Set( i, north.MinY[i] );
		}
		if ( diagonal != null ) Set( Resolution - 1, diagonal.MinY[0] );
	}

	// Physics samples begin half a texel inside the storage bounds. Adjacent tiles share the
	// first/last vertex, so the span between sample centres is (resolution - 1) intervals.
	public static Vector3 Position( Vector3 rootCm, float spanCm, float zScale, int resolution )
	{
		float half = spanCm / (2 * (resolution - 1));
		return UnrealSpace.Position( rootCm + new Vector3( -half, spanCm + half, -32768f * zScale / 128f ) );
	}

	readonly record struct Axis( int Component, int A, int B, float Fraction );

	public static LandscapeTile Convert( LandscapeComponent[] components, int side, int subsections, int quads,
		Vector3 rootCm, Vector3 scale, int resolution, bool edgesOnly = false )
	{
		if ( side is < 1 or > 32 || components.Length != side * side || subsections is < 1 or > 4 || quads is < 1 or > 255 ||
			resolution is < 2 or > 8192 || !UnrealSpace.Finite( rootCm ) || !UnrealSpace.Finite( scale ) ||
			scale.x != scale.y || scale.x <= 0 || scale.z <= 0 )
			throw new InvalidDataException( "Unsupported landscape grid or scale." );
		int componentSpan = subsections * quads;
		int width = subsections * (quads + 1);
		foreach ( var component in components )
		{
			if ( component == null ) throw new InvalidDataException( "Incomplete landscape tile." );
			component.Validate( width );
		}

		var axis = new Axis[resolution];
		for ( int i = 0; i < resolution; ++i )
		{
			double source = (double)i * side * componentSpan / (resolution - 1);
			int component = Math.Min( (int)source / componentSpan, side - 1 );
			source -= component * componentSpan;
			int vertex = (int)source;
			axis[i] = new( component, LandscapeComponent.Texel( vertex, quads ),
				LandscapeComponent.Texel( Math.Min( vertex + 1, componentSpan ), quads ), (float)(source - vertex) );
		}

		var heights = new ushort[resolution * resolution];
		var controls = new uint[heights.Length];
		for ( int row = 0; row < resolution; ++row )
		{
			var y = axis[resolution - 1 - row]; // Reflect Y, as for native meshes.
			int columns = edgesOnly && row != resolution - 1 ? 1 : resolution;
			for ( int col = 0; col < columns; ++col )
			{
				var x = axis[col];
				var source = components[y.Component * side + x.Component];
				int at = row * resolution + col;
				var sample = new Sample( x, y, width );
				heights[at] = sample.Height( source.Heights );
				controls[at] = sample.Control( source.Layers );
			}
		}
		float span = side * componentSpan * scale.x;
		float size = span * UnrealSpace.InchesPerCm * resolution / (resolution - 1);
		return new( resolution, size, ushort.MaxValue * scale.z / 128f * UnrealSpace.InchesPerCm,
			Position( rootCm, span, scale.z, resolution ), heights, controls );
	}

	readonly struct Sample( Axis x, Axis y, int width )
	{
		readonly int a = 4 * (y.A * width + x.A), b = 4 * (y.A * width + x.B);
		readonly int c = 4 * (y.B * width + x.A), d = 4 * (y.B * width + x.B);
		readonly float u = x.Fraction, v = y.Fraction;

		float Blend( int aa, int bb, int cc, int dd )
		{
			float first = aa + u * (bb - aa), second = cc + u * (dd - cc);
			return first + v * (second - first);
		}

		// Decode R:G as a single unsigned height BEFORE interpolation. B and A store normals.
		public ushort Height( byte[] map )
		{
			int Read( int i ) => (map[i + 2] << 8) | map[i + 1];
			return (ushort)MathF.Round( Blend( Read( a ), Read( b ), Read( c ), Read( d ) ) );
		}

		public uint Control( LandscapeComponent.Paint[] layers )
		{
			byte first = 0, second = 0;
			float strongest = 0, next = 0;
			bool hole = false;
			foreach ( var layer in layers )
			{
				int offset = layer.ByteOffset;
				var map = layer.Map;
				float weight = Blend( map[a + offset], map[b + offset], map[c + offset], map[d + offset] );
				if ( layer.Layer == LandscapeComponent.Paint.Visibility )
				{
					hole |= weight >= 127.5f;
					continue;
				}
				if ( weight > strongest || (weight == strongest && layer.Layer < first) )
				{
					(second, next) = (first, strongest);
					(first, strongest) = ((byte)layer.Layer, weight);
				}
				else if ( weight > next || (weight == next && layer.Layer < second) )
					(second, next) = ((byte)layer.Layer, weight);
			}
			byte blend = next > 0 ? (byte)MathF.Round( 255 * next / (strongest + next) ) : (byte)0;
			return new CompactTerrainMaterial( first, second, blend, hole ).Packed;
		}
	}
}
