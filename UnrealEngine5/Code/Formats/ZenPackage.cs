using System;
using System.IO;
using System.Text;

namespace UnrealEngine5.Formats;

/// <summary>
/// One decompressed UE5.3–5.5 Zen package, without optional segments or embedded version tables.
/// Offsets here belong to the package. No container handles or archive offsets are needed.
/// </summary>
internal sealed class ZenPackage
{
	public readonly record struct Export( string Name, ulong Class, ulong Outer, int Offset, int Size, ulong PublicHash, uint Flags );

	readonly byte[] data;
	readonly int hashTable, hashCount, exportTable;
	public string Name { get; }
	public string[] Names { get; }
	public ulong[] Imports { get; }
	public string[] Dependencies { get; }
	public Export[] Exports { get; }
	public BulkData[] BulkMap { get; }
	public uint Flags { get; }

	public ZenPackage( byte[] package, int minorVersion )
	{
		if ( minorVersion is < 3 or > 5 ) throw new NotSupportedException( $"Unsupported UE5.{minorVersion} Zen summary." );
		data = package;
		using var reader = new BinaryReader( new MemoryStream( data, writable: false ) );
		if ( reader.ReadUInt32() != 0 ) throw new NotSupportedException( "Versioned Zen package." );
		int header = reader.Count( data.Length );
		ulong name = reader.ReadUInt64();
		Flags = reader.ReadUInt32();
		reader.ReadUInt32(); // CookedHeaderSize refers to the pre-Zen package.
		int hashes = reader.Count( header );
		int imports = reader.Count( header );
		int exports = reader.Count( header );
		int bundles = reader.Count( header );
		reader.BaseStream.Position += 8; // Dependency bundle headers and entries.
		int dependencies = reader.Count( header );
		if ( hashes < reader.BaseStream.Position || imports < hashes || exports < imports || bundles < exports ||
			(imports - hashes) % 8 != 0 || (exports - imports) % 8 != 0 || (bundles - exports) % 72 != 0 )
			throw new InvalidDataException( "Invalid Zen package table offsets." );
		hashTable = hashes;
		hashCount = (imports - hashes) / 8;
		exportTable = exports;

		Names = ReadNames( reader, hashes );
		Name = ResolveName( name );
		if ( minorVersion >= 4 )
		{
			long padding = reader.ReadInt64();
			if ( padding < 0 || padding > hashes - reader.BaseStream.Position ) throw new InvalidDataException( "Invalid bulk map padding." );
			reader.BaseStream.Position += padding;
		}
		long mapSize = reader.ReadInt64();
		if ( mapSize < 0 || mapSize % 32 != 0 || mapSize > hashes - reader.BaseStream.Position )
			throw new InvalidDataException( "Invalid Zen bulk data map." );
		BulkMap = new BulkData[mapSize / 32];
		for ( int i = 0; i < BulkMap.Length; ++i )
		{
			long offset = reader.ReadInt64();
			reader.ReadInt64(); // DuplicateSerialOffset
			long size = reader.ReadInt64();
			uint flags = reader.ReadUInt32();
			BulkMap[i] = new( flags, offset, size, reader.ReadByte() );
			reader.BaseStream.Position += 3;
		}

		reader.BaseStream.Position = imports;
		Imports = new ulong[(exports - imports) / 8];
		for ( int i = 0; i < Imports.Length; ++i ) Imports[i] = reader.ReadUInt64();

		Exports = new Export[(bundles - exports) / 72];
		for ( int i = 0; i < Exports.Length; ++i )
		{
			long offset = reader.ReadInt64(), size = reader.ReadInt64();
			if ( offset < 0 || size < 0 || offset > data.Length - header - size )
				throw new InvalidDataException( "Zen export exceeds package." );
			string objectName = ReadName( reader );
			ulong outer = reader.ReadUInt64(), type = reader.ReadUInt64();
			reader.BaseStream.Position += 16; // Super and template object indices.
			ulong hash = reader.ReadUInt64();
			uint flags = reader.ReadUInt32();
			reader.BaseStream.Position += 4; // Filter flags and padding.
			Exports[i] = new( objectName, type, outer, header + (int)offset, (int)size, hash, flags );
		}

		Dependencies = [];
		if ( dependencies != 0 && dependencies < header )
		{
			if ( dependencies < bundles || dependencies > header - 4 ) throw new InvalidDataException( "Invalid dependency offset." );
			reader.BaseStream.Position = dependencies;
			if ( reader.ReadInt32() == 0 ) return;
			reader.BaseStream.Position = dependencies;
			Dependencies = ReadNames( reader, header );
			if ( reader.BaseStream.Position + 4L * Dependencies.Length > header ) throw new InvalidDataException( "Truncated dependency numbers." );
			for ( int i = 0; i < Dependencies.Length; ++i )
			{
				uint number = reader.ReadUInt32();
				if ( number != 0 ) Dependencies[i] += $"_{number - 1}";
			}
		}
	}

