using Sandbox;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnrealEngine5.Base;
using Resource = (string Mesh, bool Mirror, string Materials, UnrealEngine5.Base.WorldLod Tier);

namespace UnrealEngine5.Stalker2;

internal sealed partial class WorldSceneCache
{
	// Use only the narrow leading ring. A miss is made persistent for a later
	// window, without instantiating the cell or stretching its collision radius.
	internal void Prefetch( WorldRequest request, CancellationToken cancellation )
	{
		var wider = request with { FarGeometryMetres = request.FarGeometryMetres + request.PrefetchMetres };
		foreach ( var cell in catalog.World.Cells )
		{
			cancellation.ThrowIfCancellationRequested();
			if ( cell.Baked || request.Includes( cell ) || !wider.Includes( cell ) ) continue;
			if ( store.Exists( $"cell/{cell.Chunk.Id.Package:x}" ) ) continue;
			try { Cell( cell ); }
			catch ( Exception ex ) { store.Fault( ex ); }
		}
	}
}

public sealed partial class WorldStream
{
	readonly HashSet<Resource> prepared = [];
	Task<Resource[]> preparing;
	CancellationTokenSource prefetch;

	// Only committed visual windows schedule speculation. Never wait for the
	// next ring or a stale camera position before publishing the current view.
	void Prefetch( WorldWindow window )
	{
		prefetch?.Cancel();
		prefetch?.Dispose();
		prefetch = null;
		if ( window.Request is not { PrefetchMetres: > 0 } request || catalog?.Cache is not { } cache ) return;
		prefetch = new();
		var token = prefetch.Token;
		_ = GameTask.RunInThreadAsync( () =>
		{
			try { cache.Prefetch( request, token ); }
			catch ( OperationCanceledException ) when ( token.IsCancellationRequested ) { }
			catch ( Exception ex ) { cache.Store.Fault( ex ); }
		} );
	}
	int remainingColliders;

	// Keep the scene thread off the archive and the shared decode locks. A stale
	// completion can only warm the cache, never publish an obsolete batch.
	void PrepareNext()
	{
		if ( preparing is { IsCompleted: true } )
		{
			if ( preparing.IsCompletedSuccessfully ) prepared.UnionWith( preparing.Result );
			else if ( preparing.Exception != null ) Report( preparing.Exception.GetBaseException().Message );
			preparing = null;
		}
		if ( preparing != null || queue.Count == 0 || Rendering == WorldRendering.Tiered ||
			catalog?.Cache is not { } cache ) return;
		var next = queue.Take( 64 ).Select( b => b.Resource ).Where( r => !prepared.Contains( r ) &&
			!loaded.ContainsKey( r ) ).Distinct().Take( 12 ).ToArray();
		if ( next.Length == 0 ) return;
		var token = (lifetime ??= new CancellationTokenSource()).Token;
		preparing = GameTask.RunInThreadAsync( () =>
		{
			foreach ( var resource in next )
			{
				if ( token.IsCancellationRequested ) break;
				try { cache.Prepare( resource.Mesh, resource.Materials, resource.Tier, mirror: resource.Mirror ); }
				catch ( Exception ex ) { cache.Store.Fault( ex ); } // Loader retains its normal fallback.
			}
			return next;
		} );
	}
}
