using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>Project the resolved Unreal parameter set onto the mount's surface shader.</summary>
internal sealed partial class MaterialParameters( MaterialValues values )
{
	Color? tint;
	readonly (float? X, float? Y)[] repeats = new (float?, float?)[4];
	readonly Color?[] paint = new Color?[4];
	readonly Vector2[] offsets = new Vector2[4];

	// Texture coordinates for the base, red, green and blue material layers.
	// A second period means the next architecture layer, not another base override.
	void Coordinates( string name, float value )
	{
		string key = name.Replace( " ", "" ).Replace( "_", "" );
		switch ( key )
		{
			case "offsetx." or "offsetxbase" or "uoffset": offsets[0].x = value; return;
			case "offsety." or "offsetybase" or "voffset": offsets[0].y = value; return;
			case "offsetxred": offsets[1].x = value; return;
			case "offsetyred": offsets[1].y = value; return;
			case "offsetxgreen": offsets[2].x = value; return;
			case "offsetygreen": offsets[2].y = value; return;
			case "offsetxblue": offsets[3].x = value; return;
			case "offsetyblue": offsets[3].y = value; return;
			case "utile": key = "tilex."; break;
			case "vtile": key = "tiley."; break;
		}
		if ( Math.Abs( value ) is < 0.001f or > 128 ) return;
		int layer = key switch
		{
			"tilexbase" or "tileybase" or "tilex." or "tiley." => 0,
			"tilexred" or "tileyred" => 1,
			"tilexgreen" or "tileygreen" => 2,
			"tilexblue" or "tileyblue" => 3,
			_ => -1
		};
		if ( layer < 0 ) return;
		if ( key[4] == 'x' ) repeats[layer].X = value;
		else repeats[layer].Y = value;
	}
	float? roughness, metallic, emissionStrength;
	float? leafSpecular, leafTransmission, imposterRoughness;
	Vector3? emissionColor;
	float? tiling, glassOpacity, fillOpacity, fillRoughness;
	Color? glassColor;

	internal readonly record struct Surface( byte SourceBlend, bool TwoSided, float Cutoff, byte ShadingModel )
	{
		internal BlendMode Blend => SourceBlend <= 3 ? (BlendMode)SourceBlend : BlendMode.Translucent;
		internal bool Unlit => ShadingModel == 0;

		static float Clip( float value ) => float.IsFinite( value ) ? Math.Clamp( value, 0, 1 ) : 0.3333f;

		internal static Surface FromMaster( MaterialRecord master ) => new( master.Get<byte>( 12 ),
			master.Get<bool>( 26 ), Clip( master.Get<float>( 21, 0.3333f ) ), master.Get<byte>( 18, 1 ) );

		internal static Surface FromOverrides( MaterialRecord record, Surface? parent )
		{
			// Cooked effective values are also useful if a parent is unavailable.
			bool Override( int flag ) => !parent.HasValue || record.Get<bool>( flag );
			var inherited = parent.GetValueOrDefault();
			return new( Override( 1 ) ? record.Get<byte>( 22 ) : inherited.SourceBlend,
				Override( 5 ) ? record.Get<bool>( 14 ) : inherited.TwoSided,
				Override( 0 ) ? Clip( record.Get<float>( 24, 0.3333f ) ) : inherited.Cutoff,
				Override( 2 ) ? record.Get<byte>( 23, 1 ) : inherited.ShadingModel );
		}
	}

	internal static Surface? ReadSurface( BinaryReader r ) => Surface.FromOverrides(
		new MaterialReader( null, r ).Record( MaterialFieldType.MaterialInstanceBasePropertyOverrides ), null );

	void Scalar( string name, float value )
	{
		if ( !float.IsFinite( value ) ) return;
		Coordinates( name, value );
		if ( name == "roughness" ) roughness = value;
		if ( name == "specularbasevalue" ) leafSpecular = value;
		if ( name == "sss intensuty" ) leafTransmission = value; // Authored spelling.
		if ( name == "roughnessconst" ) imposterRoughness = value;
		if ( name is "emissive intensity" or "emissiveintensity" or "emissive_power" or "emissivepower" )
			emissionStrength = Math.Clamp( value, 0, 32 );
		if ( name == "metallic" ) metallic = value;
		if ( name == "basetilling" && value is > 0 and <= 128 ) tiling = value;
		if ( name == "glassopacity" ) glassOpacity = Math.Clamp( value, 0, 1 );
		if ( name == "fill_opacity" ) fillOpacity = Math.Clamp( value, 0, 1 );
		if ( name == "fill_roughness" ) fillRoughness = Math.Clamp( value, 0, 1 );
	}

