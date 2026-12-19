using Sandbox;
using System;
using System.Collections.Generic;
using System.IO;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>A quantized transform range shared by one species in one baked subcell.</summary>
internal readonly record struct FoliageRange( Vector3 MinAngles, Vector3 MaxAngles, Vector3 MinScale, Vector3 MaxScale,
	Vector3 MinPosition, Vector3 MaxPosition, int ScaleMode, bool ShortHeight )
{
	public int Stride => 10 + ScaleMode - (ShortHeight ? 1 : 0);

	public static FoliageRange Read( BinaryReader r, Vector3 origin )
	{
		var fields = UnversionedProperties.ReadHeader( r );
		if ( fields.Count != 8 || fields[0].Index != 0 || fields[7].Index != 7 )
			throw new InvalidDataException( "Unknown baked transform range." );
		Vector3 Read3( int field ) => fields[field].IsZero ? Vector3.Zero : new( r.ReadSingle(), r.ReadSingle(), r.ReadSingle() );
		var angles = Read3( 0 );
		var maxAngles = Read3( 1 );
		var scale = Read3( 2 );
		var maxScale = Read3( 3 );
		var min = Read3( 4 );
		var max = Read3( 5 );
		int mode = fields[6].IsZero ? 0 : r.ReadByte();
		int small = fields[7].IsZero ? 0 : r.ReadByte();
		static bool Valid( Vector3 a, Vector3 b, float limit ) => a.Length < limit && b.Length < limit && a.x <= b.x && a.y <= b.y && a.z <= b.z;
		if ( mode > 2 || small > 1 || !Valid( angles, maxAngles, 100000 ) || !Valid( scale, maxScale, 5000 ) || !Valid( min, max, 100000 ) )
			throw new InvalidDataException( "Invalid baked transform range." );
		return new( angles, maxAngles, scale, maxScale, origin + min, origin + max, mode, small == 1 );
	}

	Vector2 Horizontal( ReadOnlySpan<byte> p ) => new(
		MinPosition.x + (MaxPosition.x - MinPosition.x) * (BitConverter.ToUInt16( p ) / 65535f),
		MinPosition.y + (MaxPosition.y - MinPosition.y) * (BitConverter.ToUInt16( p[2..] ) / 65535f) );

	// Most candidates are culled without using elevation or orientation.
	public float DistanceSquared( ReadOnlySpan<byte> data, Vector3 centre )
	{
		var p = Horizontal( data[(4 + ScaleMode)..] );
		float dx = p.x - centre.x, dy = p.y - centre.y;
		return dx * dx + dy * dy;
	}

	public Vector3 Position( ReadOnlySpan<byte> data )
	{
		var p = data[(4 + ScaleMode)..];
		var xy = Horizontal( p );
		float z = ShortHeight ? p[4] / 255f : BitConverter.ToUInt16( p[4..] ) / 65535f;
		return new( xy.x, xy.y, MinPosition.z + (MaxPosition.z - MinPosition.z) * z );
	}

	public Transform Decode( ReadOnlySpan<byte> data )
	{
		var angles = MinAngles + (MaxAngles - MinAngles) * new Vector3( data[0], data[1], data[2] ) / 255f;
		// Scale can be uniform, independent XY and Z, or independent on all axes.
		var s = new Vector3( data[3], data[ScaleMode == 2 ? 4 : 3], data[3 + ScaleMode] );
		return WorldTransform.Relative( Position( data ), angles, MinScale + (MaxScale - MinScale) * s / 255f );
	}
}

internal sealed record FoliageCluster( string Mesh, string Name, int Group, FoliageRange Range,
	int Count, int Offset, int NearCm, int FarCm )
{
	public int FadeInEndCm { get; init; }
	public int FadeOutStartCm { get; init; }
}

internal sealed record FoliageBatch( string[] Meshes, Vector3 MinCm, Vector3 MaxCm, int Blocks, long Bytes )
{
	public List<FoliageCluster> Clusters { get; } = [];
	public BulkData Payload { get; internal set; }

