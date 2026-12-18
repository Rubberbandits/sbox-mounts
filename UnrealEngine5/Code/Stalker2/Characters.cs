using System;
using System.Collections.Generic;
using System.IO;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

internal static partial class Exports
{
	const ulong SkeletonClass = 0x6300bfd362d4e28b;
	const ulong SkeletalMeshClass = 0x42d93e6acfce1861;
	const ulong SequenceClass = 0x409ec78c8b98f8fa;

	public static AnimationSequence Animation( ZenPackage package, Func<string, Bone[]> resolve )
	{
		int index = Array.FindIndex( package.Exports, e => e.Class == SequenceClass && e.Outer == ulong.MaxValue );
		if ( index < 0 ) throw new InvalidDataException( "Missing animation export." );
		var data = package.ExportBytes( index );
		// The native compressed sequence follows variable-size notify and user properties.
		// Require both the serialized length and the embedded ACL header to agree with the track map.
		for ( int i = 0; i < Math.Min( data.Length - 110, 4 << 20 ); ++i )
		{
			if ( data[i] != 5 || data[i + 1] != 0 || BitConverter.ToInt32( data[(i + 2)..] ) != 1 ) continue;
			int count = BitConverter.ToInt32( data[(i + 10)..] );
			int curves = i + 14 + 4 * count;
			if ( count is < 1 or > 4096 || curves > data.Length - 12 ) continue;
			int names = BitConverter.ToInt32( data[curves..] );
			int start = curves + 12 + 8 * names;
			if ( names is < 0 or > 65536 || start > data.Length - 84 ) continue;
			int size = BitConverter.ToInt32( data[(start - 8)..] );
			if ( size < 12 || size > data.Length - start - 4 || BitConverter.ToInt32( data[(start - 4)..] ) != 0 ) continue;
			bool acl = size >= 84 && BitConverter.ToInt32( data[start..] ) == size &&
				BitConverter.ToUInt32( data[(start + 8)..] ) == 0xac11ac11 && BitConverter.ToInt32( data[(start + 16)..] ) == count;
			if ( !acl && !data[(start + size + 4)..].StartsWith( "AnimCompress_PerTrackCompression_"u8 ) ) continue;
			string skeleton = null;
			Bone[] bones = null;
			foreach ( string path in package.Dependencies )
			{
				if ( resolve( path ) is not { } reference ) continue;
				if ( bones != null ) throw new NotSupportedException( "Ambiguous animation skeleton." );
				skeleton = path;
				bones = reference;
			}
			if ( bones == null ) throw new InvalidDataException( "Missing animation skeleton." );
			var seen = new HashSet<int>();
			var map = new int[count];
			for ( int j = 0; j < count; ++j )
			{
				int bone = BitConverter.ToInt32( data[(i + 14 + 4 * j)..] );
				if ( (uint)bone >= bones.Length || !seen.Add( bone ) ) throw new InvalidDataException( "Invalid animation track map." );
				map[j] = bone;
			}
			var bind = Array.ConvertAll( bones, b => b.Local );
			var stream = data.Slice( start, size ).ToArray();
			if ( acl ) return new AclAnimation( stream, map, bind ).Decode( skeleton );
			// Legacy sequences keep the duration just before the skeleton import and two GUID fields.
			if ( i < 28 || package.ImportedPath( BitConverter.ToInt32( data[(i - 24)..] ) ) != skeleton ) return null;
			float duration = BitConverter.ToSingle( data[(i - 28)..] );
			using var r = package.OpenExport( index );
			r.BaseStream.Position = start + size;
			r.FString( 512 ); r.FString( 2048 );
			int curveBytes = r.Count( data.Length );
			r.BaseStream.Position += curveBytes;
			int frames = r.Count( 65536 );
			if ( r.ReadUInt32() != 0x06060602 || r.ReadInt32() != size - 12 * count ||
				r.ReadInt32() != 2 * count || r.ReadInt32() != count || r.ReadInt32() != 1 ) return null;
			return PerTrackAnimation.Decode( stream, map, bind, skeleton, frames, duration );
		}
		return null; // Another codec or external animation stream
	}

