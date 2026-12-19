using Sandbox;
using System;
using System.Collections.Generic;
using System.IO;
using UnrealEngine5.Archives;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>Retain mesh component defaults used by streamed actors. No Blueprint execution.</summary>
internal sealed class WorldTemplates( Func<string, bool> isMesh, Func<string, ulong> materialId,
	Func<string, IoChunk?> meshPackage = null, Func<ulong, bool> volumeMaterial = null )
{
	readonly Dictionary<string, IoChunk> packages = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, Lazy<Dictionary<(ulong Class, ulong Hash), StaticPart>>> cache = new( StringComparer.OrdinalIgnoreCase );

	internal void Index( string path, IoChunk chunk ) => packages[path] = chunk;
	internal bool TryGetPackage( string path, out IoChunk chunk ) => packages.TryGetValue( path, out chunk );
	internal LightTemplates Lights { get; } = new();
	internal WorldSockets Sockets { get; } = new( meshPackage );
	internal WorldBones Bones { get; init; }
	internal Func<string, bool> IsPrefab { get; init; }
	internal Func<string, ulong> MaterialId => materialId;
	internal Func<ulong, bool> VolumeMaterial => volumeMaterial;

	internal bool TryGet( ZenPackage level, int index, out StaticPart part )
	{
		part = default;
		if ( !level.TryTemplate( index, out var path, out var hash ) || !packages.TryGetValue( path, out var chunk ) )
			return false;
		Lazy<Dictionary<(ulong Class, ulong Hash), StaticPart>> source;
		lock ( cache )
		{
			if ( !cache.TryGetValue( path, out source ) )
				cache[path] = source = new( () => Read( chunk ) );
		}
		return source.Value.TryGetValue( (level.Exports[index].Class, hash), out part );
	}

	Dictionary<(ulong Class, ulong Hash), StaticPart> Read( IoChunk chunk )
	{
		var result = new Dictionary<(ulong Class, ulong Hash), StaticPart>();
		ZenPackage package;
		try { package = new ZenPackage( chunk.Read(), 5 ); }
		catch ( Exception ex ) when ( ex is IOException or InvalidDataException or NotSupportedException ) { return result; }
		// Keep this walk local to the current package load. Entering a second
		// package's Lazy while resolving a cycle could deadlock two readers.
		Dictionary<string, ZenPackage> ancestors = null;

		bool ReadPart( ZenPackage source, int index, int depth, out StaticPart part )
		{
			var type = source.Exports[index].Class;
			int shift = StaticPart.Shift( type );
			using var r = source.OpenExport( index );
			var fields = UnversionedProperties.ReadHeader( r );
			var inherited = StaticPart.Empty;
			inherited.Unassigned = StaticPart.EmptyArchetype( source, index );
			if ( depth < 12 && source.TryTemplate( index, out var path, out var hash ) &&
				packages.TryGetValue( path, out var parentChunk ) )
			{
				ancestors ??= new( StringComparer.OrdinalIgnoreCase );
				if ( !ancestors.TryGetValue( path, out var parent ) )
					ancestors[path] = parent = new ZenPackage( parentChunk.Read(), 5 );
				int parentIndex = Array.FindIndex( parent.Exports, x => x.PublicHash == hash && x.Class == type );
				if ( parentIndex >= 0 && ReadPart( parent, parentIndex, depth + 1, out var defaults ) )
					inherited = defaults;
			}
			bool valid = type == StaticPart.Skeletal ?
				StaticPart.ReadSkeletalParent( source, r, fields, materialId, inherited, out part ) :
				StaticPart.Read( source, r, fields, materialId, inherited, out part, shift );
			// Package-local parent indices cannot be used in the placed level.
			// A hidden trigger needs only the body's channel settings. A placed
			// override can supply a new attachment in its own package.
			if ( valid && part.HiddenSensor ) part.Parent = -1;
			return valid && part.Parent < 0 && (part.Mesh == null || isMesh( part.Mesh ));
		}

		for ( int i = 0; i < package.Exports.Length; ++i )
		{
			var e = package.Exports[i];
			int shift = StaticPart.Shift( e.Class );
			if ( e.PublicHash == 0 || (shift < 0 && e.Class != StaticPart.Skeletal) ) continue;
			try
			{
				if ( ReadPart( package, i, 0, out var part ) )
					result.TryAdd( (e.Class, e.PublicHash), part );
			}
			catch ( Exception ex ) when ( ex is IOException or InvalidDataException or NotSupportedException )
			{
				// A different serialized layout must not suppress other exports from this class.
			}
		}
		return result;
	}
}

