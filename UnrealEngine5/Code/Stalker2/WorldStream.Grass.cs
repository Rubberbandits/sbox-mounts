using Sandbox;
using Sandbox.Clutter;
using System;
using System.Collections.Generic;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

internal readonly record struct GrassShadowFocus( Vector3 Position, int Metres )
{
	internal const float Metre = 100 * UnrealSpace.InchesPerCm;

	// Work in the same local inches as the authored poses. Height changes alone cannot move the band.
	internal static GrassShadowFocus FromSource( Vector3 cm, int metres ) =>
		new( UnrealSpace.Position( cm ) - WorldRequest.Offset, Math.Clamp( metres, 0, 250 ) );

	internal bool MovedFrom( GrassShadowFocus previous ) => Metres != previous.Metres ||
		Metres > 0 && (Position - previous.Position).WithZ( 0 ).LengthSquared >= Metre * Metre;

	internal bool Casts( Vector3 position, bool retain )
	{
		// Enter at the requested radius and retain existing shadows for another half metre.
		float reach = (Metres + (retain ? 0.5f : 0)) * Metre;
		return Metres > 0 && (position - Position).WithZ( 0 ).LengthSquared <= reach * reach;
	}
}

/// <summary>Shadow choices aligned with one immutable pose array. Clutter still owns every instance.</summary>
internal sealed class GrassShadowLayer( string mesh, Transform[] poses, ClutterComponent renderer )
{
	internal static bool AppliesTo( string path ) => path.Contains( "/nature/grass/", StringComparison.OrdinalIgnoreCase );

	internal string Mesh { get; } = mesh;
	internal ClutterComponent Renderer { get; } = renderer;
	readonly float size = (float)FoliageLoader.TileSize( mesh );
	readonly bool[] casts = new bool[poses.Length];

	// Absent tiles have not scattered yet or are waiting for regeneration. Their next
	// Generate will already use the latest mask. Never cancel a pending native job twice.
	enum TileState { Generated, Queued }
	readonly Dictionary<Vector2Int, TileState> tiles = [];
	Vector2Int Tile( Vector3 p ) => new( (int)MathF.Floor( p.x / size ), (int)MathF.Floor( p.y / size ) );

	internal bool Casts( int index ) => casts[index];
	internal void Generated( BBox bounds ) => tiles[Tile( bounds.Mins )] = TileState.Generated;

	internal void Update( GrassShadowFocus focus, bool retain, Queue<(GrassShadowLayer, Vector3)> refresh )
	{
		for ( int i = 0; i < poses.Length; i++ )
		{
			var position = poses[i].Position;
			bool next = focus.Casts( position, retain && casts[i] );
			if ( next == casts[i] ) continue;
			casts[i] = next;
			var tile = Tile( position );
			if ( !tiles.TryGetValue( tile, out var state ) || state != TileState.Generated ) continue;
			tiles[tile] = TileState.Queued;
			refresh.Enqueue( (this, position) );
		}
	}

	internal bool StartRefresh( Vector3 position )
	{
		var tile = Tile( position );
		return tiles.TryGetValue( tile, out var state ) && state == TileState.Queued && tiles.Remove( tile );
	}
}

public sealed partial class WorldStream
{
	/// <summary>Grass shadow radius around the local streaming source. Zero disables grass shadows only.</summary>
	[Property, Title( "Grass Shadows (metres)" ), Range( 0, 250 )]
	public int GrassShadowMetres { get; set; } = 10;

	GrassShadowFocus grassFocus;
	readonly Dictionary<string, GrassShadowLayer> grassLayers = new( StringComparer.OrdinalIgnoreCase );
	readonly Queue<(GrassShadowLayer Layer, Vector3 Position)> grassRefresh = new();

	internal GrassShadowLayer GrassLayer( string mesh ) => grassLayers.GetValueOrDefault( mesh );

	void SetFoliage( string mesh, Transform[] poses, ClutterComponent renderer )
	{
		Foliage[mesh] = poses;
		if ( !GrassShadowLayer.AppliesTo( mesh ) || renderer.Clutter.Entries.Count != 2 )
		{
			grassLayers.Remove( mesh );
			return;
		}
		var layer = new GrassShadowLayer( mesh, poses, renderer );
		grassLayers[mesh] = layer;
		layer.Update( grassFocus, false, grassRefresh );
	}

	void RemoveFoliage( string mesh )
	{
		Foliage.Remove( mesh );
		grassLayers.Remove( mesh );
	}

	void ResetGrassShadows()
	{
		grassLayers.Clear();
		grassRefresh.Clear();
		grassFocus = default;
	}

	void UpdateGrassShadows( Vector3 cm )
	{
		var focus = GrassShadowFocus.FromSource( cm, GrassShadowMetres );
		if ( focus.MovedFrom( grassFocus ) )
		{
			foreach ( var draws in nativeFoliage.Values )
				draws.UpdateShadows( focus, focus.Metres == grassFocus.Metres );
			foreach ( var layer in grassLayers.Values )
				layer.Update( focus, focus.Metres == grassFocus.Metres, grassRefresh );
			grassFocus = focus;
		}

		// The grid currently processes eight jobs per frame. Leave room for normal tile
		// streaming, and discard requests superseded by a new window or native regeneration.
		int budget = 4;
		while ( budget > 0 && grassRefresh.TryDequeue( out var job ) )
		{
			var layer = job.Layer;
			if ( !grassLayers.TryGetValue( layer.Mesh, out var current ) || current != layer ||
				!layer.Renderer.IsValid() || !layer.StartRefresh( job.Position ) ) continue;
			layer.Renderer.InvalidateTileAt( job.Position );
			--budget;
		}
	}
}
