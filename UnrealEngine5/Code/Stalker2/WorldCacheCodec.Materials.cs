using Sandbox;
using System.IO;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

internal static partial class WorldCacheCodec
{
	// Keep field order paired with ReadMaterial. Preserve exact float bits and nullable maps.
	internal static void WriteMaterial( BinaryWriter w, UnrealMaterial m )
	{
		Text( w, m.Albedo );
		Text( w, m.Normal );
		Text( w, m.Packed );
		Text( w, m.RoughnessMap );
		Text( w, m.MetallicMap );
		Text( w, m.Occlusion );
		Text( w, m.Emissive );
		Text( w, m.Opacity );
		Put( w, m.Layout );
		Put( w, m.DiffuseRoughness );
		Put( w, m.RoughnessAdd );
		Put( w, m.Blend );
		Put( w, m.Domain );
		Put( w, m.SourceBlend );
		Put( w, m.ShadingModel );
		Put( w, m.FullyRough );
		Put( w, m.SpecularScale );
		Put( w, m.OneSidedNormal );
		Text( w, m.TransmissionMap );
		Text( w, m.DuckweedNoise );
		Put( w, m.Transmission );
		Put( w, m.SecondUv );
		Put( w, m.MaskSecondUv );
		Put( w, m.RotateUv );
		Put( w, m.TwoSided );
		Put( w, m.UseVertexColor );
		Put( w, m.FlipNormalGreen );
		Put( w, m.AlphaCutoff );
		Put( w, m.UvScale );
		Put( w, m.Tile );
		Put( w, m.Offset );
		Text( w, m.LayerMask );
		Text( w, m.HueMask );
		Text( w, m.UniqueNormal );
		foreach ( var v in m.LayerColor ) Text( w, v );
		foreach ( var v in m.LayerNormal ) Text( w, v );
		foreach ( var v in m.LayerRoughness ) Text( w, v );
		Put( w, m.NormalStrength );
		Put( w, m.RoughnessScale );
		Put( w, m.LayerBrightness );
		Put( w, m.BaseTint );
		foreach ( var v in m.LayerTint ) Put( w, v );
		Put( w, m.TintWithAlpha );
		Put( w, m.VertexLayers );
		Put( w, m.WindowPalette );
		Put( w, m.SurfaceSV );
		Put( w, m.SurfaceHue );
		foreach ( var v in m.LayerTile ) Put( w, v );
		foreach ( var v in m.LayerOffset ) Put( w, v );
		foreach ( var v in m.Paint ) Put( w, v );
		Put( w, m.BlendSeams );
		Put( w, m.PackedOpacity );
		w.Write( m.Decal.HasValue );
		if ( m.Decal.HasValue ) Put( w, m.Decal.Value );
		Put( w, m.Glass );
		Put( w, m.Unlit );
		Put( w, m.ParticleShape );
		Text( w, m.GlassAlbedo );
		Put( w, m.GlassOpacity );
		Put( w, m.DirtOpacity );
		Put( w, m.ProjectGround );
		Put( w, m.ShapeBlades );
		Put( w, m.GrassCards );
		Put( w, m.CanopyCards );
		Put( w, m.Roughness );
		Put( w, m.Metallic );
		Put( w, m.Tint );
		w.Write( m.Emission.HasValue );
		if ( m.Emission.HasValue ) Put( w, m.Emission.Value );
		w.Write( m.PaintedMetal != null );
		if ( m.PaintedMetal is not { } metal ) return;
		foreach ( var layer in new[] { metal.Base, metal.Second, metal.Third, metal.Fifth } )
		{
			Text( w, layer.ColorMap ); Text( w, layer.NormalMap ); Put( w, layer.Uv );
			w.Write( layer.Brightness ); w.Write( layer.NormalIntensity ); w.Write( layer.RoughnessMult ); w.Write( layer.RoughnessAdd );
			Put( w, layer.Variation );
		}
		Put( w, metal.Blend2 ); Put( w, metal.Blend3 ); Put( w, metal.Blend5 ); Put( w, metal.Mask3 ); Put( w, metal.Mask5 );
		Text( w, metal.Baked ); Text( w, metal.Grunge ); Put( w, metal.BakedTile ); Put( w, metal.GrungeTile );
		w.Write( metal.GrungeContrast ); Put( w, metal.DirtColor ); w.Write( metal.DirtLevel ); w.Write( metal.DirtMult );
		w.Write( metal.DirtPower ); w.Write( metal.DirtRoughness );
	}

