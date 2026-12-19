using System;
using Sandbox;

namespace UnrealEngine5.Stalker2;

/// <summary>A scene-thread snapshot of a local WorldStream at one scene position.
/// The default value represents a stopped stream. Counts refer to the applied window.</summary>
[Library( "ue5.worldstreamingstatus" )]
public readonly record struct WorldStreamingStatus
{
	public bool IsRunning { get; internal init; }
	public bool HasWindow { get; internal init; }
	public bool CoversPosition { get; internal init; }
	/// <summary>The landscape tile containing the point has active terrain storage.
	/// A game must still trace for solid ground at the desired height.</summary>
	public bool HasTerrain { get; internal init; }
	/// <summary>Whether the stream is configured to create static mesh colliders.</summary>
	public bool CollisionEnabled { get; internal init; }
	/// <summary>The queried region supplies server simulation without a visual window.</summary>
	public bool PhysicsOnly { get; internal init; }
	/// <summary>No usable source is driving this window.</summary>
	public bool WaitingForSource { get; internal init; }
	/// <summary>Only set when a legacy map needs a camera and none is available.</summary>
	public bool WaitingForCamera { get; internal init; }
	public bool Reading { get; internal init; }
	public bool Updating { get; internal init; }
	public int PendingTerrain { get; internal init; }
	/// <summary>Resident groups, including partial placements and outgoing visuals.</summary>
	public int Active { get; internal init; }
	public int Queued { get; internal init; }
	public bool Loading { get; internal init; }
	public bool Placing { get; internal init; }
	public int PendingDecals { get; internal init; }
	public int PendingAudio { get; internal init; }
	/// <summary>Prefab creations waiting for the scene thread in this region.</summary>
	public int PendingPrefabs { get; internal init; }
	/// <summary>Water surfaces awaiting creation in this region.</summary>
	public int PendingWater { get; internal init; }
	/// <summary>Incoming batches still needed for visual swaps, already included in model work.</summary>
	public int PendingHandoffs { get; internal init; }
	public int TotalBatches { get; internal init; }
	/// <summary>Queued plus the current batch, excluding a superseded model read still draining.</summary>
	public int PendingBatches { get; internal init; }
	public int FailedBatches { get; internal init; }
	public int CompletedBatches => Math.Max( 0, TotalBatches - PendingBatches - FailedBatches );

	/// <summary>Blocking failure, including an unsuccessful read with an older window still visible.</summary>
	public string Failure { get; internal init; }
	/// <summary>First skipped asset or recoverable fallback in this window, if any.</summary>
	public string Warning { get; internal init; }

	public bool HasPendingWork => Updating || Reading || PendingTerrain != 0 || Queued != 0 || PendingBatches != 0 ||
		Loading || Placing || PendingHandoffs != 0 || PendingDecals != 0 || PendingAudio != 0 || PendingPrefabs != 0 || PendingWater != 0;
	/// <summary>Mount work is finished for the point. This does not check physics or GPU uploads.</summary>
	public bool Settled => IsRunning && HasWindow && CoversPosition && !WaitingForSource && !WaitingForCamera &&
		Failure == null && !HasPendingWork;
	public bool ReadyForGroundCheck => Settled && HasTerrain;
	/// <summary>Estimated model batch progress. Only a settled window can report 100.</summary>
	public int Percent => !IsRunning || !HasWindow || !CoversPosition || WaitingForSource ? 0 : Settled ? 100 :
		Math.Min( 99, (int)(100L * CompletedBatches / Math.Max( 1, TotalBatches )) );
}
