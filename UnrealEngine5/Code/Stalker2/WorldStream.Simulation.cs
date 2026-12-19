using Sandbox;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Batch = UnrealEngine5.Stalker2.WorldWindow.Batch;
using BatchKey = UnrealEngine5.Stalker2.WorldWindow.BatchKey;

namespace UnrealEngine5.Stalker2;

public sealed partial class WorldStream
{
	// Local game code owns these markers, including anchors that follow a
	// remote-owned pawn. A network proxy cannot register its own extra window.
	sealed class RegionProgress
	{
		public int Total, Pending, Failed, Terrain;
		public string Warning;
	}

	readonly record struct ServerSettings( bool Collision, int Lights, int Shadows, int Decals, int Audio );
	sealed class ServerState
	{
		public readonly List<WorldFocus> Live = [];
		public WorldFocus[] Submitted = [];
		public ServerSettings Settings, AppliedSettings;
		public Task<WorldServerPlan> Read;
		public WorldServerPlan Plan;
		public RegionProgress[] Progress = [];

		public bool Changed( ServerSettings settings )
		{
			if ( Submitted.Length != Live.Count || Settings != settings ) return true;
			for ( int i = 0; i < Live.Count; i++ )
				if ( Submitted[i].NeedsRead( Live[i] ) ) return true;
			return false;
		}

		public bool ReadingRegion( int index, WorldFocus desired )
		{
			if ( Read == null ) return false;
			if ( Plan == null || index < 0 || Settings.Collision != AppliedSettings.Collision ||
				desired.Visual && Settings != AppliedSettings || Plan.Focus[index].NeedsRead( desired ) ) return true;
			// The source may already have returned to its applied position after
			// briefly scheduling a different window. Wait for that read to drain.
			foreach ( var pending in Submitted )
				if ( pending.Id == desired.Id ) return pending != Plan.Focus[index];
			return true;
		}

		public bool Obsolete()
		{
			// A new arrival can wait for the next plan. Never activate a window
			// for an absent source or an abandoned teleport destination.
			foreach ( var prior in Submitted )
			{
				bool found = false;
				foreach ( var next in Live )
					if ( next.Id == prior.Id && next.Visual == prior.Visual && prior.Request.AcceptsSource( next.Request.CentreCm ) )
					{
						found = true;
						break;
					}
				if ( !found ) return true;
			}
			return false;
		}

		public bool Uses( int region, BatchKey key ) => key.PhysicsOnly
			? Plan.Owners.TryGetValue( key, out var users ) && users.Contains( region )
			: Plan.Focus[region].Visual;

		// A replan can retain a partially placed group or abandon its read.
		// Recount once at scheduling time, then update only affected regions.
		public void Schedule( IEnumerable<Batch> order, Queue<Batch> queued, Batch currentBatch )
		{
			foreach ( var region in Progress ) region.Total = region.Pending = region.Failed = 0;
			foreach ( var batch in order ) Count( batch.Key, true );
			foreach ( var batch in queued ) Count( batch.Key, false );
			if ( currentBatch.Mesh != null ) Count( currentBatch.Key, false );
		}

		void Count( BatchKey key, bool total )
		{
			if ( !key.PhysicsOnly ) Add( Progress[0] );
			else foreach ( int index in Plan.Owners[key] ) Add( Progress[index] );

			void Add( RegionProgress region )
			{
				if ( total ) region.Total++;
				else region.Pending++;
			}
		}

		public void Finish( BatchKey key, string error = null )
		{
			if ( !key.PhysicsOnly ) Done( Progress[0] );
			else foreach ( int index in Plan.Owners[key] ) Done( Progress[index] );

			void Done( RegionProgress region )
			{
				region.Pending--;
				if ( error == null ) return;
				region.Failed++;
				region.Warning ??= error;
			}
		}
	}

	ServerState server;

	/// <summary>Number of currently requested authoritative regions, including a listen host's local window.</summary>
	public int ServerRegionCount => server?.Live.Count ?? 0;