	// Both grids share the transform format. The distant actor stores a flag
	// between the bounds and the layer table and uses a coarser subcell grid.
	public void ReadClusters( ZenPackage p, BinaryReader r, Func<string, bool> isMesh, bool distant = false )
	{
		int block = 0;
		long offset = 0;
		if ( r.ReadByte() != 1 ) throw new InvalidDataException( "Invalid foliage box." );
		if ( distant && r.ReadByte() != 1 ) throw new InvalidDataException( "Invalid distant foliage flag." );
		foreach ( var layer in UnversionedProperties.ReadHeader( r ) )
		{
			if ( layer.IsZero ) continue;
			if ( layer.Index > 2 ) throw new NotSupportedException( "Unknown foliage group." );
			int side = 0;
			foreach ( var field in UnversionedProperties.ReadHeader( r ) )
			{
				if ( field.IsZero ) continue;
				switch ( field.Index )
				{
					case 0 or 1:
						int dimension = r.Count( 32 );
						if ( field.Index == (distant ? 1 : 0) ) side = dimension;
						break;
					case 2:
						if ( side == 0 ) throw new InvalidDataException( "Empty subcell grid." );
						int species = r.Count( 4096 );
						for ( int i = 0; i < species; i++ ) ReadSpecies( side, layer.Index );
						break;
					case 3 or 4: r.ReadSingle(); break;
					case 5 when distant: r.ReadSingle(); break;
					default: throw new NotSupportedException( "Unknown baked grid field." );
				}
			}
		}
		if ( block == 0 && Bytes == 0 ) return;
		// One trailing bulk entry belongs to the actor, outside the transform runs.
		if ( block != Blocks - 1 || offset + p.BulkMap[block].Size != Bytes )
			throw new InvalidDataException( "Baked block table mismatch." );
		if ( block == 0 ) return;
		Payload = p.BulkMap[0] with { Size = offset };

		void ReadSpecies( int side, int group )
		{
			string mesh = null;
			int near = 0, far = 0, fadeIn = 0, fadeOut = 0;
			foreach ( var field in UnversionedProperties.ReadHeader( r ) )
			{
				if ( field.IsZero ) continue;
				switch ( field.Index )
				{
					case 0:
						mesh = p.ReadName( r );
						p.ReadName( r );
						r.FString( 1024 );
						break;
					// Far fade start/end, followed by near fade start/end. -1 means no near cutoff.
					case 2: fadeOut = r.ReadInt32(); break;
					case 3: far = r.ReadInt32(); break;
					case 4: near = Math.Max( 0, r.ReadInt32() ); break;
					case 5: fadeIn = r.ReadInt32(); break;
					case >= 6 and <= 10: r.ReadByte(); break;
					default: throw new NotSupportedException( "Unknown baked species field." );
				}
			}
			bool supported = mesh != null && isMesh( mesh ) && WorldComponents.IsClutter( mesh );
			string name = supported ? mesh[(mesh.LastIndexOf( '/' ) + 1)..] : null;
			int tiles = r.Count( side * side );
			if ( tiles != side * side ) throw new InvalidDataException( "Invalid baked grid size." );
			for ( int tile = 0; tile < tiles; tile++ )
			{
				int runs = r.Count( 4096 );
				var origin = MinCm.WithZ( 0 ) + new Vector3( tile % side, tile / side, 0 ) * (25400f / side);
				for ( int j = 0; j < runs; j++ )
				{
					var fields = UnversionedProperties.ReadHeader( r );
					if ( fields.Count != 3 || fields[0].Index != 1 || fields[2].Index != 3 || fields[0].IsZero || fields[2].IsZero )
						throw new InvalidDataException( "Unknown baked run." );
					var range = FoliageRange.Read( r, origin );
					if ( !fields[1].IsZero ) r.ReadUInt32(); // run hash
					int count = r.Count( 1000000 );
					if ( block >= Blocks ) throw new InvalidDataException( "Missing foliage bulk record." );
					var b = p.BulkMap[block++];
					if ( b.Inline || b.Compressed || b.Optional || b.CookedIndex != p.BulkMap[0].CookedIndex ||
						b.Flags != p.BulkMap[0].Flags || b.Offset != offset || b.Size != count * range.Stride ||
						offset + b.Size > 64 * 1024 * 1024 ) throw new InvalidDataException( "Invalid foliage bulk range." );
					if ( supported ) Clusters.Add( new( mesh, name, group, range, count, (int)offset, near, far )
					{ FadeInEndCm = fadeIn, FadeOutStartCm = fadeOut } );
					offset += b.Size;
				}
			}
		}
	}
}

