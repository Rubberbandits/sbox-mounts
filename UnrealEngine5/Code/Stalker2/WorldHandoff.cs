using System.Collections.Generic;
using UnrealEngine5.Base;
using Batch = UnrealEngine5.Stalker2.WorldWindow.Batch;
using BatchKey = UnrealEngine5.Stalker2.WorldWindow.BatchKey;
using Source = UnrealEngine5.Stalker2.WorldWindow.Source;

namespace UnrealEngine5.Stalker2;

/// <summary>Swap the visuals for a source cell as a unit. Physics never
/// participates. Replanning discards staged work that is no longer wanted.</summary>
internal sealed class WorldHandoff
{
	internal sealed class Swap( bool outgoingProxy )
	{
		public readonly bool OutgoingProxy = outgoingProxy;
		public readonly HashSet<BatchKey> Outgoing = [];
		public readonly List<BatchKey> Incoming = [];
		public readonly HashSet<BatchKey> Waiting = [];
	}

	readonly Dictionary<Source, Swap> swaps = [];
	readonly HashSet<BatchKey> first = [];
	public int Pending { get; private set; }

	// Use a shell only for a source with no existing visuals. An existing
	// proxy already participates in the normal handoff on the next read.
	public static List<Batch> ColdPreviews( List<Batch> candidates, IEnumerable<BatchKey> wanted,
		IEnumerable<BatchKey> active, IReadOnlySet<Source> failed, BatchKey? pending )
	{
		var previews = new List<Batch>();
		if ( candidates.Count == 0 ) return previews;
		var cold = new HashSet<Source>();
		var resident = new HashSet<BatchKey>();
		foreach ( var key in wanted )
			if ( key.VisualSource is { } source && !WorldHlod.IsProxy( key.Mesh ) ) cold.Add( source );
		foreach ( var key in active )
		{
			if ( key.VisualSource is not { } source ) continue;
			// A worker read may finish between two actors of the same shell.
			// Preserve its in-flight siblings until detail placement starts.
			if ( WorldHlod.IsProxy( key.Mesh ) ) resident.Add( key );
			else cold.Remove( source );
		}
		if ( pending?.VisualSource is { } loading && !WorldHlod.IsProxy( pending.Value.Mesh ) ) cold.Remove( loading );
		foreach ( var preview in candidates )
			if ( preview.Key.VisualSource is { } source && cold.Contains( source ) &&
				!failed.Contains( source ) && !resident.Contains( preview.Key ) )
				previews.Add( preview with { Tier = WorldLod.Proxy, VisualOnly = true } );
		return previews;
	}

	public void Clear()
	{
		Pending = 0;
		swaps.Clear();
		first.Clear();
	}

	public void Reset( IEnumerable<BatchKey> wanted, IEnumerable<BatchKey> visibleDepartures )
	{
		Clear();
		foreach ( var key in visibleDepartures )
		{
			if ( key.VisualSource is not { } source ) continue;
			if ( !swaps.TryGetValue( source, out var swap ) ) swaps.Add( source, swap = new( WorldHlod.IsProxy( key.Mesh ) ) );
			swap.Outgoing.Add( key );
		}
		if ( swaps.Count == 0 ) return;
		foreach ( var key in wanted )
		{
			if ( key.VisualSource is not { } source || !swaps.TryGetValue( source, out var swap ) ) continue;
			bool proxy = WorldHlod.IsProxy( key.Mesh );
			if ( proxy == swap.OutgoingProxy ) continue;
			swap.Incoming.Add( key );
			if ( swap.Waiting.Add( key ) ) ++Pending;
			if ( proxy ) first.Add( key );
		}
	}

	public bool HasPriority => first.Count != 0;
	public bool Prioritize( BatchKey key ) => first.Contains( key );
	public bool Keep( BatchKey key ) => key.VisualSource is { } source && swaps.TryGetValue( source, out var swap )
		&& swap.Incoming.Count != 0 && swap.Outgoing.Contains( key );
	public bool Staging( BatchKey key ) => key.VisualSource is { } source && swaps.TryGetValue( source, out var swap )
		&& swap.Waiting.Contains( key );

	public Swap Ready( BatchKey key, bool failed = false )
	{
		if ( key.VisualSource is not { } source || !swaps.TryGetValue( source, out var swap ) ||
			!swap.Waiting.Remove( key ) ) return null;
		--Pending;
		// A bad detailed asset must not keep all its siblings hidden. If
		// nothing loaded, keep the outgoing proxy until the next window.
		if ( failed ) swap.Incoming.Remove( key );
		if ( swap.Waiting.Count != 0 ) return null;
		swaps.Remove( source );
		return swap.Incoming.Count != 0 ? swap : null;
	}
}
