using System;

namespace UnrealEngine5.Stalker2;

/// <summary>Only the hidden instances of these guides are authoring or collision shapes.</summary>
internal static class WorldVisibility
{
	internal const string Steps = "/Game/_STALKER2/GameDesign/SM_CubeForPlayerSteps";
	internal const string DebugCube = "/Game/_Stalker_2/Temporary_objects/DebugMeshes/SM_ErrorCube";
	internal const string InteractionCube = "/Game/OLD_Stalker/Meshes/GamedataObjects/game_designers/cube";
	internal const string InteractionMaterial = "/Game/_STALKER2/GameDesign/InteractiveObjects/Test_Sender_Receiver/Materials/MI_InteractObject";
	internal const string Ambient = "/Game/light/Meshes/EmissiveBP/";
	const string DemoCube = "/Game/GameLite/WeaponFOV/Demo/Environment/Meshes/1M_Cube";

	// Keep the model for an explicitly hidden movement or debug shape.
	// The component's normal collision settings still determine its physics.
	internal static bool CollisionOnly( in StaticPart part ) => part.HiddenInGame && part.Collision &&
		part.Mesh is Steps or DebugCube or DemoCube;

	internal static bool Suppress( in StaticPart part, Func<string, ulong> materialId )
	{
		if ( !part.HiddenInGame || part.Collision || part.Mesh == null ) return false;
		if ( part.Mesh is Steps or DebugCube or DemoCube ) return true;
		if ( part.Mesh == InteractionCube )
			return part.Materials is [not 0] && part.Materials[0] == materialId?.Invoke( InteractionMaterial );

		// These BP_L_AmbientLight meshes are colored by primitive data for
		// indirect lighting. Do not hide an explicitly repainted instance.
		if ( part.Mesh.StartsWith( Ambient, StringComparison.OrdinalIgnoreCase ) )
			return (part.Materials is null or []) && part.Mesh[Ambient.Length..] is
				"SM_EmPlane_2x2" or "SM_EmPlane_4x4" or "SM_EmPlane_4x8" or "SM_EmPlane_4x16" or
				"SM_EmCube_2x2" or "SM_EmCube_4x4" or "SM_EmCube_4x8" or "SM_EmCube_4x16" or
				"SM_Sphere_100" or "SM_Sphere_200" or "SM_Sphere_400";

		// Valve handles, rain restriction bounds and spline effect guides.
		return (part.Mesh is "/Engine/BasicShapes/Sphere" or "/Engine/BasicShapes/Cylinder" or
			"/Engine/BasicShapes/Cube" or "/Game/RubbleAndDebris/Demo/Demo/SampleSphere_Mesh") &&
			(part.Materials is null or [] or [0] || part.Materials is [var id] &&
				id == materialId?.Invoke( "/Engine/BasicShapes/BasicShapeMaterial" ));
	}
}
