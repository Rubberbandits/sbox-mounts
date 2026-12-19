using Sandbox.Mounting;
using System;
using System.Collections.Generic;
using System.IO;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Base;

/// <summary>Bridge from the package index to the s&amp;box mount. Readers may run concurrently, long after registration.</summary>
internal readonly ref struct AssetRegistry
{
	readonly MountContext context;
	public AssetRegistry( MountContext context ) => this.context = context;

	public void Texture( string path, Func<int, CookedTexture> read, Func<string, int, Sandbox.Texture> stream = null ) =>
		context.Add( ResourceType.Texture, PathFor( ResourceType.Texture, path ), new TextureLoader( read, stream: stream ) );

	public void Material( string path, Func<UnrealMaterial> read, Func<string, CookedTexture> decalTexture = null,
		Func<UnrealMaterial, CookedTexture> cached = null, Func<string, WorldLod?, bool, WaterPass, Sandbox.Material> compiled = null,
		bool water = false ) =>
		context.Add( ResourceType.Material, PathFor( ResourceType.Material, path ),
			new MaterialLoader( read, decalTexture: decalTexture, cached: cached ) { Compiled = compiled, WaterChildren = water } );

	public void StaticMesh( string path, Func<bool, string, StaticMeshAsset> read, Func<StaticMeshLod.Geometry> collision,
		Func<string, bool, string, Sandbox.Model> compiled = null ) =>
		context.Add( ResourceType.Model, PathFor( ResourceType.Model, path ), new StaticMeshLoader( read, collision: collision ) { Compiled = compiled } );

	public void WorldMesh( string path, Func<bool, string, StaticMeshAsset> read,
		Func<string, bool, string, Sandbox.Model> compiled = null, WorldLod compiledTier = WorldLod.Native ) =>
		context.Add( ResourceType.Model, PathFor( ResourceType.Model, path ),
			new StaticMeshLoader( read ) { Flags = ResourceFlags.DeveloperOnly, Compiled = compiled, CompiledTier = compiledTier } );

	public void SkeletalMesh( string path, Func<SkeletalMesh> read ) =>
		context.Add( ResourceType.Model, PathFor( ResourceType.Model, path ), new CharacterLoader( read ) );

	public void Skeleton( string path, Func<Bone[]> read ) =>
		context.Add( ResourceType.AnimationSkeleton, PathFor( ResourceType.AnimationSkeleton, path ), new SkeletonLoader( read ) );

	public void Animation( string path, Func<AnimationSequence> read, Func<string, AnimationSequence> slot = null ) =>
		context.Add( ResourceType.AnimationClip, PathFor( ResourceType.AnimationClip, path ), new SequenceLoader( read, slot ) );

	public void Scene( string path, Func<UnrealScene> read ) =>
		context.Add( ResourceType.Scene, PathFor( ResourceType.Scene, path ), new LevelLoader( read ) );

	public void Scene( string path, SceneLoader<GameMount> loader ) =>
		context.Add( ResourceType.Scene, PathFor( ResourceType.Scene, path ), loader );

	public void Prefab( string path, ResourceLoader<GameMount> loader ) =>
		context.Add( ResourceType.PrefabFile, path, loader );

	public void Sprite( string path, ResourceLoader<GameMount> loader ) =>
		context.Add( ResourceType.GameResource, path, loader );

	public void Clutter( string path, ResourceLoader<GameMount> loader ) =>
		context.Add( ResourceType.GameResource, path, loader );

	public void Terrain( string path, Func<LandscapeTile> read, string[] materials, Func<LandscapeTile> world = null ) =>
		context.Add( ResourceType.GameResource, $"terrain/{path}.terrain", new TerrainLoader( read, materials, world ) );

	public void TerrainMaterial( string path, Func<CookedTexture> color, Func<CookedTexture> detail ) =>
		context.Add( ResourceType.GameResource, $"{path}.tmat", new TerrainMaterialLoader( color, detail ) );

	public void Sound( string path, Func<int, CookedSound> read ) =>
		context.Add( ResourceType.Sound, PathFor( ResourceType.Sound, path ), new SoundLoader( read ) );

	public void AudioResource( string path, ResourceLoader<GameMount> loader ) =>
		context.Add( ResourceType.GameResource, path, loader );

	// Keep the mount point (/Game, /Engine or a plugin) and the whole package path.
	// /Game/Props/Crate.Crate and /Game/Props/Crate must resolve to the same asset.
	internal static string PathFor( ResourceType type, string path )
	{
		if ( string.IsNullOrWhiteSpace( path ) ) throw new InvalidDataException( "Missing Unreal object path." );
		path = path.Replace( '\\', '/' ).TrimStart( '/' ).ToLowerInvariant();
		int leaf = path.LastIndexOf( '/' ) + 1;
		int dot = path.LastIndexOf( '.' );
		if ( dot > leaf && (path[(dot + 1)..] is "uasset" or "umap" || path[leaf..dot] == path[(dot + 1)..]) )
			path = path[..dot];
		foreach ( var part in path.Split( '/' ) )
			if ( part is "" or "." or ".." || part.Contains( ':' ) ) throw new InvalidDataException( $"Invalid Unreal object path {path}." );

		return type switch
		{
			ResourceType.Texture => $"textures/{path}.vtex",
			ResourceType.Material => $"materials/{path}.vmat",
			ResourceType.Model => $"models/{path}.vmdl",
			ResourceType.AnimationSkeleton => $"skeletons/{path}.skel",
			ResourceType.AnimationClip => $"animations/{path}.anim",
			ResourceType.Scene => $"maps/{path}.scene",
			ResourceType.Sound => $"sounds/{path}.vsnd",
			_ => throw new ArgumentOutOfRangeException( nameof( type ) )
		};
	}
}

internal static class AssetLookup
{
	static readonly HashSet<(string Model, int Level, int Slot)> reported = new();

	public static Sandbox.Material SectionMaterial( this GameMount host, string[] materials, int slot, bool world = false,
		string model = null, int level = 0, bool wire = false, string[] substitutedSlots = null, WorldLod tier = WorldLod.Near )
	{
		string source = (uint)slot < materials.Length ? materials[slot] : null;
		string path = host.FindAsset( ResourceType.Material, source );
		if ( world && path != null )
		{
			var profile = MaterialLoader.Profile( tier );
			path += "/" + (wire ? profile.Wire : profile.Material);
		}
		var material = path == null ? null : Sandbox.Material.Load( path );
		bool missing = material is not { IsError: false };
		string original = (uint)slot < (substitutedSlots?.Length ?? 0) ? substitutedSlots[slot] : null;
		if ( model != null && (missing || original != null) )
		{
			bool first;
			lock ( reported ) first = reported.Add( (model, level, slot) );
			if ( first )
			{
				string reason = missing ? $"missing {source ?? "material reference"}, using primary_white" :
					$"stripped material {original}, using approximate {source}";
				Log.Warning( $"{model}, LOD {level}, slot {slot}: {reason}" );
			}
		}
		return missing ? Sandbox.Material.Load( "materials/dev/primary_white.vmat" ) : material;
	}

	public static string FindAsset( this GameMount host, ResourceType type, string path )
	{
		if ( string.IsNullOrWhiteSpace( path ) || path == "None" ) return null;
		return host.GetByPath( $"mount://{host.Ident}/{AssetRegistry.PathFor( type, path )}" )?.Path;
	}
}
