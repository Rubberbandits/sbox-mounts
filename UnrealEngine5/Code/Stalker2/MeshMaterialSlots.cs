using System;
using UnrealEngine5.Base;

namespace UnrealEngine5.Stalker2;

/// <summary>Approximate stripped bindings only when both the mesh family and cooked slot label match.</summary>
internal static class MeshMaterialSlots
{
	const string Root = "/Game/_Stalker_2/";
	internal const string Stairwell = Root + "architecture/_materials/generic/stucco/paint/01/new/MI_stucco_paint_01_new_stairs";
	internal const string Pipe = Root + "props/modular/pipes/Materials/MI_mod_pipe_01_paintrust";
	internal const string Metal = Root + "textures/Tiling/metal/MI_PBR_metal_04";
	const string Dosug = Root + "architecture/Pripyat/Dosug/";
	const string Concrete = Root + "architecture/_materials/generic/concrete/paint/";
	const string Column = Root + "architecture/Bld/Source/P_bld_uni_kindergarten_01_1/source/SM_bld_uni_kindergarten_01_column_1";
	const string Entrance = Dosug + "avangarde/Geometries/SM_bui_avangarde_concrete_entarnce_top_01_1";
	const string Stair = Dosug + "energetik_01/Geometries/SM_bui_energetik_mainstair_";

	internal static void Restore( Catalog catalog, string path, StaticMeshAsset mesh, string[] hints )
	{
		for ( int i = 0; i < hints.Length; i++ )
		{
			if ( mesh.Materials[i] != null || hints[i] == null ) continue;
			var replacement = hints[i] switch
			{
				// These source assets have no default finish. Every base and
				// scenario placement agrees on the override for the given slot.
				"concrete" when path == Column => Concrete + "MI_concrete_paint_02_wall",
				"concrete2" when path == Entrance => Concrete + "MI_concrete_paint_01_ceil",
				"concrete2" or "default_material" when path is Stair + "02_1" or Stair + "03_1" or Stair + "04_1"
					=> Root + "architecture/_materials/generic/stucco/paint/01/old/MI_stucco_paint_01_old_up",
				// The adjoining 121-60-25 lift module in both base cells has
				// these same two slot names and uses the new stairwell finish.
				"MI_bui_house_wall_01" or "MI_bui_house_wall_02" when path.StartsWith(
					Root + "architecture/Pripyat/House/II-60/Geometries/lowpoly/SM_bui_ii60_50_con_wall_lift_", StringComparison.OrdinalIgnoreCase ) => Stairwell,
				// Other metal fragments in this rift use the same metal_04
				// surface as the surviving painted pipe material.
				"MI_mod_pipes_01_02_red" when path.StartsWith(
					Root + "VFX/Anomalies/Archi_ShineRift/Mesh/SM_Rift_Static_", StringComparison.OrdinalIgnoreCase ) => Pipe,
				// The invalid/Props samovar meshes lost the entire texture set.
				// Use neutral tiled metal to avoid an unrelated object's UV atlas.
				"MI_dis_samovar_02_a" or "M_dis_samovar_01" when path.StartsWith(
					Root + "invalid/Props/SM_dis_samovar_", StringComparison.OrdinalIgnoreCase ) => Metal,
				_ => null
			};
			if ( replacement == null || catalog.MaterialId( replacement ) == 0 ) continue;
			mesh.Materials[i] = replacement;
			mesh.SubstitutedSlots ??= new string[hints.Length];
			mesh.SubstitutedSlots[i] = hints[i];
		}
	}
}
