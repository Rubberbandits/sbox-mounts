using Sandbox;
using Sandbox.Clutter;
using Sandbox.Mounting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using UnrealEngine5.Base;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

internal sealed class WorldLoader( Catalog catalog ) : SceneLoader<Base.GameMount>
{
	public override string Title => "WorldMap_WP";
	readonly Lazy<WorldEnvironment> weather = new( catalog.World.Environment );

	protected override void BuildScene()
	{
		// Only persistent objects belong in the SceneFile. Streaming objects are local to each live scene.
		var root = new GameObject( false, "WorldMap_WP" );
		root.Scene.NavMesh.IsEnabled = false;
		root.AddComponent<WorldStream>();
		root.Enabled = true;
		if ( Application.IsDedicatedServer ) return;
		// The standalone map starts at the ruins. A player's source takes
		// precedence without requiring a cross-root serialized reference.
		var start = new Vector3( 0, 0, 490 );
		var anchor = new GameObject( true, "World streaming source" ) { WorldPosition = start };
		var source = anchor.AddComponent<WorldStreamSource>();
		source.Priority = -100;
		source.Mode = WorldStreamSourceMode.LocalOnly;
		source.PreviewFromEditorCamera = true;
		var env = weather.Value;
		var camera = new GameObject( true, "World camera" )
		{
			WorldPosition = start,
			WorldRotation = Rotation.From( 23, 137, 0 )
		}.AddComponent<CameraComponent>();
		camera.ZFar = 50000;
		camera.BackgroundColor = new( 0.43f, 0.56f, 0.7f );
		if ( env.Sun )
		{
			// Weather_BP drives these values at runtime. Use a daylight preview in its absence.
			var sun = new GameObject( true, "Sun" ) { WorldRotation = Rotation.From( 48, 36, 0 ) }.AddComponent<DirectionalLight>();
			sun.LightColor = new Color( 1.45f, 1.36f, 1.19f );
			sun.SkyColor = env.Sky ? new Color( 0.25f, 0.33f, 0.42f ) : Color.Black;
		}
		if ( env.FogDensity > 0 )
		{
			var fog = new GameObject( true, "ExponentialHeightFog" ).AddComponent<Fog>();
			fog.Color = camera.BackgroundColor;
			fog.AttenuationDistance = 100 * UnrealSpace.InchesPerCm / env.FogDensity;
			fog.MaximumOpacity = 0.7f;
		}
	}
}

/// <summary>A moving window into WorldMap_WP with native instance batches and local physics.</summary>
[Title( "STALKER 2 World Partition" )]
public sealed partial class WorldStream : Component, Component.ExecuteInEditor
{
	/// <summary>Optional explicit source. Leave empty to choose the highest priority local source in this scene.</summary>
	[Property] public WorldStreamSource Source { get; set; }
	/// <summary>Compatibility for saved maps made before streaming sources existed.</summary>
	[Property] public bool AllowCameraFallback { get; set; }
	/// <summary>The source selected during the latest stream update.</summary>
	public WorldStreamSource ActiveSource { get; private set; }

	public override int ComponentVersion => 1;

	[JsonUpgrader( typeof( WorldStream ), 1 )]
	static void UpgradeCameraStreaming( JsonObject data )
	{
		data[nameof( AllowCameraFallback )] ??= true;
	}

	/// <summary>Adjacent Tiles keeps a 5×5 neighbourhood of 63.5 m cells loaded. The renderer chooses visible detail per view.</summary>
	[Property] public WorldRendering Rendering { get; set; } = WorldRendering.CachedCells;
	[Property, Range( 50, 250 ), HideIf( nameof( Rendering ), WorldRendering.AdjacentTiles )]
	public int GeometryMetres { get; set; } = 100;
	[Property, Title( "Near Visuals (metres)" ), Range( 0, 250 ), HideIf( nameof( Rendering ), WorldRendering.AdjacentTiles )]
	public int RenderGeometryMetres { get; set; } = 75;
	[Property, Title( "Medium Visuals (metres)" ), Range( 25, 300 ), HideIf( nameof( Rendering ), WorldRendering.AdjacentTiles )]
	public int MidGeometryMetres { get; set; } = 120;
	[Property, Title( "Far Visuals (metres)" ), Range( 50, 350 ), HideIf( nameof( Rendering ), WorldRendering.AdjacentTiles )]
	public int FarGeometryMetres { get; set; } = 160;
	[Property, Range( 0, 450 ), HideIf( nameof( Rendering ), WorldRendering.AdjacentTiles )]
	public int DistantGeometryMetres { get; set; } = 300;
	[Property, Title( "Detail Radius (metres)" ), Range( 25, 200 ), HideIf( nameof( Rendering ), WorldRendering.AdjacentTiles )]
	public int RadiusMetres { get; set; } = 75;
	[Property, Title( "Detail Model Budget" ), Range( 8, 1024 ), HideIf( nameof( Rendering ), WorldRendering.AdjacentTiles )]
	public int ModelBudget { get; set; } = 256;
	[Property, Title( "Detail Instance Budget" ), Range( 100, 16000 ), HideIf( nameof( Rendering ), WorldRendering.AdjacentTiles )]
	public int InstanceBudget { get; set; } = 4000;
	[Property, Range( 0, 32000 )] public int FoliageBudget { get; set; } = 8000;
	[Property, Range( 0, 250 ), HideIf( nameof( Rendering ), WorldRendering.AdjacentTiles )]
	public int DistantFoliageMetres { get; set; } = 180;
	[Property, Range( 0, 64 )] public int LightBudget { get; set; } = 12;
	[Property, Range( 0, 8 )] public int LocalShadowBudget { get; set; } = 2;
	[Property, Range( 0, 256 )] public int DecalBudget { get; set; } = 64;
	[Property, Range( 0, 64 )] public int AudioBudget { get; set; } = 16;
	[Property] public bool PreviewAudioInEditor { get; set; }
	[Property] public bool Collision { get; set; } = true;
	/// <summary>Combine compatible small, single-level mid and far building sections in Play.</summary>
	[Property] public bool BatchArchitecture { get; set; } = true;
	[Property, Range( 0, 150 ), ShowIf( nameof( Rendering ), WorldRendering.CachedCells )]
	public int PrefetchMetres { get; set; } = 40;
	[Property, ShowIf( nameof( Rendering ), WorldRendering.ResidentExperiment )]
	public ResidentExtent ResidentTestExtent { get; set; } = ResidentExtent.Metres500;
	[Property, Range( 0.5f, 8f )] public float StreamingBudgetMs { get; set; } = 1.5f;
	[Property, Range( 1, 64 )] public int ColliderBudgetPerFrame { get; set; } = 8;
	WorldCacheBuild cacheBuild;
	public int PreparedCells => cacheBuild?.Cells ?? 0;
	public int SceneCells => cacheBuild?.Total ?? 0;
	public bool PreparationComplete => cacheBuild?.Complete == true;
	public string CacheWarning => cacheBuild?.Warning ?? catalog?.Cache?.Store.LastError;
	public long CacheHits => catalog?.Cache?.Store.Hits ?? 0;
	public long CacheWrites => catalog?.Cache?.Store.Builds ?? 0;

