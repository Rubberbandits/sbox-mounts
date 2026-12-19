using Sandbox;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnrealEngine5.Archives;
using UnrealEngine5.Base;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>Terrain-grid RoadGen actors. Only placements, curves and sparse height corrections survive decoding.</summary>
internal sealed class RoadTile
{
	const ulong Actor = 0x4b8108e31fa3018a, Static = 0x57defc7857c66b65, SceneRoot = 0x6173746e69679569;
	internal const int Last = LandscapeProxy.Resolution - 1;
	internal const float Span = LandscapeProxy.SpanCm * UnrealSpace.InchesPerCm;
	public readonly List<MeshPlacement> Pieces = [];
	public readonly Dictionary<int, ushort> Cuts = new();
	public int Skipped;
	public string FirstError;

	public static bool Coordinates( string name, out int x, out int y )
	{
		x = y = 0;
		const string prefix = "Terrain_L0_X";
		if ( !name.StartsWith( prefix, StringComparison.Ordinal ) ) return false;
		int split = name.IndexOf( 'Y', prefix.Length );
		if ( split < 0 || !int.TryParse( name[prefix.Length..split], out int cx ) ||
			!int.TryParse( name[(split + 1)..], out int cy ) || cx is < -8 or > 7 || cy is < -8 or > 7 ) return false;
		(x, y) = (cx + 8, cy + 8);
		return true;
	}

	public static bool IsRoad( string path ) => path.StartsWith( "/Game/HoudiniEngine/RoadGenMesh/", StringComparison.OrdinalIgnoreCase );
	public static bool Decal( string path ) => path.Contains( "/SM_Road_Decal_", StringComparison.OrdinalIgnoreCase );

	// A RoadGen pivot is usually zero with the whole map baked into the vertices.
	// Use the same local origin for every LOD, spline and collision position.
	internal static Vector3 Pivot( StaticMeshLod lod )
	{
		var box = new BBox( lod.Vertices[0].Position, lod.Vertices[0].Position );
		foreach ( var v in lod.Vertices ) box = box.AddPoint( v.Position );
		return box.Center;
	}

	internal static void Recenter( StaticMeshAsset asset )
	{
		var origin = Pivot( asset.Lod );
		foreach ( var lod in asset.Lods )
			for ( int i = 0; i < lod.Vertices.Length; ++i ) lod.Vertices[i].Position -= origin;
	}

	internal static void Recenter( Vector3[] positions )
	{
		var box = new BBox( positions[0], positions[0] );
		foreach ( var point in positions ) box = box.AddPoint( point );
		var origin = box.Center;
		for ( int i = 0; i < positions.Length; ++i ) positions[i] -= origin;
	}

	public static RoadTile Read( Catalog catalog, IoChunk chunk, int x, int y )
	{
		var result = new RoadTile();
		ZenPackage p;
		try { p = new ZenPackage( chunk.Read(), 5 ); }
		catch ( Exception e ) when ( e is IOException or InvalidDataException or NotSupportedException )
		{
			result.FirstError = $"Road tile {x},{y}: {e.Message}";
			result.Skipped = 1;
			return result;
		}
		for ( int i = 0; i < p.Exports.Length; ++i )
		{
			var actor = p.Exports[i];
			if ( actor.Class != Actor ) continue;
			try
			{
				using var r = p.OpenExport( i );
				var fields = UnversionedProperties.ReadHeader( r );
				if ( fields.Count == 0 || fields[0].Index != 0 || fields[0].IsZero ) throw new InvalidDataException( "Missing road component." );
				int id = r.ReadInt32() - 1;
				if ( (uint)id >= p.Exports.Length || p.Exports[id].Class != Static || p.Exports[id].Outer != (ulong)i )
					throw new InvalidDataException( "Invalid RoadGen actor binding." );
				result.Component( catalog, p, id, x, y );
			}
			catch ( Exception e ) when ( e is IOException or InvalidDataException or NotSupportedException )
			{
				result.FirstError ??= $"{actor.Name}: {e.Message}";
				result.Skipped++;
			}
		}
		return result;
	}