	// A negative FPackageIndex points into the import map. Package imports carry
	// the dependency index in the upper 30 bits and a public hash index below.
	public string ImportedPath( int index )
	{
		if ( index >= 0 || ~index >= Imports.Length ) return null;
		ulong id = Imports[~index];
		int package = (int)((id >> 32) & 0x3fffffff);
		return id >> 62 == 2 && package < Dependencies.Length ? Dependencies[package] : null;
	}

	// FExportMapEntry.TemplateIndex is an FPackageObjectIndex. Its low word
	// indexes the imported public export hashes, not the package import map.
	internal ulong TemplateIndex( int index ) => (uint)index < Exports.Length
		? BitConverter.ToUInt64( data, exportTable + 72 * index + 48 ) : ulong.MaxValue;

	internal bool TryTemplate( int index, out string path, out ulong hash )
	{
		path = null;
		hash = 0;
		ulong id = TemplateIndex( index );
		int dependency = (int)((id >> 32) & 0x3fffffff);
		if ( id >> 62 != 2 || dependency >= Dependencies.Length || (uint)id >= hashCount ) return false;
		path = Dependencies[dependency];
		hash = BitConverter.ToUInt64( data, hashTable + 8 * (int)(uint)id );
		return hash != 0;
	}

	public BinaryReader OpenExport( int index )
	{
		var export = Exports[index];
		return new BinaryReader( new MemoryStream( data, export.Offset, export.Size, writable: false ) );
	}

	public ReadOnlySpan<byte> ExportBytes( int index ) => data.AsSpan( Exports[index].Offset, Exports[index].Size );

	public string ReadName( BinaryReader reader ) => ResolveName( reader.ReadUInt64() );

	string ResolveName( ulong mapped )
	{
		uint index = (uint)mapped, number = (uint)(mapped >> 32);
		if ( index >= Names.Length ) throw new InvalidDataException( "Expected a package-local name index." );
		return number == 0 ? Names[index] : $"{Names[index]}_{number - 1}";
	}

	// Name batches precede the import and export tables. A short prefix is enough to index
	// generated World Partition packages without decompressing their embedded textures.
	internal static string[] ReadPackageNames( byte[] prefix )
	{
		using var reader = new BinaryReader( new MemoryStream( prefix, false ) );
		if ( reader.ReadUInt32() != 0 ) throw new NotSupportedException( "Versioned Zen package." );
		reader.BaseStream.Position = 24;
		int limit = reader.ReadInt32();
		reader.BaseStream.Position = 52;
		return ReadNames( reader, Math.Min( limit, prefix.Length ) );
	}

	internal static string[] ReadNames( BinaryReader reader, int limit )
	{
		int count = reader.Count( 1_000_000 );
		int bytes = reader.Count( limit );
		long start = reader.BaseStream.Position + 8 + count * 10L;
		if ( count == 0 || start + bytes > limit ) throw new InvalidDataException( "Invalid Zen name batch." );
		reader.BaseStream.Position += 8 + count * 8L; // Hash version and per-name hashes.
		var headers = reader.ReadBytes( count * 2 );
		var names = new string[count];
		for ( int i = 0; i < count; ++i )
		{
			// The two-byte length is big-endian even in a little-endian package.
			int high = headers[i * 2];
			bool wide = (high & 128) != 0;
			int length = (((high & 127) << 8) | headers[i * 2 + 1]) * (wide ? 2 : 1);
			if ( reader.BaseStream.Position + length > start + bytes ) throw new InvalidDataException( "Truncated Zen name." );
			names[i] = (wide ? Encoding.Unicode : Encoding.UTF8).GetString( reader.ReadBytes( length ) );
		}
		if ( reader.BaseStream.Position != start + bytes ) throw new InvalidDataException( "Zen name batch size mismatch." );
		return names;
	}
}
