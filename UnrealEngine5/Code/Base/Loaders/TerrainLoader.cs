using Sandbox;
using Sandbox.Mounting;
using System;
using System.IO;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Base;

/// <summary>Mounted .terrain assets share a stable palette of mounted .tmat resources.</summary>
internal sealed class TerrainLoader( Func<LandscapeTile> read, string[] materials, Func<LandscapeTile> world = null ) : ResourceLoader<GameMount>
{
	protected override ResourceLoader ResolveChild( string name, out ResourceType type )
	{
		type = ResourceType.GameResource;
		return world != null && name.Equals( "world.terrain", StringComparison.OrdinalIgnoreCase )
			? new TerrainLoader( world, materials ) { Flags = ResourceFlags.DeveloperOnly } : null;
	}

	protected override object Load()
	{
		var tile = read();
		var storage = new TerrainStorage { TerrainSize = tile.Size, TerrainHeight = tile.Height };
		if ( storage.Resolution != tile.Resolution ) storage.SetResolution( tile.Resolution );
		storage.HeightMap = tile.Heights;
		storage.ControlMap = tile.Controls;
		storage.MaterialSettings.HeightBlendEnabled = false;
		foreach ( string path in materials )
		{
			var layer = GameResource.Load<TerrainMaterial>( $"mount://{Host.Ident}/{path}.tmat" );
			if ( layer == null ) throw new InvalidDataException( $"Missing terrain material {path}." );
			storage.Materials.Add( layer );
		}
		return storage;
	}
}

internal sealed class TerrainMaterialLoader( Func<CookedTexture> read, Func<CookedTexture> detail ) : ResourceLoader<GameMount>
{
	// TerrainMaterial.PostLoad constructs generated texture paths with System.IO.Path, which
	// collapses mount:// to mount:/ on Windows. Publish named textures under its actual lookup
	// names and keep them alive across resource registration and the subsequent PostLoad.
	Texture color, normal;

	protected override object Load()
	{
		string stem = Path[..^5].Replace( "mount://", "mount:/" );
		color = TextureLoader.Create( stem + "_tmat_bcr.generated.vtex", read() );
		normal = TextureLoader.Create( stem + "_tmat_nho.generated.vtex", detail() ??
			new( 1, 1, 1, ImageFormat.RGBA8888, [128, 128, 128, 255] ) );
		// The terrain shader divides local inches by 32 * UVScale. Keep an
		// integral 128 repeats per 508 m tile for the paired colour and normals.
		return new TerrainMaterial { UVScale = 20000f / (32 * 128), NoTiling = true, DisplacementScale = 0f };
	}
}
