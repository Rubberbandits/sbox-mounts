using Sandbox;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnrealEngine5.Archives;
using UnrealEngine5.Base;
using UnrealEngine5.Formats;
using static UnrealEngine5.Stalker2.WorldCacheCodec;

namespace UnrealEngine5.Stalker2;

/// <summary>Shared by the loaders and the scene preparation workers. Never owns a Model, Scene, or GameObject.</summary>
internal sealed partial class WorldSceneCache( Catalog catalog, WorldCacheStore store )
{
	internal WorldCacheStore Store => store;
	readonly Dictionary<string, object> prepared = [];
	readonly Queue<(string Name, long Bytes)> recent = [];
	long bytes;
	const long MaxBytes = 128L << 20; // Geometry has a separate 128 MiB WorldMeshCache.

	T Keep<T>( string name, Func<T> make, Func<T, long> measure ) where T : class
	{
		lock ( prepared ) if ( prepared.TryGetValue( name, out var hit ) ) return (T)hit;
		var data = make();
		if ( data == null ) return null;
		long size = measure( data );
		if ( size > MaxBytes ) return data;
		lock ( prepared )
		{
			if ( prepared.TryGetValue( name, out var hit ) ) return (T)hit;
			while ( bytes + size > MaxBytes || recent.Count >= 8192 )
			{
				var old = recent.Dequeue();
				prepared.Remove( old.Name );
				bytes -= old.Bytes;
			}
			prepared.Add( name, data );
			recent.Enqueue( (name, size) );
			bytes += size;
		}
		return data;
	}

	internal WorldContent Cell( WorldCell cell ) =>
		store.Get( $"cell/{cell.Chunk.Id.Package:x}", ReadCell, WriteCell,
			() => catalog.World.Read( cell, catalog.IsMesh, catalog.MaterialId ) );

	internal RoadTile Road( IoChunk chunk, int x, int y ) =>
		store.Get( $"road/{chunk.Id.Package:x}/{x}/{y}", ReadRoad, WriteRoad, () => RoadTile.Read( catalog, chunk, x, y ) );

	internal LandscapeTile Terrain( LandscapeProxy proxy )
	{
		string key = $"terrain/{proxy.X}/{proxy.Y}";
		return Keep( key, () => store.Get( key, ReadTerrain, WriteTerrain, () => catalog.Terrain( proxy, true ) ),
			t => t.Heights.LongLength * 2 + t.Controls.LongLength * 4 );
	}

	internal StaticMeshLod.Geometry Collision( IoChunk chunk )
	{
		string key = $"collision/{chunk.Id.Package:x}";
		return Keep( key, () => store.Get( key, ReadCollision, WriteCollision, () => catalog.CollisionMesh( chunk ) ),
			c => c.Positions.LongLength * 12 + c.Indices.LongLength * 4 + c.Sections.LongLength * 24 );
	}

	internal StaticMeshAsset Cable( string slots )
	{
		string key = $"cable/{slots}";
		return Keep( key, () => WorldCables.Load( catalog, slots ), m => m.BufferBytes() );
	}

	internal StaticMeshAsset Proxy( string path, string slots ) =>
		Keep( $"proxy/{path}/{slots}", () => catalog.World.Architecture.Load( catalog, path, slots ), m => m.BufferBytes() +
			(m.Embedded?.Values.Sum( e => e.Color?.Pixels.LongLength ?? 0 ) ?? 0) );

	internal UnrealMaterial Material( IoChunk chunk )
	{
		string key = $"material/{chunk.Id.Package:x}";
		return Keep( key, () => catalog.Material( chunk ), _ => 4096 );
	}

	// Unsupported formats and tiny textures keep the original eager upload path.
	sealed record Image( WorldTextureSource Source, CookedTexture Pixels );
	Image PrepareImage( IoChunk chunk, int cap )
	{
		string key = $"texture/{chunk.Id.Package:x}/{cap}";
		return Keep( key, () =>
		{
			if ( WorldTextureSource.Open( store, key ) is { } hit ) return new Image( hit, null );
			var input = catalog.Texture( chunk, cap );
			if ( WorldTextureSource.Save( store, key, input ) && WorldTextureSource.Open( store, key ) is { } source )
				return new Image( source, null );
			return new Image( null, input );
		}, i => i.Pixels?.Pixels.LongLength ?? 66000 );
	}

	internal Texture Texture( string name, IoChunk chunk, int cap )
	{
		var image = PrepareImage( chunk, cap );
		if ( image.Source != null )
		{
			try { return image.Source.Create( name, () => catalog.Texture( chunk, cap ) ); }
			catch ( Exception ex ) { store.Fault( ex ); return null; }
		}
		return TextureLoader.Create( name, image.Pixels );
	}

	internal void Prepare( string path, string slots, WorldLod tier, HashSet<string> seen = null, bool mirror = false )
	{
		string[] materials;
		bool wire = false;
		if ( path == WorldCables.Path ) materials = PrepareModel( null, slots, mirror, seen != null, out wire );
		else if ( WorldHlod.IsProxy( path ) ) materials = Proxy( path, slots ).Materials;
		else
		{
			if ( !catalog.Assets.TryGetValue( path, out var entry ) || entry.Class != "StaticMesh" ) return;
			if ( tier == WorldLod.Collision ) { Collision( entry.Chunk ); return; }
			if ( tier == WorldLod.Native || seen != null )
				materials = PrepareModel( entry.Chunk, slots, mirror, seen != null, out wire );
			else
			{
				var asset = catalog.Meshes.Read( entry.Chunk, true, slots );
				materials = asset.Materials;
				wire = asset.WireCoverage;
			}
		}
		var profile = MaterialLoader.Profile( tier );
		foreach ( var p in materials )
		{
			if ( string.IsNullOrEmpty( p ) || !catalog.Assets.TryGetValue( p, out var entry ) ||
				seen?.Add( $"material/{entry.Chunk.Id.Package:x}/{profile.Tier}/{wire}" ) == false ) continue;
			var surface = PrepareSurface( p, entry.Chunk, profile, wire );
			foreach ( var (texture, cap) in surface.Maps )
			{
				if ( !catalog.Assets.TryGetValue( texture, out var tex ) ||
					seen?.Add( $"texture/{tex.Chunk.Id.Package:x}/{cap}" ) == false ) continue;
				PrepareImage( tex.Chunk, cap );
			}
		}
	}
}