/// <summary>Only retain candidates near the viewer. Never expand the entire grid into scene objects.</summary>
internal sealed class FoliageSelection( WorldRequest request, WorldTileWindow? retained = null )
{
	readonly record struct Candidate( FoliageCluster Cluster, byte[] Bytes, int Offset );
	readonly PriorityQueue<Candidate, float> woody = new(), ground = new(), outerTrees = new(), outerGrass = new();
	readonly Dictionary<GeometryCell, PriorityQueue<Candidate, float>> tiles = [];

	internal static bool Tree( string path ) => path.Contains( "/nature/trees/", StringComparison.OrdinalIgnoreCase );
	internal static bool Canopy( string path ) => Tree( path ) || path.Contains( "/nature/bush/", StringComparison.OrdinalIgnoreCase );
	internal static bool FieldProxy( string path ) => path.Contains( "/sm_gra_billboards/", StringComparison.OrdinalIgnoreCase );
	internal static float OuterCm( WorldRequest request ) => Math.Clamp( request.DistantFoliageMetres, 0, 250 ) * 100;

	// The cook fades out low blades at 16.2-27 m. The larger meadow
	// plants remain present through the field cards' 73.5-105 m fade-in.
	// A fixed per-record threshold makes these stochastic fades repeatable
	// from either direction without spawning a second copy of an instance.
	internal static float Coverage( FoliageCluster cluster, float distanceCm )
	{
		float weight = 1;
		if ( cluster.FadeInEndCm > cluster.NearCm && distanceCm < cluster.FadeInEndCm )
			weight = Math.Clamp( (distanceCm - cluster.NearCm) / (cluster.FadeInEndCm - cluster.NearCm), 0, 1 );
		if ( cluster.FadeOutStartCm > 0 && cluster.FarCm > cluster.FadeOutStartCm && distanceCm > cluster.FadeOutStartCm )
			weight *= Math.Clamp( (cluster.FarCm - distanceCm) / (cluster.FarCm - cluster.FadeOutStartCm), 0, 1 );
		return weight;
	}

	// Smallest scores win. Bound both transient storage and retained models
	// even if many thousands of instances share a single subcell.
	static void Keep( PriorityQueue<Candidate, float> queue, int count, Candidate item, float score )
	{
		if ( count <= 0 ) return;
		if ( queue.Count < count ) queue.Enqueue( item, -score );
		else queue.EnqueueDequeue( item, -score );
	}

	public void Add( FoliageBatch batch, byte[] data )
	{
		if ( data == null || data.LongLength != batch.Payload.Size ) throw new InvalidDataException( "Short foliage payload." );
		if ( request.TileBased )
		{
			AddTiles( batch, data );
			return;
		}
		float outer = OuterCm( request );
		var centre = request.CentreCm;
		uint seed = unchecked((uint)batch.MinCm.x * 2246822519u + (uint)batch.MinCm.y * 3266489917u);
		foreach ( var cluster in batch.Clusters )
		{
			var range = cluster.Range;
			bool dense = cluster.Group == 2;
			float near = Math.Min( request.RadiusCm, dense ? 3200 : 10000 );
			bool field = dense && FieldProxy( cluster.Mesh );
			bool canopy = !dense && Canopy( cluster.Mesh );
			bool meadow = dense && !field && cluster.Mesh.Contains( "/nature/grass/", StringComparison.OrdinalIgnoreCase );
			float radius = near;
			if ( field || canopy ) radius = Math.Max( radius, outer );
			else if ( meadow ) radius = Math.Max( radius, Math.Min( 10500, outer ) );
			if ( cluster.FarCm > 0 ) radius = Math.Min( radius, cluster.FarCm );
			if ( cluster.NearCm > radius || radius <= 0 ) continue;
			float dx = Math.Max( 0, Math.Max( range.MinPosition.x - centre.x, centre.x - range.MaxPosition.x ) );
			float dy = Math.Max( 0, Math.Max( range.MinPosition.y - centre.y, centre.y - range.MaxPosition.y ) );
			if ( dx * dx + dy * dy > radius * radius ) continue;
			if ( cluster.NearCm > 0 )
			{
				dx = Math.Max( centre.x - range.MinPosition.x, range.MaxPosition.x - centre.x );
				dy = Math.Max( centre.y - range.MinPosition.y, range.MaxPosition.y - centre.y );
				if ( dx * dx + dy * dy < cluster.NearCm * cluster.NearCm ) continue;
			}
			for ( int i = 0, at = cluster.Offset; i < cluster.Count; ++i, at += range.Stride )
			{
				float d = range.DistanceSquared( data.AsSpan( at ), centre );
				if ( d > radius * radius || d < cluster.NearCm * cluster.NearCm ) continue;
				var item = new Candidate( cluster, data, at );
				if ( !dense && d <= near * near )
				{
					Keep( woody, request.Foliage, item, d );
					continue;
				}
				float weight = Coverage( cluster, MathF.Sqrt( d ) );
				if ( field || canopy ) weight *= Math.Clamp( (1 - d / (radius * radius)) * 4, 0, 1 );
				// Share a single pool across the former hard 32 m cut. Taper by
				// projected area and preserve full density within the first 16 m.
				float taper = meadow ? Math.Max( 0, d - 1600 * 1600 ) / (3500f * 3500) : 0;
				float roll = unchecked((uint)at * 2654435761u + seed) * (1f / uint.MaxValue) * (1 + taper * taper);
				if ( roll >= weight ) continue;
				float score = roll / weight;
				// Preserve the large canopy when a dense stand of secondary
				// shrubs and saplings competes for a small outer-ring budget.
				if ( canopy ) Keep( outerTrees, request.Foliage / 16, item, cluster.Group == 0 ? score * 0.125f : score );
				else if ( field ) Keep( outerGrass, request.Foliage / 8, item, score );
				else Keep( ground, request.Foliage, item, score );
			}
		}
	}

