using System;
using System.IO;
using Sandbox;

namespace UnrealEngine5.Formats;

/// <summary>CPU decode for combining BC7 albedo with a separate decal mask.
/// Regular material textures keep their original compressed GPU payloads.</summary>
internal static class Bc7
{
	// ARB_texture_compression_bptc tables P2, P3, A2, A3a and A3b.
	// https://registry.khronos.org/OpenGL/extensions/ARB/ARB_texture_compression_bptc.txt
	// Pack each 4x4 partition as two bits per texel in row-major order.
	static ReadOnlySpan<uint> TwoSubsets =>
	[
		0x50505050, 0x40404040, 0x54545454, 0x54505040, 0x50404000, 0x55545450, 0x55545040, 0x54504000,
		0x50400000, 0x55555450, 0x55544000, 0x54400000, 0x55555440, 0x55550000, 0x55555500, 0x55000000,
		0x55150100, 0x00004054, 0x15010000, 0x00405054, 0x00004050, 0x15050100, 0x05010000, 0x40505054,
		0x00404050, 0x05010100, 0x14141414, 0x05141450, 0x01155440, 0x00555500, 0x15014054, 0x05414150,
		0x44444444, 0x55005500, 0x11441144, 0x05055050, 0x05500550, 0x11114444, 0x41144114, 0x44111144,
		0x15055054, 0x01055040, 0x05041050, 0x05455150, 0x14414114, 0x50050550, 0x41411414, 0x00141400,
		0x00041504, 0x00105410, 0x10541000, 0x04150400, 0x50410514, 0x41051450, 0x05415014, 0x14054150,
		0x41050514, 0x41505014, 0x40011554, 0x54150140, 0x50505500, 0x00555050, 0x15151010, 0x54540404
	];

	static ReadOnlySpan<uint> ThreeSubsets =>
	[
		0xaa685050, 0x6a5a5040, 0x5a5a4200, 0x5450a0a8, 0xa5a50000, 0xa0a05050, 0x5555a0a0, 0x5a5a5050,
		0xaa550000, 0xaa555500, 0xaaaa5500, 0x90909090, 0x94949494, 0xa4a4a4a4, 0xa9a59450, 0x2a0a4250,
		0xa5945040, 0x0a425054, 0xa5a5a500, 0x55a0a0a0, 0xa8a85454, 0x6a6a4040, 0xa4a45000, 0x1a1a0500,
		0x0050a4a4, 0xaaa59090, 0x14696914, 0x69691400, 0xa08585a0, 0xaa821414, 0x50a4a450, 0x6a5a0200,
		0xa9a58000, 0x5090a0a8, 0xa8a09050, 0x24242424, 0x00aa5500, 0x24924924, 0x24499224, 0x50a50a50,
		0x500aa550, 0xaaaa4444, 0x66660000, 0xa5a0a5a0, 0x50a050a0, 0x69286928, 0x44aaaa44, 0x66666600,
		0xaa444444, 0x54a854a8, 0x95809580, 0x96969600, 0xa85454a8, 0x80959580, 0xaa141414, 0x96960000,
		0xaaaa1414, 0xa05050a0, 0xa0a5a5a0, 0x96000000, 0x40804080, 0xa9a8a9a8, 0xaaaaaa44, 0x2a4a5254
	];

	static ReadOnlySpan<byte> TwoAnchor =>
	[
		15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15,
		15,  2,  8,  2,  2,  8,  8, 15,  2,  8,  2,  2,  8,  8,  2,  2,
		15, 15,  6,  8,  2,  8, 15, 15,  2,  8,  2,  2,  2, 15, 15,  6,
		 6,  2,  6,  8, 15, 15,  2,  2, 15, 15, 15, 15, 15,  2,  2, 15
	];

	static ReadOnlySpan<byte> ThreeAnchorA =>
	[
		 3,  3, 15, 15,  8,  3, 15, 15,  8,  8,  6,  6,  6,  5,  3,  3,
		 3,  3,  8, 15,  3,  3,  6, 10,  5,  8,  8,  6,  8,  5, 15, 15,
		 8, 15,  3,  5,  6, 10,  8, 15, 15,  3, 15,  5, 15, 15, 15, 15,
		 3, 15,  5,  5,  5,  8,  5, 10,  5, 10,  8, 13, 15, 12,  3,  3
	];

	static ReadOnlySpan<byte> ThreeAnchorB =>
	[
		15,  8,  8,  3, 15, 15,  3,  8, 15, 15, 15, 15, 15, 15, 15,  8,
		15,  8, 15,  3, 15,  8, 15,  8,  3, 15,  6, 10, 15, 15, 10,  8,
		15,  3, 15, 10, 10,  8,  9, 10,  6, 15,  8, 15,  3,  6,  6,  8,
		15,  3, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15,  3, 15, 15,  8
	];

	ref struct Bits( ReadOnlySpan<byte> source )
	{
		readonly ReadOnlySpan<byte> bytes = source;
		int cursor;

		// All BC7 fields are at most eight bits wide and little-endian.
		public int Read( int count )
		{
			int at = cursor >> 3, shift = cursor & 7;
			cursor += count;
			int value = bytes[at] >> shift;
			if ( shift + count > 8 ) value |= bytes[at + 1] << (8 - shift);
			return value & ((1 << count) - 1);
		}
	}

