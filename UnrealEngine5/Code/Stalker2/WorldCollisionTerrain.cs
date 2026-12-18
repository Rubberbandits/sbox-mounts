using Sandbox;
using System.Collections.Generic;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>Native heightfield for a streamed physics tile. No terrain render resources are needed.</summary>
[Hide]
public sealed class WorldCollisionTerrain : Collider
{
	// Keep only the collider inputs for native rebuilds and overlapping regions.
	internal sealed record Data( Vector3 Origin, int Resolution, float Spacing, float HeightScale,
		ushort[] Heights, byte[] Materials );

	Data data;
	PhysicsShape shape;

	public override bool IsConcave => true;

	// Use the same joined borders and road cuts as the rendered world, on the worker.
	internal static Data Read( Catalog catalog, LandscapeProxy proxy ) => Prepare( catalog.Terrain( proxy, world: true ) );

	internal static Data Prepare( LandscapeTile tile ) => new( tile.Origin, tile.Resolution,
		tile.Size / tile.Resolution, tile.Height / ushort.MaxValue, tile.Heights, PhysicsMaterials( tile.Controls ) );

	static byte[] PhysicsMaterials( uint[] controls )
	{
		var result = new byte[controls.Length];
		for ( int i = 0; i < controls.Length; i++ )
		{
			var material = new CompactTerrainMaterial( controls[i] );
			result[i] = material.IsHole ? byte.MaxValue : material.BaseTextureId;
		}
		return result;
	}

	// Terrain applies this offset to its internal physics body. On a dedicated
	// tile object we can use the same sample origin and axes directly.
	internal static Transform BodyTransform( Transform origin, float spacing ) =>
		origin.ToWorld( new Transform( new Vector3( 0.5f, 0.5f ) * spacing, Rotation.From( 0, 90, 90 ) ) );

	internal static void Attach( GameObject owner, Data tile )
	{
		owner.WorldTransform = BodyTransform( owner.WorldTransform, tile.Spacing );
		var collider = owner.AddComponent<WorldCollisionTerrain>( false );
		collider.data = tile;
		collider.Enabled = true;
	}

	internal static bool IsReady( GameObject owner ) => owner.IsValid() &&
		owner.GetComponent<WorldCollisionTerrain>() is { Active: true } collider && collider.shape.IsValid();

	protected override IEnumerable<PhysicsShape> CreatePhysicsShapes( PhysicsBody targetBody, Transform local )
	{
		if ( data == null ) yield break;
		shape = targetBody.AddHeightFieldShape( data.Heights, data.Materials, data.Resolution, data.Resolution,
			data.Spacing, data.HeightScale );
		if ( shape.IsValid() ) yield return shape;
	}
}
