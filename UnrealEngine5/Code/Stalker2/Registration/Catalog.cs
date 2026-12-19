using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnrealEngine5.Archives;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>Join the cooked asset classes to installed IoStore chunks. Payloads stay on disk until requested.</summary>
internal sealed class Catalog
{
	internal volatile WorldSceneCache Cache;
	readonly Dictionary<string, WorldCacheBuild> builds = [];
	internal WorldCacheBuild Warm( string layer, Vector3 centre )
	{
		if ( !builds.TryGetValue( layer, out var build ) ) builds.Add( layer, build = new( this, layer, centre ) );
		build.Pump();
		return build;
	}
	internal readonly Lazy<ulong> CacheStamp;
	internal readonly WorldMeshCache Meshes;
	internal WorldContent ReadCell( WorldCell cell ) => Cache?.Cell( cell ) ?? World.Read( cell, IsMesh, MaterialId );

	public readonly record struct Entry( string Class, IoChunk Chunk );
	public readonly Dictionary<string, Entry> Assets = new( StringComparer.OrdinalIgnoreCase );
	public readonly Dictionary<(int X, int Y), LandscapeProxy> Landscapes = new();
	public readonly WorldPartition World = new();
	internal readonly WorldWaterIndex Water;
	internal readonly DecalProjections Projections;
	internal readonly Lazy<Vector3[]> WindowColors;
	internal readonly Lazy<Vector3[][]> VariationColors;
	readonly Dictionary<(int X, int Y), Lazy<RoadTile>> roads = new();
	public RoadTile Roads( int x, int y ) => roads.TryGetValue( (x, y), out var source ) ? source.Value : null;
	readonly Lazy<Dictionary<string, string>> meshNames;

	// Prefabricator T3D can retain the old package even after UE moved the mesh.
	// Fall back only when the cooked basename resolves unambiguously.
	public string ResolvePrefabMesh( string path ) => IsMesh( path ) ? path :
		path != null && meshNames.Value.TryGetValue( Path.GetFileName( path ), out var resolved ) ? resolved : null;

	readonly Dictionary<ulong, string> materialPaths = new();
	internal string MaterialPath( ulong id ) => materialPaths.GetValueOrDefault( id );
	readonly Dictionary<ulong, bool> volumeMaterials = new();

	// Only queried for primitive shells. Keep this lazy so registering the
	// mount never needs to open the game's material packages.
	bool IsVolumeMaterial( ulong id )
	{
		if ( !materialPaths.TryGetValue( id, out var path ) ) return false;
		lock ( volumeMaterials )
			if ( volumeMaterials.TryGetValue( id, out bool cached ) ) return cached;
		bool volume;
		try { volume = Material( Assets[path].Chunk ).Domain == 3; }
		catch ( Exception ex ) when ( ex is IOException or InvalidDataException or NotSupportedException ) { return false; }
		lock ( volumeMaterials ) volumeMaterials[id] = volume;
		return volume;
	}

	public ulong MaterialId( string path ) => path != null && Assets.TryGetValue( path, out var a ) &&
		a.Class is "Material" or "MaterialInstanceConstant" ? a.Chunk.Id.Package : 0;

	// Stable package IDs keep the same mesh with different component paints
	// distinct in the engine cache. Empty array entries retain the original slot.
	internal static string MaterialKey( ulong[] ids )
	{
		int count = ids.Length;
		while ( count > 0 && ids[count - 1] == 0 ) count--;
		return count == 0 ? null : string.Join( "-", ids.Take( count ).Select( id => id.ToString( "x" ) ) );
	}

	void ApplyOverrides( string key, string[] slots )
	{
		var ids = key.Split( '-' );
		if ( ids.Length > 64 ) throw new InvalidDataException( "Too many material overrides." );
		for ( int i = 0; i < Math.Min( ids.Length, slots.Length ); i++ )
		{
			if ( !ulong.TryParse( ids[i], System.Globalization.NumberStyles.HexNumber, null, out ulong id ) )
				throw new InvalidDataException( "Invalid material ID." );
			if ( id != 0 && materialPaths.TryGetValue( id, out string path ) ) slots[i] = path;
		}
	}
	public bool IsMesh( string path ) => path != null && Assets.TryGetValue( path, out var entry ) && entry.Class == "StaticMesh";
	public CookedTexture DecalTexture( string path ) => path != null && Assets.TryGetValue( path, out var a ) &&
		a.Class == "Texture2D" ? Texture( a.Chunk, 512 ) : null;
	readonly Dictionary<(int, int), LandscapeTile.Edges> edges = new();
	readonly Dictionary<ChunkId, IoChunk> bulk = new();

