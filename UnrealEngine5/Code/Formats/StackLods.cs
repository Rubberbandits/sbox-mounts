using Sandbox;
using System;
using System.Collections.Generic;

namespace UnrealEngine5.Formats;

/// <summary>
/// Distance-only reductions for dense opaque assemblies of disjoint straw
/// or brick faces. The usual edge reducer must leave their open seams alone.
/// </summary>
internal static class StackLods
{
	const int Resolution = 224;
	static readonly Vector3[] Directions = [
		Vector3.Forward, Vector3.Left, Vector3.Up,
		new( 1, 1, 1 ), new( -1, 1, 1 ), new( 1, -1, 1 ), new( 1, 1, -1 )
	];

	// Retain both depth extrema on every sampled ray, including the reverse
	// of each view. The coarse sample lattice is a subset of the fine one.
	internal static StaticMeshLod[] Build( StaticMeshLod source, bool solid )
	{
		var vertices = source.Vertices;
		var indices = source.Indices;
		if ( source.Sections.Length != 1 || source.Sections[0].FirstIndex != 0 ||
			source.Sections[0].Triangles * 3 != indices.Length || indices.Length is < 12000 or > 120000 ||
			vertices.Length > 80000 || source.SourceLevels != 1 ) return [source];
		var bounds = new BBox( vertices[0].Position, vertices[0].Position );
		foreach ( var vertex in vertices ) bounds = bounds.AddPoint( vertex.Position );
		if ( bounds.Size.Length < 1 ) return [source];

		var keep = new byte[indices.Length / 3];
		var projected = new Vector3[vertices.Length];
		const int count = Resolution * Resolution;
		var front = new int[count];
		var back = new int[count];
		var minDepth = new float[count];
		var maxDepth = new float[count];
		float scale = (Resolution - 2) / bounds.Size.Length;
		// A damaged proxy with many overlapping full-size faces must never
		// consume unbounded time on the model-loading thread.
		int pixelBudget = 16_000_000;
		foreach ( var direction in Directions )
		{
			var z = direction.Normal;
			var x = Vector3.Cross( z, MathF.Abs( z.z ) < 0.9f ? Vector3.Up : Vector3.Left ).Normal;
			var y = Vector3.Cross( z, x );
			for ( int i = 0; i < vertices.Length; i++ )
			{
				var p = (vertices[i].Position - bounds.Center) * scale;
				projected[i] = new( Vector3.Dot( p, x ) + Resolution * 0.5f,
					Vector3.Dot( p, y ) + Resolution * 0.5f, Vector3.Dot( p, z ) );
			}
			Array.Fill( minDepth, float.PositiveInfinity );
			Array.Fill( maxDepth, float.NegativeInfinity );
			for ( int t = 0; t < keep.Length; t++ )
			{
				var a = projected[indices[3 * t]];
				var b = projected[indices[3 * t + 1]];
				var c = projected[indices[3 * t + 2]];
				var u = b - a;
				var v = c - a;
				float area = u.x * v.y - u.y * v.x;
				if ( MathF.Abs( area ) < 1e-6f ) continue;
				// Separate depths for both winding directions. A face hidden
				// only by a backface is still visible with ordinary culling.
				int x0 = Math.Max( 0, (int)MathF.Ceiling( Math.Min( a.x, Math.Min( b.x, c.x ) ) ) );
				int y0 = Math.Max( 0, (int)MathF.Ceiling( Math.Min( a.y, Math.Min( b.y, c.y ) ) ) );
				int x1 = Math.Min( Resolution - 1, (int)Math.Max( a.x, Math.Max( b.x, c.x ) ) );
				int y1 = Math.Min( Resolution - 1, (int)Math.Max( a.y, Math.Max( b.y, c.y ) ) );
				if ( x1 < x0 || y1 < y0 ) continue;
				pixelBudget -= (x1 - x0 + 1) * (y1 - y0 + 1);
				if ( pixelBudget < 0 ) return [source];
				for ( int py = y0; py <= y1; py++ )
					for ( int px = x0; px <= x1; px++ )
					{
						float s = ((px - a.x) * v.y - (py - a.y) * v.x) / area;
						float r = (u.x * (py - a.y) - u.y * (px - a.x)) / area;
						if ( s < 0 || r < 0 || s + r > 1 ) continue;
						float depth = a.z + s * u.z + r * v.z;
						int pixel = py * Resolution + px;
						if ( area < 0 && depth < minDepth[pixel] ) { minDepth[pixel] = depth; front[pixel] = t; }
						if ( area > 0 && depth > maxDepth[pixel] ) { maxDepth[pixel] = depth; back[pixel] = t; }
					}
			}
			for ( int i = 0; i < count; i++ )
			{
				byte mask = ((i | (i / Resolution)) & 1) == 0 ? (byte)3 : (byte)1;
				if ( float.IsFinite( minDepth[i] ) ) keep[front[i]] |= mask;
				if ( float.IsFinite( maxDepth[i] ) ) keep[back[i]] |= mask;
			}
		}
		var result = new List<StaticMeshLod> { source };
		// Straw has open spaces between fibres. Only solid brick assemblies
		// retain their coverage on the coarser grid.
		for ( int step = 0; step < (solid ? 2 : 1); step++ )
		{
			var selected = new List<int>();
			for ( int i = 0; i < keep.Length; i++ )
			{
				if ( (keep[i] & (1 << step)) == 0 ) continue;
				selected.Add( indices[3 * i] );
				selected.Add( indices[3 * i + 1] );
				selected.Add( indices[3 * i + 2] );
			}
			if ( selected.Count < 3 || selected.Count > result[^1].Indices.Length * 0.9f ) continue;
			var compact = new List<Vertex>();
			var map = new int[vertices.Length];
			Array.Fill( map, -1 );
			for ( int i = 0; i < selected.Count; i++ )
			{
				int index = selected[i];
				if ( map[index] < 0 )
				{
					map[index] = compact.Count;
					compact.Add( vertices[index] );
				}
				selected[i] = map[index];
			}
			var section = new StaticMeshLod.Section( source.Sections[0].Material, 0, selected.Count / 3, 0, compact.Count - 1, false );
			result.Add( new( compact.ToArray(), selected.ToArray(), [section] ) { CoverageResolution = Resolution >> step } );
		}
		return result.ToArray();
	}
}
