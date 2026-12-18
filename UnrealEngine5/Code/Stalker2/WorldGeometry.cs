using Sandbox;
using System;
using System.Collections.Generic;
using UnrealEngine5.Base;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>Repairs specific conventional fallbacks used in the live world. The browser keeps the source mesh.</summary>
internal static class WorldGeometry
{
	public static bool IsLowGrass( string material ) => material != null &&
		material.Contains( "/MI_gra_lowgrass", StringComparison.OrdinalIgnoreCase ) &&
		!material.Contains( "redforest", StringComparison.OrdinalIgnoreCase );

	public static void Prepare( string path, StaticMeshAsset mesh )
	{
		if ( RoadTile.IsRoad( path ) ) { RoadTile.Recenter( mesh ); return; }
		// These two middle levels increase both triangle count and projected
		// leaf area, causing a conspicuous density pulse before the final LOD.
		// Keep the original final switch distance and all unmodified source data.
		if ( path.EndsWith( "/SM_gra_forest_cover_02_C_600", StringComparison.OrdinalIgnoreCase ) ||
			path.EndsWith( "/SM_gra_forest_cover_02_C_400", StringComparison.OrdinalIgnoreCase ) )
		{
			if ( mesh.Lods is [var near, var middle, var far] &&
				near.Sections is [{ Material: 0, Triangles: var a }] &&
				middle.Sections is [{ Material: 0, Triangles: var b }] &&
				far.Sections is [{ Material: 0, Triangles: var c }] &&
				(a, b, c) is (252, 806, 179 ) or (256, 634, 141 ) &&
				mesh.Materials.Length > 0 && mesh.Materials[0]?.EndsWith( "/MI_gra_forest_cover_01_LOD00", StringComparison.OrdinalIgnoreCase ) == true )
				mesh.OmittedLevel = 1;
		}
		if ( PowerLines.IsWire( path ) && PowerLines.TubeLods( mesh.Lod ) is { } tube )
		{
			mesh.WireCoverage = true;
			mesh.Lods = tube;
			return;
		}
		bool bricks = path.Contains( "/brick/stack/SM_ind_bricks_stack_", StringComparison.OrdinalIgnoreCase );
		// Only the measured opaque material variants can safely discard occluded layers.
		if ( mesh.Lods.Length == 1 && mesh.Materials.Length == 1 &&
			(bricks || path.Contains( "/roof/modules/straw/SM_mod_roof_straw_", StringComparison.OrdinalIgnoreCase )) &&
			mesh.Materials[0]?.EndsWith( bricks ? "/MI_brick_red_01" : "/MI_mod_roof_straw_01", StringComparison.OrdinalIgnoreCase ) == true )
			mesh.Lods = StackLods.Build( mesh.Lod, bricks );
		bool roots = IsRoot( path );
		bool grass = path.Contains( "/nature/grass/", StringComparison.OrdinalIgnoreCase ) &&
			Array.Exists( mesh.Materials, IsLowGrass );
		if ( !roots && !grass ) return;
		for ( int i = 0; i < mesh.Lods.Length; i++ )
		{
			var lod = mesh.Lods[i];
			if ( roots && lod.Sections.Length == 1 ) mesh.Lods[i] = ConnectedRoots( lod );
			if ( grass ) MarkBlades( lod, mesh.Materials );
		}
	}

	static bool IsRoot( string path ) => path.Contains( "/nature/roots/SM_tre_root_", StringComparison.OrdinalIgnoreCase );

	// Share the world-space fixes that affect LOD0 collision, without generating
	// render levels, vertex paint or materials. Positions belong to this read.
	internal static StaticMeshLod.Geometry PrepareCollision( string path, StaticMeshLod.Geometry geometry )
	{
		if ( RoadTile.IsRoad( path ) ) RoadTile.Recenter( geometry.Positions );
		else if ( IsRoot( path ) && geometry.Sections is [var part] &&
			RootTriangles( part, geometry.Indices, i => geometry.Positions[i] ) is { } kept )
			return geometry with { Indices = kept, Sections = [part with { FirstIndex = 0, Triangles = kept.Length / 3 }] };
		return geometry;
	}

	// A root is a solid mesh. The conventional proxy can leave isolated
	// triangles of bark behind in the air. Count faces connected by position,
	// including vertices duplicated across texture and hard-normal seams.
	internal static StaticMeshLod ConnectedRoots( StaticMeshLod lod )
	{
		var part = lod.Sections[0];
		var kept = RootTriangles( part, lod.Indices, i => lod.Vertices[i].Position );
		return kept == null ? lod : lod with { Indices = kept, Sections = [part with { FirstIndex = 0, Triangles = kept.Length / 3 }] };
	}

	static int[] RootTriangles( StaticMeshLod.Section part, int[] indices, Func<int, Vector3> pointAt )
	{
		int count = part.Triangles;
		if ( count < 4 ) return null;
		var parent = new int[count];
		var sizes = new int[count];
		var first = new Dictionary<Vector3, int>();
		int Root( int i )
		{
			while ( parent[i] != i )
			{
				parent[i] = parent[parent[i]];
				i = parent[i];
			}
			return i;
		}
		for ( int t = 0; t < count; t++ )
		{
			parent[t] = t;
			sizes[t] = 1;
			for ( int j = 0; j < 3; j++ )
			{
				var point = pointAt( indices[part.FirstIndex + 3 * t + j] );
				if ( first.TryAdd( point, t ) ) continue;
				int a = Root( first[point] ), b = Root( t );
				if ( a == b ) continue;
				if ( sizes[a] < sizes[b] ) (a, b) = (b, a);
				parent[b] = a;
				sizes[a] += sizes[b];
			}
		}
		var kept = new List<int>( count * 3 );
		for ( int t = 0; t < count; t++ )
		{
			if ( sizes[Root( t )] <= 3 ) continue;
			for ( int j = 0; j < 3; j++ ) kept.Add( indices[part.FirstIndex + 3 * t + j] );
		}
		return kept.Count == 0 || kept.Count == count * 3 ? null : kept.ToArray();
	}

	// These grass clusters have an opaque DXT1 texture and single-triangle
	// blades. Encode barycentric coordinates in the unused paint stream so
	// the shader can round the silhouette without subdividing dense Clutter.
	static void MarkBlades( StaticMeshLod lod, string[] materials )
	{
		var uses = new int[lod.Vertices.Length];
		foreach ( int index in lod.Indices ) uses[index]++;
		foreach ( var section in lod.Sections )
		{
			if ( (uint)section.Material >= materials.Length || !IsLowGrass( materials[section.Material] ) ) continue;
			for ( int t = 0; t < section.Triangles; t++ )
			{
				int i = section.FirstIndex + 3 * t;
				int a = lod.Indices[i], b = lod.Indices[i + 1], c = lod.Indices[i + 2];
				if ( uses[a] != 1 || uses[b] != 1 || uses[c] != 1 ) continue;
				lod.Vertices[a].Color = new( 255, 0, 0, 0 );
				lod.Vertices[b].Color = new( 0, 255, 0, 0 );
				lod.Vertices[c].Color = new( 0, 0, 255, 0 );
			}
		}
	}
}
