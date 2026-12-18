import sbox.surface.v1;

// An instance can select a palette entry without cloning a shared material.
// W distinguishes missing instance data from an authored black paint.
[Attribute( "UE5WindowPaint" )] float4 g_vUE5WindowPaint = float4( 1, 1, 1, 0 );

// Scale the tangent slope, preserving the original direction at strength one.
float3 UnrealLayerNormal( float2 sampleRG, float strength )
{
	float3 n = ComputeNormalFromRGTexture( sampleRG );
	return normalize( float3( n.xy * strength, max( 0.001, n.z ) ) );
}

// Some DA maps store a paint mask in alpha. It limits only the tint,
// independently of the brightness and material coverage.
float3 UnrealLayerColor( float4 texel, float3 tint, float brightness, float maskTint )
{
	return texel.rgb * brightness * lerp( float3( 1 ), tint, lerp( 1.0, texel.a, maskTint ) );
}

public struct UnrealVaryings
{
	public float4 Color : COLOR0;
}

[Stream( Stream.Color ), ShaderFlagIf( "alphatest", "AlphaTest" )]
public struct UnrealSurface : ISurface
{
	typealias Varyings = UnrealVaryings;

	[Feature, AlphaTest] bool AlphaTest;
	[Feature, Blend( BlendMode.Alpha )] bool Translucent;
	[Feature, Blend( BlendMode.Additive )] bool Additive;
	[Feature, TwoSided] bool RenderBackfaces;

	[Srgb, Opacity, TextureAttribute( "RepresentativeTexture" )] Texture2D Color;
	[Srgb] Texture2D Emissive;
	Texture2D Normal;
	Texture2D Packed;
	Texture2D RoughnessMap;
	Texture2D MetallicMap;
	Texture2D OcclusionMap;
	Texture2D OpacityMap;
	Texture2D DuckweedNoise;
	bool HasDuckweedNoise;
	bool CanopyCoverage;
	[Srgb] Texture2D LeafTransmissionMap;
	float SpecularScale = 1;
	bool DisableSpecular;
	bool DisableScreenReflections;
	float LeafTransmission;
	bool HasLeafTransmission;
	bool OneSidedNormal;

	// Masks and baked normals use mesh UVs. Tiling belongs to the individual material layer.
	Texture2D LayerMask;
	Texture2D HueMask;
	Texture2D UniqueNormal;
	[Srgb] Texture2D LayerRed;
	[Srgb] Texture2D LayerGreen;
	[Srgb] Texture2D LayerBlue;
	Texture2D LayerRedNormal;
	Texture2D LayerGreenNormal;
	Texture2D LayerBlueNormal;
	Texture2D LayerRedPacked;
	Texture2D LayerGreenPacked;
	Texture2D LayerBluePacked;
	float4 NormalStrength = float4( -1, -1, -1, 1 );
	float4 RoughnessScale = float4( -1, -1, -1, 1 );
	bool DiffuseRoughness;
	float RoughnessAdd;
	float4 LayerBrightness = 1;
	float4 TintWithAlpha;
	float3 BaseTint = 1;
	float3 LayerRedTint = 1;
	float3 LayerGreenTint = 1;
	float3 LayerBlueTint = 1;
	bool VertexLayers;
	float3 WindowPalette;
	float3 SurfaceHSV = float3( 0, 1, 1 );
	float4 BaseUv = float4( 1, 1, 0, 0 );
	float4 LayerRedUv;
	float4 LayerGreenUv;
	float4 LayerBlueUv;
	float3 LayerEnabled;
	float3 PaintRed = 1;
	float3 PaintGreen = 1;
	float3 PaintBlue = 1;
	float3 PaintAlpha = 1;
	bool FullyRough;
	bool SecondUv;
	bool MaskSecondUv;
	bool RotateUv;
	bool HasLayers;
	bool HasHue;
	bool HasUniqueNormal;
	bool BlendSeams;

	float4 Tint = 1;
	float3 Emission;
	float Roughness = 0.5;
	float Metallic;
	float MaskLayout;
	float AlphaCutoff = 0.333;
	float UvScale = 1;
	bool ProjectGround;
	bool ShapeBlades;
	bool Glass;
	bool UseUnlit;
	float ParticleShape;
	float GlassOpacity = 0.18;
	float DirtOpacity = 0.38;
	bool UseVertexColor;
	bool HasNormal;
	bool FlipNormalGreen;
	bool HasRoughness;
	bool HasMetallic;
	bool HasOcclusion;
	bool HasOpacity;
	bool PackedOpacity;

	bool WireCoverage;

