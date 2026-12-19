using Sandbox;
using Sandbox.Mounting;
using Sandbox.Utility;
using System;
using System.IO;
using UnrealEngine5.Base;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

// One native VTEX per texture and resolution. Keep the complete resource in
// the bounded preparation cache, never on the lifetime of a streamed texture.
internal sealed class WorldTextureSource
{
	const int TailBytes = 64 * 1024;
	readonly byte[] bytes;
	readonly int[] offsets;
	readonly int width, height, mips;
	readonly ImageFormat format;
	readonly bool stream;
	readonly WorldCacheStore store;
	readonly string key;
	readonly ulong crc;

	internal int Size => bytes.Length;

	internal static WorldTextureSource Save( WorldCacheStore store, string key, CookedTexture texture )
	{
		var bytes = SourceTexture.Compile( texture, WorldCacheStore.MaxBytes );
		if ( bytes == null ) return null;
		var crc = Crc64.FromBytes( bytes );
		var source = new WorldTextureSource( store, key, bytes, crc );
		return Persist( store, key, bytes, crc ) ? source : null;
	}

	static bool Persist( WorldCacheStore store, string key, byte[] data, ulong crc ) =>
		store.WritePayload( key, data ) && store.Save( key + ".crc", w => w.Write( crc ) );

	internal static WorldTextureSource Open( WorldCacheStore store, string key )
	{
		if ( !store.TryRead( key + ".crc", r => r.ReadUInt64(), out var crc ) ||
			store.ReadPayload( key ) is not { } bytes ) return null;
		try
		{
			if ( Crc64.FromBytes( bytes ) != crc ) throw new InvalidDataException( "Damaged cached VTEX." );
			return new WorldTextureSource( store, key, bytes, crc );
		}
		catch ( Exception ex ) { store.Fault( ex ); return null; }
	}

	WorldTextureSource( WorldCacheStore store, string key, byte[] bytes, ulong crc )
	{
		this.store = store;
		this.key = key;
		this.bytes = bytes;
		this.crc = crc;
		var file = CompiledTexture.Read( bytes );
		width = file.Width;
		height = file.Height;
		format = file.Format ?? throw new InvalidDataException( "Unknown VTEX pixel format." );
		var header = bytes.AsSpan( SourceResource.DataStart, SourceTexture.HeaderBytes );
		int flags = header[2];
		mips = header[27];
		int faces = flags == SourceTexture.Cube ? 6 : header[24] | header[25] << 8;
		offsets = SourceTexture.Offsets( format, width, height, mips, faces );
		if ( offsets == null || offsets[0] != bytes.Length ) throw new InvalidDataException( "Invalid VTEX mip layout." );
		stream = flags == 0 && mips > 1 && bytes.Length > TailBytes + SourceTexture.PixelStart;
	}

	internal void Copy( int level, Span<byte> target ) => Copy( bytes, offsets, level, target );

	static void Copy( byte[] data, int[] ends, int level, Span<byte> target )
	{
		if ( (uint)level >= ends.Length - 1 || target.Length != ends[level] - ends[level + 1] )
			throw new InvalidDataException( "Unexpected mip request." );
		data.AsSpan( ends[level + 1], target.Length ).CopyTo( target );
	}

	public Texture Create( string name, Func<CookedTexture> recover )
	{
		if ( !stream ) return CompiledTexture.Load( name, bytes );
		// CompiledTexture.Load(byte[]) uploads all levels. Let Borealis request
		// higher mips from the same VTEX on demand for large 2D resources.
		var source = new MipSource( this, recover );
		return Texture.Create( width, height, format ).WithName( name ).WithMipSource( mips, source.Fill ).Finish();
	}

	sealed class MipSource
	{
		readonly WeakReference<byte[]> file;
		readonly byte[] tail;
		readonly int[] offsets;
		readonly WorldCacheStore store;
		readonly string key;
		readonly ulong crc;
		readonly Func<CookedTexture> recover;

		internal MipSource( WorldTextureSource source, Func<CookedTexture> recover )
		{
			this.recover = recover;
			store = source.store;
			key = source.key;
			crc = source.crc;
			offsets = source.offsets;
			file = new( source.bytes );
			int first = 0;
			while ( offsets[first] > TailBytes + SourceTexture.PixelStart ) ++first;
			tail = source.bytes.AsSpan( 0, offsets[first] ).ToArray();
		}

		byte[] Read()
		{
			if ( file.TryGetTarget( out var data ) ) return data;
			data = store.ReadPayload( key );
			if ( data == null || Crc64.FromBytes( data ) != crc )
			{
				data = SourceTexture.Compile( recover() );
				if ( data == null || Crc64.FromBytes( data ) != crc ) throw new IOException( "Unable to restore the original VTEX." );
				// A full or read-only cache must not prevent delivery of a valid mip.
				Persist( store, key, data, crc );
			}
			file.SetTarget( data );
			return data;
		}

		internal void Fill( TextureMipRequest request )
		{
			byte[] data = null;
			foreach ( var mip in request.Mips )
			{
				if ( (uint)mip.Level >= offsets.Length - 1 ) throw new InvalidDataException( "Invalid VTEX mip." );
				Copy( offsets[mip.Level] <= tail.Length ? tail : data ??= Read(), offsets, mip.Level, mip.Data );
			}
		}
	}
}