	public Catalog( IEnumerable<string> files, Func<string, Stream> open )
	{
		Water = new( this );
		var containers = files.Where( IsContainer ).OrderBy( Patch ).ThenBy( x => x, StringComparer.OrdinalIgnoreCase ).ToArray();
		CacheStamp = new( () =>
		{
			// The TOCs contain chunk hashes including external bulk. Patch order matters.
			var stamp = new System.Text.StringBuilder();
			using ( var pak = open( "pakchunk0-Windows.pak" ) )
			using ( var registry = PakEntry.Open( pak, "Stalker2/AssetRegistry.bin" ) )
				stamp.Append( Sandbox.Utility.Crc64.FromStream( registry ) );
			foreach ( var name in containers )
			{
				using var toc = open( name );
				stamp.Append( name ).Append( Sandbox.Utility.Crc64.FromStream( toc ) );
			}
			return Sandbox.Utility.Crc64.FromString( stamp.ToString() );
		} );
		Meshes = new( Mesh, 2048, 128L << 20 );
		Projections = new( this );
		VariationColors = new( () => VariationPalette.Load( this ) );
		WindowColors = new( () => ArchitecturePaint.Palette( this ) );
		World.Templates = new( IsMesh, MaterialId, path => IsMesh( path ) ? Assets[path].Chunk : null, IsVolumeMaterial )
		{
			Bones = new WorldBones( this ),
			IsPrefab = path => path != null && Assets.TryGetValue( path, out var asset ) && asset.Class == "PrefabAsset"
		};
		meshNames = new( () => Assets.Where( a => a.Value.Class == "StaticMesh" )
			.GroupBy( a => Path.GetFileName( a.Key ), StringComparer.OrdinalIgnoreCase )
			.Where( g => g.Count() == 1 ).ToDictionary( g => g.Key, g => g.First().Key, StringComparer.OrdinalIgnoreCase ) );
		var classes = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		var maps = new Dictionary<string, IoChunk>( StringComparer.OrdinalIgnoreCase );
		using ( var pak = open( "pakchunk0-Windows.pak" ) )
		using ( var registry = PakEntry.Open( pak, "Stalker2/AssetRegistry.bin" ) )
		{
			foreach ( var (type, path) in CookedRegistry.Read( registry ) )
				if ( type is "Texture2D" or "StaticMesh" or "MaterialInstanceConstant" or "Material"
					or "SkeletalMesh" or "Skeleton" or "AnimSequence" or "AkAudioEvent" or "AnimMontage"
					or "NiagaraSystem" or "ParticleSystem" or "TextureLightProfile" or "PaperSprite" or "PrefabAsset"
					or "CurveFloat" or "CurveLinearColor" or "CurveLinearColorAtlas" or "CurveVector" or "TextureCube" or "Texture2DArray"
					or "BlueprintGeneratedClass" ||
					(type == "World" && (path.Contains( WorldPartition.Generated, StringComparison.OrdinalIgnoreCase ) ||
						path.EndsWith( WorldPartition.WorldName, StringComparison.OrdinalIgnoreCase ))) )
					classes[path] = type;
		}

		foreach ( var name in containers )
		{
			var store = new IoStore( name, open );
			foreach ( var chunk in store.Chunks )
				if ( chunk.Id.Type is ChunkType.Bulk or ChunkType.Optional or ChunkType.Mapped )
					bulk[chunk.Id] = chunk;

			foreach ( var (file, chunk) in store.Files() )
			{
				if ( chunk.Id.Type != ChunkType.Package || chunk.Id.Index != 0 ) continue;
				bool map = file.EndsWith( ".umap", StringComparison.OrdinalIgnoreCase );
				if ( !map && !file.EndsWith( ".uasset", StringComparison.OrdinalIgnoreCase ) ) continue;
				string path = PackagePath( map ? file[..^5] : file[..^7] );
				if ( path != null && classes.TryGetValue( path, out string type ) )
				{
					if ( map && type == "World" ) maps[path] = chunk;
					else if ( !map && type == "BlueprintGeneratedClass" ) World.Templates.Index( path, chunk );
					else if ( !map ) Assets[path] = new( type, chunk );
				}
			}
			store.DiscardIndex();
		}
		foreach ( var (path, asset) in Assets )
			if ( asset.Class is "Material" or "MaterialInstanceConstant" ) materialPaths[asset.Chunk.Id.Package] = path;
		foreach ( var (path, chunk) in maps )
		{
			if ( path.Contains( "/_Generated_/Terrain_L", StringComparison.OrdinalIgnoreCase ) )
			{
				string name = Path.GetFileName( path );
				Water.Index( name, chunk );
				if ( RoadTile.Coordinates( name, out int x, out int y ) )
					roads.Add( (x, y), new( () => Cache?.Road( chunk, x, y ) ?? RoadTile.Read( this, chunk, x, y ) ) );
				foreach ( var proxy in LandscapeProxy.Index( chunk ) )
					Landscapes.Add( (proxy.X, proxy.Y), proxy );
			}
			else World.Index( path, chunk );
		}
	}

