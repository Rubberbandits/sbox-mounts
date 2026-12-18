using Sandbox;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnrealEngine5.Base;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

internal sealed partial class WorldHlod
{
	internal StaticMeshAsset Load( Catalog catalog, string path, string key )
	{
		if ( !maps.TryGetValue( path, out var map ) ) throw new InvalidDataException( "Unknown HLOD map." );
		var actors = map.Actors.Value;
		var actor = key == null ? actors.FirstOrDefault() : Array.Find( actors, a => a.Key == key );
		if ( actor == null || actor.Triangles > MaxTriangles || actor.Vertices > MaxVertices )
			throw new InvalidDataException( "Unknown or oversized HLOD actor." );
		var package = Open( map.Cell.Chunk );
		byte[] Bulk( BulkData data ) => catalog.ReadBulk( map.Cell.Chunk.Id.Package, data );

		// Each part has a separate mesh/material export. The cook has already
		// applied the actor pose to the vertices. Rebase once to improve local
		// precision and leave the common world offset to the scene streamer.
		var pivot = Pivot( actor.Cell );
		var vertices = new List<Vertex>( actor.Vertices );
		var indices = new List<int>( actor.Triangles * 3 );
		var sections = new List<StaticMeshLod.Section>();
		var slots = new List<string>();
		Dictionary<int, (UnrealMaterial, CookedTexture)> embedded = null;
		foreach ( var part in actor.Parts )
		{
			var lod = Exports.Mesh( package, Bulk, out _, part.Mesh ).Lod;
			var section = lod.Sections[0];
			if ( section.Triangles != part.Triangles || section.MaxVertex >= part.Vertices ||
				section.MinVertex < 0 || section.MinVertex > section.MaxVertex )
				throw new InvalidDataException( "Invalid architecture section." );
			int first = vertices.Count;
			for ( int i = section.MinVertex; i <= section.MaxVertex; ++i )
			{
				var vertex = lod.Vertices[i];
				vertex.Position -= pivot;
				vertices.Add( vertex );
			}
			if ( part.Local >= 0 ) (embedded ??= [])[slots.Count] = catalog.LocalColor( package, part.Local, Bulk );
			sections.Add( new( slots.Count, indices.Count, section.Triangles, first, vertices.Count - 1, false ) );
			slots.Add( part.Material );
			foreach ( int index in lod.Indices.AsSpan( section.FirstIndex, section.Triangles * 3 ) )
				indices.Add( index - section.MinVertex + first );
		}
		var combined = new StaticMeshLod( vertices.ToArray(), indices.ToArray(), sections.ToArray() );
		return new( [combined], slots.ToArray() ) { Embedded = embedded };
	}
}
