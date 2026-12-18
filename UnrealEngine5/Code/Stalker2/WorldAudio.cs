using System;
using System.IO;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>Absolute s&box coordinates. A zero box size identifies a point source.</summary>
internal sealed record WorldSound( string Id, string Event, Transform Pose, Vector3 BoxSize, bool AutoPost, float RangeScale = 1, string Label = null )
{
	// Wwise's bank attenuation curves are unavailable. Use a 1–30 m preview.
	internal const float Near = 100 * UnrealSpace.InchesPerCm, Distance = 3000 * UnrealSpace.InchesPerCm;
	internal bool IsRoom => BoxSize != Vector3.Zero;
	internal bool PlaysOnStart => Event != null && AutoPost;
	internal float DistanceSquared( Vector3 listener )
	{
		var delta = Pose.Position - listener;
		if ( !IsRoom ) return delta.LengthSquared;
		// Distance to a rotated volume, including a listener already inside it.
		var local = Pose.Rotation.Inverse * delta;
		var half = BoxSize * 0.5f;
		for ( int i = 0; i < 3; i++ ) local[i] = Math.Max( 0, MathF.Abs( local[i] ) - half[i] );
		return local.LengthSquared;
	}
}

/// <summary>Wwise components in cooked WorldMap_WP levels. Only explicit event imports are playable.</summary>
internal static class WorldAudio
{
	internal const ulong Room = 0x4a6e74002e309748, AkComponent = 0x7dc22d0ee5e1ad46;
	internal const ulong AudioComponent = 0x732eb8c67277cc8c;
	const ulong AmbientSound = 0x71cda4cc69935d8c;
	const ulong Ambient = 0x72ca81e1e41ea42c, Volume = 0x68a83987baf3b649;
	const ulong Brush = 0x6afb2ccba63aa2f1, Model = 0x633dfc8850da2d5d;

	internal static bool IsLoop( string path ) => path != null &&
		(path.EndsWith( "_Loop", StringComparison.OrdinalIgnoreCase ) || path.EndsWith( "_Loops", StringComparison.OrdinalIgnoreCase ));
	internal static bool IsSoundscape( string path ) => IsLoop( path ) &&
		(path.Contains( "/SFX_Room_", StringComparison.OrdinalIgnoreCase ) || path.Contains( "/SFX_AV_", StringComparison.OrdinalIgnoreCase ));

	internal static WorldSound Read( ZenPackage p, int index )
	{
		var e = p.Exports[index];
		if ( e.Outer >= (ulong)p.Exports.Length ) return null;
		int owner = (int)e.Outer;
		string id = p.Name + "#" + index;
		using var r = p.OpenExport( index );
		if ( e.Class == AudioComponent && p.Exports[owner].Class == AmbientSound )
			return UnrealPoint( r, id, p.Exports[owner].Name );
		if ( e.Class == AkComponent && p.Exports[owner].Class == Ambient )
			return Point( p, r, owner, index, id );
		if ( e.Class != Room || p.Exports[owner].Class != Volume ) return null;
		int brush = -1;
		string start = null;
		foreach ( var field in UnversionedProperties.ReadHeader( r ) )
		{
			if ( field.IsZero ) continue;
			switch ( field.Index )
			{
				// Slot 1 is the exit event (typically SYS_AV_Stop_3s).
				case 0 or 17: start = p.ImportedPath( r.ReadInt32() ); break;
				case 1 or 5 or 7: r.ReadInt32(); break;
				case 4 or 8 or 18: r.ReadByte(); break;
				case 20: brush = r.ReadInt32() - 1; break;
				default: return null;
			}
		}
		if ( !IsSoundscape( start ) || (uint)brush >= p.Exports.Length ||
			p.Exports[brush].Class != Brush || p.Exports[brush].Outer != e.Outer ) return null;
		if ( !BrushPose( p, brush, 0, out var pose, out int model ) ) return null;
		using var bounds = p.OpenExport( model );
		// Empty property block, UObject GUID flag, strip flags and local FBoxSphereBounds.
		if ( bounds.ReadUInt16() != 0x0100 || bounds.Bool32() || bounds.ReadUInt16() != 0x0105 ) return null;
		var origin = WorldTransform.Vector( bounds );
		var extent = WorldTransform.Vector( bounds );
		var radius = bounds.ReadDouble();
		if ( !double.IsFinite( radius ) || radius <= 0 || radius > 3000000 ) return null;
		return Box( id, start, pose, origin, extent );
	}

