using System;
using System.Collections.Generic;
using System.IO;
using UnrealEngine5.Archives;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>One WorldMap_WP streaming proxy. Cell grid coordinates and landscape tile coordinates differ.</summary>
internal readonly record struct LandscapeProxy( IoChunk Chunk, string Name, int X, int Y )
{
	public const int Resolution = 512, Span = 508;
	public const float SpanCm = Span * 100f;
	internal static (int X, int Y) TileAt( Vector3 pointCm ) =>
		((int)MathF.Floor( pointCm.x / SpanCm ), (int)MathF.Floor( pointCm.y / SpanCm ));
	public string Path => $"worldmap_wp/tile_x{X:D2}_y{Y:D2}";
	public Vector3 Root => new( X * SpanCm, Y * SpanCm, 0 );
	public Vector3 Origin => LandscapeTile.Position( Root, SpanCm, 100, Resolution );

	// Keep all tiles under a moving player available immediately, including
	// the four-way junction. Only the distant ground can wait for another tick.
	internal bool Supports( Vector3 centreCm ) =>
		centreCm.x >= X * SpanCm - WorldRequest.RetainCm && centreCm.x <= (X + 1) * SpanCm + WorldRequest.RetainCm &&
		centreCm.y >= Y * SpanCm - WorldRequest.RetainCm && centreCm.y <= (Y + 1) * SpanCm + WorldRequest.RetainCm;

	public static IEnumerable<LandscapeProxy> Index( IoChunk chunk )
	{
		var names = ZenPackage.ReadPackageNames( chunk.Read( 0, Math.Min( chunk.Length, 65536 ) ) );
		foreach ( string name in names )
		{
			if ( !name.StartsWith( "LandscapeStreamingProxy_", StringComparison.Ordinal ) ) continue;
			var parts = name.Split( '_' );
			if ( parts.Length != 5 || parts[2] != "1" || !int.TryParse( parts[3], out int x ) ||
				!int.TryParse( parts[4], out int y ) || x is < 0 or > 255 || y is < 0 or > 255 ) continue;
			yield return new( chunk, name, x, y );
		}
	}

	// Preserve IDs across neighbouring tiles even if a layer has no allocation in one tile.
	public static readonly string[] Layers = [
		"dry_soil", "black_soil", "wet_soil", "forest_steppe", "steppe", "steppe_dry", "sand_desert",
		"red_sand", "urban", "pine", "decidious", "moss", "swamp_green", "burned", "red_forest", "sircaa", "water"
	];

	static int LayerId( string path )
	{
		if ( path == "/Engine/EngineResources/LandscapeVisibilityLayerInfo" ) return LandscapeComponent.Paint.Visibility;
		if ( path != null && path.EndsWith( "_LayerInfo", StringComparison.OrdinalIgnoreCase ) )
		{
			string name = path[(path.LastIndexOf( '/' ) + 1)..^10];
			int layer = Array.FindIndex( Layers, n => n.Equals( name, StringComparison.OrdinalIgnoreCase ) );
			if ( layer >= 0 ) return layer;
		}
		throw new NotSupportedException( $"Unknown landscape layer {path}." );
	}

	internal readonly record struct Allocation( int Layer, int Texture, int Channel );

	internal static Allocation[] Allocations( BinaryReader r, ZenPackage package )
	{
		var result = new Allocation[r.Count( 33 )];
		for ( int i = 0; i < result.Length; ++i )
		{
			string path = null;
			int texture = 0, channel = 0;
			foreach ( var slot in UnversionedProperties.ReadHeader( r ) )
			{
				if ( slot.IsZero ) continue;
				switch ( slot.Index )
				{
					case 0: path = package.ImportedPath( r.ReadInt32() ); break;
					case 1: texture = r.ReadByte(); break;
					case 2: channel = r.ReadByte(); break;
					default: throw new NotSupportedException( "Unknown weightmap allocation property." );
				}
			}
			result[i] = new( LayerId( path ), texture, channel );
		}
		Array.Sort( result, ( a, b ) => a.Layer.CompareTo( b.Layer ) );
		return result;
	}
}

internal static partial class Exports
{
	const ulong LandscapeProxyClass = 0x5885d1b655211099;
	const ulong LandscapeComponentClass = 0x576a7b47f54828be;
	const ulong SceneComponentClass = 0x6173746e69679569;