	void UpdateServer( bool dedicated )
	{
		server ??= new();
		var live = server.Live;
		live.Clear();
		if ( dedicated )
		{
			ActiveSource = null;
			waitingForCamera = false;
		}
		else if ( TryGetCentre( out var cm ) )
			live.Add( new( ActiveSource?.Id ?? Guid.Empty, RequestAt( cm ), true ) );

		Scene.GetAll( sources );
		foreach ( var source in sources )
		{
			if ( !source.IsValid() || source == ActiveSource || source.IsProxy || !source.ServerInterest ||
				!source.TryGetPosition( out var point ) ) continue;
			live.Add( new( source.Id, RequestAt( WorldRequest.ToUnreal( point ) ).ForPhysics(), false ) );
		}
		sources.Clear();
		live.Sort( static ( a, b ) => a.Visual != b.Visual ? (a.Visual ? -1 : 1) : a.Id.CompareTo( b.Id ) );
		waitingForSource = live.Count == 0;
		if ( waitingForSource )
		{
			if ( server.Plan != null || server.Submitted.Length != 0 )
			{
				var source = catalog;
				ResetStream();
				catalog = source;
				server = new();
				waitingForSource = true;
			}
			return;
		}

		var settings = new ServerSettings( Collision, LightBudget, LocalShadowBudget, Math.Clamp( DecalBudget, 0, 256 ), AudioBudget );
		if ( server.Read is { IsCompleted: true } task )
		{
			server.Read = null;
			if ( server.Obsolete() || server.Settings != settings )
			{
				_ = task.Exception;
				server.Submitted = [];
			}
			else if ( task.IsCompletedSuccessfully ) ApplyServer( task.Result );
			else
			{
				failure = task.Exception?.GetBaseException().Message ?? "Server world read was canceled.";
				Log.Warning( $"WorldMap_WP server read failed: {failure}" );
			}
		}
		if ( server == null ) return; // A removal callback stopped the stream.
		if ( server.Read == null && server.Changed( settings ) )
		{
			var next = live.ToArray();
			var previous = server.Plan;
			for ( int i = 0; previous != null && i < next.Length; i++ )
			{
				// Motion at one location must not ratchet the movement threshold
				// or kick off a new archive read at every other location.
				int prior = previous.Find( next[i].Id );
				if ( prior >= 0 && !previous.Focus[prior].NeedsRead( next[i] ) ) next[i] = previous.Focus[prior];
			}
			server.Settings = settings;
			server.Submitted = next;
			var source = catalog;
			var token = (lifetime ??= new CancellationTokenSource()).Token;
			server.Read = GameTask.RunInThreadAsync( () =>
				WorldServerPlan.Read( source, next, previous, settings.Collision, settings.Decals, token ) );
		}
		if ( server.Plan == null ) return;
		if ( pendingTerrain.TryDequeue( out var tile ) ) PlaceServerTile( server.Plan.Tiles[(tile.X, tile.Y)] );
		PumpWater();
		PumpPrefabs();
		PumpModels();
		if ( server?.Plan?.Visual != null )
		{
			PumpAudio();
			PumpDecals();
		}
	}

	void ApplyServer( WorldServerPlan plan )
	{
		var previous = server.Plan;
		server.Plan = plan;
		server.Progress = Array.ConvertAll( plan.Windows, w => new RegionProgress { Warning = w.FirstError } );
		warning = null;
		pendingTerrain.Clear();
		foreach ( var key in terrain.Keys.Where( key => !plan.Tiles.ContainsKey( key ) ).ToArray() )
		{
			if ( terrain[key].IsValid() ) terrain[key].Destroy();
			terrain.Remove( key );
		}
		foreach ( var tile in plan.Tiles.Values.OrderByDescending( t => t.Supporting ) )
		{
			if ( terrain.TryGetValue( (tile.Proxy.X, tile.Proxy.Y), out var go ) &&
				(tile.Visual ? RenderTerrainReady( go ) : WorldCollisionTerrain.IsReady( go )) ) continue;
			pendingTerrain.Enqueue( tile.Proxy );
			foreach ( int index in tile.Users ) server.Progress[index].Terrain++;
		}

		var window = plan.Visual ?? new WorldWindow();
		if ( !PrepareGeometry( window ) ) return;
		if ( previous?.Visual != plan.Visual || plan.Visual != null && server.AppliedSettings != server.Settings )
			SyncLightsAndSources( window );
		server.AppliedSettings = server.Settings;
		residentWindow = window;
		failure = null;
	}

	static bool RenderTerrainReady( GameObject go ) => go.IsValid() && go.Active &&
		go.GetComponent<Terrain>() is { Active: true, Storage: not null };