	static bool BrushPose( ZenPackage p, int brush, int depth, out Transform pose, out int model )
	{
		pose = default;
		model = -1;
		if ( depth >= 8 || (uint)brush >= p.Exports.Length || p.Exports[brush].Class != Brush ) return false;
		using var br = p.OpenExport( brush );
		int parent = -1;
		Vector3? position = null;
		Vector3 angles = default, scale = Vector3.One;
		foreach ( var field in UnversionedProperties.ReadHeader( br ) )
		{
			if ( field.IsZero ) continue;
			switch ( field.Index )
			{
				case 0: model = br.ReadInt32() - 1; break;
				case 1: br.ReadInt32(); break;
				case 77: br.ReadByte(); break;
				case 100:
					if ( br.ReadUInt16() != 0x0317 || br.ReadByte() != 0 ) return false;
					break;
				case 117: parent = br.ReadInt32() - 1; break;
				case 121: position = WorldTransform.Vector( br ); break;
				case 122: angles = WorldTransform.Rotator( br ); break;
				case 123: scale = WorldTransform.Vector( br ); break;
				case > 123: break;
				default: return false;
			}
		}
		if ( position == null || (uint)model >= p.Exports.Length || p.Exports[model].Class != Model ||
			p.Exports[model].Outer != p.Exports[brush].Outer ) return false;
		pose = WorldTransform.Relative( position.Value, angles, scale );
		if ( parent == -1 ) return true;
		// A nested volume can be attached to a different volume in this package.
		if ( !BrushPose( p, parent, depth + 1, out var attachment, out _ ) ) return false;
		pose = attachment.ToWorld( pose );
		return true;
	}

	internal static WorldSound Box( string id, string path, Transform brush, Vector3 offsetCm, Vector3 halfCm )
	{
		if ( !UnrealSpace.Finite( offsetCm ) || !UnrealSpace.Finite( halfCm ) || offsetCm.Length > 3000000 ) return null;
		var center = brush.Position + brush.Rotation * (brush.Scale * UnrealSpace.Position( offsetCm ));
		Vector3 size = default;
		for ( int i = 0; i < 3; i++ )
		{
			size[i] = 2 * halfCm[i] * MathF.Abs( brush.Scale[i] ) * UnrealSpace.InchesPerCm;
			if ( size[i] is <= 0 or > 1000000 || !float.IsFinite( size[i] ) ) return null;
		}
		return new( id, path, new Transform( center, brush.Rotation ), size, true );
	}

	static WorldSound UnrealPoint( BinaryReader r, string id, string label )
	{
		// Legacy AAmbientSound actors retain a UAudioComponent and a Cue_*
		// label, but the sound reference was stripped from these ten exports.
		Vector3? position = null;
		Vector3 angles = default;
		foreach ( var field in UnversionedProperties.ReadHeader( r ) )
		{
			if ( field.IsZero ) continue;
			switch ( field.Index )
			{
				case 7 or 8: r.ReadByte(); break;
				case 33:
					if ( r.ReadUInt16() != 0x0342 ) return null;
					r.ReadSingle();
					break;
				case 54: position = WorldTransform.Vector( r ); break;
				case 55: angles = WorldTransform.Rotator( r ); break;
				default: return null;
			}
		}
		if ( position == null || r.BaseStream.Length - r.BaseStream.Position != 8 || r.ReadUInt64() != 0 ) return null;
		return new( id, null, WorldTransform.Relative( position.Value, angles, Vector3.One ), Vector3.Zero, false, Label: label );
	}

	static WorldSound Point( ZenPackage p, BinaryReader r, int owner, int index, string id )
	{
		string path = null;
		Vector3? position = null;
		Vector3 angles = default;
		float range = 1;
		foreach ( var field in UnversionedProperties.ReadHeader( r ) )
		{
			if ( field.IsZero ) continue;
			switch ( field.Index )
			{
				case 2: r.ReadSingle(); break;
				case 15: range = r.ReadSingle(); break;
				case 16: path = p.ImportedPath( r.ReadInt32() ); break;
				case 17: r.ReadByte(); break;
				case 23: position = WorldTransform.Vector( r ); break;
				case 24: angles = WorldTransform.Rotator( r ); break;
				case 25: WorldTransform.Vector( r ); break;
				case 26: r.ReadByte(); break;
				default: return null;
			}
		}
		if ( position == null || !float.IsFinite( range ) || range <= 0 ) return null;
		using var actor = p.OpenExport( owner );
		bool post = false, linked = false;
		foreach ( var field in UnversionedProperties.ReadHeader( actor ) )
		{
			if ( field.IsZero ) continue;
			switch ( field.Index )
			{
				case 1: linked = actor.ReadInt32() == index + 1; break;
				case 3: post = actor.ReadByte() == 1; break;
				case 62: if ( actor.ReadInt32() != index + 1 ) return null; break;
				default: return null;
			}
		}
		if ( !linked ) return null;
		return new( id, path, WorldTransform.Relative( position.Value, angles, Vector3.One ), Vector3.Zero, post, range, ActorLabel( actor ) );
	}

	// This cook retains an optional actor label after the UObject GUID.
	// A label is for inspection only. It is never an event reference.
	static string ActorLabel( BinaryReader actor )
	{
		try
		{
			if ( actor.Bool32() ) actor.ReadBytes( 16 );
			if ( !actor.Bool32() ) return null;
			var label = actor.FString( 4096 );
			return string.IsNullOrWhiteSpace( label ) ? null : label;
		}
		catch ( Exception e ) when ( e is EndOfStreamException or InvalidDataException ) { return null; }
	}
}