	/// <summary>Call from the menu while the player is choosing a character. Safe to stop calling at any time.</summary>
	public static bool PrepareWorld( string layer )
	{
		if ( Application.IsDedicatedServer ) return true;
		var source = (Sandbox.Mounting.Directory.Get( "stalker2" ) as GameMount)?.WorldCatalog;
		return source?.Warm( layer ?? "", WorldRequest.OriginCm ).Complete == true;
	}
	/// <summary>Combined architecture render objects currently replacing their original pieces.</summary>
	public int MergedArchitectureGroups => renderGroups?.ActiveArchitecture ?? 0;
	/// <summary>Optional consolidation after placement. Original visuals are already present.</summary>
	public int PendingArchitectureGroups => renderGroups?.PendingArchitecture ?? 0;
	[Property] public string DataLayer { get; set; } = "";

	internal Dictionary<string, Transform[]> Foliage { get; } = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<(int X, int Y), GameObject> terrain = new();
	readonly Queue<LandscapeProxy> pendingTerrain = new();
	readonly record struct Resident( GameObject Group, MeshPlacement[] Items, bool Collision, int Placed, Model Model, bool Instanced, WorldLod Tier );
	Resident? replacement;
	readonly Dictionary<WorldWindow.BatchKey, Resident> active = new();
	// Only share variants during one queue drain. The engine owns resource
	// residency after the last batch, including when the source moves away.
	readonly Dictionary<(string Mesh, bool Mirror, string Materials, WorldLod Tier), Model> loaded = new();
	readonly HashSet<WorldWindow.Source> failedProxies = [];
	readonly WorldHandoff handoff = new();
	readonly Queue<(long Frame, WorldWindow.BatchKey Key)> retiring = [];
	long renderFrame;
	WorldRenderRegistry renderGroups;
	readonly Dictionary<GeometryCell, GameObject> areas = new();
	readonly Queue<WorldWindow.Batch> queue = new();
	readonly List<WorldStreamSource> sources = [];
	readonly List<CameraComponent> cameras = [];
	GameObject lights, geometryRoot, detailRoot, clutterRoot;
	readonly Dictionary<UnrealLight, GameObject> lit = new();
	GameObject audioRoot, decalRoot;
	readonly Dictionary<string, GameObject> decals = new();
	readonly Queue<WorldDecal> pendingDecals = new();
	readonly HashSet<string> unavailableDecals = new( StringComparer.OrdinalIgnoreCase );
	int previousDecals;
	readonly Dictionary<string, GameObject> audio = new();
	readonly Queue<WorldSound> pendingAudio = new();
	int previousAudio, previousShadows;
	bool previewAudio;
	Catalog catalog;
	WorldRequest? current;
	WorldWindow residentWindow;
	Task<WorldWindow> reading;
	CancellationTokenSource lifetime;
	Task<Model> loading;
	WorldWindow.Batch pending;
	Model placing;
	bool previousCollision;
	int previousLights;
	bool reported;
	bool updating, waitingForSource, waitingForCamera;
	int totalBatches, failedBatches;
	string failure, warning;

	/// <summary>Sample this stream on the scene thread at a world-space position in s&amp;box units.
	/// This does not move the window or start loads. Check ReadyForGroundCheck and trace
	/// for ground independently on each peer before spawning.</summary>
	public WorldStreamingStatus GetStreamingStatus( Vector3 position )
	{
		if ( !this.IsValid() || !Active ) return default;
		if ( server != null ) return ServerStatus( position );

		// current is the most recent request and may still be on the worker.
		var request = residentWindow?.Request;
		var cm = WorldRequest.ToUnreal( position );
		bool covers = request is { } applied && applied.CoversCm( cm );
		bool finite = UnrealSpace.Finite( cm );
		var index = finite ? LandscapeProxy.TileAt( cm ) : default;
		bool hasTerrain = finite && terrain.TryGetValue( index, out var tile ) && RenderTerrainReady( tile );
		// A missing distant tile is a warning. A known tile that failed at the
		// requested point must block entry even after its queue has drained.
		bool missingTile = covers && !hasTerrain && !updating && pendingTerrain.Count == 0 &&
			catalog?.Landscapes.ContainsKey( index ) == true;
		bool isPlacing = placing != null || replacement.HasValue;
		bool hasBatch = pending.Mesh != null && (loading != null || isPlacing);
		return new WorldStreamingStatus
		{
			IsRunning = true,
			HasWindow = request.HasValue,
			CoversPosition = covers,
			HasTerrain = hasTerrain,
			CollisionEnabled = Collision,
			WaitingForSource = waitingForSource,
			WaitingForCamera = waitingForCamera,
			Updating = updating,
			Reading = reading != null,
			PendingTerrain = pendingTerrain.Count,
			Active = active.Count,
			Queued = queue.Count,
			Loading = loading != null,
			Placing = isPlacing,
			PendingDecals = pendingDecals.Count,
			PendingAudio = pendingAudio.Count,
			PendingPrefabs = PendingPrefabs( -1 ),
			PendingWater = pendingWater.Count,
			PendingHandoffs = handoff.Pending,
			TotalBatches = totalBatches,
			PendingBatches = queue.Count + (hasBatch ? 1 : 0),
			FailedBatches = failedBatches,
			Failure = failure ?? (missingTile ? "The landscape tile at the requested position is unavailable." : null),
			Warning = warning
		};
	}

