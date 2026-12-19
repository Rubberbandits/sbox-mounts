using System;

namespace UnrealEngine5.Formats;

internal enum BlendMode { Opaque, Masked, Translucent, Additive }
internal readonly record struct DecalInputs( bool ConstantColor, float? Roughness, float RoughnessMultiplier,
	bool MaskAlpha = false, float RadialPower = 0, float ColorMix = 1 );
internal enum MaskLayout { None, Rma, Orm, Mra, Rha, Ra, Rmae, RoughnessOnly }

// One verified opaque M_Arch_01 permutation. Keep the layer numbers, including
// the gap at four. Layer five reuses the blended normal from below it.
internal sealed record MetalLayer( string ColorMap, string NormalMap, Vector4 Uv, float Brightness,
	float NormalIntensity, float RoughnessMult, float RoughnessAdd, Vector3 Variation );
internal readonly record struct MetalBlend( float Normal, float Power, float TopMult );
internal readonly record struct MetalMask( float Multiply, float TopDominate, float UpDown, float Contrast, float Power );
internal sealed record PaintedMetal( MetalLayer Base, MetalLayer Second, MetalLayer Third, MetalLayer Fifth,
	MetalBlend Blend2, MetalBlend Blend3, MetalBlend Blend5, MetalMask Mask3, MetalMask Mask5,
	string Baked, string Grunge, Vector2 BakedTile, Vector2 GrungeTile, float GrungeContrast,
	Vector3 DirtColor, float DirtLevel, float DirtMult, float DirtPower, float DirtRoughness );

/// <summary>Resolved material instance parameters. Use UE object paths for all texture references.</summary>
internal sealed class UnrealMaterial
{
	public string Albedo, Normal, Packed, RoughnessMap, MetallicMap, Occlusion, Emissive, Opacity;
	public MaskLayout Layout = MaskLayout.Rma;
	public PaintedMetal PaintedMetal;
	public UnrealWater Water;
	public bool DiffuseRoughness;
	public float RoughnessAdd;
	public BlendMode Blend { get; set; }
	public byte Domain, SourceBlend, ShadingModel = 1;
	public bool FullyRough;
	public float SpecularScale = 1;
	public bool OneSidedNormal;
	public string TransmissionMap;
	public string DuckweedNoise { get; set; }
	public float Transmission;
	public bool SecondUv, MaskSecondUv, RotateUv;
	public bool TwoSided { get; set; }
	public bool UseVertexColor { get; set; }
	public bool FlipNormalGreen { get; set; }
	public float AlphaCutoff = 0.333f;
	public float UvScale = 1;
	public Vector2 Tile = Vector2.One, Offset;
	public string LayerMask, HueMask, UniqueNormal;
	public readonly string[] LayerColor = new string[3];
	public readonly string[] LayerNormal = new string[3];
	public readonly string[] LayerRoughness = new string[3];
	// RGB overlays, then the underlying material in W.
	public Vector4 NormalStrength = Vector4.One, RoughnessScale = Vector4.One;
	public Vector4 LayerBrightness = Vector4.One;
	public Vector3 BaseTint = Vector3.One;
	public readonly Vector3[] LayerTint = [Vector3.One, Vector3.One, Vector3.One];
	public Vector4 TintWithAlpha = Vector4.Zero;
	public bool VertexLayers;
	public Vector3 WindowPalette;
	public Vector2 SurfaceSV = Vector2.One;
	public float SurfaceHue;
	public readonly Vector2[] LayerTile = [Vector2.One, Vector2.One, Vector2.One];
	public readonly Vector2[] LayerOffset = new Vector2[3];
	public readonly Color[] Paint = [Color.White, Color.White, Color.White, Color.White];
	public bool BlendSeams;
	public bool PackedOpacity;
	public DecalInputs? Decal;
	public bool Glass, Unlit;
	public int ParticleShape;
	public string GlassAlbedo;
	public float GlassOpacity = 0.18f, DirtOpacity = 0.38f;
	public bool ProjectGround;
	public bool ShapeBlades;
	public bool GrassCards { get; set; }
	public bool CanopyCards { get; set; }
	public float Roughness = 0.5f, Metallic = 0f;
	public Color Tint = Color.White;
	public Vector3? Emission { get; set; }