	LandscapeTile ReadTile( LandscapeProxy proxy, bool edgesOnly = false )
	{
		var tile = Exports.Terrain( new ZenPackage( proxy.Chunk.Read(), 5 ), proxy, b => ReadBulk( proxy.Chunk.Id.Package, b ), edgesOnly );
		lock ( edges ) edges.TryAdd( (proxy.X, proxy.Y), tile.GetEdges() );
		return tile;
	}

	LandscapeTile.Edges EdgesAt( int x, int y )
	{
		if ( !Landscapes.TryGetValue( (x, y), out var proxy ) ) return null;
		lock ( edges )
			if ( edges.TryGetValue( (x, y), out var cached ) ) return cached;
		// Decode outside the lock. ReadTile never requests neighbours recursively.
		ReadTile( proxy, edgesOnly: true );
		lock ( edges ) return edges[(x, y)];
	}

	public LandscapeTile Terrain( LandscapeProxy proxy, bool world = false )
	{
		var tile = ReadTile( proxy );
		int x = proxy.X, y = proxy.Y;
		tile.Join( EdgesAt( x + 1, y ), EdgesAt( x, y + 1 ), EdgesAt( x + 1, y + 1 ) );
		if ( world )
		{
			// All roads sharing a sample must measure from the original height.
			// Only touched border samples can have more than one owner.
			var sourceBorder = new Dictionary<int, ushort>();
			foreach ( var neighbour in RoadNeighbours( x, y ) )
				neighbour.Tile.Apply( tile, neighbour.X - x, neighbour.Y - y, sourceBorder );
		}
		return tile;
	}

	public IEnumerable<(int X, int Y, RoadTile Tile)> RoadNeighbours( int x, int y )
	{
		for ( int j = y - 1; j <= y + 1; ++j )
			for ( int i = x - 1; i <= x + 1; ++i )
				if ( Roads( i, j ) is { } tile ) yield return (i, j, tile);
	}

	public Func<string, CookedTexture> GroundTextures()
	{
		var atlas = new Lazy<CookedTexture>( () => Assets.TryGetValue( GroundPalette.Atlas, out var entry )
			? Texture( entry.Chunk ) : null );
		var water = Assets.FirstOrDefault( a => a.Key.EndsWith( "/T_ter_water_river_D", StringComparison.OrdinalIgnoreCase ) );
		return layer =>
		{
			if ( layer == "water" && water.Key != null ) return Texture( water.Value.Chunk, 512 );
			if ( layer != "water" && atlas.Value != null )
				return GroundPalette.Extract( atlas.Value, GroundPalette.Swatch( layer ) );
			return new( 1, 1, 1, Sandbox.ImageFormat.RGBA8888, [128, 120, 106, 200] );
		};
	}

	static bool IsContainer( string name ) => name.StartsWith( "pakchunk", StringComparison.OrdinalIgnoreCase ) &&
		name.EndsWith( ".utoc", StringComparison.OrdinalIgnoreCase ) && !name.Contains( '/' ) && !name.Contains( '\\' );