	protected override void OnUpdate()
	{
		// Resource creation can call back into game code after dequeue and before commit.
		updating = true;
		try
		{
			UpdateStream();
			FlushRenderGroups();
		}
		catch ( Exception e )
		{
			failure = e.Message;
			throw;
		}
		finally { updating = false; }
	}

	void FlushRenderGroups()
	{
		while ( retiring.TryPeek( out var old ) && old.Frame <= renderFrame )
			RemoveGroup( retiring.Dequeue().Key );
		renderGroups?.Flush( BatchArchitecture, queue.Count == 0 && pending.Mesh == null );
		renderFrame++;
	}

	bool TryGetCentre( out Vector3 cm )
	{
		if ( !TryResolveCentre( out cm ) ) return false;
		// The editor preview and listen host use the same cache as a local player.
		// A disabled source or a simulation-only server never requests a visual bake.
		cacheBuild = Rendering == WorldRendering.Tiered ? null : catalog.Warm( DataLayer ?? "", cm );
		return true;
	}

	bool TryResolveCentre( out Vector3 cm )
	{
		cm = default;
		ActiveSource = null;
		waitingForCamera = false;
		if ( Source is not null )
		{
			// An explicit binding is authoritative even when temporarily disabled.
			if ( !Source.IsValid() || Source.Mode == WorldStreamSourceMode.ServerOnly ||
				Source.Scene != Scene || !Source.TryGetPosition( out var pinned ) ) return false;
			ActiveSource = Source;
			cm = WorldRequest.ToUnreal( pinned );
			return true;
		}

		Scene.GetAll( sources );
		foreach ( var candidate in sources )
		{
			if ( !candidate.IsValid() || candidate.IsProxy || candidate.Mode == WorldStreamSourceMode.ServerOnly ) continue;
			if ( ActiveSource != null && !WorldStreamSource.Precedes( candidate.Priority, candidate.Id,
				ActiveSource.Priority, ActiveSource.Id ) ) continue;
			if ( !candidate.TryGetPosition( out var position ) ) continue;
			ActiveSource = candidate;
			cm = WorldRequest.ToUnreal( position );
		}
		sources.Clear();
		if ( ActiveSource != null && !(Scene.IsEditor && ActiveSource.PreviewViewport) ) return true;
		if ( ActiveSource == null && !AllowCameraFallback ) return false;

		if ( Scene.IsEditor )
		{
			Scene.GetAll( cameras );
			var editor = cameras.FirstOrDefault( c => (c.GameObject.Flags & GameObjectFlags.EditorOnly) != 0 );
			cameras.Clear();
			if ( editor.IsValid() && UnrealSpace.Finite( WorldRequest.ToUnreal( editor.WorldPosition ) ) )
			{
				cm = WorldRequest.ToUnreal( editor.WorldPosition );
				return true;
			}
			if ( ActiveSource != null ) return true;
		}
		var viewer = Scene.Camera;
		if ( viewer.IsValid() )
		{
			cm = WorldRequest.ToUnreal( viewer.WorldPosition );
			if ( UnrealSpace.Finite( cm ) ) return true;
		}
		waitingForCamera = true;
		return false;
	}

	void UpdateStream()
	{
		bool authority = !Scene.IsEditor && (Application.IsDedicatedServer || Networking.IsActive && Networking.IsHost);
		// Changing authority (including host migration) invalidates the old role's
		// pending work and all of its scene-local physics ownership.
		if ( authority != (server != null) && (server != null || reading != null || residentWindow != null) ) ResetStream();
		if ( catalog == null )
		{
			catalog = (Sandbox.Mounting.Directory.Get( "stalker2" ) as GameMount)?.WorldCatalog;
			if ( catalog == null )
			{
				failure = "The STALKER 2 world catalog is unavailable.";
				return;
			}
			failure = null;
		}

		if ( authority )
		{
			UpdateServer( Application.IsDedicatedServer );
			return;
		}
		waitingForSource = !TryGetCentre( out var cm );
		bool applied = false;
		if ( reading is { IsCompleted: true } )
		{
			var task = reading;
			reading = null;
			// Never present an obsolete spawn window after a teleport or a source handoff.
			// Ordinary movement within the old footprint still makes progress.
			if ( waitingForSource || current is { } pendingRequest && !pendingRequest.AcceptsSource( cm ) )
			{
				_ = task.Exception;
				current = null;
			}
			else if ( task.IsCompletedSuccessfully )
			{
				Apply( task.Result );
				if ( residentWindow == null ) return; // A prefab callback stopped the stream.
				applied = true;
			}
			else
			{
				failure = task.Exception?.GetBaseException().Message ?? "World window read was canceled.";
				Log.Warning( $"WorldMap_WP read failed: {failure}" );
			}
		}

		if ( waitingForSource )
		{
			if ( residentWindow != null )
			{
				ResetStream();
				waitingForSource = true;
			}
			return;
		}
		var request = RequestAt( cm );
		if ( reading == null && NeedsUpdate( request ) )
		{
			current = request;
			previousCollision = Collision;
			previousLights = LightBudget;
			previousShadows = LocalShadowBudget;
			previousDecals = DecalBudget;
			previousAudio = AudioBudget;
			previewAudio = PreviewAudioInEditor;
			var source = catalog;
			var previous = residentWindow;
			int decalLimit = Math.Clamp( DecalBudget, 0, 256 );
			var token = (lifetime ??= new CancellationTokenSource()).Token;
			reading = GameTask.RunInThreadAsync( () => WorldWindow.ReadForStream( source, request, previous, decalLimit, token ) );
		}
		// A cold terrain load also creates native textures and a collider. Do
		// not upload the whole skyline in the same frame as the player's tile.
		if ( !applied && pendingTerrain.TryDequeue( out var tile ) ) PlaceTerrain( tile );
		PumpWater();
		PumpPrefabs();
		PumpModels();
		PumpAudio();
		PumpDecals();
	}

