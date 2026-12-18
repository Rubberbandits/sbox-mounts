using System;
using System.IO;

namespace UnrealEngine5.Formats;

/// <summary>UE's legacy per-track compression. Translation and rotation offsets alternate, followed by scale offsets.</summary>
internal static class PerTrackAnimation
{
	public static AnimationSequence Decode( byte[] bytes, int[] map, Transform[] bindPose, string skeleton, int count, float duration )
	{
		float rate = count == 1 ? 30 : (count - 1) / duration;
		if ( count <= 0 || (long)count * bindPose.Length > 4_000_000 || rate is not (> 0 and <= 1000) || bytes.Length < map.Length * 12 )
			throw new InvalidDataException( "Invalid per-track animation dimensions." );
		var frames = new Transform[count][];
		for ( int f = 0; f < count; ++f ) frames[f] = bindPose.AsSpan().ToArray();

		using var r = new BinaryReader( new MemoryStream( bytes, false ) );
		for ( int i = 0; i < map.Length; ++i )
		{
			int at = map[i];
			for ( int part = 0; part < 3; ++part )
			{
				int index = part == 2 ? 2 * map.Length + i : 2 * i + part;
				int offset = BitConverter.ToInt32( bytes, index * 4 );
				if ( offset == -1 )
				{
					foreach ( var frame in frames ) Assign( ref frame[at], part, Transform.Zero );
					continue;
				}
				if ( offset < 0 || offset > bytes.Length - 12 * map.Length - 4 )
					throw new InvalidDataException( "Invalid animation track offset." );
				r.BaseStream.Position = 12 * map.Length + offset;
				var (keys, times) = ReadKeys( r, part, count );
				int key = 0;
				for ( int f = 0; f < count; ++f )
				{
					while ( key + 1 < keys.Length && times[key + 1] <= f ) ++key;
					var pose = keys[key];
					if ( key + 1 < keys.Length && f > times[key] )
						pose = Transform.Lerp( pose, keys[key + 1], (f - times[key]) / (times[key + 1] - times[key]), false );
					Assign( ref frames[f][at], part, pose );
				}
			}
		}
		return new( skeleton, rate, false, frames );
	}

	static void Assign( ref Transform pose, int part, Transform key )
	{
		if ( part == 0 ) pose.Position = key.Position;
		else if ( part == 1 ) pose.Rotation = key.Rotation;
		else pose.Scale = key.Scale;
	}

	static (Transform[], float[]) ReadKeys( BinaryReader r, int part, int count )
	{
		uint header = r.ReadUInt32();
		int format = (int)(header >> 28), mask = (int)(header >> 24) & 7, n = (int)(header & 0xffffff);
		if ( n < 1 || n > count ) throw new InvalidDataException( "Invalid animation key count." );
		bool timed = (header & 0x08000000) != 0;
		var keys = new Transform[n];
		var times = new float[n];
		Vector3 min = default, range = default;
		if ( format == 3 && part != 1 )
		{
			for ( int i = 0; i < 3; ++i )
				if ( (mask & (1 << i)) != 0 ) { min[i] = r.ReadSingle(); range[i] = r.ReadSingle(); }
		}
		else if ( format is 0 or 1 && (mask == 0 || part == 1) ) mask = 7;
		else if ( format is not (0 or 1 or 2) ) throw new NotSupportedException( $"Animation component {part} format {format}." );

		for ( int key = 0; key < n; ++key )
		{
			Vector3 v = default;
			if ( format == 3 )
			{
				uint packed = r.ReadUInt32();
				v = new( ((packed & 1023) - 511f) / 511f, (((packed >> 10) & 2047) - 1023f) / 1023f, ((packed >> 21) - 1023f) / 1023f );
				v = min + v * range;
			}
			else
			{
				for ( int i = 0; i < 3; ++i )
					if ( (mask & (1 << i)) != 0 )
						v[i] = format != 2 ? r.ReadSingle() : part == 1 ? (r.ReadUInt16() - 32767) / 32767f : r.ReadUInt16() - 255;
			}
			if ( !UnrealSpace.Finite( v ) ) throw new InvalidDataException( "Non-finite animation key." );
			var transform = Transform.Zero;
			if ( part == 0 ) transform.Position = UnrealSpace.Position( v );
			else if ( part == 1 ) transform.Rotation = new Rotation( -v.x, v.y, -v.z, MathF.Sqrt( MathF.Max( 0, 1 - v.LengthSquared ) ) ).Normal;
			else transform.Scale = v;
			keys[key] = transform;
		}
		r.BaseStream.Position = (r.BaseStream.Position + 3) & ~3L;
		if ( n > 1 )
			for ( int i = 0; i < n; ++i )
			{
				times[i] = timed ? (count < 256 ? r.ReadByte() : r.ReadUInt16()) : (float)i * (count - 1) / (n - 1);
				if ( times[i] >= count || (i != 0 && times[i] <= times[i - 1]) ) throw new InvalidDataException( "Invalid animation key time." );
			}
		return (keys, times);
	}
}
