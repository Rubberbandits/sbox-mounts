using Sandbox;
using Sandbox.Mounting;
using Sandbox.Utility;
using System;
using System.Collections.Generic;
using System.IO;
using UnrealEngine5.Archives;
using UnrealEngine5.Base;
using UnrealEngine5.Formats;
using WorldProfile = UnrealEngine5.Base.MaterialLoader.WorldProfile;

namespace UnrealEngine5.Stalker2;

internal sealed partial class WorldSceneCache
{
	internal sealed record CachedSurface( CompiledMaterial File, (string Path, int Cap)[] Maps );

	// Prepare only the active passes, on the same worker that selects the water.
	internal void PrepareWater( WorldWater water, UnrealWater data )
	{
		var chunk = catalog.Assets[water.Material].Chunk;
		void Warm( WaterPass pass )
		{
			var surface = PrepareSurface( water.Material, chunk, MaterialLoader.Profile( WorldLod.Native ), false, pass );
			foreach ( var (texture, cap) in surface.Maps )
			{
				var source = catalog.Assets[texture].Chunk;
				PrepareImage( TextureKey( source, cap ), () => catalog.Texture( source, cap ) );
			}
		}
		Warm( water.Native ? WaterPass.Body : WaterPass.Mesh );
		if ( water.Native && data.HasLayer ) Warm( WaterPass.Layer );
	}

	sealed class TextureSource( string local = null, Texture color = null ) : ITextureSource
	{
		public Texture ResolveTexture( string path )
		{
			if ( local != null && path == local ) return color;
			if ( path == SourceMaterial.White ) return Sandbox.Texture.White;
			if ( !path.StartsWith( "mount://stalker2/textures/", StringComparison.Ordinal ) )
				throw new InvalidDataException( "Unexpected world texture reference." );
			var result = Sandbox.Texture.Load( path );
			return result is { IsValid: true, IsError: false } ? result :
				throw new InvalidDataException( $"Unavailable mounted texture {path}" );
		}
	}

	// The VMAT is self-contained apart from its mounted texture references.
	// Keep a small dependency index for scheduling mip reads off the scene thread.
	internal CachedSurface PrepareSurface( string path, IoChunk chunk, WorldProfile profile, bool wire, WaterPass pass = WaterPass.Mesh )
	{
		bool world = profile.Material != null;
		string child = pass switch
		{
			WaterPass.Body => MaterialLoader.BodyName,
			WaterPass.Layer => MaterialLoader.LayerName,
			_ => !world ? "source.vmat" : wire ? profile.Wire : profile.Material
		};
		string name = AssetRegistry.PathFor( ResourceType.Material, path ) + (world ? "/" + child : "");
		// Invalidate former generic surface conversions for water only.
		string variant = CompiledWater.IsWater( path ) ? "slw1/" : "";
		return PrepareSurface( $"materials/{chunk.Id.Package:x}/{variant}{child}_c", name, () => Material( chunk ), profile, wire, pass: pass );
	}

