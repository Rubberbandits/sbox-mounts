using Sandbox;
using System;
using System.IO;

namespace UnrealEngine5.Formats;

internal sealed partial record CookedTexture
{
	readonly record struct TileMap( int Columns, int Rows, int[] Addresses, int[] Offsets )
	{
		public int Tile( int x, int y )
		{
			// The low bits interleave X and Y in Morton order. Rectangular levels may have gaps.
			int address = 0;
			for ( int i = 0; (x | y) != 0; i += 2, x >>= 1, y >>= 1 )
				address |= ((x & 1) | ((y & 1) << 1)) << i;
			int lo = 0, hi = Addresses.Length;
			while ( lo < hi )
			{
				int mid = (lo + hi) / 2;
				if ( Addresses[mid] <= address ) lo = mid + 1;
				else hi = mid;
			}
			if ( lo == 0 || Offsets[lo - 1] < -1 ) throw new InvalidDataException( "Invalid virtual texture tile." );
			if ( Offsets[lo - 1] == -1 ) return -1; // Unpopulated UDIM region
			return checked(Offsets[lo - 1] + address - Addresses[lo - 1]);
		}
	}

	static CookedTexture ReadVirtual( BinaryReader r, BulkSource bulk, (ImageFormat Format, int Block, int Bytes) layout, int maxDimension )
	{
		if ( !r.Bool32() || r.ReadInt32() != 1 )
			throw new NotSupportedException( "Expected a single cooked virtual layer." );
		// UDIM block counts affect material UV scaling. The physical atlas dimensions follow below.
		if ( r.Count( 1024 ) == 0 || r.Count( 1024 ) == 0 ) throw new InvalidDataException( "Invalid UDIM grid." );
		int tile = r.Count( 4096 ), border = r.Count( 256 );
		if ( tile < 16 || tile % layout.Block != 0 || border % layout.Block != 0 || r.ReadInt32() != 1 )
			throw new NotSupportedException( "Unsupported virtual tile alignment." );
		int stride = r.Count( MaxBytes );
		int pitch = (tile + 2 * border) / layout.Block;
		if ( stride != (long)pitch * pitch * layout.Bytes ) throw new InvalidDataException( "Virtual tile stride mismatch." );
		int count = r.Count( 17 ), width = r.Count( 65536 ), height = r.Count( 65536 );
		if ( count == 0 || width == 0 || height == 0 || count > 1 && Math.Max( width, height ) <= (1 << (count - 2)) )
			throw new InvalidDataException( "Invalid virtual mip dimensions." );

		int[] Table( int limit )
		{
			int n = r.Count( limit );
			r.RequireBytes( n * 4L );
			var values = new int[n];
			for ( int i = 0; i < n; ++i ) values[i] = r.ReadInt32();
			return values;
		}

		var indices = Table( count );
		var bases = Table( count );
		if ( indices.Length != count || bases.Length != count || r.ReadInt32() != count )
			throw new NotSupportedException( "Expected UE5 virtual tile tables." );
		var maps = new TileMap[count];
		var starts = new int[count];
		// Some rectangular atlases mark a stripped tail with -1. Always keep
		// the smallest resident level even if the requested limit is smaller.
		int resident = count;
		while ( resident > 0 && bases[resident - 1] == -1 ) --resident;
		if ( resident == 0 ) throw new InvalidDataException( "Virtual texture has no resident mips." );
		int first = 0, total = 0;
		while ( first + 1 < resident && (Math.Max( width, height ) >> first) > maxDimension ) first++;
		if ( (Math.Max( width, height ) >> first) > 16384 ) throw new InvalidDataException( "Virtual mip too large." );
		for ( int i = 0; i < count; ++i )
		{
			int cols = r.Count( 1024 ), rows = r.Count( 1024 );
			r.ReadUInt32(); // Morton address limit
			int w = Math.Max( 1, width >> i ), h = Math.Max( 1, height >> i );
			if ( cols != (w + tile - 1) / tile || rows != (h + tile - 1) / tile )
				throw new InvalidDataException( "Invalid virtual tile grid." );
			int[] addresses = Table( 65536 ), offsets = Table( 65536 );
			if ( addresses.Length != offsets.Length || addresses.Length == 0 || addresses[0] != 0 )
				throw new InvalidDataException( "Invalid virtual tile ranges." );
			for ( int j = 1; j < addresses.Length; ++j )
				if ( addresses[j] <= addresses[j - 1] ) throw new InvalidDataException( "Unsorted tile addresses." );
			maps[i] = new( cols, rows, addresses, offsets );
			if ( i < first || i >= resident ) continue;
			long size = (long)((w + layout.Block - 1) / layout.Block) * ((h + layout.Block - 1) / layout.Block) * layout.Bytes;
			if ( size > MaxBytes - total ) throw new InvalidDataException( "Virtual texture too large." );
			total += (int)size;
			starts[i] = total;
		}
		if ( r.ReadInt32() != 0 || r.ReadInt32() != 0 || r.ReadInt32() != 0 )
			throw new NotSupportedException( "Legacy virtual tile table." );
		if ( Layout( r.FString( 64 ) ) != layout ) throw new InvalidDataException( "Mismatched virtual layer format." );
		r.BaseStream.Position += 16; // Fallback color
		int chunks = r.Count( count );
		count = resident;
		for ( int i = 0; i < count; ++i )
			if ( (uint)indices[i] >= chunks || bases[i] < 0 ) throw new InvalidDataException( "Missing virtual mip." );

		// Copy GPU blocks directly, removing each tile's guard border. Hold just one bulk chunk at a time.
		var pixels = new byte[total];
		int edge = tile / layout.Block, inset = border / layout.Block;
		for ( int chunk = 0; chunk < chunks; ++chunk )
		{
			r.BaseStream.Position += 20; // Bulk SHA
			int size = r.Count( MaxBytes );
			r.ReadUInt32(); // Codec header length
			if ( r.ReadByte() != 4 ) throw new NotSupportedException( "Expected raw GPU virtual tiles." );
			r.ReadUInt32(); // Codec header offset
			bool needed = Array.IndexOf( indices, chunk, first, count - first ) >= 0;
			var data = bulk.Read( r, MaxBytes, !needed );
			if ( !needed ) continue;
			if ( data == null || data.Length != size ) throw new InvalidDataException( "Invalid virtual chunk size." );
			for ( int i = first; i < count; ++i )
			{
				if ( indices[i] != chunk ) continue;
				int w = (Math.Max( 1, width >> i ) + layout.Block - 1) / layout.Block;
				int h = (Math.Max( 1, height >> i ) + layout.Block - 1) / layout.Block;
				var map = maps[i];
				for ( int y = 0; y < map.Rows; ++y )
					for ( int x = 0; x < map.Columns; ++x )
					{
						int index = map.Tile( x, y );
						if ( index == -1 ) continue;
						long offset = bases[i] + (long)index * stride;
						if ( offset < 0 || offset > size - stride ) throw new InvalidDataException( "Virtual tile outside chunk." );
						int bytes = Math.Min( edge, w - x * edge ) * layout.Bytes;
						for ( int row = 0; row < Math.Min( edge, h - y * edge ); ++row )
						{
							int src = (int)offset + ((row + inset) * pitch + inset) * layout.Bytes;
							int dst = total - starts[i] + ((y * edge + row) * w + x * edge) * layout.Bytes;
							data.AsSpan( src, bytes ).CopyTo( pixels.AsSpan( dst ) );
						}
					}
			}
		}
		return new( Math.Max( 1, width >> first ), Math.Max( 1, height >> first ), count - first, layout.Format, pixels );
	}
}
