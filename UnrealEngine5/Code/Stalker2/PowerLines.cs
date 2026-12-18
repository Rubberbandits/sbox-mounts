using Sandbox;
using System;
using System.Collections.Generic;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>The pivot of a power span is on one pole. Its other support may be in a different cell.</summary>
internal sealed class PowerLines( Vector3 focus, float radius )
{
	internal const float Length = 400 * UnrealSpace.InchesPerCm;
	// The low-voltage conductors share a narrow pole. The eight heavy
	// conductors can attach up to 434 inches from a lattice tower's pivot.
	internal const float PoleReach = 80, TowerReach = 450;
	readonly List<MeshPlacement> wires = [], poles = [];
	readonly List<Vector3> poleEnds = [], towerEnds = [];

	internal static bool IsTower( string path ) => path.Contains( "/SM_cit_power_lines_", StringComparison.OrdinalIgnoreCase );
	internal static bool IsNetwork( string path ) => path.Contains( "/SM_cit_hv_pole_", StringComparison.OrdinalIgnoreCase ) || IsTower( path );

	internal static bool IsWire( string path ) =>
		path.EndsWith( "/SM_cit_hv_pole_wire_a", StringComparison.OrdinalIgnoreCase ) ||
		path.EndsWith( "/SM_cit_hv_pole_wire_b", StringComparison.OrdinalIgnoreCase );

	// Both wire assets have one cooked level, a straight hexagon extruded
	// over 32 rings with seven vertices per ring (one repeats at the UV seam).
	// Dropping entire intermediate rings preserves the tube's cross-section.
	// A general edge collapse can pinch a wire right down to its centerline.
	internal static StaticMeshLod[] TubeLods( StaticMeshLod source )
	{
		const int rows = 32, stride = 7;
		if ( source.SourceLevels != 1 || source.Vertices.Length != rows * stride ||
			source.Sections.Length != 1 || source.Sections[0].Triangles != (rows - 1) * 12 ) return null;
		var rings = source.Vertices.AsSpan().ToArray();
		static int Row( Vertex v ) => (int)MathF.Round( v.Position.x * (rows - 1) / Length );
		Array.Sort( rings, ( a, b ) => Row( a ) == Row( b ) ?
			b.TexCoord0.x.CompareTo( a.TexCoord0.x ) : Row( a ).CompareTo( Row( b ) ) );
		for ( int i = 0; i < rings.Length; ++i )
		{
			var v = rings[i];
			var radial = v.Position.WithX( 0 );
			if ( Row( v ) != i / stride || radial.Length is < 0.3f or > 1.5f ||
				Vector3.Dot( radial.Normal, v.Normal ) < 0.99f ||
				(radial - rings[i % stride].Position.WithX( 0 )).Length > 0.005f ) return null;
		}

		StaticMeshLod Reduce( int step )
		{
			int pieces = (rows - 2) / step + 1;
			var vertices = new Vertex[(pieces + 1) * stride];
			var triangles = new int[pieces * 36];
			int index = 0;
			for ( int row = 0; row <= pieces; row++ )
			{
				int start = Math.Min( rows - 1, row * step ) * stride;
				Array.Copy( rings, start, vertices, row * stride, stride );
				if ( row == 0 ) continue;
				for ( int side = 0; side < stride - 1; side++ )
				{
					int a = (row - 1) * stride + side, b = a + stride;
					triangles[index++] = a + 1;
					triangles[index++] = b;
					triangles[index++] = a;
					triangles[index++] = b;
					triangles[index++] = a + 1;
					triangles[index++] = b + 1;
				}
			}
			return new( vertices, triangles, [new( source.Sections[0].Material, 0, index / 3, 0, vertices.Length - 1, false )] );
		}
		return [source, Reduce( 2 ), Reduce( 4 )];
	}

	internal static float SegmentDistanceSquared( Vector3 point, Vector3 start, Vector3 end )
	{
		Vector3 d = (end - start).WithZ( 0 ), v = (point - start).WithZ( 0 );
		if ( d.LengthSquared <= 1e-5f ) return v.LengthSquared;
		float t = Math.Clamp( Vector3.Dot( v, d ) / d.LengthSquared, 0, 1 );
		return (v - d * t).LengthSquared;
	}

	internal void Collect( MeshPlacement p )
	{
		if ( !IsWire( p.Mesh ) )
		{
			poles.Add( p );
			return;
		}

		Vector3 a = p.World.Position, b = p.World.PointToWorld( Vector3.Forward * Length );
		if ( SegmentDistanceSquared( focus, a, b ) > radius * radius ) return;
		wires.Add( p );
		var ends = p.Mesh.EndsWith( "_b", StringComparison.OrdinalIgnoreCase ) ? towerEnds : poleEnds;
		ends.Add( a );
		ends.Add( b );
	}

	internal void Include( List<MeshPlacement> nearby )
	{
		nearby.AddRange( wires );
		foreach ( var pole in poles )
		{
			bool tower = IsTower( pole.Mesh );
			var ends = tower ? towerEnds : poleEnds;
			float reach = tower ? TowerReach : PoleReach;
			if ( (pole.World.Position - focus).WithZ( 0 ).LengthSquared <= radius * radius ||
				ends.Exists( end => (pole.World.Position - end).WithZ( 0 ).LengthSquared <= reach * reach ) )
				nearby.Add( pole );
		}
	}
}
