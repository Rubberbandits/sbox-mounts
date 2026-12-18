using Sandbox;
using System;
using System.IO;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>Linear swatches from the cooked atlas sampled by M_Arch_01.</summary>
internal static class VariationPalette
{
	internal const string Atlas = "/Game/_Stalker_2/textures/Swatches_parallax/CA_AssetVariation";
	const ulong AtlasClass = 0x57b89c50f7286201;
	const int Columns = 8;

	internal static Vector3[] Read( Catalog catalog, int row )
	{
		var colors = catalog.VariationColors.Value;
		return (uint)row < colors.Length ? colors[row] : [];
	}

	internal static Vector3[][] Load( Catalog catalog )
	{
		if ( !catalog.Assets.TryGetValue( Atlas, out var entry ) || entry.Class != "CurveLinearColorAtlas" ) return [];
		try
		{
			var package = new ZenPackage( entry.Chunk.Read(), 5 );
			int index = Array.FindIndex( package.Exports, e => e.Outer == ulong.MaxValue && e.Class == AtlasClass );
			if ( index < 0 ) return [];
			using var r = package.OpenExport( index );
			var fields = UnversionedProperties.ReadHeader( r );
			if ( fields is not [{ Index: 0 }, { Index: 1 }, { Index: 2 }, { Index: 3 },
				{ Index: 8 }, { Index: 9 }, { Index: 32 }] || fields.Exists( f => f.IsZero ) ) return [];
			if ( r.ReadInt32() != Columns || r.ReadByte() != 0 ) return [];
			int height = r.Count( 16384 );
			int rows = r.Count( height );
			if ( rows == 0 ) return [];
			// Only the populated CurveLinearColor rows are addressable. Retain
			// null entries in place so subsequent row IDs cannot shift.
			var bound = new bool[rows];
			for ( int row = 0; row < rows; ++row )
			{
				string path = package.ImportedPath( r.ReadInt32() );
				bound[row] = path != null && catalog.Assets.TryGetValue( path, out var curve ) && curve.Class == "CurveLinearColor";
			}
			if ( r.ReadInt32() != Columns || r.ReadInt32() != height ) return [];
			r.ReadBytes( 16 ); // Lighting GUID
			r.ReadByte();
			if ( r.Bool32() ) r.ReadBytes( 16 );
			var texture = CookedTexture.ReadTexture2D( r, package, b => catalog.ReadBulk( entry.Chunk.Id.Package, b ) );
			if ( texture.Height != height || r.BaseStream.Length - r.BaseStream.Position != 8 ||
				package.ReadName( r ) != "None" ) return [];
			var result = new Vector3[rows][];
			for ( int i = 0; i < rows; ++i ) result[i] = bound[i] ? Decode( texture, i ) : [];
			return result;
		}
		catch ( Exception ex ) when ( ex is IOException or InvalidDataException or NotSupportedException )
		{
			return [];
		}
	}

	// The atlas has already applied the curve's color adjustments. Sampling
	// the raw FRichCurve keys instead gives different colors on several rows.
	internal static Vector3[] Decode( CookedTexture image, int row )
	{
		if ( image.Width != Columns || image.MipCount != 1 || image.Format != ImageFormat.RGBA16161616F ||
			(uint)row >= image.Height || image.Pixels.Length != (long)Columns * image.Height * 8 ) return [];
		var colors = new Vector3[Columns];
		float Sample( int offset ) => (float)BitConverter.UInt16BitsToHalf( BitConverter.ToUInt16( image.Pixels, offset ) );
		for ( int i = 0; i < Columns; ++i )
		{
			int offset = (row * Columns + i) * 8;
			colors[i] = new( Sample( offset ), Sample( offset + 2 ), Sample( offset + 4 ) );
			if ( !UnrealSpace.Finite( colors[i] ) ) return [];
		}
		return colors;
	}
}
