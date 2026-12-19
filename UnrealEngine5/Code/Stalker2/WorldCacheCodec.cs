using Sandbox;
using System;
using System.Collections.Generic;
using System.IO;
using UnrealEngine5.Base;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

// Native value layouts are local to this engine and cache revision. Keep managed
// references out of raw blocks and verify every length before allocating.
internal static partial class WorldCacheCodec
{
	static void Put<T>( BinaryWriter w, T value ) where T : unmanaged
	{
		using var data = ByteStream.Create( 128 );
		data.Write( value );
		w.Write( checked((byte)data.Length) );
		w.Write( data.ToArray() );
	}

	static T Take<T>( BinaryReader r ) where T : unmanaged
	{
		Span<byte> bytes = stackalloc byte[r.ReadByte()];
		r.BaseStream.ReadExactly( bytes );
		using var data = ByteStream.CreateReader( bytes );
		return data.Read<T>();
	}

	static void Block<T>( BinaryWriter w, T[] values ) where T : unmanaged
	{
		using var data = ByteStream.Create( Math.Max( 64, values.Length ) );
		data.WriteArray( values );
		w.Write( data.Length );
		w.Write( data.ToArray() );
	}

	static T[] Block<T>( BinaryReader r ) where T : unmanaged
	{
		int length = r.Count( WorldCacheStore.MaxBytes );
		r.RequireBytes( length );
		using var data = ByteStream.CreateReader( r.ReadBytes( length ) );
		return data.ReadArray<T>( length );
	}

	static void Text( BinaryWriter w, string value )
	{
		w.Write( value != null );
		if ( value != null ) w.Write( value );
	}

	static string Text( BinaryReader r ) => r.ReadBoolean() ? r.ReadString() : null;

	static void List<T>( BinaryWriter w, IReadOnlyList<T> values, Action<BinaryWriter, T> put )
	{
		w.Write( values?.Count ?? -1 );
		if ( values != null ) foreach ( var value in values ) put( w, value );
	}

	static T[] List<T>( BinaryReader r, Func<BinaryReader, T> take )
	{
		int count = r.ReadInt32();
		if ( count == -1 ) return null;
		if ( count is < 0 or > 2_000_000 ) throw new InvalidDataException( "Invalid world cache list." );
		r.RequireBytes( count );
		var result = new T[count];
		for ( int i = 0; i < count; i++ ) result[i] = take( r );
		return result;
	}

	internal static void WriteCollision( BinaryWriter w, StaticMeshLod.Geometry shape )
	{
		Block( w, shape.Positions );
		Block( w, shape.Indices );
		Block( w, shape.Sections );
	}

	internal static StaticMeshLod.Geometry ReadCollision( BinaryReader r ) =>
		new( Block<Vector3>( r ), Block<int>( r ), Block<StaticMeshLod.Section>( r ) );

	internal static void WriteTerrain( BinaryWriter w, LandscapeTile t )
	{
		w.Write( t.Resolution );
		w.Write( t.Size );
		w.Write( t.Height );
		Put( w, t.Origin );
		Block( w, t.Heights );
		Block( w, t.Controls );
	}

	internal static LandscapeTile ReadTerrain( BinaryReader r )
	{
		var tile = new LandscapeTile( r.ReadInt32(), r.ReadSingle(), r.ReadSingle(), Take<Vector3>( r ), Block<ushort>( r ), Block<uint>( r ) );
		if ( tile.Resolution != LandscapeProxy.Resolution || tile.Heights.Length != tile.Resolution * tile.Resolution ||
			tile.Controls.Length != tile.Heights.Length ) throw new InvalidDataException( "Invalid terrain." );
		return tile;
	}

	internal static void WriteRoad( BinaryWriter w, RoadTile road )
	{
		List( w, road.Pieces, Placement );
		w.Write( road.Cuts.Count );
		foreach ( var (index, height) in road.Cuts ) { w.Write( index ); w.Write( height ); }
		w.Write( road.Skipped );
		Text( w, road.FirstError );
	}

	internal static RoadTile ReadRoad( BinaryReader r )
	{
		var result = new RoadTile();
		result.Pieces.AddRange( List( r, Placement ) );
		for ( int i = r.Count( 1_000_000 ); i > 0; --i ) result.Cuts.Add( r.ReadInt32(), r.ReadUInt16() );
		result.Skipped = r.ReadInt32();
		result.FirstError = Text( r );
		return result;
	}

	static void Placement( BinaryWriter w, MeshPlacement p )
	{
		Text( w, p.Name ); Text( w, p.Mesh ); Put( w, p.World );
		w.Write( p.Collision ); w.Write( p.Clutter ); Text( w, p.Materials );
		List( w, p.RoadCurves, Block );
		w.Write( p.HideRenderer );
		w.Write( (int?)p.WindowPaintIndex ?? -1 ); w.Write( (int?)p.MetalPaintIndex ?? -1 );
		Text( w, p.PrefabId );
	}

	static MeshPlacement Placement( BinaryReader r )
	{
		static byte? Paint( int n ) => n < 0 ? null : checked((byte)n);
		return new( Text( r ), Text( r ), Take<Transform>( r ), r.ReadBoolean(), r.ReadBoolean(), Text( r ), List( r, Block<Vector3> ) )
		{
			HideRenderer = r.ReadBoolean(),
			WindowPaintIndex = Paint( r.ReadInt32() ),
			MetalPaintIndex = Paint( r.ReadInt32() ),
			PrefabId = Text( r )
		};
	}
}
