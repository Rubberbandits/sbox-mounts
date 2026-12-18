// Adapted from lztans under the MIT license. See ThirdPartyNotices.txt.
using System;

namespace UnrealEngine5.Archives;

internal sealed partial class Kraken
{
	static int ZigZag( int n ) => (n >> 1) ^ -(n & 1);

	// Huffman lengths and tANS weights share the same run/gap encoding of a sparse alphabet.
	static int[] ReadCodes( ref Bits bits, int count )
	{
		int extra = 0;
		if ( count != 256 )
		{
			int range = 2 * Math.Min( count, 257 - count );
			int width = 0;
			while ( (1 << width) < range ) ++width;
			int cut = (1 << width) - range;
			extra = bits.Read( width - 1 );
			if ( extra >= cut ) extra = (extra << 1) + bits.Read( 1 ) - cut;
		}
		var codes = new int[count + extra];
		for ( int i = 0; i < codes.Length; ++i ) codes[i] = bits.Unary( 255 );
		return codes;
	}

	static int[] ReadSymbols( ref Bits bits, int count, ReadOnlySpan<int> extras )
	{
		var result = new int[count];
		int symbol = 0, pos = 0, i = 0;
		if ( extras.Length % 2 != 0 )
		{
			int width = extras[i++] + 1;
			Require( width <= 8 );
			symbol = (1 << width) + bits.Read( width ) - 1;
		}
		while ( i < extras.Length )
		{
			int runBits = extras[i++], gapBits = extras[i++] + 1;
			Require( runBits <= 8 && gapBits <= 8 );
			int run = (1 << runBits) + bits.Read( runBits );
			Require( run < count - pos );
			while ( run-- > 0 ) result[pos++] = symbol++;
			symbol += (1 << gapBits) + bits.Read( gapBits ) - 1;
		}
		Require( symbol + count - pos <= 256 );
		while ( pos < count ) result[pos++] = symbol++;
		return result;
	}

	static ushort[] HuffmanTable( ref Bits bits )
	{
		// Sparse descriptions preserve symbol order within each code length.
		int[] symbols = new int[256], lengths = new int[256];
		int kind = bits.Read( 2 ), count = 0;
		Require( kind != 3 );
		if ( kind == 2 )
		{
			int k = bits.Read( 2 );
			count = bits.Read( 8 ) + 1;
			var codes = ReadCodes( ref bits, count );
			int predictor = 30;
			for ( int i = 0; i < count; ++i )
			{
				int delta = ZigZag( (codes[i] << k) | bits.Read( k ) );
				lengths[i] = 1 + (predictor >> 2) + delta;
				predictor += delta;
			}
			symbols = ReadSymbols( ref bits, count, codes.AsSpan( count ) );
		}
		else if ( kind == 1 )
		{
			int k = bits.Read( 2 );
			int next = bits.Read( 1 ) == 1 ? 0 : bits.DoubledGamma();
			int predictor = 32;
			while ( next < 256 )
			{
				int run = bits.DoubledGamma();
				Require( next + run <= 256 );
				while ( run-- > 0 )
				{
					int delta = ZigZag( (bits.Unary( 20 >> k ) << k) | bits.Read( k ) );
					int length = ((predictor + 2) >> 2) + delta;
					predictor = length + ((3 * predictor + 2) >> 2);
					symbols[count] = next++;
					lengths[count++] = length;
				}
				if ( next < 256 ) next += bits.DoubledGamma();
			}
			Require( next == 256 );
		}
		else
		{
			count = bits.Read( 8 );
			int width = bits.Read( 3 );
			Require( width <= 4 );
			for ( int i = 0; i < count; ++i )
			{
				symbols[i] = bits.Read( 8 );
				lengths[i] = bits.Read( width ) + 1;
			}
		}

		var table = new ushort[2048];
		int slot = 0;
		for ( int width = 1; width <= 11; ++width )
		{
			for ( int i = 0; i < count; ++i )
			{
				if ( lengths[i] != width ) continue;
				Require( slot < table.Length );
				int code = 0;
				for ( int bit = 0; bit < width; ++bit ) code |= ((slot >> (10 - bit)) & 1) << bit;
				for ( int j = code; j < table.Length; j += 1 << width )
					table[j] = (ushort)(symbols[i] | (width << 8));
				slot += 1 << (11 - width);
			}
		}
		Require( slot == table.Length );
		for ( int i = 0; i < count; ++i ) Require( lengths[i] is >= 1 and <= 11 );
		return table;
	}

	static void Huffman( ReadOnlySpan<byte> src, Span<byte> dst, bool sixStreams )
	{
		var bits = new Bits( src );
		var table = HuffmanTable( ref bits );
		src = src[bits.Used..];
		if ( sixStreams )
		{
			var split = Take( ref src, 3 );
			int size = Little16( split ) | (split[2] << 16);
			int half = (dst.Length + 1) / 2;
			ThreeStreams( Take( ref src, size ), dst[..half], table );
			dst = dst[half..];
		}
		ThreeStreams( src, dst, table );
	}

	static void ThreeStreams( ReadOnlySpan<byte> src, Span<byte> dst, ushort[] table )
	{
		int length = Little16( Take( ref src, 2 ) );
		Require( length <= src.Length );
		var first = new Bits( src[..length], lsb: true );
		src = src[length..];
		var middle = new Bits( src, lsb: true );
		var last = new Bits( src, reverse: true, lsb: true );
		for ( int i = 0; i < dst.Length; ++i )
		{
			ref var bits = ref (i % 3 == 0 ? ref first : ref (i % 3 == 1 ? ref last : ref middle));
			ushort entry = table[bits.Peek( 11 )];
			bits.Skip( entry >> 8 );
			dst[i] = (byte)entry;
		}
		Require( first.Used == length && middle.Used + last.Used == src.Length );
	}
}
