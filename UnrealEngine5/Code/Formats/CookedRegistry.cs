using System;
using System.Collections.Generic;
using System.IO;

namespace UnrealEngine5.Formats;

/// <summary>Class and package names from the filtered UE5 asset registry. Skip tags and dependency tables.</summary>
internal static class CookedRegistry
{
	public static IEnumerable<(string Class, string Path)> Read( Stream input )
	{
		using var r = new BinaryReader( input );
		if ( r.ReadUInt32() != 0x717f9ee7 || r.ReadUInt32() != 0xe9b0493a || r.ReadUInt32() != 0x88b39132 ||
			r.ReadUInt32() != 0x1b388107 || r.ReadInt32() != 18 || !r.Bool32() )
			throw new NotSupportedException( "Expected a cooked v18 asset registry." );
		var names = ZenPackage.ReadNames( r, checked((int)input.Length) );
		string Name()
		{
			int packed = r.ReadInt32();
			int index = packed & int.MaxValue;
			if ( index >= names.Length ) throw new InvalidDataException( "Invalid registry name." );
			uint number = packed < 0 ? r.ReadUInt32() : 0;
			return number == 0 ? names[index] : $"{names[index]}_{number - 1}";
		}

		if ( r.ReadUInt32() != 0x12345679 ) throw new InvalidDataException( "Missing registry tag store." );
		// STALKER 2 uses 64-bit ANSI and wide character counts in its v18 store.
		var counts = new int[13];
		for ( int i = 0; i < counts.Length; ++i ) counts[i] = r.Count( (int)input.Length );
		if ( counts[8] != 0 || counts[10] != 0 ) throw new InvalidDataException( "Oversized registry string pool." );
		int textBytes = r.Count( (int)input.Length );
		input.Position += textBytes + 4L * counts[0];
		for ( int i = 0; i < counts[1]; ++i ) Name();
		input.Position += counts[2] * 16L;
		for ( int i = 0; i < counts[3]; ++i ) { Name(); Name(); Name(); Name(); }
		input.Position += 4L * counts[5] + 4L * counts[6] + counts[7] + 2L * counts[9] + 8L * counts[11];
		for ( int i = 0; i < counts[12]; ++i ) { Name(); r.ReadUInt32(); }
		if ( r.ReadUInt32() != 0x87654321 ) throw new InvalidDataException( "Invalid registry tag store." );

		int count = r.Count( 2_000_000 );
		for ( int i = 0; i < count; ++i )
		{
			Name(); // Package folder
			Name(); // Class package
			string type = Name(), path = Name();
			Name(); // Asset name
			r.ReadUInt64(); // Tag map handle
			int bundles = r.Count( 65536 );
			for ( int b = 0; b < bundles; ++b )
			{
				Name();
				int assets = r.Count( 1_000_000 );
				for ( int a = 0; a < assets; ++a ) { Name(); Name(); r.FString( 4096 ); }
			}
			int chunks = r.Count( 65536 );
			input.Position += 4L * chunks + 4; // Chunk IDs and package flags
			yield return (type, path);
		}
	}
}
