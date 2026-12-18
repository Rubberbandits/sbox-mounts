using System;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>Active surface inputs from the selected M_Arch_01 permutation.</summary>
internal sealed class CompiledArchitecture( MaterialValues values, MaterialUniformSet inputs )
{
	const string Master = "/Game/_Stalker_2/architecture/Materials/Functions/M_Arch_01";
	internal static bool IsMaster( string path ) => string.Equals( path, Master, StringComparison.OrdinalIgnoreCase );

	// Library key, not the material state ID. Other permutations of this same
	// master have different UV sources, layers and channel assignments.
	static readonly byte[] PaintedMetalMap = Convert.FromHexString( "1cf11f1362e7f4340f9e014fd0a2f8baf30847f5" );
	static readonly byte[] PlainMap = Convert.FromHexString( "447a4b0a85b2804c4a8e1bf7f296fa1baad41c08" );

	static bool Matches( string parameter, string name, byte association, int index ) =>
		association == (byte)Association.Global && index == -1 &&
		string.Equals( parameter, name, StringComparison.OrdinalIgnoreCase );

	bool HasTexture( string name, bool virtualOnly = false )
	{
		foreach ( var t in inputs.Textures )
			if ( (t.Kind == MaterialTextureKind.Virtual || !virtualOnly && t.Kind == MaterialTextureKind.Standard2D) &&
				Matches( t.Name, name, t.Association, t.Index ) ) return true;
		return false;
	}

	bool Numeric( string name, ParameterType type, out MaterialVector fallback )
	{
		foreach ( var p in inputs.Numeric )
			if ( p.Type == (byte)type && Matches( p.Name, name, p.Association, p.Index ) )
			{
				fallback = p.Default;
				return true;
			}
		fallback = default;
		return false;
	}

	// Preserve spaces. Even "Tile X ......" and "Tile X  ......" name
	// different samples. The instance value takes precedence over its default.
	bool Scalar( string name, out float result )
	{
		result = 0;
		if ( !Numeric( name, ParameterType.Scalar, out var fallback ) ) return false;
		result = values.All.TryGetValue( new( ParameterType.Scalar, name ), out var entry ) && entry.Depth > 0 && entry.Data is float f
			? f : (float)fallback.X;
		return float.IsFinite( result );
	}

	string Texture( string name, Func<string, bool> available ) =>
		values.All.TryGetValue( new( ParameterType.Texture, name ), out var entry ) &&
		entry.TexturePath is string path && available( path ) ? path : null;

	internal static void Apply( Catalog catalog, UnrealMaterial surface, MaterialValues values, Func<string, bool> available )
	{
		if ( !IsMaster( values.MasterPath ) ||
			values.ShaderMap?.Uniforms is not { } inputs || surface.Domain != 0 || surface.Blend != BlendMode.Opaque ) return;
		var compiled = new CompiledArchitecture( values, inputs );
		compiled.Resolve( catalog, surface, available );
	}

	void Resolve( Catalog catalog, UnrealMaterial surface, Func<string, bool> available )
	{
		// The master itself exposes two utility textures and no surface samples.
		// Skip unknown layouts and permutations with a different base source.
		if ( !HasTexture( "d ." ) )
		{
			if ( PlainMap.AsSpan().SequenceEqual( values.ShaderMap.LibraryHash ) &&
				inputs.Textures.Length == 2 && HasTexture( "color texture" ) && HasTexture( "spare color texture" ) )
			{
				// Both traced base passes produce black and roughness one when
				// screen-space decals are absent. This also covers MI_black_window.
				surface.Albedo = surface.Normal = surface.Packed = null;
				surface.Tint = Color.Black;
				surface.Roughness = 1;
				surface.Metallic = 0;
			}
			return;
		}
		if ( Texture( "d .", available ) is not string albedo ) return;
		surface.Albedo = albedo;
		surface.Normal = HasTexture( "n ." ) ? Texture( "n .", available ) : null;
		if ( !HasTexture( "rha ." ) )
		{
			surface.Packed = null;
			if ( values.Enabled( "roughness bc channel .", false ) && Scalar( "roughness mult .", out float mult ) &&
				Scalar( "roughness add .", out float add ) )
			{
				surface.DiffuseRoughness = true;
				surface.RoughnessScale.w = mult;
				surface.RoughnessAdd = add;
			}
		}
		if ( surface.Normal != null && Scalar( "normal intensity .", out float strength ) )
			surface.NormalStrength.w = strength;
		if ( !surface.VertexLayers )
		{
			if ( Scalar( "diffuse mult.", out float brightness ) ) surface.LayerBrightness.w = Math.Max( 0, brightness );
			if ( !Numeric( "tint.", ParameterType.Vector, out _ ) ) surface.Tint = Color.White;
		}

		if ( !PaintedMetalMap.AsSpan().SequenceEqual( values.ShaderMap.LibraryHash ) ||
			inputs is not { PreshaderOffsetBytes: 336, BufferRegisters: 22, UsesPerInstanceCustomData: true } ||
			inputs.VTStacks.Length != 6 || inputs.Textures.Length != 12 ||
			surface.Normal == null || surface.VertexLayers || surface.TwoSided || surface.Unlit ) return;
		surface.PaintedMetal = Metal( catalog, available );
	}