	// The two pole wires are open tubes running along object X. Preserve the
	// centerline and approach a one-pixel silhouette in the 864 px, 80 degree
	// audit view. The native vertex hook exposes distance, but no viewport.
	public void Vertex( inout WorldVertexInput v, inout Varyings values )
	{
		if ( !WireCoverage ) return;
		float radius = length( v.ObjectPosition.yz );
		float target = distance( v.Camera, v.Position ) * 0.0011;
		v.Position += normalize( v.Normal ) * clamp( target - radius, 0.0, 4.0 );
	}

	public void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )
	{
		float2 repeat = BaseUv.xy * UvScale;
		float2 secondary = i.Uv2;
		float2 sx = ddx( secondary ), sy = ddy( secondary );
		bool hasSecond = dot( sx, sx ) + dot( sy, sy ) > 0;
		float2 primary = SecondUv && hasSecond ? secondary : i.Uv;
		float2 dx = SecondUv && hasSecond ? sx : i.UvDdx;
		float2 dy = SecondUv && hasSecond ? sy : i.UvDdy;
		if ( RotateUv )
		{
			primary = float2( 1 - primary.y, primary.x );
			dx = float2( -dx.y, dx.x );
			dy = float2( -dy.y, dy.x );
		}
		float2 uv = primary * repeat + BaseUv.zw;
		dx *= repeat;
		dy *= repeat;
		float4 base = i.SampleGrad( Color, uv, dx, dy );
		// Some plaster scans contain baked edge shading. Crossfade only in
		// a narrow band straddling the repeat, leaving the interior sharp.
		float seam = 0;
		if ( BlendSeams )
		{
			float2 edge = abs( frac( uv + 0.5 ) - 0.5 );
			seam = 1 - smoothstep( 0.0, 0.065, min( edge.x, edge.y ) );
			base = lerp( base, i.SampleGrad( Color, uv + 0.5, dx, dy ), seam );
		}
		if ( HasHue )
		{
			float4 weights = saturate( i.Sample( HueMask, i.Uv ) );
			// Independent gates. A disabled channel has identity tint and
			// must not erase a preceding tint when a mask is white.
			base.rgb *= lerp( float3( 1, 1, 1 ), PaintRed, weights.r );
			base.rgb *= lerp( float3( 1, 1, 1 ), PaintGreen, weights.g );
			base.rgb *= lerp( float3( 1, 1, 1 ), PaintBlue, weights.b );
			base.rgb *= lerp( float3( 1, 1, 1 ), PaintAlpha, weights.a );
		}
		if ( ProjectGround )
		{
			// World-space projection keeps the four-metre pattern continuous as
			// the ground turns up a bank, including faces with collapsed mesh UVs.
			float3 p = i.Position * 0.00635;
			float3 w = pow( abs( i.Normal ), 4.0 );
			w /= max( dot( w, float3( 1, 1, 1 ) ), 0.0001 );
			base = i.Sample( Color, p.yz ) * w.x + i.Sample( Color, p.xz ) * w.y + i.Sample( Color, p.xy ) * w.z;
		}
		float4 tint = Tint * i.VertexTint;
		if ( UseVertexColor ) tint *= i.Varyings.Color;
		float4 mask = 1;
		if ( MaskLayout > 0 )
		{
			mask = i.SampleGrad( Packed, uv, dx, dy );
			if ( BlendSeams ) mask = lerp( mask, i.SampleGrad( Packed, uv + 0.5, dx, dy ), seam );
		}
		float alpha = HasOpacity ? i.SampleGrad( OpacityMap, uv, dx, dy ).r : PackedOpacity ? mask.b : base.a;
		if ( HasDuckweedNoise )
		{
			// The grayscale paint approaches white at the patch rim. Overlay
			// the master's noise on inverse paint to retain cutouts in coarse mips.
			float edge = saturate( 1 - i.Varyings.Color.r );
			float noise = i.SampleGrad( DuckweedNoise, uv, dx, dy ).r;
			alpha *= edge < 0.5 ? 2 * edge * noise : 1 - 2 * (1 - edge) * (1 - noise);
		}
		if ( ShapeBlades && i.Varyings.Color.a < 0.001 )
		{
			float3 b = i.Varyings.Color.rgb;
			if ( abs( b.r + b.g + b.b - 1 ) < 0.01 )
				alpha = saturate( 27 * b.r * b.g * b.b );
		}
		if ( ParticleShape > 0 )
		{
			float2 p = i.Uv * 2 - 1;
			if ( ParticleShape == 2 ) p.x *= 5;
			float coverage = ParticleShape == 3 ? 0.45 * saturate( 1 - 6 * abs( length( p ) - 0.72 ) )
				: saturate( 1 - dot( p, p ) );
			alpha *= coverage * coverage;
		}
		if ( Glass ) alpha = lerp( GlassOpacity, max( GlassOpacity, DirtOpacity ), HasOpacity ? alpha : 0 );
		o.Opacity = tint.a * (AlphaTest || Translucent || Additive ? alpha : 1);
		o.AlphaTestReference = AlphaCutoff;
		o.OpacityUvScale = repeat;
		// A canopy leaf is an opaque cutout. Carry its fractional silhouette
		// separately from the opacity of the lit, fogged surface. Match the
		// authored clip in single-sample passes and smooth it for MSAA.
		if ( AlphaTest && CanopyCoverage )
		{
			float width = max( fwidth( alpha ), 1.0 / 255.0 );
			o.Coverage = alpha < 1.0 / 255.0 ? 0 : saturate( 0.5 + (alpha - AlphaCutoff) / width );
			o.Opacity = tint.a;
		}
		o.Additive = Additive;
		o.Unlit = UseUnlit;
		o.Emission = i.SampleGrad( Emissive, uv, dx, dy ).rgb * Emission;

		float3 normalTS = float3( 0, 0, 1 );
		if ( HasNormal )
		{
			float2 xy = i.SampleGrad( Normal, uv, dx, dy ).rg;
			if ( BlendSeams ) xy = lerp( xy, i.SampleGrad( Normal, uv + 0.5, dx, dy ).rg, seam );
			normalTS = UnrealLayerNormal( xy, NormalStrength.w );
		}

		// Braxnet's RMA, ORM/ARM/AORM and MRA packing. Keep GPU-compressed mips intact.
		float3 rma = float3( ProjectGround ? base.a : Roughness, Metallic, 1 );
		if ( MaskLayout > 0 )
		{
			rma = MaskLayout == 2 ? mask.gbr : MaskLayout == 3 ? mask.grb : mask.rgb;
			// RHA/RHO use G for height. RA carries occlusion in G.
			if ( MaskLayout == 4 ) rma = float3( mask.r, Metallic, PackedOpacity ? 1 : mask.b );
			if ( MaskLayout == 5 ) rma = float3( mask.r, Metallic, mask.g );
			if ( MaskLayout == 6 ) o.Emission *= mask.a;
			if ( MaskLayout == 7 ) rma = float3( mask.r, Metallic, 1 );
		}
		// Apply each authored multiplier in linear space before the next
		// layer covers it. The tire and its hub share one material.
		float3 baseTint = BaseTint, greenTint = LayerGreenTint, blueTint = LayerBlueTint;
		if ( VertexLayers && g_vUE5WindowPaint.w > 0 )
		{
			baseTint = lerp( baseTint, g_vUE5WindowPaint.rgb, WindowPalette.x );
			greenTint = lerp( greenTint, g_vUE5WindowPaint.rgb, WindowPalette.y );
			blueTint = lerp( blueTint, g_vUE5WindowPaint.rgb, WindowPalette.z );
		}
		// The BC channel is linear diffuse red before variation, tint and brightness.
		float rough = DiffuseRoughness ? saturate( base.r * RoughnessScale.w + RoughnessAdd ) :
			saturate( ( HasRoughness ? i.SampleGrad( RoughnessMap, uv, dx, dy ).r : rma.r ) * RoughnessScale.w );
		base.rgb = UnrealLayerColor( base, baseTint, LayerBrightness.w, TintWithAlpha.w );
		if ( HasLayers )
		{
			float3 weights = VertexLayers ? saturate( i.Varyings.Color.rgb ) :
				saturate( MaskSecondUv && hasSecond ? i.SampleGrad( LayerMask, secondary, sx, sy ).rgb :
					i.SampleGrad( LayerMask, i.Uv, i.UvDdx, i.UvDdy ).rgb );
			float2 ur = i.Uv * LayerRedUv.xy + LayerRedUv.zw;
			float2 ug = i.Uv * LayerGreenUv.xy + LayerGreenUv.zw;
			float2 ub = i.Uv * LayerBlueUv.xy + LayerBlueUv.zw;
			// GPU-driven resolves only provide the original UV derivatives.
			// Match each overlay's mip across its color, normal and roughness.
			float2 rx = i.UvDdx * LayerRedUv.xy,   ry = i.UvDdy * LayerRedUv.xy;
			float2 gx = i.UvDdx * LayerGreenUv.xy, gy = i.UvDdy * LayerGreenUv.xy;
			float2 bx = i.UvDdx * LayerBlueUv.xy,  by = i.UvDdy * LayerBlueUv.xy;
			// Each layer has independent color, normal and RMA switches.
			// Missing inputs leave the previous layer's property intact.
			if ( LayerEnabled.r > 0 ) base.rgb = lerp( base.rgb, UnrealLayerColor( i.SampleGrad( LayerRed, ur, rx, ry ),
				LayerRedTint, LayerBrightness.r, TintWithAlpha.r ), weights.r );
			if ( LayerEnabled.g > 0 ) base.rgb = lerp( base.rgb, UnrealLayerColor( i.SampleGrad( LayerGreen, ug, gx, gy ),
				greenTint, LayerBrightness.g, TintWithAlpha.g ), weights.g );
			if ( LayerEnabled.b > 0 ) base.rgb = lerp( base.rgb, UnrealLayerColor( i.SampleGrad( LayerBlue, ub, bx, by ),
				blueTint, LayerBrightness.b, TintWithAlpha.b ), weights.b );
			if ( NormalStrength.r >= 0 ) normalTS = lerp( normalTS, UnrealLayerNormal( i.SampleGrad( LayerRedNormal, ur, rx, ry ).rg, NormalStrength.r ), weights.r );
			if ( NormalStrength.g >= 0 ) normalTS = lerp( normalTS, UnrealLayerNormal( i.SampleGrad( LayerGreenNormal, ug, gx, gy ).rg, NormalStrength.g ), weights.g );
			if ( NormalStrength.b >= 0 ) normalTS = lerp( normalTS, UnrealLayerNormal( i.SampleGrad( LayerBlueNormal, ub, bx, by ).rg, NormalStrength.b ), weights.b );
			if ( RoughnessScale.r >= 0 ) rough = lerp( rough, saturate( i.SampleGrad( LayerRedPacked, ur, rx, ry ).r * RoughnessScale.r ), weights.r );
			if ( RoughnessScale.g >= 0 ) rough = lerp( rough, saturate( i.SampleGrad( LayerGreenPacked, ug, gx, gy ).r * RoughnessScale.g ), weights.g );
			if ( RoughnessScale.b >= 0 ) rough = lerp( rough, saturate( i.SampleGrad( LayerBluePacked, ub, bx, by ).r * RoughnessScale.b ), weights.b );
		}
		if ( VertexLayers )
		{
			// Only variants with a hue shift need to reconstruct the hue wheel.
			float value = max( base.r, max( base.g, base.b ) );
			if ( SurfaceHSV.x != 0 )
			{
				float chroma = value - min( base.r, min( base.g, base.b ) );
				float3 shifts = ( base.gbr - base.brg ) / max( chroma, 1e-6 );
				float hue = value == base.r ? shifts.r : value == base.g ? shifts.g + 2 : shifts.b + 4;
				float3 wheel = abs( frac( hue / 6 + SurfaceHSV.x + float3( 0, 2.0 / 3, 1.0 / 3 ) ) * 6 - 3 );
				base.rgb = value - chroma * ( 1 - saturate( wheel - 1 ) );
			}
			base.rgb = max( 0, lerp( value.xxx, base.rgb, SurfaceHSV.y ) ) * SurfaceHSV.z;
		}
		if ( HasUniqueNormal ) normalTS.xy += i.Sample( UniqueNormal, i.Uv ).rg * 2 - 1;
		if ( FlipNormalGreen ) normalTS.y = -normalTS.y;
		// s&box has already turned the geometric normal toward the viewer.
		// Only the explicitly one-sided leaf branch reverses that step.
		if ( OneSidedNormal && !i.FrontFace ) normalTS.z = -normalTS.z;
		if ( HasNormal || HasLayers || HasUniqueNormal || OneSidedNormal ) o.Normal = i.ToWorld( normalTS );
		o.Albedo = base.rgb * tint.rgb;
		o.SpecularScale = SpecularScale;
		o.Specular = SpecularScale > 0 && !DisableSpecular;
		o.ScreenReflections = SpecularScale > 0 && !DisableScreenReflections;
		if ( LeafTransmission > 0 )
		{
			o.BackfaceTransmission = true;
			o.Transmission = LeafTransmission * ( HasLeafTransmission ? i.SampleGrad( LeafTransmissionMap, uv, dx, dy ).rgb : o.Albedo );
		}
		o.Roughness = FullyRough ? 1 : rough;
		o.Metalness = HasMetallic ? i.SampleGrad( MetallicMap, uv, dx, dy ).r : rma.g;
		o.AmbientOcclusion = HasOcclusion ? i.SampleGrad( OcclusionMap, uv, dx, dy ).r : rma.b;
	}
}
