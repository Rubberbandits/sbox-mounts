using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

// The order is EMaterialParameterType, not the order of the instance arrays.
internal enum ParameterType { Scalar, Vector, DoubleVector, Texture, Collection, Font, VirtualTexture, Volume, Switch }
internal enum Association : byte { Layer, Blend, Global }
internal readonly record struct ParameterKey( ParameterType Type, string Name, Association Association = Association.Global, int Index = -1 );
internal readonly record struct ParameterValue( object Data, Guid Expression, int Depth, int FontPage = 0 )
{
	internal bool ClearedTexture => Depth > 0 && Data is null or MaterialReference { Index: 0 };
	internal string TexturePath => Data switch
	{
		MaterialSoftPath soft => soft.Package,
		MaterialReference reference => reference.Path,
		_ => null
	};
}

/// <summary>Merge cooked defaults and instance records in parent-to-child order, before choosing shader inputs.</summary>
internal sealed class MaterialValues
{
	static readonly int[] DefaultSlots = [11, 14, 15, 16, 17, 18, 20, 21, 12];
	static readonly int[] InstanceSlots = [18, 19, 20, 21, 22, 25, 23, 24];
	readonly Dictionary<ParameterKey, ParameterValue> values = new();
	int depth;
	internal IReadOnlyDictionary<ParameterKey, ParameterValue> All => values;
	internal MaterialRecord Layers { get; private set; }
	internal MaterialRecord Master { get; private set; }
	internal string MasterPath { get; private set; }
	internal MaterialRecord Cache { get; private set; }
	internal MaterialParameters.Surface? Surface { get; private set; }
	internal MaterialShaderMap ShaderMap { get; private set; }

	static ParameterKey Key( ParameterType type, MaterialRecord info ) => new( type,
		info.Get<string>( 0, "None" ).ToLowerInvariant(), (Association)info.Get<byte>( 1, 2 ), info.Get<int>( 2, -1 ) );

	internal void Merge( MaterialExport source, string path = null )
	{
		var fields = source.Fields;
		// A child without its own permutation inherits its parent's compiled inputs.
		// An invalid or foreign permutation must never run the parent's equations.
		if ( source.IsMaster || fields.Get<bool>( 12 ) || source.ShaderMaps.Length != 0 )
			ShaderMap = Array.Find( source.ShaderMaps, m => m is { Quality: 4, Valid: true, Platform: "PCD3D_SM6" } );
		if ( source.IsMaster )
		{
			Master = fields;
			MasterPath = path;
			Surface = MaterialParameters.Surface.FromMaster( fields );
			Cache = source.Cache;
			if ( Cache.Get<bool>( 31 ) ) Layers = Cache.Get<MaterialRecord>( 28 );
			var pages = Cache.Items( 19 );
			for ( int i = 0; i < DefaultSlots.Length; i++ )
			{
				var names = Cache.Get<MaterialRecord>( i )?.Get<MaterialSet>( 0 ).Added ?? [];
				var defaults = Cache.Items( DefaultSlots[i] );
				var type = (ParameterType)i;
				if ( names.Length != defaults.Length || type == ParameterType.Font && pages.Length != names.Length )
					throw new InvalidDataException( $"Mismatched {type} defaults in material cache." );
				for ( int j = 0; j < names.Length; j++ )
					values[Key( type, (MaterialRecord)names[j] )] =
						new( defaults[j], Guid.Empty, 0, type == ParameterType.Font ? (int)pages[j] : 0 );
			}
			return;
		}

		depth++;
		if ( fields[27] is MaterialRecord overrides )
			Surface = MaterialParameters.Surface.FromOverrides( overrides, Surface );
		if ( source.Cache?.Items( 0 ) is { Length: > 0 } remap ) RemapLayers( remap );
		for ( int i = 0; i < InstanceSlots.Length; i++ )
		{
			var type = (ParameterType)i;
			foreach ( MaterialRecord entry in fields.Items( InstanceSlots[i] ) )
			{
				if ( entry[0] is not MaterialRecord info ) continue;
				bool font = type == ParameterType.Font;
				values[Key( type, info )] = new( entry[1], entry.Get<Guid>( font ? 3 : 2 ), depth, font ? entry.Get<int>( 2 ) : 0 );
			}
		}
		if ( fields[28] is not MaterialRecord runtime ) return;
		if ( runtime.Get<bool>( 2 ) ) Layers = runtime.Get<MaterialRecord>( 1 );
		foreach ( MaterialRecord entry in runtime.Items( 0 ) )
			if ( entry.Get<bool>( 2 ) && entry[1] is MaterialRecord info )
				values[Key( ParameterType.Switch, info )] = new( entry.Get<bool>( 0 ), entry.Get<Guid>( 3 ), depth );
	}

	void RemapLayers( object[] parentIndices )
	{
		// Remap child layer -> parent layer. Blend n connects layers n and n+1.
		var inherited = values.Where( pair => pair.Key.Association != Association.Global ).ToArray();
		foreach ( var pair in inherited ) values.Remove( pair.Key );
		foreach ( var (key, value) in inherited )
		{
			int offset = key.Association == Association.Blend ? 1 : 0;
			for ( int i = offset; i < parentIndices.Length; i++ )
				if ( (int)parentIndices[i] >= offset && (int)parentIndices[i] - offset == key.Index )
					values[key with { Index = i - offset }] = value;
		}
	}

	// The surface shader has one base layer. Never promote an unrelated blend or upper layer.
	internal IEnumerable<KeyValuePair<ParameterKey, ParameterValue>> Base =>
		values.Where( pair => pair.Key.Association == Association.Global ||
			pair.Key is { Association: Association.Layer, Index: 0 } &&
			!values.ContainsKey( new( pair.Key.Type, pair.Key.Name ) ) ).OrderBy( pair => pair.Value.Depth );

	internal bool Enabled( string name, bool fallback = true )
	{
		if ( values.TryGetValue( new( ParameterType.Switch, name ), out var value ) ||
			values.TryGetValue( new( ParameterType.Switch, name, Association.Layer, 0 ), out value ) )
			return value.Data is true;
		return fallback;
	}

	internal bool HasSwitch( string name ) => values.ContainsKey( new( ParameterType.Switch, name ) );
}
