using Sandbox;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using UnrealEngine5.Base;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>Immutable work request in UE centimetres. Keep the existing tile and model resources in global coordinates.</summary>
internal readonly record struct WorldRequest( Vector3 CentreCm, float RadiusMetres, int Models, int Placements, string Layer,
	int Foliage = 8000, int GeometryMetres = 100 )
{
	// The first view is a group of buildings and rocks in landscape tile 09,08.
	public static Vector3 OriginCm => new( 485775, 434975, 460 );
	public static Vector3 Offset => UnrealSpace.Position( OriginCm );
	public static Vector3 ToUnreal( Vector3 local ) => UnrealSpace.Direction( local ) * 2.54f + OriginCm;
	public float RadiusCm => RadiusMetres * 100;
	public float GeometryCm => GeometryMetres * 100;
	internal bool TileBased => Rendering == WorldRendering.AdjacentTiles;
	internal WorldTileWindow Neighbourhood => new( GeometryCell.AtCm( CentreCm ) );
	internal bool AcceptsSource( Vector3 cm ) => TileBased
		? UnrealSpace.Finite( cm ) && GeometryCell.AtCm( cm ) == Neighbourhood.Centre
		: CoversCm( cm );
	// A distant silhouette or a retained cell is not a local spawn window.
	// The streaming source can be above the player, so use the horizontal footprint.
	internal bool CoversCm( Vector3 pointCm )
	{
		if ( TileBased ) return UnrealSpace.Finite( pointCm ) && Neighbourhood.Contains( GeometryCell.AtCm( pointCm ) );
		float reach = Math.Min( RadiusCm, GeometryCm );
		return UnrealSpace.Finite( pointCm ) && (pointCm - CentreCm).WithZ( 0 ).LengthSquared <= reach * reach;
	}
	// Keep the positional constructor stable for external world inspection tools.
	public int DistantFoliageMetres { get; init; } = 180;
	public int DistantGeometryMetres { get; init; }
	// Zero preserves the original single-radius behavior for inspection tools.
	public int RenderGeometryMetres { get; init; }
	public int MidGeometryMetres { get; init; }
	public int FarGeometryMetres { get; init; }
	public WorldRendering Rendering { get; init; }
	public int PrefetchMetres { get; init; }
	public int ResidentRadius { get; init; }
	public float RetainVisualCm => Rendering == WorldRendering.Tiered ? RenderRetainCm : 3000;
	public bool Tiered => !TileBased && FarGeometryMetres > 0;
	public float CloseCm => (RenderGeometryMetres > 0 ? RenderGeometryMetres : GeometryMetres) * 100f;
	public float MidCm => Math.Max( CloseCm, MidGeometryMetres * 100f );
	public float ProxyStartCm => Tiered ? Math.Max( MidCm, FarGeometryMetres * 100f ) : RenderGeometryCm;
	public float ReadCm => Math.Max( GeometryCm, ProxyStartCm );
	public float RenderGeometryCm => RenderGeometryMetres > 0 && DistantGeometryMetres > RenderGeometryMetres
		? Math.Min( GeometryCm, RenderGeometryMetres * 100f ) : GeometryCm;
	public const float RetainCm = 2000;
	internal const float RenderRetainCm = 1000;

	// Simulation uses the prop and structural radii. A remote player doesn't
	// need terrain below the local camera's foliage or skyline.
	internal WorldRequest ForPhysics() => this with
	{
		Foliage = 0,
		Rendering = TileBased ? WorldRendering.AdjacentTiles : WorldRendering.Tiered,
		PrefetchMetres = 0,
		ResidentRadius = 0,
		DistantFoliageMetres = 0,
		DistantGeometryMetres = 0,
		RenderGeometryMetres = 0,
		MidGeometryMetres = 0,
		FarGeometryMetres = 0
	};

	internal bool MovedFrom( Vector3 previousCm, bool includeHeight )
	{
		if ( TileBased ) return !AcceptsSource( previousCm );
		var delta = CentreCm - previousCm;
		return (Tiered || includeHeight ? delta : delta.WithZ( 0 )).Length >
			Math.Min( Tiered || Foliage > 0 ? 1200 : 2500, RadiusCm * 0.3f );
	}

	public bool Includes( WorldCell c )
	{
		if ( c.Layer.Length != 0 && c.Layer != Layer ) return false;
		if ( TileBased ) return (!c.Baked || Foliage > 0 && c.Grid == WorldGrid.BakedFoliageGridNonDistantTrees) &&
			Neighbourhood.Reads( c );
		if ( c.Baked )
		{
			if ( Foliage <= 0 ) return false;
			// The separate distant-tree proxies are authored for 570 m and
			// beyond. The supported window still uses each real tree's LODs.
			float reach = Math.Max( Math.Min( RadiusCm, 10000 ), FoliageSelection.OuterCm( this ) );
			return c.Grid == WorldGrid.BakedFoliageGridNonDistantTrees && c.DistanceSquared( CentreCm ) <= reach * reach;
		}
		// The pivot of an actor can lie outside its owning grid square.
		float radius = Math.Max( RadiusCm, ReadCm + Math.Max( RetainCm, RetainVisualCm ) ) + 3200;
		return c.DistanceSquared( CentreCm ) <= radius * radius;
	}

	public IEnumerable<LandscapeProxy> Tiles( Catalog catalog )
	{
		if ( TileBased )
		{
			// Terrain is indivisible. Request only the 508 m proxies under the 25 base cells.
			var area = Neighbourhood;
			var first = LandscapeProxy.TileAt( area.MinCm );
			var last = LandscapeProxy.TileAt( area.MaxCm - Vector3.One );
			var support = LandscapeProxy.TileAt( CentreCm );
			var tiles = new List<LandscapeProxy>();
			for ( int j = first.Y; j <= last.Y; ++j )
				for ( int i = first.X; i <= last.X; ++i )
					if ( catalog.Landscapes.TryGetValue( (i, j), out var proxy ) ) tiles.Add( proxy );
			return tiles.OrderByDescending( p => (p.X, p.Y) == support );
		}
		float x = CentreCm.x / LandscapeProxy.SpanCm, y = CentreCm.y / LandscapeProxy.SpanCm;
		// Keep supporting terrain under the farther silhouettes. Road geometry
		// still uses its own near radius regardless of terrain residency.
		float reach = Math.Max( RadiusCm + 2000, ReadCm + RetainCm + WorldCell.BaseSpan );
		if ( Foliage > 0 ) reach = Math.Max( reach, FoliageSelection.OuterCm( this ) );
		float margin = Math.Max( reach, Math.Clamp( DistantGeometryMetres, 0, 450 ) * 100 ) / LandscapeProxy.SpanCm;
		var found = new List<LandscapeProxy>();
		for ( int j = (int)MathF.Floor( y - margin ); j <= (int)MathF.Floor( y + margin ); ++j )
			for ( int i = (int)MathF.Floor( x - margin ); i <= (int)MathF.Floor( x + margin ); ++i )
				if ( catalog.Landscapes.TryGetValue( (i, j), out var tile ) ) found.Add( tile );
		return found.OrderBy( p => MathF.Abs( x - p.X - 0.5f ) + MathF.Abs( y - p.Y - 0.5f ) );
	}
}