	static int Weight( int bits, int index )
	{
		ReadOnlySpan<byte> weights = [0, 21, 43, 64, 0, 9, 18, 27, 37, 46, 55, 64, 0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];
		return weights[(1 << bits) - 4 + index];
	}

	internal static void DecodeBlock( ReadOnlySpan<byte> block, Span<byte> rgba )
	{
		if ( block.Length < 16 || rgba.Length < 64 ) throw new InvalidDataException( "Incomplete BC7 block." );
		if ( block[0] == 0 ) { rgba[..64].Clear(); return; } // Reserved mode.
		var stream = new Bits( block );
		int mode = 0;
		while ( stream.Read( 1 ) == 0 ) mode++;
		int subsets = mode switch { 0 or 2 => 3, 1 or 3 or 7 => 2, _ => 1 };
		int set = subsets == 1 ? 0 : stream.Read( mode == 0 ? 4 : 6 );
		uint pattern = subsets == 2 ? TwoSubsets[set] : subsets == 3 ? ThreeSubsets[set] : 0;
		int anchors = 1;
		if ( subsets == 2 ) anchors |= 1 << TwoAnchor[set];
		if ( subsets == 3 ) anchors |= (1 << ThreeAnchorA[set]) | (1 << ThreeAnchorB[set]);

		int rotation = mode is 4 or 5 ? stream.Read( 2 ) : 0;
		bool swapIndices = mode == 4 && stream.Read( 1 ) != 0;
		int rgbBits = mode switch { 0 => 4, 1 => 6, 2 or 4 or 7 => 5, _ => 7 };
		int alphaBits = mode switch { 4 => 6, 5 => 8, 6 => 7, 7 => 5, _ => 0 };
		bool extra = mode is 0 or 1 or 3 or 6 or 7;
		int n = subsets * 2, channels = alphaBits > 0 ? 4 : 3;
		Span<byte> endpoints = stackalloc byte[24];
		for ( int c = 0; c < channels; ++c )
			for ( int i = 0; i < n; ++i )
				endpoints[4 * i + c] = (byte)stream.Read( c == 3 ? alphaBits : rgbBits );

		int p = 0;
		for ( int i = 0; i < n; ++i )
		{
			// Mode 1 shares a precision bit between endpoints in each subset.
			if ( extra && (mode != 1 || i % 2 == 0) ) p = stream.Read( 1 );
			if ( channels == 3 ) endpoints[4 * i + 3] = 255;
			for ( int c = 0; c < channels; ++c )
			{
				int value = endpoints[4 * i + c], width = c == 3 ? alphaBits : rgbBits;
				if ( extra ) { value = value * 2 + p; ++width; }
				int high = value << (8 - width);
				endpoints[4 * i + c] = (byte)(high | high >> width);
			}
		}

		int bits = mode switch { 0 or 1 => 3, 6 => 4, _ => 2 };
		int other = mode switch { 4 => 3, 5 => 2, _ => 0 };
		Span<int> weights = stackalloc int[16];
		for ( int i = 0; i < 16; ++i )
			weights[i] = Weight( bits, stream.Read( bits - ((anchors >> i) & 1) ) );
		for ( int i = 0; i < 16; ++i )
		{
			int pair = (int)(pattern >> (2 * i) & 3) * 8;
			int primary = weights[i], secondary = other == 0 ? primary :
				Weight( other, stream.Read( other - (i == 0 ? 1 : 0) ) );
			for ( int c = 0; c < 4; ++c )
			{
				int w = ((c == 3) != swapIndices) ? secondary : primary;
				int v = (64 - w) * endpoints[pair + c] + w * endpoints[pair + c + 4];
				int target = c;
				if ( rotation != 0 ) target = c == 3 ? rotation - 1 : c == rotation - 1 ? 3 : c;
				rgba[4 * i + target] = (byte)((v + 32) >> 6);
			}
		}
	}

	internal static CookedTexture TopMip( CookedTexture texture )
	{
		int width = texture.Width, height = texture.Height;
		int size = checked(((width + 3) / 4) * ((height + 3) / 4) * 16);
		int at = texture.Pixels.Length - size;
		if ( width <= 0 || height <= 0 || at < 0 ) throw new InvalidDataException( "Incomplete BC7 mip." );
		var result = new byte[checked(width * height * 4)];
		Span<byte> tile = stackalloc byte[64];
		for ( int y = 0; y < height; y += 4 )
			for ( int x = 0; x < width; x += 4, at += 16 )
			{
				DecodeBlock( texture.Pixels.AsSpan( at, 16 ), tile );
				for ( int row = 0; row < 4 && y + row < height; ++row )
					tile.Slice( row * 16, 4 * Math.Min( width - x, 4 ) ).CopyTo( result.AsSpan( ((y + row) * width + x) * 4 ) );
			}
		return new( width, height, 1, ImageFormat.RGBA8888, result );
	}
}