	internal static UnrealMaterial ReadMaterial( BinaryReader r )
	{
		var m = new UnrealMaterial();
		m.Albedo = Text( r );
		m.Normal = Text( r );
		m.Packed = Text( r );
		m.RoughnessMap = Text( r );
		m.MetallicMap = Text( r );
		m.Occlusion = Text( r );
		m.Emissive = Text( r );
		m.Opacity = Text( r );
		m.Layout = Take<MaskLayout>( r );
		m.DiffuseRoughness = Take<bool>( r );
		m.RoughnessAdd = Take<float>( r );
		m.Blend = Take<Formats.BlendMode>( r );
		m.Domain = Take<byte>( r );
		m.SourceBlend = Take<byte>( r );
		m.ShadingModel = Take<byte>( r );
		m.FullyRough = Take<bool>( r );
		m.SpecularScale = Take<float>( r );
		m.OneSidedNormal = Take<bool>( r );
		m.TransmissionMap = Text( r );
		m.DuckweedNoise = Text( r );
		m.Transmission = Take<float>( r );
		m.SecondUv = Take<bool>( r );
		m.MaskSecondUv = Take<bool>( r );
		m.RotateUv = Take<bool>( r );
		m.TwoSided = Take<bool>( r );
		m.UseVertexColor = Take<bool>( r );
		m.FlipNormalGreen = Take<bool>( r );
		m.AlphaCutoff = Take<float>( r );
		m.UvScale = Take<float>( r );
		m.Tile = Take<Vector2>( r );
		m.Offset = Take<Vector2>( r );
		m.LayerMask = Text( r );
		m.HueMask = Text( r );
		m.UniqueNormal = Text( r );
		for ( int i = 0; i < m.LayerColor.Length; i++ ) m.LayerColor[i] = Text( r );
		for ( int i = 0; i < m.LayerNormal.Length; i++ ) m.LayerNormal[i] = Text( r );
		for ( int i = 0; i < m.LayerRoughness.Length; i++ ) m.LayerRoughness[i] = Text( r );
		m.NormalStrength = Take<Vector4>( r );
		m.RoughnessScale = Take<Vector4>( r );
		m.LayerBrightness = Take<Vector4>( r );
		m.BaseTint = Take<Vector3>( r );
		for ( int i = 0; i < m.LayerTint.Length; i++ ) m.LayerTint[i] = Take<Vector3>( r );
		m.TintWithAlpha = Take<Vector4>( r );
		m.VertexLayers = Take<bool>( r );
		m.WindowPalette = Take<Vector3>( r );
		m.SurfaceSV = Take<Vector2>( r );
		m.SurfaceHue = Take<float>( r );
		for ( int i = 0; i < m.LayerTile.Length; i++ ) m.LayerTile[i] = Take<Vector2>( r );
		for ( int i = 0; i < m.LayerOffset.Length; i++ ) m.LayerOffset[i] = Take<Vector2>( r );
		for ( int i = 0; i < m.Paint.Length; i++ ) m.Paint[i] = Take<Color>( r );
		m.BlendSeams = Take<bool>( r );
		m.PackedOpacity = Take<bool>( r );
		if ( r.ReadBoolean() ) m.Decal = Take<DecalInputs>( r );
		m.Glass = Take<bool>( r );
		m.Unlit = Take<bool>( r );
		m.ParticleShape = Take<int>( r );
		m.GlassAlbedo = Text( r );
		m.GlassOpacity = Take<float>( r );
		m.DirtOpacity = Take<float>( r );
		m.ProjectGround = Take<bool>( r );
		m.ShapeBlades = Take<bool>( r );
		m.GrassCards = Take<bool>( r );
		m.CanopyCards = Take<bool>( r );
		m.Roughness = Take<float>( r );
		m.Metallic = Take<float>( r );
		m.Tint = Take<Color>( r );
		if ( r.ReadBoolean() ) m.Emission = Take<Vector3>( r );
		MetalLayer Layer() => new( Text( r ), Text( r ), Take<Vector4>( r ), r.ReadSingle(), r.ReadSingle(),
			r.ReadSingle(), r.ReadSingle(), Take<Vector3>( r ) );
		if ( r.ReadBoolean() )
			m.PaintedMetal = new( Layer(), Layer(), Layer(), Layer(), Take<MetalBlend>( r ), Take<MetalBlend>( r ),
				Take<MetalBlend>( r ), Take<MetalMask>( r ), Take<MetalMask>( r ), Text( r ), Text( r ),
				Take<Vector2>( r ), Take<Vector2>( r ), r.ReadSingle(), Take<Vector3>( r ),
				r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle() );
		return m;
	}
}