// Keep complete level-zero building cells resident together. Split larger
// streaming packages spatially so a single high-level cell cannot load the map.
internal readonly record struct GeometryCell( int X, int Y )
{
	public static GeometryCell For( WorldCell source, Vector3 position )
	{
		if ( source.Span == WorldCell.BaseSpan ) return new( source.X, source.Y );
		return At( position );
	}

	public static GeometryCell At( Vector3 position ) => AtCm( UnrealSpace.Direction( position ) * 2.54f );

	public static GeometryCell AtCm( Vector3 cm )
	{
		static int Index( float value ) => (int)MathF.Floor( (value - WorldCell.Centre) / WorldCell.BaseSpan );
		return new( Index( cm.x ), Index( cm.y ) );
	}

	public float DistanceSquared( Vector3 centre ) => WorldCell.DistanceSquared( centre, X, Y, WorldCell.BaseSpan );
}

internal sealed class WorldWindow
{
	internal WorldRequest? Request { get; init; }
	internal bool IsPhysicsOnly { get; private init; }
	public readonly record struct Source( GeometryCell Cell, string Layer );
	public readonly record struct BatchKey( string Mesh, bool Mirror, GeometryCell? Cell, string Materials,
		string ArchitectureLayer = null, bool PhysicsOnly = false, GeometryCell? Cluster = null )
	{
		public Source? VisualSource => !PhysicsOnly && ArchitectureLayer != null && Cell is { } cell
			? new Source( cell, ArchitectureLayer ) : null;
	}
	public readonly record struct Batch( string Mesh, bool Mirror, bool Clutter, MeshPlacement[] Items, GeometryCell? Cell = null )
	{
		public string ArchitectureLayer { get; init; }
		public bool ProxyCovered { get; init; }
		public bool PhysicsOnly { get; init; }
		public bool VisualOnly { get; init; }
		public GeometryCell? Cluster { get; init; }
		public WorldLod Tier { get; init; }
		// Slot overrides affect rendering, but every placement of this mesh
		// with the same handedness can share one collision model.
		public (string Mesh, bool Mirror, string Materials, WorldLod Tier) Resource =>
			(Mesh, Mirror, Tier == WorldLod.Collision ? null : Items[0].Materials, Tier);
		public BatchKey Key => new( Mesh, Mirror, Cell, Items[0].Materials, ArchitectureLayer, PhysicsOnly, Cluster );
		public bool NeedsCollision( bool collision ) => collision && !Clutter && !VisualOnly && (ArchitectureLayer == null || PhysicsOnly);
	}
	public List<Batch> Geometry { get; } = [];
	public List<Batch> Scenery { get; } = [];
	WorldTierPlan tiers;
	internal WorldResidentPlan ResidentPlan { get; private set; }
	public List<Batch> Proxies { get; } = [];
	public List<Batch> Previews { get; } = [];
	public List<Batch> Cables { get; } = [];
	readonly HashSet<GeometryCell> sectors = [];
	readonly HashSet<GeometryCell> near = [];
	MeshPlacement[] tilePlants;
	float geometryCm, renderCm;
	public List<Batch> Batches { get; } = [];
	public List<UnrealLight> Lights { get; } = [];
	internal IEnumerable<UnrealLight> SelectLights( int budget, int shadowBudget )
	{
		int shadows = Math.Clamp( shadowBudget, 0, 8 );
		foreach ( var lamp in Lights.Distinct().Where( l => l.LightColor() != Color.Black ).Take( Math.Clamp( budget, 0, 64 ) ) )
		{
			bool casts = lamp.Shadows && shadows > 0;
			if ( casts ) shadows--;
			yield return casts == lamp.Shadows ? lamp : lamp with { Shadows = casts };
		}
	}
	public List<WorldSound> Sounds { get; } = [];
	public List<WorldDecal> Decals { get; } = [];
	internal List<WorldPrefabRoot> Prefabs { get; } = [];
	internal HashSet<WorldWater> Water { get; } = [];
	internal readonly HashSet<string> PrefabOwners = new( StringComparer.Ordinal );

