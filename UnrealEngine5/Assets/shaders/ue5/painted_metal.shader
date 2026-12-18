import sbox.surface.v1;

// The two variation inputs in this permutation share row 57. W distinguishes
// authored black from the absence of validated per-instance data.
[Attribute( "UE5MetalPaint" )] float4 g_vUE5MetalPaint = float4( 1, 1, 1, 0 );

// Local/spline base pass, shader 4a7c88f2. See Docs/CompiledMaterialShaders.md.
// Sample the reconstructed virtual textures using their logical coordinates.
// Their physical page tables and padding have already been removed by the mount.
public struct MetalVaryings
{
	public float4 Color : COLOR0;
}

float3 MetalNormal( float2 rg, float intensity )
{
	float3 n = ComputeNormalFromRGTexture( rg );
	// Intermediate lengths affect the top masks and the reoriented normal.
	return float3( n.xy * intensity, n.z );
}

float MetalTop( float3 up, float3 n, float3 blend )
{
	float z = dot( up, lerp( float3( 0, 0, 1 ), n, blend.x ) );
	return saturate( ( ( z + 1 ) * 0.5 * ( blend.y + 4 ) - 4 ) * blend.z );
}

float MetalPower( float value, float exponent )
{
	return value <= 2.98023224e-8 ? 0 : saturate( pow( max( value, 2.98023224e-8 ), exponent ) );
}

float3 MetalNormalize( float3 v )
{
	float length2 = dot( v, v );
	return length2 > 1e-12 ? v * rsqrt( length2 ) : float3( 0, 0, 1 );
}

[Stream( Stream.Color )]
public struct PaintedMetalSurface : ISurface
{
	typealias Varyings = MetalVaryings;
	[Srgb, TextureAttribute( "RepresentativeTexture" )] Texture2D Color;
	[Srgb] Texture2D Color2;
	[Srgb] Texture2D Color3;
	[Srgb] Texture2D Color5;
	Texture2D Normal;
	Texture2D Normal2;
	Texture2D Normal3;
	Texture2D Baked;
	Texture2D Grunge;

	float4 Uv;
	float4 Uv2;
	float4 Uv3;
	float4 Uv5;
	// Brightness, normal intensity, roughness multiplier and additive term.
	float4 Surface;
	float4 Surface2;
	float4 Surface3;
	float4 Surface5;
	float3 Variation = 1;
	float3 Variation2 = 1;
	float3 Top2;
	float3 Top3;
	float3 Top5;
	float4 MaskTiles;
	float GrungeContrast;
	// Mask multiplier, top dominance, up/down and contrast.
	float4 Mask3;
	float4 Mask5;
	float2 MaskPower;
	float3 DirtColor;
	float4 Dirt;

	public void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )
	{
		// Offsets were applied before scaling in UE. Uv.zw is pre-scaled.
		float2 uv1 = i.Uv * Uv.xy + Uv.zw, uv2 = i.Uv * Uv2.xy + Uv2.zw;
		float2 uv3 = i.Uv * Uv3.xy + Uv3.zw, uv5 = i.Uv * Uv5.xy + Uv5.zw;
		float2 dx = i.UvDdx, dy = i.UvDdy;
		float3 n1 = MetalNormal( i.SampleGrad( Normal, uv1, dx * Uv.xy, dy * Uv.xy ).rg, Surface.y );
		float3 n2 = MetalNormal( i.SampleGrad( Normal2, uv2, dx * Uv2.xy, dy * Uv2.xy ).rg, Surface2.y );
		float3 n3 = MetalNormal( i.SampleGrad( Normal3, uv3, dx * Uv3.xy, dy * Uv3.xy ).rg, Surface3.y );
		float4 baked = i.SampleGrad( Baked, i.Uv * MaskTiles.xy, dx * MaskTiles.xy, dy * MaskTiles.xy );
		float grunge = i.SampleGrad( Grunge, i.Uv * MaskTiles.zw + i.Varyings.Color.b,
			dx * MaskTiles.zw + i.VaryingsDdx.Color.b, dy * MaskTiles.zw + i.VaryingsDdy.Color.b ).a;
		float g = saturate( ( 1 + 2 * GrungeContrast ) * grunge - GrungeContrast );

		float3 up = float3( i.TangentU.z, i.TangentV.z, i.Normal.z );
		float w2 = MetalTop( up, n1, Top2 );
		float3 n12 = lerp( n1, n2, w2 );
		float m3 = saturate( MetalTop( up, n12, Top3 ) + Mask3.y * g * saturate( Mask3.x * baked.r ) );
		float w3 = MetalPower( ( m3 - 0.5 + Mask3.z ) * Mask3.w, MaskPower.x );
		float3 n123 = lerp( n12, n3, w3 );
		float m5 = saturate( MetalTop( up, n123, Top5 ) + Mask5.y * saturate( Mask5.x * ( 1 - baked.a ) ) );
		float w5 = MetalPower( ( m5 - 0.5 + Mask5.z ) * Mask5.w, MaskPower.y );
		float3 a = n123 + float3( 0, 0, 1 );
		float3 b = float3( -n123.xy * Surface5.y, n123.z );
		float3 n5 = MetalNormalize( a * dot( a, b ) - b * a.z );
		o.Normal = i.ToWorld( MetalNormalize( lerp( n123, n5, w5 ) ) );

		float4 d1 = i.SampleGrad( Color, uv1, dx * Uv.xy, dy * Uv.xy );
		float4 d2 = i.SampleGrad( Color2, uv2, dx * Uv2.xy, dy * Uv2.xy );
		float4 d3 = i.SampleGrad( Color3, uv3, dx * Uv3.xy, dy * Uv3.xy );
		float4 d5 = i.SampleGrad( Color5, uv5, dx * Uv5.xy, dy * Uv5.xy );
		float edge = saturate( m3 - 0.5 + clamp( Mask3.z + Dirt.x, -1, 1 ) );
		float dirt = MetalPower( Dirt.y * edge, Dirt.z );
		float3 paint1 = g_vUE5MetalPaint.w > 0 ? g_vUE5MetalPaint.rgb : Variation;
		float3 paint2 = g_vUE5MetalPaint.w > 0 ? g_vUE5MetalPaint.rgb : Variation2;
		float3 c1 = saturate( d1.rgb * Surface.x * lerp( float3( 1 ), paint1, d1.a ) );
		float3 c2 = saturate( d2.rgb * Surface2.x * lerp( float3( 1 ), paint2, d2.a ) );
		float3 cd = lerp( c1, c2, w2 ) * lerp( float3( 1 ), 2 * DirtColor, dirt );
		float3 c3 = saturate( d3.rgb * Surface3.x ), c5 = saturate( d5.rgb * Surface5.x );
		o.Albedo = saturate( lerp( lerp( cd, c3, w3 ), c5, w5 ) ) * i.VertexTint.rgb;
		float rd = lerp( d1.r * Surface.z + Surface.w, d2.r * Surface2.z + Surface2.w, w2 ) + Dirt.w * dirt;
		o.Roughness = saturate( lerp( lerp( rd, d3.r * Surface3.z + Surface3.w, w3 ), d5.r * Surface5.z + Surface5.w, w5 ) );
		o.Metalness = 0;
		o.Opacity = i.VertexTint.a;
	}
}
