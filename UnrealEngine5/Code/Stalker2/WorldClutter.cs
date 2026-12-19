using Sandbox;
using Sandbox.Clutter;
using Sandbox.Mounting;
using System.Collections.Generic;
using UnrealEngine5.Base;

namespace UnrealEngine5.Stalker2;

/// <summary>Each species has a real mounted .clutter definition. The grid system owns its tiles and model batches.</summary>
internal sealed class FoliageLoader( string mesh ) : ResourceLoader<Base.GameMount>
{
	internal static string PathFor( string mesh ) => $"clutter/worldmap_wp/{mesh.TrimStart( '/' ).ToLowerInvariant()}.clutter";

	internal static ClutterDefinition.TileSizeOption TileSize( string mesh ) =>
		FoliageSelection.Canopy( mesh ) || FoliageSelection.FieldProxy( mesh )
			? ClutterDefinition.TileSizeOption.Size4096 : ClutterDefinition.TileSizeOption.Size2048;

	protected override object Load()
	{
		var path = Host.FindAsset( ResourceType.Model, mesh );
		if ( path == null || Model.Load( path + StaticMeshLoader.WorldSuffix( false ) ) is not { IsError: false } model ) return null;
		// Clutter culls beyond TileRadius * TileSize. Only the canopy and
		// distant grass cards need to cover the wider streaming radius.
		var size = TileSize( mesh );
		return new ClutterDefinition
		{
			TileSizeEnum = size,
			TileRadius = size == ClutterDefinition.TileSizeOption.Size4096 ? 3 : 2,
			Entries = [new ClutterEntry { Model = model, EnablePhysics = false, CastShadows = StaticMeshLoader.CastsShadows( model ) }],
			Scatterer = new WorldScatterer { Mesh = mesh }
		};
	}
}

/// <summary>Return authored UE transforms inside the requested s&amp;box tile. No random reseeding or ground traces.</summary>
public sealed class WorldScatterer : Scatterer
{
	[Property] public string Mesh { get; set; }

	internal static bool Contains( BBox bounds, Vector3 p ) =>
		p.x >= bounds.Mins.x && p.y >= bounds.Mins.y && p.x < bounds.Maxs.x && p.y < bounds.Maxs.y;

	internal static void AddTile( List<ClutterInstance> output, BBox bounds, Transform[] transforms, ClutterEntry entry )
	{
		foreach ( var pose in transforms )
			if ( Contains( bounds, pose.Position ) )
				output.Add( new ClutterInstance { Transform = pose, Entry = entry } );
	}

	protected override List<ClutterInstance> Generate( BBox bounds, ClutterDefinition clutter, Scene scene = null )
	{
		var output = new List<ClutterInstance>();
		if ( scene == null || clutter.IsEmpty || string.IsNullOrEmpty( Mesh ) ) return output;
		foreach ( var world in scene.GetAllComponents<WorldStream>() )
		{
			if ( !world.Foliage.TryGetValue( Mesh, out var transforms ) ) continue;
			AddTile( output, bounds, transforms, clutter.Entries[0] );
		}
		return output;
	}
}
