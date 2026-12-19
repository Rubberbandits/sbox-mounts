using Sandbox;
using Sandbox.Mounting;
using Sandbox.Utility;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnrealEngine5.Archives;
using UnrealEngine5.Base;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

internal sealed partial class WorldSceneCache
{
	// The compiled geometry is an unmodified Source 2 resource. Its material references
	// are stable slot names, resolved against this placement's mounted materials on import.
	internal sealed record Binding( string Geometry, ulong Checksum, bool Wire, bool Shadows, string[] Materials );
	sealed record Pending( string Key, string Geometry, StaticMeshAsset Asset, List<StaticMeshLoader.Level> Levels );
	readonly LinkedList<Pending> compile = new();
	readonly HashSet<string> scheduled = [];
	readonly Dictionary<int, Material> slotMaterials = [];
	volatile Task writing;
	readonly Dictionary<string, ulong> published = [];
	internal int PendingModels { get { lock ( compile ) return scheduled.Count; } }

	static string AssetId( IoChunk? chunk, string proxy ) =>
		proxy != null ? $"skyline-{Crc64.FromString( proxy ):x}" : chunk.HasValue ? chunk.Value.Id.Package.ToString( "x" ) : "cables";
	static string ModelKey( IoChunk? chunk, bool mirror, string slots, string proxy ) => $"bindings/{AssetId( chunk, proxy )}/{mirror}/{slots}";

	// Runs on a preparation worker. A missing or damaged compiled model follows
	// the same path as a cold start. Only the engine calls need a scene tick.
	internal string[] PrepareModel( IoChunk? chunk, string slots, bool mirror, bool background, out bool wire, string proxy = null )
	{
		string key = ModelKey( chunk, mirror, slots, proxy );
		var binding = BindingFor( key );
		if ( binding != null && (background ? store.Exists( binding.Geometry ) : PreparedModel( binding ) != null) )
		{
			wire = binding.Wire;
			return binding.Materials;
		}
		var asset = proxy != null ? Proxy( proxy, slots ) :
			chunk.HasValue ? catalog.Meshes.Read( chunk.Value, true, slots ) : Cable( slots );
		wire = asset.WireCoverage;
		if ( asset.Embedded != null )
		{
			if ( proxy == null ) return asset.Materials;
			// An empty proxy binding identifies an actor-local color export.
			// Do not retain the decoded atlas after queuing geometry.
			var paths = asset.Materials.AsSpan().ToArray();
			foreach ( int slot in asset.Embedded.Keys ) paths[slot] = null;
			asset = asset with { Materials = paths, Embedded = null };
		}
		lock ( compile )
			if ( compile.Count >= 32 || !scheduled.Add( key ) ) return asset.Materials;
		try
		{
			string variant = slots;
			if ( slots != null && chunk.HasValue && SameGeometry( asset, catalog.Meshes.Read( chunk.Value, true, null ) ) )
				variant = null;
			string geometry = $"models/{AssetId( chunk, proxy )}/{mirror}/{variant}.vmdl_c";
			var levels = StaticMeshLoader.Levels( asset, proxy != null ? WorldLod.Proxy : WorldLod.Native );
			var job = new Pending( key, geometry, asset, levels );
			// A different slot binding can share this compiled file. Verify it on
			// the worker before reusing it, even after a partial cache eviction.
			if ( store.TryRead( geometry + ".crc", r => r.ReadUInt64(), out var crc ) &&
				VerifiedBytes( geometry, crc ) != null )
			{
				SaveBinding( job, crc, CastsShadows( job ) );
				lock ( compile ) scheduled.Remove( key );
			}
			else
			{
				if ( mirror )
				{
					var flipped = asset.Lods.AsSpan().ToArray();
					foreach ( var level in levels ) flipped[level.Source] = flipped[level.Source].Mirrored();
					job = job with { Asset = asset with { Lods = flipped } };
				}
				lock ( compile )
				{
					published.Remove( job.Geometry );
					if ( background ) compile.AddLast( job );
					else compile.AddFirst( job );
				}
			}
			return asset.Materials;
		}
		catch
		{
			lock ( compile ) scheduled.Remove( key );
			throw;
		}
	}

