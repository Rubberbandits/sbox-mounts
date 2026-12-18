using Sandbox;
using System;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>UE projects along the local X axis. Store full world dimensions in inches.</summary>
internal sealed record WorldDecal( string Id, string Material, Transform Pose, Vector3 Size, int SortOrder )
{
	internal static Vector3 DefaultHalfSize => new( 128, 256, 256 );

	internal static WorldDecal Create( string id, string material, Transform pose, Vector3 halfSize, int order )
	{
		Vector3 size = default;
		for ( int axis = 0; axis < 3; ++axis )
		{
			size[axis] = halfSize[axis] * MathF.Abs( pose.Scale[axis] ) * 2 * UnrealSpace.InchesPerCm;
			if ( !float.IsFinite( size[axis] ) || size[axis] is <= 0 or > 100000 ) return null;
		}
		return new( id, material, new Transform( pose.Position, pose.Rotation ), size, order );
	}

	internal bool Attach( GameObject go, string uri )
	{
		if ( uri == null || GameResource.Load<DecalDefinition>( uri + "/projection.decal" ) is not { ColorTexture: { IsError: false } } definition )
			return false;
		var decal = go.AddComponent<Decal>();
		decal.Decals = [definition];
		decal.Rotation = 0;
		decal.Size = new Vector2( Size.y, Size.z );
		decal.Depth = Size.x;
		decal.SortLayer = (uint)(Math.Clamp( SortOrder, -128, 127 ) + 128);
		decal.Transient = false;
		decal.LifeTime = 0;
		return true;
	}
}
