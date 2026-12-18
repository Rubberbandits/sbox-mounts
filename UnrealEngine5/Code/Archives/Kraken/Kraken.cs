// Managed adaptation of the Kraken format in patodois/lztans. See ThirdPartyNotices.txt.
using System;
using System.IO;

namespace UnrealEngine5.Archives;

/// <summary>One independent UE Oodle Kraken block, up to 256 KiB. No native calls or persistent history.</summary>
internal sealed partial class Kraken
{
	// Account for nested entropy arrays even if they produce very little final output.
	int remainingWork = 16 * 1024 * 1024;

	static void Require( bool condition )
	{
		if ( !condition ) throw new InvalidDataException( "Malformed Kraken block." );
	}

	static ReadOnlySpan<byte> Take( ref ReadOnlySpan<byte> src, int count )
	{
		Require( (uint)count <= src.Length );
		var data = src[..count];
		src = src[count..];
		return data;
	}

	static int Big24( ReadOnlySpan<byte> bytes ) => bytes[0] << 16 | bytes[1] << 8 | bytes[2];
	static int Little16( ReadOnlySpan<byte> bytes ) => bytes[0] | bytes[1] << 8;

	public static void Decode( ReadOnlySpan<byte> src, Span<byte> output )
	{
		Require( output.Length is > 0 and <= 262144 && src.Length >= 2 && (src[0] & 63) == 12 );
		var header = Take( ref src, 2 );
		if ( header[1] != 6 ) throw new NotSupportedException( $"Unsupported Oodle decoder or checksum flags 0x{header[1]:X2}." );
		if ( (header[0] & 64) != 0 )
		{
			Require( src.Length == output.Length );
			src.CopyTo( output );
			return;
		}
		int quantum = Big24( Take( ref src, 3 ) );
		if ( (quantum & 0x3ffff) == 0x3ffff )
		{
			Require( quantum == 0x7ffff && src.Length == 1 );
			output.Fill( src[0] );
			return;
		}
		Require( (quantum & 0x3ffff) + 1 == src.Length );
		var decoder = new Kraken();
		for ( int start = 0; start < output.Length; start += 131072 )
		{
			int size = Math.Min( output.Length - start, 131072 );
			Require( src.Length >= 3 );
			if ( src[0] < 128 )
			{
				var plain = decoder.ArrayData( ref src, size );
				Require( plain.Length == size );
				plain.CopyTo( output[start..] );
				continue;
			}
			int tag = Big24( Take( ref src, 3 ) );
			int mode = (tag >> 19) & 15;
			var body = Take( ref src, tag & 0x7ffff );
			Require( mode <= 1 && body.Length <= size );
			if ( body.Length == size && mode == 0 ) body.CopyTo( output[start..] );
			else decoder.Expand( body, output[..(start + size)], start, mode == 0 );
		}
		Require( src.IsEmpty );
	}

	void Expand( ReadOnlySpan<byte> src, Span<byte> dst, int start, bool delta )
	{
		int size = dst.Length - start, pos = start;
		if ( start == 0 )
		{
			Require( size >= 8 );
			Take( ref src, 8 ).CopyTo( dst );
			pos = 8;
		}
		Require( !src.IsEmpty && src[0] < 128 );
		var literals = ArrayData( ref src, size );
		var commands = ArrayData( ref src, size );
		Require( !src.IsEmpty );
		int scale = src[0] >= 128 ? Take( ref src, 1 )[0] - 127 : 0;
		var codes = ArrayData( ref src, commands.Length );
		var low = scale >= 2 ? ArrayData( ref src, codes.Length ) : default;
		Require( scale < 2 || low.Length == codes.Length );
		var lengths = ArrayData( ref src, size / 4 );
		var offsets = new int[codes.Length];
		var runs = new int[lengths.Length];
		DecodeNumbers( src, codes, scale, low, lengths, offsets, runs );

		// A command selects a literal run, a match length and one of three recent distances or a new distance.
		int a = 8, b = 8, c = 8, nextOffset = 0, nextRun = 0;
		foreach ( byte command in commands )
		{
			int literalCount = command & 3;
			if ( literalCount == 3 )
			{
				Require( nextRun < runs.Length );
				literalCount = runs[nextRun++];
			}
			Literals( ref literals, dst, ref pos, literalCount, delta ? a : 0 );
			switch ( command >> 6 )
			{
				case 1: (a, b) = (b, a); break;
				case 2: (a, b, c) = (c, a, b); break;
				case 3:
					Require( nextOffset < offsets.Length );
					(a, b, c) = (offsets[nextOffset++], a, b);
					break;
			}
			int match = 2 + ((command >> 2) & 15);
			if ( match == 17 )
			{
				Require( nextRun < runs.Length );
				match = 14 + runs[nextRun++];
			}
			Require( a > 0 && a <= pos && match <= dst.Length - pos && (a >= 8 || match <= a) );
			// Overlapping matches read bytes just written.
			for ( int i = 0; i < match; ++i, ++pos ) dst[pos] = dst[pos - a];
		}
		Literals( ref literals, dst, ref pos, dst.Length - pos, delta ? a : 0 );
		Require( literals.IsEmpty && nextOffset == offsets.Length && nextRun == runs.Length );
	}

	static void Literals( ref ReadOnlySpan<byte> src, Span<byte> dst, ref int pos, int count, int distance )
	{
		Require( count <= dst.Length - pos && distance <= pos );
		var run = Take( ref src, count );
		if ( distance == 0 ) run.CopyTo( dst[pos..] );
		else
		{
			Require( distance >= 8 || count <= distance );
			for ( int i = 0; i < count; ++i ) dst[pos + i] = (byte)(run[i] + dst[pos + i - distance]);
		}
		pos += count;
	}

	static void DecodeNumbers( ReadOnlySpan<byte> src, ReadOnlySpan<byte> codes, int scale, ReadOnlySpan<byte> low,
		ReadOnlySpan<byte> lengths, int[] offsets, int[] runs )
	{
		var front = new Bits( src );
		var back = new Bits( src, reverse: true );
		int count = back.Gamma( 10, 0 );
		Require( count <= 512 && count <= lengths.Length );
		for ( int i = 0; i < codes.Length; ++i )
		{
			ref var r = ref ((i & 1) == 0 ? ref front : ref back);
			int code = codes[i];
			long distance;
			if ( scale != 0 )
			{
				int bits = code >> 3;
				Require( bits <= 26 );
				long value = ((8L + (code & 7)) << bits) + r.Read( bits ) - 8;
				distance = value * scale + (scale >= 2 ? low[i] : 0);
			}
			else if ( code < 240 )
			{
				int bits = (code >> 4) + 4;
				distance = ((1 << bits) + r.Read( bits )) * 16 + (code & 15) - 248;
			}
			else
			{
				// The long-distance form is outside a 256 KiB independent block.
				throw new InvalidDataException( "Kraken distance outside block." );
			}
			Require( distance is > 0 and <= 262144 );
			offsets[i] = (int)distance;
		}
		int extra = 0;
		for ( int i = 0; i < lengths.Length; ++i )
		{
			runs[i] = lengths[i] + 3;
			if ( lengths[i] != 255 ) continue;
			Require( extra < count );
			runs[i] += (extra++ & 1) == 0 ? front.Gamma( 12, 6 ) : back.Gamma( 12, 6 );
		}
		Require( extra == count && front.Used + back.Used == src.Length );
	}
}
