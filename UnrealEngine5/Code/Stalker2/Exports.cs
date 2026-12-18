using System;
using System.IO;
using UnrealEngine5.Base;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>STALKER 2's cooked UE5.5 unversioned property slots. Fail closed on an unknown serialized field.</summary>
internal static partial class Exports
{
	const ulong TextureClass = 0x5b93bca796d1fa6f;
	const ulong MeshClass = 0x407cde1a593e47cf;

	static BinaryReader Open( ZenPackage package, ulong type )
	{
		for ( int i = 0; i < package.Exports.Length; ++i )
			if ( package.Exports[i].Class == type && package.Exports[i].Outer == ulong.MaxValue )
				return package.OpenExport( i );
		throw new InvalidDataException( $"Missing main export in {package.Name}." );
	}

	static void Guid( BinaryReader r )
	{
		if ( r.Bool32() ) r.BaseStream.Position += 16;
	}

	public static CookedTexture Texture( ZenPackage package, Func<BulkData, byte[]> bulk, int maxDimension = 16384 )
	{
		const ulong arrayClass = 0x6b74936cc124e6fb;
		if ( Array.Exists( package.Exports, e => e.Class == arrayClass && e.Outer == ulong.MaxValue ) )
		{
			using var array = Open( package, arrayClass );
			foreach ( var field in UnversionedProperties.ReadHeader( array ) )
			{
				if ( field.IsZero ) continue;
				array.BaseStream.Position += field.Index switch
				{
					3 => 16,
					5 => 4,
					0 or 1 or 2 or 6 or 7 or 8 or 10 or 13 or 15 or 26 => 1,
					_ => throw new NotSupportedException( $"Unknown array texture field {field.Index}." )
				};
			}
			Guid( array );
			return CookedTexture.ReadTexture2D( array, package, bulk, maxDimension: maxDimension, array: true );
		}
		if ( Array.Exists( package.Exports, e => e.Class == 0x69a8bd83f3bed06a && e.Outer == ulong.MaxValue ) )
		{
			// UTextureLightProfile adds Brightness and TextureMultiplier before UTexture2D.
			using var profile = Open( package, 0x69a8bd83f3bed06a );
			return Texture( package, profile, bulk, maxDimension: maxDimension, profile: true );
		}
		if ( Array.Exists( package.Exports, e => e.Class == 0x61ff31428abdc8ae && e.Outer == ulong.MaxValue ) )
		{
			using var cube = Open( package, 0x61ff31428abdc8ae );
			foreach ( var field in UnversionedProperties.ReadHeader( cube ) )
			{
				if ( field.IsZero ) continue;
				cube.BaseStream.Position += field.Index switch
				{
					0 => 16,
					2 => 4,
					3 or 8 or 12 => 1,
					_ => throw new NotSupportedException( $"Unknown cube field {field.Index}." )
				};
			}
			Guid( cube );
			return CookedTexture.ReadTexture2D( cube, package, bulk, maxDimension: maxDimension, cube: true );
		}
		using var r = Open( package, TextureClass );
		return Texture( package, r, bulk, maxDimension: maxDimension );
	}

	static CookedTexture Texture( ZenPackage package, BinaryReader r, Func<BulkData, byte[]> bulk, bool topMipOnly = false, int maxDimension = 16384, bool profile = false )
	{
		foreach ( var slot in UnversionedProperties.ReadHeader( r ) )
		{
			if ( slot.IsZero ) continue;
			int field = slot.Index - (profile ? 2 : 0);
			r.BaseStream.Position += field switch
			{
				-2 or -1 => 4,
				2 or 3 or 8 or 9 or 10 or 13 or 15 or 16 or 17 or 19 or 28 => 1,
				4 or 14 => 8,
				5 => 16,
				7 => 4,
				_ => throw new NotSupportedException( $"Texture property {slot.Index} in {package.Name}." )
			};
		}
		Guid( r );
		return CookedTexture.ReadTexture2D( r, package, bulk, topMipOnly, maxDimension );
	}

	internal static CookedTexture LocalTexture( ZenPackage package, int index, Func<BulkData, byte[]> bulk, int limit )
	{
		if ( (uint)index >= package.Exports.Length || package.Exports[index].Class != TextureClass )
			throw new InvalidDataException( "Expected a local Texture2D export." );
		using var r = package.OpenExport( index );
		return Texture( package, r, bulk, maxDimension: limit );
	}

	public static StaticMeshAsset Mesh( ZenPackage package, Func<BulkData, byte[]> bulk, out string[] strippedSlots )
		=> Mesh( package, bulk, out strippedSlots, -1 );

	// A generated HLOD level embeds many distinct UStaticMesh exports. Its
	// components point at these objects with local, positive package indices.
	static BinaryReader MeshReader( ZenPackage package, int index )
	{
		if ( index == -1 ) return Open( package, MeshClass );
		if ( (uint)index >= package.Exports.Length || package.Exports[index].Class != MeshClass )
			throw new InvalidDataException( "Expected a local static mesh export." );
		return package.OpenExport( index );
	}

