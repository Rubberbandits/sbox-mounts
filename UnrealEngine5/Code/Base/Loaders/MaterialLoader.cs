using Sandbox;
using Sandbox.Mounting;
using System;
using UnrealEngine5.Formats;
using BlendMode = UnrealEngine5.Formats.BlendMode;

namespace UnrealEngine5.Base;

internal sealed class TextureLoader( Func<int, CookedTexture> read, int limit = 16384, Func<string, int, Texture> stream = null ) : ResourceLoader<GameMount>
{
	// Key a texture child by its actual mip cap. E.g. mid color and near
	// normal maps can use the same 1024 child, even across material tiers.
	static readonly (int Limit, string Name)[] children =
	[
		(2048, "world_color.vtex"), (1024, "world.vtex"), (512, "world_detail.vtex"),
		(256, "world_256.vtex"), (128, "world_128.vtex")
	];

	protected override ResourceLoader ResolveChild( string name, out ResourceType type )
	{
		type = ResourceType.Texture;
		if ( limit != 16384 ) return null;
		int size = WorldLimit( name );
		return size > 0 ? new TextureLoader( read, size, stream ) { Flags = ResourceFlags.DeveloperOnly } : null;
	}

	internal static int WorldLimit( string name )
	{
		foreach ( var child in children )
			if ( child.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) ) return child.Limit;
		return 0;
	}

	internal static string WorldName( int size )
	{
		foreach ( var child in children )
			if ( child.Limit == size ) return child.Name;
		throw new ArgumentOutOfRangeException( nameof( size ) );
	}

	// Private HLOD colors have already been read with the map. Their GPU
	// blocks are stored smallest mip first. Retain at least the last resident
	// mip even when a cook has stripped the tail or provided a single level.
	internal static CookedTexture EmbeddedColor( CookedTexture source, int size )
	{
		int w = source.Width, h = source.Height, count = source.MipCount;
		if ( count <= 1 || Math.Max( w, h ) <= size || source.Cube || source.ArraySlices != 0 ) return source;
		int blockBytes = source.Format switch
		{
			ImageFormat.DXT1 => 8,
			ImageFormat.DXT3 or ImageFormat.DXT5 or ImageFormat.BC7 => 16,
			_ => 0
		};
		if ( blockBytes == 0 ) return source;
		int bytes = source.Pixels.Length;
		while ( count > 1 && Math.Max( w, h ) > size )
		{
			int top = checked(((w + 3) / 4) * ((h + 3) / 4) * blockBytes);
			if ( bytes - top < blockBytes ) return source;
			bytes -= top;
			w = Math.Max( 1, w >> 1 );
			h = Math.Max( 1, h >> 1 );
			count--;
		}
		return source with { Width = w, Height = h, MipCount = count, Pixels = source.Pixels[..bytes] };
	}

	protected override object Load() => stream?.Invoke( Path, limit ) ?? Create( Path, read( limit ) );

	internal static Texture Create( string name, CookedTexture texture ) =>
		texture.ArraySlices > 0 ? Texture.CreateArray( texture.Width, texture.Height, texture.ArraySlices, texture.Format )
			.WithName( name ).WithMips( texture.MipCount ).WithStaticUsage().WithData( texture.Pixels ).Finish() :
		texture.Cube ? Texture.CreateCube( texture.Width, texture.Height, texture.Format ).WithName( name )
			.WithMips( texture.MipCount ).WithStaticUsage().WithData( texture.Pixels ).Finish() :
		Texture.Create( texture.Width, texture.Height, texture.Format ).WithName( name )
			.WithMips( texture.MipCount ).WithStaticUsage().WithData( texture.Pixels ).Finish();
}

