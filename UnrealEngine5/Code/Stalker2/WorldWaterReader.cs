using Sandbox;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using UnrealEngine5.Archives;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>Terrain actor packages use the 508 m grid, including packages without
/// a landscape export. Keep just the decoded surfaces after a first visit.</summary>
internal sealed class WorldWaterIndex
{
	internal sealed class Tile
	{
		internal WorldWater[] Surfaces = [];
		internal string Error;

		internal void Include( WorldRequest request, WorldWindow window )
		{
			window.FirstError ??= Error;
			foreach ( var water in Surfaces )
				if ( water.Overlaps( request ) ) window.Water.Add( water );
		}
	}

	readonly Catalog catalog;
	readonly List<(int X, int Y, string Layer, Lazy<Tile> Tile)> tiles = [];
	readonly Dictionary<string, BBox> shapes = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, UnrealWater> materials = new( StringComparer.OrdinalIgnoreCase );
	readonly Lazy<Tile> persistent;

	internal WorldWaterIndex( Catalog source )
	{
		catalog = source;
		persistent = new( () => source.World.Persistent is { } chunk ? Read( chunk, true ) : new() );
	}

	internal void Index( string name, IoChunk chunk )
	{
		int split = name.IndexOf( "_DL", StringComparison.Ordinal );
		if ( !RoadTile.Coordinates( split < 0 ? name : name[..split], out int x, out int y ) ) return;
		tiles.Add( (x, y, split < 0 ? "" : name[split..], new( () => Read( chunk, false ) )) );
	}

	internal UnrealWater Material( string path )
	{
		lock ( materials )
		{
			if ( materials.TryGetValue( path, out var water ) ) return water;
			var chunk = catalog.Assets[path].Chunk;
			var data = catalog.Cache?.Material( chunk ) ?? catalog.Material( chunk );
			return materials[path] = data.Water;
		}
	}

	internal void PrepareMaterials( WorldWindow window, CancellationToken token )
	{
		if ( window.Water.Count == 0 ) return;
		var seen = new HashSet<(string, bool)>();
		foreach ( var water in window.Water )
		{
			if ( !seen.Add( (water.Material, water.Native) ) ) continue;
			token.ThrowIfCancellationRequested();
			try
			{
				if ( Material( water.Material ) is not { } data )
				{
					window.FirstError ??= $"Unsupported water material {water.Material}";
					continue;
				}
				catalog.Cache?.PrepareWater( water, data );
			}
			catch ( Exception e ) when ( e is not OperationCanceledException )
			{
				window.FirstError ??= $"{water.Material}: {e.Message}";
			}
		}
	}

	Tile Read( IoChunk chunk, bool border )
	{
		var tile = new Tile();
		try
		{
			var level = new ZenPackage( chunk.Read(), 5 );
			var reader = new WorldComponents( level, catalog.IsMesh, catalog.MaterialId, catalog.World.Templates );
			reader.ReadWater( this, tile, border );
		}
		catch ( Exception e ) when ( e is IOException or InvalidDataException or NotSupportedException )
		{
			tile.Error ??= $"Water package {chunk.Id.Package:x}: {e.Message}";
		}
		return tile;
	}

	internal void Select( WorldRequest request, WorldWindow window, CancellationToken token )
	{
		token.ThrowIfCancellationRequested();
		persistent.Value.Include( request, window );
		var area = request.Neighbourhood;
		var centre = request.TileBased ? area.CentreCm : request.CentreCm;
		// Include adjacent terrain packages when their largest water planes
		// could cross the boundary. The exact surface test runs after joining.
		float margin = (request.TileBased ? WorldTileWindow.Side * WorldCell.BaseSpan * 0.5f : request.GeometryCm) + 10000;
		foreach ( var (x, y, layer, data) in tiles )
		{
			if ( layer.Length > 0 && layer != request.Layer ) continue;
			if ( Math.Abs( centre.x - (x + 0.5f) * LandscapeProxy.SpanCm ) > LandscapeProxy.SpanCm / 2 + margin ||
				Math.Abs( centre.y - (y + 0.5f) * LandscapeProxy.SpanCm ) > LandscapeProxy.SpanCm / 2 + margin ) continue;
			token.ThrowIfCancellationRequested();
			data.Value.Include( request, window );
		}
	}

	internal bool TrySurface( string mesh, Transform pose, ulong id, out WorldWater water )
	{
		water = default;
		if ( !WorldWater.IsPlane( mesh ) || !catalog.IsMesh( mesh ) || !WorldPrefabPlan.ValidPose( pose ) ||
			catalog.MaterialPath( id ) is not { } material ||
			!material.StartsWith( "/Game/_Stalker_2/Materials/Material_Water/WaterTypes", StringComparison.OrdinalIgnoreCase ) ) return false;
		BBox bounds;
		lock ( shapes )
		{
			if ( !shapes.TryGetValue( mesh, out bounds ) )
			{
				// Blueprint names can disagree with the actual mesh override.
				var verts = catalog.SurfaceBuffers( catalog.Assets[mesh].Chunk ).Vertices;
				if ( verts.Length == 0 ) return false;
				bounds = new( verts[0].Position, verts[0].Position );
				foreach ( var vertex in verts ) bounds = bounds.AddPoint( vertex.Position );
				if ( !UnrealSpace.Finite( bounds.Size ) || bounds.Size.x <= 0 || bounds.Size.y <= 0 ) return false;
				shapes.Add( mesh, bounds );
			}
		}
		water = WorldWater.FromMesh( mesh, material, pose, bounds );
		return float.IsFinite( water.Size.x ) && float.IsFinite( water.Size.y ) && water.Size.x > 0 && water.Size.y > 0;
	}

