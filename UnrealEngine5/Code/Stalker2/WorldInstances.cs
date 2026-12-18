using Sandbox;
using System;
using UnrealEngine5.Base;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>A cell's contribution to the visible static geometry in one world stream.</summary>
[Hide]
public sealed class WorldInstances : Component
{
	WorldRenderRegistry registry;
	internal Model Model { get; private set; }
	internal Transform[] Poses { get; private set; }
	internal WorldWindow.Source? Architecture { get; private set; }
	internal WorldLod Tier { get; private set; }
	bool registered;

	/// <summary>Live placements, excluding groups staged for a sector handoff.</summary>
	public int InstanceCount => registered ? Poses.Length : 0;

	// A local batch may be too small for instancing on its own. It still
	// contributes to the total for its model across all committed cells.
	internal const int MinimumInstances = 4;
	internal static bool Eligible( WorldWindow.Batch batch ) => EligibleCount( batch ) > 0;
	internal static int EligibleCount( WorldWindow.Batch batch )
	{
		int count = CandidateCount( batch );
		return count >= MinimumInstances ? count : 0;
	}

	// SceneModelInstances cannot carry render attributes. Column zero is
	// already baked into the material preview. Keep those copies and all
	// unpainted copies in the native group even in mixed actor packs.
	internal static bool CanShare( MeshPlacement item ) => item.MetalPaintIndex is not > 0 &&
		!item.WindowPaintIndex.HasValue && item.RoadCurves == null && !item.HideRenderer;

	internal static int CandidateCount( WorldWindow.Batch batch )
	{
		if ( (!batch.Cell.HasValue && !(batch.VisualOnly && batch.Cluster.HasValue)) ||
			batch.Clutter || batch.PhysicsOnly || batch.Items is not { Length: > 0 } ||
			batch.Mesh == WorldCables.Path || WorldHlod.IsProxy( batch.Mesh ) ) return 0;
		int count = 0;
		foreach ( var item in batch.Items )
			if ( CanShare( item ) ) count++;
		return count;
	}

	// One blended draw, even on a distant LOD, disqualifies the entire model.
	// Check our runtime shader features as well as the engine material flags.
	internal static bool Supports( Model model )
	{
		if ( model is not { IsValid: true, IsError: false, BoneCount: 0 } ) return false;
		var materials = model.Materials;
		if ( materials.IsDefaultOrEmpty ) return false;
		foreach ( var m in materials )
			if ( m is not { IsValid: true, IsError: false } || m.Flags.IsTranslucent || m.Flags.IsSky ||
				m.GetFeature( "F_TRANSLUCENT" ) > 0 || m.GetFeature( "F_ADDITIVE" ) > 0 ) return false;
		return true;
	}

	// Inactive groups stage data only. A handoff activates the incoming
	// contributions and removes the outgoing ones before publishing poses.
	internal static bool Attach( GameObject group, Model model, Transform[] poses, WorldRenderRegistry registry, WorldWindow.Batch batch )
	{
		if ( !group.IsValid() || group.Active || group.Scene.IsEditor || poses is not { Length: > 0 } ) return false;
		WorldInstances owner = null;
		try
		{
			owner = group.AddComponent<WorldInstances>();
			owner.Model = model;
			owner.Poses = poses;
			owner.registry = registry;
			owner.Tier = batch.Tier;
			if ( batch.VisualOnly && batch.Items.Length < MinimumInstances && poses.Length == batch.Items.Length &&
				Array.TrueForAll( batch.Items, p => p.PrefabId == null && p.MetalPaintIndex == null ) &&
				batch.Tier is WorldLod.Mid or WorldLod.Far && batch.Mesh.Contains( "/architecture/", StringComparison.OrdinalIgnoreCase ) )
				owner.Architecture = batch.Key.VisualSource;
			return true;
		}
		catch ( Exception ex )
		{
			if ( owner.IsValid() )
			{
				owner.Release();
				owner.Destroy();
			}
			Log.Warning( $"WorldMap_WP could not instance {model.Name}: {ex.Message}" );
			return false;
		}
	}

	protected override void OnEnabled()
	{
		if ( registry != null && !registered ) registered = registry.Add( this );
	}

	void Release()
	{
		if ( !registered ) return;
		registered = false;
		registry.Remove( this );
	}

	protected override void OnDisabled() => Release();

	protected override void OnDestroy()
	{
		Release();
		Poses = null;
		Model = null;
		registry = null;
	}
}