	internal static StaticMeshAsset Mesh( ZenPackage package, Func<BulkData, byte[]> bulk, out string[] strippedSlots, int index )
	{
		using var r = MeshReader( package, index );
		int lodCount = MeshHeader( package, r, out var materials, out strippedSlots, out _ );
		var levels = StaticMeshLod.ReadLods( r, 5, new( package.BulkMap, bulk ), lodCount );
		if ( index == -1 && levels.Length == 1 && !RoadTile.IsRoad( package.Name ) && !WorldComponents.IsClutter( package.Name ) )
			levels = MeshReduction.Build( levels[0] );
		return new( levels, materials );
	}

	// Collision and RoadGen planning only consume the first resident geometry.
	// Walk the variable-size material records without resolving their references.
	internal static T FirstMesh<T>( ZenPackage package, Func<BulkData, byte[]> bulk,
		Func<BinaryReader, StaticMeshLod.Section[], bool, T> decode ) where T : class
	{
		using var r = MeshReader( package, -1 );
		int count = MeshHeader( package, r, out _, out _, out _, geometryOnly: true );
		return StaticMeshLod.ReadFirst( r, new( package.BulkMap, bulk ), count, decode );
	}

	internal static StaticMeshLod.Section[] ProxySections( ZenPackage package, int index, out string[] materials, out int[] local )
	{
		using var r = MeshReader( package, index );
		if ( MeshHeader( package, r, out materials, out _, out local ) != 1 )
			throw new NotSupportedException( "Expected a single baked HLOD level." );
		return StaticMeshLod.ReadSections( r, 5 );
	}

	static int MeshHeader( ZenPackage package, BinaryReader r, out string[] materials, out string[] strippedSlots, out int[] local,
		bool geometryOnly = false )
	{
		materials = [];
		local = null;
		strippedSlots = null;
		foreach ( var slot in UnversionedProperties.ReadHeader( r ) )
		{
			if ( slot.IsZero ) continue;
			switch ( slot.Index )
			{
				case 0 or 1 or 15 or 16 or 18 or 19 or 22 or 23 or 28 or 29 or 42 or 43: r.ReadByte(); break;
				case 6 or 7 or 8 or 12 or 14: r.ReadInt32(); break;
				case 3 or 30 or 34: SkipIndices( r ); break;
				case 5:
					int count = r.Count( 65536 );
					if ( !geometryOnly ) materials = new string[count];
					for ( int i = 0; i < count; ++i )
					{
						var path = MaterialSlot( r, package, out var hint, out int reference, geometryOnly );
						if ( geometryOnly ) continue;
						materials[i] = path;
						if ( reference > 0 ) (local ??= new int[materials.Length])[i] = reference;
						if ( hint == null ) continue;
						strippedSlots ??= new string[materials.Length];
						strippedSlots[i] = hint;
					}
					break;
				case 31 or 32: // Positive and negative bounds extensions, FVector3d
					r.RequireBytes( 24 );
					r.BaseStream.Position += 24;
					break;
				case 33: // FBoxSphereBounds, with large world coordinates
					foreach ( var field in UnversionedProperties.ReadHeader( r ) )
						if ( !field.IsZero ) r.BaseStream.Position += field.Index switch
						{
							0 or 1 => 24,
							2 => 8,
							_ => throw new NotSupportedException( "Unknown bounds field." )
						};
					break;
				default: throw new NotSupportedException( $"Static mesh property {slot.Index} in {package.Name}." );
			}
		}
		Guid( r );
		if ( (r.ReadUInt16() & 3) != 1 || !r.Bool32() ) throw new NotSupportedException( "Expected cooked static mesh render data." );
		r.BaseStream.Position += 24; // BodySetup, NavCollision, lighting GUID
		SkipIndices( r ); // Sockets
		return r.Count( 14 );
	}

	static void SkipIndices( BinaryReader r )
	{
		int count = r.Count( 65536 );
		r.BaseStream.Position += 4L * count;
	}

	static string MaterialSlot( BinaryReader r, ZenPackage package, out string hint, out int reference, bool geometryOnly )
	{
		reference = 0;
		string name = null, imported = null;
		foreach ( var field in UnversionedProperties.ReadHeader( r ) )
		{
			if ( field.IsZero ) continue;
			switch ( field.Index )
			{
				case 0: reference = r.ReadInt32(); break;
				case 1 or 2 when geometryOnly: r.ReadUInt64(); break;
				case 1: name = package.ReadName( r ); break;
				case 2: imported = package.ReadName( r ); break;
				case 3: // FMeshUVChannelInfo
					foreach ( var uv in UnversionedProperties.ReadHeader( r ) )
						if ( !uv.IsZero ) r.BaseStream.Position += uv.Index switch
						{
							0 or 1 => 1,
							>= 2 and <= 5 => 4,
							_ => throw new NotSupportedException( "Unknown UV channel field." )
						};
					break;
				default: throw new NotSupportedException( "Unknown material slot field." );
			}
		}
		// Only a null MaterialInterface means the cook explicitly omitted the
		// binding. Do not guess over a local dynamic instance or a bad import.
		hint = reference == 0 ? (name is null or "None" ? imported : name) : null;
		return geometryOnly ? null : package.ImportedPath( reference );
	}
}
