using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnrealEngine5.Archives;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

internal enum ParticleShape { None, Soft, Spark, Ring }
internal enum RendererKind { Sprite, Mesh, Light, Ribbon }
internal sealed record EffectLayer( string Name, RendererKind Kind, string Material, string[] Models, int Columns, int Rows );

/// <summary>Cooked renderer bindings, independent of the Niagara VM or Cascade module code.</summary>
internal static class Effects
{
	const ulong Sprite = 0x5a7f635d195c43c3, Ribbon = 0x5e73ed80c1a86a4d, Light = 0x69a77a48eb63c9f8;
	const ulong Mesh = 0x5eeb72c0fa40387f, Required = 0x566a92c5cf74b8a5, MeshModule = 0x550bed4927758b3e;

	public static EffectLayer[] Read( Catalog catalog, IoChunk chunk )
	{
		var p = new ZenPackage( chunk.Read(), 5 );
		var layers = new List<EffectLayer>();
		for ( int i = 0; i < p.Exports.Length && layers.Count < 64; i++ )
		{
			var e = p.Exports[i];
			if ( e.Class is not (Sprite or Ribbon or Mesh or Light or Required or MeshModule) ) continue;
			string name = e.Outer < (ulong)p.Exports.Length && e.Class is not (Required or MeshModule)
				? p.Exports[(int)e.Outer].Name : e.Name;
			if ( e.Class == Light )
			{
				layers.Add( new( name, RendererKind.Light, null, [], 1, 1 ) );
				continue;
			}
			using var r = p.OpenExport( i );
			var fields = UnversionedProperties.ReadHeader( r );
			bool Has( int index ) => fields.Any( f => f.Index == index && !f.IsZero );
			string material = null;
			var models = new List<string>();
			int cols = 1, rows = 1;
			var kind = e.Class switch
			{
				Mesh or MeshModule => RendererKind.Mesh,
				Ribbon => RendererKind.Ribbon,
				_ => RendererKind.Sprite
			};
			if ( Has( 0 ) )
			{
				int first = r.ReadInt32();
				if ( e.Class == Mesh )
				{
					// Mesh entries have variable-sized parameter bindings. Require the
					// mesh struct header and an import of the correct type for each entry.
					var data = p.ExportBytes( i );
					int offset = (int)r.BaseStream.Position;
					if ( first is < 1 or > 64 ) continue;
					for ( int k = offset + 4; k <= Math.Min( data.Length - 4, offset + 8192 ); k++ )
					{
						if ( data[k + 3] != 255 || data[k + 2] != 255 ) continue;
						string path = p.ImportedPath( BitConverter.ToInt32( data[k..] ) );
						if ( path == null ) continue;
						if ( models.Count < first && data[k - 4] == 0x80 && data[k - 3] == 0x19 &&
							catalog.IsMesh( path ) && !path.EndsWith( "/SM_ErrorCube", StringComparison.OrdinalIgnoreCase ) )
							models.Add( path );
						else if ( catalog.MaterialId( path ) != 0 ) { material = path; break; }
					}
				}
				else if ( e.Class == MeshModule )
				{
					string model = p.ImportedPath( first );
					if ( catalog.IsMesh( model ) ) models.Add( model );
				}
				else
				{
					string path = p.ImportedPath( first );
					if ( catalog.MaterialId( path ) != 0 ) material = path;
					if ( e.Class == Sprite && Has( 8 ) && !Has( 1 ) && !Has( 2 ) && !Has( 6 ) )
					{
						// SourceMode, Alignment, FacingMode, PivotInUVSpace, SubImageSize.
						r.BaseStream.Position += (Has( 3 ) ? 1 : 0) + (Has( 4 ) ? 1 : 0) +
							(Has( 5 ) ? 1 : 0) + (Has( 7 ) ? 16 : 0);
						double x = r.ReadDouble(), y = r.ReadDouble();
						if ( x is >= 1 and <= 64 && y is >= 1 and <= 64 && x * y <= 256 && (int)x == x && (int)y == y )
							(cols, rows) = ((int)x, (int)y);
					}
				}
			}
			if ( kind == RendererKind.Mesh && models.Count == 0 || e.Class == Required && material == null ) continue;
			if ( material?.EndsWith( "/M_VFX_invalidcontent", StringComparison.OrdinalIgnoreCase ) == true ) material = null;
			layers.Add( new( name, kind, material, models.ToArray(), cols, rows ) );
		}
		return layers.ToArray();
	}