	WorldRequest RequestAt( Vector3 cm ) => new( cm, Math.Clamp( RadiusMetres, 25, 200 ), Math.Clamp( ModelBudget, 8, 1024 ),
		Math.Clamp( InstanceBudget, 100, 16000 ), DataLayer ?? "", Math.Clamp( FoliageBudget, 0, 32000 ),
		Math.Clamp( GeometryMetres, 50, 250 ) )
	{
		Rendering = Rendering,
		ResidentRadius = Rendering == WorldRendering.ResidentExperiment ? (int)ResidentTestExtent : 0,
		PrefetchMetres = Rendering == WorldRendering.CachedCells ? Math.Clamp( PrefetchMetres, 0, 150 ) : 0,
		DistantFoliageMetres = Math.Clamp( DistantFoliageMetres, 0, 250 ),
		RenderGeometryMetres = Math.Clamp( RenderGeometryMetres, 0, 250 ),
		MidGeometryMetres = Math.Clamp( MidGeometryMetres, 25, 300 ),
		FarGeometryMetres = Math.Clamp( FarGeometryMetres, 50, 350 ),
		DistantGeometryMetres = Math.Clamp( DistantGeometryMetres, 0, 450 )
	};

	bool NeedsUpdate( WorldRequest request )
	{
		if ( current is not { } last || previousCollision != Collision || previousLights != LightBudget ) return true;
		if ( previousAudio != AudioBudget || previewAudio != PreviewAudioInEditor ) return true;
		if ( previousShadows != LocalShadowBudget || previousDecals != DecalBudget ) return true;
		if ( (last with { CentreCm = request.CentreCm }) != request ) return true;
		return request.MovedFrom( last.CentreCm, AudioBudget > 0 || DecalBudget > 0 );
	}

	GameObject Container( string name, GameObject parent = null ) => new( parent ?? GameObject, false, name )
	{
		Flags = GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked,
		IsStatic = true
	};

	GameObject Folder( string name, GameObject parent = null )
	{
		var go = Container( name, parent );
		go.Enabled = true;
		return go;
	}

	GameObject ParentFor( WorldWindow.Batch batch )
	{
		if ( batch.Cell is not { } cell ) return batch.Clutter ? clutterRoot : detailRoot;
		if ( !areas.TryGetValue( cell, out var area ) )
			areas[cell] = area = Folder( $"Cell {cell.X}, {cell.Y}", geometryRoot );
		return area;
	}

	void SyncTerrain( WorldRequest request )
	{
		pendingTerrain.Clear();
		var wanted = request.Tiles( catalog ).ToArray();
		foreach ( var key in terrain.Keys.Where( k => !wanted.Any( t => (t.X, t.Y) == k ) ).ToArray() )
		{
			terrain[key].Destroy();
			terrain.Remove( key );
		}
		foreach ( var tile in wanted )
		{
			if ( terrain.ContainsKey( (tile.X, tile.Y) ) ) continue;
			if ( tile.Supports( request.CentreCm ) ) PlaceTerrain( tile );
			else pendingTerrain.Enqueue( tile );
		}
	}

	void PlaceTerrain( LandscapeProxy tile )
	{
		var go = CreateTerrain( tile );
		if ( go.IsValid() ) terrain.Add( (tile.X, tile.Y), go );
		else Report( tile.Path );
	}

	GameObject CreateTerrain( LandscapeProxy tile )
	{
		var storage = GameResource.Load<TerrainStorage>( $"mount://stalker2/terrain/{tile.Path}.terrain/world.terrain" );
		if ( storage == null ) return null;
		var go = Container( tile.Path );
		go.WorldPosition = tile.Origin - WorldRequest.Offset;
		go.AddComponent<Terrain>().Storage = storage;
		go.Enabled = true;
		return go;
	}

	static Transform Local( Transform pose ) => new( pose.Position - WorldRequest.Offset, pose.Rotation, pose.Scale );

	void Apply( WorldWindow window )
	{
		warning = null;
		if ( window.FirstError != null ) Report( window.FirstError );
		if ( window.Request is { } request && catalog != null ) SyncTerrain( request );
		if ( !PrepareGeometry( window ) ) return;
		SyncLightsAndSources( window );
		residentWindow = window;
		failure = null;
	}

