using System;
using System.Buffers.Binary;
using System.IO;

namespace UnrealEngine5.Formats;

/// <summary>Rebuild modern Wwise Vorbis WEMs as Ogg streams without re-encoding the audio.
/// Based on ww2ogg-core's packet and codebook format. See ThirdPartyNotices.txt.</summary>
internal static class WwiseVorbis
{
	static void Require( bool valid )
	{
		if ( !valid ) throw new InvalidDataException( "Invalid Wwise Vorbis stream." );
	}

	public static CookedSound Convert( ReadOnlySpan<byte> file, byte[] books )
	{
		Require( file.Length >= 12 && file.StartsWith( "RIFF"u8 ) && file[8..].StartsWith( "WAVE"u8 ) );
		int size = BitConverter.ToInt32( file[4..] );
		Require( size >= 4 && size <= file.Length - 8 );
		ReadOnlySpan<byte> fmt = default, data = default;
		for ( int pos = 12; pos <= size; )
		{
			int length = BitConverter.ToInt32( file[(pos + 4)..] );
			Require( length >= 0 && length <= size - pos );
			var chunk = file.Slice( pos + 8, length );
			if ( file[pos..].StartsWith( "fmt "u8 ) ) fmt = chunk;
			if ( file[pos..].StartsWith( "data"u8 ) ) data = chunk;
			pos += 8 + length;
		}
		if ( fmt.Length != 66 || BitConverter.ToUInt16( fmt ) != 0xffff )
			throw new NotSupportedException( "Expected a Wwise 0x42 Vorbis format chunk." );

		int channels = BitConverter.ToUInt16( fmt[2..] ), rate = BitConverter.ToInt32( fmt[4..] );
		int samples = BitConverter.ToInt32( fmt[24..] ), signal = BitConverter.ToInt32( fmt[28..] );
		bool modified = signal is not (0x4a or 0x4b or 0x69 or 0x70);
		int setup = BitConverter.ToInt32( fmt[40..] ), audio = BitConverter.ToInt32( fmt[44..] );
		int small = fmt[64], large = fmt[65];
		if ( channels is not (1 or 2) || rate is < 8000 or > 192000 )
			throw new NotSupportedException( "Unsupported Wwise channel count or sample rate." );
		Require( samples > 0 &&
			small >= 6 && small <= large && large <= 13 && audio < data.Length && setup < audio );
		var header = Packet( data, setup );
		Require( setup + 2 + header.Length == audio );
		var setupPacket = Setup( header, books, channels, out var modes );
		using var stream = new MemoryStream();
		var ogg = new Ogg( stream );
		using var packet = new MemoryStream();
		using var w = new BinaryWriter( packet );
		w.Write( "\x01vorbis"u8 ); w.Write( 0 ); w.Write( (byte)channels ); w.Write( rate );
		w.Write( 0 ); w.Write( 0 ); w.Write( 0 ); w.Write( (byte)(small | (large << 4)) ); w.Write( (byte)1 );
		ogg.Page( packet.ToArray(), 0, 2 );
		packet.SetLength( 0 );
		w.Write( "\x03vorbis"u8 ); w.Write( 5 ); w.Write( "s&box"u8 ); w.Write( 0 ); w.Write( (byte)1 );
		ogg.Page( packet.ToArray(), 0, 0 );
		ogg.Page( setupPacket, 0, 0 );

		int width = Bits( modes.Length - 1 );
		bool Long( int first )
		{
			int mode = (first >> (modified ? 0 : 1)) & ((1 << width) - 1);
			Require( mode < modes.Length );
			return modes[mode];
		}
		bool previousLong = false;
		int previous = 0;
		long granule = 0;
		while ( audio < data.Length )
		{
			var body = Packet( data, audio );
			audio += 2 + body.Length;
			bool last = audio == data.Length, currentLong = Long( body[0] );
			int block = 1 << (currentLong ? large : small);
			if ( previous != 0 ) granule += (previous + block) / 4;
			if ( modified )
			{
				var bits = new Writer( body.Length + 1 );
				bits.Put( 0, 1 );
				bits.Put( body[0], width );
				if ( currentLong )
				{
					bits.Put( previousLong ? 1 : 0, 1 );
					bits.Put( !last && Long( Packet( data, audio )[0] ) ? 1 : 0, 1 );
				}
				bits.Put( body[0] >> width, 8 - width );
				foreach ( byte value in body[1..] ) bits.Put( value, 8 );
				body = bits.Result;
			}
			ogg.Page( body, last ? samples : Math.Min( granule, samples ), last ? 4 : 0 );
			previous = block;
			previousLong = currentLong;
		}
		return new( SoundEncoding.Vorbis, stream.ToArray(), channels, rate );
	}

