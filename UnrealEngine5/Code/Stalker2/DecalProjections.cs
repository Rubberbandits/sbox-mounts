using System;
using System.Collections.Generic;
using System.IO;
using UnrealEngine5.Base;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>Test each material once before spending a projector slot on it.
/// Keep a bounded handoff of decoded pixels between the worker and the mount loader.</summary>
internal sealed class DecalProjections( Catalog catalog )
{
	readonly Dictionary<string, bool> supported = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, CookedTexture> prepared = new( StringComparer.OrdinalIgnoreCase );
	readonly Queue<string> order = new();
	const int MaxPrepared = 32;

	internal static IEnumerable<WorldDecal> Nearest( IEnumerable<WorldDecal> sorted, int budget, Func<string, bool> eligible )
	{
		if ( budget <= 0 ) yield break;
		var seen = new HashSet<string>();
		foreach ( var decal in sorted )
		{
			if ( !seen.Add( decal.Id ) || !eligible( decal.Material ) ) continue;
			yield return decal;
			if ( --budget == 0 ) yield break;
		}
	}

	internal bool IsSupported( string path )
	{
		lock ( supported )
			if ( supported.TryGetValue( path, out bool ok ) ) return ok;
		CookedTexture pixels = null;
		try
		{
			if ( catalog.Assets.TryGetValue( path, out var entry ) )
				pixels = DecalLoader.Project( catalog.Material( entry.Chunk ), catalog.DecalTexture );
		}
		catch ( Exception e ) when ( e is InvalidDataException or IOException or NotSupportedException )
		{
			// A bad decal should not stop terrain or other scene objects from loading.
		}
		lock ( supported )
		{
			if ( supported.TryAdd( path, pixels != null ) && pixels != null )
			{
				while ( order.Count >= MaxPrepared ) prepared.Remove( order.Dequeue() );
				prepared[path] = pixels;
				order.Enqueue( path );
			}
		}
		return pixels != null;
	}

	internal CookedTexture Resolve( string path, UnrealMaterial material )
	{
		lock ( supported )
		{
			if ( prepared.TryGetValue( path, out var pixels ) ) return pixels;
			if ( supported.TryGetValue( path, out bool ok ) && !ok ) return null;
		}
		return DecalLoader.Project( material, catalog.DecalTexture );
	}
}
