using Sandbox;
using System;
using System.Collections.Generic;
using System.Linq;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

internal static class CompiledWater
{
	const string Folder = "/Game/_Stalker_2/Materials/Material_Water/WaterTypes_SLW/";
	internal static bool IsWater( string path ) => path?.StartsWith( Folder, StringComparison.OrdinalIgnoreCase ) == true;

	internal static UnrealWater Read( MaterialValues values, Func<string, bool> available )
	{
		if ( !string.Equals( values.MasterPath, Folder + "M_Water_Base", StringComparison.OrdinalIgnoreCase ) ||
			values.ShaderMap?.Uniforms is not { } inputs ) return null;

		ParameterValue Value( ParameterType type, string name ) => values.All.GetValueOrDefault( new( type, name ) );
		float Scalar( string name, float fallback = 0 ) =>
			Value( ParameterType.Scalar, name ).Data is float f && float.IsFinite( f ) ? f : fallback;
		bool Enabled( string name ) => Value( ParameterType.Switch, name ).Data is true;
		Vector4 Vector( string name, Vector4 fallback ) => Value( ParameterType.Vector, name ).Data is Color c
			? new( c.r, c.g, c.b, c.a ) : fallback;
		string Texture( string name ) => Value( ParameterType.Texture, name ).TexturePath is string path && available( path ) ? path : null;

		// Anonymous flow and rain samples reference the master's texture table.
		// Use only entries bound by this instance's active shader permutation.
		string Sample( string filename )
		{
			var table = values.Cache.Items( 22 );
			foreach ( var t in inputs.Textures )
				if ( string.IsNullOrEmpty( t.Name ) && (uint)t.TextureIndex < table.Length &&
					table[t.TextureIndex] is MaterialReference { Path: { } path } &&
					path.EndsWith( "/" + filename, StringComparison.OrdinalIgnoreCase ) && available( path ) ) return path;
			return null;
		}
		bool Uses( string name ) => inputs.Textures.Any( t => string.Equals( t.Name, name, StringComparison.OrdinalIgnoreCase ) );
		bool Numeric( string name ) => inputs.Numeric.Any( t => string.Equals( t.Name, name, StringComparison.OrdinalIgnoreCase ) );
		if ( !Uses( "water_waves_normal_noise" ) || Texture( "water_waves_normal_noise" ) is not { } normal ) return null;
		// The master has a toxic-water texture default even for plain river water.
		string layer = Uses( "water albedo" ) ? Texture( "water albedo" ) : null;
		bool rain = Enabled( "addripples" ) && Numeric( "RainNormalIntensity" );
		return new()
		{
			WorldOrigin = new( WorldRequest.OriginCm.x, WorldRequest.OriginCm.y ),
			Normal = normal,
			Layer = layer,
			Flow = layer != null ? Sample( "T_til_water_collector_01_N" ) : null,
			Albedo = (Vector3)Vector( "albedo", Vector4.Zero ),
			Tint = Numeric( "BaseColorTint" ) ? (Vector3)Vector( "basecolortint", Vector4.One ) : Vector3.One,
			Opacity = Numeric( "Opacity" ) ? Scalar( "opacity" ) : 0,
			OpacityMask = Enabled( "opacity_from_alpha" ) ? new( 0, 0, 0, 1 ) :
				Numeric( "OpacityMaskChannel" ) ? Vector( "opacitymaskchannel", default ) : default,
			OpacityMultiply = Scalar( "opacitymultiply", 1 ),
			Roughness = Scalar( "roughness" ),
			RoughnessMultiply = Scalar( "roughnessmultiply", 1 ),
			RoughnessMask = Vector( "roughnessmaskchannel", default ),
			LayerTiling = Scalar( "albedotiling" ),
			FlowTiling = Scalar( "flowmapscale" ),
			FlowPeriod = Scalar( "flowmapspeed(inverse)", 10 ),
			FlowBlend = Scalar( "flowmapblend" ),
			LayerScale = Scalar( "layerscale", 1 ),
			ScrollSpeed = Scalar( "scrollspeed" ),
			ShimmerScales = Vector( "shimerscales", Vector4.One ),
			Shimmer = Scalar( "shimmerpower_0" ),
			FlatPower = Scalar( "flatpower_0" ),
			Flattening = Scalar( "flattening", 1 ),
			Scattering = Scalar( "scatteringcoefficients" ),
			ScatteringDistance = Scalar( "scatteringdistance" ),
			Absorption = Scalar( "absorbtion" ),
			Phase = Scalar( "phaseg" ),
			BehindWater = Scalar( "colorscalebehindwater", 1 ),
			Ripples = rain ? Texture( "ripplesnm" ) ?? Sample( "T_RainRipples" ) : null,
			RippleMask = rain ? Texture( "ripples_mask" ) ?? Sample( "T_RainRipples_Mask" ) : null,
			Distortion = rain ? Sample( "T_RainDistortion" ) : null,
			RippleScale = Scalar( "ripplesscale", 400 ),
			RippleStrength = Scalar( "rainripplesstrength", 1 ),
			RainNormal = Scalar( "rainnormalintensity", 1 )
		};
	}
}
