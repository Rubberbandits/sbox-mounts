using System;
using System.Collections.Generic;
using UnrealEngine5.Archives;
using UnrealEngine5.Base;

namespace UnrealEngine5.Stalker2;

/// <summary>Share the prepared geometry of recently requested world model variants.
/// Only the loader consumes these assets. It copies buffers before mirroring them.</summary>
internal sealed class WorldMeshCache( Func<IoChunk, bool, string, StaticMeshAsset> read,
	int maxEntries = 96, long maxBytes = 12 * 1024 * 1024 )
{
	// Component overrides can change generated LODs, vertex paint and impostor
	// repairs. Mirror and distance tier only affect the subsequent native build.
	readonly record struct Key( ChunkId Id, string Slots );
	sealed class Entry( Func<StaticMeshAsset> decode )
	{
		public readonly Lazy<StaticMeshAsset> Asset = new( decode );
		public LinkedListNode<(Key Key, long Bytes)> Node;
	}

	readonly Dictionary<Key, Entry> entries = [];
	readonly LinkedList<(Key Key, long Bytes)> recent = new();
	long bytes;

	public StaticMeshAsset Read( IoChunk chunk, bool world, string slots )
	{
		if ( !world ) return read( chunk, false, slots );
		var key = new Key( chunk.Id, slots );
		Entry entry;
		lock ( entries )
		{
			if ( !entries.TryGetValue( key, out entry ) )
				entries.Add( key, entry = new( () => Decode( chunk, key ) ) );
			else if ( entry.Node is { } node )
			{
				recent.Remove( node );
				recent.AddLast( node );
			}
		}
		// All concurrent readers of a key join the same decode. Other keys can
		// read their packages independently while this one decompresses.
		return entry.Asset.Value;
	}

	StaticMeshAsset Decode( IoChunk chunk, Key key )
	{
		StaticMeshAsset mesh;
		long size;
		try
		{
			mesh = read( chunk, true, key.Slots );
			size = BufferBytes( mesh );
		}
		catch
		{
			lock ( entries ) entries.Remove( key );
			throw;
		}
		lock ( entries )
		{
			// Only completed reads join the eviction list. Serve an oversized
			// mesh once without flushing the other working geometry.
			if ( maxEntries <= 0 || size > maxBytes )
			{
				entries.Remove( key );
				return mesh;
			}
			while ( recent.Count >= maxEntries || bytes + size > maxBytes )
			{
				var old = recent.First.Value;
				entries.Remove( old.Key );
				recent.RemoveFirst();
				bytes -= old.Bytes;
			}
			entries[key].Node = recent.AddLast( (key, size) );
			bytes += size;
		}
		return mesh;
	}

	internal static long BufferBytes( StaticMeshAsset mesh ) => mesh.BufferBytes();
}
