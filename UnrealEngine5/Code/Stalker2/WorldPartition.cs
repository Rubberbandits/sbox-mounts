using System;
using System.Collections.Generic;
using System.IO;
using UnrealEngine5.Archives;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

internal enum WorldGrid { Architecture, Props, TreesEnv, MainGrid, BakedFoliageGridNonDistantTrees, BakedFoliageGrid }

/// <summary>The streaming grids use signed cell coordinates around the centre of the landscape.</summary>
internal readonly record struct WorldCell( WorldGrid Grid, int Level, int X, int Y, string Layer, IoChunk Chunk )
{
	internal const float Centre = 406400;
	internal const float BaseSpan = 6350;
	internal float Span => (Grid switch
	{
		WorldGrid.TreesEnv => 12700,
		WorldGrid.BakedFoliageGrid or WorldGrid.BakedFoliageGridNonDistantTrees => 25400,
		_ => BaseSpan
	}) * (1 << Level);

	public bool Baked => Grid is WorldGrid.BakedFoliageGrid or WorldGrid.BakedFoliageGridNonDistantTrees;

	public static bool TryParse( string name, IoChunk chunk, out WorldCell cell )
	{
		cell = default;
		int l = name.IndexOf( "_L", StringComparison.Ordinal );
		if ( l < 1 || !Enum.TryParse<WorldGrid>( name[..l], out var grid ) || grid.ToString() != name[..l] ) return false;
		int x = name.IndexOf( "_X", l + 2 );
		if ( x < 0 ) return false;
		int y = name.IndexOf( 'Y', x + 2 );
		if ( y < 0 ) return false;
		int end = name.IndexOf( '_', y + 1 );
		string layer = end == -1 ? "" : name[end..];
		if ( layer.Length > 0 && !layer.StartsWith( "_DL", StringComparison.Ordinal ) ) return false;
		if ( !int.TryParse( name[(l + 2)..x], out int level ) || level is < 0 or > 9 ||
			!int.TryParse( name[(x + 2)..y], out int cx ) || cx is < -128 or > 128 ||
			!int.TryParse( name[(y + 1)..(end < 0 ? name.Length : end)], out int cy ) || cy is < -128 or > 128 ) return false;
		cell = new( grid, level, cx, cy, layer, chunk );
		return true;
	}

	public float DistanceSquared( Vector3 cm ) => DistanceSquared( cm, X, Y, Span );

	internal static float DistanceSquared( Vector3 cm, int x, int y, float span )
	{
		float dx = Math.Max( 0, MathF.Abs( cm.x - Centre - (x + 0.5f) * span ) - span * 0.5f );
		float dy = Math.Max( 0, MathF.Abs( cm.y - Centre - (y + 0.5f) * span ) - span * 0.5f );
		return dx * dx + dy * dy;
	}
}

internal sealed class WorldPartition
{
	public readonly List<WorldCell> Cells = [];
	internal WorldHlod Architecture { get; } = new();
	internal WorldTemplates Templates;
	public IoChunk? Persistent;
	public const string WorldName = "/_Stalker2_WorldMap/WorldMap_WP";
	public const string Generated = "/WorldMap_WP/_Generated_/";

	public void Index( string path, IoChunk chunk )
	{
		if ( path.EndsWith( WorldName, StringComparison.OrdinalIgnoreCase ) ) Persistent = chunk;
		else if ( WorldCell.TryParse( path[(path.LastIndexOf( '/' ) + 1)..], chunk, out var cell ) )
			Cells.Add( cell );
		else Architecture.Index( Path.GetFileName( path ), chunk );
	}

	public WorldContent Read( WorldCell cell, Func<string, bool> isMesh, Func<string, ulong> materialId = null )
	{
		var p = new ZenPackage( cell.Chunk.Read(), 5 );
		return cell.Baked ? WorldComponents.Baked( p, isMesh ) : new WorldComponents( p, isMesh, materialId, Templates, cell ).Read();
	}

	public WorldEnvironment Environment()
	{
		if ( Persistent is not { } chunk ) return default;
		return WorldComponents.Weather( new ZenPackage( chunk.Read(), 5 ) );
	}
}

internal readonly record struct WorldEnvironment( bool Sun, bool Sky, bool Atmosphere, float FogDensity );
internal sealed class WorldContent
{
	public UnrealScene Scene { get; } = new();
	public List<WorldPrefabRoot> Prefabs { get; } = [];
	public List<PrefabPiece> PrefabPieces { get; } = [];
	public List<MeshPlacement> Cables { get; } = [];
	public List<WorldSound> Sounds { get; } = [];
	public List<WorldDecal> Decals { get; } = [];
	public FoliageBatch Foliage;
	public int Components, Unsupported, Instances, DeferredHlod;
	// A resolved archetype chain may deliberately leave a mesh slot empty.
	public int Unplaced, Inherited, Suppressed, Unassigned;
}