	bool PrepareGeometry( WorldWindow window )
	{
		int generation = prefabGeneration;
		SyncPrefabs( window );
		if ( generation != prefabGeneration ) return false;
		SyncWater( window );
		if ( !geometryRoot.IsValid() ) geometryRoot = Folder( "Level Geometry" );
		if ( !detailRoot.IsValid() ) detailRoot = Folder( "Props" );
		if ( !clutterRoot.IsValid() && (server == null || server.Plan.Visual != null) ) clutterRoot = Folder( "Clutter" );
		Prefetch( window );
		failedProxies.IntersectWith( window.Proxies.Concat( window.Previews ).Select( b => b.Key.VisualSource.Value ) );
		SyncGeometry( window );
		return true;
	}

	void SyncGeometry( WorldWindow window )
	{
		geometryDirty = false;
		// Re-evaluate any short-lived overlaps against the new selection.
		retiring.Clear();
		queue.Clear();
		loaded.Clear();
		prepared.Clear();
		// Rebind in-flight work to the new placements only when the same
		// model variant and role are still needed. Abandon departed batches.
		WorldWindow.BatchKey? resume = pending.Mesh != null && (loading != null || placing != null) ? pending.Key : null;
		var loadingTier = pending.Tier;
		pending = default;
		void Schedule( WorldWindow.Batch batch )
		{
			if ( resume == batch.Key && loadingTier == batch.Tier ) pending = batch;
			else queue.Enqueue( batch );
		}
		var order = prefabPlan.Filter( server?.Plan.Order( failedProxies ) ?? window.RuntimeOrder( Collision, failedProxies ),
			suppressedPrefabs ).ToArray();
		var wanted = order.Select( b => b.Key ).ToHashSet();
		var leaving = active.Keys.Where( k => !wanted.Contains( k ) ).ToArray();
		var previews = WorldHandoff.ColdPreviews( window.Previews, wanted, active.Keys, failedProxies, resume );
		totalBatches = order.Length + previews.Count;
		failedBatches = 0;
		handoff.Reset( wanted, leaving.Where( k => active[k].Group.IsValid() && active[k].Group.Enabled )
			.Concat( previews.Select( b => b.Key ) ) );
		foreach ( var key in leaving )
		{
			if ( handoff.Keep( key ) ) continue;
			// A broken skyline model may be outside the new source window.
			// Keep its last visible far model until that proxy leaves range.
			if ( key.VisualSource is { } source && failedProxies.Contains( source ) &&
				active[key].Tier is WorldLod.Far or WorldLod.Native && active[key].Group.IsValid() && active[key].Group.Enabled ) continue;
			RemoveGroup( key );
			if ( !key.Cell.HasValue && !key.PhysicsOnly ) Foliage.Remove( key.Mesh );
		}
		var sectors = window.Geometry.Concat( window.Scenery ).Concat( window.Proxies ).Select( b => b.Cell.Value ).ToHashSet();
		if ( window.ResidentPlan != null ) sectors.UnionWith( window.ResidentPlan.Sectors );
		// Handoff and fallback groups can still own a sector the new plan has left.
		foreach ( var key in active.Keys )
			if ( key.Cell is { } sector ) sectors.Add( sector );
		if ( server != null )
			foreach ( var batch in server.Plan.Physics.Batches )
				if ( batch.Cell is { } cell ) sectors.Add( cell );
		foreach ( var cell in areas.Keys.Where( c => !sectors.Contains( c ) ).ToArray() )
		{
			areas[cell].Destroy();
			areas.Remove( cell );
		}
		// All temporary shells are queued ahead of their replacements.
		foreach ( var preview in previews ) Schedule( preview );
		var ordered = handoff.HasPriority
			? order.Where( b => handoff.Prioritize( b.Key ) ).Concat( order.Where( b => !handoff.Prioritize( b.Key ) ) )
			: order;
		foreach ( var batch in ordered )
		{
			var key = batch.Key;
			if ( active.TryGetValue( key, out var resident ) && resident.Group.IsValid() )
			{
				if ( resident.Tier == batch.Tier ) loaded.TryAdd( batch.Resource, resident.Model );
				if ( resident.Tier == batch.Tier && resident.Collision == batch.NeedsCollision( Collision ) &&
					(resident.Items == batch.Items || resident.Items.SequenceEqual( batch.Items )) )
				{
					if ( resident.Placed < batch.Items.Length ) Schedule( batch );
					else if ( handoff.Staging( key ) ) Commit( handoff.Ready( key ) );
					continue;
				}
				if ( batch.Clutter && resident.Tier == batch.Tier )
				{
					var poses = Array.ConvertAll( batch.Items, item => Local( item.World ) );
					if ( batch.Tier == WorldLod.Native ) SetNativeFoliage( batch, resident.Model, poses );
					else
					{
						var renderer = resident.Group.GetComponent<ClutterComponent>();
						var grid = Scene.GetSystem<ClutterGridSystem>();
						grid.InvalidateTilesInBounds( renderer, Bounds( Foliage[batch.Mesh] ) );
						Foliage[batch.Mesh] = poses;
						grid.InvalidateTilesInBounds( renderer, Bounds( poses ) );
					}
					active[key] = resident with { Items = batch.Items, Placed = batch.Items.Length };
					continue;
				}
			}
			Schedule( batch );
		}
		if ( pending.Mesh == null ) placing = null;
		server?.Schedule( order.Concat( previews ), queue, pending );
		if ( replacement is { } staged && (pending.Mesh == null || !staged.Items.SequenceEqual( pending.Items )) )
		{
			if ( staged.Group.IsValid() ) staged.Group.Destroy();
			replacement = null;
		}
	}

	void RemoveGroup( WorldWindow.BatchKey key )
	{
		RemoveNativeFoliage( key );
		if ( active.Remove( key, out var old ) ) Retire( old.Group );
	}

	static void Retire( GameObject group )
	{
		if ( !group.IsValid() ) return;
		// Destruction may be deferred. Withdraw the old contribution in
		// the same update that publishes a replacement or skyline proxy.
		group.Enabled = false;
		group.Destroy();
	}

