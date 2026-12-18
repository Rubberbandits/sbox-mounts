using System;
using System.IO;
using UnrealEngine5.Base;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

internal static class MaskedMaterials
{
	const string Duckweed = "/Game/_Stalker_2/Materials/Material_Water/Duckweed/M_env_water_duckweed_01";
	const string Destruction = "/Game/_Stalker_2/VFX/Environment/Destruction/Wood_1/Materials/M_VFX_Destruct_PBR";
	const string PhantomEmpty = "/Game/_Stalker_2/VFX/NPC/Phantom/Materials/M_Phantom_Empty";
	const string ForestImpostor = "/Game/Simplygon/LODRecipe/Materials/M_SM_gra_forest_cover_07_01_417006ed9deee6519601_SgBakedMaterial_LOD2_0";

	internal static void Apply( UnrealMaterial material, MaterialValues values, Func<string, bool> isTexture )
	{
		if ( material.Blend != BlendMode.Masked || values.MasterPath == null ) return;
		string Texture( string name ) =>
			values.All.TryGetValue( new( ParameterType.Texture, name ), out var entry ) &&
			entry.TexturePath is string path && isTexture( path ) ? path : null;
		float Scalar( string name, float fallback ) =>
			values.All.TryGetValue( new( ParameterType.Scalar, name ), out var entry ) &&
			entry.Data is float x && float.IsFinite( x ) ? x : fallback;

		if ( values.MasterPath.Equals( Duckweed, StringComparison.OrdinalIgnoreCase ) )
		{
			// The master declares D_texture, N_texture and noise_texture. The
			// diffuse alpha carries the individual leaves. The grayscale vertex
			// stream rises toward every outer edge while vertex alpha stays 1.
			material.Albedo = Texture( "d_texture" );
			if ( material.Albedo != null && material.Opacity == null )
				material.DuckweedNoise = Texture( "noise_texture" );
			material.SpecularScale = 2 * Math.Clamp( Scalar( "specular", 0.5f ), 0, 1 );
		}
		else if ( values.MasterPath.Equals( Destruction, StringComparison.OrdinalIgnoreCase ) )
		{
			// A BaseTexture override can have an _a suffix. Other masters use
			// this same parameter name for packed data. The wood is opaque
			// until the runtime destruction effect starts dithering.
			material.Albedo = Texture( "basetexture" );
			float x = Scalar( "tilex", 1 ), y = Scalar( "tiley", 1 );
			if ( Math.Abs( x ) is >= 0.001f and <= 128 && Math.Abs( y ) is >= 0.001f and <= 128 )
				material.Tile = new( x, y );
		}
		else if ( values.MasterPath.Equals( PhantomEmpty, StringComparison.OrdinalIgnoreCase ) &&
			material.Unlit && values.All.Count == 0 && values.Cache.Get<ulong>( 43 ) == 1UL << 2 &&
			values.Cache.Items( 22 ).Length == 0 )
		{
			// The Empty master connects only MP_OpacityMask and has no samplers
			// or parameters. Treat this specific placeholder as an empty slot.
			material.Tint = new Color( 1, 1, 1, 0 );
		}
	}

	// This five-triangle billboard explicitly clears all three Simplygon
	// samplers. Retain the preceding textured LOD in the world. Inspect the
	// final slot after component overrides so a valid replacement still wins.
	internal static void RepairLastImpostor( Catalog catalog, StaticMeshAsset mesh )
	{
		if ( mesh.Lods.Length < 2 || mesh.Lods[^1].Sections is not [{ Material: int slot, Triangles: 5 }] ||
			(uint)slot >= mesh.Materials.Length ||
			!string.Equals( mesh.Materials[slot], ForestImpostor, StringComparison.OrdinalIgnoreCase ) ||
			!catalog.Assets.TryGetValue( ForestImpostor, out var entry ) ||
			mesh.Lods[^2].Sections is not [{ Material: int previous, Triangles: > 0 }] ||
			(uint)previous >= mesh.Materials.Length || previous == slot ||
			mesh.Materials[previous] is not string path || !catalog.Assets.TryGetValue( path, out var prior ) )
			return;

		try
		{
			var data = MaterialReader.Read( new ZenPackage( entry.Chunk.Read(), 5 ) );
			if ( data is not { IsMaster: false } ) return;
			var values = new MaterialValues();
			values.Merge( data );
			bool Cleared( string name ) => values.All.TryGetValue( new( ParameterType.Texture, name ), out var value ) &&
				value.ClearedTexture;
			if ( Cleared( "diffusetexture" ) && Cleared( "opacitymasktexture" ) && Cleared( "opacitytexture" ) &&
				catalog.Material( prior.Chunk ).Albedo != null ) mesh.Lods = mesh.Lods[..^1];
		}
		catch ( Exception e ) when ( e is InvalidDataException or EndOfStreamException or NotSupportedException )
		{
			// An unrecognized material cook is not proof of an empty billboard.
		}
	}
}