	void Vector( string name, Color color )
	{
		if ( !float.IsFinite( color.r ) || !float.IsFinite( color.g ) ||
			!float.IsFinite( color.b ) || !float.IsFinite( color.a ) ) return;
		// Only this family uses the bare Color vector as its whole surface.
		// A texture called Color and color inputs on layered effects are unrelated.
		if ( name is "basecolor" or "base color" or "tint" or "diffuse color" or "tint_color" ||
			name == "color" && values.MasterPath?.StartsWith( "/Game/_Stalker_2/Materials/Simple_Colors/M_simple_color_",
				StringComparison.OrdinalIgnoreCase ) == true ||
			name == "tint." && values.Enabled( "use tint." ) )
			tint = new Color( color.r, color.g, color.b, 1 ); // Tint A is often unrelated to opacity.
		if ( name == "glassbasecolor" ) glassColor = color;
		if ( name is "hue_r_color" or "hue_g_color" or "hue_b_color" && values.Enabled( name[..5] ) )
			paint["rgb".IndexOf( name[4] )] = color;
		if ( name is "tint_channelr" or "tint_channelg" or "tint_channelb" or "tint_channela" &&
			values.Enabled( "usetintchannel" + name[^1], false ) )
			paint["rgba".IndexOf( name[^1] )] = color;
		if ( name is "emissivecolor" or "emissive color" or "emissive_color" or "emissioncolor" )
			emissionColor = new( color.r, color.g, color.b );
	}

