using System;
using System.IO;

namespace UnrealEngine5.Formats;

internal enum SoundEncoding { Wave, Vorbis, Pcm }

/// <summary>One self-contained stream or interleaved PCM supplied by a game-specific decoder.</summary>
internal sealed record CookedSound( SoundEncoding Encoding, byte[] Bytes, int Channels = 0, int Rate = 0, int Bits = 0 )
{
	public static CookedSound FromEncoded( byte[] data )
	{
		var bytes = data.AsSpan();
		if ( bytes.Length >= 12 && bytes.StartsWith( "RIFF"u8 ) && bytes[8..12].SequenceEqual( "WAVE"u8 ) )
			return new( SoundEncoding.Wave, data );
		if ( bytes.Length >= 35 && bytes.StartsWith( "OggS"u8 ) )
		{
			int offset = 27 + bytes[26]; // Ogg page header and segment table
			if ( bytes.Length >= offset + 7 && bytes[offset] == 1 && bytes.Slice( offset + 1, 6 ).SequenceEqual( "vorbis"u8 ) )
				return new( SoundEncoding.Vorbis, data );
		}
		throw new NotSupportedException( "Expected a WAVE or Ogg Vorbis payload." );
	}

	// Start at FStreamedAudioPlatformData. Drop padding from each FStreamedAudioChunk.
	public static CookedSound ReadStreamed( BinaryReader reader, BulkSource bulk = default )
	{
		int count = reader.Count( 16384 );
		reader.ReadUInt64(); // Serialized FName. Identify the actual codec by its bytes.
		using var stream = new MemoryStream();
		for ( int i = 0; i < count; ++i )
		{
			uint flags = reader.ReadUInt32();
			if ( (flags & 1) == 0 ) throw new NotSupportedException( "Uncooked audio chunk." );
			var bytes = bulk.Read( reader, 128 * 1024 * 1024 - (int)stream.Length );
			int size = reader.ReadInt32(), audioSize = reader.ReadInt32();
			if ( (flags & 2) != 0 ) reader.ReadUInt32(); // SeekOffsetInAudioFrames
			if ( bytes is null || size != bytes.Length || audioSize < 0 || audioSize > size )
				throw new InvalidDataException( "Invalid streamed audio chunk." );
			stream.Write( bytes, 0, audioSize );
		}
		return FromEncoded( stream.ToArray() );
	}
}
