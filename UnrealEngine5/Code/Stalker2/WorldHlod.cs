using Sandbox;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using UnrealEngine5.Archives;
using UnrealEngine5.Base;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>Low-cost building silhouettes outside the detail window. Each 254 m
/// map packages multiple independent actors. Replacement happens per original
/// 63.5 m source cell, never for the entire map at once.</summary>
internal sealed partial class WorldHlod
{
	const string Prefix = "/worldmap_wp/hlod/";
	const float Span = 4 * WorldCell.BaseSpan;
	internal const int MaxModels = 64, MaxTriangles = 150000, MaxSections = 224, MaxVertices = 260000;
	const int MaxPackages = 16, CacheBytes = 24 * 1024 * 1024;
	const ulong HlodActor = 0x68ca3d11ac3975c0;
	readonly record struct Part( int Mesh, string Material, int Local, int Triangles, int Vertices );
	sealed record Actor( string Name, string Key, GeometryCell Cell, Part[] Parts, int Triangles, int Vertices );
	sealed record Map( string Path, WorldCell Cell, Lazy<Actor[]> Actors );
	readonly Dictionary<string, Map> maps = new( StringComparer.OrdinalIgnoreCase );
	internal int Count => maps.Count;
	internal int Indexed => maps.Values.Count( m => m.Actors.IsValueCreated );
	internal static bool IsProxy( string path ) => path?.StartsWith( Prefix, StringComparison.OrdinalIgnoreCase ) == true;

	internal void Index( string name, IoChunk chunk )
	{
		if ( !name.StartsWith( "HLOD_Architecture_L0_", StringComparison.Ordinal ) ||
			!WorldCell.TryParse( name[5..], chunk, out var cell ) ) return;
		string path = Prefix + name.ToLowerInvariant();
		maps[path] = new( path, cell, new( () => ReadActors( cell ) ) );
	}

	internal void Register( AssetRegistry assets, Catalog catalog )
	{
		foreach ( var path in maps.Keys )
			assets.WorldMesh( path, ( _, key ) => catalog.Cache?.Proxy( path, key ) ?? Load( catalog, path, key ),
				( name, mirror, key ) => catalog.Cache?.LoadModel( name, null, mirror, key, path ), WorldLod.Proxy );
	}

	// A single generated package may back dozens of concurrent model loads.
	// Keep the recent source bytes bounded. Model/texture buffers stay with
	// their normal engine resources, never in the long-lived actor index.
	readonly Dictionary<ulong, Lazy<ZenPackage>> packages = [];
	readonly Queue<IoChunk> recent = [];
	long bytes;

	ZenPackage Open( IoChunk chunk )
	{
		if ( chunk.Length is <= 0 or > CacheBytes ) throw new InvalidDataException( "Invalid architecture map size." );
		Lazy<ZenPackage> package;
		lock ( packages )
		{
			if ( !packages.TryGetValue( chunk.Id.Package, out package ) )
			{
				while ( recent.Count >= MaxPackages || bytes + chunk.Length > CacheBytes )
				{
					var old = recent.Dequeue();
					packages.Remove( old.Id.Package );
					bytes -= old.Length;
				}
				packages.Add( chunk.Id.Package, package = new( () => new ZenPackage( chunk.Read(), 5 ) ) );
				recent.Enqueue( chunk );
				bytes += chunk.Length;
			}
		}
		return package.Value;
	}

	// Actor names encode the original cell independent of the container's
	// coordinates. Multi-cell L1/L2 origins cannot safely replace one sector.
	internal static bool Source( string name, WorldCell map, out GeometryCell cell )
	{
		cell = default;
		const string start = "HLOD_Architecture_L0X";
		if ( !name.StartsWith( start, StringComparison.Ordinal ) ) return false;
		int y = name.IndexOf( 'Y', start.Length );
		if ( y < 0 ) return false;
		int end = name.IndexOf( '_', y + 1 );
		if ( end < 0 ) return false;
		string layer = map.Layer.TrimStart( '_' );
		if ( end <= y + 1 + layer.Length || !name.AsSpan( end - layer.Length, layer.Length ).SequenceEqual( layer ) ||
			!int.TryParse( name.AsSpan( start.Length, y - start.Length ), out int x ) ||
			!int.TryParse( name.AsSpan( y + 1, end - y - 1 - layer.Length ), out int row ) ||
			(uint)(x - 4 * map.X) >= 4 || (uint)(row - 4 * map.Y) >= 4 ) return false;
		cell = new( x, row );
		return true;
	}

	static bool Invalid( Exception e ) => e is IOException or InvalidDataException or NotSupportedException;

