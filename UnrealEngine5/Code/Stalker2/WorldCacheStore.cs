using Sandbox;
using Sandbox.Utility;
using System;
using System.IO;
using System.Threading;

namespace UnrealEngine5.Stalker2;

/// <summary>Derived data only. The archive index and converter revision isolate incompatible entries.
/// A missing, partially written or evicted file is a cache miss, including during another process's build.</summary>
internal sealed class WorldCacheStore
{
	const int Revision = 2;
	internal const int MaxBytes = 512 * 1024 * 1024;
	readonly string root;
	readonly Func<string, byte[]> read;
	readonly Action<string, byte[]> write;
	readonly Func<string, bool> exists;
	readonly object[] gates = new object[64];
	long hits, builds, faults;
	public long Hits => Interlocked.Read( ref hits );
	public long Builds => Interlocked.Read( ref builds );
	public long Faults => Interlocked.Read( ref faults );
	public string LastError { get; private set; }

	public WorldCacheStore( KeyStore files, ulong stamp ) : this( stamp, files.Exists, files.Get, files.Set ) { }

	internal WorldCacheStore( ulong stamp, Func<string, bool> exists, Func<string, byte[]> read, Action<string, byte[]> write )
	{
		root = $"ue5/stalker2/v{Revision}/{stamp:x16}";
		this.exists = exists;
		this.read = read;
		this.write = write;
		for ( int i = 0; i < gates.Length; i++ ) gates[i] = new();
	}

	string PathFor( string key ) => $"{root}/{key}";
	// Preserve native VMDLs and compressed mip blocks verbatim. Their small
	// binding or texture directory holds the checksum.
	internal byte[] ReadPayload( string key )
	{
		try
		{
			byte[] data;
			lock ( Gate( key ) ) data = read( PathFor( key ) );
			if ( data != null ) Interlocked.Increment( ref hits );
			return data;
		}
		catch ( Exception ex ) { Fault( ex ); return null; }
	}

	internal bool WritePayload( string key, byte[] bytes )
	{
		try
		{
			lock ( Gate( key ) ) write( PathFor( key ), bytes );
			Interlocked.Increment( ref builds );
			return true;
		}
		catch ( Exception ex ) { Fault( ex ); return false; }
	}
	internal object Gate( string key ) => gates[(int)(Crc64.FromString( key ) % (ulong)gates.Length)];
	internal bool Exists( string key )
	{
		try { return exists( PathFor( key ) ); }
		catch ( Exception ex ) { Fault( ex ); return false; }
	}

	internal void Fault( Exception ex )
	{
		LastError = ex.Message;
		Interlocked.Increment( ref faults );
	}

	// No engine resources or scene references enter this store. Factories run outside
	// the file locks: terrain and mesh repairs can request other derived resources.
	public T Get<T>( string key, Func<BinaryReader, T> decode, Action<BinaryWriter, T> encode, Func<T> build )
	{
		if ( TryRead( key, decode, out var cached ) ) return cached;
		var value = build();
		Save( key, writer => encode( writer, value ) );
		return value;
	}

	public bool TryRead<T>( string key, Func<BinaryReader, T> decode, out T value )
	{
		value = default;
		if ( !Exists( key ) ) return false;
		try
		{
			byte[] data;
			ulong expected;
			lock ( Gate( key ) )
			{
				using var r = new BinaryReader( new MemoryStream( read( PathFor( key ) ) ?? [], false ) );
				if ( r.ReadUInt64() != Crc64.FromString( key ) ) throw new InvalidDataException( "Unexpected world cache entry." );
				expected = r.ReadUInt64();
				long size = r.BaseStream.Length - 16;
				if ( size is < 0 or > MaxBytes ) throw new InvalidDataException( "Bad world cache length." );
				data = r.ReadBytes( (int)size );
			}
			if ( Crc64.FromBytes( data ) != expected ) throw new InvalidDataException( "World cache checksum mismatch." );
			using var input = new BinaryReader( new MemoryStream( data, false ) );
			var result = decode( input );
			if ( input.BaseStream.Position != data.Length ) throw new InvalidDataException( "Trailing cache data." );
			value = result;
			Interlocked.Increment( ref hits );
			return true;
		}
		catch ( Exception ex ) { Fault( ex ); return false; }
	}

	public bool Save( string key, Action<BinaryWriter> encode )
	{
		try
		{
			using var memory = new MemoryStream();
			using var data = new BinaryWriter( memory );
			encode( data );
			data.Flush();
			if ( memory.Length > MaxBytes ) return false;
			var bytes = memory.ToArray();
			var crc = Crc64.FromBytes( bytes );
			lock ( Gate( key ) )
			{
				using var file = new MemoryStream( bytes.Length + 16 );
				using var writer = new BinaryWriter( file );
				writer.Write( Crc64.FromString( key ) );
				writer.Write( crc );
				writer.Write( bytes );
				write( PathFor( key ), file.ToArray() );
			}
			Interlocked.Increment( ref builds );
			return true;
		}
		catch ( Exception ex ) { Fault( ex ); return false; }
	}
}
