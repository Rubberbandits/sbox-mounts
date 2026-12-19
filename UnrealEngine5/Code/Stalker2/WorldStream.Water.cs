using Sandbox;
using Sandbox.Mounting;
using System;
using System.Collections.Generic;
using System.Linq;
using UnrealEngine5.Base;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

public sealed partial class WorldStream
{
	GameObject waterRoot;
	readonly Dictionary<WorldWater, GameObject> waterBodies = [];
	readonly Queue<WorldWater> pendingWater = [];

	void SyncWater( WorldWindow window )
	{
		// One native volume per surface even where several players' regions overlap.
		var wanted = new Dictionary<WorldWater, float>();
		void Include( WorldWindow area, WorldRequest request, bool visual )
		{
			var focus = UnrealSpace.Position( request.CentreCm );
			foreach ( var water in area.Water )
			{
				if ( !visual && !water.Native ) continue;
				float distance = water.DistanceSquared( focus );
				if ( !wanted.TryGetValue( water, out float old ) || distance < old ) wanted[water] = distance;
			}
		}

		if ( server?.Plan is { } plan )
		{
			for ( int i = 0; i < plan.Windows.Length; ++i )
				Include( plan.Windows[i], plan.Focus[i].Request, plan.Focus[i].Visual );
		}
		else if ( window.Request is { } request ) Include( window, request, true );

		foreach ( var key in waterBodies.Keys.ToArray() )
		{
			if ( wanted.ContainsKey( key ) && waterBodies[key].IsValid() ) continue;
			Retire( waterBodies[key] );
			waterBodies.Remove( key );
		}
		pendingWater.Clear();
		foreach ( var item in wanted.OrderBy( kv => kv.Value ) )
			if ( !waterBodies.ContainsKey( item.Key ) ) pendingWater.Enqueue( item.Key );
	}

	void PumpWater()
	{
		// Trigger registration and surface creation must run on the scene thread.
		for ( int i = 0; i < 4 && pendingWater.TryDequeue( out var water ); ++i )
		{
			if ( !waterRoot.IsValid() ) waterRoot = Folder( "Water" );
			var go = Container( System.IO.Path.GetFileName( water.Material ), waterRoot );
			try
			{
				if ( water.Native )
				{
					go.WorldTransform = Local( water.World );
					var body = go.AddComponent<WaterBody>();
					body.Ocean = false;
					body.Size = water.Size;
					// The cooked planes have no bottom. Use the engine's water prefab depth.
					body.Depth = 512;
					body.Waves = false;
					if ( !Application.IsDedicatedServer )
					{
						// Rendering failures must leave the native fluid volume intact.
						try { ApplyWaterMaterial( go, body, water ); }
						catch ( Exception ex ) { Report( $"Water {water.Material}: {ex.Message}" ); }
					}
				}
				else
				{
					// A rectangular trigger here would extend past the shoreline.
					var pose = UnrealSpace.ResolveScale( water.World, out bool mirror );
					go.WorldTransform = Local( pose );
					WaterRenderer( go, WaterModel( water.VisualMesh, mirror ),
						WaterMaterial( water.Material, MaterialLoader.Profile( WorldLod.Native ).Material ) );
				}
				go.Enabled = true;
				waterBodies.Add( water, go );
			}
			catch ( Exception ex )
			{
				Retire( go );
				Report( $"Water {water.Material}: {ex.Message}" );
				if ( server?.Plan is { } plan )
					for ( int j = 0; j < plan.Windows.Length; ++j )
						if ( plan.Windows[j].Water.Contains( water ) ) server.Progress[j].Warning ??= ex.Message;
			}
		}
	}

	static Material WaterMaterial( string path, string child )
	{
		string uri = "mount://stalker2/" + AssetRegistry.PathFor( ResourceType.Material, path ) + "/" + child;
		return Material.Load( uri ) is { IsValid: true, IsError: false } material ? material : throw new InvalidOperationException( uri );
	}

	static Model WaterModel( string path, bool mirror )
	{
		string uri = "mount://stalker2/" + AssetRegistry.PathFor( ResourceType.Model, path );
		var model = Model.Load( uri + StaticMeshLoader.WorldSuffix( mirror, null, WorldLod.Native ) );
		return model is { IsError: false } ? model : throw new InvalidOperationException( uri );
	}

	static void WaterRenderer( GameObject go, Model model, Material material )
	{
		var renderer = go.AddComponent<ModelRenderer>();
		renderer.Model = model;
		renderer.MaterialOverride = material;
		renderer.RenderType = ModelRenderer.ShadowRenderType.Off;
	}

	void ApplyWaterMaterial( GameObject go, WaterBody body, WorldWater water )
	{
		var data = catalog.Water.Material( water.Material ) ?? throw new InvalidOperationException( "Missing Single Layer Water inputs" );
		body.Material = WaterMaterial( water.Material, MaterialLoader.BodyName );
		body.UnderwaterFogAttenuationDistance = MaterialLoader.WaterDepth( data );
		if ( !data.HasLayer ) return;

		// Native water has a normal input but no advected albedo or rain masks.
		// Scale one plane to the merged footprint, with no additional collider.
		const string plane = "/Game/_Stalker_2/Materials/Material_Water/Plane_Water/SM_water_plane_1x1_01";
		var model = WaterModel( plane, false );
		var material = WaterMaterial( water.Material, MaterialLoader.LayerName );
		var size = model.Bounds.Size;
		if ( !UnrealSpace.Finite( size ) || size.x <= 0 || size.y <= 0 )
			throw new InvalidOperationException( $"Invalid water plane bounds for {plane}" );
		var layer = Container( "Water surface layer", go );
		layer.LocalScale = new Vector3( water.Size.x / size.x, water.Size.y / size.y, 1 );
		layer.LocalPosition = Vector3.Up * 0.05f;
		WaterRenderer( layer, model, material );
		layer.Enabled = true;
	}

	void ResetWater()
	{
		pendingWater.Clear();
		waterBodies.Clear();
		Retire( waterRoot );
		waterRoot = null;
	}
}