	public static Bone[] Skeleton( ZenPackage package )
	{
		var bones = Reference( package, SkeletonClass, out int offset, out int index );
		// Virtual bones are appended in property order. Their bind pose is the target relative
		// to the source. Animation track maps can address these extra bones directly.
		int count = Array.FindAll( package.Names, n => n.StartsWith( "VB ", StringComparison.Ordinal ) ).Length;
		if ( count == 0 ) return bones;
		var data = package.ExportBytes( index )[..offset];
		using var reader = package.OpenExport( index );
		for ( int start = 0; start <= data.Length - 4 - 26 * count; ++start )
		{
			if ( BitConverter.ToInt32( data[start..] ) != count || BitConverter.ToUInt16( data[(start + 4)..] ) != 0x700 ) continue;
			var result = new List<Bone>( bones );
			var world = new List<Transform>();
			foreach ( var bone in bones ) world.Add( bone.Parent < 0 ? bone.Local : world[bone.Parent].ToWorld( bone.Local ) );
			reader.BaseStream.Position = start + 4;
			for ( int j = 0; j < count; ++j )
			{
				if ( reader.ReadUInt16() != 0x700 ) break; // Three nonzero FName properties
				string source = package.ReadName( reader ), target = package.ReadName( reader ), name = package.ReadName( reader );
				int parent = result.FindIndex( b => b.Name == source ), destination = result.FindIndex( b => b.Name == target );
				if ( parent < 0 || destination < 0 || !name.StartsWith( "VB ", StringComparison.Ordinal ) ) break;
				result.Add( new( name, parent, world[parent].ToLocal( world[destination] ) ) );
				world.Add( world[destination] );
			}
			if ( result.Count == bones.Length + count ) return result.ToArray();
		}
		return bones;
	}

	public static SkeletalMesh Character( ZenPackage package, Func<BulkData, byte[]> bulk )
	{
		var bones = Reference( package, SkeletalMeshClass, out int offset, out int index );
		using var reader = package.OpenExport( index );
		var materials = MeshMaterials( reader, package, offset );
		reader.BaseStream.Position = offset + 12 + 104 * bones.Length;
		return SkeletalMesh.Read( reader, bones, materials, new( package.BulkMap, bulk ) );
	}

	// Editor-only LOD settings and user data vary. Locate the native FReferenceSkeleton by its
	// three matching array counts, then verify the parent tree and complete FName-to-index map.
	static Bone[] Reference( ZenPackage package, ulong type, out int offset, out int index )
	{
		index = Array.FindIndex( package.Exports, e => e.Class == type && e.Outer == ulong.MaxValue );
		if ( index < 0 ) throw new InvalidDataException( "Missing character export." );
		var data = package.ExportBytes( index );
		using var reader = package.OpenExport( index );
		for ( offset = 0; offset < Math.Min( data.Length - 115, 4 << 20 ); ++offset )
		{
			int count = BitConverter.ToInt32( data[offset..] );
			if ( count is < 1 or > 4096 || offset + 12 + 104 * count > data.Length ||
				BitConverter.ToInt32( data[(offset + 12)..] ) != -1 ||
				BitConverter.ToInt32( data[(offset + 4 + 12 * count)..] ) != count ||
				BitConverter.ToInt32( data[(offset + 8 + 92 * count)..] ) != count ) continue;
			reader.BaseStream.Position = offset + 4;
			var bones = new Bone[count];
			var names = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
			for ( int i = 0; i < count; ++i )
			{
				string name = package.ReadName( reader );
				int parent = reader.ReadInt32();
				if ( !names.Add( name ) || (i == 0 ? parent != -1 : (uint)parent >= i) )
					throw new InvalidDataException( "Invalid reference bone tree." );
				bones[i] = new( name, parent, default );
			}
			reader.ReadInt32();
			for ( int i = 0; i < count; ++i ) bones[i] = bones[i] with { Local = UnrealSpace.ReadTransform( reader ) };
			reader.ReadInt32();
			for ( int i = 0; i < count; ++i )
			{
				string name = package.ReadName( reader );
				int bone = reader.ReadInt32();
				if ( (uint)bone >= count || bones[bone].Name != name || !names.Remove( name ) )
					throw new InvalidDataException( "Invalid bone name map." );
			}
			return bones;
		}
		throw new NotSupportedException( $"Missing reference skeleton in {package.Name}." );
	}

	// Cooked FSkeletalMaterial has a 40-byte stride when ImportedMaterialSlotName is stripped.
	static string[] MeshMaterials( BinaryReader reader, ZenPackage package, int end )
	{
		for ( int count = 1; count <= 1024 && end >= 4 + count * 40; ++count )
		{
			reader.BaseStream.Position = end - 4 - count * 40;
			if ( reader.ReadInt32() != count ) continue;
			var materials = new string[count];
			for ( int i = 0; i < count; ++i )
			{
				materials[i] = package.ImportedPath( reader.ReadInt32() );
				package.ReadName( reader );
				if ( reader.Bool32() ) throw new NotSupportedException( "Unstripped material slot." );
				reader.BaseStream.Position += 24;
			}
			return materials;
		}
		return [];
	}
}