	void Activate( WorldWindow.BatchKey key, GameObject group, bool complete )
	{
		if ( !handoff.Staging( key ) )
		{
			if ( !group.Enabled ) group.Enabled = true;
			return;
		}
		if ( complete ) Commit( handoff.Ready( key ) );
	}

	void Commit( WorldHandoff.Swap swap )
	{
		if ( swap == null ) return;
		foreach ( var next in swap.Incoming ) active[next].Group.Enabled = true;
		// Give incoming scene objects two render submissions before withdrawing
		// the old silhouette. Only visual handoffs can overlap, never colliders.
		foreach ( var prior in swap.Outgoing )
		{
			if ( Rendering == WorldRendering.Tiered || Scene.IsEditor ) RemoveGroup( prior );
			else retiring.Enqueue( (renderFrame + 2, prior) );
		}
	}

	void SyncLightsAndSources( WorldWindow window )
	{
		// Keep lights and shadow maps alive when a camera move only changes
		// their order. A changed transform or shadow flag gets a new object.
		if ( !lights.IsValid() ) lights = Folder( "Local lights" );
		var wantedLights = window.SelectLights( LightBudget, LocalShadowBudget ).ToHashSet();
		foreach ( var departed in lit.Keys.Where( l => !wantedLights.Contains( l ) ).ToArray() )
		{
			if ( lit[departed].IsValid() ) lit[departed].Destroy();
			lit.Remove( departed );
		}
		foreach ( var source in wantedLights )
		{
			if ( lit.TryGetValue( source, out var previous ) && previous.IsValid() ) continue;
			var light = LevelLoader.CreateLight( source with { World = Local( source.World ) } );
			if ( !light.IsValid() ) continue;
			light.SetParent( lights, true );
			lit[source] = light;
		}
		SyncNearby( window.Sounds.Take( Math.Clamp( AudioBudget, 0, 64 ) ), audio, pendingAudio,
			s => s.Id, s => s.Event != null && (!Scene.IsEditor || PreviewAudioInEditor) );
		SyncDecals( window );
	}

	void SyncDecals( WorldWindow window )
	{
		bool Eligible( string material ) => !unavailableDecals.Contains( material ) && catalog.Projections.IsSupported( material );
		SyncNearby( DecalProjections.Nearest( window.Decals, Math.Clamp( DecalBudget, 0, 256 ), Eligible ),
			decals, pendingDecals, d => d.Id, _ => true );
	}

	static void SyncNearby<T>( IEnumerable<T> sources, Dictionary<string, GameObject> active, Queue<T> pending,
		Func<T, string> id, Func<T, bool> enabled )
	{
		pending.Clear();
		var keep = new HashSet<string>();
		foreach ( var source in sources )
		{
			string key = id( source );
			if ( !keep.Add( key ) ) continue;
			if ( active.TryGetValue( key, out var go ) && go.IsValid() )
				go.Enabled = enabled( source );
			else pending.Enqueue( source );
		}
		// Keep playing loops across overlapping windows. Destroy only departed sources.
		foreach ( var key in active.Keys.Where( k => !keep.Contains( k ) ).ToArray() )
		{
			if ( active[key].IsValid() ) active[key].Destroy();
			active.Remove( key );
		}
	}

	void PumpDecals()
	{
		if ( !pendingDecals.TryDequeue( out var source ) || unavailableDecals.Contains( source.Material ) ) return;
		if ( !decalRoot.IsValid() ) decalRoot = Folder( "Projected decals" );
		var go = Container( System.IO.Path.GetFileName( source.Material ), decalRoot );
		go.WorldTransform = Local( source.Pose );
		try
		{
			var uri = "mount://stalker2/" + AssetRegistry.PathFor( ResourceType.Material, source.Material );
			if ( source.Attach( go, uri ) )
			{
				decals[source.Id] = go;
				go.Enabled = true;
				return;
			}
			Report( $"Could not attach decal {source.Material}" );
		}
		catch ( Exception ex ) { Report( ex.Message ); }
		go.Destroy();
		if ( unavailableDecals.Add( source.Material ) ) SyncDecals( residentWindow );
	}

	void PumpAudio()
	{
		// Resource creation must run on the scene thread. Limit first loads per frame.
		if ( !pendingAudio.TryDequeue( out var source ) ) return;
		if ( !audioRoot.IsValid() ) audioRoot = Folder( "World audio" );
		string name = source.Label ?? (source.Event == null ? "Unassigned AkAmbientSound" : System.IO.Path.GetFileName( source.Event ));
		var go = Container( name, audioRoot );
		go.WorldTransform = Local( source.Pose );
		string uri = source.Event == null ? null : "mount://stalker2/" + WorldSoundLoader.PathFor( source.Event, source.IsRoom );
		try
		{
			if ( source.IsRoom )
			{
				var trigger = go.AddComponent<SoundscapeTrigger>();
				trigger.Soundscape = GameResource.Load<Soundscape>( uri );
				trigger.Type = SoundscapeTrigger.TriggerType.Box;
				trigger.BoxSize = source.BoxSize;
				trigger.StayActiveOnExit = false;
				trigger.Volume = 1;
				if ( trigger.Soundscape == null ) throw new InvalidOperationException( $"Missing soundscape {uri}" );
			}
			else
			{
				var point = go.AddComponent<SoundPointComponent>();
				if ( uri != null ) point.SoundEvent = GameResource.Load<SoundEvent>( uri );
				if ( uri != null && point.SoundEvent == null ) throw new InvalidOperationException( $"Missing sound event {uri}" );
				point.PlayOnStart = source.PlaysOnStart;
				point.Force2d = false;
				point.Repeat = false; // Loop at the sample boundary, never retrigger per frame.
				point.DistanceAttenuationOverride = source.RangeScale != 1;
				point.DistanceAttenuation = true;
				point.Distance = WorldSound.Distance * source.RangeScale;
			}
			audio[source.Id] = go;
			go.Enabled = uri != null && (!Scene.IsEditor || PreviewAudioInEditor);
		}
		catch ( Exception ex )
		{
			go.Destroy();
			Report( ex.Message );
		}
	}