	// Gameplay replacements and fluid volumes must still arrive when static mesh collision is disabled.
	// Leave Request unset so this metadata-only result cannot supply a later physics window.
	internal static WorldWindow ReadPrefabRoots( Catalog catalog, WorldRequest request, CancellationToken token )
	{
		var window = new WorldWindow { IsPhysicsOnly = true };
		foreach ( var cell in catalog.World.Cells )
		{
			if ( cell.Grid != WorldGrid.MainGrid || !request.Includes( cell ) ) continue;
			token.ThrowIfCancellationRequested();
			window.AddPrefabs( WorldComponents.ReadGameplay( cell, catalog, out var water ), request );
			water?.Include( request, window );
		}
		catalog.Water.Select( request, window, token );
		return window;
	}

	void AddPrefabs( List<WorldPrefabRoot> roots, WorldRequest request )
	{
		foreach ( var root in roots )
			if ( root.IsPlaced && request.CoversCm( UnrealSpace.Direction( root.World.Position ) * 2.54f ) )
				Prefabs.Add( root );
	}
	public int Cells, Unsupported, SkippedCells, DeferredHlod;
	public int Inherited, Suppressed, Unassigned;
	int prefabRecords;
	int? matchedPrefabPieces;
	// Cross-grid comparisons are diagnostic only. Do not delay streaming,
	// read additional cells or retain data beyond the normal cache budget.
	public int MatchedPrefabPieces => matchedPrefabPieces ??= prefabRecords == 0 ? 0 :
		PrefabAnchors.CountMatches( cache.Select( pair => (pair.Key, pair.Value.Data) ) );
	public int Unplaced => prefabRecords - MatchedPrefabPieces;
	public string FirstError;
	readonly Dictionary<WorldCell, (WorldContent Data, byte[] Payload)> cache = new();
	public int BakedPlacements, Reused;