	void PlaceServerTile( WorldServerPlan.Tile tile )
	{
		var key = (tile.Proxy.X, tile.Proxy.Y);
		terrain.TryGetValue( key, out var old );
		GameObject next = null;
		try
		{
			if ( tile.Visual ) next = CreateTerrain( tile.Proxy );
			else if ( tile.Data != null )
			{
				next = Container( tile.Proxy.Path );
				next.WorldPosition = tile.Data.Origin - WorldRequest.Offset;
				WorldCollisionTerrain.Attach( next, tile.Data );
				next.Enabled = true;
			}
			if ( !(tile.Visual ? RenderTerrainReady( next ) : WorldCollisionTerrain.IsReady( next )) )
				throw new InvalidOperationException( tile.Failure ?? $"Missing terrain {tile.Proxy.Path}" );
			terrain[key] = next;
			if ( old.IsValid() ) old.Destroy();
		}
		catch ( Exception ex )
		{
			if ( next.IsValid() ) next.Destroy();
			foreach ( int index in tile.Users ) server.Progress[index].Warning ??= ex.Message;
			Report( ex.Message );
		}
		finally
		{
			foreach ( int index in tile.Users ) server.Progress[index].Terrain--;
		}
	}

	WorldStreamingStatus ServerStatus( Vector3 position )
	{
		var cm = WorldRequest.ToUnreal( position );
		var plan = server.Plan;
		var live = server.Live;
		int choice = -1;
		float nearest = float.PositiveInfinity;
		for ( int i = 0; i < live.Count; ++i )
		{
			var request = live[i].Request;
			if ( !request.CoversCm( cm ) ) continue;
			float distance = (request.CentreCm - cm).WithZ( 0 ).LengthSquared;
			if ( distance >= nearest ) continue;
			nearest = distance;
			choice = i;
		}
		int index = choice < 0 ? -1 : plan?.Find( live[choice].Id ) ?? -1;
		bool visual = choice >= 0 && live[choice].Visual;
		bool applies = index >= 0 && plan.Focus[index].Visual == visual;
		bool covered = applies && plan.Errors[index] == null && plan.Focus[index].Request.CoversCm( cm );
		bool readingRegion = choice >= 0 && server.ReadingRegion( index, live[choice] );
		var progress = applies ? server.Progress[index] : null;
		int remaining = progress?.Pending ?? 0;
		bool inFlight = applies && pending.Mesh != null && server.Uses( index, pending.Key );
		bool hasTerrain = false;
		string error = failure ?? (applies ? plan.Errors[index] : null);
		if ( covered && plan.Tiles.TryGetValue( LandscapeProxy.TileAt( cm ), out var tile ) )
		{
			hasTerrain = terrain.TryGetValue( (tile.Proxy.X, tile.Proxy.Y), out var go ) &&
				(tile.Visual ? RenderTerrainReady( go ) : WorldCollisionTerrain.IsReady( go ));
			if ( !hasTerrain && progress.Terrain == 0 )
				error ??= tile.Failure ?? $"Missing terrain {tile.Proxy.Path}";
		}
		return new WorldStreamingStatus
		{
			IsRunning = true,
			HasWindow = applies,
			CoversPosition = covered,
			HasTerrain = hasTerrain,
			PhysicsOnly = choice >= 0 && !visual,
			CollisionEnabled = Collision,
			WaitingForSource = waitingForSource,
			WaitingForCamera = waitingForSource && waitingForCamera,
			Updating = updating,
			Reading = readingRegion,
			PendingTerrain = progress?.Terrain ?? 0,
			TotalBatches = progress?.Total ?? 0,
			PendingBatches = remaining,
			FailedBatches = progress?.Failed ?? 0,
			Active = progress == null ? 0 : Math.Max( 0, progress.Total - remaining - progress.Failed ),
			Queued = Math.Max( 0, remaining - (inFlight ? 1 : 0) ),
			Loading = inFlight && loading != null,
			Placing = inFlight && (placing != null || replacement.HasValue),
			PendingDecals = visual ? pendingDecals.Count : 0,
			PendingAudio = visual ? pendingAudio.Count : 0,
			PendingPrefabs = applies ? PendingPrefabs( index ) : 0,
			PendingWater = applies ? pendingWater.Count( plan.Windows[index].Water.Contains ) : 0,
			PendingHandoffs = visual ? handoff.Pending : 0,
			Failure = error,
			Warning = progress?.Warning ?? (visual ? warning : null)
		};
	}
}