	public void Apply( UnrealMaterial material, Func<string, bool> isTexture )
	{
		if ( values.Surface is Surface state )
		{
			material.SourceBlend = state.SourceBlend;
			material.ShadingModel = state.ShadingModel;
			material.Blend = state.Blend;
			material.Unlit = state.Unlit;
			material.TwoSided = state.TwoSided;
			material.AlphaCutoff = state.Cutoff;
		}
		material.Domain = values.Master?.Get<byte>( 11 ) ?? 0;
		material.FullyRough = values.Master?.Get<bool>( 82 ) ?? false;
		material.SecondUv = values.Enabled( "use 2 uv channel? .", false ) ||
			values.Enabled( "use second uv chanel", false ) || values.Enabled( "useuv1", false ) && !values.Enabled( "useuv0", false );
		material.MaskSecondUv = values.Enabled( "rgb mask_uv1", false );
		material.RotateUv = values.Enabled( "uv rotate 90 .", false );

		bool useVt = values.Enabled( "usevirtualtexture_donotrename" );
		bool cleared = false;
		bool foliage = values.HasSwitch( "##issimplygomimposter" );
		foreach ( var (key, entry) in values.Base )
		{
			if ( key.Type == ParameterType.Scalar && entry.Data is float scalar && float.IsFinite( scalar ) )
			{
				Scalar( key.Name, scalar );
				// This master spells its roughness multipliers with a single final S.
				switch ( key.Name )
				{
					case "normal_intensity_red": material.NormalStrength.x = scalar; break;
					case "normal_intensity_green": material.NormalStrength.y = scalar; break;
					case "normal_intensity_blue": material.NormalStrength.z = scalar; break;
					case "normal_intensity_base": material.NormalStrength.w = scalar; break;
					case "roughnes_red": material.RoughnessScale.x = scalar; break;
					case "roughnes_green": material.RoughnessScale.y = scalar; break;
					case "roughnes_blue": material.RoughnessScale.z = scalar; break;
					case "roughnes_base": material.RoughnessScale.w = scalar; break;
				}
			}
			if ( key.Type == ParameterType.Vector && entry.Data is Color color ) Vector( key.Name, color );
			// MD_PostProcess samples screen buffers and overlays, not mesh UVs.
			if ( key.Type != ParameterType.Texture || material.Domain == 4 ) continue;
			cleared |= entry.ClearedTexture;
			if ( entry.TexturePath is not string path || !isTexture( path ) ) continue;
			if ( foliage )
			{
				BindFoliage( material, key.Name, path );
				continue;
			}
			bool vt = key.Name.EndsWith( "_vt", StringComparison.Ordinal );
			string name = vt ? key.Name[..^3] : key.Name;
			// A selected instance input, including an explicit clear, wins even
			// if the other variant was edited on a more recent child. Do not
			// displace an authored input with a master-only placeholder.
			if ( vt != useVt && values.All.TryGetValue( key with { Name = vt ? name : name + "_vt" }, out var other )
				&& (other.ClearedTexture || (other.Depth > 0 || entry.Depth == 0) &&
					other.TexturePath is string alt && isTexture( alt )) ) continue;
			Bind( material, name, path, entry.Depth == 0 );
		}
		if ( !cleared && !foliage && material.Domain != 4 && !ArchitectureMaster && material.Albedo == null && values.Cache != null )
			BindFixedSamples( material, isTexture );

		if ( tint.HasValue ) material.Tint = tint.Value;
		if ( !values.Enabled( "useemissive" ) ) material.Emissive = null;
		else if ( emissionColor.HasValue || emissionStrength.HasValue )
			material.Emission = (emissionColor ?? Vector3.One) * (emissionStrength ?? 1);
		if ( roughness.HasValue ) material.Roughness = roughness.Value;
		if ( foliage && material.ShadingModel == 6 )
		{
			// UE's dielectric specular input is normalized around 0.5. The
			// native combiner exposes a multiplier on its dielectric reflectance.
			material.SpecularScale = values.Enabled( "disablespec", false ) ? 0 : Math.Clamp( leafSpecular ?? 0.5f, 0, 1 ) * 2;
			if ( values.Enabled( "##issimplygomimposter" ) )
				material.Roughness = imposterRoughness ?? material.Roughness;
			else
			{
				material.OneSidedNormal = values.Enabled( "onesidednormal", false );
				if ( values.Enabled( "usesss", false ) ) material.Transmission = Math.Clamp( leafTransmission ?? 0, 0, 1 );
			}
		}
		if ( metallic.HasValue ) material.Metallic = metallic.Value;
		if ( tiling.HasValue ) material.UvScale = tiling.Value;
		Vector2 Scale( int i, Vector2 previous ) => new( repeats[i].X ?? previous.x, repeats[i].Y ?? previous.y );
		material.Tile = Scale( 0, material.Tile );
		if ( values.Enabled( "use tile offset ." ) ) material.Offset = offsets[0];
		for ( int i = 0; i < 3; i++ )
		{
			material.LayerTile[i] = Scale( i + 1, material.LayerTile[i] );
			material.LayerOffset[i] = offsets[i + 1];
		}
		for ( int i = 0; i < paint.Length; i++ )
			if ( paint[i] is Color hue ) material.Paint[i] = hue;
		if ( !material.LayerColor.Any( p => p != null ) && !material.LayerNormal.Any( p => p != null ) &&
			!material.LayerRoughness.Any( p => p != null ) ) material.LayerMask = null;
		if ( !paint.Any( p => p.HasValue ) ) material.HueMask = null;
		LayerColors( material );
		if ( glassOpacity.HasValue ) material.GlassOpacity = glassOpacity.Value;
		if ( fillOpacity.HasValue ) material.DirtOpacity = fillOpacity.Value;
		if ( glassColor.HasValue ) material.Tint = glassColor.Value;
		if ( fillRoughness.HasValue && values.Enabled( "add_dirt_roughness" ) ) material.Roughness = fillRoughness.Value;
		if ( material.Domain == 1 ) DecalParameters.Apply( material, values );
		else MaskedMaterials.Apply( material, values, isTexture );
	}