	void Component( Catalog catalog, ZenPackage p, int index, int x, int y )
	{
		using var r = p.OpenExport( index );
		var fields = UnversionedProperties.ReadHeader( r );
		bool Has( int n ) => fields.Any( f => f.Index == n && !f.IsZero );
		if ( !Has( 4 ) || fields.Any( f => !f.IsZero && f.Index < 4 ) ) throw new InvalidDataException( "Missing RoadGen mesh." );
		string path = p.ImportedPath( r.ReadInt32() );
		if ( !catalog.IsMesh( path ) || !IsRoad( path ) ) throw new InvalidDataException( "Road mesh import unavailable." );
		if ( fields.Any( f => !f.IsZero && f.Index is > 4 and < 43 and not 22 ) )
			throw new InvalidDataException( "Unknown road component fields." );
		if ( Has( 22 ) ) r.ReadByte();
		string slots = null;
		if ( Has( 43 ) )
		{
			var ids = new ulong[r.Count( 64 )];
			for ( int i = 0; i < ids.Length; ++i ) ids[i] = catalog.MaterialId( p.ImportedPath( r.ReadInt32() ) );
			slots = Catalog.MaterialKey( ids );
		}

		var pose = Transform.Zero;
		if ( Has( 166 ) || Has( 167 ) || Has( 168 ) )
		{
			// The variable BodyInstance precedes the transform. In this cook its tail
			// is followed by optional tag arrays, mobility and the cooked SMC trailer.
			int bytes = 24 * fields.Count( f => !f.IsZero && f.Index is >= 166 and <= 168 );
			long start = r.BaseStream.Length - 20 - (Has( 202 ) ? 1 : 0) - (Has( 191 ) ? 12 : 0) - (Has( 192 ) ? 8 : 0) - bytes;
			if ( start < r.BaseStream.Position || fields.Any( f => !f.IsZero && f.Index > 168 && f.Index is not (191 or 192 or 202) ) )
				throw new InvalidDataException( "Unknown RoadGen placement." );
			r.BaseStream.Position = start;
			pose = WorldTransform.Relative( Has( 166 ) ? WorldTransform.Vector( r ) : Vector3.Zero,
				Has( 167 ) ? WorldTransform.Rotator( r ) : Vector3.Zero, Has( 168 ) ? WorldTransform.Vector( r ) : Vector3.One );
			if ( Has( 162 ) )
			{
				r.BaseStream.Position = start - 4;
				int parent = r.ReadInt32() - 1;
				if ( (uint)parent >= p.Exports.Length || p.Exports[parent].Class != SceneRoot )
					throw new InvalidDataException( "Invalid RoadGen parent." );
				using var root = p.OpenExport( parent );
				var pf = UnversionedProperties.ReadHeader( root );
				if ( pf.Count != 1 || pf[0].Index != 5 || pf[0].IsZero ) throw new InvalidDataException( "Unknown RoadGen root." );
				pose.Position += UnrealSpace.Position( WorldTransform.Vector( root ) );
			}
		}
		var lod = catalog.SurfaceBuffers( catalog.Assets[path].Chunk );
		var origin = Pivot( lod );
		bool decal = Decal( path );
		bool dirt = path.Contains( "/SM_DirtyRoad_", StringComparison.OrdinalIgnoreCase );
		var placement = pose.ToWorld( new Transform( origin ) );
		Vector3[][] curves = null;
		if ( !decal )
		{
			curves = RoadCurves.Extract( lod, dirt, origin );
			Carve( lod, pose, x, y );
		}
		Pieces.Add( new( Path.GetFileName( path ), path, placement, !decal, false, slots, curves ) );
	}

