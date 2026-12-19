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
						body.Material = Material.Load( WaterMaterial( water.Material ) );
				}
				else
				{
					// A rectangular trigger here would extend past the shoreline.
					var pose = UnrealSpace.ResolveScale( water.World, out bool mirror );
					go.WorldTransform = Local( pose );
					string uri = "mount://stalker2/" + AssetRegistry.PathFor( ResourceType.Model, water.VisualMesh );
					var model = Model.Load( uri + StaticMeshLoader.WorldSuffix( mirror, null, WorldLod.Native ) );
					if ( model is not { IsError: false } ) throw new InvalidOperationException( water.VisualMesh );
					var renderer = go.AddComponent<ModelRenderer>();
					renderer.Model = model;
					renderer.MaterialOverride = Material.Load( "materials/water/water_canal.vmat" );
					renderer.RenderType = ModelRenderer.ShadowRenderType.Off;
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

	static string WaterMaterial( string path ) => System.IO.Path.GetFileName( path ) switch
	{
		"MI_Water_Swamp_01" or "MI_Water_Chemical_01" => "materials/water/green.water.vmat",
		"MI_Water_River_01" => "materials/water/water.vmat",
		_ => "materials/water/dark.water.vmat"
	};

	void ResetWater()
	{
		pendingWater.Clear();
		waterBodies.Clear();
		Retire( waterRoot );
		waterRoot = null;
	}
}