	// The metal and vehicle permutations expose separate Brightness and HUE
	// inputs for each enabled diffuse sample. HUE_Red tints the red overlay.
	// HUE_R_Color belongs to a different mask that paints the base texture.
	void LayerColors( UnrealMaterial material )
	{
		const string root = "/Game/_Stalker_2/Materials/";
		if ( values.MasterPath is not string master ||
			!(master.Equals( root + "M_PBR_Metal_DB_v2", StringComparison.OrdinalIgnoreCase ) ||
			  master.Equals( root + "M_PBR_Metal_DB", StringComparison.OrdinalIgnoreCase ) ||
			  master.Equals( root + "Material_Vehicle/M_PBR_Vehicle", StringComparison.OrdinalIgnoreCase )) )
			return;

		void Apply( int index, string name, string hue )
		{
			if ( values.All.TryGetValue( new( ParameterType.Scalar, "brightness_" + name ), out var scale ) &&
				scale.Data is float value && float.IsFinite( value ) )
				material.LayerBrightness[index] = Math.Max( 0, value );

			// The generated shader omits this uniform when a palette is selected,
			// or when RGB paint replaces the single HUE input on the base.
			if ( values.Enabled( "use_color_palette_" + name, false ) ||
				index == 3 && values.Enabled( "use_rgb_hue", false ) ||
				!values.All.TryGetValue( new( ParameterType.Vector, hue ), out var tint ) ||
				tint.Data is not Color c || !float.IsFinite( c.r ) || !float.IsFinite( c.g ) || !float.IsFinite( c.b ) )
				return;
			Vector3 rgb = new( c.r, c.g, c.b );
			if ( index == 3 ) material.BaseTint = rgb;
			else material.LayerTint[index] = rgb;
			if ( values.Enabled( "use_hue_" + name + "_with_alpha", false ) ) material.TintWithAlpha[index] = 1;
		}

		if ( material.Albedo != null && values.Enabled( "used_base", false ) ) Apply( 3, "base", "hue" );
		if ( material.LayerMask == null ) return;
		if ( material.LayerColor[0] != null ) Apply( 0, "red", "hue_red" );
		if ( material.LayerColor[1] != null ) Apply( 1, "green", "hue_green" );
		if ( material.LayerColor[2] != null ) Apply( 2, "blue", "hue_blue" );
	}

	// The foliage master has three mutually exclusive sets of samplers. Its
	// default imposter opacity is a maple atlas, unrelated to nearby foliage.
	void BindFoliage( UnrealMaterial material, string name, string path )
	{
		if ( values.Enabled( "##issimplygomimposter" ) )
		{
			switch ( name )
			{
				case "diffusetexture" when values.Enabled( "usediffuse" ):
				case "basecolor" when !values.Enabled( "usediffuse" ): material.Albedo = path; break;
				case "normaltexture" when values.Enabled( "usenormalsg" ):
				case "normal" or "normals" when !values.Enabled( "usediffuse" ): material.Normal = path; break;
				case "opacitymasktexture" when values.Enabled( "useopacitymask" ):
				case "opacitytexture" when values.Enabled( "useopacity" ) && !values.Enabled( "useopacitymask" ):
					material.Opacity = path; break;
			}
		}
		else if ( values.Enabled( "branch", false ) )
		{
			if ( name is "diffuse_vt" or "normal_vt" or "rha_vt" ) material.BindTexture( name, path );
		}
		else
		{
			if ( name == "albedo" ) material.Albedo = path;
			if ( name == "normal_atlas" ) material.Normal = path;
			if ( name == "subsurface" && values.Enabled( "#subsurface texture", false ) && values.Enabled( "usesss", false ) )
				material.TransmissionMap = path;
		}
	}

	// Fixed samplers such as the paper in a VAT effect can sit next to named
	// animation textures. Only fill missing channels with unambiguous samples.
	void BindFixedSamples( UnrealMaterial material, Func<string, bool> isTexture )
	{
		var named = new HashSet<string>( values.Cache.Items( 16 ).Cast<MaterialSoftPath>().Select( x => x.Package ),
			StringComparer.OrdinalIgnoreCase );
		// Overrides can point back to a fixed reference. Do not let a skipped
		// utility, disabled branch or upper layer re-enter as an unnamed sample.
		foreach ( var (key, entry) in values.All )
			if ( key.Type == ParameterType.Texture && entry.TexturePath is string bound ) named.Add( bound );
		var samples = new UnrealMaterial();
		bool multipleColors = false, multipleNormals = false, multiplePacked = false;
		foreach ( MaterialReference reference in values.Cache.Items( 22 ) )
		{
			if ( reference.Path is not string path || !named.Add( path ) ||
				UtilityReference( path, material.Domain == 2 ) || !isTexture( path ) ) continue;
			var previous = (samples.Albedo, samples.Normal, samples.Packed);
			samples.BindTexture( "", path );
			multipleColors |= previous.Albedo != null && previous.Albedo != samples.Albedo;
			multipleNormals |= previous.Normal != null && previous.Normal != samples.Normal;
			multiplePacked |= previous.Packed != null && previous.Packed != samples.Packed;
		}
		if ( !multipleColors ) material.Albedo = samples.Albedo;
		if ( !multipleNormals ) material.Normal ??= samples.Normal;
		if ( !multiplePacked && material.Packed == null && samples.Packed != null )
		{
			material.Packed = samples.Packed;
			material.Layout = samples.Layout;
		}
	}