internal sealed partial class MaterialLoader( Func<UnrealMaterial> read, bool world = false,
	Func<string, CookedTexture> decalTexture = null, Func<UnrealMaterial, CookedTexture> cached = null ) : ResourceLoader<GameMount>
{
	internal Func<string, WorldLod?, bool, WaterPass, Material> Compiled { get; init; }
	internal bool WaterChildren { get; init; }
	WaterPass Pass { get; init; }
	bool WireCoverage { get; init; }
	WorldLod Tier { get; init; }

	internal readonly record struct WorldProfile( WorldLod Tier, string Material, string Wire, int Color, int Surface, int Detail );
	static readonly WorldProfile[] profiles =
	[
		new( WorldLod.Near, "world.vmat", "wire.vmat", 2048, 1024, 512 ),
		new( WorldLod.Mid, "world_mid.vmat", "wire_mid.vmat", 1024, 512, 256 ),
		new( WorldLod.Far, "world_far.vmat", "wire_far.vmat", 512, 256, 128 ),
		new( WorldLod.Proxy, "world_proxy.vmat", "wire_proxy.vmat", 256, 128, 128 )
	];

	internal static WorldProfile Profile( WorldLod tier )
	{
		if ( tier == WorldLod.Native ) tier = WorldLod.Near;
		foreach ( var profile in profiles )
			if ( profile.Tier == tier ) return profile;
		throw new ArgumentOutOfRangeException( nameof( tier ) );
	}

	internal static bool TryWorldChild( string name, out WorldLod tier, out bool wire )
	{
		foreach ( var profile in profiles )
		{
			wire = profile.Wire.Equals( name, StringComparison.OrdinalIgnoreCase );
			if ( !wire && !profile.Material.Equals( name, StringComparison.OrdinalIgnoreCase ) ) continue;
			tier = profile.Tier;
			return true;
		}
		tier = default;
		wire = false;
		return false;
	}

	protected override ResourceLoader ResolveChild( string name, out ResourceType type )
	{
		if ( decalTexture != null && name.Equals( "projection.decal", StringComparison.OrdinalIgnoreCase ) )
		{
			type = ResourceType.GameResource;
			return new DecalLoader( read, decalTexture, cached );
		}
		type = ResourceType.Material;
		if ( WaterChildren && !world && (name == BodyName || name == LayerName) )
			return new MaterialLoader( read, true )
			{
				Flags = ResourceFlags.DeveloperOnly,
				Compiled = Compiled,
				Pass = name == BodyName ? WaterPass.Body : WaterPass.Layer
			};
		return !world && TryWorldChild( name, out var tier, out var wire )
			? new MaterialLoader( read, true ) { Flags = ResourceFlags.DeveloperOnly, Tier = tier, WireCoverage = wire, Compiled = Compiled } : null;
	}

	protected override object Load() => Compiled?.Invoke( Path, world ? Tier : null, WireCoverage, Pass )
		?? Create( Host, Path, read(), world, WireCoverage, tier: Tier, pass: Pass );

	internal static Material Create( GameMount host, string path, UnrealMaterial data, bool world, bool wire,
		CookedTexture embeddedColor = null, WorldLod tier = WorldLod.Near, WaterPass pass = WaterPass.Mesh )
	{
		var profile = world ? Profile( tier ) : default;
		Texture LoadTexture( string asset, int limit )
		{
			var uri = host.FindAsset( ResourceType.Texture, asset );
			if ( world && uri != null ) uri += "/" + TextureLoader.WorldName( limit == 0 ? profile.Surface : limit );
			var texture = uri is null ? null : Texture.Load( uri );
			return texture is { IsError: false } ? texture : null;
		}
		int limit = data.ShapeBlades ? profile.Surface : profile.Color;
		var local = embeddedColor == null ? null : TextureLoader.Create( path + "/color.vtex",
			world ? TextureLoader.EmbeddedColor( embeddedColor, limit ) : embeddedColor );
		return Parameters( data, world, wire, profile, LoadTexture, Texture.White, local, pass ).Create( path );
	}

	internal static SurfaceParameters<T> Parameters<T>( UnrealMaterial data, bool world, bool wire,
		WorldProfile profile, Func<string, int, T> load, T white, T local = null, WaterPass pass = WaterPass.Mesh ) where T : class
	{
		if ( data.Water is { } water && local == null && !wire )
			return WaterParameters( water, profile, pass, load, white );

		if ( data.PaintedMetal is { } metal && local == null && !wire &&
			CreateMetal( metal, profile, load ) is { } painted ) return painted;

		var material = new SurfaceParameters<T>( "shaders/ue5/surface.shader" );
		material.Set( "g_bWireCoverage", wire );
		bool blades = world && data.ShapeBlades && data.Blend == BlendMode.Opaque;
		material.SetFeature( "F_ALPHA_TEST", data.Blend == BlendMode.Masked || blades ? 1 : 0 );
		material.Set( "g_bShapeBlades", blades );
		material.SetFeature( "F_TRANSLUCENT", data.Blend == BlendMode.Translucent ? 1 : 0 );
		material.SetFeature( "F_ADDITIVE", data.Blend == BlendMode.Additive ? 1 : 0 );
		material.SetFeature( "F_RENDER_BACKFACES", data.TwoSided ? 1 : 0 );

		bool Bind( string slot, string asset, int limit = 0 )
		{
			var texture = load( asset, limit );
			material.SetTexture( slot, texture ?? white );
			return texture != null;
		}

		int colorLimit = data.ShapeBlades ? profile.Surface : profile.Color;
		if ( local != null ) material.SetTexture( "g_tColor", local );
		else Bind( "g_tColor", data.Albedo, colorLimit );
		material.Set( "g_vBaseUv", new Vector4( data.Tile.x, data.Tile.y, data.Offset.x, data.Offset.y ) );
		material.Set( "g_bBlendSeams", data.BlendSeams );
		bool layers = Bind( "g_tLayerMask", data.LayerMask ) || data.VertexLayers;
		material.Set( "g_bHasLayers", layers );
		material.Set( "g_bVertexLayers", data.VertexLayers );
		material.Set( "g_vWindowPalette", data.WindowPalette );
		material.Set( "g_vSurfaceHSV", new Vector3( data.SurfaceHue, data.SurfaceSV.x, data.SurfaceSV.y ) );
		material.Set( "g_vBaseTint", data.BaseTint );
		material.Set( "g_vTintWithAlpha", data.TintWithAlpha );
		material.Set( "g_bHasHue", Bind( "g_tHueMask", data.HueMask ) );
		var alphaPaint = data.Paint[3];
		material.Set( "g_vPaintAlpha", new Vector3( alphaPaint.r, alphaPaint.g, alphaPaint.b ) );
		material.Set( "g_bFullyRough", data.FullyRough );
		material.Set( "g_flSpecularScale", data.SpecularScale );
		// A small nonzero scale still gives a full grazing reflection on thin grass.
		// Keep both lobes independently switchable for editor comparisons.
		material.Set( "g_bDisableSpecular", world && data.GrassCards );
		material.Set( "g_bDisableScreenReflections", world && data.GrassCards );
		material.Set( "g_bCanopyCoverage", world && data.CanopyCards );
		material.Set( "g_bHasDuckweedNoise", Bind( "g_tDuckweedNoise", data.DuckweedNoise ) );
		material.Set( "g_bOneSidedNormal", data.OneSidedNormal );
		material.Set( "g_flLeafTransmission", data.Transmission );
		material.Set( "g_bHasLeafTransmission", Bind( "g_tLeafTransmissionMap",
			data.Transmission > 0 ? data.TransmissionMap : null, profile.Detail ) );
		material.Set( "g_bSecondUv", data.SecondUv );
		material.Set( "g_bMaskSecondUv", data.MaskSecondUv );
		material.Set( "g_bRotateUv", data.RotateUv );
		material.Set( "g_bHasUniqueNormal", Bind( "g_tUniqueNormal", data.UniqueNormal ) );
		var layerEnabled = Vector3.Zero;
		var normalStrength = data.NormalStrength;
		var roughnessScale = data.RoughnessScale;
		for ( int i = 0; i < 3; i++ )
		{
			string suffix = i == 0 ? "Red" : i == 1 ? "Green" : "Blue";
			var tile = data.LayerTile[i];
			bool present = Bind( "g_tLayer" + suffix, layers ? data.LayerColor[i] : null, profile.Detail );
			// A zero strength deliberately flattens a layer. Reserve -1 for a
			// missing sample, which must leave the underlying material intact.
			normalStrength[i] = Bind( "g_tLayer" + suffix + "Normal", layers ? data.LayerNormal[i] : null, profile.Detail )
				? Math.Max( normalStrength[i], 0 ) : -1;
			roughnessScale[i] = Bind( "g_tLayer" + suffix + "Packed", layers ? data.LayerRoughness[i] : null, profile.Detail )
				? Math.Max( roughnessScale[i], 0 ) : -1;
			var paint = data.Paint[i];
			var offset = data.LayerOffset[i];
			layerEnabled[i] = present ? 1 : 0;
			material.Set( "g_vLayer" + suffix + "Uv", new Vector4( tile.x, tile.y, offset.x, offset.y ) );
			material.Set( "g_vLayer" + suffix + "Tint", data.LayerTint[i] );
			material.Set( "g_vPaint" + suffix, new Vector3( paint.r, paint.g, paint.b ) );
		}
		material.Set( "g_vLayerEnabled", layerEnabled );
		material.Set( "g_vLayerBrightness", data.LayerBrightness );
		material.Set( "g_vNormalStrength", normalStrength );
		material.Set( "g_vRoughnessScale", roughnessScale );
		material.Set( "g_bDiffuseRoughness", data.DiffuseRoughness );
		material.Set( "g_flRoughnessAdd", data.RoughnessAdd );
		bool emissive = Bind( "g_tEmissive", data.Emissive );
		bool masks = Bind( "g_tPacked", data.Packed );
		material.Set( "g_vTint", new Vector4( data.Tint.r, data.Tint.g, data.Tint.b, data.Tint.a ) );
		material.Set( "g_vEmission", data.Emission ?? (emissive ? Vector3.One : Vector3.Zero) );
		material.Set( "g_flMaskLayout", masks ? (float)data.Layout : 0f );
		material.Set( "g_bPackedOpacity", masks && data.PackedOpacity );
		material.Set( "g_flAlphaCutoff", Math.Clamp( data.AlphaCutoff, 0, 1 ) );
		material.Set( "g_flUvScale", data.UvScale );
		material.Set( "g_bProjectGround", data.ProjectGround );
		material.Set( "g_bGlass", data.Glass );
		material.Set( "g_bUseUnlit", data.Unlit );
		material.Set( "g_flParticleShape", (float)data.ParticleShape );
		material.Set( "g_flGlassOpacity", data.GlassOpacity );
		material.Set( "g_flDirtOpacity", data.DirtOpacity );
		material.Set( "g_flRoughness", Math.Clamp( data.Roughness, 0, 1 ) );
		material.Set( "g_flMetallic", Math.Clamp( data.Metallic, 0, 1 ) );
		material.Set( "g_bUseVertexColor", data.UseVertexColor );
		material.Set( "g_bFlipNormalGreen", data.FlipNormalGreen );
		material.Set( "g_bHasNormal", Bind( "g_tNormal", data.Normal ) );
		material.Set( "g_bHasRoughness", Bind( "g_tRoughnessMap", data.RoughnessMap ) );
		material.Set( "g_bHasMetallic", Bind( "g_tMetallicMap", data.MetallicMap ) );
		material.Set( "g_bHasOcclusion", Bind( "g_tOcclusionMap", data.Occlusion ) );
		material.Set( "g_bHasOpacity", Bind( "g_tOpacityMap", data.Opacity ) );
		return material;
	}

	// Preflight all nine dependencies before choosing the shader. A missing
	// mask must fall back to the base surface instead of painting the mesh white.
	static SurfaceParameters<T> CreateMetal<T>( PaintedMetal data, WorldProfile profile, Func<string, int, T> load ) where T : class
	{
		var baked = load( data.Baked, profile.Surface );
		var grunge = load( data.Grunge, profile.Surface );
		if ( baked == null || grunge == null ) return null;
		MetalLayer[] layers = [data.Base, data.Second, data.Third, data.Fifth];
		var colors = new T[4];
		var normals = new T[3];
		for ( int i = 0; i < layers.Length; i++ )
		{
			colors[i] = load( layers[i].ColorMap, i == 0 ? profile.Color : profile.Detail );
			if ( colors[i] == null ) return null;
			if ( i == normals.Length ) break;
			normals[i] = load( layers[i].NormalMap, i == 0 ? profile.Surface : profile.Detail );
			if ( normals[i] == null ) return null;
		}
		var material = new SurfaceParameters<T>( "shaders/ue5/painted_metal.shader" );
		for ( int i = 0; i < layers.Length; i++ )
		{
			string suffix = i switch { 0 => "", 1 => "2", 2 => "3", _ => "5" };
			var layer = layers[i];
			material.SetTexture( "g_tColor" + suffix, colors[i] );
			if ( i < normals.Length ) material.SetTexture( "g_tNormal" + suffix, normals[i] );
			material.Set( "g_vUv" + suffix, layer.Uv );
			material.Set( "g_vSurface" + suffix, new Vector4( layer.Brightness, layer.NormalIntensity,
				layer.RoughnessMult, layer.RoughnessAdd ) );
		}
		material.Set( "g_vVariation", data.Base.Variation );
		material.Set( "g_vVariation2", data.Second.Variation );
		material.SetTexture( "g_tBaked", baked );
		material.SetTexture( "g_tGrunge", grunge );
		material.Set( "g_vMaskTiles", new Vector4( data.BakedTile.x, data.BakedTile.y, data.GrungeTile.x, data.GrungeTile.y ) );
		material.Set( "g_flGrungeContrast", data.GrungeContrast );
		static Vector3 Top( MetalBlend b ) => new( b.Normal, b.Power, b.TopMult );
		static Vector4 Mask( MetalMask m ) => new( m.Multiply, m.TopDominate, m.UpDown, m.Contrast );
		material.Set( "g_vTop2", Top( data.Blend2 ) );
		material.Set( "g_vTop3", Top( data.Blend3 ) );
		material.Set( "g_vTop5", Top( data.Blend5 ) );
		material.Set( "g_vMask3", Mask( data.Mask3 ) );
		material.Set( "g_vMask5", Mask( data.Mask5 ) );
		material.Set( "g_vMaskPower", new Vector2( data.Mask3.Power, data.Mask5.Power ) );
		material.Set( "g_vDirtColor", data.DirtColor );
		material.Set( "g_vDirt", new Vector4( data.DirtLevel, data.DirtMult, data.DirtPower, data.DirtRoughness ) );
		return material;
	}
}
