using Sandbox;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace UnrealEngine5.Base;

// A single version-1 DATA block. Streaming VTEX bits follow the resource header.
// ResourceWriter is internal to the engine; the mount readers accept native bytes.
internal static class SourceResource
{
	internal const int DataStart = 28;

	internal static void Header( BinaryWriter writer, int dataSize )
	{
		writer.Write( DataStart + dataSize );
		writer.Write( (ushort)12 );
		writer.Write( (ushort)1 );
		writer.Write( 8 ); // Block table, relative to this field.
		writer.Write( 1 );
		writer.Write( 0x41544144 ); // DATA
		writer.Write( 8 );
		writer.Write( dataSize );
	}
}

// Share shader parameter selection between the live fallback (T = Texture) and
// the worker-side VMAT compiler (T = mounted texture path).
internal sealed class SurfaceParameters<T>( string shader ) where T : class
{
	internal readonly string Shader = shader;
	internal readonly Dictionary<string, int> Ints = [];
	internal readonly Dictionary<string, float> Floats = [];
	internal readonly Dictionary<string, Vector4> Vectors = [];
	internal readonly Dictionary<string, T> Textures = [];

	internal void SetFeature( string name, int value ) => Ints[name] = value;
	internal void Set( string name, bool value ) => Ints[name] = value ? 1 : 0;
	internal void Set( string name, float value ) => Floats[name] = value;
	internal void Set( string name, Vector2 value ) => Vectors[name] = new( value.x, value.y, 0, 0 );
	internal void Set( string name, Vector3 value ) => Vectors[name] = new( value, 0 );
	internal void Set( string name, Vector4 value ) => Vectors[name] = value;
	internal void SetTexture( string name, T value ) => Textures[name] = value;
}

internal static class SourceMaterial
{
	internal const string White = "materials/default/default_white.vtex";

	internal static Material Create( this SurfaceParameters<Texture> p, string path )
	{
		var result = Material.Create( path, p.Shader );
		foreach ( var (key, value) in p.Ints )
		{
			if ( key.StartsWith( "F_", StringComparison.Ordinal ) ) result.SetFeature( key, value );
			else result.Set( key, value != 0 );
		}
		foreach ( var (key, value) in p.Floats ) result.Set( key, value );
		foreach ( var (key, value) in p.Vectors ) result.Set( key, value );
		foreach ( var (key, value) in p.Textures ) result.Set( key, value );
		return result;
	}

	// Source 2 VMAT, binary KeyValues3 (uncompressed version 0). Texture
	// references are resource strings resolved by the mount's ITextureSource.
	internal static byte[] Compile( this SurfaceParameters<string> p, string path )
	{
		const byte Integer = 3, Number = 5, Text = 6, Array = 8, Object = 9;
		var strings = new Dictionary<string, int>( StringComparer.Ordinal );
		using var buffer = new MemoryStream();
		using var body = new BinaryWriter( buffer );
		void Name( string value )
		{
			if ( !strings.TryGetValue( value, out int id ) ) strings.Add( value, id = strings.Count );
			body.Write( id );
		}
		void StringValue( string value ) { body.Write( Text ); Name( value ); }
		void Float( float value ) { body.Write( Number ); body.Write( (double)value ); }
		void Parameters<T>( string key, Dictionary<string, T> values, string field, Action<T> write )
		{
			Name( key );
			body.Write( Array );
			body.Write( values.Count );
			foreach ( var (name, value) in values )
			{
				body.Write( Object );
				body.Write( 2 );
				Name( "m_name" ); StringValue( name );
				Name( field ); write( value );
			}
		}
		body.Write( Object );
		body.Write( 6 );
		Name( "m_materialName" ); StringValue( path );
		Name( "m_shaderName" ); StringValue( p.Shader );
		Parameters( "m_intParams", p.Ints, "m_nValue", v => { body.Write( Integer ); body.Write( (long)v ); } );
		Parameters( "m_floatParams", p.Floats, "m_flValue", Float );
		Parameters( "m_vectorParams", p.Vectors, "m_value", v =>
		{
			body.Write( Array ); body.Write( 4 );
			Float( v.x ); Float( v.y ); Float( v.z ); Float( v.w );
		} );
		Parameters( "m_textureParams", p.Textures, "m_pValue", v =>
		{
			body.Write( (byte)(Text | 0x80) ); body.Write( (byte)1 ); Name( v );
		} );
		body.Write( uint.MaxValue );
		using var output = new MemoryStream();
		using var writer = new BinaryWriter( output );
		output.Position = SourceResource.DataStart;
		writer.Write( 0x03564B56 );
		writer.Write( new Guid( "1b860500-f7d8-40c1-ad82-75a48267e714" ).ToByteArray() );
		writer.Write( new Guid( "7412167c-06e9-4698-aff2-e63eb59037e7" ).ToByteArray() );
		writer.Write( strings.Count );
		foreach ( var text in strings.Keys )
		{
			writer.Write( Encoding.UTF8.GetBytes( text ) );
			writer.Write( (byte)0 );
		}
		buffer.WriteTo( output );
		output.Position = 0;
		SourceResource.Header( writer, checked((int)output.Length) - SourceResource.DataStart );
		return output.ToArray();
	}
}
