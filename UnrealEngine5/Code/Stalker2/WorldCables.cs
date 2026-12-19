using System;
using System.Globalization;
using System.IO;
using System.Linq;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>TetherCableActor bakes its curved mesh into the streaming level.</summary>
internal static class WorldCables
{
	internal const string Path = "/worldmap_wp/tether_cables";
	internal const ulong Actor = 0x56d41e7d95c0171a;
	const ulong StaticMesh = 0x407cde1a593e47cf, SceneComponent = 0x6173746e69679569;

	internal static void Register( Base.AssetRegistry assets, Catalog catalog ) =>
		assets.WorldMesh( Path, ( _, key ) => catalog.Cache?.Cable( key ) ?? Load( catalog, key ),
			( name, mirror, key ) => catalog.Cache?.LoadModel( name, null, mirror, key ) );

	internal static bool Read( ZenPackage package, int component, ulong packageId, out MeshPlacement cable,
		out int mesh, out string material )
	{
		cable = null;
		mesh = -1;
		material = null;
		var exports = package.Exports;
		if ( (uint)component >= exports.Length ) return false;
		var e = exports[component];
		if ( e.Class != WorldComponents.Static || e.Outer >= (ulong)exports.Length || exports[(int)e.Outer].Class != Actor ) return false;
		using var r = package.OpenExport( component );
		var fields = UnversionedProperties.ReadHeader( r );
		if ( fields is not [{ Index: 4, IsZero: false }, { Index: 43, IsZero: false }, ..] ) return false;
		long start = r.BaseStream.Position;
		mesh = r.ReadInt32() - 1;
		if ( (uint)mesh >= exports.Length || exports[mesh].Class != StaticMesh || exports[mesh].Outer != e.Outer ||
			r.ReadInt32() != 1 || (material = package.ImportedPath( r.ReadInt32() )) == null ) return false;
		r.BaseStream.Position = start;
		if ( !StaticPart.Read( package, r, fields, null, StaticPart.Empty, out var part ) || part.Socket != null ) return false;
		// One absolute-pivot variant carries the same slot-200 zero byte
		// as cinematic static meshes, just before the native trailer.
		if ( fields[^1] is { Index: 200, IsZero: false } && r.ReadByte() != 0 ) return false;
		if ( r.BaseStream.Length - r.BaseStream.Position != 20 ||
			!WorldComponents.ValidStaticTrailer( package.ExportBytes( component ) ) ) return false;
		int parent = part.Parent;
		if ( (uint)parent >= exports.Length || exports[parent].Class != SceneComponent || exports[parent].Outer != e.Outer ) return false;
		using var root = package.OpenExport( parent );
		var rootFields = UnversionedProperties.ReadHeader( root );
		if ( rootFields is not ([{ Index: 5, IsZero: false }] or [{ Index: 5, IsZero: false }, { Index: 6 or 7, IsZero: false }]) ) return false;
		var pivot = WorldTransform.Vector( root );
		var angles = rootFields[^1].Index == 6 ? WorldTransform.Rotator( root ) : Vector3.Zero;
		var scale = rootFields[^1].Index == 7 ? WorldTransform.Vector( root ) : Vector3.One;
		var pose = WorldTransform.Relative( pivot, angles, scale );
		if ( fields.Any( f => f.Index is 171 or 172 or 173 ) )
		{
			// Scenario cables can opt into a relative attachment on all three axes.
			if ( fields.Count( f => f.Index is 171 or 172 or 173 ) != 3 ) return false;
			pose = part.Compose( pose );
		}
		else
		{
			// TetherCableActor defaults to absolute transforms. Both components
			// have the same pivot. Composing them would translate the mesh twice.
			if ( part.Location != pivot || rootFields[^1].Index == 7 && part.Scale != scale ) return false;
			pose = part.Pose;
		}
		if ( part.Hidden ) return true;
		cable = new( exports[(int)e.Outer].Name, Path, pose, false, false, $"{packageId:x}-{component:x}" );
		return true;
	}

	// Only the selected cable is decoded. Do not scan the world's level
	// payloads on mount startup or add private exports to Catalog.Assets.
	internal static Base.StaticMeshAsset Load( Catalog catalog, string key )
	{
		int split = key?.IndexOf( '-' ) ?? -1;
		if ( split < 1 || !ulong.TryParse( key.AsSpan( 0, split ), NumberStyles.HexNumber, null, out var packageId ) ||
			!int.TryParse( key.AsSpan( split + 1 ), NumberStyles.HexNumber, null, out var component ) || component < 0 )
			throw new InvalidDataException( "Invalid tether cable key." );
		var cell = catalog.World.Cells.Find( c => c.Chunk.Id.Package == packageId && !c.Baked );
		if ( packageId == 0 || cell.Chunk.Id.Package != packageId ) throw new InvalidDataException( "Unknown cable cell." );
		var package = new ZenPackage( cell.Chunk.Read(), 5 );
		if ( !Read( package, component, packageId, out var cable, out int index, out string material ) ||
			cable == null || catalog.MaterialId( material ) == 0 )
			throw new InvalidDataException( "Invalid tether cable component." );
		var model = Exports.Mesh( package, b => catalog.ReadBulk( packageId, b ), out _, index );
		if ( model.Materials.Length != 1 ) throw new InvalidDataException( "Unexpected tether cable material layout." );
		model.Materials[0] = material;
		return model;
	}
}