	static ReadOnlySpan<byte> Packet( ReadOnlySpan<byte> data, int at )
	{
		Require( at >= 0 && at <= data.Length - 2 );
		int n = BitConverter.ToUInt16( data[at..] );
		Require( n > 0 && n <= data.Length - at - 2 );
		return data.Slice( at + 2, n );
	}

	static int Bits( int n )
	{
		int width = 0;
		while ( n > 0 ) { n >>= 1; ++width; }
		return width;
	}

	// Read Wwise LSB-first fields and preserve the ordinary Vorbis fields bit for bit.
	sealed class Reader( byte[] data, Writer output )
	{
		int cursor;
		public int Get( int width )
		{
			Require( cursor + width <= data.Length * 8 );
			int value = 0;
			for ( int i = 0; i < width; ++i, ++cursor ) value |= ((data[cursor / 8] >> (cursor % 8)) & 1) << i;
			return value;
		}
		public int Copy( int width )
		{
			int value = Get( width );
			output.Put( value, width );
			return value;
		}
	}

	sealed class Writer( int capacity )
	{
		readonly byte[] data = new byte[capacity];
		int cursor;
		public ReadOnlySpan<byte> Result => data.AsSpan( 0, (cursor + 7) / 8 );
		public void Put( int value, int width )
		{
			Require( cursor + width <= data.Length * 8 );
			while ( width > 0 )
			{
				int shift = cursor % 8, n = Math.Min( 8 - shift, width );
				data[cursor / 8] |= (byte)((value & ((1 << n) - 1)) << shift);
				cursor += n;
				value >>= n;
				width -= n;
			}
		}
	}

	static void Codebook( Writer w, byte[] books, int id )
	{
		Require( books.Length >= 8 );
		int table = BitConverter.ToInt32( books, books.Length - 4 );
		Require( table > 0 && table <= books.Length - (id + 2) * 4 );
		int start = BitConverter.ToInt32( books, table + id * 4 ), end = BitConverter.ToInt32( books, table + id * 4 + 4 );
		Require( start >= 0 && start < end && end <= table );
		var r = new Reader( books[start..end], w );
		int dimensions = r.Get( 4 ), entries = r.Get( 14 );
		Require( dimensions > 0 && entries > 0 );
		w.Put( 0x564342, 24 ); w.Put( dimensions, 16 ); w.Put( entries, 24 );
		if ( r.Copy( 1 ) != 0 )
		{
			r.Copy( 5 );
			for ( int left = entries; left > 0; ) left -= r.Copy( Bits( left ) );
		}
		else
		{
			int width = r.Get( 3 );
			bool sparse = r.Copy( 1 ) != 0;
			for ( int i = 0; i < entries; ++i )
				if ( !sparse || r.Copy( 1 ) != 0 ) w.Put( r.Get( width ), 5 );
		}
		int type = r.Get( 1 );
		w.Put( type, 4 );
		if ( type == 0 ) return;
		r.Copy( 32 ); r.Copy( 32 );
		int length = r.Copy( 4 ) + 1;
		r.Copy( 1 );
		int values = (int)Math.Pow( entries, 1.0 / dimensions );
		while ( Math.Pow( values + 1, dimensions ) <= entries ) ++values;
		for ( int i = 0; i < values; ++i ) r.Copy( length );
	}