	// Prioritize nearby structures without blocking the first vegetation and props
	// behind every building in the outer cells.
	public IEnumerable<Batch> LoadOrder()
	{
		int g = 0, d = 0, s = 0, proxy = 0, rounds = 0;
		while ( g < Geometry.Count || d < Batches.Count || s < Scenery.Count )
		{
			for ( int i = 0; i < 3 && g < Geometry.Count; ++i ) yield return Geometry[g++];
			if ( d < Batches.Count ) yield return Batches[d++];
			if ( s < Scenery.Count ) yield return Scenery[s++];
			if ( ++rounds % 4 == 0 && proxy < Proxies.Count ) yield return Proxies[proxy++];
		}
		while ( proxy < Proxies.Count ) yield return Proxies[proxy++];
		foreach ( var cable in Cables ) yield return cable;
	}

	// Only Architecture L0 has a matching proxy grid. Keep its collision groups
	// stable when a visual switches between individual models and a proxy.
	public IEnumerable<Batch> RuntimeOrder( bool collision, IReadOnlySet<Source> failed )
	{
		if ( IsPhysicsOnly && !collision ) yield break;
		if ( tiers != null )
		{
			foreach ( var batch in tiers.Select( collision, failed ) )
				if ( ResidentPlan == null || batch.PhysicsOnly || batch.Clutter ) yield return batch;
			if ( ResidentPlan != null )
				foreach ( var batch in ResidentPlan.Batches ) yield return batch;
			yield break;
		}
		foreach ( var batch in LoadOrder() )
		{
			if ( Request is { TileBased: true } )
			{
				// Borealis selects the model LOD for each view. Keep collision independent
				// of the client's visibility and never submit a second skyline copy.
				if ( collision && !batch.Clutter && batch.Items.Any( p => p.Collision ) )
					yield return batch with { PhysicsOnly = true, Tier = WorldLod.Collision };
				if ( !IsPhysicsOnly && batch.Items.Any( p => !p.HideRenderer ) )
					yield return batch with { VisualOnly = true, Tier = WorldLod.Native };
			}
			else if ( batch.Key.VisualSource is not { } source ) yield return batch;
			else if ( WorldHlod.IsProxy( batch.Mesh ) )
			{
				if ( !failed.Contains( source ) ) yield return batch;
			}
			else
			{
				if ( collision && batch.Items.Any( p => p.Collision ) ) yield return batch with { PhysicsOnly = true };
				if ( (!batch.ProxyCovered || failed.Contains( source )) && batch.Items.Any( p => !p.HideRenderer ) )
					yield return batch;
			}
		}
	}

	public static WorldWindow Read( Catalog catalog, WorldRequest request, WorldWindow previous = null ) =>
		ReadForStream( catalog, request, previous, 0, default );

	internal static WorldWindow ReadForStream( Catalog catalog, WorldRequest request, WorldWindow previous,
		int decalBudget, CancellationToken cancellation ) =>
		ReadWindow( catalog, request, previous is { IsPhysicsOnly: true } ? null : previous, decalBudget, cancellation, false, null );

	// Full cell data can supply collision. The reverse would hide the visual,
	// sound and lighting exports skipped by a cold simulation read.
	internal static WorldWindow ReadPhysics( Catalog catalog, WorldRequest request, WorldWindow previous,
		CancellationToken cancellation, IReadOnlyList<WorldWindow> shared = null ) =>
		ReadWindow( catalog, request.ForPhysics(), previous, 0, cancellation, true, shared );

