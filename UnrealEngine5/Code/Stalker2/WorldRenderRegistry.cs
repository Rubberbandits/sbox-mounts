using Sandbox;
using System;
using System.Collections.Generic;
using UnrealEngine5.Base;

namespace UnrealEngine5.Stalker2;

/// <summary>Local render ownership for a single WorldStream. All members are
/// static, untagged, and have no per-object render state. A loaded model
/// identifies its tier, mirror, material overrides and shadow policy.</summary>
internal sealed class WorldRenderRegistry( SceneWorld world )
{
	// Limit the size of one native update. SetInstances copies this scratch
	// buffer, so it can be reused across models and across frames.
	const int PageSize = 512;
	readonly Transform[] scratch = new Transform[PageSize];
	readonly Dictionary<Model, Bucket> models = [];
	readonly HashSet<Bucket> dirty = [];
	WorldArchitectureBatches architecture;
	public int ActiveArchitecture => architecture?.Active ?? 0;
	public int PendingArchitecture => architecture?.Pending ?? 0;
	bool disposed;

	sealed class Bucket( Model model )
	{
		public readonly Model Model = model;
		public readonly HashSet<WorldInstances> Members = [];
		public int Count;
		public readonly List<SceneObject> Draws = [];
		public readonly List<Transform[]> Pages = [];
		public bool Instanced;
		public bool Fallback;

		public void Trim( int keep = 0 )
		{
			for ( int i = Draws.Count - 1; i >= keep; --i )
			{
				if ( Draws[i].IsValid() ) Draws[i].Delete();
				Draws.RemoveAt( i );
				if ( i < Pages.Count ) Pages.RemoveAt( i );
			}
		}
	}

	public bool Add( WorldInstances owner )
	{
		if ( disposed ) return false;
		if ( !models.TryGetValue( owner.Model, out var bucket ) )
			models.Add( owner.Model, bucket = new( owner.Model ) );
		if ( bucket.Members.Add( owner ) )
		{
			bucket.Count += owner.Poses.Length;
			dirty.Add( bucket );
		}
		return true;
	}

	public void Remove( WorldInstances owner )
	{
		if ( disposed || !models.TryGetValue( owner.Model, out var bucket ) || !bucket.Members.Remove( owner ) ) return;
		bucket.Count -= owner.Poses.Length;
		dirty.Add( bucket );
	}

	public void Flush( bool batchArchitecture, bool idle )
	{
		if ( disposed ) return;
		if ( batchArchitecture && architecture == null )
		{
			architecture = new( world );
			foreach ( var bucket in models.Values )
				if ( !bucket.Instanced ) dirty.Add( bucket );
		}
		else if ( !batchArchitecture && architecture != null )
		{
			architecture.Clear();
			architecture = null;
		}
		foreach ( var bucket in dirty )
		{
			if ( !bucket.Instanced && architecture != null )
				foreach ( var draw in bucket.Draws ) architecture.Remove( draw );
			if ( bucket.Count == 0 )
			{
				bucket.Trim();
				models.Remove( bucket.Model );
				continue;
			}
			if ( bucket.Count >= WorldInstances.MinimumInstances && !bucket.Fallback )
			{
				try
				{
					DrawInstances( bucket );
					continue;
				}
				catch ( Exception ex )
				{
					bucket.Trim();
					bucket.Fallback = true;
					Log.Warning( $"WorldMap_WP could not instance {bucket.Model.Name}: {ex.Message}" );
				}
			}
			DrawSingles( bucket );
		}
		dirty.Clear();
		architecture?.Pump( idle );
	}

	void DrawInstances( Bucket bucket )
	{
		if ( !bucket.Instanced ) bucket.Trim();
		bucket.Instanced = true;
		int at = 0, page = 0;
		foreach ( var owner in bucket.Members )
		{
			foreach ( var pose in owner.Poses )
			{
				scratch[at++] = pose;
				if ( at == PageSize ) Publish();
			}
		}
		if ( at != 0 ) Publish();
		bucket.Trim( page );

		void Publish()
		{
			SceneModelInstances instances;
			if ( page < bucket.Draws.Count ) instances = (SceneModelInstances)bucket.Draws[page];
			else
			{
				instances = new SceneModelInstances( world, bucket.Model );
				bucket.Draws.Add( instances );
				instances.Flags.IsStatic = true;
				instances.Flags.CastShadows = StaticMeshLoader.CastsShadows( bucket.Model );
			}
			// Adding a cell often changes only the final page of a common model.
			// Avoid replacing the native buffers for all its other instances.
			var poses = scratch.AsSpan( 0, at );
			if ( page == bucket.Pages.Count ) bucket.Pages.Add( null );
			var previous = bucket.Pages[page];
			if ( previous == null || !poses.SequenceEqual( previous ) )
			{
				instances.SetInstances( poses );
				if ( previous?.Length != at ) bucket.Pages[page] = previous = new Transform[at];
				poses.CopyTo( previous );
			}
			page++;
			at = 0;
		}
	}

	void DrawSingles( Bucket bucket )
	{
		if ( bucket.Instanced ) bucket.Trim();
		bucket.Instanced = false;
		int at = 0;
		foreach ( var owner in bucket.Members )
		{
			foreach ( var pose in owner.Poses )
			{
				if ( at < bucket.Draws.Count )
				{
					if ( bucket.Draws[at].Transform != pose ) bucket.Draws[at].Transform = pose;
				}
				else
				{
					// Even reading SceneObject.Attributes creates an attribute
					// source and takes this mesh off the GPU resident path.
					var draw = new SceneObject( world, bucket.Model, pose );
					bucket.Draws.Add( draw );
					draw.Flags.IsStatic = true;
					draw.Flags.CastShadows = StaticMeshLoader.CastsShadows( bucket.Model );
				}
				if ( !bucket.Fallback && owner.Architecture.HasValue ) architecture?.Add( owner, bucket.Draws[at] );
				at++;
			}
		}
		bucket.Trim( at );
	}

	public void Clear()
	{
		disposed = true;
		architecture?.Clear();
		foreach ( var bucket in models.Values ) bucket.Trim();
		models.Clear();
		dirty.Clear();
	}
}
