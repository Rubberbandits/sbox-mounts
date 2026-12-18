using Sandbox;
using System;
using System.Collections.Generic;
using UnrealEngine5.Base;
using Merge = UnrealEngine5.Stalker2.WorldArchitectureMesh;

namespace UnrealEngine5.Stalker2;

/// <summary>Optional consolidation of small mid/far pieces left after model instancing.
/// Original scene objects stay available for immediate handoff or a failed build.</summary>
internal sealed class WorldArchitectureBatches( SceneWorld world )
{
	readonly record struct Key( WorldWindow.Source Source, WorldLod Tier, GeometryCell Tile,
		Material Material, string Path, bool CastsShadows );

	sealed class Cluster( Key key )
	{
		public readonly Key Key = key;
		public readonly Dictionary<SceneObject, Merge.Part> Parts = [];
		public SceneObject Combined;
		public LinkedListNode<Cluster> Pending;
		public int Warmup;

		// Withdraw the combined shape before any input changes, including
		// promotion to an instance group, cell unload or a tier replacement.
		public void Restore()
		{
			if ( Combined == null ) return;
			foreach ( var part in Parts.Keys )
				if ( part.IsValid() ) part.RenderingEnabled = true;
			if ( Combined.IsValid() ) Combined.Delete();
			Combined = null;
		}
	}

	readonly Dictionary<Key, Cluster> clusters = [];
	readonly Dictionary<SceneObject, Cluster> membership = [];
	readonly LinkedList<Cluster> pending = new();
	readonly List<Cluster> warming = [];
	bool reported;
	public int Pending => pending.Count + warming.Count;
	public int Active { get; private set; }

	public void Add( WorldInstances owner, SceneObject draw )
	{
		if ( owner.Architecture is not { } source ||
			!StaticMeshLoader.TryGetMergeSource( owner.Model, out var asset ) ||
			!Merge.TrySource( asset, asset.Lod, out var geometry ) ) return;

		var materials = owner.Model.Materials;
		if ( materials.Length != 1 || materials[0] is not { IsError: false, IsValid: true } material ||
			material.Name == "materials/dev/primary_white.vmat" ) return;
		var pose = draw.Transform;
		var key = new Key( source, owner.Tier, Merge.Tile( pose.Position ), material, geometry.Material, draw.Flags.CastShadows );
		if ( !clusters.TryGetValue( key, out var cluster ) )
			clusters.Add( key, cluster = new( key ) );
		Invalidate( cluster );
		cluster.Parts.Add( draw, new( geometry, pose ) );
		membership.Add( draw, cluster );
		Schedule( cluster );
	}

	public void Remove( SceneObject draw )
	{
		if ( !membership.Remove( draw, out var cluster ) ) return;
		Invalidate( cluster );
		cluster.Parts.Remove( draw );
		if ( cluster.Parts.Count == 0 ) clusters.Remove( cluster.Key );
		else Schedule( cluster );
	}

	void Invalidate( Cluster cluster )
	{
		if ( cluster.Pending != null )
		{
			pending.Remove( cluster.Pending );
			cluster.Pending = null;
		}
		if ( cluster.Warmup > 0 )
		{
			warming.Remove( cluster );
			cluster.Warmup = 0;
		}
		else if ( cluster.Combined != null ) Active--;
		cluster.Restore();
	}

	void Schedule( Cluster cluster )
	{
		if ( cluster.Parts.Count is >= 2 and <= Merge.MaxParts )
			cluster.Pending = pending.AddLast( cluster );
	}

	// Consolidation is optional. Give model streaming priority and keep
	// the original objects drawing while a large window settles.
	public void Pump( bool idle )
	{
		// Runtime models can be read asynchronously by Borealis. Leave the
		// originals visible during warm-up. This grace period isn't a GPU fence.
		for ( int i = warming.Count - 1; i >= 0; --i )
		{
			var cluster = warming[i];
			if ( --cluster.Warmup > 0 ) continue;
			warming.RemoveAt( i );
			if ( !cluster.Combined.IsValid() || cluster.Combined.Model is not { IsValid: true, IsError: false } )
			{
				cluster.Restore();
				continue;
			}
			cluster.Combined.Flags.ExcludeGameLayer = false;
			cluster.Combined.Flags.CastShadows = cluster.Key.CastsShadows;
			foreach ( var draw in cluster.Parts.Keys ) draw.RenderingEnabled = false;
			Active++;
		}
		if ( !idle ) return;
		const int buildsPerFrame = 2;
		for ( int i = 0; i < buildsPerFrame && pending.First is { } node; ++i )
		{
			var cluster = node.Value;
			pending.RemoveFirst();
			cluster.Pending = null;
			try
			{
				Combine( cluster );
			}
			catch ( Exception ex )
			{
				cluster.Restore();
				if ( !reported ) Log.Warning( $"WorldMap_WP kept the original architecture meshes: {ex.Message}" );
				reported = true;
			}
		}
	}

	void Combine( Cluster cluster )
	{
		Model first = null;
		bool different = false;
		int vertices = 0, triangles = 0;
		foreach ( var (draw, part) in cluster.Parts )
		{
			if ( !draw.IsValid() || !draw.RenderingEnabled ) return;
			first ??= draw.Model;
			different |= first != draw.Model;
			vertices += part.Source.Vertices;
			triangles += part.Source.Triangles;
		}
		// Repeats of just one model are already a single resident batch.
		if ( !different || vertices > Merge.MaxVertices || triangles > Merge.MaxTriangles ) return;
		var pivot = Merge.Pivot( cluster.Key.Tile );
		var combined = Merge.Combine( new List<Merge.Part>( cluster.Parts.Values ), pivot, out var bounds );
		var lod = combined.Lod;
		var mesh = new Mesh( cluster.Key.Material );
		mesh.CreateVertexBuffer<Vertex>( lod.Vertices.Length, lod.Vertices );
		mesh.CreateIndexBuffer( lod.Indices.Length, lod.Indices );
		mesh.Bounds = bounds;
		var model = Model.Builder.AddMesh( mesh ).Create();
		if ( model is not { IsValid: true, IsError: false } ) return;
		cluster.Combined = new SceneObject( world, model, new Transform( pivot ) );
		cluster.Combined.Flags.IsStatic = true;
		// RenderingEnabled must remain true so the render bridge requests
		// the model even though it cannot contribute to a view yet.
		cluster.Combined.Flags.ExcludeGameLayer = true;
		cluster.Combined.Flags.CastShadows = false;
		cluster.Warmup = 8;
		warming.Add( cluster );
	}

	public void Clear()
	{
		foreach ( var cluster in clusters.Values ) cluster.Restore();
		clusters.Clear();
		membership.Clear();
		pending.Clear();
		warming.Clear();
		Active = 0;
	}
}
