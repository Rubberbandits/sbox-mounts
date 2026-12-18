// Adapted from lztans under the MIT license. See ThirdPartyNotices.txt.
using System;

namespace UnrealEngine5.Archives;

internal sealed partial class Kraken
{
	// Headers and side streams are MSB first. Huffman and tANS payloads are LSB first.
	// The two ends of a buffer may carry independent streams with byte padding.
	ref struct Bits
	{
		readonly ReadOnlySpan<byte> data;
		readonly bool reverse, lsb;
		int next, available;
		ulong buffer;

		public Bits( ReadOnlySpan<byte> data, bool reverse = false, bool lsb = false )
		{
			this.data = data;
			this.reverse = reverse;
			this.lsb = lsb;
		}

		public readonly int Used => next - available / 8;

		public int Peek( int bits )
		{
			while ( available < bits && next < data.Length )
			{
				byte value = data[reverse ? data.Length - 1 - next : next];
				buffer |= (ulong)value << (lsb ? available : 56 - available);
				available += 8;
				++next;
			}
			return lsb ? (int)(buffer & ((1UL << bits) - 1)) : bits == 0 ? 0 : (int)(buffer >> (64 - bits));
		}

		public void Skip( int bits )
		{
			Require( bits <= available );
			available -= bits;
			buffer = lsb ? buffer >> bits : buffer << bits;
		}

		public int Read( int bits )
		{
			int value = Peek( bits );
			Skip( bits );
			return value;
		}

		public int Unary( int maximum )
		{
			int zeros = 0;
			while ( Read( 1 ) == 0 ) Require( ++zeros <= maximum );
			return zeros;
		}

		public int Gamma( int maximum, int remainder )
		{
			int width = Unary( maximum ) + remainder;
			return (1 << width) + Read( width ) - (1 << remainder);
		}

		public int DoubledGamma()
		{
			int width = Unary( 7 ) + 1;
			return (1 << width) + Read( width ) - 1;
		}
	}

	ReadOnlySpan<byte> ArrayData( ref ReadOnlySpan<byte> src, int limit, int depth = 0 )
	{
		Require( depth <= 24 && src.Length >= 2 );
		int first = Take( ref src, 1 )[0];
		int type = (first >> 4) & 7;
		int size, packed;
		if ( type == 0 )
		{
			size = first >= 128 ? ((first & 15) << 8) + Take( ref src, 1 )[0] :
				(first << 16) + (Take( ref src, 1 )[0] << 8) + Take( ref src, 1 )[0];
			Require( size <= limit && size < 262144 );
			return Take( ref src, size );
		}
		if ( first >= 128 )
		{
			var rest = Take( ref src, 2 );
			int header = ((first & 15) << 16) | (rest[0] << 8) | rest[1];
			packed = header & 1023;
			size = packed + 1 + (header >> 10);
		}
		else
		{
			var rest = Take( ref src, 4 );
			packed = Big24( rest[1..] ) & 0x3ffff;
			size = (((first & 15) << 14) | (rest[0] << 6) | (rest[1] >> 2)) + 1;
		}
		Require( type <= 5 && packed > 0 && packed < size && size <= limit && size <= remainingWork );
		remainingWork -= size;
		var body = Take( ref src, packed );
		var result = new byte[size];
		switch ( type )
		{
			case 1: Tans( body, result ); break;
			case 2: case 4: Huffman( body, result, type == 4 ); break;
			case 3: Rle( body, result, depth + 1 ); break;
			case 5: Combined( body, result, depth + 1 ); break;
		}
		return result;
	}

	void Rle( ReadOnlySpan<byte> src, Span<byte> dst, int depth )
	{
		if ( src.Length == 1 )
		{
			dst.Fill( src[0] );
			return;
		}
		if ( src[0] == 0 ) src = src[1..];
		else
		{
			var literals = ArrayData( ref src, 262144, depth );
			var work = new byte[literals.Length + src.Length];
			literals.CopyTo( work );
			src.CopyTo( work.AsSpan( literals.Length ) );
			src = work;
		}
		byte fill = 0;
		while ( !src.IsEmpty )
		{
			int command = src[^1];
			src = src[..^1];
			int copy, repeat;
			if ( command == 1 )
			{
				fill = Take( ref src, 1 )[0];
				continue;
			}
			if ( command == 0 || command >= 48 )
			{
				copy = ~command & 15;
				repeat = command >> 4;
			}
			else
			{
				Require( !src.IsEmpty );
				int word = command << 8 | src[^1];
				src = src[..^1];
				copy = command >= 16 ? word & 63 : command >= 9 ? 0 : (word - 511) * 64;
				repeat = command >= 16 ? (word - 4096) >> 6 : command >= 9 ? (word - 2303) * 128 : 0;
			}
			Require( copy + repeat <= dst.Length );
			Take( ref src, copy ).CopyTo( dst );
			dst.Slice( copy, repeat ).Fill( fill );
			dst = dst[(copy + repeat)..];
		}
		Require( dst.IsEmpty );
	}

	void Combined( ReadOnlySpan<byte> src, Span<byte> dst, int depth )
	{
		int tag = Take( ref src, 1 )[0];
		Require( (tag & 127) >= 2 );
		if ( tag < 128 || (tag & 63) == 0 )
		{
			int count = tag < 128 ? tag : 1;
			for ( int i = 0; i < count; ++i )
			{
				var part = ArrayData( ref src, dst.Length, depth );
				part.CopyTo( dst );
				dst = dst[part.Length..];
			}
			Require( src.IsEmpty && dst.IsEmpty );
			return;
		}

		// Reassemble intervals taken from several independently coded arrays.
		var parts = new byte[tag & 63][];
		var cursors = new int[parts.Length];
		int remaining = dst.Length;
		for ( int i = 0; i < parts.Length; ++i )
		{
			parts[i] = ArrayData( ref src, remaining, depth ).ToArray();
			remaining -= parts[i].Length;
		}
		Require( remaining == 0 );
		int flags = Little16( Take( ref src, 2 ) );
		bool bundled = (flags & 32768) != 0;
		var indices = ArrayData( ref src, dst.Length, depth );
		Require( !indices.IsEmpty && (indices[^1] & (bundled ? 15 : 255)) == 0 );
		var widths = bundled ? default : ArrayData( ref src, indices.Length - 1, depth );
		Require( bundled || widths.Length == indices.Length - 1 );
		Require( src.Length == (flags & 16383) );
		var front = new Bits( src );
		var back = new Bits( src, reverse: true );
		for ( int i = 0; i < indices.Length - 1; ++i )
		{
			int index = (indices[i] & (bundled ? 15 : 255)) - 1;
			int bits = bundled ? indices[i] >> 4 : widths[i];
			Require( bits <= 16 && (uint)index < parts.Length );
			int length = (1 << bits) + ((i & 1) == 0 ? front.Read( bits ) : back.Read( bits ));
			Require( length <= parts[index].Length - cursors[index] && length <= dst.Length );
			parts[index].AsSpan( cursors[index], length ).CopyTo( dst );
			dst = dst[length..];
			cursors[index] += length;
		}
		Require( dst.IsEmpty );
	}
}