	// Keep authored vegetation stable in each cell. Sampling uses the record's
	// location in the archive, so moving the camera can't reshuffle a field.
	void AddTiles( FoliageBatch batch, byte[] data )
	{
		var area = request.Neighbourhood;
		uint seed = unchecked((uint)batch.MinCm.x * 2246822519u + (uint)batch.MinCm.y * 3266489917u);
		foreach ( var cluster in batch.Clusters )
		{
			var range = cluster.Range;
			// The separate field cards stand in for real plants in the distance.
			if ( FieldProxy( cluster.Mesh ) || !area.Intersects( range.MinPosition, range.MaxPosition ) ) continue;
			if ( retained is { } prior && prior.Contains( GeometryCell.AtCm( range.MinPosition ) ) &&
				prior.Contains( GeometryCell.AtCm( range.MaxPosition ) ) ) continue;
			float priority = Tree( cluster.Mesh ) ? 0 : cluster.Group == 2 ? 2 : 1;
			for ( int i = 0, at = cluster.Offset; i < cluster.Count; ++i, at += range.Stride )
			{
				var cell = GeometryCell.AtCm( range.Position( data.AsSpan( at ) ) );
				if ( !area.Contains( cell ) || retained?.Contains( cell ) == true ) continue;
				if ( !tiles.TryGetValue( cell, out var queue ) ) tiles[cell] = queue = new();
				float roll = unchecked((uint)at * 2654435761u + seed) * (1f / uint.MaxValue);
				Keep( queue, WorldTileWindow.Allocation( cell, request.Foliage ), new( cluster, data, at ), priority + roll );
			}
		}
	}

	public IEnumerable<MeshPlacement> Select()
	{
		if ( request.Foliage <= 0 ) yield break;
		if ( request.TileBased )
		{
			foreach ( var tile in tiles.Values )
				foreach ( var item in tile.UnorderedItems ) yield return Placement( item.Element );
			yield break;
		}
		int nearby = request.Foliage - outerTrees.Count - outerGrass.Count;
		while ( woody.Count > nearby ) woody.Dequeue();
		while ( ground.Count > nearby - woody.Count ) ground.Dequeue();
		foreach ( var queue in new[] { woody, ground, outerTrees, outerGrass } )
			foreach ( var item in queue.UnorderedItems ) yield return Placement( item.Element );
	}

	static MeshPlacement Placement( Candidate c ) => new( c.Cluster.Name, c.Cluster.Mesh,
		c.Cluster.Range.Decode( c.Bytes.AsSpan( c.Offset ) ), Collision: false, Clutter: true );
}