/// <summary>Read property overrides in order so an omitted value keeps its archetype's value.</summary>
internal record struct StaticPart( string Mesh, ulong[] Materials, Vector3 Location, Vector3 Angles, Vector3 Scale,
	int Parent, bool Hidden, bool Collision = true, string Socket = null )
{
	internal static StaticPart Empty => new( null, null, Vector3.Zero, Vector3.Zero, Vector3.One, -1, false );
	internal readonly Transform Pose => WorldTransform.Relative( Location, Angles, Scale );
	internal bool AbsoluteLocation, AbsoluteRotation, AbsoluteScale;
	internal bool HiddenInGame;
	bool sensor;
	internal readonly bool HiddenSensor => sensor && HiddenInGame &&
		Mesh is "/Engine/BasicShapes/Cylinder" or WorldVisibility.InteractionCube;
	// These two script objects are UE's own unassigned component defaults.
	// A game subobject or a failed package reference has unknown defaults.
	internal bool Unassigned;
	internal static bool EmptyArchetype( ZenPackage p, int index ) => p.Exports[index].Class switch
	{
		WorldComponents.Static => p.TemplateIndex( index ) == 0x7b378a29dc8706d5,
		WorldComponents.Hierarchical => p.TemplateIndex( index ) == 0x74dc8a99f78329cc,
		_ => false
	};

	// USceneComponent can choose world space independently for each channel.
	// Retain attachment offsets on the remaining channels, including sockets.
	internal readonly Transform Compose( Transform parent )
	{
		var local = Pose;
		var world = parent.ToWorld( local );
		return new( AbsoluteLocation ? local.Position : world.Position,
			AbsoluteRotation ? local.Rotation : world.Rotation,
			AbsoluteScale ? local.Scale : world.Scale );
	}

	internal static int Shift( ulong type ) => type switch
	{
		WorldComponents.Static => 0,
		WorldComponents.Instanced => 19,
		WorldComponents.Hierarchical => 30,
		WorldComponents.Foliage => 34,
		_ => -1
	};

	// Static children may attach to the component frame of a skeletal mesh.
	// Only read the shared component properties. Bone attachments need a pose.
	internal const ulong Skeletal = 0x6923db7d147556bb;
	internal const int SkeletalShift = 68;
	internal static bool ReadSkeletalParent( ZenPackage p, BinaryReader r, List<UnversionedProperties.Slot> fields,
		Func<string, ulong> materialId, StaticPart inherited, out StaticPart part )
	{
		part = inherited;
		int prefix = 0;
		while ( prefix < fields.Count && fields[prefix].Index < SkeletalShift + 43 )
		{
			var field = fields[prefix++];
			if ( field.IsZero ) continue;
			if ( field.Index == 17 )
			{
				if ( r.ReadByte() > 1 ) return false;
			}
			else if ( field.Index is not (1 or 69 or 70) || p.ImportedPath( r.ReadInt32() ) == null ) return false;
		}
		var shared = prefix == 0 ? fields : fields.GetRange( prefix, fields.Count - prefix );
		return Read( p, r, shared, materialId, inherited, out part, SkeletalShift );
	}

	// BP_Env_Fog reuses an ordinary engine cube with a dynamic material.
	// The geometry alone cannot distinguish the effect from a real solid.
	internal const string LightVolume = "/Game/_Stalker_2/VFX/Environment/Light/MI_VolumeLight_2";
	internal const string InteriorCard = "/Game/_Stalker_2/architecture/props/city/SM_mod_fake_interior_02";
	internal const string InteriorLight = "/Game/_Stalker_2/architecture/props/city/Materials/MI_mod_fake_interior_02";

	// These non-solid window cards depend on the Blueprint's primitive
	// data and a procedural interior shader. Neither the opaque nor dithered
	// variant contains an image or a mask to draw as an ordinary surface.
	readonly bool ProceduralInterior( Func<string, ulong> materialId ) =>
		!Collision && string.Equals( Mesh, InteriorCard, StringComparison.OrdinalIgnoreCase ) &&
		Materials is [not 0] && (Materials[0] == materialId?.Invoke( InteriorLight ) ||
			Materials[0] == materialId?.Invoke( InteriorLight + "_dither_BP" ) ||
			Materials[0] == materialId?.Invoke( InteriorLight + "_dither" ));

	internal readonly bool Suppress( Func<string, ulong> materialId, Func<ulong, bool> volume = null ) =>
		Hidden || WorldVisibility.Suppress( this, materialId ) ||
		Mesh?.Contains( "/VolumetricLight/", StringComparison.OrdinalIgnoreCase ) == true || ProceduralInterior( materialId ) ||
		Materials is [not 0] && VolumeShell() &&
		(Materials[0] == materialId?.Invoke( LightVolume ) || volume?.Invoke( Materials[0] ) == true);

	// UE draws a participating medium inside these bounds. Rendering the
	// enclosing triangles as a solid material produces a false wall.
	internal readonly bool VolumeShell() =>
		Mesh?.StartsWith( "/Engine/BasicShapes/", StringComparison.OrdinalIgnoreCase ) == true ||
		Mesh?.StartsWith( "/Engine/EngineMeshes/", StringComparison.OrdinalIgnoreCase ) == true ||
		string.Equals( Mesh, "/Game/_Stalker_2/VFX/VFX_share/Meshes/SM_Cube_Pivot", StringComparison.OrdinalIgnoreCase ) ||
		string.Equals( Mesh, "/Game/OLD_Stalker/Meshes/GamedataObjects/game_designers/cube", StringComparison.OrdinalIgnoreCase ) ||
		string.Equals( Mesh, "/Game/_Stalker_2/VFX/Anomalies/Archi_FireVortex/Skeleton/SM_CubeTornado", StringComparison.OrdinalIgnoreCase );

	internal static bool Read( ZenPackage p, BinaryReader r, List<UnversionedProperties.Slot> fields,
		Func<string, ulong> materialId, StaticPart inherited, out StaticPart part, int shift = 0, bool atMesh = false, bool water = false )
	{
		part = inherited;
		foreach ( var f in fields )
		{
			int index = f.Index - shift;
			if ( atMesh && index < 4 ) continue;
			// bVisible and bHiddenInGame are independent. Only read the latter
			// if no unknown field precedes it in the serialized payload.
			if ( index > 180 || (index is > 174 and < 180 && !f.IsZero) ) break;
			if ( f.IsZero )
			{
				switch ( index )
				{
					case 4: part.Mesh = null; part.Unassigned = true; break;
					case 43: part.Materials = null; break;
					case 145: part.Collision = false; part.sensor = false; break;
					case 162: part.Parent = -1; break;
					case 163: part.Socket = null; break;
					case 166: part.Location = Vector3.Zero; break;
					case 167: part.Angles = Vector3.Zero; break;
					case 168: part.Scale = Vector3.Zero; break;
					case 171: part.AbsoluteLocation = false; break;
					case 172: part.AbsoluteRotation = false; break;
					case 173: part.AbsoluteScale = false; break;
					case 174: part.Hidden = true; break;
					case 180: part.HiddenInGame = false; break;
				}
				continue;
			}
			switch ( index )
			{
				case 0 when water: r.ReadInt32(); break; // ForcedLodModel on painted water planes.
				case 109 when water: if ( r.ReadByte() > 1 ) return false; break;
				case -14 when shift != 0: r.ReadInt32(); break;
				case 4:
					int mesh = r.ReadInt32();
					part.Mesh = p.ImportedPath( mesh );
					part.Unassigned = mesh == 0;
					break;
				case 69 or 98 or 118:
					if ( r.ReadByte() > 1 ) return false;
					break;
				case 5 or 132 or 135: r.ReadInt32(); break;
				case 48 or 49: r.ReadSingle(); break; // Cached and desired draw distances.
				case 7 or 11 or 22 or 26 or 46 or 61 or 62 or 67 or 68 or 72 or 73 or 80 or 84 or 85 or 86 or 87 or 88 or 89 or 90
					or 91 or 93 or 103 or 107 or 108 or 116 or 120 or 122:
					r.ReadByte(); break;
				case 43:
					int count = r.Count( 64 );
					var ids = new ulong[count];
					for ( int i = 0; i < count; i++ )
					{
						int reference = r.ReadInt32();
						ulong id = reference < 0 ? materialId?.Invoke( p.ImportedPath( reference ) ) ?? 0 : 0;
						// Dynamic instances local to a map may only expose the template material.
						if ( reference > 0 && i < (inherited.Materials?.Length ?? 0) ) id = inherited.Materials[i];
						ids[i] = id;
					}
					part.Materials = ids;
					break;
				case 44:
					// OverlayMaterial is a separate pass. Do not replace the
					// component's base slot with its overlay.
					if ( p.ImportedPath( r.ReadInt32() ) is not { } overlay || materialId?.Invoke( overlay ) == 0 ) return false;
					break;
				case 126:
					// FLightingChannels serializes a subset of three bools.
					foreach ( var channel in UnversionedProperties.ReadHeader( r ) )
						if ( channel.Index > 2 || !channel.IsZero && r.ReadByte() > 1 ) return false;
					break;
				case 133:
					// FCustomPrimitiveData exposes a single array of user floats.
					if ( r.ReadUInt16() != 0x0300 ) return false;
					int values = r.Count( 64 );
					for ( int j = 0; j < values; j++ )
						if ( !float.IsFinite( r.ReadSingle() ) ) return false;
					break;
				case 145:
					if ( !ReadBody( p, r, part.Collision, out bool collision, ref part.sensor ) ) return false;
					part.Collision = collision;
					break;
				case 146 or 147: // OnComponentHit and OnComponentBeginOverlap delegates.
					int bindings = r.Count( 32 );
					for ( int i = 0; i < bindings; i++ )
					{
						int target = r.ReadInt32() - 1;
						if ( (uint)target >= p.Exports.Length ) return false;
						var handler = p.ReadName( r );
						if ( index == 147 && handler == "OnBeginOverlap" ) continue;
						if ( !handler.EndsWith( index == 146 ? "ComponentHitSignature__DelegateSignature" :
							"ComponentBeginOverlapSignature__DelegateSignature", StringComparison.Ordinal ) ) return false;
					}
					break;
				case 162:
					int parent = r.ReadInt32();
					if ( parent <= 0 || parent > p.Exports.Length ) return false;
					part.Parent = parent - 1;
					break;
				case 163:
					string socket = p.ReadName( r );
					part.Socket = socket == "None" ? null : socket;
					break;
				case 166: part.Location = WorldTransform.Vector( r ); break;
				case 167: part.Angles = WorldTransform.Rotator( r ); break;
				case 168: part.Scale = WorldTransform.Vector( r ); break;
				case 169:
					// ComponentVelocity follows scale. It does not affect the static pose.
					if ( !UnrealSpace.Finite( WorldTransform.Vector( r ) ) ) return false;
					break;
				case 171 or 172 or 173:
					byte flag = r.ReadByte();
					if ( flag > 1 ) return false;
					if ( index == 171 ) part.AbsoluteLocation = flag != 0;
					else if ( index == 172 ) part.AbsoluteRotation = flag != 0;
					else part.AbsoluteScale = flag != 0;
					break;
				case 174: part.Hidden = r.ReadByte() == 0; break;
				case 180:
					byte hidden = r.ReadByte();
					if ( hidden > 1 ) return false;
					part.HiddenInGame = hidden != 0;
					break;
				default: return false;
			}
		}
		return true;
	}

	// The placed body is a delta over the template. If it only changes mass
	// or physics settings (as in BP_Env_Fog), keep the inherited profile.
	internal static bool ResolveCollision( bool inherited, byte? mode, string profile )
	{
		if ( mode == 0 || profile is "NoCollision" or "OverlapAll" or "OverlapAllDynamic" or "Trigger"
			or "GameTrigger" or "InteractiveActorNotBlockPlayer" )
			return false;
		return mode.HasValue || profile is "BlockAll" or "BlockAllDynamic" or "InteractiveActorBlockPlayer" ||
			inherited;
	}

	// FBodyInstance can carry a variable FCollisionResponse array ahead of the
	// attachment. Validate the channel names against the enclosing package.
	static bool ReadBody( ZenPackage p, BinaryReader r, bool inherited, out bool collision, ref bool sensor )
	{
		collision = inherited;
		byte? mode = null;
		byte? pawn = null, player = null;
		string profile = null;
		foreach ( var f in UnversionedProperties.ReadHeader( r ) )
		{
			if ( f.Index is 4 or 28 or 29 ) sensor = false;
			if ( f.Index == 4 )
			{
				mode = f.IsZero ? (byte)0 : r.ReadByte();
				if ( mode > 5 ) return false;
				continue;
			}
			if ( f.IsZero ) continue;
			switch ( f.Index )
			{
				case 3 or 10 or 23 or 24 or 45 or 47 or 49 or 50 or 52: r.ReadByte(); break;
				case 28: profile = p.ReadName( r ); break;
				case 29:
					var response = UnversionedProperties.ReadHeader( r );
					if ( response.Count != 1 || response[0].Index != 1 ) return false;
					int count = response[0].IsZero ? 0 : r.Count( 64 );
					for ( int i = 0; i < count; i++ )
					{
						string channel = null;
						byte? value = null;
						foreach ( var field in UnversionedProperties.ReadHeader( r ) )
						{
							if ( field.Index == 0 ) channel = field.IsZero ? null : p.ReadName( r );
							else if ( field.Index == 1 ) value = field.IsZero ? (byte)0 : r.ReadByte();
							else return false;
							if ( value > 2 ) return false;
						}
						if ( channel == "Pawn" ) pawn = value;
						if ( channel == "Player" ) player = value;
					}
					break;
				case 30 or 31 or 40 or 41: r.ReadInt32(); break;
				case 33 or 44: if ( !float.IsFinite( r.ReadSingle() ) ) return false; break;
				case 46: if ( r.ReadByte() > 1 ) return false; break;
				default: return false;
			}
		}
		collision = ResolveCollision( inherited, mode, profile );
		// The custom anomaly sensor is query-only. Never treat an absent
		// channel as ignore, or hide a shape that blocks Pawn or Player.
		if ( mode == 1 && profile is "GameTrigger" or "GameTriggerForPlayer" or "Custom" &&
			pawn is 0 or 1 && player == 1 )
			sensor = true;
		return true;
	}
}
