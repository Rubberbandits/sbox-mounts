using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Archives;

internal enum ChunkType : byte { Package = 1, Bulk = 2, Optional = 3, Mapped = 4, ScriptObjects = 5, Container = 6 }
internal readonly record struct ChunkId( ulong Package, ChunkType Type, ushort Index = 0 );
internal readonly record struct IoChunk( IoStore Store, ChunkId Id, long Offset, long Length )
{
	public byte[] Read( long start = 0, long? length = null ) => Store.Read( this, start, length ?? Length - start );
}

/// <summary>UE5 IoStore v8. The directory and block table are read once. No shared stream position on worker threads.</summary>
internal sealed class IoStore
{
	const int MaxRead = 512 * 1024 * 1024;
	readonly record struct Block( long Offset, int Packed, int Size, byte Method );
	readonly Block[] blocks;
	readonly string[] methods;
	readonly int blockSize;
	readonly ulong partitionSize;
	readonly Func<string, Stream> open;
	readonly string stem;
	public IoChunk[] Chunks { get; private set; }
	byte[] directory;

	// Selected chunks are value types. Their reads only need this store's block table.
	public void DiscardIndex()
	{
		Chunks = [];
		directory = [];
	}

	public IoStore( string path, Func<string, Stream> open )
	{
		this.open = open;
		stem = path[..^5];
		using var r = new BinaryReader( open( path ) );
		if ( !r.ReadBytes( 16 ).AsSpan().SequenceEqual( "-==--==--==--==-"u8 ) )
			throw new InvalidDataException( "Invalid IoStore magic." );
		int version = r.ReadByte();
		if ( version != 8 ) throw new NotSupportedException( $"Unsupported IoStore version {version}." );
		r.BaseStream.Position = 20;
		if ( r.ReadInt32() != 144 ) throw new InvalidDataException( "Unexpected IoStore header size." );
		int count = r.Count( 2_000_000 ), blockCount = r.Count( 4_000_000 );
		if ( r.ReadInt32() != 12 ) throw new InvalidDataException( "Unexpected IoStore block entry size." );
		int methodCount = r.Count( 255 ), nameSize = r.Count( 256 );
		blockSize = r.Count( 262144 );
		int dirSize = r.Count( 128 * 1024 * 1024 ), partitions = r.Count( 1024 );
		r.BaseStream.Position = 80;
		byte flags = r.ReadByte();
		if ( (flags & ~9) != 0 ) throw new NotSupportedException( $"Unsupported IoStore flags 0x{flags:X2}." );
		r.BaseStream.Position = 84;
		int seeds = r.Count( 4_000_000 );
		partitionSize = r.ReadUInt64();
		int overflow = r.Count( count );
		if ( blockSize == 0 || partitionSize == 0 || partitions == 0 || (dirSize != 0 && (flags & 8) == 0) )
			throw new InvalidDataException( "Invalid IoStore dimensions." );
		r.BaseStream.Position = 144;
		long skip = 4L * (seeds + overflow);
		r.RequireBytes( count * 22L + skip + blockCount * 12L + methodCount * nameSize + dirSize + count * 24L );
		Chunks = new IoChunk[count];
		for ( int i = 0; i < count; ++i )
		{
			ulong id = r.ReadUInt64();
			ushort index = (ushort)((r.ReadByte() << 8) | r.ReadByte());
			r.ReadByte(); // Reserved
			Chunks[i] = new( this, new( id, (ChunkType)r.ReadByte(), index ), 0, 0 );
		}
		for ( int i = 0; i < count; ++i )
		{
			long offset = Big40( r ), length = Big40( r );
			if ( offset + length > (long)blockCount * blockSize ) throw new InvalidDataException( "Chunk outside block table." );
			Chunks[i] = Chunks[i] with { Offset = offset, Length = length };
		}
		r.BaseStream.Position += skip; // Perfect hash lookup is unnecessary for directory traversal.
		blocks = new Block[blockCount];
		for ( int i = 0; i < blockCount; ++i )
		{
			ulong packed = r.ReadUInt64();
			uint size = r.ReadUInt32();
			var block = new Block( (long)(packed & 0xffffffffff), (int)(packed >> 40), (int)(size & 0xffffff), (byte)(size >> 24) );
			if ( block.Size == 0 || block.Size > blockSize || block.Packed == 0 || block.Packed > blockSize + 1024 ||
				block.Method > methodCount || (block.Method == 0 && block.Packed != block.Size) ||
				(ulong)block.Offset / partitionSize >= (ulong)partitions || (ulong)block.Offset % partitionSize + (ulong)block.Packed > partitionSize )
				throw new InvalidDataException( $"Invalid IoStore block {i}." );
			blocks[i] = block;
		}
		methods = new string[methodCount + 1];
		for ( int i = 1; i <= methodCount; ++i ) methods[i] = Encoding.ASCII.GetString( r.ReadBytes( nameSize ) ).TrimEnd( '\0' );
		directory = r.ReadBytes( dirSize );
	}

	static long Big40( BinaryReader r ) => (long)r.ReadByte() << 32 | (long)r.ReadByte() << 24 |
		(long)r.ReadByte() << 16 | (long)r.ReadByte() << 8 | r.ReadByte();

