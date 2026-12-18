using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnrealEngine5.Archives;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>One explicitly authored prefab group. All poses are in the enclosing asset's frame.</summary>
internal sealed class PrefabLayout
{
	internal string SourcePackage, ActorName, ActorLabel, DefinitionId, FamilyId, MemberId;
	internal bool IsTruncated;
	internal Transform Pose = Transform.Zero;
	internal readonly List<PrefabLayout> Children = [];
	internal readonly List<MeshPlacement> Meshes = [];
	internal readonly List<WorldDecal> Decals = [];

	// A signed root scale would flip all descendants a second time. Bake
	// handedness into individual models, then reparent their absolute poses.
	internal Transform Frame => UnrealSpace.ResolveScale( Pose, out _ );

	internal void Collect( List<MeshPlacement> meshes, List<WorldDecal> decals )
	{
		meshes.AddRange( Meshes );
		decals?.AddRange( Decals );
		foreach ( var child in Children ) child.Collect( meshes, decals );
	}

	internal readonly record struct Definition( string Package, string Id, string Text );

	static Definition Open( IoChunk chunk )
	{
		var p = new ZenPackage( chunk.Read(), 5 );
		int i = Array.FindIndex( p.Exports, e => e.Outer == ulong.MaxValue && e.Class == 0x6631982128624608 );
		if ( i < 0 ) throw new InvalidDataException( "Missing prefab export." );
		var bytes = p.ExportBytes( i );
		int start = bytes.IndexOf( "Begin Map"u8 );
		if ( start < 4 ) start = bytes.IndexOf( "B\0e\0g\0i\0n\0 \0M\0a\0p\0"u8 );
		if ( start < 4 ) return new( p.Name, null, "" );

		// PrefabAsset's FGuid precedes the map FString in this cook. UE prints
		// the four little-endian uints as eight uppercase hex digits each.
		using var r = p.OpenExport( i );
		string id = null;
		if ( start >= 20 )
		{
			r.BaseStream.Position = start - 20;
			id = $"{r.ReadUInt32():X8}{r.ReadUInt32():X8}{r.ReadUInt32():X8}{r.ReadUInt32():X8}";
		}
		r.BaseStream.Position = start - 4;
		return new( p.Name, id, r.FString( 64 * 1024 * 1024 ) );
	}

	static string Reference( string line )
	{
		int start = line.IndexOf( '/', line.IndexOf( '\'' ) + 1 );
		if ( start < 0 ) return null;
		int dot = line.IndexOf( '.', start );
		return dot > start ? line[start..dot] : null;
	}

