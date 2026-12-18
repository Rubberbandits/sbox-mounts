using System;
using System.IO;

namespace UnrealEngine5.Formats;

internal sealed record AnimationSequence( string Skeleton, float Rate, bool Additive, Transform[][] Frames );

/// <summary>ACL 2.1 compressed transform tracks with variable precision XYZ and dropped quaternion W.</summary>
internal sealed class AclAnimation
{
	readonly byte[] data;
	readonly int tracks, samples, flags, segments, types, constants, ranges, headers, formats;
	readonly int[] animated, constant;
	readonly int[] map;
	readonly Transform[] defaults;
	readonly float rate;
	bool Additive => (flags & 2) == 0;
	bool Stripped => (flags & 1024) != 0;

	static void Require( bool valid )
	{
		if ( !valid ) throw new InvalidDataException( "Invalid ACL track layout." );
	}

	int Int( int offset )
	{
		Require( (uint)offset <= data.Length - 4 );
		return BitConverter.ToInt32( data, offset );
	}
	int Offset( int at )
	{
		int relative = Int( at );
		Require( relative >= 0 && relative <= data.Length - 32 );
		return relative + 32; // Relative to transform_tracks_header
	}
	float Float( int at ) => BitConverter.Int32BitsToSingle( Int( at ) );

	public AclAnimation( byte[] data, int[] trackToBone, Transform[] bindPose )
	{
		this.data = data;
		map = trackToBone;
		Require( data.Length >= 84 && data.Length <= 128 << 20 && Int( 0 ) == data.Length );
		if ( Int( 8 ) != unchecked((int)0xac11ac11) || Int( 12 ) != 0x0c00000a )
			throw new NotSupportedException( "Expected ACL 2.1 transform tracks." );
		tracks = Int( 16 );
		samples = Int( 20 );
		rate = Float( 24 );
		flags = Int( 28 );
		if ( (flags & 0x1fc) != 0x3c ) throw new NotSupportedException( "Unsupported ACL compression settings." );
		Require( tracks > 0 && tracks == map.Length && tracks <= bindPose.Length && samples > 0 &&
			(long)samples * bindPose.Length <= 4_000_000 && rate is > 0 and <= 1000 );
		foreach ( int bone in map ) Require( (uint)bone < bindPose.Length );
		segments = Int( 32 );
		formats = Int( 36 );
		animated = [Int( 40 ), Int( 44 ), Int( 48 )];
		constant = [Int( 52 ), Int( 56 ), Int( 60 )];
		headers = Offset( 68 );
		types = Offset( 72 );
		constants = Offset( 76 );
		ranges = Offset( 80 );
		Require( segments >= 1 && segments <= samples && headers >= 84 && headers + (Stripped ? 20L : 16L) * segments <= types &&
			types + ((tracks + 15) / 16) * (2 + (flags & 1)) * 4 <= constants && constants <= ranges );
		for ( int i = 0; i < 3; ++i )
			Require( (uint)animated[i] <= tracks && (uint)constant[i] <= tracks );
		Require( formats == ((animated[0] + 3) & ~3) + animated[1] + animated[2] );
		defaults = bindPose.AsSpan().ToArray();
		if ( Additive ) Array.Fill( defaults, Transform.Zero.WithScale( 0 ) );
		else if ( (flags & 512) != 0 ) foreach ( int bone in map ) defaults[bone] = Transform.Zero;
	}

	// Rotations use groups of four X, then four Y, then four Z. Vectors are interleaved XYZ.
	Vector3 Triple( int offset, int stride ) => new( Float( offset ), Float( offset + stride ), Float( offset + 2 * stride ) );

	static void Set( ref Transform transform, int component, Vector3 v )
	{
		Require( UnrealSpace.Finite( v ) );
		switch ( component )
		{
			case 0:
				float w = MathF.Sqrt( MathF.Max( 0, 1 - v.LengthSquared ) );
				transform.Rotation = new Rotation( -v.x, v.y, -v.z, w ).Normal;
				break;
			case 1: transform.Position = UnrealSpace.Position( v ); break;
			case 2: transform.Scale = v; break;
		}
	}

	readonly record struct Channel( int Bone, int Component, int Format, int Lane, Vector3 Min, Vector3 Extent );

