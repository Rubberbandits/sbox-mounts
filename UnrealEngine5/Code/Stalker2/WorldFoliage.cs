using Sandbox;
using System;
using System.Collections.Generic;
using UnrealEngine5.Base;

namespace UnrealEngine5.Stalker2;

// The window already supplies authored poses. Publish the same native instance
// batches as Clutter directly, so a new window never empties a live tile while
// waiting for the grid's generation queue. Each world owns its own batches.
internal sealed class WorldFoliage( SceneWorld world, Model model, bool grass )
{
	readonly bool casts = StaticMeshLoader.CastsShadows( model );
	SceneModelInstances shadowed, unshadowed;
	Transform[] poses = [], split = [];
	bool[] shadowMask = [];

	internal void Replace( Transform[] replacement, GrassShadowFocus focus )
	{
		poses = replacement;
		if ( !grass || !casts )
		{
			Publish( ref shadowed, poses, casts );
			return;
		}
		if ( split.Length < poses.Length )
		{
			split = new Transform[poses.Length];
			shadowMask = new bool[poses.Length];
		}
		UpdateShadows( focus, false );
	}

	internal void UpdateShadows( GrassShadowFocus focus, bool retain )
	{
		if ( !grass || !casts ) return;
		bool changed = !retain;
		for ( int i = 0; i < poses.Length; i++ )
		{
			bool next = focus.Casts( poses[i].Position, retain && shadowMask[i] );
			changed |= next != shadowMask[i];
			shadowMask[i] = next;
		}
		if ( !changed ) return;

		// Both lists are submitted in the same scene update. Each pose appears once.
		int front = 0, back = poses.Length;
		for ( int i = 0; i < poses.Length; i++ )
			split[shadowMask[i] ? front++ : --back] = poses[i];
		Publish( ref shadowed, split.AsSpan( 0, front ), true );
		Publish( ref unshadowed, split.AsSpan( back, poses.Length - back ), false );
	}

	void Publish( ref SceneModelInstances draw, ReadOnlySpan<Transform> items, bool shadows )
	{
		if ( items.IsEmpty )
		{
			Delete( ref draw );
			return;
		}
		if ( !draw.IsValid() )
		{
			draw = new SceneModelInstances( world, model );
			draw.Flags.CastShadows = shadows;
		}
		draw.SetInstances( items );
	}

	static void Delete( ref SceneModelInstances draw )
	{
		if ( draw.IsValid() ) draw.Delete();
		draw = null;
	}

	internal void Clear()
	{
		Delete( ref shadowed );
		Delete( ref unshadowed );
	}
}

public sealed partial class WorldStream
{
	readonly Dictionary<WorldWindow.BatchKey, WorldFoliage> nativeFoliage = [];
	public int NativeFoliageGroups => nativeFoliage.Count;

	void SetNativeFoliage( WorldWindow.Batch batch, Model model, Transform[] poses )
	{
		if ( !nativeFoliage.TryGetValue( batch.Key, out var draws ) )
		{
			draws = new( Scene.SceneWorld, model, GrassShadowLayer.AppliesTo( batch.Mesh ) );
			nativeFoliage.Add( batch.Key, draws );
		}
		draws.Replace( poses, grassFocus );
	}

	void RemoveNativeFoliage( WorldWindow.BatchKey key )
	{
		if ( nativeFoliage.Remove( key, out var draws ) ) draws.Clear();
	}
}