	internal bool TrySurface( MeshPlacement mesh, out WorldWater water )
	{
		water = default;
		return ulong.TryParse( mesh.Materials, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id ) &&
			TrySurface( mesh.Mesh, mesh.World, id, out water );
	}
}

internal sealed partial class WorldComponents
{
	const ulong WaterComponent = 0x6f4555d11d0d7009;
	const ulong BeyondMapActor = 0x529e8a35c5475d69;

	bool IsWaterComponent( int i, ulong owner ) => (uint)i < package.Exports.Length &&
		package.Exports[i] is { Class: WaterComponent, Name: "Water" } component && component.Outer == owner &&
		package.TryTemplate( i, out var path, out _ ) && path == "/Game/_Stalker_2/Materials/Material_Water/Actors_Water/BP_Water_base";

	// BP_Water stores NavCollision, the visible StaticMesh and Water. The
	// actor's RootComponent must reference that same visible export.
	static bool WaterRoot( BinaryReader r, List<UnversionedProperties.Slot> fields, out int surface, out int volume )
	{
		surface = volume = -1;
		if ( fields is not [{ Index: 0, IsZero: false }, { Index: 1, IsZero: false },
			{ Index: 2, IsZero: false }, { Index: 61, IsZero: false }, ..] ) return false;
		int nav = r.ReadInt32() - 1;
		surface = r.ReadInt32() - 1;
		volume = r.ReadInt32() - 1;
		return surface >= 0 && nav != surface && r.ReadInt32() == surface + 1;
	}

	internal void ReadWater( WorldWaterIndex index, WorldWaterIndex.Tile tile, bool border )
	{
		var water = new List<WorldWater>();
		var actors = new Dictionary<ulong, int>();
		if ( !border )
		{
			for ( int i = 0; i < package.Exports.Length; ++i )
			{
				var component = package.Exports[i];
				if ( component.Class != WaterComponent ) continue;
				try
				{
					var owner = component.Outer;
					if ( owner >= (ulong)package.Exports.Length || !IsWaterComponent( i, owner ) ) continue;
					using var actor = package.OpenExport( (int)owner );
					if ( !WaterRoot( actor, UnversionedProperties.ReadHeader( actor ), out int root, out int volume ) ||
						volume != i || (uint)root >= package.Exports.Length || package.Exports[root].Outer != owner ||
						package.Exports[root].Class != Static ) throw new InvalidDataException( "Invalid water actor links." );
					actors[owner] = root;
				}
				catch ( Exception e ) when ( e is IOException or InvalidDataException or NotSupportedException )
				{
					tile.Error ??= $"{package.Name} water actor {i}: {e.Message}";
				}
			}
		}

		for ( int i = 0; i < package.Exports.Length; i++ )
		{
			var e = package.Exports[i];
			if ( e.Class != Static || e.Outer >= (ulong)package.Exports.Length ) continue;
			var actor = package.Exports[(int)e.Outer];
			bool bound = actors.TryGetValue( e.Outer, out int root );
			if ( border ? actor.Class != BeyondMapActor :
				!bound && (actor.Class != ActorPackInstance || !actor.Name.Contains( "_Terrain_MaterialWater_" )) ) continue;
			if ( bound && i != root && !e.Name.StartsWith( "StaticMesh", StringComparison.Ordinal ) ) continue;
			try
			{
				using var r = package.OpenExport( i );
				var fields = UnversionedProperties.ReadHeader( r );
				if ( !templates.TryGet( package, i, out var inherited ) ) inherited = StaticPart.Empty;
				if ( !StaticPart.Read( package, r, fields, materialId, inherited, out var part, water: true ) ||
					!WorldWater.IsPlane( part.Mesh ) )
				{
					if ( bound && root == i ) tile.Error ??= $"{package.Name} water mesh {i}";
					continue;
				}
				if ( part.Hidden || part.HiddenInGame ) continue;
				if ( !Place( part, fields, e.Outer, out var pose, child: i ) ||
					part.Materials is not [var id] || !index.TrySurface( part.Mesh, pose, id, out var surface ) )
				{
					tile.Error ??= $"{package.Name} water pose or material {i}";
					continue;
				}
				water.Add( surface );
			}
			catch ( Exception ex ) when ( ex is IOException or InvalidDataException or NotSupportedException )
			{
				tile.Error ??= $"{package.Name} water mesh {i}: {ex.Message}";
			}
		}
		tile.Surfaces = border ? water.ToArray() : WorldWater.Join( water );
	}
}
