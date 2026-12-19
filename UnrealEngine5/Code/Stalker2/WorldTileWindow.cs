using System;

namespace UnrealEngine5.Stalker2;

/// <summary>Fixed XY footprint in the signed World Partition grid. Upper edges belong to the next cell.</summary>
internal readonly record struct WorldTileWindow( GeometryCell Centre )
{
	internal const int Rings = 2;
	internal const int Side = 2 * Rings + 1;
	internal const int Count = Side * Side;
	internal Vector3 CentreCm => new( WorldCell.Centre + (Centre.X + 0.5f) * WorldCell.BaseSpan,
		WorldCell.Centre + (Centre.Y + 0.5f) * WorldCell.BaseSpan, 0 );
	internal Vector3 MinCm => new( WorldCell.Centre + (Centre.X - Rings) * WorldCell.BaseSpan,
		WorldCell.Centre + (Centre.Y - Rings) * WorldCell.BaseSpan, 0 );
	internal Vector3 MaxCm => MinCm + new Vector3( Side * WorldCell.BaseSpan, Side * WorldCell.BaseSpan, 0 );

	internal bool Contains( GeometryCell cell ) => Math.Abs( (long)cell.X - Centre.X ) <= Rings &&
		Math.Abs( (long)cell.Y - Centre.Y ) <= Rings;

	internal bool Intersects( Vector3 min, Vector3 max ) =>
		min.x < MaxCm.x && min.y < MaxCm.y && max.x >= MinCm.x && max.y >= MinCm.y;

	// A repeating pattern allocates even a non-divisible budget exactly once per
	// window. Retained tiles keep the same allocation after the centre moves.
	internal static int Allocation( GeometryCell cell, int budget )
	{
		static int Index( int coordinate ) => (coordinate % Side + Side) % Side;
		int slot = Index( cell.Y ) * Side + Index( cell.X );
		return budget / Count + (slot < budget % Count ? 1 : 0);
	}

	internal bool Reads( WorldCell cell )
	{
		// Coarser grids can supply several base cells. Ordinary packages can also own
		// displaced pivots and wire supports. Read the border, then clip placements.
		int span = (int)(cell.Span / WorldCell.BaseSpan);
		int reach = Rings + (cell.Baked ? 0 : 1);
		return cell.X * span <= Centre.X + reach && (cell.X + 1) * span > Centre.X - reach &&
			cell.Y * span <= Centre.Y + reach && (cell.Y + 1) * span > Centre.Y - reach;
	}
}
