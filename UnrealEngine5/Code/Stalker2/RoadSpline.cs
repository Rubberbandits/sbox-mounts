using Sandbox;
using System;
using System.Collections.Generic;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>A native path along a rendered road. Points are relative to the road mesh pivot.</summary>
[Title( "STALKER 2 Road Spline" )]
public sealed class RoadSpline : Component
{
	[Property] public Spline Path { get; set; } = new();

	internal static Spline Create( Vector3[] points )
	{
		var spline = new Spline();
		spline.Clear();
		bool loop = points.Length > 3 && points[0] == points[^1];
		int count = points.Length - (loop ? 1 : 0);
		for ( int i = 0; i < count; ++i )
		{
			Vector3 here = points[i], before = i == 0 ? loop ? points[count - 1] : here : points[i - 1];
			Vector3 after = i + 1 == count ? loop ? points[0] : here : points[i + 1];
			var tangent = (after - before).Normal;
			spline.AddPoint( new Spline.Point
			{
				Position = here,
				Mode = Spline.HandleMode.Split,
				Up = Vector3.Up,
				Scale = Vector3.One,
				In = -tangent * (here - before).Length / 3,
				Out = tangent * (after - here).Length / 3
			} );
		}
		spline.IsLoop = loop;
		return spline;
	}
}

/// <summary>
/// The Houdini cook has baked the road splines to ribbons. Their cross-road
/// texture coordinate preserves the centre even on banked, irregular triangles.
/// </summary>
internal static class RoadCurves
{
	readonly record struct Crossing( int Node, bool Reversed, float U, float V, float AlongA, float AlongB );

	internal static Vector3[][] Extract( StaticMeshLod lod, bool dirt, Vector3 pivot )
	{
		var paths = Trace( lod, dirt, pivot, 2, 12, out bool crossed );
		if ( paths.Length > 0 || !crossed ) return paths;

		// A tile corner can clip the centreline down to a fraction of an inch.
		// Keep these links without joining opposite sides of a gap. Pieces
		// entirely on the shoulder have no centre crossing and stay pathless.
		return Trace( lod, dirt, pivot, 1f / 16, 1f / 16, out _ );
	}

