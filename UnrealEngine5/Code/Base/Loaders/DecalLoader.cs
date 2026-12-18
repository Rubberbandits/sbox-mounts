using Sandbox;
using Sandbox.Mounting;
using System;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Base;

internal sealed class DecalLoader( Func<UnrealMaterial> read, Func<string, CookedTexture> texture,
	Func<UnrealMaterial, CookedTexture> cached = null ) : ResourceLoader<GameMount>
{
	internal static CookedTexture Project( UnrealMaterial material, Func<string, CookedTexture> texture )
	{
		if ( material is not { Domain: 1 } ) return null;
		bool solid = material.Decal?.ConstantColor == true;
		if ( !solid && (material.Albedo == null ||
			material.Albedo.EndsWith( "/T_white", StringComparison.OrdinalIgnoreCase )) ) return null;
		var opacity = material.PackedOpacity ? material.Packed : material.Opacity;
		if ( opacity == null || opacity.EndsWith( "/T_mask", StringComparison.OrdinalIgnoreCase ) ||
			opacity.EndsWith( "/T_mask_Vt", StringComparison.OrdinalIgnoreCase ) ) return null;
		var color = solid ? null : texture( material.Albedo );
		if ( !solid && color == null ) return null;
		return CookedTexture.ProjectDecal( color, texture( opacity ), material.PackedOpacity, material.Decal, material.Metallic );
	}

	protected override object Load()
	{
		var material = read();
		var projection = cached != null ? cached( material ) : Project( material, texture );
		if ( projection == null ) return null;
		var normal = Host.FindAsset( ResourceType.Texture, material.Normal );
		var definition = new DecalDefinition
		{
			ColorTexture = TextureLoader.Create( Path + "/color.vtex", projection ),
			Width = 1,
			Height = 1,
			Tint = material.Tint,
			ColorMix = material.Decal?.ColorMix ?? 1
		};
		if ( normal != null && Texture.Load( normal + "/world_detail.vtex" ) is { IsError: false } map )
			definition.NormalTexture = map;
		if ( projection.DecalRmo is { } rmo )
			definition.RoughMetalOcclusionTexture = TextureLoader.Create( Path + "/rmo.vtex", rmo );
		return definition;
	}
}