	static BBox Bounds( Transform[] poses )
	{
		var bounds = new BBox( poses[0].Position, poses[0].Position );
		foreach ( var p in poses ) bounds = bounds.AddPoint( p.Position );
		return bounds;
	}

	static Task<Model> LoadModel( WorldWindow.Batch batch )
	{
		var uri = "mount://stalker2/" + AssetRegistry.PathFor( ResourceType.Model, batch.Mesh );
		return Model.LoadAsync( uri + StaticMeshLoader.WorldSuffix( batch.Mirror, batch.Resource.Materials, batch.Tier ) );
	}

	void PumpModels()
	{
		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		double budget = Math.Clamp( StreamingBudgetMs, 0.5f, 8f );
		remainingColliders = Rendering == WorldRendering.Tiered ? 64 : Math.Clamp( ColliderBudgetPerFrame, 1, 64 );
		PrepareNext();
		// One in-flight model read. Even a cell full of identical modular pieces
		// should not create thousands of renderers and colliders in a single tick.
		int allowance = 64;
		int requests = 0;
		for ( int step = 0; step < 24 && allowance > 0; ++step )
		{
			if ( step > 0 && Rendering != WorldRendering.Tiered && System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalMilliseconds >= budget ) return;
			if ( loading != null )
			{
				if ( !loading.IsCompleted ) return;
				var task = loading;
				loading = null;
				if ( pending.Mesh != null )
				{
					if ( task.IsCompletedSuccessfully && task.Result is { IsError: false } model ) placing = model;
					else
					{
						Report( task.Exception?.GetBaseException().Message ?? pending.Mesh );
						if ( pending.Tier is WorldLod.Mid or WorldLod.Far && !active.ContainsKey( pending.Key ) )
						{
							// No previous model can cover this placement. Try the
							// original world child once if the reduced one failed.
							pending = pending with { Tier = WorldLod.Near };
							loading = LoadModel( pending );
							return;
						}
						// A registered proxy can still fail during native creation.
						// Restore this source's full models without touching its physics.
						if ( WorldHlod.IsProxy( pending.Mesh ) && pending.Key.VisualSource is { } source &&
							failedProxies.Add( source ) )
						{
							SyncGeometry( residentWindow );
							return;
						}
						++failedBatches;
						server?.Finish( pending.Key, task.Exception?.GetBaseException().Message ?? pending.Mesh );
						Commit( handoff.Ready( pending.Key, failed: true ) );
					}
				}
			}
			if ( placing != null )
			{
				int before = failedBatches;
				if ( !Place( pending, placing, ref allowance ) ) return;
				server?.Finish( pending.Key, failedBatches == before ? null : pending.Mesh );
			}
			placing = null;
			pending = default;
			// Continue serving the last applied window during a worker read.
			// A moving source can start a new read on every completion.
			if ( queue.Count == 0 )
			{
				if ( loaded.Count > 0 ) loaded.Clear();
				return;
			}
			if ( allowance == 0 || requests >= 6 ) return;
			var resource = queue.Peek().Resource;
			if ( Rendering != WorldRendering.Tiered && catalog?.Cache != null && !loaded.ContainsKey( resource ) &&
				!prepared.Contains( resource ) ) return;
			pending = queue.Dequeue();
			if ( loaded.TryGetValue( pending.Resource, out var shared ) && shared is { IsValid: true, IsError: false } )
			{
				placing = shared;
				continue;
			}
			requests++;
			loading = LoadModel( pending );
		}
	}