	static Vector3[][] Trace( StaticMeshLod lod, bool dirt, Vector3 pivot, float weld, float minLength, out bool crossed )
	{
		crossed = false;
		var nodes = new List<Vector3>();
		var adjacent = new List<List<int>>();
		var buckets = new Dictionary<(int, int), List<int>>();
		var seams = new Dictionary<(Vector3, Vector3), (Crossing First, int Mate)>();
		// UVs are stored as halves and are split at texture repeats. Weld in
		// 3D, keeping overpasses and separate branches apart.
		int Node( Vector3 point )
		{
			int x = (int)MathF.Floor( point.x / weld ), y = (int)MathF.Floor( point.y / weld );
			for ( int a = x - 1; a <= x + 1; a++ )
				for ( int b = y - 1; b <= y + 1; b++ )
				{
					if ( !buckets.TryGetValue( (a, b), out var ids ) ) continue;
					foreach ( int id in ids )
						if ( (nodes[id] - point).LengthSquared <= weld * weld ) return id;
				}
			if ( !buckets.TryGetValue( (x, y), out var list ) ) buckets[(x, y)] = list = [];
			list.Add( nodes.Count );
			nodes.Add( point );
			adjacent.Add( [] );
			return nodes.Count - 1;
		}

		for ( int i = 0; i < lod.Indices.Length; i += 3 )
		{
			int start = -1;
			for ( int k = 0; k < 3; k++ )
			{
				ref var a = ref lod.Vertices[lod.Indices[i + k]];
				ref var b = ref lod.Vertices[lod.Indices[i + (k + 1) % 3]];
				float u = dirt ? a.TexCoord0.x : a.TexCoord0.y, v = dirt ? b.TexCoord0.x : b.TexCoord0.y;
				if ( !float.IsFinite( u ) || !float.IsFinite( v ) || (u < 0.5f) == (v < 0.5f) ) continue;
				// Interpolate in mesh-local coordinates to retain sub-inch endpoints.
				int end = Node( (a.Position - pivot) + (b.Position - a.Position) * ((0.5f - u) / (v - u)) );
				float alongA = dirt ? a.TexCoord0.y : a.TexCoord0.x, alongB = dirt ? b.TexCoord0.y : b.TexCoord0.x;
				// A repeated texture splits an otherwise continuous ribbon into
				// two sets of vertices. Keep the exact shared edge as evidence.
				if ( (alongA < 0.25f && alongB < 0.25f) || (alongA > 0.75f && alongB > 0.75f) )
				{
					var key = u < v ? (a.Position, b.Position) : (b.Position, a.Position);
					var hit = u < v ? new Crossing( end, false, u, v, alongA, alongB )
						: new Crossing( end, true, v, u, alongB, alongA );
					if ( !seams.TryGetValue( key, out var pair ) ) seams[key] = (hit, -1);
					else
					{
						// A third triangle or an incompatible UV edge invalidates the pair.
						bool match = pair.Mate == -1 && Repeat( pair.First, hit );
						seams[key] = (pair.First, match ? end : -2);
					}
				}
				if ( start < 0 ) { start = end; continue; }
				crossed = true;
				if ( start != end && !adjacent[start].Contains( end ) )
				{
					adjacent[start].Add( end );
					adjacent[end].Add( start );
				}
				break;
			}
		}

		// Cross-road UV jitter can move the two cuts several inches apart
		// on the very same edge. Join only two open ends, never a junction,
		// an overlapping deck or two nearby but disconnected edges.
		foreach ( var (first, b) in seams.Values )
		{
			int a = first.Node;
			if ( b < 0 || a == b || adjacent[a].Count != 1 || adjacent[b].Count != 1 ) continue;
			int next = adjacent[b][0];
			if ( next == a || next == adjacent[a][0] ) continue;
			nodes[a] = (nodes[a] + nodes[b]) * 0.5f;
			adjacent[a].Add( next );
			adjacent[next][adjacent[next].IndexOf( b )] = a;
			adjacent[b].Clear();
		}

		var lines = new List<Vector3[]>();
		var junction = adjacent.ConvertAll( links => links.Count != 2 );
		// Start at endpoints and junctions first, then trace any closed rings.
		for ( int pass = 0; pass < 2; pass++ )
			for ( int i = 0; i < nodes.Count; i++ )
			{
				if ( pass == 0 && !junction[i] ) continue;
				while ( adjacent[i].Count > 0 )
				{
					int at = i;
					var line = new List<Vector3> { nodes[i] };
					float length = 0;
					do
					{
						int next = adjacent[at][^1];
						adjacent[at].RemoveAt( adjacent[at].Count - 1 );
						adjacent[next].Remove( at );
						length += (nodes[at] - nodes[next]).Length;
						line.Add( nodes[next] );
						at = next;
					} while ( at != i && !junction[at] && adjacent[at].Count > 0 );
					if ( length < minLength ) continue;
					var simplified = Simplify( line );
					// A tiny closed path can fit inside the simplification tolerance.
					if ( at == i && simplified.Length < 4 ) simplified = line.ToArray();
					lines.Add( simplified );
				}
			}
		return lines.ToArray();
	}

	static bool Repeat( Crossing a, Crossing b )
	{
		// The along-road coordinate wraps by one tile in the same direction
		// at both ends. Allow the small UV distortion baked into these strips.
		float step = a.AlongA > b.AlongA ? 1 : -1;
		return a.Reversed != b.Reversed && MathF.Abs( a.U - b.U ) < 0.125f && MathF.Abs( a.V - b.V ) < 0.125f &&
			MathF.Abs( a.AlongA - b.AlongA - step ) < 0.125f && MathF.Abs( a.AlongB - b.AlongB - step ) < 0.125f;
	}

	// Retain endpoints and grade breaks, dropping redundant collinear mesh cuts.
	static Vector3[] Simplify( List<Vector3> line )
	{
		var result = new List<Vector3> { line[0] };
		var spans = new Stack<(int A, int B)>();
		spans.Push( (0, line.Count - 1) );
		while ( spans.TryPop( out var span ) )
		{
			var axis = line[span.B] - line[span.A];
			float max = 1, square = Math.Max( axis.LengthSquared, 0.00001f );
			int split = -1;
			for ( int i = span.A + 1; i < span.B; i++ )
			{
				var d = line[i] - line[span.A];
				float t = Math.Clamp( Vector3.Dot( d, axis ) / square, 0, 1 );
				float error = (d - axis * t).LengthSquared;
				if ( error > max ) { max = error; split = i; }
			}
			if ( split < 0 ) result.Add( line[span.B] );
			else { spans.Push( (split, span.B) ); spans.Push( (span.A, split) ); }
		}
		return result.ToArray();
	}
}

