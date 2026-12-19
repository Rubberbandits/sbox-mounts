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

	sealed class TextureSource : ITextureSource
	{
		public Texture ResolveTexture( string path )
		{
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
	internal CachedSurface PrepareSurface( string path, IoChunk chunk, WorldProfile profile, bool wire )
	{
		bool world = profile.Material != null;
		string child = !world ? "source.vmat" : wire ? profile.Wire : profile.Material;
		string name = AssetRegistry.PathFor( ResourceType.Material, path ) + (world ? "/" + child : "");
		return PrepareSurface( $"materials/{chunk.Id.Package:x}/{child}_c", name, () => Material( chunk ), profile, wire );
	}

	CachedSurface PrepareSurface( string key, string name, Func<UnrealMaterial> read, WorldProfile profile, bool wire )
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

			var parameters = MaterialLoader.Parameters( read(), world, wire, profile, Resolve, SourceMaterial.White );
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
		if ( file.Shader is not ("shaders/ue5/surface.shader" or "shaders/ue5/painted_metal.shader") )
			throw new InvalidDataException( "Unexpected cached material shader." );
		var material = file.Create( name, file.Shader, textures );
		return material is { IsValid: true, IsError: false } ? material : throw new InvalidDataException( $"Failed to load {name}" );
	}

	internal Material LoadSurface( string name, string path, IoChunk chunk, WorldLod? tier, bool wire )
	{
		try
		{
			var surface = PrepareSurface( path, chunk, tier.HasValue ? MaterialLoader.Profile( tier.Value ) : default, wire );
			return CreateSurface( name, surface.File, new TextureSource() );
		}
		catch ( Exception ex ) { store.Fault( ex ); return null; }
	}
}
