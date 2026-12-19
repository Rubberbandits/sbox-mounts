using System;
using System.Linq;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

public sealed class GameMount : Base.GameMount
{
	public override string Ident => "stalker2";
	public override string Title => "S.T.A.L.K.E.R. 2: Heart of Chornobyl";
	public override long? SteamAppId => 1643320;
	protected override string PakDirectory => "Stalker2/Content/Paks";
	internal Catalog WorldCatalog { get; private set; }

	private protected override void RegisterAssets( Base.AssetRegistry assets )
	{
		var catalog = new Catalog( GameFiles.FindFile( PakDirectory, "*.utoc", false ),
			name => GameFiles.OpenRead( $"{PakDirectory}/{name}" ) );
		WorldCatalog = catalog;
		var meshes = catalog.Meshes;
		RegisterTerrain( assets, catalog );
		catalog.World.Architecture.Register( assets, catalog );
		WorldCables.Register( assets, catalog );
		if ( catalog.World.Persistent.HasValue && catalog.World.Cells.Count > 0 )
			assets.Scene( "worldmap_wp/world", new WorldLoader( catalog ) );
		foreach ( var (path, entry) in catalog.Assets )
		{
			switch ( entry.Class )
			{
				case "Texture2D" or "TextureLightProfile" or "TextureCube" or "Texture2DArray":
					assets.Texture( path, limit => catalog.Texture( entry.Chunk, limit ),
						( name, limit ) => catalog.Cache?.Texture( name, entry.Chunk, limit ) );
					if ( entry.Class == "Texture2D" && Effects.Standalone( path, out int columns, out int rows ) )
						assets.Sprite( $"sprites{path.ToLowerInvariant()}.sprite",
							new SpriteLoader( catalog, () => new SpriteSheet( entry.Chunk, columns, rows ) ) );
					break;
				case "CurveFloat" or "CurveLinearColor" or "CurveVector":
					assets.Texture( "curves" + path, _ => CurveTexture.Read( entry.Chunk ) ); break;
				case "NiagaraSystem" or "ParticleSystem":
					assets.Prefab( $"particles{path.ToLowerInvariant()}.prefab", new ParticleLoader( catalog, entry.Chunk ) ); break;
				case "PrefabAsset":
					assets.Prefab( $"prefabs{path.ToLowerInvariant()}.prefab", new PrefabAssetLoader( catalog, entry.Chunk ) ); break;
				case "PaperSprite":
					assets.Sprite( $"sprites{path.ToLowerInvariant()}.sprite", new SpriteLoader( catalog, () => Effects.Paper( catalog, entry.Chunk ) ) ); break;
				case "StaticMesh":
					assets.StaticMesh( path, ( world, slots ) => meshes.Read( entry.Chunk, world, slots ),
						() => catalog.Cache?.Collision( entry.Chunk ) ?? catalog.CollisionMesh( entry.Chunk ),
						( name, mirrored, slots ) => catalog.Cache?.LoadModel( name, entry.Chunk, mirrored, slots ) );
					if ( WorldComponents.IsClutter( path ) )
						assets.Clutter( FoliageLoader.PathFor( path ), new FoliageLoader( path ) );
					break;
				case "SkeletalMesh": assets.SkeletalMesh( path, () => catalog.Character( entry.Chunk ) ); break;
				case "Skeleton": assets.Skeleton( path, () => catalog.Skeleton( entry.Chunk ) ); break;
				case "AnimMontage":
					assets.Animation( path, () => Montage.Clip( catalog, entry.Chunk ),
					slot => Montage.Clip( catalog, entry.Chunk, slot ) ); break;
				case "AnimSequence": assets.Animation( path, () => catalog.Animation( entry.Chunk ) ); break;
				case "AkAudioEvent":
					assets.Sound( path, recording => catalog.Sound( entry.Chunk, VorbisBooks.Data, recording ) );
					if ( WorldAudio.IsSoundscape( path ) )
						assets.AudioResource( WorldSoundLoader.PathFor( path, true ), new WorldSoundLoader( path, true ) );
					if ( System.IO.Path.GetFileName( path ).StartsWith( "SFX_", StringComparison.OrdinalIgnoreCase ) )
						assets.AudioResource( WorldSoundLoader.PathFor( path, false ), new WorldSoundLoader( path, false ) );
					break;
				case "Material" or "MaterialInstanceConstant":
					assets.Material( path, () => catalog.Cache?.Material( entry.Chunk ) ?? catalog.Material( entry.Chunk ), catalog.DecalTexture,
						material => catalog.Projections.Resolve( path, material ),
						( name, tier, wire, pass ) => catalog.Cache?.LoadSurface( name, path, entry.Chunk, tier, wire, pass ),
						CompiledWater.IsWater( path ) );
					break;
			}
		}
	}

	static void RegisterTerrain( Base.AssetRegistry assets, Catalog catalog )
	{
		if ( catalog.Landscapes.Count == 0 ) return;
		var materials = Array.ConvertAll( LandscapeProxy.Layers, name => $"terrain/worldmap_wp/layers/{name}" );
		var ground = catalog.GroundTextures();
		for ( int i = 0; i < materials.Length; ++i )
		{
			string layer = LandscapeProxy.Layers[i];
			assets.TerrainMaterial( materials[i], () => ground( layer ), () => GroundPalette.Normal( catalog, layer ) );
			if ( layer != "water" ) assets.Texture( GroundPalette.PathFor( layer ), _ => ground( layer ) );
		}
		foreach ( var proxy in catalog.Landscapes.Values )
			assets.Terrain( proxy.Path, () => catalog.Terrain( proxy ), materials, () => catalog.Cache?.Terrain( proxy ) ?? catalog.Terrain( proxy, world: true ) );

		// Keep a scene bounded to a 4x4 region. The original UE world coordinates are preserved.
		foreach ( var group in catalog.Landscapes.Values.GroupBy( p => (X: p.X / 4, Y: p.Y / 4) ) )
		{
			// Visit the owners of shared borders first to reuse their decoded edge samples.
			var region = group.OrderByDescending( p => p.Y ).ThenByDescending( p => p.X ).ToArray();
			assets.Scene( $"worldmap_wp/terrain_x{group.Key.X}_y{group.Key.Y}", () =>
			{
				var scene = new UnrealScene();
				foreach ( var proxy in region ) scene.Terrains.Add( new( proxy.Path, proxy.Origin ) );
				return scene;
			} );
		}
	}
}
