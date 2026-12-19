using Sandbox;
using System;
using System.Collections.Generic;
using System.IO;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

internal sealed partial class WorldComponents
{
	const ulong FoliageActor = 0x6e6eae1f29746ef5;
	const ulong ActorPackInstance = 0x4b6c042c26a3ccc3;
	const ulong Actor = 0x645926f283dc695c;

	// Empty foliage has no first matrix for InstanceBlock to validate.
	// Require the complete native footer, including zero-length instance,
	// custom-data and cluster arrays. A truncated populated ISM is not empty.
	internal static bool EmptyFoliage( ReadOnlySpan<byte> bytes ) =>
		bytes.Length >= 37 && BitConverter.ToInt32( bytes[^37..] ) == 1 &&
		BitConverter.ToInt32( bytes[^33..] ) == 1 && bytes[^29] == 3 &&
		BitConverter.ToInt32( bytes[^28..] ) == 40 && BitConverter.ToInt32( bytes[^24..] ) == 0 &&
		BitConverter.ToInt32( bytes[^20..] ) == 4 && BitConverter.ToInt64( bytes[^16..] ) == 0 &&
		BitConverter.ToInt32( bytes[^8..] ) == 64 && BitConverter.ToInt32( bytes[^4..] ) == 0;

	static bool CollapsedX( ReadOnlySpan<byte> matrix ) =>
		matrix.Length >= 40 && BitConverter.ToUInt64( matrix ) == 0 &&
		BitConverter.ToUInt64( matrix[8..] ) == 0x3c000000 &&
		BitConverter.ToUInt64( matrix[16..] ) == 0x3c0000000000 &&
		BitConverter.ToUInt64( matrix[24..] ) == 0 && BitConverter.ToUInt32( matrix[32..] ) == 0 &&
		BitConverter.ToSingle( matrix[36..] ) == 1;

	// ElectricNet and modular stairs attach to a shared actor pack origin.
	// Only cross the owner boundary for an explicit SceneComponent parent
	// in one level. Each actor must point back to its own component.
	bool PartitionParent( int child, int link, ulong owner, out Transform transform )
	{
		transform = default;
		if ( (uint)link >= package.Exports.Length || owner >= (ulong)package.Exports.Length ) return false;
		var root = package.Exports[link];
		if ( root.Class != Root || root.Outer == owner || root.Outer >= (ulong)package.Exports.Length ) return false;
		var actor = package.Exports[(int)root.Outer];
		if ( actor.Class != ActorPackInstance || actor.Outer != package.Exports[(int)owner].Outer ||
			actor.Outer >= (ulong)package.Exports.Length ) return false;
		using var childActor = package.OpenExport( (int)owner );
		var childFields = UnversionedProperties.ReadHeader( childActor );
		if ( !PackChild( child, owner, childActor, childFields ) ) return false;
		using var partition = package.OpenExport( (int)root.Outer );
		var fields = UnversionedProperties.ReadHeader( partition );
		if ( fields is not [{ Index: 0, IsZero: false }, { Index: 1, IsZero: false },
			{ Index: 60, IsZero: false }, ..] || fields.Count > 4 ||
			fields.Count == 4 && fields[3].Index != 80 ) return false;
		partition.ReadUInt64();
		partition.ReadUInt64();
		if ( partition.ReadInt32() != link + 1 ) return false;
		using var r = package.OpenExport( link );
		if ( UnversionedProperties.ReadHeader( r ) is not [{ Index: 5, IsZero: false }] ) return false;
		transform = WorldTransform.Relative( WorldTransform.Vector( r ), Vector3.Zero, Vector3.One );
		return r.BaseStream.Length - r.BaseStream.Position == 8 && r.ReadUInt64() == 0;
	}

	bool PackChild( int child, ulong owner, BinaryReader r, List<UnversionedProperties.Slot> fields )
	{
		if ( package.Exports[child].Class == Static )
		{
			if ( WaterRoot( r, fields, out int surface, out int volume ) && surface == child &&
				IsWaterComponent( volume, owner ) ) return true;
			// This Blueprint makes the barrel itself the actor root. Its
			// component reference and AActor.RootComponent must agree.
			if ( !package.TryTemplate( (int)owner, out var path, out _ ) ||
				path != "/Game/_Stalker_2/VFX/Environment/FireBarrel/Blueprint/BP_fireBarrel_2" ||
				!package.TryTemplate( child, out var componentPath, out _ ) || componentPath != path ) return false;
			ReadOnlySpan<int> prefix = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 15, 18, 80];
			if ( fields.Count < prefix.Length ) return false;
			for ( int i = 0; i < prefix.Length; ++i )
				if ( fields[i].Index != prefix[i] || fields[i].IsZero ) return false;
			r.BaseStream.Position += 44;
			if ( r.ReadInt32() != child + 1 ) return false;
			r.BaseStream.Position += 8;
			return r.ReadInt32() == child + 1;
		}
		if ( fields is [{ Index: 0, IsZero: false }, { Index: 1, IsZero: false },
			{ Index: 60, IsZero: false }, { Index: 81, IsZero: false }] )
		{
			int ism = r.ReadInt32() - 1;
			return (uint)ism < package.Exports.Length && package.Exports[ism].Class == Instanced &&
				package.Exports[ism].Outer == owner && r.ReadInt32() == child + 1 && r.ReadInt32() == child + 1;
		}
		if ( package.Exports[(int)owner].Class == Actor )
			return fields is [{ Index: 58, IsZero: false }, ..] && r.ReadInt32() == child + 1;

		// Blueprint actors with a DefaultSceneRoot serialize a leading list
		// of component references. Follow only a contiguous run of links to
		// components on this actor, with the same Blueprint as the root.
		if ( package.Exports[child].Name != "DefaultSceneRoot" ||
			!package.TryTemplate( (int)owner, out var actorPath, out _ ) ||
			!package.TryTemplate( child, out var rootPath, out _ ) || actorPath != rootPath ) return false;
		for ( int i = 0; i < fields.Count && i < 64; ++i )
		{
			if ( fields[i].IsZero || fields[i].Index != i ) return false;
			int index = r.ReadInt32() - 1;
			if ( (uint)index >= package.Exports.Length || package.Exports[index].Outer != owner ) return false;
			if ( index == child ) return true;
		}
		return false;
	}
}
