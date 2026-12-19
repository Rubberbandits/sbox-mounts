using Sandbox;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using UnrealEngine5.Base;
using UnrealEngine5.Formats;
using Batch = UnrealEngine5.Stalker2.WorldWindow.Batch;
using BatchKey = UnrealEngine5.Stalker2.WorldWindow.BatchKey;
using Source = UnrealEngine5.Stalker2.WorldWindow.Source;

namespace UnrealEngine5.Stalker2;

/// <summary>Prepared on the window worker. Keep physical placement groups
/// independent of the visual resources selected for each part of a sector.</summary>
internal sealed class WorldTierPlan
{
	readonly List<Batch> order = [];
	readonly Dictionary<BatchKey, WorldLod> history = [];
	readonly float close, mid;

	// Fixed spatial buckets keep a repeated model at the far end of town
	// from requesting its near textures just because one copy is nearby.
	internal static GeometryCell Cluster( Vector3 p )
	{
		const float span = 3200 * UnrealSpace.InchesPerCm;
		return new( (int)MathF.Floor( p.x / span ), (int)MathF.Floor( p.y / span ) );
	}

	internal static WorldLod Choose( float distanceCm, float close, float mid, WorldLod previous )
	{
		if ( distanceCm <= close + (previous == WorldLod.Near ? WorldRequest.RenderRetainCm : 0) ) return WorldLod.Near;
		if ( distanceCm <= mid + (previous is WorldLod.Mid or WorldLod.Near ? WorldRequest.RenderRetainCm : 0) ) return WorldLod.Mid;
		return WorldLod.Far;
	}

