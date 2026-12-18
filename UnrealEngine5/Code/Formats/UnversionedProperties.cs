using System.Collections.Generic;
using System.IO;

namespace UnrealEngine5.Formats;

/// <summary>FUnversionedHeader identifies schema slots. The matching class schema supplies types and widths.</summary>
internal static class UnversionedProperties
{
	public readonly record struct Slot( int Index, bool IsZero );

	// Eagerly consume the header and zero mask, leaving the reader on the first serialized value.
	public static List<Slot> ReadHeader( BinaryReader reader )
	{
		var fragments = new List<ushort>();
		int bits = 0, slots = 0;
		while ( true )
		{
			ushort fragment = reader.ReadUInt16();
			fragments.Add( fragment );
			int count = fragment >> 9;
			slots += (fragment & 127) + count;
			if ( slots > 65536 || fragments.Count > 65536 ) throw new InvalidDataException( "Unversioned property header too large." );
			if ( (fragment & 128) != 0 ) bits += count;
			if ( (fragment & 256) != 0 ) break;
		}

		int size = bits <= 16 ? (bits + 7) / 8 : ((bits + 31) / 32) * 4;
		reader.RequireBytes( size );
		var mask = reader.ReadBytes( size );
		var result = new List<Slot>();
		int index = 0, bit = 0;
		foreach ( ushort fragment in fragments )
		{
			index += fragment & 127;
			bool masked = (fragment & 128) != 0;
			for ( int i = 0; i < fragment >> 9; ++i )
			{
				bool zero = masked && (mask[bit / 8] & (1 << (bit % 8))) != 0;
				result.Add( new( index++, zero ) );
				if ( masked ) ++bit;
			}
		}
		return result;
	}
}
