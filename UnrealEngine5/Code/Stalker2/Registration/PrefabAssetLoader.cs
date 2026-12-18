using Sandbox;
using Sandbox.Mounting;
using System;
using System.Collections.Generic;
using System.Linq;
using UnrealEngine5.Archives;
using UnrealEngine5.Base;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>Read mesh and projected decal fields in the Prefabricator asset's embedded T3D map.</summary>
internal sealed class PrefabAssetLoader( Catalog catalog, IoChunk chunk ) : MountedPrefab
{
	protected override string Description => "Unreal prefab with nested assemblies, static meshes, slot materials and projected decals.";

	public static List<MeshPlacement> Read( Catalog catalog, IoChunk chunk, List<WorldDecal> decals = null )
	{
		var items = new List<MeshPlacement>();
		PrefabLayout.Read( catalog, chunk ).Collect( items, decals );
		return items;
	}

	internal static List<MeshPlacement> Parse( string text, Func<string, string> resolveMesh, Func<string, ulong> materialId, List<WorldDecal> decals = null )
	{
		var items = new List<MeshPlacement>();
		PrefabLayout.Parse( new( "", null, text ), resolveMesh, materialId ).Collect( items, decals );
		return items;
	}

	protected override void Populate( GameObject root )
	{
		var layout = PrefabLayout.Read( catalog, chunk );
		if ( Populate( root, layout, !layout.IsTruncated ) ) return;
		// Preserve empty audio/Blueprint identity markers only when the
		// enclosing prefab has actual content for the native builder.
		foreach ( var child in root.Children.ToArray() ) child.Destroy();
	}

	bool Populate( GameObject root, PrefabLayout group, bool keepMarkers )
	{
		bool hasContent = false;
		var identity = root.AddComponent<WorldPrefabIdentity>();
		identity.SourcePackage = group.SourcePackage;
		identity.ActorName = group.ActorName;
		identity.ActorLabel = group.ActorLabel;
		identity.DefinitionId = group.DefinitionId;
		identity.IsTruncated = group.IsTruncated;
		identity.FamilyId = group.FamilyId;
		identity.MemberId = group.MemberId;

		// T3D writes expanded actors in the enclosing prefab's frame, even
		// when ParentActor names a nested prefab. Rebase exactly once here.
		var frame = group.Frame;
		foreach ( var item in group.Meshes )
		{
			var local = frame.ToLocal( UnrealSpace.ResolveScale( item.World, out bool mirror ) );
			var uri = Host.FindAsset( ResourceType.Model, item.Mesh );
			if ( uri == null ) continue;
			var model = Model.Load( uri + Base.StaticMeshLoader.WorldSuffix( mirror, item.Materials ) );
			if ( model is not { IsError: false } ) continue;
			var child = new GameObject( root, true, item.Name ) { LocalTransform = local };
			child.AddComponent<ModelRenderer>().Model = model;
			hasContent = true;
			if ( item.Collision && LevelLoader.HasCollision( model ) )
				child.AddComponent<ModelCollider>().Model = model;
		}
		foreach ( var decal in group.Decals )
		{
			var child = new GameObject( root, false, System.IO.Path.GetFileName( decal.Material ) ) { LocalTransform = frame.ToLocal( decal.Pose ) };
			if ( decal.Attach( child, Host.FindAsset( ResourceType.Material, decal.Material ) ) )
			{
				child.Enabled = true;
				hasContent = true;
			}
			else child.Destroy();
		}
		foreach ( var nested in group.Children )
		{
			var child = new GameObject( root, false, System.IO.Path.GetFileName( nested.SourcePackage ) ) { LocalTransform = frame.ToLocal( nested.Frame ) };
			bool populated = Populate( child, nested, keepMarkers );
			hasContent |= populated;
			if ( !populated && !keepMarkers ) child.Destroy();
			else child.Enabled = true;
		}
		return hasContent;
	}
}

