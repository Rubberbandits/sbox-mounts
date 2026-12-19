using Sandbox;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>Read placed components in a single cooked streaming level. Never follow an actor into a different level.</summary>
internal sealed partial class WorldComponents( ZenPackage package, Func<string, bool> isMesh, Func<string, ulong> materialId = null,
	WorldTemplates templates = null, WorldCell? cell = null )
{
	internal const ulong Static = 0x57defc7857c66b65;
	internal const ulong Instanced = 0x524f0817712f7018, Hierarchical = 0x5052b83738686416;
	internal const ulong Foliage = 0x5fea5f4a19e86084;
	const ulong Root = 0x6173746e69679569;
	const ulong Projector = 0x6acba4f2688fccc9;
	const ulong PrefabComponent = 0x6cb9f779dc7ab034, PrefabActor = 0x48ac2c0acd0907ac;

	readonly WorldContent result = new();
	readonly Dictionary<int, (Transform Pose, string Mesh)> roots = new();
	readonly Dictionary<(int Index, Guid Family), (Transform Pose, WorldPrefabRoot Owner)> prefabRoots = new();

	public WorldContent Read( bool physicsOnly = false )
	{
		for ( int i = 0; i < package.Exports.Length; i++ )
		{
			var e = package.Exports[i];
			if ( e.Class == PrefabComponent )
			{
				AddPrefab( i, templates?.IsPrefab );
				continue;
			}
			// Parent() still reads attachment transforms on demand, including
			// static children of light components. Never expand visual emitters.
			if ( physicsOnly && e.Class is not (Static or Instanced or Hierarchical or Foliage) ) continue;
			if ( e.Class is WorldAudio.Room or WorldAudio.AkComponent or WorldAudio.AudioComponent or Projector )
			{
				try
				{
					if ( e.Class == Projector )
					{
						if ( Decal( i, e ) is { } decal ) result.Decals.Add( decal );
					}
					else if ( WorldAudio.Read( package, i ) is { } sound ) result.Sounds.Add( sound );
				}
				catch ( Exception ex ) when ( ex is InvalidDataException or EndOfStreamException or NotSupportedException )
				{
					result.Unsupported++;
				}
				continue;
			}
			bool light = e.Class is LightPart.Point or LightPart.Spot or LightPart.Rect;
			if ( !light && e.Class is not (Static or Instanced or Hierarchical or Foliage) ) continue;
			result.Components++;
			try
			{
				using var r = package.OpenExport( i );
				var fields = UnversionedProperties.ReadHeader( r );
				bool ok = light ? Light( i, e, fields, r ) : Mesh( i, e, fields, r, physicsOnly );
				if ( !ok ) result.Unsupported++;
			}
			catch ( Exception ex ) when ( ex is InvalidDataException or EndOfStreamException or NotSupportedException )
			{
				// A stripped blueprint component can lack a usable mesh or transform.
				result.Unsupported++;
			}
		}
		return result;
	}

	static Transform Pose( BinaryReader r, List<UnversionedProperties.Slot> fields, int offset )
	{
		bool Has( int field ) => fields.Any( f => !f.IsZero && f.Index == field + offset );
		var p = Has( 5 ) ? WorldTransform.Vector( r ) : Vector3.Zero;
		var angles = Has( 6 ) ? WorldTransform.Rotator( r ) : Vector3.Zero;
		var scale = Has( 7 ) ? WorldTransform.Vector( r ) : Vector3.One;
		return WorldTransform.Relative( p, angles, scale );
	}

	bool Parent( int index, ulong owner, out Transform transform, int depth = 0 )
	{
		transform = default;
		if ( depth >= 16 || (uint)index >= package.Exports.Length ) return false;
		var e = package.Exports[index];
		if ( e.Outer != owner || e.Class is not (Root or Static or StaticPart.Skeletal or LightPart.Point or LightPart.Spot or LightPart.Rect) ) return false;
		if ( roots.TryGetValue( index, out var cached ) )
		{
			transform = cached.Pose;
			return true;
		}
		string mesh = null;
		using var r = package.OpenExport( index );
		var fields = UnversionedProperties.ReadHeader( r );
		if ( e.Class is LightPart.Point or LightPart.Spot or LightPart.Rect )
		{
			// Fire barrels and elevators mount secondary emitters on the main
			// light. Its transform remains meaningful even when it is unlit.
			var source = templates?.Lights.Defaults( templates, package, index ) ?? new LightPart( e.Class );
			source.HasLocation = false;
			if ( !source.Apply( r, fields ) ) return false;
			transform = WorldTransform.Relative( source.Location, source.Angles, Vector3.One );
			if ( source.Parent >= 0 )
			{
				if ( !Parent( source.Parent, owner, out var parent, depth + 1 ) ) return false;
				transform = parent.ToWorld( transform );
			}
			else if ( !source.HasLocation ) return false;
		}
		else if ( e.Class == StaticPart.Skeletal )
		{
			if ( templates == null || !templates.TryGet( package, index, out var inherited ) ||
				!StaticPart.ReadSkeletalParent( package, r, fields, materialId, inherited, out var part ) ||
				!Place( part, fields, owner, out transform, depth, StaticPart.SkeletalShift ) ) return false;
		}
		else if ( e.Class == Static )
		{
			var inherited = StaticPart.Empty;
			if ( templates == null || !templates.TryGet( package, index, out inherited ) )
			{
				if ( !fields.Any( f => f.Index == 4 && !f.IsZero ) ) return false;
				inherited = StaticPart.Empty;
			}
			if ( !StaticPart.Read( package, r, fields, materialId, inherited, out var part ) ||
				!Place( part, fields, owner, out transform, depth, child: index ) ) return false;
			mesh = part.Mesh;
		}
		else
		{
			if ( fields.Any( f => !f.IsZero && f.Index < 5 && f.Index != 1 ) ) return false;
			bool attached = fields.Any( f => !f.IsZero && f.Index == 1 );
			if ( !attached && !fields.Any( f => !f.IsZero && f.Index == 5 ) ) return false;
			var parent = Transform.Zero;
			if ( attached )
			{
				int link = r.ReadInt32() - 1;
				if ( !Parent( link, owner, out parent, depth + 1 ) &&
					!PartitionParent( index, link, owner, out parent ) ) return false;
			}
			transform = parent.ToWorld( Pose( r, fields, 0 ) );
		}
		roots[index] = (transform, mesh);
		return true;
	}

	bool Place( StaticPart part, List<UnversionedProperties.Slot> fields, ulong owner, out Transform world,
		int depth = 0, int shift = 0, int child = -1 )
	{
		world = part.Pose;
		if ( part.Parent < 0 ) return part.Socket == null && fields.Any( f => f.Index == 166 + shift && !f.IsZero );
		if ( part.Socket != null && (uint)part.Parent < package.Exports.Length &&
			package.Exports[part.Parent].Class == WorldBones.Budgeted )
		{
			if ( templates?.Bones == null || package.Exports[part.Parent].Outer != owner ||
				!templates.Bones.TryGet( package, part.Parent, part.Socket, out var link, out var bone ) ||
				!Parent( link, owner, out var frame, depth + 1 ) ) return false;
			world = part.Compose( frame.ToWorld( bone ) );
			return true;
		}
		// Door glass is a subobject of the leaf itself. Its Outer and
		// AttachParent both identify that same mesh, which owns the socket.
		if ( part.Socket != null && (ulong)part.Parent == owner && owner < (ulong)package.Exports.Length &&
			package.Exports[part.Parent].Class == Static )
		{
			owner = package.Exports[part.Parent].Outer;
			if ( owner >= (ulong)package.Exports.Length ) return false;
		}
		if ( !Parent( part.Parent, owner, out var parent, depth + 1 ) )
		{
			if ( child < 0 || depth >= 15 || part.Socket != null ) return false;
			if ( !PartitionParent( child, part.Parent, owner, out parent ) &&
				!CinematicParent( child, part.Parent, owner, out parent, depth + 1 ) ) return false;
		}
		if ( part.Socket != null )
		{
			if ( templates == null || !roots.TryGetValue( part.Parent, out var root ) ||
				!templates.Sockets.TryGet( root.Mesh, part.Socket, out var socket ) ) return false;
			parent = parent.ToWorld( socket );
		}
		world = part.Compose( parent );
		return true;
	}

	// A cinematic assembly may attach one actor's static root directly to
	// another's. Both actor exports must name their component twice (static
	// mesh and root), and both must be in the same persistent level.
	bool CinematicParent( int child, int parent, ulong owner, out Transform pose, int depth )
	{
		pose = default;
		if ( (uint)parent >= package.Exports.Length || owner >= (ulong)package.Exports.Length ||
			package.Exports[child].Outer != owner ) return false;
		ulong other = package.Exports[parent].Outer;
		if ( other == owner || other >= (ulong)package.Exports.Length ) return false;
		ulong level = package.Exports[(int)owner].Outer;
		if ( level >= (ulong)package.Exports.Length || package.Exports[(int)other].Outer != level ) return false;

		bool RootOf( ulong actor, int component )
		{
			if ( package.Exports[(int)actor].Class != 0x5cd11762a78f8fbd ||
				package.Exports[component].Class != Static ) return false;
			using var r = package.OpenExport( (int)actor );
			return UnversionedProperties.ReadHeader( r ) is [{ Index: 0, IsZero: false }, { Index: 62, IsZero: false }] &&
				r.ReadInt32() == component + 1 && r.ReadInt32() == component + 1;
		}
		return RootOf( owner, child ) && RootOf( other, parent ) && Parent( parent, other, out pose, depth );
	}

	// The fake-light Blueprints use non-solid engine cubes as placement guides
	// for the projector. They do not supply the light's projected material.
	bool DecalGuide( int index, ulong owner, StaticPart part, Func<string, ulong> lookup )
	{
		if ( part.Collision || part.Mesh != "/Engine/BasicShapes/Cube" || part.Materials is not [var material] ||
			material == 0 || material != lookup?.Invoke( "/Engine/BasicShapes/BasicShapeMaterial" ) ||
			(uint)part.Parent >= package.Exports.Length ) return false;
		var parent = package.Exports[part.Parent];
		const string folder = "/Game/_Stalker_2/Blueprints/Lights_Ready/BP_Decal_fake_light/";
		return parent.Class == Projector && parent.Outer == owner &&
			package.TryTemplate( index, out var path, out _ ) &&
			path is folder + "BP_DecalFakeRectLight" or folder + "BP_DecalFakeSpotLight" &&
			package.TryTemplate( part.Parent, out var source, out _ ) && source == path;
	}

	// The observed standalone SMC layout ends in a null GUID, empty LODs,
	// cooked flag and empty streaming metadata. Slots 188, 200 and 202
	// have independent one-byte values immediately before that trailer.
	internal static int FreePoseOffset( ReadOnlySpan<byte> bytes, int minimum, int vectors, bool slot188,
		bool slot202 = false, bool slot200 = false, bool slot169 = false, bool slot192 = false )
	{
		if ( vectors is < 1 or > 3 || minimum < 0 ) return -1;
		int end = bytes.Length - 20 - (slot202 ? 1 : 0);
		int tail = end - (slot200 ? 1 : 0) - (slot192 ? 8 : 0);
		int poseEnd = tail - (slot188 ? 1 : 0);
		int pos = poseEnd - 24 * (vectors + (slot169 ? 1 : 0));
		if ( pos < minimum || !ValidStaticTrailer( bytes ) ||
			slot202 && bytes[^21] != 3 || slot200 && bytes[end - 1] != 0 ||
			slot192 && BitConverter.ToUInt64( bytes[tail..] ) != 1 || slot188 && bytes[poseEnd] > 2 ) return -1;
		return pos;
	}

	internal static bool ValidStaticTrailer( ReadOnlySpan<byte> bytes ) => bytes.Length >= 20 &&
		BitConverter.ToUInt64( bytes[^20..] ) == 0 && BitConverter.ToInt32( bytes[^12..] ) == 0 &&
		BitConverter.ToInt32( bytes[^8..] ) == 1 && BitConverter.ToInt32( bytes[^4..] ) == 0;

	bool TryPrefabChild( int index, ZenPackage.Export e, StaticPart component )
	{
		if ( (uint)component.Parent >= package.Exports.Length || cell is not { } source ) return false;
		var root = package.Exports[component.Parent];
		if ( root.Outer == e.Outer || root.Class is not (PrefabComponent or Static) ||
			!PrefabMember( index, e.Outer, out var family, out var member ) ||
			!PrefabRoot( component.Parent, package.Exports[(int)e.Outer].Outer, family, 0, out var parent, out var owner ) ) return false;
		var pose = component.Compose( parent );
		if ( owner is { IsPlaced: false } ||
			source.DistanceSquared( UnrealSpace.Direction( parent.Position ) * 2.54f ) > source.Span * source.Span )
		{
			// Nested prefabs retain a local frame under the outer prefab.
			// Its final actor tag identifies the matching set of cooked instances.
			result.PrefabPieces.Add( new( family, component.Mesh, pose, member ) );
			result.Unplaced++;
			return true;
		}
		bool scatter = IsClutter( component.Mesh );
		string key = !scatter && component.Materials != null ? Catalog.MaterialKey( component.Materials ) : null;
		result.Scene.Meshes.Add( new( Path.GetFileName( component.Mesh ), component.Mesh, pose,
			component.Collision && !scatter, scatter, key )
		{ HideRenderer = WorldVisibility.CollisionOnly( component ), PrefabId = owner?.Id } );
		return true;
	}

	// Only follow explicit cross-actor links inside this level. A static
	// parent must belong to the same prefab and be its owner's root.
	bool PrefabRoot( int index, ulong level, Guid family, int depth, out Transform pose, out WorldPrefabRoot owner )
	{
		pose = default;
		owner = null;
		if ( depth >= 16 || (uint)index >= package.Exports.Length ) return false;
		var root = package.Exports[index];
		if ( root.Outer >= (ulong)package.Exports.Length ) return false;
		var actor = package.Exports[(int)root.Outer];
		if ( actor.Outer != level ) return false;
		if ( prefabRoots.TryGetValue( (index, family), out var cached ) )
		{
			(pose, owner) = cached;
			return true;
		}
		if ( root.Class == Static )
		{
			using var r = package.OpenExport( index );
			var fields = UnversionedProperties.ReadHeader( r );
			if ( !PrefabMember( index, root.Outer, out var group, out _ ) || group != family ||
				!StaticPart.Read( package, r, fields, materialId, StaticPart.Empty, out var part ) ||
				part.Socket != null || !isMesh( part.Mesh ) ) return false;
			pose = part.Pose;
			if ( part.Parent >= 0 )
			{
				if ( !PrefabRoot( part.Parent, level, family, depth + 1, out var parent, out owner ) ) return false;
				pose = part.Compose( parent );
			}
			// A tagged prefab root at its local origin can omit the entire
			// transform. Its identity is valid only in that family's frame.
			else if ( !fields.Any( f => f.Index == 166 && !f.IsZero ) &&
				!(fields is [{ Index: 4, IsZero: false }] && DefaultPrefabPose( index, r.BaseStream.Position )) ) return false;
		}
		else
		{
			owner = ReadPrefab( index, templates?.IsPrefab, depth );
			if ( owner == null || owner.Family != Guid.Empty && owner.Family != family ) return false;
			pose = owner.World;
		}
		prefabRoots[(index, family)] = (pose, owner);
		return true;
	}

	bool DefaultPrefabPose( int index, long typedEnd )
	{
		var bytes = package.ExportBytes( index );
		return typedEnd == bytes.Length - 20 && ValidStaticTrailer( bytes );
	}

	bool PrefabMember( int component, ulong owner, out Guid family, out Guid member )
	{
		family = member = default;
		if ( owner >= (ulong)package.Exports.Length || package.Exports[(int)owner].Class != 0x6a6d89e2d299c707 ) return false;
		using var r = package.OpenExport( (int)owner );
		var fields = UnversionedProperties.ReadHeader( r );
		if ( fields.Count != 3 || fields[0].Index != 0 || fields[1].Index != 62 ||
			fields[2].Index != 65 || fields.Any( f => f.IsZero ) ) return false;
		// AStaticMeshActor.StaticMeshComponent and AActor.RootComponent must
		// both point to this component. The final array contains actor tags.
		if ( r.ReadInt32() != component + 1 || r.ReadInt32() != component + 1 ) return false;
		family = ReadPrefabFamily( r, out member );
		return family != Guid.Empty;
	}

	Guid ReadPrefabFamily( BinaryReader r, out Guid member )
	{
		member = default;
		Guid family = default;
		int count = r.Count( 64 );
		for ( int n = 0; n < count; ++n )
		{
			string tag = package.ReadName( r );
			if ( tag.Length == 72 && tag.StartsWith( "PREFAB-", StringComparison.Ordinal ) && tag[39] == ':' &&
				Guid.TryParseExact( tag[7..39], "N", out var id ) && Guid.TryParseExact( tag[40..], "N", out var child ) )
				(family, member) = (id, child);
		}
		return family;
	}

	// ISM subclasses add fields before UStaticMeshComponent. BodyInstance and HISM cluster
	// trees have variable sizes. Bound the search by the export, mesh type and same-owner root.
	bool Mesh( int i, ZenPackage.Export e, List<UnversionedProperties.Slot> fields, BinaryReader r, bool physicsOnly )
	{
		int shift = StaticPart.Shift( e.Class );
		bool Has( int field ) => fields.Any( f => !f.IsZero && f.Index == field + shift );
		var lookup = materialId ?? templates?.MaterialId;
		// Some scenario MainGrid packages contain a second hierarchy of
		// generated landmark proxies. Their private vertices are world-space.
		// Do not emit them over the detailed meshes as ordinary attachments.
		if ( shift == 0 && cell is { Grid: WorldGrid.MainGrid, Level: 9, Layer.Length: > 0 } &&
			e.Outer < (ulong)package.Exports.Length && package.Exports[(int)e.Outer] is { Class: 0x68ca3d11ac3975c0 } actor &&
			actor.Name.StartsWith( "HLOD_WM_Simplified_Landmark_L", StringComparison.Ordinal ) &&
			fields is [{ Index: 4, IsZero: false }, ..] )
		{
			int local = r.ReadInt32() - 1;
			if ( (uint)local >= package.Exports.Length ||
				package.Exports[local] is not { Class: 0x407cde1a593e47cf, Outer: ulong.MaxValue } ) return false;
			result.DeferredHlod++;
			return true;
		}
		if ( shift == 0 && cell is { } sourceCell && e.Outer < (ulong)package.Exports.Length &&
			package.Exports[(int)e.Outer].Class == WorldCables.Actor )
		{
			if ( physicsOnly ) return true;
			if ( !WorldCables.Read( package, i, sourceCell.Chunk.Id.Package, out var cable, out _, out var material ) ||
				lookup?.Invoke( material ) == 0 ) return false;
			if ( cable == null ) result.Suppressed++;
			else result.Cables.Add( cable );
			return true;
		}
		// Empty hierarchical components use the same zero-instance footer as
		// foliage. A Blueprint may have no mesh assigned to its unused variants.
		if ( (e.Class == Hierarchical || e.Class == Foliage && e.Outer < (ulong)package.Exports.Length &&
			package.Exports[(int)e.Outer].Class == FoliageActor) &&
			EmptyFoliage( package.ExportBytes( i )[(int)r.BaseStream.Position..] ) )
		{
			result.Suppressed++;
			return true;
		}
		StaticPart inherited = default;
		bool hasTemplate = templates != null && templates.TryGet( package, i, out inherited );
		if ( !hasTemplate ) inherited = StaticPart.Empty;
		// Optional supports, railing variants and cupboard glass can retain
		// attachment and material data even when no mesh was assigned anywhere
		// in the archetype chain. Do not infer this from a failed lookup.
		if ( (inherited.Unassigned || !hasTemplate && StaticPart.EmptyArchetype( package, i )) &&
			!fields.Any( f => f.Index == 4 + shift ) )
		{
			if ( !StaticPart.Read( package, r, fields, lookup, inherited, out _, shift ) ) return false;
			result.Unassigned++;
			return true;
		}
		if ( shift == 0 && hasTemplate )
		{
			long startAt = r.BaseStream.Position;
			if ( StaticPart.Read( package, r, fields, lookup, inherited, out var part ) )
			{
				if ( part.HiddenSensor )
				{
					result.Suppressed++;
					return true;
				}
				if ( part.Mesh == null && fields.Any( f => f.Index == 4 && f.IsZero ) )
				{
					// An explicit null overrides the Blueprint mesh, even if the
					// component still serves as an attachment frame for children.
					result.Suppressed++;
					return true;
				}
				if ( !Has( 4 ) && part.Mesh == "/Engine/BasicShapes/Cube" &&
					!fields.Any( f => f.Index is 43 or 174 or 180 ) && DecalGuide( i, e.Outer, part, lookup ) )
				{
					result.Suppressed++;
					return true;
				}
				if ( !isMesh( part.Mesh ) || !Place( part, fields, e.Outer, out var pose, child: i ) ) return false;
				if ( part.Suppress( lookup, templates.VolumeMaterial ) )
				{
					result.Suppressed++;
					return true;
				}
				bool scatter = IsClutter( part.Mesh );
				string key = !scatter && part.Materials != null ? Catalog.MaterialKey( part.Materials ) : null;
				result.Scene.Meshes.Add( new( Path.GetFileName( part.Mesh ), part.Mesh, pose, part.Collision && !scatter, scatter, key )
				{ HideRenderer = WorldVisibility.CollisionOnly( part ) } );
				if ( !Has( 4 ) ) result.Inherited++;
				return true;
			}
			r.BaseStream.Position = startAt;
		}
		bool explicitMesh = Has( 4 );
		if ( !explicitMesh && (shift == 0 || inherited.Mesh == null) ) return false;
		var bytes = package.ExportBytes( i );
		int start = (int)r.BaseStream.Position;
		int marker = shift == 0 ? bytes.Length : InstanceBlock( bytes, start );
		if ( marker < 0 ) return false;
		string mesh = explicitMesh ? null : inherited.Mesh;
		int at = start;
		// In this cook the static mesh property is the first imported static mesh in the component.
		for ( ; explicitMesh && at <= marker - 4; at++ )
		{
			if ( bytes[at + 3] != 255 ) continue;
			var path = package.ImportedPath( BitConverter.ToInt32( bytes[at..] ) );
			if ( path == null || !isMesh( path ) ) continue;
			mesh = path;
			break;
		}
		if ( mesh == null ) return false;
		// The ISM prefix varies, but once the mesh property is located the
		// same normalized FBodyInstance and material slots follow. A layout
		// we cannot walk must retain the template's collision decision.
		long typedEnd = -1;
		var component = inherited;
		try
		{
			r.BaseStream.Position = at;
			bool complete = StaticPart.Read( package, r, fields, lookup, inherited, out var value, shift, explicitMesh );
			// A later unsupported attachment field does not invalidate an
			// already decoded material array or explicit collision profile.
			if ( value.Mesh == mesh && r.BaseStream.Position <= marker )
			{
				component = value;
				if ( complete ) typedEnd = r.BaseStream.Position;
			}
		}
		catch ( Exception ex ) when ( ex is InvalidDataException or EndOfStreamException or NotSupportedException ) { }
		r.BaseStream.Position = start;
		bool typed = typedEnd >= 0;
		if ( !explicitMesh && !typed ) return false;
		if ( component.Socket != null && (!typed || !Has( 162 )) ) return false;
		component.Mesh = mesh;
		if ( component.Suppress( lookup, templates?.VolumeMaterial ) )
		{
			result.Suppressed++;
			return true;
		}
		Transform world;
		if ( Has( 162 ) && typed )
		{
			if ( shift == 0 && component.Socket == null && TryPrefabChild( i, e, component ) ) return true;
			if ( !Place( component, fields, e.Outer, out world, shift: shift, child: shift == 0 ? i : -1 ) ) return false;
		}
		else if ( Has( 162 ) )
		{
			Transform parent = default;
			int p = at + 4;
			for ( ; p <= marker - 4; p++ )
			{
				// Only a typed attachment can name a static mesh parent. Searching
				// for any sibling index here would misread unrelated integers.
				int index = BitConverter.ToInt32( bytes[p..] ) - 1;
				if ( (uint)index < package.Exports.Length && package.Exports[index].Class == Root &&
					Parent( index, e.Outer, out parent ) ) break;
			}
			if ( p > marker - 4 || Has( 163 ) || Has( 164 ) || Has( 165 ) ) return false;
			r.BaseStream.Position = p + 4;
			world = parent.ToWorld( Pose( r, fields, 161 + shift ) );
			if ( r.BaseStream.Position > marker ) return false;
		}
		else
		{
			if ( shift != 0 || fields.Any( f => f.Index > 169 && f.Index is not (188 or 192 or 200 or 202) && !f.IsZero ) ) return false;
			// The eight-byte suffix is verified for cinematic static mesh actors only.
			if ( Has( 192 ) && (e.Outer >= (ulong)package.Exports.Length ||
				package.Exports[(int)e.Outer].Class != 0x5cd11762a78f8fbd) ) return false;
			int count = (Has( 166 ) ? 1 : 0) + (Has( 167 ) ? 1 : 0) + (Has( 168 ) ? 1 : 0);
			if ( count == 0 && fields is ([{ Index: 4, IsZero: false }] or
				[{ Index: 4, IsZero: false }, { Index: 145, IsZero: false }]) && DefaultPrefabPose( i, typedEnd ) &&
				PrefabMember( i, e.Outer, out var originFamily, out var originMember ) )
			{
				result.PrefabPieces.Add( new( originFamily, mesh, Transform.Zero, originMember ) );
				result.Unplaced++;
				return true;
			}
			int pos = FreePoseOffset( bytes, at + 4, count, Has( 188 ), Has( 202 ), Has( 200 ), Has( 169 ), Has( 192 ) );
			if ( pos < 0 ) return false;
			// Independently cross-check the offset against the forward walk
			// through the custom primitive data, body and transform.
			if ( (Has( 169 ) || Has( 188 ) || Has( 192 ) || Has( 200 ) || Has( 202 )) &&
				(!typed || typedEnd != pos + 24 * (count + (Has( 169 ) ? 1 : 0))) ) return false;
			r.BaseStream.Position = pos;
			world = Pose( r, fields, 161 );
			// Authoring-local offsets also occur in Architecture. The real
			// meshes are instanced across grids in the same partition cell.
			if ( cell is { } source &&
				source.DistanceSquared( UnrealSpace.Direction( world.Position ) * 2.54f ) > source.Span * source.Span &&
				PrefabMember( i, e.Outer, out var family, out var member ) )
			{
				result.PrefabPieces.Add( new( family, mesh, world, member ) );
				result.Unplaced++;
				return true;
			}
			if ( !Has( 166 ) ) return false;
		}

		bool clutter = IsClutter( mesh );
		bool collision = component.Collision && !clutter;
		// Foliage and nonblocking instanced decorations can have very large
		// instance arrays. No individual poses are needed for these.
		if ( physicsOnly && !collision && !WorldWater.IsPlane( mesh ) ) return true;
		string overrides = !clutter && component.Materials != null ? Catalog.MaterialKey( component.Materials ) : null;
		string name = mesh[(mesh.LastIndexOf( '/' ) + 1)..];
		if ( shift == 0 )
		{
			result.Scene.Meshes.Add( new( name, mesh, world, collision, clutter, overrides )
			{ HideRenderer = WorldVisibility.CollisionOnly( component ) } );
			return true;
		}

		int instances = BitConverter.ToInt32( bytes[(marker + 4)..] );
		if ( instances == 1 && world.Scale.x == 0 && CollapsedX( bytes[(marker + 8)..] ) )
		{
			// Zero-length spans carry a matching zero basis in their sole
			// instance. They do not define a rotation or renderable geometry.
			result.Suppressed++;
			return true;
		}
		ReadOnlySpan<byte> paint = default;
		bool pipe = false;
		if ( e.Class == Instanced && e.Outer < (ulong)package.Exports.Length &&
			package.Exports[(int)e.Outer].Class == ActorPackInstance &&
			fields is [{ Index: 4, IsZero: false }, { Index: 5, IsZero: false }, ..] )
		{
			var properties = bytes[start..marker];
			var tail = bytes[(marker + 8 + instances * 40)..];
			if ( mesh.StartsWith( PipePaint.Root, StringComparison.OrdinalIgnoreCase ) )
			{
				paint = WindowPaint.PackedRows( properties, tail, instances );
				pipe = !paint.IsEmpty && PipePaint.Applies( mesh, Has( 43 ), component.Materials, lookup );
				if ( !pipe ) paint = default;
			}
			else paint = WindowPaint.Records( mesh, properties, tail, instances );
		}
		int before = result.Instances;
		for ( int j = 0; j < instances; ++j )
		{
			if ( !WorldTransform.Instance( bytes[(marker + 8 + j * 40)..], out var local ) ) continue;
			byte? id = WindowPaint.Index( paint, j );
			result.Scene.Meshes.Add( new( name, mesh, world.ToWorld( local ), collision, clutter, overrides )
			{
				HideRenderer = WorldVisibility.CollisionOnly( component ),
				WindowPaintIndex = pipe ? null : id,
				MetalPaintIndex = pipe ? id : null
			} );
			result.Instances++;
		}
		if ( !explicitMesh && result.Instances > before ) result.Inherited++;
		return result.Instances > before;
	}

	internal static int InstanceBlock( ReadOnlySpan<byte> bytes, int start )
	{
		for ( int i = Math.Max( start, 9 ); i <= bytes.Length - 48; i++ )
		{
			if ( bytes[i] != 40 || bytes[i - 1] != 3 || BitConverter.ToInt32( bytes[i..] ) != 40 ||
				BitConverter.ToInt32( bytes[(i - 5)..] ) != 1 || BitConverter.ToInt32( bytes[(i - 9)..] ) != 1 ) continue;
			int count = BitConverter.ToInt32( bytes[(i + 4)..] );
			if ( count is < 1 or > 250000 || count > (bytes.Length - i - 8) / 40 ) continue;
			if ( BitConverter.ToSingle( bytes[(i + 44)..] ) == 1 && BitConverter.ToSingle( bytes[(i + 4 + count * 40)..] ) == 1 )
				return i;
		}
		return -1;
	}

	// ISM/HISM is a storage optimization used by walls and roofs too. Only
	// explicitly recognized scatter assets belong to the infinite Clutter grid.
	internal static bool IsClutter( string mesh )
	{
		bool In( string part ) => mesh.Contains( part, StringComparison.OrdinalIgnoreCase );
		if ( In( "/sm_gar_burn_debris_small_" ) || In( "/garbage/leaves/" ) || In( "/garbage/straw/" ) ) return true;
		if ( In( "/architecture/" ) || In( "/buildings/" ) || In( "/bridges/" ) ) return false;
		if ( In( "/sm_pebble" ) || In( "/sm_roc_small_" ) || In( "/sm_rock_small_" ) ||
			In( "/sm_env_stone_small_" ) || In( "/sm_env_stone_cave_03_deb_small_" ) ) return true;
		return In( "/nature/grass/" ) || In( "/nature/trees/" ) || In( "/nature/bush/" ) || In( "/nature/water/duckweed/" ) ||
			In( "/nature/branches/" ) || In( "/nature/mushroom/" ) || In( "/nature/moss/" ) ||
			In( "/nature/snag/" ) || In( "/foliage/" ) || (In( "/nature/dlc_" ) &&
			(In( "/sm_gra_" ) || In( "/sm_tre_" ) || In( "/sm_bsh_" ) || In( "/sm_bush_" )));
	}

	internal static bool IsLevelGeometry( string mesh, WorldGrid grid )
	{
		bool In( string part ) => mesh.Contains( part, StringComparison.OrdinalIgnoreCase );
		if ( IsClutter( mesh ) || In( "/debris/" ) || In( "/garbage/" ) || In( "/sm_roa_moss" ) ) return false;
		return grid == WorldGrid.Architecture || In( "/architecture/" ) || In( "/buildings/" ) ||
			In( "/nature/" ) || In( "/sm_rock" ) || In( "/sm_env_stone_" ) ||
			In( "/bridges/" ) || In( "/roads/" ) || In( "/roadgenmesh/" ) || In( "/structures/" ) ||
			In( "_bridge_" ) || In( "_wall_" ) || In( "_roof_" ) || In( "_floor_" ) || In( "_fence_" );
	}

	WorldDecal Decal( int index, ZenPackage.Export e )
	{
		using var r = package.OpenExport( index );
		var fields = UnversionedProperties.ReadHeader( r );
		int order = 0;
		string material = null;
		Transform parent = Transform.Zero;
		bool attached = false;
		var half = WorldDecal.DefaultHalfSize;
		foreach ( var f in fields )
		{
			if ( f.Index >= 16 ) break;
			if ( f.IsZero )
			{
				if ( f.Index == 9 ) return null;
				continue;
			}
			switch ( f.Index )
			{
				case 0: material = package.ImportedPath( r.ReadInt32() ); break;
				case 2: order = r.ReadInt32(); break;
				case 3: r.ReadSingle(); break; // FadeScreenSize
				case 9: half = WorldTransform.Vector( r ); break;
				case 12:
					if ( !Parent( r.ReadInt32() - 1, e.Outer, out parent ) ) return null;
					attached = true;
					break;
				default: return null;
			}
		}
		if ( material == null || materialId?.Invoke( material ) == 0 ||
			!attached && !fields.Any( f => f.Index == 16 && !f.IsZero ) ||
			fields.Any( f => f.Index == 18 && f.IsZero ) ) return null;
		var pose = Pose( r, fields, 11 );
		if ( attached ) pose = parent.ToWorld( pose );
		return WorldDecal.Create( package.Name + "#" + index, material, pose, half, order );
	}

	bool Light( int i, ZenPackage.Export e, List<UnversionedProperties.Slot> fields, BinaryReader r )
	{
		var lamp = templates?.Lights.Defaults( templates, package, i ) ?? new LightPart( e.Class );
		lamp.HasLocation = false;
		if ( !lamp.Apply( r, fields ) ) return false;
		if ( !lamp.Enabled ) return true;
		// Native light instances store deltas. Restore the nominal scalar
		// only for verified standalone actors with authored units and pose.
		// An explicit zero, NaN or unresolved Blueprint never takes this path.
		if ( float.IsNaN( lamp.Intensity ) && lamp.Parent < 0 && lamp.HasLocation && lamp.Units == LightUnits.Lumens &&
			!fields.Exists( f => f.Index == (e.Class == LightPart.Spot ? 68 : 66) ) && NativeLightRoot( i ) )
			lamp.Intensity = 8;
		// Some cooked fixtures have an unclamped inner cone. Retain the
		// authored outer limit so a bad inner angle cannot widen the beam.
		if ( e.Class == LightPart.Spot && lamp.Inner > lamp.Outer && lamp.Inner <= 180 && lamp.Outer is > 0 and < 90 )
			lamp.Inner = lamp.Outer;
		// A class default position is local to its actor and is never a world anchor.
		if ( !lamp.Valid || lamp.Parent < 0 && !lamp.HasLocation )
			return false;
		var world = WorldTransform.Relative( lamp.Location, lamp.Angles, Vector3.One );
		if ( lamp.Parent >= 0 )
		{
			if ( !Parent( lamp.Parent, e.Outer, out var parent ) &&
				!FixtureParent( i, e.Outer, lamp.Parent, out parent ) ) return false;
			world = parent.ToWorld( world );
		}
		result.Scene.Lights.Add( lamp.ToLight( e.Name, world ) );
		return true;
	}

	// A separate light actor can attach to a fixture or another light.
	// Only follow a verified root in the same streaming level.
	bool FixtureParent( int light, ulong owner, int parent, out Transform pose )
	{
		pose = default;
		var exports = package.Exports;
		if ( owner >= (ulong)exports.Length || (uint)parent >= exports.Length ) return false;
		var source = exports[(int)owner];
		var root = exports[parent];
		if ( root.Outer == owner || root.Outer >= (ulong)exports.Length || source.Outer >= (ulong)exports.Length ||
			exports[(int)root.Outer].Outer != source.Outer || !NativeLightRoot( light ) ) return false;
		if ( root.Class is LightPart.Point or LightPart.Spot )
			return NativeLightRoot( parent ) && Parent( parent, root.Outer, out pose );
		if ( root.Class != Root ) return false;
		if ( FixtureRoot( parent ) ) return Parent( parent, root.Outer, out pose );
		if ( root.Name != "DefaultRootComponent" ) return false;
		using var r = package.OpenExport( parent );
		var fields = UnversionedProperties.ReadHeader( r );
		if ( !fields.Any( f => f.Index == 5 && !f.IsZero ) || fields.Any( f => f.Index is < 5 or > 7 ) ) return false;
		pose = Pose( r, fields, 0 );
		return r.BaseStream.Length - r.BaseStream.Position == 8 && r.ReadUInt64() == 0;
	}

	public static WorldContent Baked( ZenPackage p, Func<string, bool> isMesh )
	{
		int i = Array.FindIndex( p.Exports, e => e.Class == 0x4a3d1f16b40ab1b6 );
		if ( i < 0 ) return new();
		using var r = p.OpenExport( i );
		int x = 0, y = 0, size = 0;
		foreach ( var f in UnversionedProperties.ReadHeader( r ) )
		{
			if ( f.IsZero ) continue;
			switch ( f.Index )
			{
				case 0: r.RequireBytes( 16 ); r.BaseStream.Position += 16; break;
				case 1: x = r.ReadInt32(); break;
				case 2: y = r.ReadInt32(); break;
				case 3: size = r.ReadInt32(); break;
				case 4:
					var min = WorldTransform.Vector( r );
					var max = WorldTransform.Vector( r );
					if ( size != 254 || !UnrealSpace.Finite( min ) || !UnrealSpace.Finite( max ) ||
						min.x != x * 100 || min.y != y * 100 || max.x - min.x != size * 100 || max.y - min.y != size * 100 )
						throw new InvalidDataException( "Invalid baked foliage bounds." );
					var batch = new FoliageBatch( p.Names.Where( isMesh ).ToArray(), min, max, p.BulkMap.Length, p.BulkMap.Sum( b => b.Size ) );
					bool distant = p.Exports[i].Name.StartsWith( "BakedFoliageDistantTrees_", StringComparison.Ordinal );
					if ( distant || p.Exports[i].Name.StartsWith( "BakedFoliage_", StringComparison.Ordinal ) )
						batch.ReadClusters( p, r, isMesh, distant );
					return new() { Foliage = batch };
				default: return new();
			}
		}
		return new();
	}

	public static WorldEnvironment Weather( ZenPackage p )
	{
		int i = Array.FindIndex( p.Exports, e => e.Class == 0x44b97178783a1431 && e.Name == "ExponentialHeightFog" );
		if ( i < 0 ) return default;
		var owner = p.Exports[i].Outer;
		bool Has( ulong id ) => Array.Exists( p.Exports, e => e.Class == id && e.Outer == owner );
		using var r = p.OpenExport( i );
		var first = UnversionedProperties.ReadHeader( r ).FirstOrDefault();
		float density = first.Index == 0 && !first.IsZero ? r.ReadSingle() : 0;
		return new( Has( 0x602e8be94ff98fbb ), Has( 0x697fbe5a3dbb9cc5 ), Has( 0x4ec31ff54fba6831 ),
			float.IsFinite( density ) ? Math.Clamp( density, 0, 1 ) : 0 );
	}
}
