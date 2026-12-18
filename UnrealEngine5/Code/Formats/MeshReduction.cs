using Sandbox;
using System;
using System.Collections.Generic;

namespace UnrealEngine5.Formats;

/// <summary>Conservative render LODs for a solitary conventional (often Nanite fallback) mesh.</summary>
internal static class MeshReduction
{
	// Reuse existing vertices. Never move an open boundary, weld a UV seam,
	// transfer a triangle to another material, or change the collision source.
	public static StaticMeshLod[] Build( StaticMeshLod source )
	{
		if ( source.Indices.Length < 3 * 48 ) return [source];
		var bounds = new BBox( source.Vertices[0].Position, source.Vertices[0].Position );
		foreach ( var v in source.Vertices ) bounds = bounds.AddPoint( v.Position );
		float size = bounds.Size.Length;
		var levels = new List<StaticMeshLod> { source };
		var current = source;
		foreach ( float fraction in new[] { 0.003f, 0.012f } )
		{
			int target = levels[^1].Indices.Length / 2;
			for ( int i = 0; i < 4 && current.Indices.Length > Math.Max( 72, target ); ++i )
			{
				var next = Reduce( current, size * fraction );
				if ( next == null ) break;
				current = next;
			}
			// A nearly identical copy costs more to store and upload than it saves.
			if ( current.Indices.Length <= levels[^1].Indices.Length * 0.9f ) levels.Add( current );
		}
		return levels.ToArray();
	}

	static StaticMeshLod Reduce( StaticMeshLod source, float tolerance )
	{
		var vertices = source.Vertices;
		var indices = source.Indices;
		// Linked corners of triangles incident on each vertex. A split index at
		// a hard edge is a boundary on both sides, even when positions coincide.
		var head = new int[vertices.Length];
		var next = new int[indices.Length];
		var section = new int[vertices.Length];
		var remap = new int[vertices.Length];
		Array.Fill( head, -1 );
		Array.Fill( section, -1 );
		int end = 0;
		for ( int s = 0; s < source.Sections.Length; s++ )
		{
			var part = source.Sections[s];
			if ( part.Triangles == 0 ) continue;
			if ( part.FirstIndex < end ) return null;
			end = part.FirstIndex + part.Triangles * 3;
			for ( int i = part.FirstIndex; i < end; i++ )
			{
				int v = indices[i];
				next[i] = head[v];
				head[v] = i;
				section[v] = section[v] == -1 || section[v] == s ? s : -2;
			}
		}

		int Other( int corner, int offset ) => indices[corner - corner % 3 + (corner + offset) % 3];
		var locked = new bool[vertices.Length];
		var ring = new int[24];
		var ends = new int[24];
		int removed = 0;
		for ( int v = 0; v < vertices.Length; ++v )
		{
			remap[v] = v;
			if ( locked[v] || section[v] < 0 ) continue;
			int n = 0;
			for ( int i = head[v]; i >= 0; i = next[i] )
			{
				int a = Other( i, 1 ), b = Other( i, 2 );
				if ( n == ring.Length || locked[a] || locked[b] || a == v || b == v || a == b ||
					Array.IndexOf( ring, a, 0, n ) >= 0 ) { n = 0; break; }
				ring[n] = a;
				ends[n++] = b;
			}
			if ( n < 3 ) continue;
			// A removable vertex has one closed, consistently oriented fan.
			int walk = 0, steps = 0;
			do
			{
				walk = Array.IndexOf( ring, ends[walk], 0, n );
				steps++;
			} while ( walk > 0 && steps < n );
			if ( walk != 0 || steps != n ) continue;

			int best = -1;
			float cost = float.MaxValue;
			for ( int j = 0; j < n; j++ )
			{
				int to = ring[j];
				var move = vertices[to].Position - vertices[v].Position;
				float length = move.LengthSquared;
				if ( length >= cost || Vector3.Dot( vertices[v].Normal, vertices[to].Normal ) < 0.75f ) continue;
				if ( !CanCollapse( v, to, n, move ) ) continue;
				best = to;
				cost = length;
			}
			if ( best == -1 ) continue;
			remap[v] = best;
			locked[v] = true;
			for ( int j = 0; j < n; j++ ) locked[ring[j]] = true;
			removed++;
		}
		if ( removed == 0 ) return null;

		bool CanCollapse( int v, int to, int n, Vector3 move )
		{
			// No new edge may already exist across the fan. This also prevents
			// flattening an isolated tetrahedron into duplicate triangles.
			int common = 0;
			for ( int corner = head[to]; corner >= 0; corner = next[corner] )
			{
				int a = Other( corner, 1 ), b = Other( corner, 2 );
				if ( a == v || b == v ) continue;
				bool aIn = Array.IndexOf( ring, a, 0, n ) >= 0;
				bool bIn = Array.IndexOf( ring, b, 0, n ) >= 0;
				if ( aIn && bIn ) return false;
				if ( aIn && ++common > 2 ) return false;
				if ( bIn && ++common > 2 ) return false;
			}
			for ( int j = 0; j < n; ++j )
			{
				var a = vertices[ring[j]];
				var b = vertices[ends[j]];
				var normal = Vector3.Cross( a.Position - vertices[v].Position, b.Position - vertices[v].Position );
				if ( MathF.Abs( Vector3.Dot( normal, move ) ) > tolerance * normal.Length ) return false;
				if ( ring[j] == to || ends[j] == to ) continue;
				var changed = Vector3.Cross( a.Position - vertices[to].Position, b.Position - vertices[to].Position );
				if ( Vector3.Dot( normal, changed ) <= 0.8f * normal.Length * changed.Length ) return false;
				// Preserve the orientation of textured faces as well as their normals.
				var uv = b.TexCoord0 - a.TexCoord0;
				float Area( int k )
				{
					var d = vertices[k].TexCoord0 - a.TexCoord0;
					return uv.x * d.y - uv.y * d.x;
				}
				float before = Area( v );
				if ( MathF.Abs( before ) > 1e-9f && before * Area( to ) <= 0 ) return false;
			}
			return true;
		}

		var compact = new List<Vertex>();
		var output = new List<int>( indices.Length );
		var sections = new List<StaticMeshLod.Section>();
		var map = new int[vertices.Length];
		Array.Fill( map, -1 );
		foreach ( var part in source.Sections )
		{
			if ( part.Triangles == 0 ) continue;
			int first = output.Count, min = compact.Count;
			void Add( int v )
			{
				if ( map[v] < min )
				{
					map[v] = compact.Count;
					compact.Add( vertices[v] );
				}
				output.Add( map[v] );
			}
			for ( int i = part.FirstIndex; i < part.FirstIndex + part.Triangles * 3; i += 3 )
			{
				int a = remap[indices[i]], b = remap[indices[i + 1]], c = remap[indices[i + 2]];
				if ( a == b || b == c || c == a ) continue;
				Add( a );
				Add( b );
				Add( c );
			}
			if ( output.Count == first ) return null;
			sections.Add( new( part.Material, first, (output.Count - first) / 3, min, compact.Count - 1, false, part.CastShadow ) );
		}
		return new( compact.ToArray(), output.ToArray(), sections.ToArray() );
	}
}