	CachedSurface PrepareSurface( string key, string name, Func<UnrealMaterial> read, WorldProfile profile, bool wire, string local = null,
		WaterPass pass = WaterPass.Mesh )
	{
		bool world = profile.Material != null;
		return Keep( key, () =>
		{
			if ( store.TryRead( key + ".index", r =>
			{
				var crc = r.ReadUInt64();
				var maps = new (string, int)[r.Count( 128 )];
				for ( int i = 0; i < maps.Length; ++i ) maps[i] = (r.ReadString(), r.ReadInt32());
				return (crc, maps);
			}, out var index ) && store.ReadPayload( key ) is { } data )
			{
				try
				{
					if ( Crc64.FromBytes( data ) != index.crc ) throw new InvalidDataException( "Damaged cached VMAT." );
					return new CachedSurface( CompiledMaterial.Read( data ), index.maps );
				}
				catch ( Exception ex ) { store.Fault( ex ); }
			}
			var maps = new List<(string Path, int Cap)>();
			string Resolve( string asset, int cap )
			{
				if ( string.IsNullOrEmpty( asset ) || !catalog.Assets.TryGetValue( asset, out var tex ) ||
					tex.Class is not ("Texture2D" or "TextureCube" or "Texture2DArray" or "TextureLightProfile") ) return null;
				if ( cap == 0 ) cap = world ? profile.Surface : 16384;
				maps.Add( (asset, cap) );
				return "mount://stalker2/" + AssetRegistry.PathFor( ResourceType.Texture, asset ) +
					(world ? "/" + Base.TextureLoader.WorldName( cap ) : "");
			}

			var parameters = MaterialLoader.Parameters( read(), world, wire, profile, Resolve, SourceMaterial.White, local, pass );
			var bytes = parameters.Compile( name );
			var file = CompiledMaterial.Read( bytes );
			if ( file.Shader != parameters.Shader ) throw new InvalidDataException( "VMAT shader mismatch." );
			if ( store.WritePayload( key, bytes ) )
				store.Save( key + ".index", w =>
				{
					w.Write( Crc64.FromBytes( bytes ) );
					w.Write( maps.Count );
					foreach ( var map in maps ) { w.Write( map.Path ); w.Write( map.Cap ); }
				} );
			return new CachedSurface( file, maps.ToArray() );
		}, s => 16384 + s.Maps.Length * 512 );
	}

	static Material CreateSurface( string name, CompiledMaterial file, TextureSource textures )
	{
		if ( file.Shader is not ("shaders/ue5/surface.shader" or "shaders/ue5/painted_metal.shader" or
			MaterialLoader.BodyShader or MaterialLoader.WaterShader) )
			throw new InvalidDataException( "Unexpected cached material shader." );
		var material = file.Create( name, file.Shader, textures );
		return material is { IsValid: true, IsError: false } ? material : throw new InvalidDataException( $"Failed to load {name}" );
	}

	internal Material LoadSurface( string name, string path, IoChunk chunk, WorldLod? tier, bool wire, WaterPass pass = WaterPass.Mesh )
	{
		try
		{
			var surface = PrepareSurface( path, chunk, tier.HasValue ? MaterialLoader.Profile( tier.Value ) : default, wire, pass );
			return CreateSurface( name, surface.File, new TextureSource() );
		}
		catch ( Exception ex ) { store.Fault( ex ); return null; }
	}

	// HLOD exports have no entry in the asset registry. Give each actor slot
	// its own stable VMAT/VTEX pair and resolve its private atlas at import.
	(CachedSurface Surface, Image Color, string Name) PrepareLocalSurface( string path, string slots, int slot )
	{
		string name = $"ue5cache/{AssetId( null, path )}/{slots}/local-{slot}";
		var profile = MaterialLoader.Profile( WorldLod.Proxy );
		var surface = PrepareSurface( name + ".vmat_c", name + ".vmat",
			() => Proxy( path, slots ).Embedded[slot].Data, profile, false, name + ".vtex" );
		var image = PrepareImage( name + ".vtex_c", () => LocalColor( path, slots, slot ) );
		return (surface, image, name);
	}

	CookedTexture LocalColor( string path, string slots, int slot ) =>
		Base.TextureLoader.EmbeddedColor( Proxy( path, slots ).Embedded[slot].Color, MaterialLoader.Profile( WorldLod.Proxy ).Color );

	Material LoadLocalSurface( string path, string slots, int slot )
	{
		var (surface, image, name) = PrepareLocalSurface( path, slots, slot );
		var texture = CreateImage( name + ".vtex", image, () => LocalColor( path, slots, slot ) );
		if ( texture is not { IsError: false } ) throw new InvalidDataException( "Unavailable proxy atlas." );
		return CreateSurface( name + ".vmat", surface.File, new TextureSource( name + ".vtex", texture ) );
	}
}
