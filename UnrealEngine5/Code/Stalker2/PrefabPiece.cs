using System;
using System.Collections.Generic;
using System.Linq;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>A cooked prefab member whose pose is relative to the outer prefab.</summary>
internal readonly record struct PrefabPiece( Guid Family, string Mesh, Transform Local, Guid Member = default );

/// <summary>
/// Compare prefab authoring records with cooked placements in the selected cells.
/// No inferred transform is ever used to spawn geometry.
/// </summary>
internal static class PrefabAnchors
{
	internal readonly record struct Report( int Placed, int Duplicates, int Unmatched )
	{
		internal int Matched => Placed + Duplicates;
	}

	sealed class Sector( WorldCell cell )
	{
		internal readonly WorldCell Cell = cell;
		internal readonly Dictionary<string, List<Placement>> Placed = new( StringComparer.OrdinalIgnoreCase );
		internal readonly List<(Guid Family, Transform Pose, bool Pair)> Anchors = [];
	}

	sealed class Placement( Transform pose )
	{
		internal readonly Transform Pose = pose;
		internal Record Owner;
		internal int Visited;
	}

	sealed class Record( PrefabPiece member )
	{
		internal readonly PrefabPiece Piece = member;
		internal readonly List<Placement> Candidates = [];
		internal int Copies = 1;

		// A room layout can occur in two identical buildings. Prefer a free
		// placement, or give its previous claimant another verified candidate.
		// Each placement can be counted once. Never displace an owner unless
		// the entire reassignment succeeds.
		internal bool Claim( int attempt, int depth = 0 )
		{
			if ( depth >= 64 ) return false;
			foreach ( var p in Candidates )
			{
				if ( p.Owner != null ) continue;
				p.Owner = this;
				return true;
			}
			foreach ( var p in Candidates )
			{
				if ( p.Owner == this || p.Visited == attempt ) continue;
				p.Visited = attempt;
				if ( !p.Owner.Claim( attempt, depth + 1 ) ) continue;
				p.Owner = this;
				return true;
			}
			return false;
		}
	}

	internal static int CountMatches( IEnumerable<(WorldCell Cell, WorldContent Data)> cells ) => Analyze( cells ).Matched;

