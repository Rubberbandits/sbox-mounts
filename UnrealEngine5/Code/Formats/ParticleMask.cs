using Sandbox;
using System;

namespace UnrealEngine5.Formats;

internal sealed partial record CookedTexture
{
	// Many UE particle shaders read coverage from a single channel. A native
	// sprite expects alpha, so an opaque BC1/G8/G16 sheet otherwise draws boxes.
	public CookedTexture ParticleMask() => DecodeSheet( true );

	// Preserve the source color when a projector supplies coverage separately.
	CookedTexture DecodeSheet( bool particle )
	{
		if ( !particle && Format == ImageFormat.BC7 ) return Bc7.TopMip( this );
		if ( Format is not (ImageFormat.DXT1 or ImageFormat.I8 or ImageFormat.R16 or ImageFormat.ATI1N) ) return this;
		int count = checked(Width * Height);
		var output = new byte[checked(count * 4)];
		if ( Format is ImageFormat.I8 or ImageFormat.R16 )
		{
			int step = Format == ImageFormat.I8 ? 1 : 2;
			for ( int i = 0; i < count; i++ )
				White( i, Pixels[Pixels.Length - (count - i) * step + step - 1] );
		}
		else
		{
			int stride = (Width + 3) / 4, rows = (Height + 3) / 4;
			int offset = Pixels.Length - stride * rows * 8;
			Span<byte> values = stackalloc byte[8];
			Span<int> colors = stackalloc int[4];
			for ( int by = 0; by < rows; ++by )
				for ( int bx = 0; bx < stride; ++bx, offset += 8 )
				{
					ulong block = BitConverter.ToUInt64( Pixels, offset );
					bool gray = Format == ImageFormat.ATI1N;
					int a = (ushort)block, b = (ushort)(block >> 16);
					if ( gray )
					{
						values[0] = (byte)block;
						values[1] = (byte)(block >> 8);
						int n = values[0] > values[1] ? 7 : 5;
						values[6] = 0;
						values[7] = 255;
						for ( int j = 1; j < n; j++ ) values[j + 1] = (byte)(((n - j) * values[0] + j * values[1]) / n);
					}
					for ( int k = 0; k < 16; k++ )
					{
						int x = bx * 4 + k % 4, y = by * 4 + k / 4;
						if ( x >= Width || y >= Height ) continue;
						int i = y * Width + x;
						if ( gray )
						{
							White( i, values[(int)(block >> (16 + 3 * k)) & 7] );
							continue;
						}
						int index = (int)(block >> (32 + 2 * k)) & 3;
						if ( a <= b && index == 3 ) continue;
						int alpha = 0;
						for ( int c = 0; c < 3; ++c )
						{
							int shift = c == 0 ? 11 : c == 1 ? 5 : 0, mask = c == 1 ? 63 : 31;
							colors[0] = ((a >> shift) & mask) * 255 / mask;
							colors[1] = ((b >> shift) & mask) * 255 / mask;
							colors[2] = a > b ? (2 * colors[0] + colors[1]) / 3 : (colors[0] + colors[1]) / 2;
							colors[3] = (colors[0] + 2 * colors[1]) / 3;
							output[4 * i + c] = (byte)colors[index];
							alpha = Math.Max( alpha, colors[index] );
						}
						output[4 * i + 3] = particle ? (byte)alpha : (byte)255;
						if ( particle && alpha > 0 )
							for ( int c = 0; c < 3; ++c ) output[4 * i + c] = (byte)(output[4 * i + c] * 255 / alpha);
					}
				}
		}
		return new( Width, Height, 1, ImageFormat.RGBA8888, output );

		void White( int i, byte alpha )
		{
			output[i * 4] = output[i * 4 + 1] = output[i * 4 + 2] = 255;
			output[i * 4 + 3] = alpha;
		}
	}

}

