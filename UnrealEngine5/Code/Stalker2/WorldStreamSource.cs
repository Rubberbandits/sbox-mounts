using Sandbox;
using System;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>Which part of the world may use this scene-local source.</summary>
public enum WorldStreamSourceMode
{
	/// <summary>Compete for the visual window and retain physics on the host.</summary>
	Automatic,
	/// <summary>Only contribute while selected for local rendering, e.g. a preview anchor.</summary>
	LocalOnly,
	/// <summary>Keep simulation active on the server without taking the visual window.</summary>
	ServerOnly
}

/// <summary>Drives one local WorldMap_WP window from a scene object or a fixed
/// world position. The source never moves the camera or its owning GameObject.</summary>
[Title( "STALKER 2 World Stream Source" ), Category( "World" )]
public sealed class WorldStreamSource : Component, Component.ExecuteInEditor
{
	[Property] public WorldStreamSourceMode Mode { get; set; }

	/// <summary>Higher priority wins automatic selection. A pinned source takes precedence.</summary>
	[Property] public int Priority { get; set; }

	/// <summary>Follow this object instead of the source's own transform.</summary>
	[Property]
	public GameObject Target
	{
		get => target;
		set
		{
			target = value;
			fixedPosition = null;
		}
	}

	/// <summary>Allow the standalone map's default source to follow the editor viewport during editing.</summary>
	[Property] public bool PreviewFromEditorCamera { get; set; }

	GameObject target;
	Vector3? fixedPosition;

	/// <summary>Hold the window at a scene world position, in s&amp;box units, until retargeted.</summary>
	public void SetPosition( Vector3 position )
	{
		target = null;
		fixedPosition = position;
	}

	/// <summary>Follow an object in this scene, for example the local pawn after spawn.</summary>
	public void Follow( GameObject gameObject ) => Target = gameObject;

	/// <summary>Clear the fixed position or target and use this object's transform again.</summary>
	public void UseTransform() => Target = null;

	/// <summary>Current world point, or null if unavailable. Readable through Game.TypeLibrary.</summary>
	public Vector3? ResolvedPosition => TryGetPosition( out var position ) ? position : null;

	internal bool PreviewViewport => PreviewFromEditorCamera && target is null && !fixedPosition.HasValue;
	// Previously saved generated scenes have no Mode. Their preview marker
	// must not keep the starting village simulated after everyone has left.
	internal bool ServerInterest => Mode == WorldStreamSourceMode.ServerOnly ||
		Mode == WorldStreamSourceMode.Automatic && !PreviewViewport;

	// Scene component enumeration order can change while streaming creates objects.
	internal static bool Precedes( int priority, Guid id, int otherPriority, Guid otherId ) =>
		priority > otherPriority || priority == otherPriority && id.CompareTo( otherId ) < 0;

	/// <summary>Resolve on the scene thread. A lost target cannot silently redirect streaming to the origin.</summary>
	public bool TryGetPosition( out Vector3 position )
	{
		position = default;
		if ( !this.IsValid() || !Active ) return false;
		if ( target is not null && (!target.IsValid() || !target.Active || target.Scene != Scene) ) return false;
		position = fixedPosition ?? (target ?? GameObject).WorldPosition;
		return UnrealSpace.Finite( position ) && UnrealSpace.Finite( WorldRequest.ToUnreal( position ) );
	}
}
