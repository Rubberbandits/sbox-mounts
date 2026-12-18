using Sandbox;
using System;
using System.Collections.Generic;
using System.IO;
using UnrealEngine5.Archives;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>Read the parent mesh's named attachment frames on first use, without loading its render buffers.</summary>
internal sealed class WorldSockets( Func<string, IoChunk?> meshPackage )
{
	readonly Dictionary<string, Lazy<Dictionary<string, Transform>>> cache = new( StringComparer.OrdinalIgnoreCase );

	internal bool TryGet( string mesh, string name, out Transform pose )
	{
		pose = default;
		if ( mesh == null || name == null || meshPackage == null ) return false;
		Lazy<Dictionary<string, Transform>> source;
		lock ( cache )
		{
			if ( !cache.TryGetValue( mesh, out source ) )
				cache.Add( mesh, source = new( () => Read( meshPackage( mesh ) ) ) );
		}
		return source.Value.TryGetValue( name, out pose );
	}

	static Dictionary<string, Transform> Read( IoChunk? chunk )
	{
		var result = new Dictionary<string, Transform>( StringComparer.OrdinalIgnoreCase );
		if ( chunk == null ) return result;
		ZenPackage package;
		try { package = new ZenPackage( chunk.Value.Read(), 5 ); }
		catch ( Exception ex ) when ( ex is IOException or InvalidDataException or NotSupportedException ) { return result; }
		int mesh = Array.FindIndex( package.Exports, e => e.Outer == ulong.MaxValue && e.Class == 0x407cde1a593e47cf );
		if ( mesh < 0 ) return result;
		for ( int i = 0; i < package.Exports.Length; i++ )
		{
			var e = package.Exports[i];
			if ( e.Outer != (ulong)mesh || e.Class != 0x6c413a34d1664df1 ) continue;
			try
			{
				using var r = package.OpenExport( i );
				var fields = UnversionedProperties.ReadHeader( r );
				if ( fields.Count == 0 || fields[0].Index != 0 || fields[0].IsZero ) continue;
				string name = package.ReadName( r );
				var location = Vector3.Zero;
				var angles = Vector3.Zero;
				var scale = Vector3.One;
				foreach ( var field in fields )
				{
					if ( field.Index == 0 || field.Index > 3 ) continue;
					var value = field.IsZero ? Vector3.Zero :
						field.Index == 2 ? WorldTransform.Rotator( r ) : WorldTransform.Vector( r );
					if ( field.Index == 1 ) location = value;
					if ( field.Index == 2 ) angles = value;
					if ( field.Index == 3 ) scale = value;
				}
				result.TryAdd( name, WorldTransform.Relative( location, angles, scale ) );
			}
			catch ( Exception ex ) when ( ex is IOException or InvalidDataException or NotSupportedException ) { }
		}
		return result;
	}
}
