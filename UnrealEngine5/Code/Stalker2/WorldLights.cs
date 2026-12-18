using Sandbox;
using System;
using System.Collections.Generic;
using System.IO;
using UnrealEngine5.Archives;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

// Archetypes carry the lamp's local offset, tube radius, cone and photometry.
// Only copy values from the exact exported component of the appropriate class.
internal sealed class LightTemplates
{
	readonly Dictionary<string, Lazy<Dictionary<ulong, LightPart>>> cache = new( StringComparer.OrdinalIgnoreCase );

	internal LightPart Defaults( WorldTemplates templates, ZenPackage p, int i )
	{
		var cls = p.Exports[i].Class;
		if ( !p.TryTemplate( i, out var path, out var hash ) || !templates.TryGetPackage( path, out var chunk ) )
			return new LightPart( cls );
		Lazy<Dictionary<ulong, LightPart>> source;
		lock ( cache )
		{
			if ( !cache.TryGetValue( path, out source ) )
				cache.Add( path, source = new( () => Read( chunk ) ) );
		}
		return source.Value.TryGetValue( hash, out var data ) && data.Class == cls ? data : new LightPart( cls );
	}

	static Dictionary<ulong, LightPart> Read( IoChunk chunk )
	{
		var result = new Dictionary<ulong, LightPart>();
		ZenPackage bp;
		try { bp = new ZenPackage( chunk.Read(), 5 ); }
		catch ( Exception ex ) when ( ex is IOException or InvalidDataException or NotSupportedException ) { return result; }
		for ( int i = 0; i < bp.Exports.Length; i++ )
		{
			var e = bp.Exports[i];
			if ( e.PublicHash == 0 || e.Class is not (LightPart.Point or LightPart.Spot or LightPart.Rect) ) continue;
			try
			{
				using var r = bp.OpenExport( i );
				var source = new LightPart( e.Class );
				if ( source.Apply( r, UnversionedProperties.ReadHeader( r ) ) && source.Parent == -1 )
					result.TryAdd( e.PublicHash, source );
			}
			catch ( Exception ex ) when ( ex is IOException or InvalidDataException or NotSupportedException ) { }
		}
		return result;
	}
}

internal struct LightPart( ulong cls )
{
	internal const ulong Point = 0x5bc4d56b5b601d25, Spot = 0x4f467e5e891b17de, Rect = 0x5c79c10b7e12cfbf;
	internal readonly ulong Class = cls;
	internal int Parent = -1;
	internal Vector3 Location, Angles;
	internal bool HasLocation;
	internal bool Visible = true, AffectsWorld = true, Shadows = true;
	internal float Intensity = float.NaN, Radius = 1000, Outer = cls == Rect ? 80 : 44, Inner;
	internal LightUnits Units = LightUnits.Candela;
	internal Color Tint = Color.White;
	bool temperature, companion;
	float kelvin = 6500;

	internal bool Enabled => Visible && AffectsWorld && Tint != Color.Black && (Intensity != 0 || Units == LightUnits.EV);
	internal bool Valid => float.IsFinite( Intensity ) && Intensity <= 1e8f &&
		(Units == LightUnits.EV ? Intensity is >= -32 and <= 32 : Intensity > 0) && Radius is > 0 and <= 100000 &&
		Inner >= 0 && Inner <= Outer && Outer < 90 && (int)Units <= 3;

	internal UnrealLight ToLight( string name, Transform pose ) => new( name, Class == Point ? LightKind.Point : LightKind.Spot,
		pose, Tint, Intensity, Units, Radius, Inner, Outer, Shadows,
		temperature && companion && kelvin is >= 1000 and <= 40000 ? kelvin : 6500 );

