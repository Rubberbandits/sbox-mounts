using System;
using System.IO;
using System.Text;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Archives;

/// <summary>Read one unencrypted file from a v11 PAK. The caller owns the underlying stream.</summary>
internal sealed class PakEntry : Stream
{
	readonly Stream source;
	readonly long start;
	readonly int blockSize;
	readonly (long Offset, int Packed)[] blocks;
	readonly byte[] packed, decoded;
	long position;
	int loaded = -1;

	// The full directory index maps file names to byte offsets in the compact entry table.
	public static PakEntry Open( Stream source, string path )
	{
		using var r = new BinaryReader( source, Encoding.UTF8, true );
		if ( source.Length < 221 ) throw new InvalidDataException( "Truncated PAK." );
		source.Position = source.Length - 221 + 16;
		if ( r.ReadByte() != 0 ) throw new NotSupportedException( "Encrypted PAK index." );
		if ( r.ReadUInt32() != 0x5a6f12e1 || r.ReadUInt32() != 11 ) throw new NotSupportedException( "Expected PAK v11." );
		long index = r.ReadInt64(), size = r.ReadInt64();
		source.Position += 20;
		var codecs = new string[6];
		for ( int i = 1; i <= 5; ++i ) codecs[i] = Encoding.ASCII.GetString( r.ReadBytes( 32 ) ).TrimEnd( '\0' );
		using var main = Section( r, index, size );
		string root = main.FString( 4096 );
		if ( root.StartsWith( "../../../", StringComparison.Ordinal ) ) root = root[9..];
		main.Count( 4_000_000 );
		main.ReadUInt64(); // Path hash seed
		if ( main.Bool32() ) main.BaseStream.Position += 36;
		if ( !main.Bool32() ) throw new NotSupportedException( "PAK has no directory index." );
		using var directory = Section( r, main.ReadInt64(), main.ReadInt64() );
		main.BaseStream.Position += 20;
		int bytes = main.Count( (int)size );
		main.RequireBytes( bytes );
		int dirs = directory.Count( 1_000_000 );
		for ( int i = 0; i < dirs; ++i )
		{
			string folder = root + directory.FString( 4096 ).TrimStart( '/' );
			int files = directory.Count( 4_000_000 );
			for ( int j = 0; j < files; ++j )
			{
				string name = directory.FString( 1024 );
				int entry = directory.ReadInt32();
				if ( !(folder + name).Equals( path, StringComparison.OrdinalIgnoreCase ) ) continue;
				if ( (uint)entry >= bytes ) throw new NotSupportedException( "Missing or non-compact PAK entry." );
				main.BaseStream.Position += entry;
				uint flags = main.ReadUInt32();
				if ( (flags & (1 << 22)) != 0 ) throw new NotSupportedException( "Encrypted PAK entry." );
				if ( (flags & 63) == 63 ) main.ReadUInt32(); // Explicit block size
				long offset = (flags & 0x80000000) == 0 ? main.ReadInt64() : main.ReadUInt32();
				return new PakEntry( r, offset, codecs );
			}
		}
		throw new InvalidDataException( $"Missing PAK entry {path}." );
	}

	static BinaryReader Section( BinaryReader r, long offset, long length )
	{
		if ( offset < 0 || length is <= 0 or > 134217728 || offset > r.BaseStream.Length - 221 - length )
			throw new InvalidDataException( "Invalid PAK index range." );
		r.BaseStream.Position = offset;
		return new BinaryReader( new MemoryStream( r.ReadBytes( (int)length ), false ) );
	}

	PakEntry( BinaryReader r, long offset, string[] codecs )
	{
		source = r.BaseStream;
		if ( offset < 0 || offset > source.Length - 53 ) throw new InvalidDataException( "Invalid PAK file offset." );
		source.Position = offset + 8;
		long stored = r.ReadInt64();
		Length = r.ReadInt64();
		int method = r.Count( 5 );
		source.Position += 20;
		if ( Length < 0 || Length > int.MaxValue || stored < 0 || stored > source.Length - offset )
			throw new InvalidDataException( "Invalid PAK file size." );
		if ( method != 0 )
		{
			if ( codecs[method] != "Oodle" ) throw new NotSupportedException( $"Unsupported PAK compression {codecs[method]}." );
			blocks = new (long, int)[r.Count( 131072 )];
			long previous = 57L + 16L * blocks.Length;
			for ( int i = 0; i < blocks.Length; ++i )
			{
				long first = r.ReadInt64(), end = r.ReadInt64();
				if ( first != previous || end <= first || end - first > 262144 + 1024 || end > source.Length - offset )
					throw new InvalidDataException( "Invalid PAK compression range." );
				blocks[i] = (offset + first, (int)(end - first));
				previous = end;
			}
			if ( previous != stored + 57L + 16L * blocks.Length ) throw new InvalidDataException( "Invalid PAK packed length." );
		}
		if ( r.ReadByte() != 0 ) throw new NotSupportedException( "Encrypted or deleted PAK entry." );
		blockSize = r.Count( 262144 );
		start = source.Position;
		if ( blocks == null )
		{
			if ( stored != Length || Length > source.Length - start ) throw new InvalidDataException( "Invalid raw PAK entry." );
		}
		else
		{
			if ( blockSize == 0 || blocks.Length != (Length + blockSize - 1) / blockSize )
				throw new InvalidDataException( "Invalid PAK block count." );
			packed = new byte[262144 + 1024];
			decoded = new byte[blockSize];
		}
	}

	public override int Read( byte[] buffer, int offset, int count ) => Read( buffer.AsSpan( offset, count ) );

	public override int Read( Span<byte> data )
	{
		int total = (int)Math.Min( data.Length, Length - position );
		if ( total == 0 ) return 0;
		if ( blocks == null )
		{
			source.Position = start + position;
			source.ReadExactly( data[..total] );
			position += total;
			return total;
		}
		int done = 0;
		while ( done < total )
		{
			int block = (int)(position / blockSize);
			if ( block != loaded )
			{
				var entry = blocks[block];
				source.Position = entry.Offset;
				source.ReadExactly( packed, 0, entry.Packed );
				int size = (int)Math.Min( blockSize, Length - (long)block * blockSize );
				Kraken.Decode( packed.AsSpan( 0, entry.Packed ), decoded.AsSpan( 0, size ) );
				loaded = block;
			}
			int skip = (int)(position % blockSize);
			int take = Math.Min( blockSize - skip, total - done );
			decoded.AsSpan( skip, take ).CopyTo( data[done..] );
			position += take;
			done += take;
		}
		return total;
	}

	public override long Length { get; }
	public override long Position
	{
		get => position;
		set => position = value >= 0 && value <= Length ? value : throw new EndOfStreamException();
	}
	public override long Seek( long offset, SeekOrigin origin ) => Position = checked(offset + (origin switch
	{
		SeekOrigin.Begin => 0,
		SeekOrigin.Current => Position,
		SeekOrigin.End => Length,
		_ => throw new ArgumentOutOfRangeException( nameof( origin ) )
	}));
	public override bool CanRead => true;
	public override bool CanSeek => true;
	public override bool CanWrite => false;
	public override void Flush() { }
	public override void SetLength( long value ) => throw new NotSupportedException();
	public override void Write( byte[] buffer, int offset, int count ) => throw new NotSupportedException();
}
