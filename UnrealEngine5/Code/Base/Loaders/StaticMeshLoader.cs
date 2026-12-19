using Sandbox;
using Sandbox.Mounting;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Base;

internal sealed record StaticMeshAsset( StaticMeshLod[] Lods, string[] Materials )
{
	public StaticMeshLod[] Lods { get; internal set; } = Lods;
	public bool WireCoverage { get; internal set; }
	public int OmittedLevel { get; internal set; } = -1;
	public string[] SubstitutedSlots { get; internal set; }
	// Some generated maps embed the flattened color and material in the level
	// itself. These private objects have no standalone catalog entry.
	public Dictionary<int, (UnrealMaterial Data, CookedTexture Color)> Embedded { get; init; }
	public StaticMeshLod Lod => Lods[0];

	internal long BufferBytes()
	{
		// Vertex has two float3s, three float4s and a Color32. Section has
		// five ints and two padded flags. WorldMeshCacheAudit checks the strides.
		const int vertex = 18 * sizeof( float ) + sizeof( uint ), section = 6 * sizeof( int );
		long total = 0;
		foreach ( var lod in Lods )
			total += lod.Vertices.LongLength * vertex + lod.Indices.LongLength * sizeof( int ) + lod.Sections.LongLength * section;
		return total;
	}
}