	public IEnumerable<(string Path, IoChunk Chunk)> Files()
	{
		if ( directory.Length == 0 ) yield break;
		using var r = new BinaryReader( new MemoryStream( directory, false ) );
		string root = r.FString( 4096 ).Replace( '\\', '/' );
		if ( root.StartsWith( "../../../", StringComparison.Ordinal ) ) root = root[9..];
		root = root.Trim( '/' );
		if ( root.Length > 0 ) root += "/";
		var dirs = new (int Name, int Child, int Next, int File)[r.Count( Math.Min( directory.Length / 16, 1_000_000 ) )];
		for ( int i = 0; i < dirs.Length; ++i ) dirs[i] = (r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
		var files = new (int Name, int Next, int Chunk)[r.Count( Math.Min( directory.Length / 12, 2_000_000 ) )];
		for ( int i = 0; i < files.Length; ++i ) files[i] = (r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
		var names = new string[r.Count( Math.Min( directory.Length / 4, 3_000_000 ) )];
		for ( int i = 0; i < names.Length; ++i )
		{
			string name = r.FString( 1024 );
			if ( name is "." or ".." || name.Contains( '/' ) || name.Contains( '\\' ) || name.Contains( ':' ) || name.Contains( '\0' ) )
				throw new InvalidDataException( "Invalid IoStore path component." );
			names[i] = name;
		}
		if ( root.Contains( "../" ) || root.Contains( "./" ) || root.Contains( ':' ) || root.Contains( '\0' ) )
			throw new InvalidDataException( "Invalid IoStore mount point." );

		var pending = new Stack<(int Index, string Parent)>();
		var seenDirs = new bool[dirs.Length];
		var seenFiles = new bool[files.Length];
		pending.Push( (0, root) );
		while ( pending.TryPop( out var item ) )
		{
			int index = item.Index;
			if ( (uint)index >= dirs.Length || seenDirs[index] ) throw new InvalidDataException( "Invalid directory link." );
			seenDirs[index] = true;
			var d = dirs[index];
			if ( d.Name != -1 && (uint)d.Name >= names.Length ) throw new InvalidDataException( "Invalid directory name." );
			string path = d.Name == -1 || names[d.Name].Length == 0 ? item.Parent : item.Parent + names[d.Name] + "/";
			if ( path.Length > 4096 ) throw new InvalidDataException( "IoStore path too long." );
			if ( d.Next != -1 ) pending.Push( (d.Next, item.Parent) );
			if ( d.Child != -1 ) pending.Push( (d.Child, path) );
			for ( int f = d.File; f != -1; f = files[f].Next )
			{
				if ( (uint)f >= files.Length || seenFiles[f] || (uint)files[f].Name >= names.Length || (uint)files[f].Chunk >= Chunks.Length )
					throw new InvalidDataException( "Invalid IoStore file link." );
				seenFiles[f] = true;
				yield return (path + names[files[f].Name], Chunks[files[f].Chunk]);
			}
		}
	}

	internal byte[] Read( IoChunk chunk, long start, long length )
	{
		if ( chunk.Store != this || start < 0 || length < 0 || length > MaxRead || start > chunk.Length - length )
			throw new InvalidDataException( "Invalid IoStore read range." );
		var output = new byte[(int)length];
		int done = 0, current = -1;
		Stream stream = null;
		byte[] scratch = null, packed = null;
		try
		{
			while ( done < output.Length )
			{
				long cursor = chunk.Offset + start + done;
				var block = blocks[(int)(cursor / blockSize)];
				int skip = (int)(cursor % blockSize);
				int copy = Math.Min( output.Length - done, block.Size - skip );
				if ( copy <= 0 ) throw new InvalidDataException( "IoStore read crosses block padding." );
				int partition = (int)((ulong)block.Offset / partitionSize);
				if ( current != partition )
				{
					stream?.Dispose();
					stream = open( partition == 0 ? stem + ".ucas" : $"{stem}_s{partition}.ucas" );
					current = partition;
				}
				long offset = (long)((ulong)block.Offset % partitionSize);
				if ( offset > stream.Length - block.Packed ) throw new EndOfStreamException( "Truncated IoStore partition." );
				if ( block.Method == 0 )
				{
					stream.Position = offset + skip;
					stream.ReadExactly( output, done, copy );
				}
				else
				{
					if ( methods[block.Method] != "Oodle" ) throw new NotSupportedException( $"Unknown codec {methods[block.Method]}." );
					stream.Position = offset;
					packed ??= new byte[blockSize + 1024];
					stream.ReadExactly( packed, 0, block.Packed );
					var target = copy == block.Size ? output.AsSpan( done, copy ) : (scratch ??= new byte[blockSize]).AsSpan( 0, block.Size );
					Kraken.Decode( packed.AsSpan( 0, block.Packed ), target );
					if ( copy != block.Size ) target.Slice( skip, copy ).CopyTo( output.AsSpan( done ) );
				}
				done += copy;
			}
		}
		finally { stream?.Dispose(); }
		return output;
	}
}
