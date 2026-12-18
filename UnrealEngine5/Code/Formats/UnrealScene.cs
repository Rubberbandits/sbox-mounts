using System;
using System.Collections.Generic;

namespace UnrealEngine5.Formats;

/// <summary>Resolved world-space components. Convert UE transforms with UnrealSpace before adding them.</summary>
internal sealed class UnrealScene
{
	public List<MeshPlacement> Meshes { get; } = [];
	public List<UnrealLight> Lights { get; } = [];
	public List<TerrainPlacement> Terrains { get; } = [];
}

internal sealed record TerrainPlacement( string Path, Vector3 Origin );
internal sealed record MeshPlacement( string Name, string Mesh, Transform World, bool Collision = true, bool Clutter = false, string Materials = null, Vector3[][] RoadCurves = null )
{
	// Collision-only helpers still need the authored model and transform.
	public bool HideRenderer { get; init; }
	public byte? WindowPaintIndex { get; init; }
	public byte? MetalPaintIndex { get; init; }
	// Set only when a cooked attachment chain leads to this explicit prefab actor.
	public string PrefabId { get; init; }
}
internal enum LightKind { Point, Spot, Directional }
internal enum LightUnits { Unitless, Candela, Lumens, EV, Lux }

internal sealed record UnrealLight( string Name, LightKind Kind, Transform World, Color Color,
	float Intensity, LightUnits Units, float RadiusCm = 1000, float InnerCone = 0, float OuterCone = 44, bool Shadows = true,
	float Temperature = 6500 )
{
	// Adapted from Braxnet's ue_export.light_candela and ScenePrefabBuilder.LightColor.
	// Compress physical intensity into a usable HDR range without UE's auto-exposure.
	public Color LightColor()
	{
		if ( !float.IsFinite( Intensity ) || (Units != LightUnits.EV && Intensity <= 0) ) return Color.Black;
		float brightness;
		if ( Kind == LightKind.Directional )
			brightness = Math.Clamp( MathF.Sqrt( Intensity / 5f ), 0.5f, 2.5f );
		else if ( Units == LightUnits.Unitless )
			brightness = Math.Clamp( MathF.Sqrt( Intensity / 5000f ), 0.05f, 2f );
		else
		{
			float cosine = Kind == LightKind.Spot ? MathF.Cos( Math.Clamp( OuterCone, 0.1f, 90 ) * MathF.PI / 180f ) : -1;
			float candela = Units switch
			{
				LightUnits.Lumens => Intensity / (2 * MathF.PI * (1 - cosine)),
				LightUnits.EV => MathF.Pow( 2, Intensity ),
				_ => Intensity
			};
			brightness = Math.Clamp( MathF.Sqrt( candela / 1000f ), 0.05f, 2f );
		}
		return new( Color.r * brightness, Color.g * brightness, Color.b * brightness, 1 );
	}
}