	static bool CastsShadows( Pending job ) => job.Levels.Any( l =>
		job.Asset.Lods[l.Source].Sections.Any( s => s.Triangles > 0 && s.CastShadow ) );

	internal static bool SameGeometry( StaticMeshAsset a, StaticMeshAsset b )
	{
		if ( a.OmittedLevel != b.OmittedLevel || a.WireCoverage != b.WireCoverage || a.Lods.Length != b.Lods.Length ) return false;
		for ( int i = 0; i < a.Lods.Length; ++i )
		{
			var x = a.Lods[i]; var y = b.Lods[i];
			if ( x.CoverageResolution != y.CoverageResolution || x.DeviationInches != y.DeviationInches ||
				!StaticMeshLoader.SameRenderData( x, y ) ) return false;
		}
		return true;
	}

	// Native construction stays on the scene thread. No temporary scene objects, GPU
	// uploads of every world texture, or strong references to completed models.
	internal void PublishOne()
	{
		if ( writing is { IsCompleted: false } ) return;
		Pending job;
		lock ( compile )
		{
			if ( compile.First == null ) return;
			job = compile.First.Value;
			compile.RemoveFirst();
		}
		try
		{
			var levels = job.Levels;
			bool shadows = CastsShadows( job );
			ulong crc;
			bool reuse;
			lock ( compile ) reuse = published.TryGetValue( job.Geometry, out crc );
			if ( reuse )
			{
				writing = GameTask.RunInThreadAsync( () => FinishBinding( job, crc, shadows ) );
				return;
			}
			var builder = Model.Builder.WithName( $"ue5cache/{Crc64.FromString( job.Geometry ):x}.vmdl" );
			for ( int i = 1; i < 8; ++i ) builder.WithLodDistance( i, StaticMeshLoader.NativeSwitch( levels, i ) );
			int level = 0;
			foreach ( var entry in levels )
			{
				var lod = job.Asset.Lods[entry.Source];
				foreach ( var section in lod.Sections )
				{
					if ( section.Triangles == 0 ) continue;
					if ( !slotMaterials.TryGetValue( section.Material, out var mat ) )
						slotMaterials[section.Material] = mat = Sandbox.Material.Create( Slot( section.Material ), "shaders/standard.shader" );
					StaticMeshLoader.AddSection( builder, lod, section, mat, level, job.Asset.WireCoverage );
				}
				level++;
			}
			var model = builder.Create();
			if ( model is not { IsValid: true, IsError: false } ) throw new InvalidDataException( "VMDL construction failed." );
			writing = WriteModel( job, model, shadows );
		}
		catch ( Exception ex )
		{
			lock ( compile ) scheduled.Remove( job.Key );
			store.Fault( ex );
		}
	}

	static string Slot( int index ) => $"ue5cache/slot_{index}.vmat";

	async Task WriteModel( Pending job, Model model, bool shadows )
	{
		try
		{
			var bytes = await model.SaveToVmdlAsync();
			if ( bytes == null || bytes.Length == 0 ) throw new InvalidDataException( "Empty compiled model." );
			var checksum = await GameTask.RunInThreadAsync( () =>
			{
				var crc = Crc64.FromBytes( bytes );
				if ( !store.WritePayload( job.Geometry, bytes ) ) return (ulong?)null;
				store.Save( job.Geometry + ".crc", w => w.Write( crc ) );
				SaveBinding( job, crc, shadows );
				return crc;
			} );
			if ( checksum.HasValue ) lock ( compile ) published[job.Geometry] = checksum.Value;
		}
		catch ( Exception ex ) { store.Fault( ex ); }
		finally { lock ( compile ) scheduled.Remove( job.Key ); }
	}

