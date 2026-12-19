using Sandbox;
using System;
using System.Collections.Generic;
using System.Linq;
using Mode = UnrealEngine5.Stalker2.WorldPrefabPlan.Mode;
using Rule = UnrealEngine5.Stalker2.WorldPrefabPlan.Rule;
using Interest = UnrealEngine5.Stalker2.WorldPrefabPlan.Interest;

namespace UnrealEngine5.Stalker2;

public sealed partial class WorldStream
{
	// The world may already contain the same shapes as unrelated cooked geometry.
	// Default to metadata and the existing geometry pipeline until a consumer opts in.
	[Property, Title( "Reconstruct source prefabs" )]
	public bool ReconstructPrefabs { get; set; }

	/// <summary>Called on the creating peer before activation and NetworkSpawn. Restore saved state here.</summary>
	public Action<string, string, GameObject> PrefabPreparing { get; set; }
	/// <summary>Called after successful activation with the instance ID, UE package and owned clone.</summary>
	public Action<string, string, GameObject> PrefabSpawned { get; set; }
	/// <summary>Called before the mount destroys an owned clone, including on stream shutdown.</summary>
	public Action<string, string, GameObject> PrefabRemoving { get; set; }

	readonly WorldPrefabPlan prefabPlan = new();
	readonly record struct SpawnedPrefab( WorldPrefabRoot Root, Rule Rule, GameObject Object, bool Fallback );
	readonly Dictionary<string, SpawnedPrefab> spawnedPrefabs = new( StringComparer.OrdinalIgnoreCase );
	readonly Queue<Interest> pendingPrefabs = [];
	readonly HashSet<string> suppressedPrefabs = new( StringComparer.OrdinalIgnoreCase );
	GameObject prefabFolder;
	bool prefabsDirty, previousReconstruct, geometryDirty, previousNetworking;
	int prefabGeneration;

	/// <summary>Use an exact UE package, mounted prefab URI or instance ID. Register gameplay replacements on the host.</summary>
	public bool SetPrefabReplacement( string key, GameObject prefab, bool networked )
	{
		if ( !prefab.IsValid() || prefab.IsProxy || prefab == GameObject || prefab.Scene == Scene && prefab.Network.Active )
			return false;
		return RegisterPrefab( key, new( networked ? Mode.Networked : Mode.Local, prefab ) );
	}

	/// <summary>Clone the mounted assembly locally for an individual placement or source package.</summary>
	public bool SetNativePrefab( string key ) => RegisterPrefab( key, new( Mode.Native ) );

	/// <summary>Suppress a consumed placement and its explicitly assigned members until the rule is cleared.</summary>
	public bool SuppressPrefab( string key ) => RegisterPrefab( key, new( Mode.Hidden ) );

	bool RegisterPrefab( string key, Rule rule )
	{
		if ( !prefabPlan.SetRule( key, rule ) ) return false;
		InvalidatePrefabs();
		return true;
	}

	public bool ClearPrefabReplacement( string key )
	{
		key = WorldPrefabIdentity.Package( key );
		if ( key == null || !prefabPlan.Rules.Remove( key ) ) return false;
		InvalidatePrefabs();
		return true;
	}

	/// <summary>Optional caller-owned placement in scene coordinates. Reserve a stable game-specific ID.</summary>
	public bool SetPrefabPlacement( string instanceId, string sourcePackage, Transform worldTransform )
	{
		if ( string.IsNullOrWhiteSpace( instanceId ) || !WorldPrefabPlan.ValidPose( worldTransform ) ) return false;
		var source = WorldPrefabIdentity.Package( sourcePackage );
		worldTransform.Position += WorldRequest.Offset;
		prefabPlan.Manual[instanceId] = new( instanceId, instanceId, source, worldTransform, default, default, true );
		InvalidatePrefabs();
		return true;
	}

	public bool RemovePrefabPlacement( string instanceId )
	{
		if ( instanceId == null || !prefabPlan.Manual.Remove( instanceId ) ) return false;
		InvalidatePrefabs();
		return true;
	}

	/// <summary>Get the original selected poses for an exact UE mesh package before prefab filtering.</summary>
	public Transform[] GetMeshPlacements( string meshPackage )
	{
		if ( residentWindow == null || string.IsNullOrWhiteSpace( meshPackage ) ) return [];
		return (server?.Plan.Order( failedProxies ) ?? residentWindow.RuntimeOrder( Collision, failedProxies ))
			.Where( b => b.Mesh.Equals( meshPackage, StringComparison.OrdinalIgnoreCase ) )
			.SelectMany( b => b.Items ).Select( p => Local( p.World ) ).Distinct().ToArray();
	}

