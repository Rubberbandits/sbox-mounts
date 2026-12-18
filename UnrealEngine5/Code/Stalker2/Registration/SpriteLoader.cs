using Sandbox;
using Sandbox.Mounting;
using System;
using System.IO;
using UnrealEngine5.Archives;
using UnrealEngine5.Base;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

internal sealed record SpriteSheet( IoChunk? Atlas, int Columns, int Rows, int X = 0, int Y = 0, int Width = 0, int Height = 0, ParticleShape Shape = ParticleShape.None )
{
	public CookedTexture Read( Catalog catalog )
	{
		if ( Atlas is not { } chunk ) return SoftParticle();
		return Width > 0 ? catalog.Texture( chunk ) : catalog.Texture( chunk, 1024 ).ParticleMask();
	}

	// Preserve BC data. Snap non-aligned UV origins to the nearest source block
	// and omit partial blocks on internal boundaries to avoid sampling adjacent frames.
	public CookedTexture Frame( CookedTexture atlas, int index )
	{
		if ( (uint)index >= Columns * Rows ) throw new InvalidDataException( "Invalid sprite frame." );
		int w = Width > 0 ? Width : atlas.Width / Columns;
		int h = Height > 0 ? Height : atlas.Height / Rows;
		int x = X + index % Columns * w, y = Y + index / Columns * h;
		if ( w <= 0 || h <= 0 || x < 0 || y < 0 || x > atlas.Width - w || y > atlas.Height - h )
			throw new InvalidDataException( "Frame outside sprite atlas." );
		if ( w == atlas.Width && h == atlas.Height ) return atlas;
		(int block, int bytes) = atlas.Format switch
		{
			ImageFormat.DXT1 or ImageFormat.ATI1N => (4, 8),
			ImageFormat.DXT3 or ImageFormat.DXT5 or ImageFormat.ATI2N or ImageFormat.BC7 or ImageFormat.BC6H => (4, 16),
			ImageFormat.BGRA8888 or ImageFormat.RGBA8888 => (1, 4),
			ImageFormat.I8 => (1, 1),
			ImageFormat.R16 or ImageFormat.R16F => (1, 2),
			ImageFormat.RGBA16161616F => (1, 8),
			_ => throw new NotSupportedException( $"Unsupported sprite format {atlas.Format}." )
		};
		int stride = (atlas.Width + block - 1) / block;
		int rows = (atlas.Height + block - 1) / block;
		int bw = Math.Max( 1, w / block ), bh = Math.Max( 1, h / block );
		int left = Math.Min( stride - bw, (x + block / 2) / block ), top = Math.Min( rows - bh, (y + block / 2) / block );
		int start = checked(atlas.Pixels.Length - stride * rows * bytes);
		byte[] data = new byte[checked(bw * bh * bytes)];
		for ( int j = 0; j < bh; j++ )
			Array.Copy( atlas.Pixels, start + ((top + j) * stride + left) * bytes, data, j * bw * bytes, bw * bytes );
		return new( bw * block, bh * block, 1, atlas.Format, data );
	}

	CookedTexture SoftParticle()
	{
		var pixels = new byte[64 * 64 * 4];
		for ( int i = 0; i < 4096; i++ )
		{
			float u = (i % 64 - 31.5f) / 32, v = (i / 64 - 31.5f) / 32;
			float a = Shape switch
			{
				ParticleShape.Spark => MathF.Max( 0, 1 - 25 * u * u - v * v ),
				ParticleShape.Ring => 0.45f * MathF.Max( 0, 1 - 6 * MathF.Abs( MathF.Sqrt( u * u + v * v ) - 0.72f ) ),
				_ => MathF.Max( 0, 1 - u * u - v * v )
			};
			pixels[4 * i] = pixels[4 * i + 1] = pixels[4 * i + 2] = 255;
			pixels[4 * i + 3] = (byte)(255 * a * a);
		}
		return new( 64, 64, 1, ImageFormat.RGBA8888, pixels );
	}
}

internal sealed class SpriteLoader( Catalog catalog, Func<SpriteSheet> read ) : ResourceLoader<Base.GameMount>
{
	readonly Lazy<SpriteSheet> source = new( read );
	CookedTexture current;

	protected override ResourceLoader ResolveChild( string name, out ResourceType type )
	{
		type = ResourceType.Texture;
		if ( !name.EndsWith( ".vtex", StringComparison.OrdinalIgnoreCase ) ||
			 !int.TryParse( name[..^5], out int frame ) || (uint)frame >= source.Value.Columns * source.Value.Rows ) return null;
		return new Base.TextureLoader( _ => source.Value.Frame( current ?? source.Value.Read( catalog ), frame ) )
		{ Flags = ResourceFlags.DeveloperOnly };
	}

	protected override object Load()
	{
		var sheet = source.Value;
		int count = sheet.Columns * sheet.Rows;
		var animation = new Sprite.Animation
		{
			Name = "default",
			FrameRate = Math.Clamp( count, 1, 30 ),
			Origin = new Vector2( 0.5f, 0.5f ),
			Frames = []
		};
		current = sheet.Read( catalog );
		try
		{
			for ( int i = 0; i < count; i++ )
				animation.Frames.Add( new Sprite.Frame { Texture = Texture.Load( $"{Path}/{i}.vtex" ) } );
			return new Sprite { Animations = [animation] };
		}
		finally { current = null; }
	}
}

