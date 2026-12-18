using System;
using System.IO;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

internal static partial class Exports
{
	// Index complete, supported recordings only. Ignore bank headers and stream prefetches.
	public static CookedSound Sound( ZenPackage package, Func<BulkData, byte[]> read, byte[] books, int recording = 0 )
	{
		if ( recording < 0 || recording >= package.BulkMap.Length ) return null;
		using var r = Open( package, 0x7e7d6c3d687c1189 );
		foreach ( var data in package.BulkMap )
		{
			if ( data.Size is < 12 or > (128 << 20) || data.Unused || data.Compressed ) continue;
			byte[] bytes;
			if ( data.Inline )
			{
				r.BaseStream.Position = data.Offset;
				r.RequireBytes( data.Size );
				bytes = r.ReadBytes( (int)data.Size );
			}
			else bytes = read( data );
			if ( bytes == null || bytes.Length < 86 || !bytes.AsSpan().StartsWith( "RIFF"u8 ) ) continue;
			if ( BitConverter.ToUInt32( bytes, 4 ) > bytes.Length - 8 ) continue; // Stream prefetch
			try
			{
				var clip = WwiseVorbis.Convert( bytes, books );
				if ( recording-- == 0 ) return clip;
			}
			catch ( NotSupportedException ) { } // Another media entry may use a supported codec.
		}
		return null;
	}
}
