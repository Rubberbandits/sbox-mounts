using AnimationSequence = UnrealEngine5.Formats.AnimationSequence;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnrealEngine5.Archives;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>Independent linear playback of each FSlotAnimationTrack. Sections and game notifies do not execute.</summary>
internal static class Montage
{
	internal readonly record struct Segment( string Path, float Start, float In, float Out, float Rate, int Loops )
	{
		public float Duration => (Out - In) * Loops / MathF.Abs( Rate );
	}

	internal readonly record struct Slot( string Name, Segment[] Segments );

	internal static Slot[] Read( Catalog catalog, IoChunk chunk )
	{
		var p = new ZenPackage( chunk.Read(), 5 );
		int i = Array.FindIndex( p.Exports, e => e.Outer == ulong.MaxValue && e.Class == 0x51361fdbc40aeecc );
		if ( i < 0 ) return [];
		using var r = p.OpenExport( i );
		if ( !UnversionedProperties.ReadHeader( r ).Any( f => f.Index == 9 && !f.IsZero ) ) return [];
		// Composite sections precede the slot array and contain variable-length
		// link data. Validate both nested headers, the FName and every reference.
		var data = p.ExportBytes( i );
		for ( int at = (int)r.BaseStream.Position + 4; at <= Math.Min( data.Length - 23, 4194304 ); at++ )
		{
			if ( data[at] != 0 || data[at + 1] != 5 || data[at + 10] != 0 || data[at + 11] != 3 ||
				BitConverter.ToInt32( data[(at - 4)..] ) is < 1 or > 32 ||
				BitConverter.ToUInt32( data[(at + 2)..] ) >= p.Names.Length ||
				BitConverter.ToInt32( data[(at + 12)..] ) is < 1 or > 4096 ||
				data[at + 16] != 0x80 || data[at + 17] != 0x0d ) continue;
			int count = BitConverter.ToInt32( data[(at - 4)..] );
			var tracks = new List<Slot>();
			r.BaseStream.Position = at;
			for ( int slot = 0; slot < count; slot++ )
			{
				if ( r.ReadUInt16() != 0x0500 ) break;
				string name = p.ReadName( r );
				if ( r.ReadUInt16() != 0x0300 ) break;
				int segmentCount = r.Count( 4096 );
				var parts = new List<Segment>( segmentCount );
				for ( int k = 0; k < segmentCount; ++k )
				{
					var fields = UnversionedProperties.ReadHeader( r );
					if ( fields.Count != 6 || fields[5].Index != 5 || fields[0].IsZero ) return tracks.ToArray();
					string path = p.ImportedPath( r.ReadInt32() );
					float Read( int field ) => fields[field].IsZero ? 0 : r.ReadSingle();
					var part = new Segment( path, Read( 1 ), Read( 2 ), Read( 3 ), Read( 4 ), fields[5].IsZero ? 0 : r.ReadInt32() );
					// Some shooting montages end with an empty or inverted trim range.
					// Such a segment contributes no time. The preceding shots still play.
					if ( part.Out <= part.In ) continue;
					if ( path == null || !catalog.Assets.TryGetValue( path, out var asset ) || asset.Class != "AnimSequence" ||
						!float.IsFinite( part.Start ) || part.Start < 0 || part.In < 0 || !float.IsFinite( part.Duration ) ||
						part.Duration <= 0 || part.Start + part.Duration > 3600 || part.Loops is < 1 or > 4096 ||
						parts.Count > 0 && part.Start < parts[^1].Start ) return tracks.ToArray();
					parts.Add( part );
				}
				tracks.Add( new( name, parts.ToArray() ) );
			}
			return tracks.ToArray();
		}
		return [];
	}

	public static AnimationSequence Clip( Catalog catalog, IoChunk chunk, string slot = null )
	{
		var tracks = Read( catalog, chunk );
		if ( tracks.Length == 0 ) return null;
		int index = 0;
		if ( slot != null )
		{
			index = Array.FindIndex( tracks, t => t.Name.Equals( slot, StringComparison.OrdinalIgnoreCase ) );
			if ( index < 0 && (!int.TryParse( slot, out index ) || (uint)index >= tracks.Length) ) return null;
		}
		return Compose( tracks[index].Segments, path => catalog.Animation( catalog.Assets[path].Chunk ) );
	}

	internal static AnimationSequence Compose( Segment[] parts, Func<string, AnimationSequence> read )
	{
		if ( parts.Length == 0 ) return null;
		var source = read( parts[0].Path );
		if ( source == null || source.Frames.Length == 0 || source.Rate <= 0 ) return null;
		float rate = source.Rate;
		float duration = parts.Max( s => s.Start + s.Duration );
		int bones = source.Frames[0].Length;
		if ( !float.IsFinite( rate ) || rate * duration > 200000 || rate * duration * bones > 4000000 ) return null;
		var frames = new Transform[1 + (int)MathF.Round( rate * duration )][];
		int current = -1;
		AnimationSequence clip = null;
		for ( int i = 0; i < frames.Length; i++ )
		{
			float time = i / rate;
			while ( current + 1 < parts.Length && (current < 0 || parts[current + 1].Start <= time) )
			{
				var next = parts[++current];
				clip = next.Path == parts[0].Path ? source : read( next.Path );
				if ( clip == null || clip.Skeleton != source.Skeleton || clip.Additive != source.Additive ||
					clip.Frames.Length == 0 || clip.Frames[0].Length != bones ) return null;
			}
			var part = parts[current];
			float length = part.Out - part.In;
			float elapsed = Math.Max( 0, time - part.Start );
			float offset = elapsed >= part.Duration || i == frames.Length - 1 ? length : elapsed * MathF.Abs( part.Rate ) % length;
			float sample = Math.Clamp( (part.Rate > 0 ? part.In + offset : part.Out - offset) * clip.Rate, 0, clip.Frames.Length - 1 );
			int a = (int)sample, b = Math.Min( a + 1, clip.Frames.Length - 1 );
			var pose = frames[i] = new Transform[bones];
			for ( int j = 0; j < bones; j++ )
				pose[j] = Transform.Lerp( clip.Frames[a][j], clip.Frames[b][j], sample - a, true );
		}
		return new( source.Skeleton, rate, source.Additive, frames );
	}
}

