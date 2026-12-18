using System;
using System.IO;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>Resolve the independently painted wood and hardware on M_Arch_01 windows.</summary>
internal static class ArchitecturePaint
{
	const string Hardware = "/Game/_Stalker_2/architecture/windows/village/Textures/T_vil_window_metal_01_D";
	const string Curve = "/Game/_Stalker_2/architecture/windows/village/Materials/C_vil_windows_paint_01";

	// The cooked atlas includes color adjustments beyond the raw curve.
	// If it is unavailable, retain the curve's original linear keys.
	internal static Vector3[] Palette( Catalog catalog )
	{
		var row = VariationPalette.Read( catalog, 46 );
		if ( row.Length == 8 ) return row;
		if ( !catalog.Assets.TryGetValue( Curve, out var curve ) || curve.Class != "CurveLinearColor" ) return [];
		try
		{
			var tracks = CurveTexture.ReadTracks( curve.Chunk, out int channels );
			if ( channels != 4 ) return [];
			var palette = new Vector3[8];
			for ( int i = 0; i < palette.Length; ++i )
			{
				float t = i / 8f;
				palette[i] = new( tracks[0].Evaluate( t, 1 ), tracks[1].Evaluate( t, 1 ), tracks[2].Evaluate( t, 1 ) );
				if ( !UnrealSpace.Finite( palette[i] ) ) return [];
			}
			return palette;
		}
		catch ( Exception ex ) when ( ex is InvalidDataException or IOException or NotSupportedException )
		{
			return [];
		}
	}

	internal static void Apply( UnrealMaterial material, MaterialValues values, Func<string, bool> isTexture )
	{
		if ( !CompiledArchitecture.IsMaster( values.MasterPath ) ) return;
		bool On( string name ) => values.Enabled( name, false );
		string Texture( string name ) =>
			values.All.TryGetValue( new( ParameterType.Texture, name ), out var entry ) &&
			entry.TexturePath is string path && isTexture( path ) ? path : null;
		float Scalar( string name, float fallback = 1 ) =>
			values.All.TryGetValue( new( ParameterType.Scalar, name ), out var entry ) &&
			entry.Data is float value && float.IsFinite( value ) ? value : fallback;
		Vector3 Tint( string suffix ) =>
			On( "use tint" + suffix ) && values.All.TryGetValue( new( ParameterType.Vector, "tint" + suffix ), out var entry ) &&
			entry.Data is Color color && float.IsFinite( color.r ) && float.IsFinite( color.g ) && float.IsFinite( color.b )
				? new( color.r, color.g, color.b ) : Vector3.One;

		if ( !On( "1. use 1 layer" ) || !On( "basecolor ." ) || Texture( "d ." ) is not string wood ) return;

		// The period count is the layer number. Other architecture masters
		// can assign the same vertex channels to dirt, height or projection.
		if ( !On( "3. use 3 layer" ) || !On( "basecolor ..." ) || !On( "use vertex color ..." ) ||
			!On( "b  ..." ) || !string.Equals( Texture( "d ..." ), Hardware, StringComparison.OrdinalIgnoreCase ) ) return;

		material.VertexLayers = true;
		float Variation( string suffix ) => On( "use primitive id" + suffix ) && On( "use color variation" + suffix )
			&& Scalar( "variationtable " + suffix, 0 ) == 46 ? 1 : 0;
		material.WindowPalette = new( Variation( "." ), Variation( ".." ), Variation( "..." ) );
		material.Albedo = wood;
		material.BaseTint = Tint( "." );
		material.Tint = Color.White;
		material.LayerBrightness.w = Math.Max( 0, Scalar( "diffuse mult." ) );
		if ( !On( "ambientoclusion ." ) && material.Layout == MaskLayout.Rha ) material.Layout = MaskLayout.RoughnessOnly;

		void Overlay( int channel, string suffix )
		{
			material.LayerColor[channel] = Texture( "d " + suffix );
			if ( On( "normal " + suffix ) ) material.LayerNormal[channel] = Texture( "n " + suffix );
			material.LayerTile[channel] = new( Scalar( "tile x  " + suffix ), Scalar( "tile y " + suffix ) );
			material.LayerBrightness[channel] = Math.Max( 0, Scalar( "diffuse mult" + suffix ) );
			material.LayerTint[channel] = Tint( suffix );
		}
		if ( On( "2. use 2 layer" ) && On( "basecolor .." ) && On( "use vertex color .." ) && On( "g .." ) )
			Overlay( 1, ".." );
		Overlay( 2, "..." );
		if ( On( "usehsv" ) )
		{
			material.SurfaceSV = new( Math.Max( 0, Scalar( "saturation" ) ), Math.Max( 0, Scalar( "value" ) ) );
			material.SurfaceHue = Scalar( "hue", 0 );
		}
	}
}
