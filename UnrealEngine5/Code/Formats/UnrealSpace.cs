using System;
using System.IO;

namespace UnrealEngine5.Formats;

/// <summary>UE centimetres, X forward/Y right/Z up to s&amp;box inches, X forward/Y left/Z up.</summary>
internal static class UnrealSpace
{
	public const float InchesPerCm = 1f / 2.54f;
	public static Vector3 Direction( Vector3 v ) => new( v.x, -v.y, v.z );
	public static Vector3 Position( Vector3 v ) => Direction( v ) * InchesPerCm;

	// Adapted from Braxnet's ScenePrefabBuilder. Native buffers never pass through the FBX axis swap.
	public static Transform Convert( Vector3 position, Rotation rotation, Vector3 scale )
	{
		var q = new Rotation( -rotation.x, rotation.y, -rotation.z, rotation.w );
		float lengthSquared = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
		if ( !float.IsFinite( lengthSquared ) || lengthSquared < 1e-12f || !Finite( position ) || !Finite( scale ) )
			throw new InvalidDataException( "Invalid UE transform." );
		return new( Position( position ), q.Normal, scale );
	}

	public static bool Finite( Vector3 v ) => float.IsFinite( v.x ) && float.IsFinite( v.y ) && float.IsFinite( v.z );

	// Serialized FTransform, not padded in-memory FTransform. UE5 large-world transforms use doubles.
	public static Transform ReadTransform( BinaryReader reader, bool useDoubles = true )
	{
		float Value() => useDoubles ? (float)reader.ReadDouble() : reader.ReadSingle();
		var q = new Rotation( Value(), Value(), Value(), Value() );
		var p = new Vector3( Value(), Value(), Value() );
		return Convert( p, q, new( Value(), Value(), Value() ) );
	}

	// Factor signed scale into a rotation, positive scale and (for odd reflections) an X-mirrored model.
	public static Transform ResolveScale( Transform transform, out bool mirrorX )
	{
		var s = transform.Scale;
		bool y = s.y < 0, z = s.z < 0;
		mirrorX = (s.x < 0) ^ y ^ z;
		if ( y || z )
		{
			Rotation halfTurn = (y, z) switch
			{
				(true, true ) => new( 1, 0, 0, 0 ),
				(true, false ) => new( 0, 0, 1, 0 ),
				_ => new( 0, 1, 0, 0 )
			};
			transform.Rotation *= halfTurn;
		}
		transform.Scale = s.Abs();
		return transform;
	}
}