internal sealed class StaticMeshLoader( Func<bool, string, StaticMeshAsset> read, bool mirrored = false, bool world = false,
	string slots = null, WorldLod tier = WorldLod.Near, Func<StaticMeshLod.Geometry> collision = null ) : ResourceLoader<GameMount>
{
	const int MaxLevels = 8;
	const float ReferenceFocalPixels = 1080;
	sealed class RenderInfo( StaticMeshAsset source, bool castsShadows )
	{
		public volatile StaticMeshAsset Source = source;
		public readonly bool CastsShadows = castsShadows;
	}
	static readonly ConditionalWeakTable<Model, RenderInfo> renderInfo = new();
	// A mounted resource may stay cached after its cell leaves. Bound the
	// optional CPU copies independently of model and active cluster lifetimes.
	const long MergeBudget = 32 * 1024 * 1024;
	static readonly Queue<(WeakReference<RenderInfo> Info, long Bytes)> mergeHistory = new();
	static long mergeBytes;
	static readonly HashSet<string> reportedTruncations = new( StringComparer.OrdinalIgnoreCase );
	internal const string MirrorName = "mirrored.vmdl";
	static readonly (WorldLod Tier, string Stem, string Mirrored)[] children =
	[
		(WorldLod.Near, "world", "world_mirrored"),
		(WorldLod.Native, "world_native", "world_mirrored_native"),
		(WorldLod.Mid, "world_mid", "world_mirrored_mid"),
		(WorldLod.Far, "world_far", "world_mirrored_far"),
		(WorldLod.Proxy, "world_proxy", "world_mirrored_proxy"),
		(WorldLod.Collision, "world_collision", "world_mirrored_collision")
	];

	internal static string WorldSuffix( bool mirror, string overrides = null, WorldLod tier = WorldLod.Near )
	{
		foreach ( var child in children )
			if ( child.Tier == tier )
				return "/" + (mirror ? child.Mirrored : child.Stem) + (overrides == null ? "" : "-" + overrides) + ".vmdl";
		throw new ArgumentOutOfRangeException( nameof( tier ) );
	}

	internal static bool TryWorldChild( string name, out bool mirror, out string overrides, out WorldLod tier )
	{
		mirror = false;
		overrides = null;
		tier = WorldLod.Near;
		// Each of up to 64 package IDs contributes one hyphen and at most 16 hex digits.
		const int maxKey = 64 * 17 - 1;
		if ( name.Length > "world_mirrored_collision-.vmdl".Length + maxKey ||
			!name.EndsWith( ".vmdl", StringComparison.OrdinalIgnoreCase ) ) return false;
		string stem = name[..^5];
		int split = stem.IndexOf( '-' );
		if ( split >= 0 )
		{
			overrides = stem[(split + 1)..];
			if ( overrides.Length is 0 or > maxKey || overrides.Contains( '/' ) || overrides.Contains( '\\' ) ) return false;
			stem = stem[..split];
		}
		foreach ( var child in children )
		{
			mirror = stem.Equals( child.Mirrored, StringComparison.OrdinalIgnoreCase );
			if ( !mirror && !stem.Equals( child.Stem, StringComparison.OrdinalIgnoreCase ) ) continue;
			tier = child.Tier;
			return true;
		}
		return false;
	}

	protected override ResourceLoader ResolveChild( string name, out ResourceType type )
	{
		type = ResourceType.Model;
		if ( mirrored || world ) return null;
		if ( name.Equals( MirrorName, StringComparison.OrdinalIgnoreCase ) )
			return new StaticMeshLoader( read, true ) { Flags = ResourceFlags.DeveloperOnly };
		return WorldChild( name );
	}

	internal ResourceLoader WorldChild( string name )
	{
		if ( !TryWorldChild( name, out bool flip, out var overrides, out var childTier ) ) return null;
		// Generated HLODs and procedural cables are visual-only resources.
		// A real collision child must never fall back to the visual mesh reader.
		if ( childTier == WorldLod.Collision )
			return collision == null ? null : new CollisionMeshLoader( collision, flip ) { Flags = ResourceFlags.DeveloperOnly };
		return new StaticMeshLoader( read, flip, true, overrides, childTier ) { Flags = ResourceFlags.DeveloperOnly, Compiled = Compiled, CompiledTier = CompiledTier };
	}

	internal WorldLod CompiledTier { get; init; } = WorldLod.Native;
	internal Func<string, bool, string, Model> Compiled { get; init; }

	protected override object Load()
	{
		if ( world && tier == CompiledTier && Compiled?.Invoke( Path, mirrored, slots ) is { } cached ) return cached;
		var asset = read( world, slots );
		if ( asset.Lod.UnreadLevels > 0 )
		{
			bool first;
			lock ( reportedTruncations ) first = reportedTruncations.Add( Path );
			if ( first ) Log.Warning( $"{Path} has {asset.Lod.UnreadLevels} unread levels of {asset.Lod.SourceLevels} cooked LODs. " +
				$"{StaticMeshLod.TruncatedChains} partial mesh reads so far." );
		}
		var builder = Model.Builder.WithName( Path );
		var levels = Levels( asset, tier );
		// Borealis searches all eight switches before clamping to the final
		// mesh. Overwrite ModelBuilder's positive defaults in unused slots.
		for ( int i = 1; i < MaxLevels; ++i )
			builder.WithLodDistance( i, NativeSwitch( levels, i ) );
		StaticMeshAsset mergeSource = null;
		bool castsShadows = false;
		int level = 0;
		foreach ( var entry in levels )
		{
			var lod = asset.Lods[entry.Source];
			if ( mirrored ) lod = lod.Mirrored();
			if ( entry.Collision )
			{
				var indices = CollisionIndices( lod );
				if ( indices.Length > 0 )
					builder.AddCollisionMesh( Array.ConvertAll( lod.Vertices, v => v.Position ), indices );
			}
			if ( !entry.Render ) continue;
			foreach ( var section in lod.Sections )
				castsShadows |= section.Triangles > 0 && section.CastShadow;
			AddLevel( builder, asset, lod, level++, entry.Source );
			if ( world && levels.Count == 1 ) mergeSource = MergeSource( asset, lod, tier, Path );
		}
		var model = builder.Create();
		if ( world && (mergeSource != null || !castsShadows) && model is { IsValid: true, IsError: false } )
			Remember( model, mergeSource, castsShadows );
		return model;
	}

	internal static void Remember( Model model, StaticMeshAsset source, bool castsShadows )
	{
		var info = new RenderInfo( source, castsShadows );
		renderInfo.AddOrUpdate( model, info );
		if ( source == null ) return;
		long size = source.BufferBytes();
		lock ( mergeHistory )
		{
			mergeHistory.Enqueue( (new( info ), size) );
			mergeBytes += size;
			while ( mergeHistory.Count > 2048 || mergeBytes > MergeBudget )
			{
				var old = mergeHistory.Dequeue();
				mergeBytes -= old.Bytes;
				if ( old.Info.TryGetTarget( out var target ) ) target.Source = null;
			}
		}
	}

	// Keep only the emitted geometry, already mirrored. Other tiers and the
	// original chain can be evicted. Missing inputs simply skip consolidation.
	internal static StaticMeshAsset MergeSource( StaticMeshAsset asset, StaticMeshLod emitted, WorldLod tier, string path )
	{
		if ( tier is not (WorldLod.Mid or WorldLod.Far) || !path.Contains( "/architecture/", StringComparison.OrdinalIgnoreCase ) ||
			asset.WireCoverage || asset.Embedded != null || asset.SubstitutedSlots != null || asset.Lod.UnreadLevels != 0 ||
			emitted.Vertices.Length > 2048 || emitted.Indices.Length > 3 * 1024 ||
			emitted.Sections is not [{ Triangles: > 0 and <= 1024 }] ) return null;
		return new( [emitted], asset.Materials );
	}

	internal static bool TryGetMergeSource( Model model, out StaticMeshAsset asset )
	{
		asset = model != null && renderInfo.TryGetValue( model, out var info ) ? info.Source : null;
		return asset != null;
	}

	// One render object has a single shadow flag. A mixed model must
	// retain its casters until the renderer can split it by section.
	internal static bool CastsShadows( Model model ) =>
		!renderInfo.TryGetValue( model, out var info ) || info.CastsShadows;

	internal readonly record struct Level( int Source, float Distance, bool Render, bool Collision );

	// Native LOD compares 50 / projected pixels for a unit-wide sphere.
	// At the reference projection its width is focal pixels / distance in inches.
	internal static float NativeSwitch( IReadOnlyList<Level> levels, int level ) =>
		level < levels.Count && levels[level].Render ? levels[level].Distance * 50f / ReferenceFocalPixels : 0;

	internal static List<Level> Levels( StaticMeshAsset asset, WorldLod tier )
	{
		// Collision-only children never enter material resolution or create render buffers.
		if ( tier == WorldLod.Collision ) return [new( 0, 0, false, true )];
		var levels = new List<Level>( Math.Min( asset.Lods.Length, MaxLevels ) ) { new( 0, 0, true, tier == WorldLod.Near ) };
		if ( tier == WorldLod.Proxy || asset.Lods.Length == 1 ) return levels;
		var bounds = new BBox( asset.Lod.Vertices[0].Position, asset.Lod.Vertices[0].Position );
		foreach ( var v in asset.Lod.Vertices ) bounds = bounds.AddPoint( v.Position );
		int skip = tier == WorldLod.Mid ? 1 : tier == WorldLod.Far ? 2 : 0;
		bool reduced = skip != 0;
		int triangles = reduced ? Triangles( asset.Lod ) : 0;
		float distance = 0;
		for ( int i = 1; i < asset.Lods.Length && levels.Count < MaxLevels; i++ )
		{
			var lod = asset.Lods[i];
			if ( i == asset.OmittedLevel || SameRenderData( asset.Lods[i - 1], lod ) ) continue;
			// Work out switch distances in inches before removing any leading levels.
			// A tier transition must not advance the next authored switch.
			distance = SwitchDistance( bounds.Size.Length, lod, i, distance );
			if ( reduced )
			{
				int count = Triangles( lod );
				if ( count == 0 || count >= triangles ) continue;
				triangles = count;
				if ( skip > 0 )
				{
					levels[0] = new( i, 0, true, false );
					skip--;
					continue;
				}
			}
			levels.Add( new( i, distance, true, false ) );
		}
		return levels;

		static int Triangles( StaticMeshLod lod )
		{
			int count = 0;
			foreach ( var part in lod.Sections ) count += part.Triangles;
			return count;
		}
	}

	internal static int[] CollisionIndices( StaticMeshLod lod ) => CollisionIndices( lod.Indices, lod.Sections );

	internal static int[] CollisionIndices( int[] source, StaticMeshLod.Section[] sections )
	{
		int length = 0;
		foreach ( var section in sections )
			if ( section.Collision ) length += section.Triangles * 3;
		var result = new int[length];
		int start = 0;
		foreach ( var section in sections )
		{
			if ( !section.Collision || section.Triangles == 0 ) continue;
			var indices = source.AsSpan( section.FirstIndex, section.Triangles * 3 );
			indices.CopyTo( result.AsSpan( start ) );
			start += indices.Length;
		}
		return result;
	}

	// Equal (even increasing) triangle counts can be valid baked foliage
	// transitions with a different mask, atlas, vertex paint or section list.
	internal static bool SameRenderData( StaticMeshLod a, StaticMeshLod b )
	{
		if ( a.Vertices.Length != b.Vertices.Length || !a.Indices.AsSpan().SequenceEqual( b.Indices ) ||
			!a.Sections.AsSpan().SequenceEqual( b.Sections ) ) return false;
		for ( int i = 0; i < a.Vertices.Length; i++ )
			if ( !EqualityComparer<Vertex>.Default.Equals( a.Vertices[i], b.Vertices[i] ) ) return false;
		return true;
	}

	// Keep distances in inches through tier selection. Defer a switch when the cook's
	// MaxDeviation would exceed two pixels at the reference projection.
	internal static float SwitchDistance( float diameter, StaticMeshLod lod, int level, float previous )
	{
		float fallback = Math.Clamp( diameter * 3, 240, 2200 ) * (1 << (level - 1));
		float target = lod.CoverageResolution > 0 ? diameter * ReferenceFocalPixels / lod.CoverageResolution :
			Math.Max( fallback, Math.Min( fallback * 3, lod.DeviationInches * ReferenceFocalPixels * 0.5f ) );
		return Math.Max( target, previous * 1.1f );
	}

	void AddLevel( ModelBuilder builder, StaticMeshAsset asset, StaticMeshLod lod, int level, int source )
	{
		foreach ( var section in lod.Sections )
		{
			if ( section.Triangles == 0 ) continue;
			var material = asset.Embedded != null && asset.Embedded.TryGetValue( section.Material, out var local )
				? MaterialLoader.Create( Host, $"{Path}/local-{section.Material}.vmat", local.Data, world, false, local.Color, tier: tier )
				: Host.SectionMaterial( asset.Materials, section.Material, world, Path, source, asset.WireCoverage, asset.SubstitutedSlots, tier: tier );

			AddSection( builder, lod, section, material, level, asset.WireCoverage );
		}
	}

	internal static void AddSection( ModelBuilder builder, StaticMeshLod lod, StaticMeshLod.Section section, Material material, int level, bool wire )
	{
		var vertices = lod.Vertices.AsSpan( section.MinVertex, section.MaxVertex - section.MinVertex + 1 );
		var indices = lod.Indices.AsSpan( section.FirstIndex, section.Triangles * 3 ).ToArray();
		for ( int i = 0; i < indices.Length; ++i ) indices[i] -= section.MinVertex;

		var mesh = new Mesh( material );
		mesh.CreateVertexBuffer<Vertex>( vertices.Length, vertices );
		mesh.CreateIndexBuffer( indices.Length, indices );
		var bounds = BBox.FromPositionAndSize( vertices[0].Position, 0 );
		foreach ( var vertex in vertices ) bounds = bounds.AddPoint( vertex.Position );
		// Allow for the surface shader's bounded wire displacement. Keep
		// exact, unexpanded source vertices in the collision mesh.
		mesh.Bounds = wire ? bounds.Grow( 4 ) : bounds;
		builder.AddMesh( mesh, level );
	}
}

// Geometry comes from a fresh, privately owned decode. Neither the visual
// cache nor a material override is needed to create a physics model.
internal sealed class CollisionMeshLoader( Func<StaticMeshLod.Geometry> read, bool mirrored ) : ResourceLoader<GameMount>
{
	internal (Vector3[] Positions, int[] Indices) ReadCollision()
	{
		var geometry = read();
		var indices = StaticMeshLoader.CollisionIndices( geometry.Indices, geometry.Sections );
		if ( mirrored )
		{
			geometry = geometry with { Positions = geometry.Positions.AsSpan().ToArray() };
			for ( int i = 0; i < geometry.Positions.Length; ++i ) geometry.Positions[i].x *= -1;
			StaticMeshLod.FlipWinding( indices );
		}
		return (geometry.Positions, indices);
	}

	protected override object Load()
	{
		var (positions, indices) = ReadCollision();
		var builder = Model.Builder.WithName( Path );
		if ( indices.Length > 0 ) builder.AddCollisionMesh( positions, indices );
		return builder.Create();
	}
}
