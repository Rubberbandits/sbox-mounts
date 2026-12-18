using Sandbox;
using System;
using System.IO;

namespace UnrealEngine5.Formats;

internal static class WorldTransform
{
	public static Vector3 Vector( BinaryReader r ) => new( (float)r.ReadDouble(), (float)r.ReadDouble(), (float)r.ReadDouble() );

	// FRotator may retain the winding from editor operations. Some cooked
	// components have over 1,450 turns of yaw. Remove complete turns while
	// still in double precision, before converting to s&box's float angles.
	public static Vector3 Rotator( BinaryReader r )
	{
		static float Degrees( double value )
		{
			// Keep a corruption guard on the serialized value as well as the
			// existing checks on the final position, orientation and scale.
			if ( !double.IsFinite( value ) || Math.Abs( value ) > 2048 * 360 )
				throw new InvalidDataException( "Invalid world component rotation." );
			return (float)(value % 360);
		}
		return new( Degrees( r.ReadDouble() ), Degrees( r.ReadDouble() ), Degrees( r.ReadDouble() ) );
	}

	// UE FRotator serializes pitch, yaw, roll in degrees. Reflect Y as for the vertex buffers.
	public static Transform Relative( Vector3 cm, Vector3 angles, Vector3 scale )
	{
		if ( !UnrealSpace.Finite( cm ) || !UnrealSpace.Finite( angles ) || !UnrealSpace.Finite( scale ) ||
			cm.Length > 3000000 || angles.Length > 100000 || scale.Length > 5000 )
			throw new InvalidDataException( "Invalid world component transform." );
		return new( UnrealSpace.Position( cm ), Rotation.From( -angles.x, -angles.y, angles.z ), scale );
	}

	// STALKER 2's 40-byte cooked instance matrix uses three half4 basis rows, then a float4 translation.
	public static bool Instance( ReadOnlySpan<byte> data, out Transform result )
	{
		result = default;
		if ( data.Length < 40 || BitConverter.ToSingle( data[36..] ) != 1 ) return false;
		static float HalfValue( ReadOnlySpan<byte> v ) => (float)BitConverter.UInt16BitsToHalf( BitConverter.ToUInt16( v ) );
		static Vector3 Axis( ReadOnlySpan<byte> v ) => new( HalfValue( v ), -HalfValue( v[2..] ), HalfValue( v[4..] ) );
		var x = Axis( data );
		var y = -Axis( data[8..] );
		var z = Axis( data[16..] );
		var position = new Vector3( BitConverter.ToSingle( data[24..] ), BitConverter.ToSingle( data[28..] ), BitConverter.ToSingle( data[32..] ) );
		var scale = new Vector3( x.Length, y.Length, z.Length );
		if ( !UnrealSpace.Finite( position ) || !UnrealSpace.Finite( scale ) || position.Length > 3000000 ||
			scale.Length > 5000 || scale.x < 0.00001f || scale.y < 0.00001f || scale.z < 0.00001f ) return false;
		x /= scale.x;
		y /= scale.y;
		z /= scale.z;
		float determinant = Vector3.Dot( Vector3.Cross( x, y ), z );
		if ( MathF.Abs( determinant ) < 0.98f ) return false;
		if ( determinant < 0 ) { scale.x = -scale.x; x = -x; }
		result = new( UnrealSpace.Position( position ), Rotation.LookAt( x, z ), scale );
		return true;
	}
}