	static WorldWindow ReadWindow( Catalog catalog, WorldRequest request, WorldWindow previous, int decalBudget,
		CancellationToken cancellation, bool physicsOnly, IReadOnlyList<WorldWindow> shared )
	{
		cancellation.ThrowIfCancellationRequested();
		var window = new WorldWindow
		{
			Request = request,
			IsPhysicsOnly = physicsOnly,
			geometryCm = request.GeometryCm,
			renderCm = request.ProxyStartCm
		};
		bool Cached( WorldCell cell, out (WorldContent Data, byte[] Payload) value )
		{
			if ( previous != null && previous.cache.TryGetValue( cell, out value ) ) return true;
			// Only reuse immutable decoded cells. Selection and hysteresis still
			// belong to this source, with no link to older windows after return.
			if ( shared != null )
				for ( int i = 0; i < shared.Count; ++i )
					if ( shared[i] is { } source && source != previous && source.cache.TryGetValue( cell, out value ) )
						return true;
			value = default;
			return false;
		}
		bool tiled = request.TileBased;
		var tiles = request.Neighbourhood;
		bool InRange( GeometryCell sector )
		{
			if ( tiled )
			{
				if ( !tiles.Contains( sector ) ) return false;
				window.sectors.Add( sector );
				return true;
			}
			if ( window.sectors.Contains( sector ) || window.near.Contains( sector ) ) return true;
			bool keep = previous?.geometryCm == window.geometryCm && previous.sectors.Contains( sector );
			float reach = window.geometryCm + (keep ? WorldRequest.RetainCm : 0);
			float distance = sector.DistanceSquared( request.CentreCm );
			bool physics = distance <= reach * reach;
			if ( physics ) window.sectors.Add( sector );
			if ( physicsOnly ) return physics;
			bool retainedNear = previous?.renderCm == window.renderCm && previous.near.Contains( sector );
			float visual = window.renderCm + (retainedNear ? request.RetainVisualCm : 0);
			if ( (physics && window.renderCm >= window.geometryCm) ||
				(physics || request.Tiered) && distance <= visual * visual ) window.near.Add( sector );
			return physics || window.near.Contains( sector );
		}
		var focus = UnrealSpace.Position( tiled ? tiles.CentreCm.WithZ( request.CentreCm.z ) : request.CentreCm );
		float radius = request.RadiusCm * UnrealSpace.InchesPerCm;
		float Distance( Transform t ) => (t.Position - focus).WithZ( 0 ).LengthSquared;
		bool Local( Transform pose ) => tiled ? tiles.Contains( GeometryCell.At( pose.Position ) ) : Distance( pose ) <= radius * radius;
		var nearby = new List<MeshPlacement>();
		var distantProps = new List<MeshPlacement>();
		float propReach = request.ProxyStartCm * UnrealSpace.InchesPerCm;
		var lines = physicsOnly || tiled ? null : new PowerLines( focus, radius );
		var distantLines = request.Tiered && propReach > radius ? new PowerLines( focus, propReach ) : null;
		var structures = new Dictionary<BatchKey, List<MeshPlacement>>();
		var roles = new Dictionary<(WorldGrid, string), bool>();
		// Reuse only the previous window's overlapping placements. Failed reads
		// and budget or layer changes must repopulate the tiles from scratch.
		var reusePlants = tiled && !physicsOnly && previous is { SkippedCells: 0, tilePlants: not null } &&
			previous.Request is { } prior && prior.Foliage == request.Foliage && prior.Layer == request.Layer;
		var foliage = physicsOnly ? null : new FoliageSelection( request, reusePlants ? previous.Request.Value.Neighbourhood : null );
		int retained = 0;
		foreach ( var cell in catalog.World.Cells )
		{
			if ( !request.Includes( cell ) ) continue;
			cancellation.ThrowIfCancellationRequested();
			try
			{
				// A snapshot retains only its own intersection with the input caches.
				WorldContent data;
				byte[] payload = null;
				if ( Cached( cell, out var cached ) )
				{
					(data, payload) = cached;
					window.Reused++;
				}
				else if ( physicsOnly )
					data = new WorldComponents( new ZenPackage( cell.Chunk.Read(), 5 ), catalog.IsMesh, catalog.MaterialId,
						catalog.World.Templates, cell ).Read( physicsOnly: true );
				else data = catalog.ReadCell( cell );
				if ( !physicsOnly && data.Foliage is { Clusters.Count: > 0 } batch )
				{
					payload ??= catalog.ReadBulk( cell.Chunk.Id.Package, batch.Payload );
					foliage.Add( batch, payload );
				}
				if ( cell.Baked || retained + data.Scene.Meshes.Count <= 80000 )
				{
					window.cache[cell] = (data, payload);
					retained += data.Scene.Meshes.Count;
				}
				window.Cells++;
				window.Unsupported += data.Unsupported;
				window.DeferredHlod += data.DeferredHlod;
				window.prefabRecords += data.Unplaced;
				window.AddPrefabs( data.Prefabs, request );
				window.Inherited += data.Inherited;
				window.Suppressed += data.Suppressed;
				window.Unassigned += data.Unassigned;
				if ( !physicsOnly )
					foreach ( var cable in data.Cables )
						if ( Local( cable.World ) ) nearby.Add( cable );
				foreach ( var p in data.Scene.Meshes )
				{
					// BeyondMapStaticMeshActor also supplies water in MainGrid.
					// It must never become an ordinary solid mesh or collider.
					if ( WorldWater.IsPlane( p.Mesh ) )
					{
						if ( catalog.Water.TrySurface( p, out var water ) && water.Overlaps( request ) )
							window.Water.Add( water );
						continue;
					}
					if ( physicsOnly && (!p.Collision || p.Clutter) ) continue;
					if ( p.PrefabId != null ) window.PrefabOwners.Add( p.PrefabId );
					var role = (cell.Grid, p.Mesh);
					if ( !roles.TryGetValue( role, out bool geometry ) )
						roles[role] = geometry = !p.Clutter && WorldComponents.IsLevelGeometry( p.Mesh, cell.Grid );
					if ( !geometry )
					{
						if ( lines != null && !p.Clutter && PowerLines.IsNetwork( p.Mesh ) )
						{
							lines.Collect( p );
							distantLines?.Collect( p );
							continue;
						}
						if ( Local( p.World ) ) nearby.Add( p );
						else if ( request.Tiered && !p.Clutter && !p.HideRenderer && Distance( p.World ) <= propReach * propReach &&
							Priority( p.Mesh ) <= 1 ) distantProps.Add( p );
						continue;
					}
					var sector = GeometryCell.For( cell, p.World.Position );
					if ( !InRange( sector ) ) continue;
					string layer = cell is { Grid: WorldGrid.Architecture, Level: 0 } ? cell.Layer : null;
					var key = new BatchKey( p.Mesh, IsMirrored( p.World ), sector, p.Materials, layer );
					if ( !structures.TryGetValue( key, out var list ) ) structures.Add( key, list = [] );
					list.Add( p );
				}
				if ( physicsOnly ) continue;
				foreach ( var light in data.Scene.Lights )
					if ( Local( light.World ) ) window.Lights.Add( light );
				foreach ( var decal in data.Decals )
					if ( tiled ? Local( decal.Pose ) : (decal.Pose.Position - focus).LengthSquared <= radius * radius ) window.Decals.Add( decal );
				foreach ( var sound in data.Sounds )
					if ( (tiled ? Local( sound.Pose ) : sound.DistanceSquared( focus ) <= radius * radius) &&
						(sound.Event == null || catalog.Assets.TryGetValue( sound.Event, out var ev ) && ev.Class == "AkAudioEvent") )
						window.Sounds.Add( sound );
			}
			catch ( Exception e ) when ( e is System.IO.IOException or System.IO.InvalidDataException or NotSupportedException )
			{
				window.SkippedCells++;
				window.FirstError ??= $"{cell.Grid} {cell.X},{cell.Y}: {e.Message}";
			}
		}
		catalog.Water.Select( request, window, cancellation );
		if ( !physicsOnly ) catalog.Water.PrepareMaterials( window, cancellation );
		// Only supports and spans join this selection. Keep the ordinary detail caps.
		lines?.Include( nearby );
		// RoadGen uses the terrain grid. Warm shared height cuts on the worker
		// before the editor requests the native world terrain resource.
		var previousTiles = !physicsOnly && catalog.Cache != null && previous?.Request is { } last
			? last.Tiles( catalog ).ToHashSet() : null;
		foreach ( var tile in request.Tiles( catalog ) )
		{
			cancellation.ThrowIfCancellationRequested();
			if ( !physicsOnly && request.Rendering != WorldRendering.Tiered && catalog.Cache is { } sceneCache &&
				previousTiles?.Contains( tile ) != true )
			{
				try { sceneCache.Terrain( tile ); }
				catch ( Exception ex ) { sceneCache.Store.Fault( ex ); }
			}
			try
			{
				foreach ( var (x, y, roads) in catalog.RoadNeighbours( tile.X, tile.Y ) )
				{
					if ( x != tile.X || y != tile.Y ) continue;
					window.Unsupported += roads.Skipped;
					window.FirstError ??= roads.FirstError;
					foreach ( var piece in roads.Pieces )
					{
						if ( physicsOnly && !piece.Collision ) continue;
						var sector = GeometryCell.At( piece.World.Position );
						if ( !InRange( sector ) ) continue;
						var key = new BatchKey( piece.Mesh, false, sector, piece.Materials );
						structures[key] = [piece];
					}
				}
			}
			catch ( Exception e ) when ( e is System.IO.IOException or System.IO.InvalidDataException or NotSupportedException )
			{
				window.FirstError ??= $"Road tile {tile.X},{tile.Y}: {e.Message}";
				window.SkippedCells++;
			}
		}
		if ( !physicsOnly )
		{
			window.Lights.Sort( ( a, b ) => (a.World.Position - focus).LengthSquared.CompareTo( (b.World.Position - focus).LengthSquared ) );
			window.Decals.Sort( ( a, b ) => (a.Pose.Position - focus).LengthSquared.CompareTo( (b.Pose.Position - focus).LengthSquared ) );
		}
		// Warm the nearest usable materials, including a few spares for native
		// resource failures. Keep the complete candidate list for tools and refill.
		if ( decalBudget > 0 )
		{
			bool Supported( string path )
			{
				cancellation.ThrowIfCancellationRequested();
				return catalog.Projections.IsSupported( path );
			}
			_ = DecalProjections.Nearest( window.Decals, decalBudget + 4, Supported ).Count();
		}
		cancellation.ThrowIfCancellationRequested();
		if ( request.Rendering == WorldRendering.ResidentExperiment )
			window.ResidentPlan = WorldResidentPlan.Read( catalog, request, previous?.ResidentPlan, cancellation );
		else if ( !tiled && request.DistantGeometryMetres * 100 > window.renderCm )
			window.Proxies.AddRange( catalog.World.Architecture.Select( catalog, request, window.near, cancellation,
				request.Tiered ? window.Previews : null, request.Rendering == WorldRendering.CachedCells
					? previous?.Proxies.Select( b => b.Key.VisualSource.Value ).ToHashSet() : null ) );
		var covered = physicsOnly ? null : window.Proxies.Select( b => b.Key.VisualSource.Value ).ToHashSet();
		Batch Prepare( Batch batch ) => physicsOnly ? batch with { PhysicsOnly = true, Tier = WorldLod.Collision } : batch;
		foreach ( var (key, items) in structures.OrderBy( pair => pair.Value.Min( p => Distance( p.World ) ) ) )
		{
			bool exterior = !window.sectors.Contains( key.Cell.Value );
			(exterior ? window.Scenery : window.Geometry).Add( Prepare( new( key.Mesh, key.Mirror, false, items.ToArray(), key.Cell )
			{
				ArchitectureLayer = key.ArchitectureLayer,
				VisualOnly = exterior,
				ProxyCovered = covered != null && key.VisualSource is { } source && covered.Contains( source )
			} ) );
		}
		if ( tiled )
		{
			// A window-wide nearest-N cut would evict props and their colliders in
			// retained cells. Keep complete tile batches and time-slice their creation.
			if ( foliage != null )
			{
				var plants = foliage.Select();
				if ( reusePlants ) plants = plants.Concat( previous.tilePlants.Where( p => tiles.Contains( GeometryCell.At( p.World.Position ) ) ) );
				window.tilePlants = plants.ToArray();
				window.BakedPlacements = window.tilePlants.Length;
				nearby.AddRange( window.tilePlants );
			}
			foreach ( var group in nearby.GroupBy( p => (Cell: GeometryCell.At( p.World.Position ), p.Mesh,
				Mirror: !p.Clutter && IsMirrored( p.World ), p.Clutter, p.Materials) ).OrderBy( g => g.Min( p => Distance( p.World ) ) ) )
			{
				var key = group.Key;
				var items = group.OrderBy( p => p.World.Position.x ).ThenBy( p => p.World.Position.y )
					.ThenBy( p => p.World.Position.z ).ToArray();
				var batches = key.Mesh == WorldCables.Path ? window.Cables : window.Batches;
				batches.Add( Prepare( new( key.Mesh, key.Mirror, key.Clutter, items ) { Cluster = key.Cell } ) );
			}
			window.SortSounds( focus );
			return window;
		}
		// Group by the resource so repeated windows, fences and plants share a load. Include
		// every nearby placement for each chosen model before advancing to the next one.
		IGrouping<string, MeshPlacement>[] selected = [];
		if ( foliage != null )
		{
			var plants = foliage.Select().GroupBy( p => p.Mesh ).OrderByDescending( g => g.Count() ).ToArray();
			// Keep room for sparse trees and shrubs among the many grass varieties.
			var canopy = plants.Where( g => g.Key.Contains( "/trees/", StringComparison.OrdinalIgnoreCase ) ||
				g.Key.Contains( "/bush/", StringComparison.OrdinalIgnoreCase ) ).Take( request.Models / 6 );
			selected = canopy.Concat( plants ).Distinct().Take( request.Models / 3 ).ToArray();
		}
		window.BakedPlacements = selected.Sum( g => g.Count() );
		var reserved = selected.Select( g => (g.Key, false, (string)null) ).ToHashSet();
		// A small preference for retained props prevents a saturated model budget
		// cycling between equally close groups. Eligibility still uses the real radius.
		var retainedProps = request.Rendering != WorldRendering.Tiered && previous?.Request?.Layer == request.Layer
			? previous?.Batches.Where( b => !b.Clutter ).SelectMany( b => b.Items ).ToHashSet() : null;
		float Rank( MeshPlacement item )
		{
			float distance = Distance( item.World );
			if ( item.Clutter || retainedProps?.Contains( item ) != true ) return distance;
			float adjusted = Math.Max( 0, MathF.Sqrt( distance ) - 800 * UnrealSpace.InchesPerCm );
			return adjusted * adjusted;
		}
		var groups = nearby.OrderBy( Rank )
			.GroupBy( m => (m.Mesh, Mirror: !m.Clutter && IsMirrored( m.World ), m.Clutter, m.Materials) )
			.OrderBy( g => Rank( g.First() ) * Priority( g.Key.Mesh ) );
		int remaining = request.Placements;
		var chosen = new List<MeshPlacement>();
		foreach ( var group in groups )
		{
			if ( remaining <= 0 ) break;
			var key = (group.Key.Mesh, group.Key.Mirror, group.Key.Materials);
			if ( reserved.Count >= request.Models && !reserved.Contains( key ) ) continue;
			reserved.Add( key );
			var members = group.Take( remaining ).ToArray();
			chosen.AddRange( members );
			remaining -= members.Length;
		}
		// A species may appear in both a component and a baked block. Use one native renderer.
		foreach ( var group in selected.SelectMany( g => g ).Concat( chosen )
			.GroupBy( m => (m.Mesh, Mirror: !m.Clutter && IsMirrored( m.World ), m.Clutter, m.Materials) ) )
		{
			// Keep a stable order when only the distance to the camera changes.
			var items = group.OrderBy( p => p.World.Position.x )
				.ThenBy( p => p.World.Position.y ).ThenBy( p => p.World.Position.z ).ToArray();
			// A cable is a level-local export, not a standalone catalog mesh.
			var batches = group.Key.Mesh == WorldCables.Path ? window.Cables : window.Batches;
			batches.Add( Prepare( new( group.Key.Mesh, group.Key.Mirror, group.Key.Clutter, items ) ) );
		}
		if ( physicsOnly ) return window;
		if ( request.Tiered )
		{
			// Crossing into a saturated prop budget must not remove a vehicle
			// that qualified for the visual budget just outside that radius.
			var included = chosen.ToHashSet();
			distantProps.AddRange( nearby.Where( p => !p.Clutter && !p.HideRenderer && !included.Contains( p ) &&
				!PowerLines.IsNetwork( p.Mesh ) && p.Mesh != WorldCables.Path && Priority( p.Mesh ) <= 1 ) );
			if ( distantLines != null )
			{
				var spans = new List<MeshPlacement>();
				distantLines.Include( spans );
				distantProps.AddRange( spans.Where( p => !included.Contains( p ) ) );
			}
			else distantProps.AddRange( nearby.Where( p => PowerLines.IsNetwork( p.Mesh ) && !included.Contains( p ) ) );
			window.tiers = new WorldTierPlan( window, request, previous?.tiers, distantProps, cancellation );
		}
		window.SortSounds( focus );
		return window;
	}