	internal static Report Analyze( IEnumerable<(WorldCell Cell, WorldContent Data)> cells )
	{
		var groups = cells.Where( c => !c.Cell.Baked )
			.GroupBy( c => (c.Cell.X, c.Cell.Y, c.Cell.Span, c.Cell.Level, c.Cell.Layer) )
			.Where( g => g.Any( c => c.Data.PrefabPieces.Count != 0 ) ).ToList();
		var wanted = groups.SelectMany( g => g ).SelectMany( c => c.Data.PrefabPieces )
			.Select( p => p.Mesh ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		var sectors = new List<Sector>( groups.Count );
		var records = new List<(Sector Sector, Record Record)>();
		foreach ( var group in groups )
		{
			var sector = new Sector( group.First().Cell );
			sectors.Add( sector );
			foreach ( var p in group.SelectMany( c => c.Data.Scene.Meshes ) )
			{
				if ( !wanted.Contains( p.Mesh ) ) continue;
				if ( !sector.Placed.TryGetValue( p.Mesh, out var poses ) ) sector.Placed[p.Mesh] = poses = [];
				poses.Add( new( p.World ) );
			}
			foreach ( var poses in sector.Placed.Values )
				poses.Sort( ( a, b ) => a.Pose.Position.x.CompareTo( b.Pose.Position.x ) );
			foreach ( var family in group.SelectMany( c => c.Data.PrefabPieces ).GroupBy( p => p.Family ) )
			{
				FindAnchors( sector, family.ToList() );
				// Matching family tags alone do not prove duplication. Keep
				// different member GUIDs, meshes and authored poses independent.
				foreach ( var copies in family.GroupBy( p => p ) )
				{
					if ( copies.Key.Member == Guid.Empty )
						foreach ( var p in copies ) records.Add( (sector, new( p )) );
					else records.Add( (sector, new( copies.Key ) { Copies = copies.Count() }) );
				}
			}
		}

		foreach ( var (sector, record) in records )
			foreach ( var donor in sectors ) Collect( sector, record, donor );
		int matched = 0, unmatched = 0, duplicates = 0, attempt = 0;
		var repeated = new List<Record>();
		foreach ( var (_, record) in records.OrderBy( item => item.Record.Candidates.Count ) )
		{
			if ( !record.Claim( ++attempt ) ) { unmatched += record.Copies; continue; }
			matched++;
			if ( record.Copies > 1 ) repeated.Add( record );
		}
		// First account for distinct members. Repeated tags may have several
		// actual placements. Only excess identical records count as duplicates.
		foreach ( var record in repeated )
		{
			int extra = record.Copies - 1;
			while ( extra > 0 && record.Claim( ++attempt ) ) { extra--; matched++; }
			duplicates += extra;
		}
		return new( matched, duplicates, unmatched );
	}

	static void FindAnchors( Sector sector, List<PrefabPiece> pending )
	{
		// Work on temporary lists so testing a second family cannot consume
		// candidates needed for the final one-to-one assignment.
		var poses = new Dictionary<string, List<Placement>>( StringComparer.OrdinalIgnoreCase );
		foreach ( var p in pending )
			if ( !poses.ContainsKey( p.Mesh ) )
				poses[p.Mesh] = sector.Placed.TryGetValue( p.Mesh, out var placed ) ? [.. placed] : [];
		bool pair = pending.Count == 2 && pending[0].Mesh != pending[1].Mesh &&
			pending.Any( p => poses[p.Mesh].Count == 1 );
		for ( int pass = 0; pass < 48 && pending.Count >= (pair ? 2 : 3); pass++ )
		{
			var distinct = pending.Distinct().ToList();
			if ( !TryAnchor( distinct, poses, pair, out var anchor ) ) break;
			sector.Anchors.Add( (pending[0].Family, anchor, pair) );
			int removed = pending.RemoveAll( p =>
			{
				var list = poses[p.Mesh];
				int i = Find( list, anchor.ToWorld( p.Local ) );
				if ( i < 0 ) return false;
				list.RemoveAt( i );
				return true;
			} );
			if ( removed == 0 ) break;
		}
	}

	static void Collect( Sector source, Record record, Sector donor )
	{
		var c = source.Cell;
		var t = donor.Cell;
		if ( c.Level != t.Level || c.Layer != t.Layer ) return;
		// TreesEnv covers four ordinary sectors, including negative rows.
		bool trees = c.Grid == WorldGrid.TreesEnv && c.Span == t.Span * 2 &&
			(t.X >> 1) == c.X && (t.Y >> 1) == c.Y;
		if ( !trees && (c.Span != t.Span || Math.Abs( c.X - t.X ) + Math.Abs( c.Y - t.Y ) > 1) ) return;
		var piece = record.Piece;
		foreach ( var (family, anchor, pair) in donor.Anchors )
		{
			if ( family != piece.Family || pair && source != donor ) continue;
			var target = anchor.ToWorld( piece.Local );
			// Identical structures recur in neighboring sectors. Only a verified
			// frame in its own donor cell can explain a pivot in the source cell.
			// Batches partition by bounds, so allow 50 cm on either edge.
			if ( source != donor && (Outside( t, anchor ) || Outside( c, target )) ) continue;
			Add( source, target );
			if ( !trees && source != donor ) Add( donor, target );
		}

		static bool Outside( WorldCell cell, Transform pose ) =>
			cell.DistanceSquared( UnrealSpace.Direction( pose.Position ) * 2.54f ) > 50 * 50;

		void Add( Sector sector, Transform target )
		{
			if ( !sector.Placed.TryGetValue( piece.Mesh, out var placed ) ) return;
			for ( int i = Find( placed, target ); i >= 0 && record.Candidates.Count < 64; i = Find( placed, target, i + 1 ) )
				if ( !record.Candidates.Contains( placed[i] ) ) record.Candidates.Add( placed[i] );
		}
	}

	static bool TryAnchor( List<PrefabPiece> family, Dictionary<string, List<Placement>> placed, bool pair, out Transform bestPose )
	{
		bestPose = default;
		int best = 0, attempts = 0;
		// Prefer rare meshes. Bound the search even if a cell contains only
		// hundreds of identical pieces of a facade or fence. For small
		// remainders we can afford to check more candidate pivots.
		bool small = family.Count <= 24;
		var seeds = family.DistinctBy( p => p.Mesh ).Where( p => placed[p.Mesh].Count > 0 )
			.OrderBy( p => placed[p.Mesh].Count ).Take( small ? 24 : 4 );
		foreach ( var seed in seeds )
		{
			foreach ( var candidate in placed[seed.Mesh] )
			{
				var world = candidate.Pose;
				if ( ++attempts > (small ? 512 : 64) ) return best > 0;
				var scale = world.Scale / seed.Local.Scale;
				if ( !UnrealSpace.Finite( scale ) || scale.Length > 8 ) continue;
				var rotation = world.Rotation * seed.Local.Rotation.Inverse;
				var anchor = new Transform( world.Position - rotation * (seed.Local.Position * scale), rotation, scale );
				Vector3? second = null;
				bool confirmed = false;
				int matches = 0;
				foreach ( var piece in family )
				{
					var pose = anchor.ToWorld( piece.Local );
					if ( Find( placed[piece.Mesh], pose ) < 0 ) continue;
					matches++;
					// One coincidence (or several parts on the same pivot)
					// is insufficient to establish a prefab's reference frame.
					if ( confirmed || (pose.Position - world.Position).LengthSquared <= 4 ) continue;
					second ??= pose.Position;
					confirmed = (pose.Position - second.Value).LengthSquared > 4;
				}
				// An entire two-member prefab can be checked from a unique
				// mesh and a different mesh at an independent pivot. Such pairs
				// never supply a frame for another sector or a larger assembly.
				if ( pair ) confirmed = matches == 2 && second.HasValue;
				if ( !confirmed || matches <= best ) continue;
				best = matches;
				bestPose = anchor;
				if ( best == family.Count ) return true;
			}
		}
		return best > 0;
	}

	static int Find( List<Placement> placed, Transform target, int lo = 0 )
	{
		int hi = placed.Count;
		while ( lo < hi )
		{
			int mid = (lo + hi) / 2;
			if ( placed[mid].Pose.Position.x < target.Position.x - 1 ) lo = mid + 1;
			else hi = mid;
		}
		for ( ; lo < placed.Count && placed[lo].Pose.Position.x <= target.Position.x + 1; lo++ )
		{
			var w = placed[lo].Pose;
			// ISM matrices use half-precision axes and always decompose a
			// reflection onto X. Compare their signed bases, not Euler angles.
			if ( (w.Position - target.Position).LengthSquared < 1 &&
				(w.Rotation.Forward * w.Scale.x - target.Rotation.Forward * target.Scale.x).LengthSquared < 0.0001f &&
				(w.Rotation.Left * w.Scale.y - target.Rotation.Left * target.Scale.y).LengthSquared < 0.0001f &&
				(w.Rotation.Up * w.Scale.z - target.Rotation.Up * target.Scale.z).LengthSquared < 0.0001f ) return lo;
		}
		return -1;
	}
}