	static long Patch( string name )
	{
		if ( !name.EndsWith( "_P.utoc", StringComparison.OrdinalIgnoreCase ) ) return 0;
		string stem = name[..^7];
		return uint.TryParse( stem[(stem.LastIndexOf( '_' ) + 1)..], out uint version ) ? 2L + version : 1;
	}

	static string PackagePath( string file )
	{
		const string content = "/Content/";
		int split = file.IndexOf( content, StringComparison.OrdinalIgnoreCase );
		if ( split < 1 ) return null;
		string root = file[..split];
		if ( root.Equals( "Stalker2", StringComparison.OrdinalIgnoreCase ) ) root = "Game";
		else if ( root.Equals( "Engine/Plugins/Interchange/Assets", StringComparison.OrdinalIgnoreCase ) ) root = "InterchangeAssets";
		else root = root[(root.LastIndexOf( '/' ) + 1)..];
		return "/" + root + "/" + file[(split + content.Length)..];
	}

	internal byte[] ReadBulk( ulong package, BulkData data )
	{
		var type = data.Optional ? ChunkType.Optional : (data.Flags & 4096) != 0 ? ChunkType.Mapped : ChunkType.Bulk;
		if ( !bulk.TryGetValue( new( package, type, checked((ushort)data.CookedIndex) ), out var chunk ) )
		{
			if ( data.Optional ) return null;
			throw new InvalidDataException( $"Missing {type} chunk for package {package:X16}." );
		}
		return chunk.Read( data.Offset, data.Size );
	}

	public CookedTexture Texture( IoChunk chunk, int maxDimension = 16384 ) =>
		Exports.Texture( new ZenPackage( chunk.Read(), 5 ), b => ReadBulk( chunk.Id.Package, b ), maxDimension );

	internal StaticMeshLod.Geometry CollisionMesh( IoChunk chunk )
	{
		var package = new ZenPackage( chunk.Read(), 5 );
		var geometry = Exports.FirstMesh( package, b => ReadBulk( chunk.Id.Package, b ), StaticMeshLod.ReadGeometry );
		return WorldGeometry.PrepareCollision( package.Name, geometry );
	}

	// Road curves use the ribbon UVs. Water footprints use the original vertex positions.
	internal StaticMeshLod SurfaceBuffers( IoChunk chunk ) =>
		Exports.FirstMesh( new ZenPackage( chunk.Read(), 5 ), b => ReadBulk( chunk.Id.Package, b ), StaticMeshLod.ReadBuffers );

	public Base.StaticMeshAsset Mesh( IoChunk chunk, bool world = false, string slots = null )
	{
		var package = new ZenPackage( chunk.Read(), 5 );
		var mesh = Exports.Mesh( package, b => ReadBulk( chunk.Id.Package, b ), out var stripped );
		if ( slots != null ) ApplyOverrides( slots, mesh.Materials );
		if ( stripped != null ) MeshMaterialSlots.Restore( this, package.Name, mesh, stripped );
		if ( world )
		{
			MaskedMaterials.RepairLastImpostor( this, mesh );
			WorldGeometry.Prepare( package.Name, mesh );
		}
		return mesh;
	}
	public SkeletalMesh Character( IoChunk chunk ) => Exports.Character( new ZenPackage( chunk.Read(), 5 ), b => ReadBulk( chunk.Id.Package, b ) );
	public Bone[] Skeleton( IoChunk chunk ) => Exports.Skeleton( new ZenPackage( chunk.Read(), 5 ) );
	public AnimationSequence Animation( IoChunk chunk ) => Exports.Animation( new ZenPackage( chunk.Read(), 5 ),
		path => Assets.TryGetValue( path, out var entry ) && entry.Class == "Skeleton" ? Skeleton( entry.Chunk ) : null );
	public CookedSound Sound( IoChunk chunk, byte[] books, int recording = 0 ) =>
		Exports.Sound( new ZenPackage( chunk.Read(), 5 ), b => ReadBulk( chunk.Id.Package, b ), books, recording );

	// Cache only packages that are actually used as parents. Retain decoded
	// properties, never an open reader, the Zen payload or an Unreal shader image.
	sealed record MaterialSource( string Name, MaterialExport Data, string[] Dependencies );
	readonly Dictionary<ulong, Lazy<MaterialSource>> materialParents = new();

