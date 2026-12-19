using Sandbox;
using System;
using System.IO;
using UnrealEngine5.Base;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>One immutable, reopenable 2D image. UE buffers are smallest first, engine requests are largest first.</summary>
internal sealed class WorldTextureSource
{
	const int TailBytes = 64 * 1024;
	readonly WorldCacheStore store;
	readonly string key;
	readonly int width, height, count, size;
	readonly ImageFormat format;
	readonly int[] offsets;
	readonly uint[] checks;
	readonly byte[] tail;

	static int LevelSize( ImageFormat format, int w, int h )
	{
		int blocks = ((w + 3) / 4) * ((h + 3) / 4);
		return format switch
		{
			ImageFormat.DXT1 or ImageFormat.ATI1N => blocks * 8,
			ImageFormat.DXT3 or ImageFormat.DXT5 or ImageFormat.ATI2N or ImageFormat.BC6H or ImageFormat.BC7 => blocks * 16,
			ImageFormat.RGBA8888 or ImageFormat.BGRA8888 => w * h * 4,
			ImageFormat.I8 => w * h,
			_ => 0
		};
	}

	static uint Check( ReadOnlySpan<byte> bytes )
	{
		uint value = 2166136261;
		foreach ( byte b in bytes ) value = unchecked((value ^ b) * 16777619);
		return value;
	}

	internal static bool Save( WorldCacheStore store, string key, CookedTexture texture )
	{
		if ( texture.Cube || texture.ArraySlices != 0 || texture.MipCount is < 2 or > 15 ||
			texture.Width is < 1 or > 2048 || texture.Height is < 1 or > 2048 || texture.Pixels.Length <= TailBytes ) return false;
		var checks = new uint[texture.MipCount];
		int end = texture.Pixels.Length;
		for ( int i = 0; i < checks.Length; ++i )
		{
			int length = LevelSize( texture.Format, Math.Max( 1, texture.Width >> i ), Math.Max( 1, texture.Height >> i ) );
			if ( length <= 0 || length > end ) return false;
			end -= length;
			checks[i] = Check( texture.Pixels.AsSpan( end, length ) );
		}
		if ( end != 0 ) return false;
		// KeyStore loads an entire value. Publish independent large levels first
		// and commit the small tail with its directory only after they exist.
		int tailSize = texture.Pixels.Length;
		for ( int i = 0; i < checks.Length && tailSize > TailBytes; ++i )
		{
			int length = LevelSize( texture.Format, Math.Max( 1, texture.Width >> i ), Math.Max( 1, texture.Height >> i ) );
			tailSize -= length;
			if ( !store.WritePayload( $"{key}/mip/{i}", texture.Pixels.AsSpan( tailSize, length ).ToArray() ) ) return false;
		}
		return store.Save( key, w =>
		{
			w.Write( texture.Width ); w.Write( texture.Height ); w.Write( texture.MipCount ); w.Write( (int)texture.Format );
			foreach ( uint check in checks ) w.Write( check );
			w.Write( texture.Pixels, 0, tailSize );
		} );
	}

	internal static WorldTextureSource Open( WorldCacheStore store, string key ) =>
		store.TryRead( key, r => new WorldTextureSource( store, key, r ), out var result ) ? result : null;

	WorldTextureSource( WorldCacheStore store, string key, BinaryReader r )
	{
		this.store = store;
		this.key = key;
		width = r.Count( 2048 ); height = r.Count( 2048 ); count = r.Count( 15 ); format = (ImageFormat)r.ReadInt32();
		if ( width == 0 || height == 0 || count < 2 ) throw new InvalidDataException( "Invalid mip dimensions." );
		offsets = new int[count + 1];
		checks = new uint[count];
		for ( int i = 0; i < count; ++i ) checks[i] = r.ReadUInt32();
		for ( int i = count - 1; i >= 0; --i )
		{
			int length = LevelSize( format, Math.Max( 1, width >> i ), Math.Max( 1, height >> i ) );
			if ( length <= 0 ) throw new InvalidDataException( "Unsupported mip layout." );
			offsets[i] = offsets[i + 1] + length;
		}
		size = offsets[0];
		int first = 0;
		while ( offsets[first] > TailBytes ) first++;
		tail = r.ReadBytes( offsets[first] );
		for ( int i = count - 1; i >= 0 && offsets[i] <= tail.Length; --i )
			Validate( i, tail.AsSpan( offsets[i + 1], offsets[i] - offsets[i + 1] ) );
	}

	void Validate( int level, ReadOnlySpan<byte> bytes )
	{
		if ( Check( bytes ) != checks[level] ) throw new InvalidDataException( "Damaged cached mip." );
	}

	internal void Copy( int level, Span<byte> target )
	{
		if ( (uint)level >= count || target.Length != offsets[level] - offsets[level + 1] )
			throw new InvalidDataException( "Unexpected mip request." );
		if ( offsets[level] <= tail.Length ) tail.AsSpan( offsets[level + 1], target.Length ).CopyTo( target );
		else
		{
			var data = store.ReadPayload( $"{key}/mip/{level}" );
			if ( data == null || data.Length != target.Length ) throw new IOException( "Evicted world mip." );
			Validate( level, data );
			data.AsSpan().CopyTo( target );
		}
	}

	public Texture Create( string name, Func<CookedTexture> recover )
	{
		void Fill( TextureMipRequest request )
		{
			try
			{
				foreach ( var mip in request.Mips ) Copy( mip.Level, mip.Data );
			}
			catch ( Exception ex ) when ( ex is IOException or InvalidDataException )
			{
				store.Fault( ex );
				var t = recover();
				if ( t.Width != width || t.Height != height || t.Format != format || t.Pixels.Length != size )
					throw new IOException( "Texture changed during a mip request.", ex );
				foreach ( var mip in request.Mips )
					t.Pixels.AsSpan( offsets[mip.Level + 1], mip.Data.Length ).CopyTo( mip.Data );
				Save( store, key, t );
			}
		}
		return Texture.Create( width, height, format ).WithName( name ).WithMipSource( count, Fill ).Finish();
	}
}
