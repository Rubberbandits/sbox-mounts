using System;
using System.Collections.Generic;
using System.IO;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>An explicit cooked PrefabActor. Unresolved local frames must never spawn at the map origin.</summary>
internal sealed record WorldPrefabRoot( string Id, string Actor, string Source, Transform World,
	Guid Family, Guid Member, bool IsPlaced, string ParentId = null )
{
	public string Label { get; init; }
}

internal sealed partial class WorldComponents
{
	Dictionary<int, WorldPrefabRoot> prefabActors;

	// Gameplay prefabs and water still apply when solid mesh collision is disabled.
	internal static List<WorldPrefabRoot> ReadGameplay( WorldCell cell, Catalog catalog, out WorldWaterIndex.Tile water )
	{
		var level = new ZenPackage( cell.Chunk.Read(), 5 );
		var reader = new WorldComponents( level, catalog.IsMesh, catalog.MaterialId, catalog.World.Templates, cell );
		bool border = false;
		for ( int i = 0; i < level.Exports.Length; i++ )
		{
			if ( level.Exports[i].Class == PrefabComponent ) reader.AddPrefab( i, catalog.World.Templates.IsPrefab );
			if ( level.Exports[i].Class == BeyondMapActor ) border = true;
		}
		water = null;
		if ( border )
		{
			water = new();
			reader.ReadWater( catalog.Water, water, border: true );
		}
		return reader.result.Prefabs;
	}

	void AddPrefab( int index, Func<string, bool> isPrefab )
	{
		try
		{
			if ( ReadPrefab( index, isPrefab, 0 ) is { } root ) result.Prefabs.Add( root );
			else result.Unsupported++;
		}
		catch ( Exception e ) when ( e is InvalidDataException or EndOfStreamException or NotSupportedException )
		{
			result.Unsupported++;
		}
	}

	WorldPrefabRoot ReadPrefab( int index, Func<string, bool> isPrefab, int depth )
	{
		if ( depth >= 16 || (uint)index >= package.Exports.Length || cell is not { } source ) return null;
		if ( prefabActors != null && prefabActors.TryGetValue( index, out var cached ) ) return cached;
		var component = package.Exports[index];
		if ( component.Class != PrefabComponent || component.Outer >= (ulong)package.Exports.Length ) return null;
		int actorIndex = (int)component.Outer;
		var actor = package.Exports[actorIndex];
		if ( actor.Class != PrefabActor || actor.Outer >= (ulong)package.Exports.Length ) return null;
		using var owner = package.OpenExport( actorIndex );
		var slots = UnversionedProperties.ReadHeader( owner );
		// The actor's PrefabComponent and RootComponent must agree on this export.
		if ( slots is not ([{ Index: 0, IsZero: false }, { Index: 59, IsZero: false }] or
			[{ Index: 0, IsZero: false }, { Index: 59, IsZero: false }, { Index: 62, IsZero: false }]) ||
			owner.ReadInt32() != index + 1 || owner.ReadInt32() != index + 1 ) return null;
		Guid family = default, member = default;
		if ( slots.Count == 3 ) family = ReadPrefabFamily( owner, out member );
		var (id, label) = ActorIdentity( owner, actor.Name );

		using var r = package.OpenExport( index );
		string path = null;
		int parent = -1;
		bool hasPosition = false;
		var location = Vector3.Zero;
		var angles = Vector3.Zero;
		var scale = Vector3.One;
		foreach ( var field in UnversionedProperties.ReadHeader( r ) )
		{
			if ( field.IsZero )
			{
				if ( field.Index == 127 ) return null;
				continue;
			}
			switch ( field.Index )
			{
				case 0 or 1 or 40:
					if ( r.ReadByte() > 1 ) return null;
					break;
				case 2:
					var asset = package.ImportedPath( r.ReadInt32() );
					if ( asset != null && isPrefab?.Invoke( asset ) == true ) path = asset;
					break;
				case 121:
					int link = r.ReadInt32();
					if ( link <= 0 || link > package.Exports.Length ) return null;
					parent = link - 1;
					break;
				case 125: location = WorldTransform.Vector( r ); hasPosition = true; break;
				case 126: angles = WorldTransform.Rotator( r ); break;
				case 127: scale = WorldTransform.Vector( r ); break;
				case 146: r.ReadByte(); break;
				default: return null;
			}
		}
		if ( r.BaseStream.Length - r.BaseStream.Position != 8 || r.ReadUInt64() != 0 ) return null;

		var pose = WorldTransform.Relative( location, angles, scale );
		string parentId = null;
		// A local-only subassembly can retain its own PrefabActor and source
		// path. The member tag identifies a definition, never a unique placement.
		bool placed = hasPosition && source.DistanceSquared( location ) <= source.Span * source.Span;
		if ( parent >= 0 )
		{
			var frame = ReadPrefab( parent, isPrefab, depth + 1 );
			if ( frame == null || package.Exports[(int)package.Exports[parent].Outer].Outer != actor.Outer ) return null;
			parentId = frame.Id;
			pose = frame.World.ToWorld( pose );
			placed = frame.IsPlaced;
		}
		var root = new WorldPrefabRoot( id, actor.Name, path, pose, family, member, placed, parentId ) { Label = label };
		(prefabActors ??= [])[index] = root;
		return root;
	}

	// These cooked actors carry an optional label and instance FGuid after the
	// reflected fields. UE prints each little-endian uint32 separately. Repeated
	// definitions have identical membership tags but different actor GUIDs.
	(string Id, string Label) ActorIdentity( BinaryReader r, string actor )
	{
		if ( r.BaseStream.Length - r.BaseStream.Position >= 44 && r.ReadUInt32() == 0 && r.ReadUInt32() == 1 )
		{
			string label = r.FString( 4096 );
			if ( r.BaseStream.Length - r.BaseStream.Position == 32 )
			{
				string guid = $"{r.ReadUInt32():x8}{r.ReadUInt32():x8}{r.ReadUInt32():x8}{r.ReadUInt32():x8}";
				if ( r.ReadUInt64() == 0 && r.ReadUInt64() == 0 && guid != "00000000000000000000000000000000" )
					return (guid, label);
			}
		}
		return ($"{package.Name}:{actor}", null);
	}
}
