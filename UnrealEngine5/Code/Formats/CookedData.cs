using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace UnrealEngine5.Formats;

/// <summary>Common little-endian fields in cooked UE5 payloads. Readers must be bounded to the export or bulk buffer.</summary>
internal static class CookedData
{
	public static bool Bool32( this BinaryReader reader ) => reader.ReadInt32() switch
	{
		0 => false,
		1 => true,
		_ => throw new InvalidDataException( "Invalid Unreal bool." )
	};

	public static int Count( this BinaryReader reader, int maximum )
	{
		int count = reader.ReadInt32();
		if ( count < 0 || count > maximum ) throw new InvalidDataException( $"Invalid element count {count}." );
		return count;
	}

	public static void RequireBytes( this BinaryReader reader, long size )
	{
		var stream = reader.BaseStream;
		if ( size < 0 || size > stream.Length - stream.Position ) throw new EndOfStreamException();
	}

	public static string FString( this BinaryReader reader, int maxChars )
	{
		int length = reader.ReadInt32();
		if ( length == 0 ) return "";
		if ( length < -maxChars || length > maxChars ) throw new InvalidDataException( "Invalid FString length." );
		int unit = length < 0 ? 2 : 1;
		int size = checked(Math.Abs( length ) * unit);
		reader.RequireBytes( size );
		var bytes = reader.ReadBytes( size );
		if ( bytes[^1] != 0 || (unit == 2 && bytes[^2] != 0) ) throw new InvalidDataException( "Unterminated FString." );
		return (unit == 2 ? Encoding.Unicode : Encoding.UTF8).GetString( bytes, 0, size - unit );
	}
}

/// <summary>FByteBulkData metadata. Offset is unadjusted. The package owns offset fixups and storage selection.</summary>
internal readonly record struct BulkData( uint Flags, long Offset, long Size, int CookedIndex = 0 )
{
	const uint AtEnd = 1, ForceInline = 1 << 6, SeparateFile = 1 << 8, MemoryMapped = 1 << 12;
	public bool Optional => (Flags & (1 << 11)) != 0;
	public bool Inline => (Flags & ForceInline) != 0 || (!Optional && (Flags & (AtEnd | SeparateFile | MemoryMapped)) == 0);
	public bool Unused => (Flags & (1 << 5)) != 0;
	public bool Compressed => (Flags & ((1 << 1) | (1 << 4))) != 0; // Zlib or LZO

	internal static BulkData ReadHeader( BinaryReader reader )
	{
		uint flags = reader.ReadUInt32();
		bool wide = (flags & (1 << 13)) != 0;
		long count = wide ? reader.ReadInt64() : reader.ReadInt32();
		long size = wide ? reader.ReadInt64() : reader.ReadUInt32();
		long offset = reader.ReadInt64();
		if ( count != size ) throw new InvalidDataException( "Expected uncompressed byte bulk data." );
		if ( (flags & (1 << 15)) != 0 ) reader.ReadUInt16(); // Legacy bad version field.
		if ( (flags & (1 << 14)) != 0 )
		{
			reader.ReadUInt32(); // Duplicate flags, size and offset.
			if ( wide ) reader.ReadInt64();
			else reader.ReadUInt32();
			reader.ReadInt64();
		}
		return new( flags, offset, size );
	}
}

/// <summary>Package-specific bulk lookup. Supply a map for indexed headers, or leave it null for serialized headers.</summary>
internal readonly record struct BulkSource( IReadOnlyList<BulkData> Map, Func<BulkData, byte[]> ReadExternal )
{
	public byte[] Read( BinaryReader reader, int maxBytes, bool skip = false )
	{
		var data = Map is { Count: > 0 } ? Map[reader.Count( Map.Count - 1 )] : BulkData.ReadHeader( reader );
		if ( data.Size == 0 || data.Unused ) return null;
		if ( data.Size < 0 || data.Size > maxBytes ) throw new InvalidDataException( $"Invalid bulk size {data.Size}." );
		if ( data.Compressed ) throw new NotSupportedException( "Compressed FByteBulkData." );
		if ( skip )
		{
			if ( data.Inline )
			{
				reader.RequireBytes( data.Size );
				reader.BaseStream.Position += data.Size;
			}
			return null;
		}

		if ( data.Inline )
		{
			reader.RequireBytes( data.Size );
			return reader.ReadBytes( (int)data.Size );
		}

		var bytes = ReadExternal?.Invoke( data );
		if ( bytes is null && data.Optional ) return null;
		if ( bytes is null || bytes.Length != data.Size ) throw new InvalidDataException( $"Missing or short bulk data at {data.Offset}." );
		return bytes;
	}
}
