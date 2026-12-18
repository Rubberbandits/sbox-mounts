using Sandbox;
using System;
using System.IO;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>Colour and roughness tiles for terrain and the meshes that extend it.</summary>
internal static class GroundPalette
{
	const string ArrayFolder = "/Game/_Stalker_2/Materials/Material_Terrain/Textures/Array/";
	public const string Atlas = ArrayFolder + "T_ter_gradient_array";
	public static string PathFor( string layer ) => "/Generated/WorldMap_WP/Ground/" + layer;

	// The *_DP textures are independent data channels. In particular their
	// red and green channels vary like tangent normals, not surface colour.
	public static string ForPackedTexture( string path )
	{
		if ( path == null || !path.EndsWith( "_DP", StringComparison.OrdinalIgnoreCase ) ) return null;
		string file = path[(path.LastIndexOf( '/' ) + 1)..].ToLowerInvariant();
		int end = file.IndexOf( "_t_ter_", StringComparison.Ordinal );
		if ( end > 2 && file.StartsWith( "t_" ) )
		{
			string layer = file[2..end];
			if ( layer == "swamp" ) return "swamp_green";
			if ( Array.IndexOf( LandscapeProxy.Layers, layer ) >= 0 ) return layer;
		}
		return file switch
		{
			"t_ter_sand_field_dp" => "dry_soil",
			"t_ter_field_01_dp" => "steppe",
			"t_ter_garbage_01_dp" => "urban",
			_ => null
		};
	}

	// Match the spatial detail of each named DP's alpha to the atlas RGB or
	// roughness at the same mip. Cell numbers run left to right from the top.
	// This infers the pairings from the cook. It cannot recover shader switches.
	// The black soil DP names clay_sand_mud_02, but uses a different UV layout.
	// Its original D and N are aligned with each other and with atlas cell 1.
	static (int Cell, string Detail) Surface( string layer ) => layer switch
	{
		"black_soil" => (1, "/Game/_Stalker_2/textures/terrain/mud/T_ter_clay_mud_02/T_ter_clay_sand_mud_02_N"),
		"decidious" => (2, ArrayFolder + "T_Decidious_T_ter_urban_08_DP"),
		"burned" => (3, ArrayFolder + "T_Burned_T_ter_til_burned_DP"),
		"steppe" => (4, ArrayFolder + "T_Steppe_T_ter_field_01_DP"),
		"forest_steppe" => (5, ArrayFolder + "T_Forest_steppe_T_ter_urban_10_DP"),
		"pine" => (6, ArrayFolder + "T_Pine_T_ter_pine_02_DP"),
		"urban" => (7, ArrayFolder + "T_Urban_T_ter_urban_04_DP"),
		"moss" => (8, ArrayFolder + "T_Moss_T_ter_moss_01_DP"),
		"red_forest" => (9, ArrayFolder + "T_Red_forest_T_ter_urban_07_DP"),
		"red_sand" => (10, ArrayFolder + "T_Red_Sand_T_ter_sand_01_DP"),
		"sand_desert" => (11, ArrayFolder + "T_Sand_desert_T_ter_sand_02_DP"),
		"wet_soil" => (12, ArrayFolder + "T_Wet_soil_T_ter_clay_mud_01_DP"),
		"dry_soil" => (13, ArrayFolder + "T_Dry_soil_T_ter_sand_field_DP"),
		"swamp_green" => (15, ArrayFolder + "T_Swamp_T_ter_swamp_01_DP"),
		// No matching detail map. Retain the original colour fallback.
		"steppe_dry" => (10, null),
		"sircaa" => (13, null),
		_ => throw new ArgumentOutOfRangeException( nameof( layer ) )
	};

	internal static int Swatch( string layer ) => Surface( layer ).Cell;

	internal static CookedTexture Normal( Catalog catalog, string layer )
	{
		if ( layer == "water" || Surface( layer ).Detail is not string detail ||
			!catalog.Assets.TryGetValue( detail, out var source ) || source.Class != "Texture2D" ) return null;
		return catalog.Texture( source.Chunk, 512 ).TerrainNormal();
	}

	// BC7 blocks are independent. Copy the tile at every block-aligned mip
	// without a GPU readback. Stop before adjacent biomes share a block.
	public static CookedTexture Extract( CookedTexture atlas, int cell )
	{
		if ( (uint)cell >= 16 || atlas.Format != ImageFormat.BC7 || atlas.Width != atlas.Height ||
			atlas.Width < 16 || atlas.Width > 16384 || (atlas.Width & (atlas.Width - 1)) != 0 )
			throw new InvalidDataException( "Invalid ground colour atlas." );
		int side = atlas.Width / 4;
		int count = 0, total = 0;
		for ( int size = side; size >= 4 && count < atlas.MipCount; size >>= 1 )
		{
			total += size * size;
			count++;
		}
		if ( count == 0 || atlas.Pixels.Length < total * 16 ) throw new InvalidDataException( "Short ground atlas." );
		var pixels = new byte[total];
		int src = atlas.Pixels.Length, dst = total;
		for ( int level = 0; level < count; level++ )
		{
			int size = side >> level;
			src -= size * size * 16;
			dst -= size * size;
			int rowBytes = size * 4;
			int start = src + (cell / 4 * size + cell % 4) * rowBytes;
			for ( int y = 0; y < size / 4; y++ )
				atlas.Pixels.AsSpan( start + y * 4 * rowBytes, rowBytes ).CopyTo( pixels.AsSpan( dst + y * rowBytes ) );
		}
		return new( side, side, count, ImageFormat.BC7, pixels );
	}
}
