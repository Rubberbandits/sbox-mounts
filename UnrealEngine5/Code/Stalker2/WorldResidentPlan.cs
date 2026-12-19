using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using UnrealEngine5.Base;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

public enum WorldRendering
{
	Tiered,
	CachedCells,
	ResidentExperiment,
	/// <summary>Keep the current 63.5 m partition cell and two complete rings of neighbours. Use native model LODs.</summary>
	AdjacentTiles
}

public enum ResidentExtent
{
	Metres500 = 500,
	Metres1000 = 1000,
	Metres2000 = 2000,
	FullWorld = 0
}

/// <summary>Fixed, opt-in visual residency benchmark. Physics, foliage and gameplay keep their local windows.</summary>
internal sealed class WorldResidentPlan( WorldRequest initial )
{
	internal readonly List<WorldWindow.Batch> Batches = [];
	internal readonly HashSet<GeometryCell> Sectors = [];
	readonly WorldRequest origin = initial;

	internal static WorldResidentPlan Read( Catalog catalog, WorldRequest request, WorldResidentPlan previous, CancellationToken token )
	{
		if ( previous != null && previous.origin.Layer == request.Layer && previous.origin.ResidentRadius == request.ResidentRadius )
			return previous;
		var result = new WorldResidentPlan( request );
		float radius = request.ResidentRadius * 100f;
		var members = new Dictionary<WorldWindow.BatchKey, List<MeshPlacement>>();
		void Include( MeshPlacement p )
		{
			if ( p.HideRenderer || p.Clutter || WorldWater.IsPlane( p.Mesh ) ) return;
			var cell = GeometryCell.At( p.World.Position );
			if ( radius > 0 && cell.DistanceSquared( request.CentreCm ) > radius * radius ) return;
			UnrealSpace.ResolveScale( p.World, out bool mirror );
			var key = new WorldWindow.BatchKey( p.Mesh, mirror, cell, p.Materials );
			if ( !members.TryGetValue( key, out var list ) ) members.Add( key, list = [] );
			list.Add( p );
			result.Sectors.Add( cell );
		}
		foreach ( var cell in catalog.World.Cells )
		{
			token.ThrowIfCancellationRequested();
			if ( cell.Baked || cell.Layer.Length != 0 && cell.Layer != request.Layer ||
				radius > 0 && cell.DistanceSquared( request.CentreCm ) > (radius + 10000) * (radius + 10000) ) continue;
			var data = catalog.ReadCell( cell );
			foreach ( var p in data.Scene.Meshes ) Include( p );
			foreach ( var p in data.Cables ) Include( p );
		}
		foreach ( var tile in catalog.Landscapes.Values )
		{
			token.ThrowIfCancellationRequested();
			float margin = radius / LandscapeProxy.SpanCm + 2;
			if ( radius > 0 && (Math.Abs( tile.X - request.CentreCm.x / LandscapeProxy.SpanCm ) > margin ||
				Math.Abs( tile.Y - request.CentreCm.y / LandscapeProxy.SpanCm ) > margin) ) continue;
			if ( catalog.Roads( tile.X, tile.Y ) is { } roads )
				foreach ( var p in roads.Pieces ) Include( p );
		}
		foreach ( var (key, items) in members.OrderBy( p => p.Key.Cell.Value.DistanceSquared( request.CentreCm ) ) )
		{
			token.ThrowIfCancellationRequested();
			result.Batches.Add( new( key.Mesh, key.Mirror, false, items.ToArray(), key.Cell )
			{ VisualOnly = true, Tier = WorldLod.Native } );
		}
		return result;
	}
}