	bool Place( WorldWindow.Batch batch, Model model, ref int allowance )
	{
		var key = batch.Key;
		loaded[batch.Resource] = model;
		int placed = 0;
		bool collision = batch.NeedsCollision( Collision );
		bool instanced = false;
		GameObject group = null;
		GameObject outgoing = null;
		if ( active.TryGetValue( key, out var previous ) && previous.Group.IsValid() )
		{
			if ( !batch.Clutter && previous.Tier == batch.Tier && previous.Collision == collision &&
				(previous.Items == batch.Items || previous.Items.SequenceEqual( batch.Items )) )
				(group, placed, instanced) = (previous.Group, previous.Placed, previous.Instanced);
			else if ( batch.VisualOnly || batch.PhysicsOnly ) outgoing = previous.Group;
			else
			{
				if ( batch.Clutter )
				{
					RemoveNativeFoliage( key );
					Foliage.Remove( batch.Mesh );
				}
				Retire( previous.Group );
			}
		}
		if ( replacement is { } staged )
		{
			(group, placed, instanced) = (staged.Group, staged.Placed, staged.Instanced);
			replacement = null;
		}
		group ??= Container( batch.PhysicsOnly ? $"Collision · {batch.Items[0].Name}" : batch.Items[0].Name, ParentFor( batch ) );
		if ( batch.Clutter && batch.Tier == WorldLod.Native )
		{
			SetNativeFoliage( batch, model, Array.ConvertAll( batch.Items, item => Local( item.World ) ) );
			placed = batch.Items.Length;
		}
		else if ( batch.Clutter )
		{
			var resource = GameResource.Load<ClutterDefinition>( "mount://stalker2/" + FoliageLoader.PathFor( batch.Mesh ) );
			if ( resource == null ) { group.Destroy(); ++failedBatches; Report( batch.Mesh ); return true; }
			var renderer = group.AddComponent<ClutterComponent>();
			renderer.Mode = ClutterComponent.ClutterMode.Infinite;
			renderer.Clutter = resource;
			Foliage[batch.Mesh] = Array.ConvertAll( batch.Items, item => Local( item.World ) );
			placed = batch.Items.Length;
		}
		else
		{
			bool proxy = WorldHlod.IsProxy( batch.Mesh );
			bool collidable = collision && LevelLoader.HasCollision( model );
			int candidates = placed == 0 && !Scene.IsEditor ? WorldInstances.CandidateCount( batch ) : 0;
			if ( candidates > 0 && WorldInstances.Supports( model ) )
			{
				var poses = new Transform[candidates];
				int index = 0;
				foreach ( var item in batch.Items )
					if ( WorldInstances.CanShare( item ) )
						poses[index++] = UnrealSpace.ResolveScale( Local( item.World ), out _ );
				instanced = WorldInstances.Attach( group, model, poses, renderGroups ??= new( Scene.SceneWorld ), batch );
			}
			if ( (batch.PhysicsOnly || instanced && candidates == batch.Items.Length) && !collidable ) placed = batch.Items.Length;
			while ( placed < batch.Items.Length && allowance > 0 )
			{
				if ( collidable && batch.Items[placed].Collision && remainingColliders == 0 ) break;
				var item = batch.Items[placed++];
				--allowance;
				bool draw = !batch.PhysicsOnly && (!instanced || !WorldInstances.CanShare( item )) && !item.HideRenderer;
				if ( !draw && !(collidable && item.Collision) ) continue;
				var pose = UnrealSpace.ResolveScale( Local( item.World ), out _ );
				var go = new GameObject( group, true, item.Name ) { IsStatic = true, WorldTransform = pose };
				if ( !batch.PhysicsOnly && item.RoadCurves != null )
				{
					int path = 0;
					foreach ( var points in item.RoadCurves )
					{
						var line = new GameObject( go, true, $"Road spline {++path}" ) { IsStatic = true };
						line.AddComponent<RoadSpline>().Path = RoadSpline.Create( points );
					}
				}
				if ( draw )
				{
					var renderer = go.AddComponent<ModelRenderer>();
					if ( proxy || !StaticMeshLoader.CastsShadows( model ) ) renderer.RenderType = ModelRenderer.ShadowRenderType.Off;
					renderer.Model = model;
					if ( item.WindowPaintIndex is byte id && catalog.WindowColors.Value is { } palette && id < palette.Length )
						renderer.Attributes.Set( "UE5WindowPaint", new Vector4( palette[id], 1 ) );
					if ( item.MetalPaintIndex is byte metal && VariationPalette.Read( catalog, 57 ) is { } colors && metal < colors.Length )
						renderer.Attributes.Set( "UE5MetalPaint", new Vector4( colors[metal], 1 ) );
				}
				if ( collidable && item.Collision )
				{
					--remainingColliders;
					var collider = go.AddComponent<ModelCollider>();
					collider.Model = model;
					collider.Static = true;
				}
			}
		}
		var next = new Resident( group, batch.Items, collision, placed, model, instanced, batch.Tier );
		// A model can take more than one frame to populate. Keep the old
		// tier visible until the last placement in the replacement is ready.
		if ( outgoing.IsValid() )
		{
			if ( placed < batch.Items.Length )
			{
				replacement = next;
				return false;
			}
			Retire( outgoing );
		}
		active[key] = next;
		Activate( key, group, placed == batch.Items.Length );
		return placed == batch.Items.Length;
	}

	void Report( string message )
	{
		warning ??= message;
		if ( reported ) return;
		reported = true;
		Log.Warning( $"WorldMap_WP skipped unsupported content: {message}" );
	}

	protected override void OnDisabled() => ResetStream();

	void ResetStream()
	{
		renderGroups?.Clear();
		renderGroups = null;
		ResetPrefabs();
		ResetWater();
		lifetime?.Cancel();
		lifetime?.Dispose();
		lifetime = null;
		prefetch?.Cancel();
		prefetch?.Dispose();
		prefetch = null;
		server = null;
		foreach ( var go in terrain.Values )
			if ( go.IsValid() ) go.Destroy();
		if ( geometryRoot.IsValid() ) geometryRoot.Destroy();
		if ( detailRoot.IsValid() ) detailRoot.Destroy();
		if ( clutterRoot.IsValid() ) clutterRoot.Destroy();
		areas.Clear();
		if ( lights.IsValid() ) lights.Destroy();
		lit.Clear();
		if ( audioRoot.IsValid() ) audioRoot.Destroy();
		audioRoot = null;
		audio.Clear();
		pendingAudio.Clear();
		if ( decalRoot.IsValid() ) decalRoot.Destroy();
		decalRoot = null;
		decals.Clear();
		pendingDecals.Clear();
		unavailableDecals.Clear();
		lights = geometryRoot = detailRoot = clutterRoot = null;
		ActiveSource = null;
		sources.Clear();
		cameras.Clear();
		active.Clear();
		loaded.Clear();
		replacement = null;
		handoff.Clear();
		retiring.Clear();
		failedProxies.Clear();
		terrain.Clear();
		pendingTerrain.Clear();
		queue.Clear();
		Foliage.Clear();
		foreach ( var draw in nativeFoliage.Values )
			if ( draw.IsValid() ) draw.Delete();
		nativeFoliage.Clear();
		current = null;
		residentWindow = null;
		cacheBuild = null;
		preparing = null;
		prepared.Clear();
		catalog = null;
		loading = null;
		placing = null;
		reading = null;
		pending = default;
		failure = warning = null;
		totalBatches = failedBatches = 0;
		waitingForSource = waitingForCamera = false;
		reported = false;
	}
}