	internal bool Apply( BinaryReader reader, List<UnversionedProperties.Slot> fields )
	{
		int shift = Class == Spot ? 2 : Class == Rect ? 1 : 0;
		// The only post-transform property we need is USceneComponent.bVisible.
		int last = fields.Exists( f => f.Index == shift + 97 ) ? 97 : 91;
		foreach ( var f in fields )
		{
			int field = f.Index - shift;
			if ( field > last ) break;
			// URectLightComponent has six leading properties, including the
			// dimensions and barn doors. Approximate its forward lobe as a wide spot.
			if ( Class == Rect && field < 5 )
			{
				if ( !f.IsZero ) reader.ReadInt32();
				continue;
			}
			bool zero = f.IsZero;
			switch ( field )
			{
				case -2: Inner = zero ? 0 : reader.ReadSingle(); break;
				case -1: Outer = zero ? 0 : reader.ReadSingle(); break;
				case 5: Units = zero ? LightUnits.Unitless : (LightUnits)reader.ReadByte(); break;
				case 8: Radius = zero ? 0 : reader.ReadSingle(); break;
				case 10: temperature = !zero && reader.ReadByte() == 1; break;
				case 12: kelvin = zero ? 0 : reader.ReadSingle(); break;
				case 24: companion = !zero && reader.ReadByte() == 1; break;
				case 66: Intensity = zero ? 0 : reader.ReadSingle(); break;
				case 67: Tint = zero ? Color.Black : ReadTint( reader ); break;
				case 68: AffectsWorld = !zero && reader.ReadByte() == 1; break;
				case 69: Shadows = !zero && reader.ReadByte() == 1; break;
				case 85:
					Parent = zero ? -1 : reader.ReadInt32() - 1;
					if ( Parent < -1 ) return false;
					break;
				case 89: Location = zero ? default : WorldTransform.Vector( reader ); HasLocation = !zero; break;
				case 90: Angles = zero ? default : WorldTransform.Rotator( reader ); break;
				case 91: if ( !zero ) WorldTransform.Vector( reader ); break;
				case 97: Visible = !zero && reader.ReadByte() == 1; break;
				case 47: // FLightingChannels, up to three independently zero-masked bools
					if ( !zero )
						foreach ( var channel in UnversionedProperties.ReadHeader( reader ) )
							if ( channel.Index > 2 || !channel.IsZero && reader.ReadByte() > 1 ) return false;
					break;
				case 49: // LightFunctionScale is a double-precision vector.
					if ( !zero ) WorldTransform.Vector( reader );
					break;
				case 38 or 43 or 78 or 79:
					if ( !zero && reader.ReadByte() > 1 ) return false;
					break;
				case 54 or 80:
					if ( !zero && !float.IsFinite( reader.ReadSingle() ) ) return false;
					break;
				case 0 or 14 or 16 or 18 or 20 or 37 or 51 or 60 or 70 or 71 or 72 or 74:
					if ( !zero ) reader.ReadByte();
					break;
				case 1 or 2 or 3 or 4 or 6 or 13 or 15 or 17 or 19 or 21 or 23 or 28 or >= 30 and <= 36 or 48 or 50 or 52 or 53 or 81 or 82:
					if ( !zero ) reader.ReadInt32();
					break;
				case 63 or 64: // Light GUIDs
					if ( !zero ) { reader.RequireBytes( 16 ); reader.BaseStream.Position += 16; }
					break;
				default: if ( !zero ) return false; break;
			}
		}
		return true;
	}

	static Color ReadTint( BinaryReader reader )
	{
		float b = reader.ReadByte() / 255f, g = reader.ReadByte() / 255f, red = reader.ReadByte() / 255f;
		reader.ReadByte();
		static float Linear( float v ) => v <= 0.04045f ? v / 12.92f : MathF.Pow( (v + 0.055f) / 1.055f, 2.4f );
		return new( Linear( red ), Linear( g ), Linear( b ) );
	}
}

internal sealed partial class WorldComponents
{
	const ulong PointActor = 0x6cf57367953df545, SpotActor = 0x509b5ba20214d172;

	// The native point/spot actors reference their one light three times:
	// the typed component, the shared light component and the actor root.
	// A missing Blueprint or a sibling with a similar name is not sufficient.
	bool NativeLightRoot( int index )
	{
		var e = package.Exports[index];
		if ( e.Name != "LightComponent0" || e.Outer >= (ulong)package.Exports.Length ||
			package.TryTemplate( index, out _, out _ ) ) return false;
		var actor = package.Exports[(int)e.Outer];
		if ( !((e.Class == LightPart.Point && actor.Class == PointActor) ||
			(e.Class == LightPart.Spot && actor.Class == SpotActor)) ) return false;
		using var r = package.OpenExport( (int)e.Outer );
		var fields = UnversionedProperties.ReadHeader( r );
		if ( fields is not [{ Index: 0, IsZero: false }, { Index: 1, IsZero: false }, .., { Index: 61, IsZero: false }] ||
			fields.Count > 4 || r.ReadInt32() != index + 1 || r.ReadInt32() != index + 1 ) return false;
		if ( fields.Count == 4 && (fields[2].Index != 48 || !fields[2].IsZero && r.ReadByte() > 1) ) return false;
		return r.ReadInt32() == index + 1;
	}

	// Some light actors attach to the root of a Blueprint alongside their
	// fixture. Validate its local component list before accepting the root.
	bool FixtureRoot( int index )
	{
		var e = package.Exports[index];
		if ( e.Name != "DefaultSceneRoot" || !package.TryTemplate( index, out var path, out _ ) ||
			!package.TryTemplate( (int)e.Outer, out var ownerPath, out _ ) || ownerPath != path ) return false;
		using var r = package.OpenExport( (int)e.Outer );
		var fields = UnversionedProperties.ReadHeader( r );
		for ( int j = 0; j < fields.Count && j < 64; j++ )
		{
			if ( fields[j].IsZero || fields[j].Index != j + 1 ) return false;
			int child = r.ReadInt32() - 1;
			if ( (uint)child >= package.Exports.Length || package.Exports[child].Outer != e.Outer ) return false;
			if ( child == index ) return true;
		}
		return false;
	}
}