	static MaterialSource ReadMaterial( IoChunk source )
	{
		var package = new ZenPackage( source.Read(), 5 );
		try
		{
			if ( MaterialReader.Read( package ) is MaterialExport data )
				return new( package.Name, data, [] );
		}
		catch ( Exception ex ) when ( ex is InvalidDataException or EndOfStreamException or NotSupportedException )
		{
			// Unknown cook. Do not project a partially read record.
		}
		return new( package.Name, null, package.Dependencies.ToArray() );
	}

	MaterialSource ParentMaterial( IoChunk chunk )
	{
		Lazy<MaterialSource> parent;
		lock ( materialParents )
		{
			if ( !materialParents.TryGetValue( chunk.Id.Package, out parent ) )
				materialParents[chunk.Id.Package] = parent = new( () => ReadMaterial( chunk ) );
		}
		return parent.Value;
	}

	public UnrealMaterial Material( IoChunk chunk ) => Material( ReadMaterial( chunk ), chunk.Id.Package );

	// Some simplified building components point to a private material and
	// texture in their generated level. Preserve the inherited surface values
	// and resolve the positive FPackageIndex separately from imported paths.
	internal (UnrealMaterial, CookedTexture) LocalColor( ZenPackage package, int index, Func<BulkData, byte[]> bulk )
	{
		if ( (uint)index >= package.Exports.Length || package.Exports[index].Class != MaterialReader.InstanceClass )
			throw new InvalidDataException( "Expected an embedded material instance." );
		using var r = package.OpenExport( index );
		var data = new MaterialReader( package, r ).Export( false );
		foreach ( MaterialRecord texture in data.Fields.Items( 21 ) )
		{
			if ( texture.Get<MaterialRecord>( 0 )?.Get<string>( 0 ) != "BaseColorTexture" ) continue;
			int id = texture.Get<MaterialReference>( 1 ).Index;
			if ( id <= 0 ) break;
			var surface = Material( new( package.Exports[index].Name, data, [] ), 0 );
			return (surface, Exports.LocalTexture( package, id - 1, bulk, 512 ));
		}
		throw new InvalidDataException( "Missing embedded base color." );
	}

