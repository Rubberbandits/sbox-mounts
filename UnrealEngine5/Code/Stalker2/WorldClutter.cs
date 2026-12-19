using Sandbox;
using Sandbox.Clutter;
using Sandbox.Mounting;
using System.Collections.Generic;
using UnrealEngine5.Base;

namespace UnrealEngine5.Stalker2;

/// <summary>Each species has a real mounted .clutter definition. The grid system owns its tiles and model batches.</summary>
internal sealed class FoliageLoader( string mesh, bool native = false ) : ResourceLoader<Base.GameMount>
{
	internal static string PathFor( string mesh, bool native = false ) => $"clutter/{(native ? "worldmap_wp_native" : "worldmap_wp")}/{mesh.TrimStart( '/' ).ToLowerInvariant()}.clutter";

	// The scatterer and tile refreshes must agree with the engine, including at negative coordinates.
	internal static ClutterDefinition.TileSizeOption TileSize( string mesh ) =>
		FoliageSelection.Canopy( mesh ) || FoliageSelection.FieldProxy( mesh )
			? ClutterDefinition.TileSizeOption.Size4096 : ClutterDefinition.TileSizeOption.Size2048;

	protected override object Load()
	{
		var path = Host.FindAsset( ResourceType.Model, mesh );
		if ( path == null || Model.Load( path + StaticMeshLoader.WorldSuffix( false, tier: native ? WorldLod.Native : WorldLod.Near ) ) is not { IsError: false } model ) return null;
		// Clutter culls beyond TileRadius * TileSize. Only the canopy and
		// distant grass cards need to cover the wider streaming radius.
		var size = TileSize( mesh );
		bool casts = StaticMeshLoader.CastsShadows( model );
		var definition = new ClutterDefinition
		{
			TileSizeEnum = size,
			TileRadius = size == ClutterDefinition.TileSizeOption.Size4096 ? 3 : 2,
			Entries = [new ClutterEntry { Model = model, EnablePhysics = false, CastShadows = casts }],
			Scatterer = new WorldScatterer { Mesh = mesh }
		};
		// Definitions are shared by all scenes. Only the per-world scatter decisions change.
		if ( casts && GrassShadowLayer.AppliesTo( mesh ) )
			definition.Entries.Add( new ClutterEntry { Model = model, EnablePhysics = false, CastShadows = false } );
		return definition;
	}
}

/// <summary>Return authored UE transforms inside the requested s&amp;box tile. No random reseeding or ground traces.</summary>
public sealed class WorldScatterer : Scatterer
{
	[Property] public string Mesh { get; set; }

	internal static bool Contains( BBox bounds, Vector3 p ) =>
		p.x >= bounds.Mins.x && p.y >= bounds.Mins.y && p.x < bounds.Maxs.x && p.y < bounds.Maxs.y;

	internal static void AddTile( List<ClutterInstance> output, BBox bounds, Transform[] transforms,
		List<ClutterEntry> entries, GrassShadowLayer shadows )
	{
		int before = output.Count;
		for ( int i = 0; i < transforms.Length; i++ )
		{
			var pose = transforms[i];
			if ( !Contains( bounds, pose.Position ) ) continue;
			var entry = entries[shadows?.Casts( i ) == false ? 1 : 0];
			output.Add( new ClutterInstance { Transform = pose, Entry = entry } );
		}
		if ( output.Count != before ) shadows?.Generated( bounds );
	}

	protected override List<ClutterInstance> Generate( BBox bounds, ClutterDefinition clutter, Scene scene = null )
	{
		var output = new List<ClutterInstance>();
		if ( scene == null || clutter.IsEmpty || string.IsNullOrEmpty( Mesh ) ) return output;
		foreach ( var world in scene.GetAllComponents<WorldStream>() )
		{
			if ( !world.Foliage.TryGetValue( Mesh, out var transforms ) ) continue;
			var shadows = clutter.Entries.Count == 2 ? world.GrassLayer( Mesh ) : null;
			AddTile( output, bounds, transforms, clutter.Entries, shadows );
		}
		return output;
	}
}