	static byte[] Setup( ReadOnlySpan<byte> packet, byte[] books, int channels, out bool[] modes )
	{
		var w = new Writer( 65024 );
		var r = new Reader( packet.ToArray(), w );
		foreach ( byte value in "\x05vorbis"u8 ) w.Put( value, 8 );
		int count = r.Copy( 8 ) + 1;
		for ( int i = 0; i < count; ++i ) Codebook( w, books, r.Get( 10 ) );
		w.Put( 0, 22 ); // One time domain transform of type zero
		int floors = r.Copy( 6 ) + 1;
		for ( int i = 0; i < floors; ++i )
		{
			w.Put( 1, 16 );
			var partitions = new int[r.Copy( 5 )];
			int max = -1;
			for ( int j = 0; j < partitions.Length; ++j ) max = Math.Max( max, partitions[j] = r.Copy( 4 ) );
			var dims = new int[max + 1];
			for ( int j = 0; j <= max; ++j )
			{
				dims[j] = r.Copy( 3 ) + 1;
				int subclasses = r.Copy( 2 );
				if ( subclasses > 0 ) Require( r.Copy( 8 ) < count );
				for ( int k = 0; k < 1 << subclasses; ++k ) Require( r.Copy( 8 ) <= count );
			}
			r.Copy( 2 );
			int range = r.Copy( 4 );
			foreach ( int part in partitions ) for ( int j = 0; j < dims[part]; ++j ) r.Copy( range );
		}
		int residues = r.Copy( 6 ) + 1;
		for ( int i = 0; i < residues; ++i )
		{
			int type = r.Get( 2 );
			Require( type <= 2 );
			w.Put( type, 16 );
			r.Copy( 24 ); r.Copy( 24 ); r.Copy( 24 );
			var cascade = new int[r.Copy( 6 ) + 1];
			Require( r.Copy( 8 ) < count );
			for ( int j = 0; j < cascade.Length; ++j ) cascade[j] = r.Copy( 3 ) | (r.Copy( 1 ) == 0 ? 0 : r.Copy( 5 ) << 3);
			foreach ( int mask in cascade )
				for ( int j = 0; j < 8; ++j ) if ( (mask & (1 << j)) != 0 ) Require( r.Copy( 8 ) < count );
		}
		int mappings = r.Copy( 6 ) + 1;
		for ( int i = 0; i < mappings; ++i )
		{
			w.Put( 0, 16 );
			int maps = r.Copy( 1 ) == 0 ? 1 : r.Copy( 4 ) + 1;
			if ( r.Copy( 1 ) != 0 )
			{
				int steps = r.Copy( 8 ) + 1;
				for ( int j = 0; j < steps; ++j ) Require( channels == 2 && r.Copy( 1 ) != r.Copy( 1 ) );
			}
			Require( r.Copy( 2 ) == 0 );
			if ( maps > 1 ) for ( int j = 0; j < channels; ++j ) Require( r.Copy( 4 ) < maps );
			for ( int j = 0; j < maps; ++j ) Require( r.Copy( 8 ) == 0 && r.Copy( 8 ) < floors && r.Copy( 8 ) < residues );
		}
		modes = new bool[r.Copy( 6 ) + 1];
		for ( int i = 0; i < modes.Length; ++i )
		{
			modes[i] = r.Copy( 1 ) != 0;
			w.Put( 0, 32 );
			Require( r.Copy( 8 ) < mappings );
		}
		w.Put( 1, 1 );
		return w.Result.ToArray();
	}

	sealed class Ogg( Stream output )
	{
		int sequence;
		public void Page( ReadOnlySpan<byte> packet, long granule, int flags )
		{
			int segments = packet.Length / 255 + 1;
			Require( segments <= 255 && output.Length < 256 << 20 );
			var page = new byte[27 + segments + packet.Length];
			"OggS"u8.CopyTo( page );
			page[5] = (byte)flags;
			BinaryPrimitives.WriteInt64LittleEndian( page.AsSpan( 6 ), granule );
			page[14] = 1;
			BinaryPrimitives.WriteInt32LittleEndian( page.AsSpan( 18 ), sequence++ );
			page[26] = (byte)segments;
			page.AsSpan( 27, segments - 1 ).Fill( 255 );
			page[26 + segments] = (byte)(packet.Length % 255);
			packet.CopyTo( page.AsSpan( 27 + segments ) );
			uint crc = 0;
			foreach ( byte b in page )
			{
				crc ^= (uint)b << 24;
				for ( int j = 0; j < 8; ++j ) crc = (crc << 1) ^ ((crc >> 31) * 0x04c11db7u);
			}
			BinaryPrimitives.WriteUInt32LittleEndian( page.AsSpan( 22 ), crc );
			output.Write( page );
		}
	}
}