	public static SpriteSheet Paper( Catalog catalog, IoChunk chunk )
	{
		var p = new ZenPackage( chunk.Read(), 5 );
		int i = Array.FindIndex( p.Exports, e => e.Class == 0x6505e0a8a4feb320 && e.Outer == ulong.MaxValue );
		if ( i < 0 ) throw new InvalidDataException( "Missing PaperSprite." );
		using var r = p.OpenExport( i );
		int x = 0, y = 0, w = 0, h = 0;
		foreach ( var field in UnversionedProperties.ReadHeader( r ) )
		{
			if ( field.IsZero ) continue;
			switch ( field.Index )
			{
				case 1: x = checked((int)r.ReadDouble()); y = checked((int)r.ReadDouble()); break;
				case 2: w = checked((int)r.ReadDouble()); h = checked((int)r.ReadDouble()); break;
				case 3:
					var texture = p.ImportedPath( r.ReadInt32() );
					if ( texture == null || !catalog.Assets.TryGetValue( texture, out var asset ) || asset.Class != "Texture2D" )
						throw new InvalidDataException( "Invalid sprite atlas." );
					return new( asset.Chunk, 1, 1, x, y, w, h );
				default: throw new InvalidDataException( $"Unexpected sprite property {field.Index}." );
			}
		}
		throw new InvalidDataException( "Missing sprite atlas." );
	}

	public static ParticleShape Shape( string path )
	{
		if ( path == null || !path.Contains( "/VFX/", StringComparison.OrdinalIgnoreCase ) ) return ParticleShape.None;
		string name = Path.GetFileName( path ).ToLowerInvariant();
		if ( name.Contains( "vat_" ) || name.Contains( "alembic" ) ) return ParticleShape.None;
		if ( name.Contains( "spark" ) ) return ParticleShape.Spark;
		if ( name.Contains( "shockwave" ) || name.Contains( "radialdistortion" ) ||
			name.Contains( "refraction_gravitation" ) || name.Contains( "distortion_" ) ) return ParticleShape.Ring;
		if ( name.Contains( "glowsprite" ) || name.Contains( "glow_sphere" ) || name.Contains( "glow_connect" ) ||
			name.Contains( "defaultsprite" ) || name.Contains( "smallparticle" ) ) return ParticleShape.Soft;
		return ParticleShape.None;
	}

	// Expose useful standalone flipbooks without opening every effect during registration.
	internal static bool Standalone( string path, out int columns, out int rows )
	{
		columns = rows = 1;
		if ( !path.Contains( "/VFX/", StringComparison.OrdinalIgnoreCase ) ) return false;
		string n = Path.GetFileName( path ).ToLowerInvariant();
		if ( n.EndsWith( "_n" ) || n.Contains( "normal" ) || n.Contains( "lookup" ) ||
			n.Contains( "noise" ) || n.Contains( "vat_" ) || n.EndsWith( "_rma" ) ) return false;
		foreach ( string token in n.Split( '_', '-' ) )
		{
			int i = token.IndexOf( 'x' );
			if ( i < 1 || !int.TryParse( token[..i], out int x ) || !int.TryParse( token[(i + 1)..], out int y ) ||
				x is < 1 or > 64 || y is < 1 or > 64 || x * y > 256 ) continue;
			(columns, rows) = (x, y);
			return true;
		}
		return n.EndsWith( "_ma" ) || (n.EndsWith( "_d" ) && (n.Contains( "sprite" ) || n.Contains( "smoke" ) ||
			n.Contains( "fire" ) || n.Contains( "spark" ) || n.Contains( "flash" ) || n.Contains( "flare" ) ||
			path.Contains( "TexturesSprite", StringComparison.OrdinalIgnoreCase )));
	}

	// The cooked VFX master often samples a single-channel mask instead of a base color.
	public static SpriteSheet Sheet( Catalog catalog, EffectLayer layer, UnrealMaterial material )
	{
		var paths = new List<string> { material?.Emissive, material?.Albedo, material?.Opacity };
		if ( layer.Material != null )
			paths.AddRange( new ZenPackage( catalog.Assets[layer.Material].Chunk.Read(), 5 ).Dependencies );
		string best = null;
		int score = -1;
		foreach ( string path in paths )
		{
			if ( path == null || !catalog.Assets.TryGetValue( path, out var a ) || a.Class != "Texture2D" ) continue;
			string n = Path.GetFileName( path ).ToLowerInvariant();
			if ( n.EndsWith( "_n" ) || n.Contains( "normal" ) || n.Contains( "lookup" ) || n.Contains( "invalidcontent" )
				|| n.Contains( "distort" ) || n.Contains( "vat_" ) || n.EndsWith( "_pos" ) || n.EndsWith( "_rot" ) ) continue;
			int rank = n.Contains( $"{layer.Columns}x{layer.Rows}" ) ? 5 : n.Contains( "noise" ) ? 0 :
				n.EndsWith( "_ma" ) || n.Contains( "flipbook" ) ? 4 : path == material?.Emissive || path == material?.Albedo ? 3 : 2;
			if ( rank > score ) (best, score) = (path, rank);
		}
		return best == null ? new( null, 1, 1, Shape: Shape( layer.Material ) ) : new( catalog.Assets[best].Chunk, layer.Columns, layer.Rows );
	}
}