	// Adapted from Braxnet ue_export.py and TextureProcessor.RmaChannels. A named mask
	// parameter wins over a filename. Whole tokens keep "Normal" from matching "ORM".
	static MaskLayout PackedOrder( string name )
	{
		foreach ( string token in name.Split( '_', '-', '.', ' ' ) )
		{
			switch ( token.TrimEnd( '0', '1', '2', '3', '4', '5', '6', '7', '8', '9' ) )
			{
				case "arm" or "aorm" or "orm": return MaskLayout.Orm;
				case "mra": return MaskLayout.Mra;
				case "rma" or "rmah": return MaskLayout.Rma;
				case "rmae": return MaskLayout.Rmae;
				case "rha" or "rho": return MaskLayout.Rha;
				case "ra": return MaskLayout.Ra;
			}
		}
		return MaskLayout.None;
	}

	/// <summary>Best-effort fallback for unknown master materials. Apply parent parameters first.</summary>
	public bool BindTexture( string parameter, string path )
	{
		if ( string.IsNullOrWhiteSpace( path ) ) return false;
		string file = path[(path.LastIndexOfAny( ['/', '\\', '.'] ) + 1)..].ToLowerInvariant();
		string name = (parameter ?? "").ToLowerInvariant();
		// These are overlay samplers. Their _D and _N filenames must never
		// replace the garment, even when they follow diffuse_vt and normal_vt.
		// A standalone patch still binds its own diffuse_vt normally.
		if ( name.StartsWith( "chevron_atlas_", StringComparison.Ordinal ) ) return false;
		// Head masters store the neutral face in A and expression maps in B–E.
		if ( name.Length > 2 && name[0] is >= 'b' and <= 'e' &&
			name[1..].Trim() is "diffuse texture" or "normal texture" ) return false;
		var order = PackedOrder( name );
		// Several masters call every packed input RHA even when it carries metallic.
		var fileOrder = PackedOrder( file );
		if ( order is MaskLayout.Rha or MaskLayout.Rma && fileOrder != MaskLayout.None ) order = fileOrder;
		name = name.Replace( " ", "" ).Replace( "_", "" );
		// Text and impact overlays have their own (often black) masks and flat
		// normals. Binding those to the base layer can hide an entire fence.
		if ( name.StartsWith( "textalpha" ) || name.EndsWith( "mdtex" ) || name.StartsWith( "gecmicro" ) ||
			name.Contains( "mask" ) && (name.Contains( "tint" ) || name.Contains( "color" )) ) return false;
		if ( name == "glassbasecolortex" ) GlassAlbedo = Albedo = path;
		else if ( name.Contains( "normal" ) ) Normal = path;
		else if ( name.Contains( "albedo" ) || name.Contains( "basecolor" ) || name.Contains( "diffuse" ) || name is "color" or "icon" or "texture" or "figuretexture" or "tilletexure" or "diffusetex" ||
			file.EndsWith( "_d_st", StringComparison.Ordinal ) ) Albedo = path;
		else if ( name.Contains( "emiss" ) ) Emissive = path;
		else if ( name.Contains( "opacity" ) || name.Contains( "alpha" ) ) Opacity = path;
		else if ( order != MaskLayout.None || (order = fileOrder) != MaskLayout.None ||
			(name.Contains( "rough" ) && name.Contains( "metal" )) )
		{
			Packed = path;
			Layout = order == MaskLayout.None ? MaskLayout.Rma : order;
		}
		else if ( name.Contains( "roughness" ) ) RoughnessMap = path;
		else if ( name.Contains( "metallic" ) || name.Contains( "metalness" ) ) MetallicMap = path;
		else if ( name.Contains( "occlusion" ) || name == "ao" ) Occlusion = path;
		else
		{
			switch ( file[(file.LastIndexOf( '_' ) + 1)..] )
			{
				case "bc" or "alb" or "albedo" or "basecolor" or "basecolour" or "color" or "diff" or "d" or "b": Albedo = path; break;
				case "nrm" or "normal" or "n": Normal = path; break;
				case "rough" or "roughness" or "r": RoughnessMap = path; break;
				case "metal" or "metallic" or "m": MetallicMap = path; break;
				case "ao" or "occlusion": Occlusion = path; break;
				case "emissive" or "emis" or "glow" or "e": Emissive = path; break;
				case "opacity" or "opac" or "alpha" or "o": Opacity = path; break;
				default: return false;
			}
		}
		return true;
	}
}
