using Sandbox;
using Sandbox.Mounting;
using System;
using System.IO;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Base;

internal sealed class SoundLoader( Func<int, CookedSound> read, int recording = -1, bool loop = false ) : ResourceLoader<GameMount>
{
	protected override ResourceLoader ResolveChild( string name, out ResourceType type )
	{
		type = ResourceType.Sound;
		if ( recording >= 0 ) return null;
		if ( name.Equals( "loop.vsnd", StringComparison.OrdinalIgnoreCase ) ) return new SoundLoader( read, 0, true );
		if ( !name.EndsWith( ".vsnd", StringComparison.OrdinalIgnoreCase ) ||
			!int.TryParse( name[..^5], out int index ) || (uint)index >= 4096 ) return null;
		return new SoundLoader( read, index );
	}

	protected override object Load()
	{
		var sound = read( Math.Max( 0, recording ) );
		if ( sound == null ) return null;
		SoundFile.LoadOptions? options = loop ? new SoundFile.LoadOptions { Loop = true } : null;
		return sound.Encoding switch
		{
			SoundEncoding.Wave => SoundFile.FromWav( Path, sound.Bytes, options ),
			SoundEncoding.Vorbis => SoundFile.FromOgg( Path, sound.Bytes, options ),
			SoundEncoding.Pcm when sound.Channels is 1 or 2 && sound.Rate > 0 && sound.Bits is 8 or 16 or 32
				&& sound.Bytes.Length > 0 && sound.Bytes.Length % (sound.Channels * sound.Bits / 8) == 0 =>
				SoundFile.FromPcm( Path, sound.Bytes, new SoundFile.PcmOptions { Channels = sound.Channels, Rate = (uint)sound.Rate, Bits = sound.Bits } ),
			_ => throw new InvalidDataException( "Invalid sound encoding or PCM format." )
		};
	}
}
