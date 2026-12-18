using Sandbox;
using Sandbox.Mounting;
using UnrealEngine5.Base;

namespace UnrealEngine5.Stalker2;

/// <summary>Share the existing mounted recording between the browser and spatial playback.</summary>
internal sealed class WorldSoundLoader( string path, bool room ) : ResourceLoader<Base.GameMount>
{
	internal static string PathFor( string path, bool room )
	{
		string sound = AssetRegistry.PathFor( ResourceType.Sound, path );
		string relative = sound["sounds/".Length..^5];
		return room ? $"soundscapes/{relative}.sndscape" : $"sounds/events/{relative}.sound";
	}

	protected override object Load()
	{
		string uri = Host.FindAsset( ResourceType.Sound, path );
		if ( uri == null ) return null;
		// Separate cache key keeps the ordinary .vsnd preview finite.
		if ( room || WorldAudio.IsLoop( path ) ) uri += "/loop.vsnd";
		if ( SoundFile.Load( uri ) is not { IsError: false } file ) return null;
		if ( room )
			return new Soundscape
			{
				MasterVolume = 1,
				LoopedSounds = [new Soundscape.LoopedSound { SoundFile = file, Volume = 1 }],
				StingSounds = []
			};
		return new SoundEvent
		{
			Sounds = [file],
			Volume = 1,
			Pitch = 1,
			UI = false,
			DistanceAttenuation = true,
			Distance = WorldSound.Distance,
			MinDistance = WorldSound.Near
		};
	}
}