	/// <summary>Hide this exact cooked mesh pose only while its replacement is active. No spatial search is performed.</summary>
	public bool BindPrefabMember( string instanceId, string meshPackage, Transform scenePose )
	{
		if ( !prefabPlan.Bind( instanceId, meshPackage, scenePose ) ) return false;
		geometryDirty = true;
		return true;
	}

	public bool ClearPrefabMembers( string instanceId )
	{
		if ( !prefabPlan.Unbind( instanceId ) ) return false;
		geometryDirty = true;
		return true;
	}

	/// <summary>Return the active clone, host proxy or metadata root. Hidden and unloaded actors return null.</summary>
	public GameObject GetPrefabInstance( string instanceId ) =>
		instanceId != null && spawnedPrefabs.TryGetValue( instanceId, out var item ) && item.Object.IsValid() ? item.Object : null;

	public GameObject[] GetPrefabInstances() => spawnedPrefabs.Values.Select( p => p.Object ).Where( go => go.IsValid() ).ToArray();

	internal void InvalidatePrefabs() => prefabsDirty = true;
	bool PrefabSettingsChanged => prefabsDirty || previousReconstruct != ReconstructPrefabs ||
		previousNetworking != Networking.IsActive;

	int PendingPrefabs( int region )
	{
		int changes = PrefabSettingsChanged || geometryDirty ? 1 : 0;
		return changes + (region < 0 ? pendingPrefabs.Count : pendingPrefabs.Count( job => job.Regions.Contains( region ) ));
	}

	void SyncPrefabs( WorldWindow window )
	{
		prefabsDirty = false;
		bool networkChanged = previousNetworking != Networking.IsActive;
		previousNetworking = Networking.IsActive;
		previousReconstruct = ReconstructPrefabs;
		prefabPlan.ClearWindow();
		pendingPrefabs.Clear();
		if ( server?.Plan is { } plan )
		{
			for ( int i = 0; i < plan.Windows.Length; i++ )
				prefabPlan.Include( plan.Windows[i], plan.Focus[i].Request, i, plan.Focus[i].Visual );
		}
		else prefabPlan.Include( window, window.Request, 0, true );
		bool client = !Scene.IsEditor && Networking.IsActive && !Networking.IsHost;
		prefabPlan.Resolve( ReconstructPrefabs, client, Scene.IsEditor );
		if ( client )
		{
			foreach ( var identity in Scene.GetAll<WorldPrefabIdentity>() )
			{
				if ( !identity.IsNetworkReplacement || !identity.Active || !identity.IsProxy ||
					!identity.GameObject.Network.Active || identity.GameObject.Network.OwnerId != Guid.Empty ||
					string.IsNullOrEmpty( identity.InstanceId ) ) continue;
				if ( prefabPlan.Wanted.TryGetValue( identity.InstanceId, out var target ) )
					target.Rule = new( Mode.Proxy, identity.GameObject );
			}
		}

		int generation = prefabGeneration;
		foreach ( var (id, currentPrefab) in spawnedPrefabs.ToArray() )
		{
			if ( prefabPlan.Wanted.TryGetValue( id, out var wanted ) && wanted.Root == currentPrefab.Root &&
				wanted.Rule == currentPrefab.Rule && !(networkChanged && wanted.Rule.Mode == Mode.Networked) ) continue;
			RetirePrefab( id, currentPrefab );
			if ( generation != prefabGeneration ) return;
		}
		foreach ( var item in prefabPlan.Wanted.Values )
			if ( !spawnedPrefabs.ContainsKey( item.Root.Id ) ) pendingPrefabs.Enqueue( item );
	}

	void PumpPrefabs()
	{
		if ( residentWindow == null ) return;
		if ( PrefabSettingsChanged ) SyncPrefabs( residentWindow );
		// Native prefabs can contain thousands of renderers. Clone at most one per update.
		for ( int n = 0; n < 32 && !prefabsDirty && pendingPrefabs.TryDequeue( out var item ); n++ )
		{
			SpawnPrefab( item );
			if ( item.Rule.Mode is Mode.Native or Mode.Local or Mode.Networked ) break;
		}
		if ( geometryDirty && residentWindow != null ) SyncGeometry( residentWindow );
	}