	Actor[] ReadActors( WorldCell cell )
	{
		var package = Open( cell.Chunk );
		var parts = new Dictionary<int, List<Part>>();
		var expected = new Dictionary<int, int>();
		for ( int i = 0; i < package.Exports.Length; ++i )
		{
			var component = package.Exports[i];
			if ( component.Class != WorldComponents.Static || component.Outer >= (ulong)package.Exports.Length ) continue;
			int owner = (int)component.Outer;
			if ( package.Exports[owner].Class != HlodActor ) continue;
			expected[owner] = expected.GetValueOrDefault( owner ) + 1;
			try
			{
				using var r = package.OpenExport( i );
				var fields = UnversionedProperties.ReadHeader( r );
				if ( fields.FirstOrDefault( f => !f.IsZero ).Index != 4 ||
					fields.Any( f => !f.IsZero && f.Index is >= 166 and <= 168 ) ) continue;
				int mesh = r.ReadInt32() - 1;
				if ( (uint)mesh >= package.Exports.Length || package.Exports[mesh].Outer != ulong.MaxValue ) continue;
				// Read the section directory only. No vertex, index or external
				// texture payload is decoded until Model.LoadAsync requests it.
				var sections = Exports.ProxySections( package, mesh, out var slots, out var local );
				if ( sections.Length != 1 ) continue;
				var s = sections[0];
				if ( (uint)s.Material >= slots.Length || s.Triangles is <= 0 or > MaxTriangles ||
					s.MaxVertex is < 0 or >= MaxVertices ) continue;
				int embedded = (local?[s.Material] ?? 0) - 1;
				if ( slots[s.Material] == null && ((uint)embedded >= package.Exports.Length ||
					package.Exports[embedded].Class != MaterialReader.InstanceClass) ) continue;
				if ( !parts.TryGetValue( owner, out var list ) ) parts[owner] = list = [];
				list.Add( new( mesh, slots[s.Material], embedded, s.Triangles, s.MaxVertex + 1 ) );
			}
			catch ( Exception e ) when ( Invalid( e ) ) { /* Counted as missing below. */ }
		}
		var actors = new List<Actor>();
		var incomplete = new HashSet<GeometryCell>();
		foreach ( var (owner, count) in expected )
		{
			string name = package.Exports[owner].Name;
			if ( !Source( name, cell, out var source ) ) continue;
			if ( !parts.TryGetValue( owner, out var list ) || list.Count != count || count > MaxSections )
			{
				incomplete.Add( source );
				continue;
			}
			actors.Add( new( name, owner.ToString( "x" ), source, list.ToArray(),
				list.Sum( p => p.Triangles ), list.Sum( p => p.Vertices ) ) );
		}
		// The map uniquely owns these source cells for its data layer. A
		// partial proxy must never suppress a complete building.
		actors.RemoveAll( a => incomplete.Contains( a.Cell ) );
		return actors.ToArray();
	}

	internal static Vector3 Pivot( GeometryCell cell ) => UnrealSpace.Position( new(
		WorldCell.Centre + (cell.X + 0.5f) * WorldCell.BaseSpan,
		WorldCell.Centre + (cell.Y + 0.5f) * WorldCell.BaseSpan, 0 ) );

	internal List<WorldWindow.Batch> Select( Catalog catalog, WorldRequest request, IReadOnlySet<GeometryCell> detailed,
		CancellationToken cancellation, List<WorldWindow.Batch> previews = null, IReadOnlySet<WorldWindow.Source> retained = null )
	{
		var result = new List<WorldWindow.Batch>();
		float outer = Math.Clamp( request.DistantGeometryMetres, 0, 450 ) * 100;
		float inner = request.ProxyStartCm;
		if ( outer <= inner || outer == 0 ) return result;
		var candidates = new List<(Map Map, Actor Actor, float Distance, bool Preview)>();
		foreach ( var map in maps.Values )
		{
			var cell = map.Cell;
			if ( cell.Layer.Length != 0 && cell.Layer != request.Layer ||
				WorldCell.DistanceSquared( request.CentreCm, cell.X, cell.Y, Span ) > outer * outer ) continue;
			cancellation.ThrowIfCancellationRequested();
			Actor[] actors;
			try { actors = map.Actors.Value; }
			catch ( Exception e ) when ( Invalid( e ) ) { continue; }
			foreach ( var actor in actors )
			{
				float distance = actor.Cell.DistanceSquared( request.CentreCm );
				if ( distance > outer * outer ) continue;
				bool preview = distance <= inner * inner || detailed.Contains( actor.Cell );
				if ( preview && (previews == null || !detailed.Contains( actor.Cell ) || distance < 2500 * 2500) ) continue;
				// Prefer an existing skyline sector over an equally distant newcomer when
				// the proxy budget is full. Keep the real near and far limits above.
				if ( !preview && retained?.Contains( new( actor.Cell, cell.Layer ) ) == true )
				{
					float adjusted = Math.Max( 0, MathF.Sqrt( distance ) - request.RetainVisualCm );
					distance = adjusted * adjusted;
				}
				candidates.Add( (map, actor, distance, preview) );
			}
		}
		int triangles = MaxTriangles, sections = MaxSections, vertices = MaxVertices;
		// Several actors can stand in for one source cell. Never retire
		// its detailed models for only the fraction that fits the budget.
		// Give permanent skyline proxies the budget first. Spare capacity
		// can cover cold sectors while their individual models are loading.
		foreach ( var group in candidates.OrderBy( x => x.Preview ).ThenBy( x => x.Distance ).ThenBy( x => x.Map.Path, StringComparer.Ordinal )
			.ThenBy( x => x.Actor.Name, StringComparer.Ordinal ).GroupBy( x => (x.Actor.Cell, x.Map.Cell.Layer) ) )
		{
			int remaining = MaxModels - result.Count - (previews?.Count ?? 0);
			if ( remaining == 0 ) break;
			if ( group.First().Preview && previews.Count + group.Count() > 12 ) continue;
			if ( group.Count() > remaining || group.Sum( x => x.Actor.Triangles ) > triangles ||
				group.Sum( x => x.Actor.Parts.Length ) > sections || group.Sum( x => x.Actor.Vertices ) > vertices ||
				group.Any( x => x.Actor.Parts.Any( p => p.Local < 0 && catalog.MaterialId( p.Material ) == 0 ) ) ) continue;
			foreach ( var (map, actor, _, preview) in group )
			{
				triangles -= actor.Triangles;
				vertices -= actor.Vertices;
				sections -= actor.Parts.Length;
				var placement = new MeshPlacement( actor.Name, map.Path, new Transform( Pivot( actor.Cell ) ),
					Collision: false, Materials: actor.Key );
				(preview ? previews : result).Add( new( map.Path, false, false, [placement], actor.Cell ) { ArchitectureLayer = map.Cell.Layer } );
			}
		}
		return result;
	}
}
