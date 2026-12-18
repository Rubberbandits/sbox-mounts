using Sandbox;
using System;

namespace UnrealEngine5.Stalker2;

/// <summary>Source metadata for a mounted prefab or a streamed placement.
/// InstanceId identifies a world actor across unloads. Multiple actors can share the same member tag.</summary>
[Title( "STALKER 2 Prefab Identity" ), Category( "World" )]
public sealed class WorldPrefabIdentity : Component
{
	[Property] public string InstanceId { get; set; }
	[Property] public string ActorName { get; set; }
	[Property] public string ActorLabel { get; set; }
	[Property] public string SourcePackage { get; set; }
	[Property] public string DefinitionId { get; set; }
	[Property] public bool IsTruncated { get; set; }
	[Property] public string FamilyId { get; set; }
	[Property] public string MemberId { get; set; }
	[Property] public string ParentId { get; set; }
	[Property] public bool IsReplacement { get; set; }
	[Property] public bool IsNetworkReplacement { get; set; }
	public string PrefabPath => MountPath( SourcePackage );

	internal const string Prefix = "mount://stalker2/prefabs";
	internal static string MountPath( string package ) => string.IsNullOrWhiteSpace( package )
		? null : $"{Prefix}{package.ToLowerInvariant()}.prefab";

	internal static string Package( string key )
	{
		if ( string.IsNullOrWhiteSpace( key ) ) return null;
		key = key.Trim();
		if ( key.StartsWith( Prefix + "/", StringComparison.OrdinalIgnoreCase ) &&
			key.EndsWith( ".prefab", StringComparison.OrdinalIgnoreCase ) )
			return key[Prefix.Length..^7];
		return key;
	}

	// A networked replacement can arrive before the client's first window or
	// leave between reads. Refresh the matching local geometry in either case.
	protected override void OnEnabled() => NotifyStreams();
	protected override void OnDisabled() => NotifyStreams();

	void NotifyStreams()
	{
		if ( !IsNetworkReplacement || !Networking.IsActive || Networking.IsHost || Scene.IsEditor ) return;
		foreach ( var stream in Scene.GetAll<WorldStream>() ) stream.InvalidatePrefabs();
	}
}
