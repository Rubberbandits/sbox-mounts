using System;
using System.Collections.Generic;
using System.Linq;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>A finite, authored surface in absolute s&amp;box inches. Only flat rectangular
/// meshes can become a fluid trigger without flooding the rest of the bounding box.</summary>
internal readonly record struct WorldWater( Transform World, Vector2 Size, string Material, string VisualMesh = null )
{
	internal bool Native => VisualMesh == null;

	internal static bool IsPlane( string path ) => path?.StartsWith(
		"/Game/_Stalker_2/Materials/Material_Water/Plane_Water/SM_water_", StringComparison.OrdinalIgnoreCase ) == true;

	internal static WorldWater FromMesh( string mesh, string material, Transform pose, BBox box )
	{
		var scale = pose.Scale;
		var size = new Vector2( Math.Abs( scale.x ) * box.Size.x, Math.Abs( scale.y ) * box.Size.y );
		var up = pose.Rotation.Up;
		if ( !mesh.Contains( "/SM_water_plane_", StringComparison.OrdinalIgnoreCase ) ||
			box.Size.z > 0.01f || up.z < 0.999999f )
			return new( pose, size, material, mesh );

		var centre = pose.PointToWorld( box.Center );
		var rotation = pose.Rotation;
		// Make quarter turns share the same frame before joining abutting planes.
		if ( Math.Abs( rotation.Forward.y ) < 0.00001f ) rotation = Rotation.Identity;
		else if ( Math.Abs( rotation.Forward.x ) < 0.00001f )
		{
			rotation = Rotation.Identity;
			size = new( size.y, size.x );
		}
		return new( new( centre, rotation, Vector3.One ), size, material );
	}

	internal float DistanceSquared( Vector3 point )
	{
		var offset = (point - World.Position).WithZ( 0 );
		float dx = Math.Max( 0, Math.Abs( Vector3.Dot( offset, World.Rotation.Forward ) ) - Size.x * 0.5f );
		float dy = Math.Max( 0, Math.Abs( Vector3.Dot( offset, World.Rotation.Left ) ) - Size.y * 0.5f );
		return dx * dx + dy * dy;
	}

	// A 100 m plane may cover the viewer while its pivot is outside the window.
	internal bool Overlaps( WorldRequest request )
	{
		if ( !request.TileBased )
		{
			float radius = request.GeometryCm * UnrealSpace.InchesPerCm;
			return DistanceSquared( UnrealSpace.Position( request.CentreCm ) ) <= radius * radius;
		}
		var x = World.Rotation.Forward * Size.x;
		var y = World.Rotation.Left * Size.y;
		var half = new Vector3( Math.Abs( x.x ) + Math.Abs( y.x ), Math.Abs( x.y ) + Math.Abs( y.y ), 0 ) * (0.5f / UnrealSpace.InchesPerCm);
		var centre = UnrealSpace.Direction( World.Position ) * 2.54f;
		return request.Neighbourhood.Intersects( centre - half, centre + half );
	}

	// Merge complete rows, then complete columns at the same level. Taking the
	// bounding box of an entire lake would fill islands, banks and courtyards.
	internal static WorldWater[] Join( IEnumerable<WorldWater> source )
	{
		var all = source.Distinct().ToArray();
		bool Rect( WorldWater w ) => w.Native && w.World.Rotation == Rotation.Identity;
		return all.Where( w => !Rect( w ) ).Concat( Strips( Strips( all.Where( Rect ), 0 ), 1 ) ).ToArray();
	}

	static IEnumerable<WorldWater> Strips( IEnumerable<WorldWater> source, int axis )
	{
		int other = 1 - axis;
		static float Snap( float v ) => MathF.Round( v * 10 );
		float Start( WorldWater w ) => w.World.Position[axis] - w.Size[axis] * 0.5f;
		float End( WorldWater w ) => w.World.Position[axis] + w.Size[axis] * 0.5f;
		foreach ( var row in source.GroupBy( w => (w.Material, w.World.Position.z,
			Fixed: Snap( w.World.Position[other] ), Width: Snap( w.Size[other] )) ) )
		{
			WorldWater? current = null;
			foreach ( var next in row.OrderBy( Start ) )
			{
				if ( current is { } previous )
				{
					if ( Start( next ) <= End( previous ) + 0.05f )
					{
						float start = Start( previous ), end = Math.Max( End( previous ), End( next ) );
						var size = previous.Size;
						var position = previous.World.Position;
						size[axis] = end - start;
						position[axis] = (start + end) * 0.5f;
						current = previous with { Size = size, World = new( position ) };
						continue;
					}
					yield return previous;
				}
				current = next;
			}
			if ( current.HasValue ) yield return current.Value;
		}
	}
}