	static Vector3 Vector( string line, bool rotation = false, float initial = 0 )
	{
		var result = new Vector3( initial, initial, initial );
		int start = line.IndexOf( '(' ), end = line.IndexOf( ')' );
		if ( start < 0 || end <= start ) throw new InvalidDataException( "Invalid prefab vector." );
		foreach ( string pair in line[(start + 1)..end].Split( ',' ) )
		{
			int split = pair.IndexOf( '=' );
			if ( split < 0 || !float.TryParse( pair[(split + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out float v ) )
				throw new InvalidDataException( "Invalid prefab coordinate." );
			switch ( pair[..split].Trim() )
			{
				case "Pitch" when rotation: case "X": result.x = v; break;
				case "Yaw" when rotation: case "Y": result.y = v; break;
				case "Roll" when rotation: case "Z": result.z = v; break;
			}
		}
		return result;
	}

	internal static PrefabLayout Read( Catalog catalog, IoChunk chunk )
	{
		Definition? Resolve( string source ) => catalog.Assets.TryGetValue( source, out var asset ) &&
			asset.Class == "PrefabAsset" ? Open( asset.Chunk ) : null;

		return Parse( Open( chunk ), catalog.ResolvePrefabMesh, catalog.MaterialId, Resolve );
	}

	internal static PrefabLayout Parse( Definition data, Func<string, string> mesh, Func<string, ulong> material,
		Func<string, Definition?> resolve = null )
	{
		var root = new PrefabLayout { SourcePackage = data.Package, DefinitionId = data.Id };
		var reader = new Reader( mesh, material, resolve );
		reader.Expand( root, data.Text, 0 );
		return root;
	}

	// ParentActor is explicit, but the parent can occur after all its
	// children. Keep the links until the end of this T3D map.
	sealed class Actor( string name, string parent )
	{
		internal readonly string Name = name, Parent = parent;
		internal PrefabLayout Group;
		internal string FirstFamily, LastFamily, LastMember;
		internal int Tags;
		internal bool ConflictingId;

		internal void Tag( string line )
		{
			int i = line.IndexOf( "PREFAB-", StringComparison.Ordinal );
			if ( i < 0 || line.Length < i + 72 || line[i + 39] != ':' ||
				!Guid.TryParseExact( line[(i + 7)..(i + 39)], "N", out var family ) ||
				!Guid.TryParseExact( line[(i + 40)..(i + 72)], "N", out var member ) ) return;
			LastFamily = family.ToString( "N" ).ToUpperInvariant();
			LastMember = member.ToString( "N" ).ToUpperInvariant();
			FirstFamily ??= LastFamily;
			Tags++;
		}

		// A nested actor's own tag identifies membership in the enclosing
		// definition. Its immediate members have an extra inner family tag.
		internal void Observe( Actor child )
		{
			if ( Group == null || ConflictingId || Tags == 0 || child.Tags != Tags + 1 || child.LastFamily != LastFamily ) return;
			if ( Group.DefinitionId == null ) Group.DefinitionId = child.FirstFamily;
			else if ( Group.DefinitionId != child.FirstFamily )
			{
				Group.DefinitionId = null;
				ConflictingId = true;
			}
		}
	}

	sealed class Reader( Func<string, string> mesh, Func<string, ulong> material, Func<string, Definition?> resolve )
	{
		const int MaxDepth = 16;
		const int MaxComponents = 4096;
		readonly HashSet<string> active = new( StringComparer.OrdinalIgnoreCase );
		int components, groups, reads;

		internal void Expand( PrefabLayout root, string text, int depth )
		{
			active.Add( root.SourcePackage );
			try
			{
				ParseMap( root, text );
				if ( resolve != null ) FillMissing( root, depth );
			}
			finally { active.Remove( root.SourcePackage ); }
		}

		void FillMissing( PrefabLayout parent, int depth )
		{
			if ( depth >= MaxDepth ) return;
			foreach ( var group in parent.Children )
			{
				if ( reads >= 64 ) break;
				// Inline copies preserve per-instance material and transform
				// changes. Expanding the referenced asset as well duplicates them.
				if ( group.Children.Count != 0 )
				{
					FillMissing( group, depth + 1 );
					parent.IsTruncated |= group.IsTruncated;
					continue;
				}
				if ( group.Meshes.Count != 0 || group.Decals.Count != 0 || group.IsTruncated ||
					parent.IsTruncated || active.Contains( group.SourcePackage ) ) continue;
				try
				{
					reads++;
					if ( resolve( group.SourcePackage ) is not { } data || active.Contains( data.Package ) ) continue;
					var child = new PrefabLayout { SourcePackage = data.Package, Pose = group.Pose };
					Expand( child, data.Text, depth + 1 );
					group.DefinitionId = data.Id;
					group.IsTruncated = child.IsTruncated;
					parent.IsTruncated |= child.IsTruncated;
					group.Meshes.AddRange( child.Meshes );
					group.Decals.AddRange( child.Decals );
					group.Children.AddRange( child.Children );
				}
				catch ( Exception ex ) when ( ex is IOException or InvalidDataException or NotSupportedException )
				{
					// An unusable nested asset must not discard its valid siblings.
				}
			}
		}

		static string Attribute( string header, string attribute )
		{
			int start = header.IndexOf( attribute, StringComparison.Ordinal );
			if ( start < 0 ) return null;
			start += attribute.Length;
			int end = header.IndexOf( ' ', start );
			return header[start..(end < 0 ? header.Length : end)].Trim( '"' );
		}

		void ParseMap( PrefabLayout root, string text )
		{
			var links = new Dictionary<string, Actor>( StringComparer.OrdinalIgnoreCase );
			var items = new List<(Actor Actor, MeshPlacement Mesh, WorldDecal Decal)>();
			Actor actor = null;
			string model = null, decal = null, source = null;
			Vector3 size = WorldDecal.DefaultHalfSize, position = default, rotation = default, scale = Vector3.One;
			int order = 0;
			ulong[] slots = null;
			int offset = 0;
			while ( offset < text.Length )
			{
				int end = text.IndexOf( '\n', offset );
				if ( end < 0 ) end = text.Length;
				string line = text[offset..end].Trim();
				offset = end + 1;
				if ( line.StartsWith( "Begin Actor " ) || line.StartsWith( "Begin Object " ) )
				{
					if ( line.StartsWith( "Begin Actor " ) )
					{
						actor = new( Attribute( line, " Name=" ), Attribute( line, " ParentActor=" ) );
						if ( actor.Name != null && actor.Parent != null ) links.TryAdd( actor.Name, actor );
					}
					source = model = decal = null;
					size = WorldDecal.DefaultHalfSize;
					order = 0;
					slots = null;
					position = rotation = Vector3.Zero;
					scale = Vector3.One;
				}
				else if ( line.StartsWith( "Prefab=" ) ) source = Reference( line );
				else if ( line.StartsWith( "StaticMesh=" ) ) model = mesh( Reference( line ) );
				else if ( line.StartsWith( "DecalMaterial=" ) ) decal = Reference( line );
				else if ( line.StartsWith( "DecalSize=" ) ) size = Vector( line );
				else if ( line.StartsWith( "SortOrder=" ) ) int.TryParse( line["SortOrder=".Length..], out order );
				else if ( line.StartsWith( "RelativeLocation=" ) ) position = Vector( line );
				else if ( line.StartsWith( "RelativeRotation=" ) ) rotation = Vector( line, true );
				else if ( line.StartsWith( "RelativeScale3D=" ) ) scale = Vector( line, initial: 1 );
				else if ( line.StartsWith( "Tags(" ) && actor != null && (actor.Parent != null || actor.Group != null) ) actor.Tag( line );
				else if ( line.StartsWith( "ActorLabel=" ) && actor?.Group != null )
					actor.Group.ActorLabel = line["ActorLabel=".Length..].Trim( '"' );
				else if ( line.StartsWith( "OverrideMaterials(" ) )
				{
					int close = line.IndexOf( ')' );
					if ( close <= 18 || !int.TryParse( line[18..close], out int slot ) || (uint)slot >= 64 ) continue;
					slots ??= new ulong[64];
					slots[slot] = material( Reference( line ) );
				}
				else if ( line is "End Object" or "End Actor" )
				{
					if ( source != null && actor?.Name != null && groups < 256 )
					{
						var pose = root.Pose.ToWorld( WorldTransform.Relative( position, rotation, scale ) );
						var axes = pose.Scale.Abs();
						if ( axes.x > 0.00001f && axes.y > 0.00001f && axes.z > 0.00001f && actor.Group == null )
						{
							actor.Group = new() { SourcePackage = source, ActorName = actor.Name, Pose = pose };
							links.TryAdd( actor.Name, actor );
							groups++;
						}
					}
					if ( model != null && components >= MaxComponents )
						root.IsTruncated = true;
					else if ( model != null )
					{
						var pose = root.Pose.ToWorld( WorldTransform.Relative( position, rotation, scale ) );
						items.Add( (actor, new MeshPlacement( Path.GetFileName( model ), model, pose,
							Materials: slots == null ? null : Catalog.MaterialKey( slots ) ), null) );
						components++;
					}
					if ( decal != null && material( decal ) != 0 &&
						WorldDecal.Create( components.ToString(), decal, root.Pose.ToWorld( WorldTransform.Relative( position, rotation, scale ) ),
							size, order ) is { } projection )
					{
						if ( components >= MaxComponents ) root.IsTruncated = true;
						else
						{
							items.Add( (actor, null, projection) );
							components++;
						}
					}
					source = model = decal = null;
					if ( line == "End Actor" ) actor = null;
				}
				else if ( line == "End Map" ) break;
			}

			PrefabLayout Owner( Actor item )
			{
				PrefabLayout owner = null;
				for ( int step = 0; item?.Parent != null && links.TryGetValue( item.Parent, out var parent ); step++ )
				{
					// On a cycle or excessive chain keep the already resolved
					// placement in the enclosing frame, without a guessed parent.
					if ( step >= MaxDepth ) return root;
					owner ??= parent.Group;
					item = parent;
				}
				return owner ?? root;
			}

			foreach ( var actorLink in links.Values )
			{
				if ( actorLink.Parent != null && links.TryGetValue( actorLink.Parent, out var parent ) )
					parent.Observe( actorLink );
				if ( actorLink.Group is not { } nested ) continue;
				nested.FamilyId = actorLink.LastFamily;
				nested.MemberId = actorLink.LastMember;
				Owner( actorLink ).Children.Add( nested );
			}
			foreach ( var item in items )
			{
				var owner = Owner( item.Actor );
				if ( item.Mesh != null ) owner.Meshes.Add( item.Mesh );
				if ( item.Decal != null ) owner.Decals.Add( item.Decal );
			}
		}
	}
}
