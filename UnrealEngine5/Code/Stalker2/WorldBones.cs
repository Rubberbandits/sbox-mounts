using Sandbox;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>Resolve static children of a single-clip, unmodified skeletal component at time zero.</summary>
internal sealed class WorldBones( Catalog catalog )
{
	internal const ulong Budgeted = 0x498167e23abdddb1; // USkeletalMeshComponentBudgeted
	readonly Dictionary<(string Path, ulong Hash), Lazy<Dictionary<string, Transform>>> cache = new();

	internal bool TryGet( ZenPackage level, int index, string bone, out int link, out Transform pose )
	{
		link = -1;
		pose = default;
		if ( level.Exports[index].Class != Budgeted || !level.TryTemplate( index, out var path, out ulong hash ) )
			return false;
		using var r = level.OpenExport( index );
		// This subclass shifts AttachParent to 233. The placed component has
		// no relative transform, animation override or attachment socket.
		if ( UnversionedProperties.ReadHeader( r ) is not [{ Index: 233, IsZero: false },
			{ Index: 261 }, { Index: 264 }, { Index: 265 }, { Index: 273 }] ) return false;
		link = r.ReadInt32() - 1;
		if ( (uint)link >= level.Exports.Length || level.Exports[link].Outer != level.Exports[index].Outer ) return false;
		Lazy<Dictionary<string, Transform>> source;
		lock ( cache )
		{
			if ( !cache.TryGetValue( (path, hash), out source ) )
				cache.Add( (path, hash), source = new( () => Read( path, hash ) ) );
		}
		return source.Value?.TryGetValue( bone, out pose ) == true;
	}

	Dictionary<string, Transform> Read( string path, ulong hash )
	{
		if ( !catalog.World.Templates.TryGetPackage( path, out var chunk ) ) return null;
		try
		{
			var bp = new ZenPackage( chunk.Read(), 5 );
			int index = Array.FindIndex( bp.Exports, e => e.PublicHash == hash && e.Class == Budgeted );
			if ( index < 0 || bp.TemplateIndex( index ) != 0x5295be25434207c4 ) return null;
			using var r = bp.OpenExport( index );
			var fields = UnversionedProperties.ReadHeader( r );
			// FSingleAnimationPlayData contains only the sequence. Require both
			// serialized mesh references to agree and no start-position override.
			if ( fields is not [{ Index: 8 }, { Index: 18 }, { Index: 20 }, { Index: 72 }, { Index: 73 },
				{ Index: 245 }, { Index: 251 }] || fields.Any( f => f.IsZero ) ||
				UnversionedProperties.ReadHeader( r ) is not [{ Index: 0, IsZero: false }] ||
				bp.ImportedPath( r.ReadInt32() ) is not { } sequence || r.ReadByte() > 1 || r.ReadByte() > 1 ||
				bp.ImportedPath( r.ReadInt32() ) is not { } mesh || bp.ImportedPath( r.ReadInt32() ) != mesh ||
				!catalog.Assets.TryGetValue( sequence, out var clip ) || clip.Class != "AnimSequence" ||
				!catalog.Assets.TryGetValue( mesh, out var asset ) || asset.Class != "SkeletalMesh" ) return null;

			var animation = catalog.Animation( clip.Chunk );
			if ( animation.Additive || animation.Frames.Length == 0 ||
				!catalog.Assets.TryGetValue( animation.Skeleton, out var skeleton ) || skeleton.Class != "Skeleton" ||
				!new ZenPackage( asset.Chunk.Read(), 5 ).Dependencies.Contains( animation.Skeleton ) ) return null;
			var bones = catalog.Skeleton( skeleton.Chunk );
			var frame = animation.Frames[0];
			if ( bones.Length != frame.Length ) return null;
			var poses = new Dictionary<string, Transform>( StringComparer.OrdinalIgnoreCase );
			for ( int i = 0; i < bones.Length; ++i )
			{
				int parent = bones[i].Parent;
				if ( parent >= i ) return null;
				if ( parent >= 0 ) frame[i] = frame[parent].ToWorld( frame[i] );
				if ( !poses.TryAdd( bones[i].Name, frame[i] ) ) return null;
			}
			return poses;
		}
		catch ( Exception ex ) when ( ex is IOException or InvalidDataException or NotSupportedException ) { return null; }
	}
}
