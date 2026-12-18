using Sandbox;
using System;
using System.Collections.Generic;
using System.IO;
using UnrealEngine5.Base;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>Build one local-space visual section from small static building parts.</summary>
internal static class WorldArchitectureMesh
{
	internal const int MaxVertices = 60_000, MaxTriangles = 40_000, MaxParts = 256;
	const float Span = 1600 * UnrealSpace.InchesPerCm;

	internal static GeometryCell Tile( Vector3 position ) =>
		new( (int)MathF.Floor( position.x / Span ), (int)MathF.Floor( position.y / Span ) );

	internal static Vector3 Pivot( GeometryCell tile ) => new( (tile.X + 0.5f) * Span, (tile.Y + 0.5f) * Span, 0 );

	internal sealed record Source( StaticMeshLod Lod, string Material, int Vertices, int Triangles );
	internal readonly record struct Part( Source Source, Transform Pose );

	// A world tier can already have skipped one or more source levels. Only
	// combine meshes that have no remaining distance transitions in this tier.
	internal static bool TrySource( StaticMeshAsset asset, WorldLod tier, out Source source )
	{
		source = null;
		if ( tier is not (WorldLod.Mid or WorldLod.Far) ) return false;
		var levels = StaticMeshLoader.Levels( asset, tier );
		return levels is [{ Render: true } level] && TrySource( asset, asset.Lods[level.Source], out source );
	}

	// The loader can supply the sole emitted level directly, including its
	// baked X reflection. The corresponding placement then has positive scale.
	internal static bool TrySource( StaticMeshAsset asset, StaticMeshLod lod, out Source source )
	{
		source = null;
		if ( asset.WireCoverage || asset.Embedded != null || asset.SubstitutedSlots != null || asset.Lod.UnreadLevels != 0 )
			return false;

		string material = null;
		int vertices = 0, triangles = 0;
		foreach ( var s in lod.Sections )
		{
			if ( s.Triangles == 0 ) continue;
			if ( (uint)s.Material >= asset.Materials.Length || s.Triangles < 0 || s.Triangles > MaxTriangles - triangles ||
				s.MinVertex < 0 || s.MaxVertex >= lod.Vertices.Length || s.MinVertex > s.MaxVertex ||
				s.FirstIndex < 0 || s.FirstIndex % 3 != 0 || s.FirstIndex + 3L * s.Triangles > lod.Indices.Length ) return false;
			string path = asset.Materials[s.Material];
			if ( string.IsNullOrWhiteSpace( path ) || path == "None" ) return false;
			material ??= path;
			if ( !material.Equals( path, StringComparison.OrdinalIgnoreCase ) ) return false;
			// Match AddLevel's vertex slices, including seams between sections.
			int count = s.MaxVertex - s.MinVertex + 1;
			if ( count > MaxVertices - vertices ) return false;
			vertices += count;
			triangles += s.Triangles;
		}
		if ( triangles == 0 ) return false;
		source = new( lod, material, vertices, triangles );
		return true;
	}

	internal static StaticMeshAsset Combine( IReadOnlyList<Part> parts, Vector3 pivot ) => Combine( parts, pivot, out _ );

	internal static StaticMeshAsset Combine( IReadOnlyList<Part> parts, Vector3 pivot, out BBox bounds )
	{
		if ( parts.Count is < 2 or > MaxParts || !UnrealSpace.Finite( pivot ) )
			throw new InvalidDataException( "Invalid architecture group." );
		int vertexCount = 0, triangles = 0;
		string material = parts[0].Source.Material;
		foreach ( var (source, pose) in parts )
		{
			var size = pose.Scale.Abs();
			if ( !material.Equals( source.Material, StringComparison.OrdinalIgnoreCase ) ||
				source.Vertices > MaxVertices - vertexCount || source.Triangles > MaxTriangles - triangles ||
				!UnrealSpace.Finite( size ) || size.x < 1e-6f || size.y < 1e-6f || size.z < 1e-6f )
				throw new InvalidDataException( "Incompatible or oversized architecture group." );
			vertexCount += source.Vertices;
			triangles += source.Triangles;
		}

		var vertices = new Vertex[vertexCount];
		var indices = new int[triangles * 3];
		bounds = default;
		int nextVertex = 0, nextIndex = 0;
		foreach ( var (source, pose) in parts )
		{
			var offset = pose.Position - pivot;
			var scale = pose.Scale;
			var inverse = new Vector3( 1 / scale.x, 1 / scale.y, 1 / scale.z );
			bool reflect = (scale.x < 0) ^ (scale.y < 0) ^ (scale.z < 0);
			foreach ( var s in source.Lod.Sections )
			{
				if ( s.Triangles == 0 ) continue;
				int start = nextVertex - s.MinVertex;
				foreach ( var input in source.Lod.Vertices.AsSpan( s.MinVertex, s.MaxVertex - s.MinVertex + 1 ) )
				{
					// Preserve both UV sets and paint. Normals use inverse transpose,
					// tangents use the forward matrix and the transformed handedness.
					var v = input;
					v.Position = offset + pose.Rotation * (scale * v.Position);
					if ( !UnrealSpace.Finite( v.Position ) ) throw new InvalidDataException( "Invalid architecture pose." );
					v.Normal = pose.Rotation * (inverse * v.Normal).Normal;
					var t = pose.Rotation * (scale * new Vector3( v.Tangent.x, v.Tangent.y, v.Tangent.z ));
					t = (t - v.Normal * Vector3.Dot( v.Normal, t )).Normal;
					v.Tangent = new( t.x, t.y, t.z, reflect ? -v.Tangent.w : v.Tangent.w );
					bounds = nextVertex == 0 ? new BBox( v.Position, v.Position ) : bounds.AddPoint( v.Position );
					vertices[nextVertex++] = v;
				}
				foreach ( int index in source.Lod.Indices.AsSpan( s.FirstIndex, s.Triangles * 3 ) )
				{
					if ( index < s.MinVertex || index > s.MaxVertex )
						throw new InvalidDataException( "Architecture index outside source section." );
					indices[nextIndex++] = start + index;
				}
				if ( reflect )
					for ( int i = nextIndex - s.Triangles * 3; i < nextIndex; i += 3 )
						(indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);
			}
		}
		var lod = new StaticMeshLod( vertices, indices, [new( 0, 0, triangles, 0, vertexCount - 1, false )] );
		return new( [lod], [material] );
	}
}
