using Sandbox;
using System.Collections.Generic;
using UnrealEngine5.Base;

namespace UnrealEngine5.Stalker2;

public sealed partial class WorldStream
{
	// Keep one native draw per batch. Only a change to authored placements
	// needs a new upload. Borealis culls shadow casters for each view.
	readonly Dictionary<WorldWindow.BatchKey, SceneModelInstances> nativeFoliage = [];
	public int NativeFoliageGroups => nativeFoliage.Count;

	internal static SceneModelInstances CreateFoliageBatch( SceneWorld world, Model model )
	{
		var draw = new SceneModelInstances( world, model );
		draw.Flags.CastShadows = StaticMeshLoader.CastsShadows( model );
		return draw;
	}

	void SetNativeFoliage( WorldWindow.Batch batch, Model model, Transform[] poses )
	{
		if ( !nativeFoliage.TryGetValue( batch.Key, out var draw ) || !draw.IsValid() )
			nativeFoliage[batch.Key] = draw = CreateFoliageBatch( Scene.SceneWorld, model );
		draw.SetInstances( poses );
	}

	void RemoveNativeFoliage( WorldWindow.BatchKey key )
	{
		if ( nativeFoliage.Remove( key, out var draw ) && draw.IsValid() ) draw.Delete();
	}
}
