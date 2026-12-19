using Sandbox;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using UnrealEngine5.Base;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

// Pumped by interested scenes. A worker owns the iterator for one bounded slice.
// Leaving the menu or disabling a stream never leaves an unbounded job behind.
internal sealed class WorldCacheBuild( Catalog catalog, string layer, Vector3 start )
{
	readonly HashSet<string> dependencies = new( StringComparer.Ordinal );
	IEnumerator<Action> steps;
	Task<bool> worker;
	volatile bool draining;
	public int Cells { get; private set; }
	public int Total { get; private set; }
	public int Failures { get; private set; }
	public bool Complete { get; private set; }
	public string Warning { get; private set; }
	public bool Busy => worker is { IsCompleted: false };

	public void Pump()
	{
		catalog.Cache?.PublishOne();
		if ( Complete || Busy || catalog.Cache?.PendingModels >= (draining ? 1 : 16) ) return;
		if ( worker is { IsCompletedSuccessfully: false } )
		{
			Warning = worker.Exception?.GetBaseException().Message ?? "Scene preparation canceled.";
			Log.Warning( $"World cache unavailable: {Warning}" );
			Complete = true;
			return;
		}
		if ( worker?.Result == true ) { Complete = true; return; }
		var files = FileSystem.Cache;
		worker = GameTask.RunInThreadAsync( () =>
		{
			if ( catalog.Cache == null )
			{
				var store = new WorldCacheStore( files, catalog.CacheStamp.Value );
				lock ( catalog ) catalog.Cache ??= new( catalog, store );
			}
			return Step( 50 );
		} );
	}

	internal bool Step( int milliseconds )
	{
		if ( draining && catalog.Cache.PendingModels > 0 ) return false;
		steps ??= Work().GetEnumerator();
		var timer = Stopwatch.StartNew();
		do
		{
			if ( catalog.Cache.PendingModels >= 16 ) return false;
			if ( !steps.MoveNext() )
			{
				steps.Dispose();
				dependencies.Clear();
				return true;
			}
			try { steps.Current(); }
			catch ( Exception ex )
			{
				Failures++;
				Warning ??= ex.Message;
			}
		} while ( !draining && timer.ElapsedMilliseconds < milliseconds );
		return false;
	}

	IEnumerable<Action> Work()
	{
		var cache = catalog.Cache;
		var store = cache.Store;
		string manifest = $"native-surfaces/WorldMap_WP/{layer}";
		long faults = store.Faults;
		// Preserve traversal order across launches, even if the next camera
		// starts elsewhere. Live windows always prepare their own assets first.
		var origin = start;
		string checkpoint = $"{manifest}/resume";
		void Save( string key ) => store.Save( key, w =>
		{
			w.Write( Cells );
			w.Write( origin.x );
			w.Write( origin.y );
			w.Write( dependencies.Count );
			foreach ( var dependency in dependencies ) w.Write( dependency );
		} );
		if ( store.TryRead( manifest, r =>
		{
			int cells = r.ReadInt32();
			r.ReadSingle(); r.ReadSingle();
			int count = r.Count( 2_000_000 );
			for ( int i = 0; i < count; ++i ) r.ReadString();
			return cells;
		}, out int done ) )
		{
			Cells = Total = done;
			yield break;
		}

		var cells = catalog.World.Cells.Where( c => (c.Layer.Length == 0 || c.Layer == layer) &&
			c.Grid != WorldGrid.BakedFoliageGrid ).ToArray();
		Total = cells.Length;
		if ( store.TryRead( checkpoint, r =>
		{
			int cursor = r.Count( Total );
			var centre = new Vector3( r.ReadSingle(), r.ReadSingle(), 0 );
			int count = r.Count( 2_000_000 );
			var seen = new HashSet<string>( StringComparer.Ordinal );
			for ( int i = 0; i < count; ++i ) seen.Add( r.ReadString() );
			return (cursor, centre, seen);
		}, out var resume ) )
		{
			Cells = resume.cursor;
			origin = resume.centre;
			dependencies.UnionWith( resume.seen );
		}
		bool NewMesh( string path, string slots, bool mirror ) => dependencies.Add( $"mesh/{path}/{slots}/{mirror}" );
		IEnumerable<Action> Assets( IEnumerable<MeshPlacement> items )
		{
			foreach ( var item in items )
			{
				string path = item.Mesh, slots = item.Materials;
				if ( WorldWater.IsPlane( path ) ) continue;
				UnrealSpace.ResolveScale( item.World, out bool mirror );
				if ( !item.HideRenderer && NewMesh( path, slots, mirror ) )
					yield return () => cache.Prepare( path, slots, WorldLod.Native, dependencies, mirror );
				if ( item.Collision && !item.Clutter && dependencies.Add( $"collision/{path}" ) )
					yield return () => cache.Prepare( path, null, WorldLod.Collision );
			}
		}

		foreach ( var cell in cells.OrderBy( c => c.DistanceSquared( origin ) ).ThenBy( c => c.Chunk.Id.Package ).Skip( Cells ) )
		{
			WorldContent data = null;
			dependencies.Add( $"cell/{cell.Chunk.Id.Package:x}" );
			yield return () => data = cache.Cell( cell );
			if ( data != null )
			{
				foreach ( var action in Assets( data.Scene.Meshes.Concat( data.Cables ) ) ) yield return action;
				if ( data.Foliage != null )
					foreach ( var path in data.Foliage.Clusters.Select( x => x.Mesh ).Distinct() )
						if ( NewMesh( path, null, false ) ) yield return () => cache.Prepare( path, null, WorldLod.Native, dependencies );
				foreach ( var root in data.Prefabs )
				{
					if ( root.Source == null || !catalog.Assets.TryGetValue( root.Source, out var entry ) ||
						entry.Class != "PrefabAsset" || !dependencies.Add( $"prefab/{root.Source}" ) ) continue;
					List<MeshPlacement> members = null;
					yield return () => members = PrefabAssetLoader.Read( catalog, entry.Chunk );
					if ( members != null ) foreach ( var action in Assets( members ) ) yield return action;
				}
			}
			Cells++;
			if ( Cells % 512 == 0 || Cells == Total )
			{
				draining = true;
				if ( cache.PendingModels > 0 ) yield return () => { };
				if ( Failures == 0 && store.Faults == faults ) Save( checkpoint );
				draining = false;
			}
		}
		foreach ( var tile in catalog.Landscapes.Values.OrderBy( t => (t.Root - start).LengthSquared ) )
		{
			RoadTile road = null;
			dependencies.Add( $"terrain/{tile.X}/{tile.Y}" );
			yield return () => road = catalog.Roads( tile.X, tile.Y );
			if ( road != null ) foreach ( var action in Assets( road.Pieces ) ) yield return action;
			yield return () => cache.Terrain( tile );
		}

		draining = true;
		if ( cache.PendingModels > 0 ) yield return () => { };
		if ( Failures == 0 && store.Faults == faults ) Save( manifest );
	}
}