	// Rasterize each source triangle into the terrain sample grid. Reserve a
	// small clearance for the road at each touched texel. Never raise terrain,
	// excavate under elevated bridges or change the visibility/paint map.
	internal void Carve( StaticMeshLod lod, Transform pose, int x, int y )
	{
		Vector3 Sample( int i )
		{
			Vector3 p = pose.PointToWorld( lod.Vertices[lod.Indices[i]].Position );
			return new( (p.x / Span - x) * Last, (p.y / Span + y + 1) * Last, p.z / UnrealSpace.InchesPerCm );
		}
		void Lower( int col, int row, float zCm )
		{
			if ( (uint)col > Last || (uint)row > Last ) return;
			int key = row * (Last + 1) + col;
			int z = (int)MathF.Floor( (zCm - 3) * 128 / 100 ) + 32768;
			if ( (uint)z <= 65535 && (!Cuts.TryGetValue( key, out var old ) || z < old) ) Cuts[key] = (ushort)z;
		}

		// All four neighbours contribute to a bilinear height at a road vertex.
		// Keep the shoulder from pushing through the edge of a narrow triangle.
		for ( int i = 0; i < lod.Indices.Length; i++ )
		{
			var vertex = Sample( i );
			int left = (int)MathF.Floor( vertex.x ), bottom = (int)MathF.Floor( vertex.y );
			Lower( left, bottom, vertex.z );
			Lower( left + 1, bottom, vertex.z );
			Lower( left, bottom + 1, vertex.z );
			Lower( left + 1, bottom + 1, vertex.z );
		}
		for ( int i = 0; i < lod.Indices.Length; i += 3 )
		{
			var a = Sample( i );
			var b = Sample( i + 1 );
			var c = Sample( i + 2 );
			var e = b - a;
			var f = c - a;
			float area = e.x * f.y - e.y * f.x;
			if ( MathF.Abs( area ) < 0.0001f ) continue;
			int left = (int)MathF.Floor( MathF.Min( a.x, MathF.Min( b.x, c.x ) ) );
			int right = (int)MathF.Ceiling( MathF.Max( a.x, MathF.Max( b.x, c.x ) ) );
			int bottom = (int)MathF.Floor( MathF.Min( a.y, MathF.Min( b.y, c.y ) ) );
			int top = (int)MathF.Ceiling( MathF.Max( a.y, MathF.Max( b.y, c.y ) ) );
			for ( int row = Math.Max( bottom, 0 ); row <= Math.Min( top, Last ); ++row )
				for ( int col = Math.Max( left, 0 ); col <= Math.Min( right, Last ); ++col )
				{
					float u = ((col - a.x) * f.y - (row - a.y) * f.x) / area;
					float v = (e.x * (row - a.y) - e.y * (col - a.x)) / area;
					// Include the nearest corner of cells cut by an edge, even on
					// thin strips where no sample centre lies inside the triangle.
					float s = Math.Max( 0, 1 - u - v );
					u = Math.Max( 0, u );
					v = Math.Max( 0, v );
					var near = a + (e * u + f * v) / (s + u + v);
					if ( (near.x - col) * (near.x - col) + (near.y - row) * (near.y - row) > 0.8f ) continue;
					Lower( col, row, near.z );
				}
		}
	}

	public void Apply( LandscapeTile tile, int dx, int dy, Dictionary<int, ushort> sourceBorder )
	{
		foreach ( var (at, value) in Cuts )
		{
			int x = at % (Last + 1) + dx * Last, y = at / (Last + 1) - dy * Last;
			if ( (uint)x > Last || (uint)y > Last ) continue;
			int index = x + y * (Last + 1);
			ushort source = tile.Heights[index];
			if ( x is 0 or Last || y is 0 or Last )
			{
				if ( !sourceBorder.TryAdd( index, source ) ) source = sourceBorder[index];
			}
			// A hard cutoff at 50 cm leaves a step of almost 20 inches when
			// adjacent samples request 64 and 65 units. Taper back to zero at
			// one metre and leave underground and raised spans untouched.
			const int limit = 64;
			int delta = source - value;
			int cut = Math.Min( delta, 2 * limit - delta );
			if ( cut > 0 ) tile.Heights[index] = Math.Min( tile.Heights[index], (ushort)(source - cut) );
		}
	}
}

