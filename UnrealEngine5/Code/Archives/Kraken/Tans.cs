// Adapted from lztans under the MIT license. See ThirdPartyNotices.txt.
using System;

namespace UnrealEngine5.Archives;

internal sealed partial class Kraken
{
	readonly record struct State( byte Symbol, int Bits, int Base );

	static int[] Weights( ref Bits bits, int width )
	{
		int remaining = 1 << width;
		var weights = new int[256];
		if ( bits.Read( 1 ) == 0 )
		{
			int count = bits.Read( 3 ) + 1, deltaBits = bits.Read( 4 );
			Require( deltaBits > 0 && deltaBits <= width );
			int weight = 0;
			for ( int i = 0; i < count; ++i )
			{
				int symbol = bits.Read( 8 );
				weight += bits.Read( deltaBits );
				Require( weights[symbol] == 0 && weight > 0 );
				weights[symbol] = weight;
				remaining -= weight;
			}
			int last = bits.Read( 8 );
			Require( weights[last] == 0 && remaining >= weight && remaining > 1 );
			weights[last] = remaining;
		}
		else
		{
			int shift = bits.Read( 3 ), count = bits.Read( 8 ) + 1;
			Require( count >= 2 );
			var codes = ReadCodes( ref bits, count );
			var symbols = ReadSymbols( ref bits, count, codes.AsSpan( count ) );
			int predictor = 6;
			for ( int i = 0; i < count; ++i )
			{
				int n = codes[i] + shift;
				Require( n <= 15 );
				int value = (1 << n) + bits.Read( n ) - (1 << shift);
				int mean = predictor >> 2;
				if ( value <= mean * 2 ) value = mean + ZigZag( value );
				predictor += Math.Min( value, 2 * mean ) - mean;
				Require( value >= 0 && value < remaining );
				weights[symbols[i]] = value + 1;
				remaining -= value + 1;
			}
			Require( remaining == 0 );
		}
		return weights;
	}

	static State[] StateTable( int[] weights, int width )
	{
		int size = 1 << width;
		var table = new State[size];
		int single = size;
		foreach ( int w in weights ) if ( w == 1 ) --single;
		// Singleton symbols occupy the tail. Distribute the others round-robin across four regions.
		int[] cursor = new int[4];
		for ( int i = 1; i < 4; ++i ) cursor[i] = (single / 4) * i + Math.Min( single % 4, i );
		int total = 0;
		for ( int sym = 0; sym < weights.Length; ++sym )
		{
			int weight = weights[sym];
			if ( weight == 0 ) continue;
			if ( weight == 1 )
			{
				table[single++] = new( (byte)sym, width, 0 );
				continue;
			}
			int value = weight;
			for ( int lane = 0; lane < 4; ++lane )
			{
				for ( int i = (lane - total) & 3; i < weight; i += 4 )
				{
					int bits = 0;
					while ( (value << bits) < size ) ++bits;
					table[cursor[lane]++] = new( (byte)sym, bits, (value << bits) - size );
					++value;
				}
			}
			total += weight;
		}
		return table;
	}

	static void Tans( ReadOnlySpan<byte> src, Span<byte> dst )
	{
		var header = new Bits( src );
		Require( dst.Length >= 5 && src.Length >= 8 && header.Read( 1 ) == 0 );
		int width = header.Read( 2 ) + 8;
		var table = StateTable( Weights( ref header, width ), width );
		src = src[header.Used..];
		var front = new Bits( src, lsb: true );
		var back = new Bits( src, reverse: true, lsb: true );
		var states = new int[5];
		for ( int i = 0; i < 5; ++i ) states[i] = (i & 1) == 0 ? front.Read( width ) : back.Read( width );
		for ( int i = 0; i < dst.Length - 5; ++i )
		{
			int lane = i % 5;
			var entry = table[states[lane]];
			dst[i] = entry.Symbol;
			states[lane] = entry.Base + (i % 10 < 5 ? front.Read( entry.Bits ) : back.Read( entry.Bits ));
		}
		for ( int i = 0; i < 5; ++i )
		{
			Require( states[i] <= 255 );
			dst[dst.Length - 5 + i] = (byte)states[i];
		}
		Require( front.Used + back.Used == src.Length );
	}
}
