using Sandbox;
using Sandbox.Mounting;
using System;
using System.Linq;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Base;

internal sealed class LevelLoader( Func<UnrealScene> read ) : SceneLoader<GameMount>
{
	// Decorative meshes can have a visual LOD and no collision-enabled sections.
	internal static bool HasCollision( Model model ) => model?.Physics is { } physics && physics.Parts.Any();

	protected override void BuildScene()
	{
		var scene = read();
		foreach ( var tile in scene.Terrains )
		{
			string uri = $"mount://{Host.Ident}/terrain/{tile.Path}.terrain";
			var storage = GameResource.Load<TerrainStorage>( uri );
			if ( storage == null ) throw new System.IO.InvalidDataException( $"Missing terrain {uri}." );
			var go = new GameObject( false, tile.Path ) { IsStatic = true, WorldPosition = tile.Origin };
			go.AddComponent<Terrain>().Storage = storage;
			go.Enabled = true;
		}
		foreach ( var instance in scene.Meshes )
		{
			var uri = Host.FindAsset( ResourceType.Model, instance.Mesh );
			if ( uri is null ) continue;
			var world = UnrealSpace.ResolveScale( instance.World, out bool mirrored );
			if ( mirrored ) uri += "/" + StaticMeshLoader.MirrorName;
			if ( Model.Load( uri ) is not { IsError: false } model ) continue;
			bool collision = instance.Collision && HasCollision( model );
			if ( instance.HideRenderer && !collision ) continue;

			var go = new GameObject( true, instance.Name ) { IsStatic = true, WorldTransform = world };
			if ( !instance.HideRenderer ) go.AddComponent<ModelRenderer>().Model = model;
			if ( collision )
			{
				var collider = go.AddComponent<ModelCollider>();
				collider.Model = model;
				collider.Static = true;
			}
		}

		foreach ( var source in scene.Lights )
			CreateLight( source );
	}

	internal static GameObject CreateLight( UnrealLight source )
	{
		var color = source.LightColor();
		if ( color == Color.Black ) return null;
		var go = new GameObject( true, source.Name )
		{
			IsStatic = true,
			WorldTransform = new( source.World.Position, source.World.Rotation )
		};
		float radius = Math.Max( 0, source.RadiusCm ) * UnrealSpace.InchesPerCm;
		switch ( source.Kind )
		{
			case LightKind.Point:
				var point = go.AddComponent<PointLight>();
				point.LightColor = color;
				point.Temperature = source.Temperature;
				point.Shadows = source.Shadows;
				point.Radius = radius;
				break;
			case LightKind.Spot:
				var spot = go.AddComponent<SpotLight>();
				spot.LightColor = color;
				spot.Temperature = source.Temperature;
				spot.Shadows = source.Shadows;
				spot.Radius = radius;
				spot.ConeOuter = Math.Clamp( source.OuterCone, 0.1f, 90f );
				spot.ConeInner = Math.Clamp( source.InnerCone, 0f, spot.ConeOuter );
				break;
			case LightKind.Directional:
				var sun = go.AddComponent<DirectionalLight>();
				sun.LightColor = color;
				sun.Shadows = source.Shadows;
				break;
		}
		return go;
	}
}
