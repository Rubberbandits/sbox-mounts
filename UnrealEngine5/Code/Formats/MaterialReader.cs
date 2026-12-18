using System;
using System.IO;
using Kind = UnrealEngine5.Formats.MaterialFieldType;

namespace UnrealEngine5.Formats;

/// <summary>Only present properties have a value. Explicit zeroes remain distinct from omitted defaults.</summary>
internal sealed class MaterialRecord( Kind type )
{
	readonly object[] values = new object[MaterialSchema.Slots( type ).Length];
	internal Kind Type => type;
	internal object this[int slot] { get => values[slot]; set => values[slot] = value; }
	internal T Get<T>( int slot, T fallback = default ) => values[slot] is T value ? value : fallback;
	internal object[] Items( int slot ) => Get<object[]>( slot ) ?? [];
	internal int? CookedNaniteOverride { get; set; }
}

internal readonly record struct MaterialReference( int Index, string Path );
internal readonly record struct MaterialSoftPath( string Package, string Asset, string SubPath );
internal readonly record struct MaterialSet( object[] Removed, object[] Added );
internal readonly record struct MaterialTree( int[] Nodes, string[] Names, int Root );
internal readonly record struct MaterialVector( double X, double Y, double Z, double W );
internal sealed record MaterialExport( MaterialRecord Fields, MaterialRecord Cache, Guid? ObjectGuid,
	MaterialShaderMap[] ShaderMaps, int? MasterFlag )
{
	internal bool IsMaster => Fields.Type == Kind.Material;
}

/// <summary>Bounded, schema-directed reader for the STALKER 2 UE 5.5 cook.</summary>
internal sealed class MaterialReader( ZenPackage package, BinaryReader r )
{
	internal const ulong InstanceClass = 0x7f7253ab5570e48f, MasterClass = 0x7d87c25136227324;
	const int MaxItems = 65536;

	internal static MaterialExport Read( ZenPackage package, bool shaderDetails = false )
	{
		int index = Array.FindIndex( package.Exports, e => e.Outer == ulong.MaxValue &&
			e.Class is InstanceClass or MasterClass );
		if ( index < 0 ) return null;
		using var r = package.OpenExport( index );
		return new MaterialReader( package, r ).Export( package.Exports[index].Class == MasterClass, shaderDetails );
	}

	internal MaterialExport Export( bool master, bool shaderDetails = false )
	{
		var fields = Record( master ? Kind.Material : Kind.MaterialInstanceConstant );
		Guid? guid = r.Bool32() ? ReadGuid() : null;
		// Masters in this installation store 1 before cached expressions.
		// There is no extra tagged shader block at that point.
		bool saved = r.Bool32();
		if ( !master && saved ) throw new NotSupportedException( "Tagged instance shader maps are unsupported." );
		var cache = master ? Record( Kind.MaterialCachedExpressionData ) :
			r.Bool32() ? Record( Kind.MaterialInstanceCachedData ) : null;
		var maps = master || fields.Get<bool>( 12 ) ? MaterialShaderMap.Read( r, shaderDetails ) : [];
		int? flag = master ? r.ReadInt32() : null;
		if ( r.BaseStream.Position != r.BaseStream.Length )
			throw new InvalidDataException( $"Unexpected material tail of {r.BaseStream.Length - r.BaseStream.Position} bytes." );
		return new( fields, cache, guid, maps, flag );
	}

	Guid ReadGuid()
	{
		r.RequireBytes( 16 );
		return new Guid( r.ReadBytes( 16 ) );
	}

	internal MaterialRecord Record( Kind kind )
	{
		var fields = new MaterialRecord( kind );
		if ( kind == Kind.MaterialOverrideNanite && r.Bool32() ) fields.CookedNaniteOverride = r.ReadInt32();
		var schema = MaterialSchema.Slots( kind );
		foreach ( var slot in UnversionedProperties.ReadHeader( r ) )
		{
			if ( slot.Index >= schema.Length ) throw new InvalidDataException( $"Unknown {kind} slot {slot.Index}." );
			var field = schema[slot.Index];
			fields[slot.Index] = field.Storage switch
			{
				MaterialSchema.Container.Array => slot.IsZero ? Array.Empty<object>() : ArrayOf( field.Type ),
				MaterialSchema.Container.Set => slot.IsZero ? new MaterialSet( [], [] ) :
					new MaterialSet( ArrayOf( field.Type ), ArrayOf( field.Type ) ),
				_ => Value( field.Type, slot.IsZero )
			};
		}
		return fields;
	}

	object[] ArrayOf( Kind kind )
	{
		int count = r.Count( MaxItems );
		r.RequireBytes( count );
		var values = new object[count];
		for ( int i = 0; i < count; ++i ) values[i] = Value( kind, false );
		return values;
	}

	object Value( Kind kind, bool zero )
	{
		switch ( kind )
		{
			case Kind.Bool:
				if ( zero ) return false;
				return r.ReadByte() switch { 0 => false, 1 => true, _ => throw new InvalidDataException( "Invalid material boolean." ) };
			case Kind.Byte: return zero ? (byte)0 : r.ReadByte();
			case Kind.Int8: return zero ? (sbyte)0 : r.ReadSByte();
			case Kind.UInt16: return zero ? (ushort)0 : r.ReadUInt16();
			case Kind.UInt32: return zero ? 0u : r.ReadUInt32();
			case Kind.UInt64: return zero ? 0UL : r.ReadUInt64();
			case Kind.Int32: return zero ? 0 : r.ReadInt32();
			case Kind.Float: return zero ? 0f : r.ReadSingle();
			case Kind.Guid: return zero ? Guid.Empty : ReadGuid();
			case Kind.FName: return zero ? "None" : package.ReadName( r );
			case Kind.Object:
				int id = zero ? 0 : r.ReadInt32();
				return new MaterialReference( id, id < 0 ? package.ImportedPath( id ) : null );
			case Kind.SoftObjectPath:
				return zero ? default( MaterialSoftPath ) :
				new MaterialSoftPath( package.ReadName( r ), package.ReadName( r ), r.FString( 65536 ) );
			case Kind.IntPoint: return zero ? (0, 0) : (r.ReadInt32(), r.ReadInt32());
			case Kind.LinearColor:
				return zero ? default( Color ) :
				new Color( r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle() );
			case Kind.Vector4d:
				return zero ? default( MaterialVector ) :
				new MaterialVector( r.ReadDouble(), r.ReadDouble(), r.ReadDouble(), r.ReadDouble() );
			case Kind.MaterialLayersFunctionsTree:
				if ( zero ) return new MaterialTree( [], [], -1 );
				var nodes = new int[r.Count( MaxItems ) * 4];
				r.RequireBytes( nodes.Length * 4L );
				for ( int i = 0; i < nodes.Length; ++i ) nodes[i] = r.ReadInt32();
				var names = new string[r.Count( MaxItems )];
				for ( int i = 0; i < names.Length; ++i ) names[i] = package.ReadName( r );
				return new MaterialTree( nodes, names, r.ReadInt32() );
			default: return zero ? new MaterialRecord( kind ) : Record( kind );
		}
	}
}
