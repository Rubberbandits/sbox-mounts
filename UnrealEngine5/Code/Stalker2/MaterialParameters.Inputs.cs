using System;
using System.Collections.Generic;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

internal sealed partial class MaterialParameters
{
	bool ArchitectureMaster => CompiledArchitecture.IsMaster( values.MasterPath );
	const string EngineDefault = "/Engine/EngineResources/DefaultTexture";

	// Keep the original keys for the layer, decal and animation readers. Only
	// the generic surface binding pass must avoid inferring roles by suffix.
	bool UtilityInput( string name )
	{
		// This master also retains stale child parameters from other families.
		// Dotted upper layers, grunge, baked and decal masks have separate roles.
		if ( ArchitectureMaster ) return name is not ("d ." or "n ." or "rha ." or "o .");

		switch ( name.TrimEnd() )
		{
			// Pivot Painter / VAT attributes. The unspaced ColorTexture used
			// by M_VertexColor_trees is a real albedo and must remain eligible.
			case "color texture" or "spare color texture" or "position texture" or "position texture 2" or "rotation texture":
			case "grunge mask ." or "tile mask" or "baked mask" or "decals mask":
			// Hair, expression and damage overlays can follow the neutral
			// A diffuse / normal pair on a more derived skin instance.
			case "hairtexture_d" or "hairtexture_ro" or "f normal texture" or "f diffuse texture":
			case "defects_texture" or "damage_diffuse" or "damage_normal" or "damage_rsa" or "damage_sra":
			case "damage_mask" or "grayhairmask" or "dirt_texture" or "dirtmask":
			// The _M here is a control mask, not metallic. Dust and drips
			// can also carry an entire, independently projected texture set.
			case "dust_mask_map" or "dust_albedo_map" or "dust_normal_map" or "dust_rma_map":
			case "mask03drips" or "normal03drips" or "microdetail_normal":
			case "masknoise_tex" or "windnoisetexture" or "ditailsnoisetexture" or "noise":
			case "dissolve texture" or "dissolvenoisetexture" or "mask":
				return true;
			case "r" or "g" or "b" or "a":
				return values.MasterPath?.EndsWith( "/M_PBR", StringComparison.OrdinalIgnoreCase ) == true;
		}
		return name.StartsWith( "dirt_m_", StringComparison.Ordinal ) ||
			name.StartsWith( "dirt_n_", StringComparison.Ordinal );
	}

	// No parameter identity survives on the dependency-only path. Match
	// specific engine resources and control folders, never a generic word
	// such as "screen" that could describe a real monitor or sign.
	static bool UtilityReference( string path, bool lightFunction = false )
	{
		const StringComparison cmp = StringComparison.OrdinalIgnoreCase;
		// Some light functions intentionally use the post-process noise texture
		// as their sole projected cookie (M_Caustic_Skif_Home).
		if ( !lightFunction && (path.Contains( "/PostProcess/", cmp ) || path.Contains( "/PostProcess_temp/", cmp )) )
			return true;
		return path.Equals( EngineDefault, cmp ) ||
			path.Equals( "/Engine/Engine_MI_Shaders/T_Base_Tile_Normal", cmp ) ||
			path.StartsWith( "/Engine/EngineDebugMaterials/", cmp ) ||
			path.StartsWith( "/Engine/EditorLandscapeResources/", cmp ) ||
			path.StartsWith( "/Engine/Functions/Engine_MaterialFunctions02/ExampleContent/", cmp ) ||
			path.Contains( "/PivotPainter2/", cmp ) || path.Contains( "/Materials/RainDrop/", cmp ) ||
			path.Contains( "/MaterialFunctions/Wetness/", cmp ) ||
			path.EndsWith( "_M", cmp ) && (path.Contains( "mask", cmp ) ||
				path.Contains( "noise", cmp ) || path.Contains( "_damage_", cmp ));
	}

	internal static void BindDependencies( UnrealMaterial material, IEnumerable<string> paths,
		Func<string, bool> isTexture, string source = null )
	{
		// This master has no primary sampler in its default permutation.
		if ( CompiledArchitecture.IsMaster( source ) ) return;
		foreach ( string path in paths )
			if ( path != null && !UtilityReference( path ) && isTexture( path ) )
				material.BindTexture( "", path );
	}
}