	void FinishBinding( Pending job, ulong crc, bool shadows )
	{
		try { SaveBinding( job, crc, shadows ); }
		finally { lock ( compile ) scheduled.Remove( job.Key ); }
	}

	void SaveBinding( Pending job, ulong crc, bool shadows )
	{
		lock ( prepared )
		{
			if ( prepared.ContainsKey( job.Key ) )
				prepared[job.Key] = new Binding( job.Geometry, crc, job.Asset.WireCoverage, shadows, job.Asset.Materials );
		}
		store.Save( job.Key, w =>
	{
		w.Write( job.Geometry ); w.Write( crc ); w.Write( job.Asset.WireCoverage ); w.Write( shadows );
		w.Write( job.Asset.Materials.Length );
		foreach ( var mat in job.Asset.Materials ) w.Write( mat ?? "" );
	} );
	}

	Binding BindingFor( string key ) => Keep( key, () => store.TryRead( key, r =>
	{
		var path = r.ReadString();
		ulong checksum = r.ReadUInt64();
		bool wire = r.ReadBoolean(), shadows = r.ReadBoolean();
		var materials = new string[r.Count( 65536 )];
		for ( int i = 0; i < materials.Length; ++i ) materials[i] = r.ReadString();
		return new Binding( path, checksum, wire, shadows, materials );
	}, out var binding ) ? binding : null, b => 256 + b.Materials.Length * 256 );

	internal sealed class Source( Binding binding, Func<int, Material> local = null ) : IModelSource
	{
		public byte[] ReadDependency( string path ) => null;
		public Surface ResolveSurface( uint hash ) => null;
		public Material ResolveMaterial( string path )
		{
			for ( int i = 0; i < binding.Materials.Length; ++i )
			{
				if ( !string.Equals( path, Slot( i ), StringComparison.OrdinalIgnoreCase ) ) continue;
				if ( string.IsNullOrEmpty( binding.Materials[i] ) )
					return local != null ? local( i ) : Sandbox.Material.Load( "materials/dev/primary_white.vmat" );
				string uri = "mount://stalker2/" + AssetRegistry.PathFor( ResourceType.Material, binding.Materials[i] );
				var result = Sandbox.Material.Load( uri + (local != null ? "/world_proxy.vmat" : binding.Wire ? "/wire.vmat" : "/world.vmat") );
				if ( result is { IsValid: true, IsError: false } ) return result;
				throw new InvalidDataException( $"Unavailable material {uri}" );
			}
			throw new InvalidDataException( $"Unexpected VMDL material {path}" );
		}
	}

	internal Model LoadModel( string name, IoChunk? chunk, bool mirror, string slots, string proxy = null )
	{
		try
		{
			var binding = BindingFor( ModelKey( chunk, mirror, slots, proxy ) );
			if ( binding == null ) return null;
			var data = PreparedModel( binding );
			if ( data == null ) return null;
			var source = new Source( binding, proxy == null ? null : slot => LoadLocalSurface( proxy, slots, slot ) );
			var model = CompiledModel.Load( name, data, source );
			if ( model is not { IsValid: true, IsError: false } || model.MeshCount == 0 ) return null;
			if ( !binding.Shadows ) StaticMeshLoader.Remember( model, null, false );
			return model;
		}
		catch ( Exception ex ) { store.Fault( ex ); return null; }
	}

	byte[] PreparedModel( Binding binding ) => VerifiedBytes( binding.Geometry, binding.Checksum );

	byte[] VerifiedBytes( string geometry, ulong checksum ) => Keep( geometry, () =>
	{
		if ( !store.Exists( geometry ) ) return null;
		try
		{
			var bytes = store.ReadPayload( geometry );
			if ( bytes != null && Crc64.FromBytes( bytes ) == checksum ) return bytes;
		}
		catch ( Exception ex ) { store.Fault( ex ); }
		return null;
	}, b => b.LongLength );
}