	UnrealMaterial Material( MaterialSource source, ulong id )
	{
		string sourceName = source.Name;
		var result = new UnrealMaterial { ShapeBlades = WorldGeometry.IsLowGrass( sourceName ) };
		var visited = new HashSet<ulong> { id };
		var values = new MaterialValues();
		bool glass = false;
		bool IsTexture( string path ) => Assets.TryGetValue( path, out var entry ) && entry.Class == "Texture2D";

		void Apply( MaterialSource current )
		{
			if ( current.Data is not MaterialExport data )
			{
				MaterialParameters.BindDependencies( result, current.Dependencies, IsTexture, current.Name );
				return;
			}
			glass |= current.Name.EndsWith( "/M_PBR_Glass", StringComparison.OrdinalIgnoreCase );
			if ( !data.IsMaster && data.Fields.Get<MaterialReference>( 10 ).Path is string parent &&
				Assets.TryGetValue( parent, out var entry ) && entry.Class is "Material" or "MaterialInstanceConstant" &&
				visited.Count < 32 && visited.Add( entry.Chunk.Id.Package ) )
				Apply( ParentMaterial( entry.Chunk ) );
			values.Merge( data, current.Name );
		}
		Apply( source );
		new MaterialParameters( values ).Apply( result, IsTexture );
		if ( CompiledWater.Read( values, IsTexture ) is { } water )
		{
			result.Water = water;
			result.Normal = water.Normal;
			result.Albedo = water.Layer;
			return result;
		}
		ArchitecturePaint.Apply( result, values, IsTexture );
		CompiledArchitecture.Apply( this, result, values, IsTexture );
		if ( values.Surface == null )
		{
			bool foliage = sourceName.Contains( "/nature/grass/", StringComparison.OrdinalIgnoreCase ) ||
				sourceName.Contains( "/nature/bush/", StringComparison.OrdinalIgnoreCase ) ||
				sourceName.Contains( "MasterFoliage", StringComparison.OrdinalIgnoreCase ) ||
				result.Albedo is string diffuse && diffuse.Contains( "/nature/trees/", StringComparison.OrdinalIgnoreCase ) &&
					diffuse.Contains( "atlas", StringComparison.OrdinalIgnoreCase );
			result.TwoSided = foliage;
			if ( result.Opacity != null || (foliage && result.Albedo != null) ) result.Blend = BlendMode.Masked;
		}
		if ( result.Albedo == null && result.Emissive == null && result.Opacity == null )
		{
			var shape = Effects.Shape( sourceName );
			if ( shape != ParticleShape.None )
			{
				result.ParticleShape = (int)shape;
				result.TwoSided = result.Unlit = true;
				result.Blend = shape == ParticleShape.Ring ? BlendMode.Translucent : BlendMode.Additive;
			}
		}
		if ( glass && result.Blend == BlendMode.Translucent )
		{
			// The master also references rain and debug inputs. The glass layer
			// uses its own tint, clear opacity and optional dirt mask.
			result.Glass = true;
			result.Albedo = result.GlassAlbedo;
			result.Normal = result.Emissive = result.Packed = null;
			result.MetallicMap = result.RoughnessMap = result.Occlusion = null;
			result.Metallic = 0;
			result.TwoSided = true;
		}
		// RHO decals pack opacity in blue. Their parent T_mask is a constant
		// swatch. Preserve any actual opacity-map override from the child.
		if ( result.Blend is BlendMode.Masked or BlendMode.Translucent && !result.Glass &&
			result.Packed?.EndsWith( "_RHO", StringComparison.OrdinalIgnoreCase ) == true &&
			(result.Opacity == null || result.Opacity.EndsWith( "/T_mask", StringComparison.OrdinalIgnoreCase )) )
		{
			result.Opacity = null;
			result.PackedOpacity = true;
		}
		// This cook's Swatches_parallax placeholder is constant RGB (255, 103, 0).
		// The red roughness is useful, but treating blue as AO blacks out entire
		// door frames and walls. A separate AO input still overrides the default.
		if ( result.Layout == MaskLayout.Rha && !result.PackedOpacity &&
			string.Equals( result.Packed, "/Game/_Stalker_2/textures/Swatches_parallax/T_mask_Vt", StringComparison.OrdinalIgnoreCase ) )
			result.Layout = MaskLayout.RoughnessOnly;
		if ( result.Blend == BlendMode.Opaque && result.LayerMask == null && result.Albedo is string texture )
		{
			string file = Path.GetFileName( texture ).ToLowerInvariant();
			result.BlendSeams = file.StartsWith( "t_til_" ) && (file.Contains( "stucco" ) ||
				file.Contains( "plaster" ) || file.Contains( "whitewash" ) || file.Contains( "concrete" ));
		}
		if ( GroundPalette.ForPackedTexture( result.Albedo ) is string layer )
		{
			result.Albedo = GroundPalette.PathFor( layer );
			result.ProjectGround = true;
			result.Normal = null;
		}
		if ( result.Blend == BlendMode.Masked )
		{
			// Simplygon moves the baked variants out of nature/ and sometimes
			// puts them under MI_renamed. Read the asset family from the basename.
			var baked = sourceName.StartsWith( "/Game/Simplygon/LODRecipe/Materials/", StringComparison.OrdinalIgnoreCase )
				? Path.GetFileName( sourceName ) : "";
			bool Family( string token ) => baked.StartsWith( "M_SM_" + token, StringComparison.OrdinalIgnoreCase ) ||
				baked.StartsWith( "MI_SM_" + token, StringComparison.OrdinalIgnoreCase ) ||
				baked.StartsWith( "MI_" + token, StringComparison.OrdinalIgnoreCase );
			result.GrassCards = sourceName.Contains( "/nature/grass/", StringComparison.OrdinalIgnoreCase ) ||
				Family( "gra_" );
			result.CanopyCards = result.ShadingModel == 6 && (
				sourceName.Contains( "/nature/trees/", StringComparison.OrdinalIgnoreCase ) ||
				sourceName.Contains( "/nature/bush/", StringComparison.OrdinalIgnoreCase ) ||
				Family( "tre_" ) || Family( "bush_" ));
			// Acacia cards are mostly wound downwards. The native two-sided
			// surface already turns those normals toward the eye. Reversing them
			// again forces the environment BRDF to grazing across entire leaves.
			if ( result.CanopyCards && result.TwoSided ) result.OneSidedNormal = false;
		}
		return result;
	}
}
