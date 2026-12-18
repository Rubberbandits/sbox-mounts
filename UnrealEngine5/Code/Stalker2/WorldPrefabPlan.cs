using Sandbox;
using System;
using System.Collections.Generic;
using System.Linq;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>Scene-local routing. Rules are evaluated on the scene thread, never on the archive worker.</summary>
internal sealed class WorldPrefabPlan
{
	internal enum Mode { Marker, Native, Local, Networked, Hidden, Proxy }
	internal readonly record struct Rule( Mode Mode, GameObject Template = null );
	internal sealed class Interest( WorldPrefabRoot root )
	{
		public readonly WorldPrefabRoot Root = root;
		public readonly List<int> Regions = [];
		public bool Visual;
		public Rule Rule;
	}

	internal readonly Dictionary<string, Rule> Rules = new( StringComparer.OrdinalIgnoreCase );
	internal readonly Dictionary<string, WorldPrefabRoot> Manual = new( StringComparer.OrdinalIgnoreCase );
	internal readonly Dictionary<string, Interest> Wanted = new( StringComparer.OrdinalIgnoreCase );
	internal readonly HashSet<string> Owners = new( StringComparer.OrdinalIgnoreCase );

	public bool SetRule( string key, Rule rule )
	{
		key = WorldPrefabIdentity.Package( key );
		if ( key == null ) return false;
		Rules[key] = rule;
		return true;
	}

	internal static bool ValidPose( Transform pose )
	{
		var q = pose.Rotation;
		float length = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
		return UnrealSpace.Finite( pose.Position ) && UnrealSpace.Finite( pose.Scale ) &&
			pose.Scale.x != 0 && pose.Scale.y != 0 && pose.Scale.z != 0 && float.IsFinite( length ) && length > 1e-12f;
	}

	public void ClearWindow()
	{
		Wanted.Clear();
		Owners.Clear();
	}

	public void Include( WorldWindow window, WorldRequest? request, int region, bool visual )
	{
		Owners.UnionWith( window.PrefabOwners );
		foreach ( var root in window.Prefabs ) Add( root );
		if ( request is { } view )
			foreach ( var root in Manual.Values )
				if ( view.CoversCm( UnrealSpace.Direction( root.World.Position ) * 2.54f ) ) Add( root );

		void Add( WorldPrefabRoot root )
		{
			if ( !root.IsPlaced || string.IsNullOrEmpty( root.Id ) ) return;
			if ( !Wanted.TryGetValue( root.Id, out var item ) ) Wanted[root.Id] = item = new( root );
			if ( !item.Regions.Contains( region ) ) item.Regions.Add( region );
			item.Visual |= visual;
		}
	}

	// Registration by exact instance takes precedence over the original UE package.
	// A client waits for the host's actual network object before hiding local geometry.
	internal void Resolve( bool native, bool client, bool editor )
	{
		foreach ( var item in Wanted.Values )
		{
			var root = item.Root;
			if ( !Rules.TryGetValue( root.Id, out var rule ) &&
				(root.Source == null || !Rules.TryGetValue( root.Source, out rule )) )
				rule = new( native && root.Source != null ? Mode.Native : Mode.Marker );
			if ( rule.Mode == Mode.Networked && (client || editor) ||
				!item.Visual && rule.Mode is Mode.Local or Mode.Native )
				rule = default;
			item.Rule = rule;
		}
	}

	// Consumer-supplied ownership is exact and optional. Never infer an assembly
	// from model names, nearby transforms or shared prefab family tags.
	readonly Dictionary<string, Dictionary<Transform, string>> members = new( StringComparer.OrdinalIgnoreCase );
	public bool Bind( string id, string mesh, Transform pose )
	{
		if ( string.IsNullOrWhiteSpace( id ) || string.IsNullOrWhiteSpace( mesh ) || !ValidPose( pose ) ) return false;
		if ( !members.TryGetValue( mesh, out var lookup ) ) members.Add( mesh, lookup = [] );
		if ( lookup.TryGetValue( pose, out var owner ) ) return string.Equals( owner, id, StringComparison.OrdinalIgnoreCase );
		lookup.Add( pose, id );
		return true;
	}

	public bool Unbind( string id )
	{
		bool removed = false;
		foreach ( var (mesh, entries) in members.ToArray() )
		{
			foreach ( var key in entries.Where( e => string.Equals( e.Value, id, StringComparison.OrdinalIgnoreCase ) )
				.Select( e => e.Key ).ToArray() ) removed |= entries.Remove( key );
			if ( entries.Count == 0 ) members.Remove( mesh );
		}
		return removed;
	}

	public bool HasBindings => members.Count != 0;

	internal IEnumerable<WorldWindow.Batch> Filter( IEnumerable<WorldWindow.Batch> order, HashSet<string> suppressed )
	{
		if ( suppressed.Count == 0 || Owners.Count == 0 && !HasBindings ) return order;
		return Filtered( order, suppressed );
	}

	IEnumerable<WorldWindow.Batch> Filtered( IEnumerable<WorldWindow.Batch> order, HashSet<string> suppressed )
	{
		foreach ( var batch in order )
		{
			if ( !members.TryGetValue( batch.Mesh, out var lookup ) && Owners.Count == 0 )
			{
				yield return batch;
				continue;
			}
			bool Hidden( MeshPlacement item )
			{
				if ( item.PrefabId != null ) return suppressed.Contains( item.PrefabId );
				if ( lookup == null ) return false;
				var pose = item.World;
				pose.Position -= WorldRequest.Offset;
				return lookup.TryGetValue( pose, out var owner ) && suppressed.Contains( owner );
			}
			if ( !batch.Items.Any( Hidden ) ) yield return batch;
			else
			{
				var keep = batch.Items.Where( p => !Hidden( p ) ).ToArray();
				if ( keep.Length > 0 ) yield return batch with { Items = keep };
			}
		}
	}
}