	void Bind( UnrealMaterial material, string name, string path, bool masterDefault )
	{
		if ( UtilityInput( name ) || path.Equals( EngineDefault, StringComparison.OrdinalIgnoreCase ) ) return;
		// The cooked neutral face normal has a trailing space in its FName.
		if ( name == "a normal texture " ) name = "a normal texture";
		switch ( name )
		{
			case "rgb mask": material.LayerMask = path; return;
			case "hue mask": if ( values.Enabled( "use_rgb_hue" ) ) material.HueMask = path; return;
			case "tintmask": material.HueMask = path; return;
			case "unique normal": if ( values.Enabled( "use unique normal" ) ) material.UniqueNormal = path; return;
			case "diffuse_r" or "diffuse_g" or "diffuse_b":
			case "normal_r" or "normal_g" or "normal_b":
			case "rma_r" or "rma_g" or "rma_b":
				char channel = name[^1];
				int layer = "rgb".IndexOf( channel );
				if ( !values.Enabled( "use" + channel ) ) return;
				if ( name.StartsWith( "diffuse_", StringComparison.Ordinal ) && values.Enabled( "used_" + channel ) )
					material.LayerColor[layer] = path;
				if ( name.StartsWith( "normal_", StringComparison.Ordinal ) && values.Enabled( "usen_" + channel )
					&& !masterDefault ) material.LayerNormal[layer] = path;
				// RMA, RMAH, RHA and RSA all export roughness in red. The green
				// and blue channels have different semantics across these masters.
				if ( name.StartsWith( "rma_", StringComparison.Ordinal ) && values.Enabled( "userma_" + channel )
					&& !masterDefault ) material.LayerRoughness[layer] = path;
				return;
			case "fill_mask":
				if ( values.Enabled( "adddirt" ) && values.Enabled( "add_dirt_opacity" ) ) material.Opacity = path;
				return;
			case "glassbasecolor_tex" when !values.Enabled( "use_glasstexture" ):
			case "diffuse_base" when !values.Enabled( "used_base" ):
			case "normal_base" when !values.Enabled( "usen_base" ):
			case "rma_base" when !values.Enabled( "userma_base" ):
			case "d ." when !values.Enabled( "basecolor ." ):
			case "n ." when !values.Enabled( "normal ." ):
			case "diffuse" when !values.Enabled( "usediffuse" ):
			case "normal" when !values.Enabled( "usenormal" ):
			case "rho" when !values.Enabled( "userho" ):
			case "opacity" when !values.Enabled( "usecustomopacity" ):
			case "doublesidediffuse" when !values.Enabled( "usedoublesidematerial" ):
			case "doublesidenormal" when !values.Enabled( "usedoublesidenormal" ):
				return;
		}
		// Master defaults include debug, weather and projection branches.
		// Restrict default bindings to primary inputs. Instance overrides
		// can still supply a new sample through a game-specific parameter.
		if ( masterDefault && name is not ("d" or "n" or "d ." or "n ." or "rha ." or "diffuse" or "normal" or
			"rma" or "rmae" or "rha" or "rho" or "ra" or "orm" or "diffuse_base" or "normal_base" or "rma_base" or
			"basecolor" or "base color" or "albedo" or "texture" or "color" or "diffuse texture" or "normal texture" or
			"a diffuse texture" or "a normal texture" or "diffusetexture" or "normaltexture" or "normalmap" or
			"difuse" or "water albedo" or "basetexture" or "baset" or "tex" or "sclera_texture" or "asset albedo texture" or
			"bc" or "texture_d" or "colormap" or "normal map" or "texture_n" or "n_texture" or "texture_rma" or "t_rma" or
			"glassbasecolor_tex" or "opacity" or "opacitymask" or "emissive" or "roughness" or "metallic" or "ao") ) return;
		if ( name.Contains( ".." ) || name.StartsWith( "decals " ) || name.StartsWith( "baked " ) ||
			name.Contains( "_r_" ) || name.Contains( "_g_" ) || name.Contains( "_b_" ) ||
			name.EndsWith( "_r" ) || name.EndsWith( "_g" ) || name.EndsWith( "_b" ) ) return;
		string parameter = name switch
		{
			"d ." or "d" or "difuse" or "sclera_texture" or "bc" or "texture_d" or "colormap" => "diffuse",
			"n ." or "n" or "texture_n" or "n_texture" => "normal",
			_ when name.StartsWith( "rmae" ) => "rmae",
			_ => name
		};
		material.BindTexture( parameter, path );
	}
}