	public WorldTierPlan( WorldWindow window, WorldRequest request, WorldTierPlan previous,
		List<MeshPlacement> distantProps, CancellationToken cancellation )
	{
		close = request.CloseCm;
		mid = request.MidCm;
		if ( previous?.close != close || previous.mid != mid ) previous = null;
		var focus = UnrealSpace.Position( request.CentreCm );
		float Distance( MeshPlacement p ) => (p.World.Position - focus).LengthSquared;
		var near = new Queue<Batch>();
		var medium = new Queue<Batch>();
		var far = new Queue<Batch>();
		var skyline = new Queue<Batch>();
		Queue<Batch> PriorityQueue( WorldLod tier ) => tier == WorldLod.Near ? near : tier == WorldLod.Mid ? medium : far;

		// Extra props have their own bounded visual budget. Prefer complete
		// spans with their supports, then vehicles, then ordinary props.
		static int Priority( string mesh ) => PowerLines.IsNetwork( mesh ) ? 0 :
			mesh.Contains( "/vehicle/", StringComparison.OrdinalIgnoreCase ) ||
			mesh.Contains( "/vehicles/", StringComparison.OrdinalIgnoreCase ) ||
			mesh.Contains( "/sm_veh_", StringComparison.OrdinalIgnoreCase ) ? 1 : 2;
		var extras = new Dictionary<BatchKey, MeshPlacement[]>();
		int slots = Math.Clamp( request.Placements / 3, 64, 4000 );
		int models = Math.Clamp( request.Models / 2, 8, 256 );
		foreach ( var group in distantProps.GroupBy( p =>
		{
			UnrealSpace.ResolveScale( p.World, out bool mirrored );
			return new BatchKey( p.Mesh, mirrored, null, p.Materials );
		} ).OrderBy( g => Priority( g.Key.Mesh ) ).ThenBy( g => g.Min( Distance ) ) )
		{
			if ( extras.Count >= models || slots <= 0 ) break;
			var items = group.OrderBy( Distance ).Take( slots ).ToArray();
			extras.Add( group.Key, items );
			slots -= items.Length;
		}

		void Visuals( Batch batch, MeshPlacement[] items )
		{
			void Add( GeometryCell? cluster, MeshPlacement[] members )
			{
				var visual = batch with { Items = members, Cluster = cluster, VisualOnly = true };
				WorldLod last = WorldLod.Far;
				if ( previous != null && previous.history.TryGetValue( visual.Key, out var old ) ) last = old;
				float cm = MathF.Sqrt( members.Min( Distance ) ) * 2.54f;
				var tier = Choose( cm, close, mid, last );
				history.Add( visual.Key, tier );
				PriorityQueue( tier ).Enqueue( visual with { Tier = request.Rendering == WorldRendering.Tiered ? tier : WorldLod.Native } );
			}
			// Structural batches are stable for the lifetime of their source
			// sector. Keep compact ones intact to preserve native instancing.
			if ( batch.Cell.HasValue && Compact( items ) )
			{
				if ( items.Any( p => !p.HideRenderer ) ) Add( null, items );
				return;
			}
			foreach ( var cell in items.Where( p => !p.HideRenderer ).GroupBy( p => Cluster( p.World.Position ) ) )
				Add( cell.Key, cell.OrderBy( p => p.World.Position.x ).ThenBy( p => p.World.Position.y )
					.ThenBy( p => p.World.Position.z ).ToArray() );
		}

		// If a vehicle uses the overflow budget on both sides of the prop
		// boundary, restore its authored blocking parts once it is inside.
		// Include only locally relevant supports, never the distant span.
		float propRadius = request.RadiusCm * UnrealSpace.InchesPerCm;
		void Place( Batch batch, MeshPlacement[] extra = null )
		{
			var members = batch.Items;
			if ( extra != null && Priority( batch.Mesh ) < 2 )
			{
				var blocking = extra.Where( p => p.Collision &&
					(p.World.Position - focus).WithZ( 0 ).LengthSquared <= propRadius * propRadius );
				members = members.Concat( blocking ).ToArray();
			}
			if ( !batch.VisualOnly && members.Any( p => p.Collision ) )
			{
				float cm = MathF.Sqrt( members.Min( Distance ) ) * 2.54f;
				PriorityQueue( Choose( cm, close, mid, WorldLod.Near ) ).Enqueue( batch with
				{ Items = members, PhysicsOnly = true, Tier = WorldLod.Collision } );
			}
			Visuals( batch, extra == null ? batch.Items : batch.Items.Concat( extra ).ToArray() );
		}

		foreach ( var batch in window.LoadOrder() )
		{
			cancellation.ThrowIfCancellationRequested();
			if ( batch.Clutter )
			{
				near.Enqueue( request.Rendering == WorldRendering.Tiered ? batch : batch with { Tier = WorldLod.Native } );
				continue;
			}
			if ( WorldHlod.IsProxy( batch.Mesh ) )
			{
				skyline.Enqueue( batch with { Tier = WorldLod.Proxy, VisualOnly = true } );
				continue;
			}
			extras.Remove( batch.Key, out var more );
			Place( batch, more );
		}
		foreach ( var (key, items) in extras )
			Place( new Batch( key.Mesh, key.Mirror, false, [] ), items );

		// Prefer nearby models and collision, while continuously filling
		// the skyline and the two approach bands on a long cold load.
		void Take( Queue<Batch> source, int count )
		{
			while ( count-- > 0 && source.TryDequeue( out var b ) ) order.Add( b );
		}
		while ( near.Count + medium.Count + far.Count + skyline.Count > 0 )
		{
			Take( near, 8 );
			Take( skyline, 1 );
			Take( medium, 3 );
			Take( far, 1 );
		}
	}

	static bool Compact( MeshPlacement[] items )
	{
		if ( items.Length == 1 ) return true;
		var bounds = new BBox( items[0].World.Position, items[0].World.Position );
		foreach ( var item in items ) bounds = bounds.AddPoint( item.World.Position );
		return bounds.Size.Length <= 3200 * UnrealSpace.InchesPerCm;
	}

	public IEnumerable<Batch> Select( bool collision, IReadOnlySet<Source> failed )
	{
		foreach ( var batch in order )
		{
			if ( batch.PhysicsOnly && !collision ) continue;
			if ( batch.Key.VisualSource is { } source )
			{
				if ( batch.Tier == WorldLod.Proxy ? failed.Contains( source ) : batch.ProxyCovered && !failed.Contains( source ) ) continue;
			}
			yield return batch;
		}
	}
}
