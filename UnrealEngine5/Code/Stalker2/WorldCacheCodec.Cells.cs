using Sandbox;
using System;
using System.IO;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

internal static partial class WorldCacheCodec
{
	internal static void WriteCell( BinaryWriter w, WorldContent c )
	{
		w.Write( c.Components ); w.Write( c.Unsupported ); w.Write( c.Instances ); w.Write( c.DeferredHlod );
		w.Write( c.Unplaced ); w.Write( c.Inherited ); w.Write( c.Suppressed ); w.Write( c.Unassigned );
		List( w, c.Scene.Meshes, Placement );
		List( w, c.Cables, Placement );
		List( w, c.Scene.Lights, ( b, p ) =>
		{
			Text( b, p.Name ); Put( b, p.Kind ); Put( b, p.World ); Put( b, p.Color ); b.Write( p.Intensity ); Put( b, p.Units );
			b.Write( p.RadiusCm ); b.Write( p.InnerCone ); b.Write( p.OuterCone ); b.Write( p.Shadows ); b.Write( p.Temperature );
		} );
		List( w, c.Sounds, ( b, p ) =>
		{
			Text( b, p.Id ); Text( b, p.Event ); Put( b, p.Pose ); Put( b, p.BoxSize );
			b.Write( p.AutoPost ); b.Write( p.RangeScale ); Text( b, p.Label );
		} );
		List( w, c.Decals, ( b, p ) =>
		{
			Text( b, p.Id ); Text( b, p.Material ); Put( b, p.Pose ); Put( b, p.Size ); b.Write( p.SortOrder );
		} );
		List( w, c.Prefabs, ( b, p ) =>
		{
			Text( b, p.Id ); Text( b, p.Actor ); Text( b, p.Source ); Put( b, p.World );
			Put( b, p.Family ); Put( b, p.Member ); b.Write( p.IsPlaced ); Text( b, p.ParentId ); Text( b, p.Label );
		} );
		List( w, c.PrefabPieces, ( b, p ) =>
		{
			Put( b, p.Family ); Text( b, p.Mesh ); Put( b, p.Local ); Put( b, p.Member );
		} );
		w.Write( c.Foliage != null );
		if ( c.Foliage is not { } f ) return;
		List( w, f.Meshes, Text ); Put( w, f.MinCm ); Put( w, f.MaxCm );
		w.Write( f.Blocks ); w.Write( f.Bytes ); Put( w, f.Payload );
		List( w, f.Clusters, ( b, p ) =>
		{
			Text( b, p.Mesh ); Text( b, p.Name ); b.Write( p.Group ); Put( b, p.Range );
			b.Write( p.Count ); b.Write( p.Offset ); b.Write( p.NearCm ); b.Write( p.FarCm );
			b.Write( p.FadeInEndCm ); b.Write( p.FadeOutStartCm );
		} );
	}

	internal static WorldContent ReadCell( BinaryReader r )
	{
		var c = new WorldContent
		{
			Components = r.ReadInt32(),
			Unsupported = r.ReadInt32(),
			Instances = r.ReadInt32(),
			DeferredHlod = r.ReadInt32(),
			Unplaced = r.ReadInt32(),
			Inherited = r.ReadInt32(),
			Suppressed = r.ReadInt32(),
			Unassigned = r.ReadInt32()
		};
		c.Scene.Meshes.AddRange( List( r, Placement ) );
		c.Cables.AddRange( List( r, Placement ) );
		c.Scene.Lights.AddRange( List( r, b => new UnrealLight( Text( b ), Take<LightKind>( b ), Take<Transform>( b ),
			Take<Color>( b ), b.ReadSingle(), Take<LightUnits>( b ), b.ReadSingle(), b.ReadSingle(), b.ReadSingle(), b.ReadBoolean(), b.ReadSingle() ) ) );
		c.Sounds.AddRange( List( r, b => new WorldSound( Text( b ), Text( b ), Take<Transform>( b ), Take<Vector3>( b ),
			b.ReadBoolean(), b.ReadSingle(), Text( b ) ) ) );
		c.Decals.AddRange( List( r, b => new WorldDecal( Text( b ), Text( b ), Take<Transform>( b ), Take<Vector3>( b ), b.ReadInt32() ) ) );
		c.Prefabs.AddRange( List( r, b => new WorldPrefabRoot( Text( b ), Text( b ), Text( b ), Take<Transform>( b ),
			Take<Guid>( b ), Take<Guid>( b ), b.ReadBoolean(), Text( b ) )
		{ Label = Text( b ) } ) );
		c.PrefabPieces.AddRange( List( r, b => new PrefabPiece( Take<Guid>( b ), Text( b ), Take<Transform>( b ), Take<Guid>( b ) ) ) );
		if ( !r.ReadBoolean() ) return c;
		c.Foliage = new( List( r, Text ), Take<Vector3>( r ), Take<Vector3>( r ), r.ReadInt32(), r.ReadInt64() ) { Payload = Take<BulkData>( r ) };
		c.Foliage.Clusters.AddRange( List( r, b => new FoliageCluster( Text( b ), Text( b ), b.ReadInt32(), Take<FoliageRange>( b ),
			b.ReadInt32(), b.ReadInt32(), b.ReadInt32(), b.ReadInt32() )
		{ FadeInEndCm = b.ReadInt32(), FadeOutStartCm = b.ReadInt32() } ) );
		return c;
	}
}