	void SortSounds( Vector3 focus )
	{
		Sounds.Sort( ( a, b ) =>
		{
			// Keep event-less actor positions available for inspection, after playable sources.
			int order = b.PlaysOnStart.CompareTo( a.PlaysOnStart );
			if ( order == 0 ) order = (a.Event == null).CompareTo( b.Event == null );
			if ( order == 0 ) order = a.DistanceSquared( focus ).CompareTo( b.DistanceSquared( focus ) );
			return order != 0 ? order : string.CompareOrdinal( a.Id, b.Id );
		} );
	}

	// Applies only to the independent detail budget.
	static float Priority( string path )
	{
		bool In( string part ) => path.Contains( part, StringComparison.OrdinalIgnoreCase );
		// A pole at the far end of a visible span can be outside the detail
		// radius. Reserve its model before nearby small props fill the budget.
		if ( PowerLines.IsNetwork( path ) ) return 0.04f;
		if ( In( "/debris/" ) || In( "/sm_roa_moss" ) || In( "/garbage/" ) || In( "/sm_gen_asphalt" ) ) return 4;
		if ( In( "/trees/" ) ) return 0.45f;
		return 1;
	}

	static bool IsMirrored( Transform world )
	{
		UnrealSpace.ResolveScale( world, out bool mirror );
		return mirror;
	}
}