	Channel[] ReadChannels()
	{
		var channels = new Channel[animated[0] + animated[1] + animated[2]];
		int index = 0, format = 0, c = constants, r = ranges;
		for ( int part = 0; part < 2 + (flags & 1); ++part )
		{
			int aCount = 0, cCount = 0;
			for ( int track = 0; track < tracks; ++track )
			{
				int word = Int( types + 4 * (part * ((tracks + 15) / 16) + track / 16) );
				int type = (word >> (30 - 2 * (track % 16))) & 3;
				if ( type == 0 ) continue;
				bool fixedValue = type == 1;
				int ordinal = fixedValue ? cCount++ : aCount++;
				int count = fixedValue ? constant[part] : animated[part];
				Require( type < 3 && ordinal < count );
				int lane = part == 0 ? ordinal % 4 : 0;
				int stride = part == 0 ? Math.Min( 4, count - ordinal + lane ) : 1;
				if ( fixedValue )
				{
					Set( ref defaults[map[track]], part, Triple( c + lane * 4, stride * 4 ) );
					if ( lane + 1 == stride ) c += stride * 12;
				}
				else
				{
					int at = r + lane * 4;
					channels[index++] = new( map[track], part, format++, lane, Triple( at, stride * 4 ), Triple( at + 12 * stride, stride * 4 ) );
					if ( lane + 1 == stride ) r += stride * 24;
				}
			}
			Require( aCount == animated[part] && cCount == constant[part] );
			if ( part == 0 ) format = (format + 3) & ~3;
		}
		Require( index == channels.Length && c == ranges && r <= Offset( headers + 12 ) );
		return channels;
	}

	// Animated samples are packed MSB first, including unaligned raw IEEE-754 values.
	float ReadValue( ref int bit, int width )
	{
		uint value = 0;
		for ( int left = width; left > 0; )
		{
			int n = Math.Min( 8 - bit % 8, left );
			value = (value << n) | (uint)((data[bit / 8] >> (8 - bit % 8 - n)) & ((1 << n) - 1));
			bit += n;
			left -= n;
		}
		return width == 32 ? BitConverter.Int32BitsToSingle( (int)value ) : value / (float)((1u << width) - 1);
	}

	Vector3 Sample( Channel channel, int width, int table, ref int bit )
	{
		Vector3 value = default;
		if ( width != 0 ) value = new( ReadValue( ref bit, width ), ReadValue( ref bit, width ), ReadValue( ref bit, width ) );
		if ( width == 32 ) return value;
		if ( segments > 1 )
		{
			int step = channel.Component == 0 ? 4 : 1;
			int pos = table + (channel.Format - channel.Lane) * 6 + channel.Lane;
			if ( width == 0 )
			{
				// Constant within this segment. Rotation bytes are transposed, translations/scales little endian.
				float Fixed( int i ) => step == 1 ? BitConverter.ToUInt16( data, pos + i * 2 ) / 65535f :
					(data[pos + i * 8] * 256 + data[pos + i * 8 + 4]) / 65535f;
				value = new( Fixed( 0 ), Fixed( 1 ), Fixed( 2 ) );
			}
			else
			{
				Vector3 Bytes( int i ) => new( data[i], data[i + step], data[i + step * 2] );
				value = (Bytes( pos ) + value * Bytes( pos + 3 * step )) / 255f;
			}
		}
		else Require( width != 0 );
		return channel.Min + value * channel.Extent;
	}

	public AnimationSequence Decode( string skeleton )
	{
		var channels = ReadChannels();
		var frames = new Transform[samples + ((flags >> 30) & 1)][];
		int previous = -1;
		for ( int segment = 0; segment < segments; ++segment )
		{
			int start = segments == 1 ? 0 : Int( 84 + 4 * segment );
			int end = segment == segments - 1 ? samples : Int( 88 + 4 * segment );
			int header = headers + segment * (Stripped ? 20 : 16);
			int bits = Int( header ), format = Offset( header + 12 );
			int table = (format + formats + 1) & ~1;
			int begin = (table + (segments == 1 ? 0 : formats * 6) + 3) & ~3;
			uint mask = Stripped ? (uint)Int( header + 16 ) : uint.MaxValue;
			Require( start >= 0 && (segment != 0 || start == 0) && end > start && end <= samples &&
				(!Stripped || end - start <= 32) && begin <= data.Length && format >= ranges );
			int total = 0;
			foreach ( var channel in channels )
			{
				int width = data[format + channel.Format];
				Require( width <= 31 );
				total += 3 * (width == 31 ? 32 : width);
			}
			Require( bits == total );
			int cursor = begin * 8;
			for ( int frame = start; frame < end; ++frame )
			{
				if ( (mask & (0x80000000u >> (frame - start))) == 0 ) continue;
				Require( cursor <= data.Length * 8 - bits );
				var pose = frames[frame] = defaults.AsSpan().ToArray();
				foreach ( var channel in channels )
				{
					int width = data[format + channel.Format];
					Set( ref pose[channel.Bone], channel.Component, Sample( channel, width == 31 ? 32 : width, table, ref cursor ) );
				}
				Require( previous >= 0 || frame == 0 );
				for ( int i = previous + 1; i < frame; ++i )
				{
					float t = (i - previous) / (float)(frame - previous);
					var interpolated = frames[i] = new Transform[pose.Length];
					for ( int j = 0; j < pose.Length; ++j )
						interpolated[j] = Transform.Lerp( frames[previous][j], pose[j], t, false );
				}
				previous = frame;
			}
		}
		Require( previous == samples - 1 );
		if ( frames.Length > samples ) frames[^1] = frames[0];
		return new( skeleton, rate, Additive, frames );
	}
}
