using Sandbox;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using UnrealEngine5.Base;
using UnrealEngine5.Formats;
using Batch = UnrealEngine5.Stalker2.WorldWindow.Batch;
using BatchKey = UnrealEngine5.Stalker2.WorldWindow.BatchKey;

namespace UnrealEngine5.Stalker2;

/// <summary>One authoritative set of static bodies. Each window depends only
/// on the groups containing its own placements, including shared bodies.</summary>
internal sealed class WorldPhysicsPlan
{
	public Batch[] Batches { get; private init; }
	public BatchKey[][] Keys { get; private init; }

	sealed class Group
	{
		public readonly List<MeshPlacement> Items = [];
		public readonly HashSet<int> Windows = [];
		public int Rank = int.MaxValue;
	}

	public static WorldPhysicsPlan Build( IReadOnlyList<WorldWindow> windows, CancellationToken cancellation = default )
	{
		cancellation.ThrowIfCancellationRequested();
		var inputs = new Dictionary<string, List<(Batch Batch, int Window, int Rank)>>( StringComparer.OrdinalIgnoreCase );
		var memberships = new List<BatchKey>[windows.Count];
		var noFailures = new HashSet<WorldWindow.Source>();
		for ( int i = 0; i < windows.Count; i++ )
		{
			memberships[i] = [];
			int rank = 0;
			foreach ( var batch in windows[i].RuntimeOrder( true, noFailures ) )
			{
				cancellation.ThrowIfCancellationRequested();
				if ( !batch.NeedsCollision( true ) || WorldHlod.IsProxy( batch.Mesh ) ||
					RoadTile.IsRoad( batch.Mesh ) && RoadTile.Decal( batch.Mesh ) ) continue;
				if ( !inputs.TryGetValue( batch.Mesh, out var copies ) ) inputs.Add( batch.Mesh, copies = [] );
				copies.Add( (batch, i, rank++) );
			}
		}

		var groups = new Dictionary<BatchKey, Group>();
		// A material override, different owning grid or a second road curve
		// array cannot create another solid at the same mesh and transform.
		// Prefer a structural owner, then a consistent source key on ties.
		var bodies = new Dictionary<(bool Mirror, Transform Pose), (Group Group, int Index)>();
		foreach ( var mesh in inputs.Values )
		{
			bodies.Clear();
			mesh.Sort( static ( a, b ) => CompareOwner( a.Batch, b.Batch ) );
			foreach ( var (batch, window, rank) in mesh )
			{
				cancellation.ThrowIfCancellationRequested();
				foreach ( var item in batch.Items )
				{
					if ( !item.Collision || item.Clutter ) continue;
					var pose = UnrealSpace.ResolveScale( item.World, out bool reflected );
					bool mirror = batch.Mirror || reflected;
					pose.Rotation = Canonical( pose.Rotation );
					if ( !bodies.TryGetValue( (mirror, pose), out var owner ) )
					{
						// New distant props must not rebuild every local collider of
						// that type. Buildings retain their original sector and layer.
						var key = new BatchKey( batch.Mesh, mirror, batch.Cell, item.Materials, batch.ArchitectureLayer,
							true, batch.Cell.HasValue ? null : batch.Cluster ?? WorldTierPlan.Cluster( item.World.Position ) );
						if ( !groups.TryGetValue( key, out var group ) ) groups.Add( key, group = new() );
						owner = (group, group.Items.Count);
						bodies.Add( (mirror, pose), owner );
						group.Items.Add( PhysicsItem( item ) );
					}
					else
					{
						var prior = owner.Group.Items[owner.Index];
						if ( prior.Materials == item.Materials && prior.Mesh == item.Mesh && Compare( item, prior ) < 0 )
							owner.Group.Items[owner.Index] = PhysicsItem( item );
					}
					owner.Group.Windows.Add( window );
					owner.Group.Rank = Math.Min( owner.Group.Rank, rank );
				}
			}
		}

		// Interleave equally urgent work from all sources. Stable placement
		// order lets the scene keep resident groups across a source reorder.
		var batches = new List<Batch>( groups.Count );
		foreach ( var (key, group) in groups.OrderBy( pair => pair.Value.Rank )
			.ThenBy( pair => pair.Key.Mesh, StringComparer.Ordinal ).ThenBy( pair => pair.Key.Mirror )
			.ThenBy( pair => pair.Key.Cell?.X ).ThenBy( pair => pair.Key.Cell?.Y )
			.ThenBy( pair => pair.Key.Cluster?.X ).ThenBy( pair => pair.Key.Cluster?.Y )
			.ThenBy( pair => pair.Key.ArchitectureLayer, StringComparer.Ordinal )
			.ThenBy( pair => pair.Key.Materials, StringComparer.Ordinal ) )
		{
			cancellation.ThrowIfCancellationRequested();
			group.Items.Sort( Compare );
			batches.Add( new( key.Mesh, key.Mirror, false, group.Items.ToArray(), key.Cell )
			{
				ArchitectureLayer = key.ArchitectureLayer,
				Cluster = key.Cluster,
				PhysicsOnly = true,
				Tier = WorldLod.Collision
			} );
			foreach ( int i in group.Windows ) memberships[i].Add( key );
		}
		return new() { Batches = batches.ToArray(), Keys = Array.ConvertAll( memberships, list => list.ToArray() ) };
	}

	static int CompareOwner( Batch x, Batch y )
	{
		int order = y.Cell.HasValue.CompareTo( x.Cell.HasValue );
		if ( order == 0 ) order = Nullable.Compare( x.Cell?.X, y.Cell?.X );
		if ( order == 0 ) order = Nullable.Compare( x.Cell?.Y, y.Cell?.Y );
		if ( order == 0 ) order = string.CompareOrdinal( x.ArchitectureLayer, y.ArchitectureLayer );
		if ( order == 0 ) order = string.CompareOrdinal( x.Mesh, y.Mesh );
		if ( order == 0 ) order = string.CompareOrdinal( x.Items[0].Materials, y.Items[0].Materials );
		return order;
	}

	// Curves and paint belong to the visual batch. Reference identity of
	// the curves would otherwise invalidate the same collider after decoding.
	static MeshPlacement PhysicsItem( MeshPlacement item ) =>
		item.RoadCurves == null && !item.HideRenderer && !item.WindowPaintIndex.HasValue && !item.MetalPaintIndex.HasValue
			? item : item with { RoadCurves = null, HideRenderer = false, WindowPaintIndex = null, MetalPaintIndex = null };

	static Rotation Canonical( Rotation q ) => q.w < 0 || q.w == 0 &&
		(q.x < 0 || q.x == 0 && (q.y < 0 || q.y == 0 && q.z < 0)) ? new( -q.x, -q.y, -q.z, -q.w ) : q;

	static int Compare( MeshPlacement a, MeshPlacement b )
	{
		var x = a.World;
		var y = b.World;
		int order = (x.Position.x, x.Position.y, x.Position.z).CompareTo( (y.Position.x, y.Position.y, y.Position.z) );
		if ( order != 0 ) return order;
		order = (x.Rotation.x, x.Rotation.y, x.Rotation.z, x.Rotation.w)
			.CompareTo( (y.Rotation.x, y.Rotation.y, y.Rotation.z, y.Rotation.w) );
		if ( order != 0 ) return order;
		order = (x.Scale.x, x.Scale.y, x.Scale.z).CompareTo( (y.Scale.x, y.Scale.y, y.Scale.z) );
		return order != 0 ? order : string.CompareOrdinal( a.Name, b.Name );
	}
}