	PaintedMetal Metal( Catalog catalog, Func<string, bool> available )
	{
		// These equations were traced on exactly this pixel shader. Do not
		// activate a partial blend if a mask was cleared or the cook changed.
		bool complete = true;
		float Read( string name )
		{
			complete &= Scalar( name, out float f );
			return f;
		}
		string Map( string name )
		{
			string path = HasTexture( name, virtualOnly: true ) ? Texture( name, available ) : null;
			complete &= path != null;
			return path;
		}
		Vector3 Variation( string suffix )
		{
			float row = Read( "variationtable " + suffix );
			// Unplaced meshes have no primitive payload. The first column is
			// the neutral preview for this permutation, never the stale Tint.
			if ( row < 0 || row > 4095 || row != (int)row || catalog == null ) return Vector3.One;
			var colors = VariationPalette.Read( catalog, (int)row );
			return colors.Length == 8 ? colors[0] : Vector3.One;
		}
		MetalLayer Layer( string suffix )
		{
			float x = Read( "tile x  " + suffix ), y = Read( "tile y " + suffix );
			var uv = new Vector4( x, y, x * Read( "offset x " + suffix ), y * Read( "offset y " + suffix ) );
			complete &= float.IsFinite( uv.z ) && float.IsFinite( uv.w );
			return new( Map( "d " + suffix ), suffix == "....." ? null : Map( "n " + suffix ), uv,
				Read( "diffuse mult" + suffix ), Read( "normal intensity " + suffix ),
				Read( "roughness mult " + suffix ), Read( "roughness add " + suffix ),
				suffix is "." or ".." ? Variation( suffix ) : Vector3.One );
		}
		MetalBlend Blend( string suffix ) => new( Read( "blend normal" + suffix ), Read( "blend power" + suffix ),
			Read( "top mult" + suffix ) );
		MetalMask Mask( string suffix ) => new( Read( "multiply " + suffix ), Read( "top dominate " + suffix ),
			Read( "up\\down " + suffix ), Read( "mask contrast " + suffix ), Read( "mask power " + suffix ) );

		const string dirt = "dirt out color ...";
		if ( !Numeric( dirt, ParameterType.Vector, out var fallback ) ) return null;
		Vector3 color = values.All.TryGetValue( new( ParameterType.Vector, dirt ), out var entry ) && entry.Depth > 0 && entry.Data is Color c
			? new( c.r, c.g, c.b ) : new( (float)fallback.X, (float)fallback.Y, (float)fallback.Z );
		if ( !UnrealSpace.Finite( color ) ) return null;
		var result = new PaintedMetal( Layer( "." ), Layer( ".." ), Layer( "..." ), Layer( "....." ),
			Blend( ".." ), Blend( "..." ), Blend( "....." ), Mask( "..." ), Mask( "....." ),
			Map( "baked mask" ), Map( "grunge mask ." ),
			new( Read( "tile x  ......" ), Read( "tile y ......" ) ), new( Read( "tile x ......" ), Read( "tile y ......." ) ),
			Read( "grunge mask contrast..." ), color, Read( "dirt out level ..." ),
			Read( "dirt out mult ..." ), Read( "dirt out power ..." ), Read( "dirt out rough ..." ) );
		return complete ? result : null;
	}
}
