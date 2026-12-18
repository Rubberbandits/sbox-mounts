using System;
using System.Collections.Generic;
using System.Threading;
using Batch = UnrealEngine5.Stalker2.WorldWindow.Batch;
using BatchKey = UnrealEngine5.Stalker2.WorldWindow.BatchKey;

namespace UnrealEngine5.Stalker2;

/// <summary>Scene-thread source snapshot. The worker never reads components or network state.</summary>
internal readonly record struct WorldFocus( Guid Id, WorldRequest Request, bool Visual )
{
	public bool NeedsRead( WorldFocus next ) => Id != next.Id || Visual != next.Visual ||
		(Request with { CentreCm = next.Request.CentreCm }) != next.Request ||
		next.Request.MovedFrom( Request.CentreCm, Visual );
}

/// <summary>One optional visual window and a union of the simulation regions.
/// All decoding, deduplication and membership indexing runs on one worker.</summary>
internal sealed class WorldServerPlan
{
	internal sealed class Tile( LandscapeProxy proxy, bool visual )
	{
		public readonly LandscapeProxy Proxy = proxy;
		public readonly bool Visual = visual;
		public readonly List<int> Users = [];
		public bool Supporting;
		public WorldCollisionTerrain.Data Data;
		public string Failure;
	}

	public WorldFocus[] Focus { get; private init; }
	public WorldWindow[] Windows { get; private init; }
	public string[] Errors { get; private init; }
	public WorldWindow Visual => Focus.Length > 0 && Focus[0].Visual ? Windows[0] : null;
	public WorldPhysicsPlan Physics { get; private init; }
	public readonly Dictionary<(int X, int Y), Tile> Tiles = [];
	public readonly Dictionary<BatchKey, List<int>> Owners = [];
	public int DecalBudget { get; private init; }

	public int Find( Guid id )
	{
		for ( int i = 0; i < Focus.Length; i++ )
			if ( Focus[i].Id == id ) return i;
		return -1;
	}

	public static WorldServerPlan Read( Catalog catalog, WorldFocus[] focus, WorldServerPlan previous,
		bool collision, int decals, CancellationToken token )
	{
		token.ThrowIfCancellationRequested();
		var windows = new WorldWindow[focus.Length];
		var errors = new string[focus.Length];
		var shared = new List<WorldWindow>( focus.Length * 2 );
		if ( previous != null ) shared.AddRange( previous.Windows );
		for ( int i = 0; i < focus.Length; ++i )
		{
			token.ThrowIfCancellationRequested();
			var region = focus[i];
			int prior = previous?.Find( region.Id ) ?? -1;
			var old = prior < 0 ? null : previous.Windows[prior];
			try
			{
				if ( !region.Visual && !collision )
					windows[i] = old != null && previous.Focus[prior] == region && previous.Errors[prior] == null &&
						old.Request == null ? old : WorldWindow.ReadPrefabRoots( catalog, region.Request, token );
				else if ( old?.Request != null && previous.Focus[prior] == region && previous.Errors[prior] == null &&
					(!region.Visual || previous.DecalBudget == decals) )
					windows[i] = old;
				else if ( region.Visual )
					windows[i] = WorldWindow.ReadForStream( catalog, region.Request, old, decals, token );
				else
					windows[i] = WorldWindow.ReadPhysics( catalog, region.Request, old, token, shared );
				shared.Add( windows[i] );
			}
			catch ( Exception ex ) when ( ex is not OperationCanceledException )
			{
				// Isolate a bad source. Keep its previous bodies if available,
				// but never report that the failed position is ready.
				errors[i] = ex.Message;
				windows[i] = prior >= 0 && previous.Focus[prior].Visual == region.Visual ? old : new();
			}
		}

		var plan = new WorldServerPlan
		{
			Focus = focus,
			Windows = windows,
			Errors = errors,
			DecalBudget = decals,
			Physics = WorldPhysicsPlan.Build( collision ? windows : [], token )
		};
		for ( int i = 0; i < windows.Length; ++i )
		{
			if ( collision )
			{
				foreach ( var key in plan.Physics.Keys[i] )
				{
					if ( !plan.Owners.TryGetValue( key, out var users ) ) plan.Owners[key] = users = [];
					users.Add( i );
				}
			}
			// The visual window is always first. One native Terrain supplies
			// both rendering and collision where its tiles overlap remote ones.
			foreach ( var proxy in focus[i].Request.Tiles( catalog ) )
			{
				var key = (proxy.X, proxy.Y);
				if ( !plan.Tiles.TryGetValue( key, out var tile ) )
					plan.Tiles[key] = tile = new( proxy, focus[i].Visual );
				tile.Users.Add( i );
				tile.Supporting |= proxy.Supports( focus[i].Request.CentreCm );
			}
		}
		foreach ( var (key, tile) in plan.Tiles )
		{
			token.ThrowIfCancellationRequested();
			if ( tile.Visual ) continue;
			try
			{
				if ( previous != null && previous.Tiles.TryGetValue( key, out var prior ) && prior.Data != null )
					tile.Data = prior.Data;
				else tile.Data = WorldCollisionTerrain.Read( catalog, tile.Proxy );
			}
			catch ( Exception ex ) when ( ex is not OperationCanceledException )
			{
				tile.Failure = $"{tile.Proxy.Path}: {ex.Message}";
			}
		}
		return plan;
	}

	public IEnumerable<Batch> Order( IReadOnlySet<WorldWindow.Source> failedProxies )
	{
		if ( Visual == null ) return Physics.Batches;
		return Interleave( Visual.RuntimeOrder( false, failedProxies ) );
	}

	IEnumerable<Batch> Interleave( IEnumerable<Batch> visuals )
	{
		// Share the existing scene-thread creation budget. Neither a distant
		// join nor a cold local view can monopolize the queue.
		int i = 0;
		foreach ( var batch in visuals )
		{
			if ( i < Physics.Batches.Length ) yield return Physics.Batches[i++];
			// Even an untiered visual request must leave physics to the union.
			yield return batch.Clutter || batch.VisualOnly ? batch : batch with { VisualOnly = true };
		}
		while ( i < Physics.Batches.Length ) yield return Physics.Batches[i++];
	}
}