	public static LandscapeTile Terrain( ZenPackage package, LandscapeProxy proxy, Func<BulkData, byte[]> bulk, bool edgesOnly )
	{
		int owner = Array.FindIndex( package.Exports, e => e.Class == LandscapeProxyClass && e.Name == proxy.Name + "_0" );
		if ( owner < 0 ) throw new InvalidDataException( $"Missing {proxy.Name} in {package.Name}." );
		int root = Array.FindIndex( package.Exports, e => e.Outer == (ulong)owner && e.Class == SceneComponentClass );
		if ( root < 0 ) throw new InvalidDataException( "Missing landscape root." );
		using var r = package.OpenExport( root );
		Vector3 position = default, scale = Vector3.One;
		Vector3 Vector() => new( (float)r.ReadDouble(), (float)r.ReadDouble(), (float)r.ReadDouble() );
		foreach ( var slot in UnversionedProperties.ReadHeader( r ) )
		{
			if ( slot.IsZero ) continue;
			switch ( slot.Index )
			{
				case 5: position = Vector(); break;
				case 7: scale = Vector(); break;
				default: throw new NotSupportedException( $"Unknown landscape root field {slot.Index}." );
			}
		}
		if ( scale != new Vector3( 100 ) || position != proxy.Root )
			throw new NotSupportedException( $"Unexpected landscape placement for {proxy.Name}." );

		// The texture references here are positive FPackageIndex values into this .umap.
		var textures = new Dictionary<int, byte[]>();
		byte[] Map( int reference )
		{
			if ( textures.TryGetValue( reference, out var pixels ) ) return pixels;
			int index = reference - 1;
			if ( (uint)index >= package.Exports.Length || package.Exports[index].Class != TextureClass ||
				package.Exports[index].Outer != (ulong)owner ) throw new InvalidDataException( "Invalid landscape texture reference." );
			using var textureReader = package.OpenExport( index );
			var texture = Texture( package, textureReader, bulk, topMipOnly: true );
			if ( texture.Width != 256 || texture.Height != 256 || texture.Format != Sandbox.ImageFormat.BGRA8888 )
				throw new NotSupportedException( "Expected a full-resolution BGRA landscape texture." );
			pixels = texture.Pixels;
			textures.Add( reference, pixels );
			return pixels;
		}

		var components = new LandscapeComponent[4];
		for ( int i = 0; i < package.Exports.Length; ++i )
		{
			var export = package.Exports[i];
			if ( export.Outer != (ulong)owner || export.Class != LandscapeComponentClass ) continue;
			ReadLandscapeComponent( i, package, proxy, components, Map );
		}
		return LandscapeTile.Convert( components, 2, 2, 127, position, scale, LandscapeProxy.Resolution, edgesOnly );
	}

	static void ReadLandscapeComponent( int exportIndex, ZenPackage package, LandscapeProxy proxy,
		LandscapeComponent[] components, Func<int, byte[]> map )
	{
		using var r = package.OpenExport( exportIndex );
		int x = 0, y = 0, quads = 0, subsection = 0, side = 0, height = 0;
		LandscapeProxy.Allocation[] allocations = null;
		int[] weights = [];
		foreach ( var slot in UnversionedProperties.ReadHeader( r ) )
		{
			if ( slot.Index > 21 ) break; // Remaining fields describe rendering, grass and collision.
			if ( slot.IsZero ) continue;
			switch ( slot.Index )
			{
				case 0: x = r.ReadInt32(); break;
				case 1: y = r.ReadInt32(); break;
				case 2: quads = r.ReadInt32(); break;
				case 3: subsection = r.ReadInt32(); break;
				case 4: side = r.ReadInt32(); break;
				case 7: SkipIndices( r ); break; // Landscape material instances
				case 9: r.ReadBytes( r.Count( 32 ) ); break; // Material per LOD
				case 10: r.ReadInt32(); break;
				case 11:
				case 13: // Weightmap and heightmap scale/bias, no shared atlas in this cook
					double bias = slot.Index == 11 ? 0.5 / 256 : 0;
					if ( r.ReadDouble() != 1.0 / 256 || r.ReadDouble() != 1.0 / 256 || r.ReadDouble() != bias || r.ReadDouble() != bias )
						throw new NotSupportedException( "Unsupported landscape atlas." );
					break;
				case 12:
					if ( r.ReadSingle() != 0.5f ) throw new NotSupportedException( "Unexpected weightmap subsection offset." );
					break;
				case 14: r.BaseStream.Position += 49; break; // Cached local FBox
				case 15: int count = r.Count( 256 ); r.BaseStream.Position += 8L * count; break;
				case 16: r.ReadInt32(); break; // Collision component
				case 19: height = r.ReadInt32(); break;
				case 20: allocations = LandscapeProxy.Allocations( r, package ); break;
				case 21:
					weights = new int[r.Count( 32 )];
					for ( int j = 0; j < weights.Length; ++j ) weights[j] = r.ReadInt32();
					break;
				default: throw new NotSupportedException( $"Unknown landscape component field {slot.Index}." );
			}
		}
		x -= proxy.X * LandscapeProxy.Span;
		y -= proxy.Y * LandscapeProxy.Span;
		if ( quads != 254 || subsection != 127 || side != 2 || x is not (0 or 254) || y is not (0 or 254) ||
			height <= 0 || allocations == null ) throw new InvalidDataException( "Unsupported landscape component layout." );
		int at = y / quads * 2 + x / quads;
		if ( components[at] != null ) throw new InvalidDataException( "Duplicate landscape component." );
		var paints = new LandscapeComponent.Paint[allocations.Length];
		for ( int i = 0; i < allocations.Length; ++i )
		{
			var a = allocations[i];
			if ( a.Texture >= weights.Length ) throw new InvalidDataException( "Weightmap allocation outside texture list." );
			paints[i] = new( a.Layer, map( weights[a.Texture] ), a.Channel );
		}
		components[at] = new( map( height ), paints );
	}
}
