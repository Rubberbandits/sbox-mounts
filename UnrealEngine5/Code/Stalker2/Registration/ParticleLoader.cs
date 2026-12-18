using Sandbox;
using Sandbox.Mounting;
using System;
using System.Collections.Generic;
using UnrealEngine5.Archives;
using UnrealEngine5.Base;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

internal abstract class MountedPrefab : ResourceLoader<Base.GameMount>
{
	PrefabFile prefab;
	protected abstract string Description { get; }
	protected abstract void Populate( GameObject root );

	protected override object Load()
	{
		string title = System.IO.Path.GetFileNameWithoutExtension( Path );
		bool empty;
		var builder = new PrefabBuilder().WithName( Path ).WithMetadata( "Title", title )
			.WithMetadata( "Description", Description );
		using ( builder.Scope() )
		{
			var root = new GameObject( false, title );
			Populate( root );
			empty = root.Children.Count == 0;
			root.Enabled = true;
		}
		prefab = builder.Create();
		if ( empty )
		{
			PrefabBuilder.Destroy( prefab );
			prefab = null;
			Log.Warning( $"{Path} has no supported components in the installed cook." );
		}
		return prefab;
	}

	protected override void Shutdown()
	{
		PrefabBuilder.Destroy( prefab );
		prefab = null;
		base.Shutdown();
	}
}

internal sealed class ParticleLoader( Catalog catalog, IoChunk chunk ) : MountedPrefab
{
	readonly Lazy<EffectLayer[]> layers = new( () => Effects.Read( catalog, chunk ) );
	protected override string Description => "Cooked Unreal renderer bindings with editable s&box emitter timing and motion estimates.";

	UnrealMaterial MaterialFor( EffectLayer layer ) =>
		layer.Material == null ? null : catalog.Material( catalog.Assets[layer.Material].Chunk );

	protected override ResourceLoader ResolveChild( string name, out ResourceType type )
	{
		type = ResourceType.GameResource;
		if ( !name.EndsWith( ".sprite", StringComparison.OrdinalIgnoreCase ) ||
			 !int.TryParse( name[..^7], out int i ) || (uint)i >= layers.Value.Length ) return null;
		var layer = layers.Value[i];
		if ( layer.Kind != RendererKind.Sprite ) return null;
		return new SpriteLoader( catalog, () => Effects.Sheet( catalog, layer, MaterialFor( layer ) ) );
	}

	protected override void Populate( GameObject root )
	{
		var sprites = new Dictionary<(string, int, int), Sprite>();
		int lights = 0;
		for ( int i = 0; i < layers.Value.Length; i++ )
		{
			var layer = layers.Value[i];
			if ( layer.Kind == RendererKind.Light && ++lights > 4 ) continue;
			var node = new GameObject( root, true, layer.Name );
			var fx = node.AddComponent<ParticleEffect>();
			var emitter = node.AddComponent<ParticleSphereEmitter>();
			var data = MaterialFor( layer );
			bool hot = Configure( node, fx, emitter, layer, data );
			switch ( layer.Kind )
			{
				case RendererKind.Sprite:
					var key = (layer.Material, layer.Columns, layer.Rows);
					if ( !sprites.TryGetValue( key, out var sprite ) )
						sprites[key] = sprite = GameResource.Load<Sprite>( $"{Path}/{i}.sprite" );
					var renderer = node.AddComponent<ParticleSpriteRenderer>();
					renderer.Sprite = sprite;
					renderer.FaceVelocity = Effects.Shape( layer.Material ) == ParticleShape.Spark;
					renderer.Additive = hot || data?.ParticleShape is 1 or 2 || data?.Blend == Formats.BlendMode.Additive;
					renderer.Lighting = !renderer.Additive;
					renderer.Shadows = false;
					break;
				case RendererKind.Mesh:
					var models = node.AddComponent<ParticleModelRenderer>();
					models.Choices = [];
					foreach ( string model in layer.Models )
					{
						string uri = Host.FindAsset( ResourceType.Model, model );
						if ( uri != null && Model.Load( uri ) is { IsError: false } loaded )
							models.Choices.Add( new() { Model = loaded } );
					}
					if ( Host.FindAsset( ResourceType.Material, layer.Material ) is string mat )
						models.MaterialOverride = Material.Load( mat );
					models.CastShadows = false;
					break;
				case RendererKind.Light:
					var light = node.AddComponent<ParticleLightRenderer>();
					light.MaximumLights = 1;
					light.Brightness = 0.6f;
					light.CastShadows = false;
					light.UseParticleColor = true;
					break;
				case RendererKind.Ribbon:
					var trail = node.AddComponent<ParticleTrailRenderer>();
					trail.LifeTime = 0.35f;
					trail.MaxPoints = 24;
					trail.TintFromParticle = true;
					trail.CastShadows = false;
					break;
			}
		}
	}

	// UE VM instructions and dynamic input bindings are not portable. Keep the
	// approximation explicit and local to the editable native components.
	static bool Configure( GameObject node, ParticleEffect fx, ParticleSphereEmitter emitter, EffectLayer layer, UnrealMaterial data )
	{
		string name = (node.Parent.Name + " " + layer.Name + " " + System.IO.Path.GetFileName( layer.Material )).ToLowerInvariant();
		bool smoke = name.Contains( "smoke" ) || name.Contains( "dust" ) || name.Contains( "fog" );
		bool spark = name.Contains( "spark" ) || name.Contains( "ember" );
		bool hot = !smoke && (spark || name.Contains( "fire" ) || name.Contains( "flame" ) || name.Contains( "flash" ));
		bool burst = name.Contains( "impact" ) || name.Contains( "explo" ) || name.Contains( "muzzle" ) || name.Contains( "hit_" );
		bool mesh = layer.Kind == RendererKind.Mesh;
		bool light = layer.Kind == RendererKind.Light;
		fx.MaxParticles = light ? 1 : mesh ? 8 : 32;
		fx.Lifetime = smoke ? new ParticleFloat( 1.5f, 3f ) : new ParticleFloat( 0.4f, 1.2f );
		fx.InitialVelocity = Vector3.Up * (smoke ? 12 : hot ? 22 : 2);
		fx.ApplyShape = true;
		fx.InitialScale = mesh ? 1 : light ? 65 : smoke ? 30 : spark ? 1.25f : 12;
		fx.ApplyRotation = !light;
		fx.InitialRoll = new ParticleFloat( 0, 360 );
		fx.ApplyColor = true;
		fx.Tint = data is { Tint: var tint } && tint != Color.White ? tint :
			hot ? new Color( 1, 0.48f, 0.14f ) : smoke ? new Color( 0.6f, 0.58f, 0.54f ) : Color.White;
		fx.ApplyAlpha = !mesh;
		fx.Alpha = new ParticleFloat
		{
			Type = ParticleFloat.ValueType.Curve,
			Evaluation = ParticleFloat.EvaluationType.Life,
			CurveA = new Curve( new Curve.Frame( 0, burst ? 1 : 0 ), new Curve.Frame( 0.15f, smoke ? 0.45f : 1 ), new Curve.Frame( 1, 0 ) )
		};
		emitter.Radius = light ? 0 : smoke ? 8 : 2;
		emitter.Velocity = spark ? 55 : burst ? 28 : 4;
		emitter.Loop = !burst;
		emitter.Duration = burst ? 0.1f : 2;
		emitter.Burst = burst ? Math.Min( 8, fx.MaxParticles ) : 0;
		emitter.Rate = burst ? 0 : light ? 2 : mesh ? 3 : 9;
		emitter.DestroyOnEnd = false;
		return hot;
	}
}

