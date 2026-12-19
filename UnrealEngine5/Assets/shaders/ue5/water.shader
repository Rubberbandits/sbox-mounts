import sbox.surface.v1;

// STALKER 2 M_Water_Base. Finite bodies already provide the refracted scene,
// reflection and submerged view. On those bodies only add the flowing surface
// layer and rain. Round and tilted panels use the full translucent surface.
public struct UnrealWater : ISurface
{
	[Feature, Blend( BlendMode.Alpha )] bool Translucent;
	[Feature, TwoSided] bool RenderBackfaces;
	[Srgb, Opacity, TextureAttribute( "RepresentativeTexture" )] Texture2D Color;
	Texture2D Normal;
	Texture2D Flow;
	Texture2D Ripples;
	Texture2D RippleMask;
	Texture2D Distortion;
	bool LayerOnly;
	bool HasLayer;
	bool HasFlow;
	bool HasRain;

	float3 BaseColor;
	float3 LayerTint;
	float4 OpacityMask;
	float4 RoughnessMask;
	float4 ShimmerScales;
	float4 Surface;
	float4 FlowSettings;
	float3 Waves;
	float3 Rain;
	float2 WorldOrigin;

	public void Evaluate( SurfaceInput i, inout SurfaceOutput o )
	{
		// Use absolute UE centimetres so the map does not restart at a tile
		// edge or change scale when a strip of adjoining panels is merged.
		float2 p = i.Position.xy * float2( 2.54, -2.54 ) + WorldOrigin;
		float2 uv = p * ( Waves.x * 0.001 );
		float travel = i.Time * Waves.y;
		float2 wave0 = i.Sample( Normal, uv * ShimmerScales.x + float2( travel, 0 ) ).rg;
		float2 wave1 = i.Sample( Normal, float2( -uv.y, uv.x ) * ShimmerScales.y - travel ).rg;
		float2 wave2 = i.Sample( Normal, float2( uv.y, -uv.x ) * ShimmerScales.z + travel ).rg;
		float2 slope = ( ( wave0 * 2 - 1 ) + ( wave1.yx * 2 - 1 ) * float2( 1, -1 )
			+ ( wave2.yx * 2 - 1 ) * float2( -1, 1 ) ) * Waves.z / 3;

		float3 albedo = BaseColor;
		float opacity = LayerOnly ? 0 : Surface.x;
		float roughness = Surface.z;
		if ( HasLayer )
		{
			float2 flow = HasFlow ? i.Sample( Flow, p * FlowSettings.y ).rg * 2 - 1 : float2( 0 );
			float phase = frac( i.Time / max( FlowSettings.z, 0.001 ) );
			// Crossfade two staggered samples at their wrap points.
			float2 layerUv = p * FlowSettings.x;
			float2 shift = flow * FlowSettings.w;
			float4 a = i.Sample( Color, layerUv - phase * shift );
			float4 b = i.Sample( Color, layerUv - frac( phase + 0.5 ) * shift );
			float4 layer = lerp( a, b, abs( phase * 2 - 1 ) );
			albedo = layer.rgb * LayerTint;
			opacity = saturate( Surface.x + dot( layer, OpacityMask ) * Surface.y );
			roughness = saturate( Surface.z + dot( layer, RoughnessMask ) * Surface.w );
			slope += flow * 0.15;
		}
		if ( HasRain )
		{
			float2 rainUv = p / max( Rain.x, 1 );
			float2 warp = i.Sample( Distortion, rainUv * 0.25 ).rg - 0.5;
			float4 ripple = i.Sample( Ripples, rainUv + warp * 0.03 );
			float mask = i.Sample( RippleMask, rainUv ).r;
			float age = frac( i.Time + mask );
			float ring = saturate( 1 - abs( age - ripple.b ) * 8 ) * ( 1 - age ) * Rain.y;
			slope += ( ripple.rg * 2 - 1 ) * ring * Rain.z;
			opacity = max( opacity, saturate( ring ) );
		}

		float3 n = normalize( i.Normal + float3( slope.x, -slope.y, 0 ) );
		if ( !LayerOnly )
		{
			float grazing = 1 - saturate( abs( dot( n, normalize( i.Camera - i.Position ) ) ) );
			opacity = lerp( opacity, 1, 0.02 + 0.98 * pow( grazing, 5 ) );
		}
		o.Normal = n;
		o.Albedo = albedo;
		o.Metalness = 0;
		o.Roughness = max( roughness, 0.001 );
		o.Opacity = saturate( opacity );
	}
}