	void SuppressMembers( string id, bool hide )
	{
		bool changed = hide ? suppressedPrefabs.Add( id ) : suppressedPrefabs.Remove( id );
		if ( changed && (prefabPlan.Owners.Contains( id ) || prefabPlan.HasBindings) ) geometryDirty = true;
	}

	GameObject PrefabFolder()
	{
		if ( !prefabFolder.IsValid() ) prefabFolder = Folder( "World prefabs" );
		return prefabFolder;
	}

	static void Identify( GameObject go, WorldPrefabRoot root, Mode mode )
	{
		var identity = go.GetComponent<WorldPrefabIdentity>( true ) ?? go.AddComponent<WorldPrefabIdentity>();
		identity.InstanceId = root.Id;
		identity.ActorName = root.Actor;
		identity.ActorLabel = root.Label;
		identity.SourcePackage = root.Source;
		identity.ParentId = root.ParentId;
		identity.FamilyId = root.Family == Guid.Empty ? null : root.Family.ToString( "N" ).ToUpperInvariant();
		identity.MemberId = root.Member == Guid.Empty ? null : root.Member.ToString( "N" ).ToUpperInvariant();
		identity.IsReplacement = mode is Mode.Local or Mode.Networked;
		identity.IsNetworkReplacement = mode == Mode.Networked;
		identity.Enabled = true;
	}

	GameObject CreateMarker( WorldPrefabRoot root )
	{
		var marker = Container( root.Label ?? root.Actor, PrefabFolder() );
		marker.NetworkMode = NetworkMode.Never;
		marker.WorldTransform = Local( root.World );
		Identify( marker, root, Mode.Marker );
		marker.Enabled = true;
		return marker;
	}

	void SpawnPrefab( Interest item )
	{
		var root = item.Root;
		var rule = item.Rule;
		string id = root.Id;
		if ( rule.Mode is Mode.Marker or Mode.Hidden or Mode.Proxy )
		{
			var go = rule.Mode == Mode.Marker ? CreateMarker( root ) : rule.Template;
			spawnedPrefabs[id] = new( root, rule, go, false );
			SuppressMembers( id, rule.Mode != Mode.Marker );
			if ( rule.Mode != Mode.Marker ) ShowEmbedded( root, false );
			return;
		}

		int generation = prefabGeneration;
		GameObject clone = null;
		try
		{
			var config = new CloneConfig { StartEnabled = false, Transform = Local( root.World ) };
			if ( rule.Mode == Mode.Native )
			{
				var path = WorldPrefabIdentity.MountPath( root.Source );
				var file = path == null ? null : PrefabFile.Load( path );
				if ( file != null ) clone = GameObject.Clone( file, config );
			}
			else if ( rule.Template.IsValid() ) clone = rule.Template.Clone( config );
			if ( !clone.IsValid() ) throw new InvalidOperationException( "Unavailable prefab template." );
			bool replicate = rule.Mode == Mode.Networked && Networking.IsActive;
			clone.Flags |= GameObjectFlags.NotSaved;
			if ( replicate )
			{
				if ( !Networking.IsHost || Scene.IsEditor ) throw new InvalidOperationException( "Only the host may spawn replacements." );
				clone.Flags &= ~GameObjectFlags.NotNetworked;
				clone.NetworkMode = NetworkMode.Object;
			}
			else
			{
				clone.NetworkMode = NetworkMode.Never;
				clone.Flags |= GameObjectFlags.NotNetworked;
				clone.SetParent( PrefabFolder(), true );
			}
			// Older mounted prefabs may still carry a partial layout.
			if ( clone.GetComponent<WorldPrefabIdentity>( true ) is { IsTruncated: true } )
				throw new InvalidOperationException( "Source prefab was marked as incomplete." );
			Identify( clone, root, rule.Mode );
			if ( rule.Mode == Mode.Native )
			{
				IdentifyNested( clone, root.Id );
				foreach ( var child in spawnedPrefabs.Values )
					if ( child.Root.ParentId == root.Id && suppressedPrefabs.Contains( child.Root.Id ) )
						ShowEmbedded( child.Root, false, clone );
			}
			PrefabPreparing?.Invoke( id, root.Source, clone );
			if ( !clone.IsValid() || generation != prefabGeneration ) throw new InvalidOperationException( "Prefab preparation canceled." );
			if ( replicate )
			{
				if ( !clone.NetworkSpawn( new NetworkSpawnOptions { Owner = null, OwnerTransfer = OwnerTransfer.Fixed, StartEnabled = true } ) )
					throw new InvalidOperationException( "Network spawn failed." );
			}
			else clone.Enabled = true;
			if ( generation != prefabGeneration || !clone.IsValid() ) throw new InvalidOperationException( "Prefab activation canceled." );
		}
		catch ( Exception ex )
		{
			if ( clone.IsValid() ) clone.Destroy();
			if ( generation != prefabGeneration ) return;
			string error = $"Prefab {root.Source ?? id}: {ex.Message}";
			Report( error );
			if ( server != null )
				foreach ( int i in item.Regions ) server.Progress[i].Warning ??= error;
			spawnedPrefabs[id] = new( root, rule, CreateMarker( root ), true );
			return;
		}
		spawnedPrefabs[id] = new( root, rule, clone, false );
		SuppressMembers( id, true );
		ShowEmbedded( root, false );
		NotifyPrefab( PrefabSpawned, root, clone );
	}

	// A placed PrefabActor can also be expanded inside its parent's T3D.
	// Only mask a single exact child of the explicitly referenced parent.
	// No mesh, transform or label matching is involved.
	void ShowEmbedded( WorldPrefabRoot root, bool show, GameObject container = null )
	{
		if ( root.ParentId == null || root.Family == Guid.Empty || root.Member == Guid.Empty || root.Source == null ) return;
		if ( container == null )
		{
			if ( !spawnedPrefabs.TryGetValue( root.ParentId, out var parent ) || parent.Rule.Mode != Mode.Native ||
				parent.Fallback || !parent.Object.IsValid() ) return;
			container = parent.Object;
		}
		string member = root.Member.ToString( "N" ), family = root.Family.ToString( "N" );
		GameObject match = null;
		foreach ( var child in container.Children )
		{
			var identity = child.GetComponent<WorldPrefabIdentity>( true );
			if ( identity == null ||
				!string.Equals( identity.SourcePackage, root.Source, StringComparison.OrdinalIgnoreCase ) ||
				!string.Equals( identity.FamilyId, family, StringComparison.OrdinalIgnoreCase ) ||
				!string.Equals( identity.MemberId, member, StringComparison.OrdinalIgnoreCase ) ) continue;
			if ( match != null ) return;
			match = child;
		}
		if ( match.IsValid() ) match.Enabled = show;
	}

	void IdentifyNested( GameObject parent, string parentId )
	{
		foreach ( var child in parent.Children )
		{
			if ( child.GetComponent<WorldPrefabIdentity>( true ) is not { } identity ||
				string.IsNullOrEmpty( identity.ActorName ) ) continue;
			identity.ParentId = parentId;
			identity.InstanceId = $"{parentId}/{identity.ActorName}";
			IdentifyNested( child, identity.InstanceId );
		}
	}

	void NotifyPrefab( Action<string, string, GameObject> callback, WorldPrefabRoot root, GameObject go )
	{
		try { callback?.Invoke( root.Id, root.Source, go ); }
		catch ( Exception ex ) { Report( $"Prefab callback for {root.Id}: {ex.Message}" ); }
	}

	void RetirePrefab( string id, SpawnedPrefab item )
	{
		if ( !spawnedPrefabs.Remove( id ) ) return;
		if ( suppressedPrefabs.Contains( id ) ) ShowEmbedded( item.Root, true );
		SuppressMembers( id, false );
		// A proxy is owned and destroyed by the server. A consumed object may
		// already have been destroyed by gameplay while this region was resident.
		if ( item.Rule.Mode == Mode.Proxy || !item.Object.IsValid() ) return;
		if ( !item.Fallback && item.Rule.Mode != Mode.Marker ) NotifyPrefab( PrefabRemoving, item.Root, item.Object );
		if ( item.Object.IsValid() && !item.Object.IsProxy ) item.Object.Destroy();
	}

	void ResetPrefabs()
	{
		prefabGeneration++;
		pendingPrefabs.Clear();
		foreach ( var (id, item) in spawnedPrefabs.ToArray() ) RetirePrefab( id, item );
		suppressedPrefabs.Clear();
		prefabPlan.ClearWindow();
		if ( prefabFolder.IsValid() ) prefabFolder.Destroy();
		prefabFolder = null;
		prefabsDirty = geometryDirty = false;
	}
}
