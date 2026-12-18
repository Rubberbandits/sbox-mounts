using System;
using System.Collections.Generic;
using System.IO;

namespace UnrealEngine5.Formats;

/// <summary>The UE 5.5 PC FMaterialShaderMapContent layout in this cook.
/// All addresses are relative to the start of the image, never host pointers.</summary>
internal sealed class MaterialUniformImage( BinaryReader r, long start, int size, IReadOnlyDictionary<int, string> names )
{
	internal const int RootSize = 0x284;
	const int Set = 0x70; // FMaterialCompilationOutput begins with FUniformExpressionSet.
	const int Layout = Set + 0x138;

	BinaryReader At( int offset, int length )
	{
		if ( offset < 0 || length < 0 || length > size - offset )
			throw new InvalidDataException( "Material field exceeds its frozen image." );
		r.BaseStream.Position = start + offset;
		return r;
	}

	// The upper 40 bits are a signed displacement from the pointer itself.
	// Bit zero means frozen. The other low bits are a type index, not an address.
	int Target( int offset, int length )
	{
		long packed = At( offset, 8 ).ReadInt64();
		if ( packed == 0 && length == 0 ) return 0;
		long address = offset + (packed >> 24);
		if ( (packed & 1) == 0 || address < RootSize || address > size - length )
			throw new InvalidDataException( "Invalid frozen material pointer." );
		return (int)address;
	}

	(int Begin, int Count) ArrayAt( int offset, int stride, int limit = 4096 )
	{
		At( offset + 8, 8 );
		int count = r.Count( limit ), capacity = r.Count( limit );
		if ( count > capacity ) throw new InvalidDataException( "Invalid frozen material array." );
		return (Target( offset, count * stride ), count);
	}

	(string Name, int Index, byte Association) Parameter( int address )
	{
		At( address + 12, 5 );
		int index = r.ReadInt32();
		byte association = r.ReadByte();
		if ( association > 2 || index < -1 ) throw new InvalidDataException( "Invalid material parameter association." );
		// A valid unnamed expression has no script-name patch. Never guess
		// a parameter from a cook-time name pool index or the texture index.
		return (names.GetValueOrDefault( address ), index, association);
	}

	MaterialUniformNumeric[] Numeric()
	{
		var (defaults, bytes) = ArrayAt( Set + 0x108, 1, 1024 * 1024 );
		var (begin, count) = ArrayAt( Set + 0x20, 28 );
		var result = new MaterialUniformNumeric[count];
		for ( int i = 0; i < count; ++i )
		{
			int address = begin + 28 * i;
			var (name, index, association) = Parameter( address );
			byte type = At( address + 20, 1 ).ReadByte();
			int length = type switch
			{
				0 => 4,
				1 => 16,
				2 => 32,
				_ => throw new NotSupportedException( $"Unknown uniform numeric type {type}." )
			};
			int offset = At( address + 24, 4 ).Count( bytes - length );
			At( defaults + offset, length );
			double Component() => type == 2 ? r.ReadDouble() : r.ReadSingle();
			MaterialVector value = type == 0 ? new( Component(), 0, 0, 0 ) :
				new( Component(), Component(), Component(), Component() );
			if ( !double.IsFinite( value.X ) || !double.IsFinite( value.Y ) ||
				!double.IsFinite( value.Z ) || !double.IsFinite( value.W ) )
				throw new InvalidDataException( "Non-finite numeric material default." );
			result[i] = new( name, index, association, type, value, offset );
		}
		return result;
	}

	MaterialUniformTexture[] Textures( out int virtualCount )
	{
		virtualCount = 0;
		var textures = new List<MaterialUniformTexture>();
		for ( int kind = 0; kind < 7; ++kind )
		{
			var (begin, count) = ArrayAt( Set + 0x30 + 16 * kind, 28, 4096 - textures.Count );
			if ( kind == (int)MaterialTextureKind.Virtual ) virtualCount = count;
			for ( int i = 0; i < count; ++i )
			{
				int address = begin + 28 * i;
				var (name, index, association) = Parameter( address );
				At( address + 20, 6 );
				int texture = r.ReadInt32();
				byte sampler = r.ReadByte(), layer = r.ReadByte();
				if ( texture < -1 || sampler > 3 ) throw new InvalidDataException( "Invalid uniform texture metadata." );
				textures.Add( new( name, index, association, (MaterialTextureKind)kind, texture, sampler, layer ) );
			}
		}
		return textures.ToArray();
	}

	MaterialUniformStack[] Stacks( int virtualCount )
	{
		var (begin, count) = ArrayAt( Set + 0x118, 40 );
		var result = new MaterialUniformStack[count];
		for ( int i = 0; i < count; ++i )
		{
			int address = begin + i * 40;
			var layers = new int[At( address, 40 ).Count( 8 )];
			for ( int j = 0; j < layers.Length; ++j )
			{
				int slot = r.ReadInt32();
				if ( slot < -1 || slot >= virtualCount ) throw new InvalidDataException( "Invalid virtual texture stack layer." );
				layers[j] = slot;
			}
			result[i] = new( layers, At( address + 36, 4 ).ReadInt32() );
		}
		return result;
	}

	internal MaterialUniformSet Uniforms( bool details )
	{
		At( 0, RootSize );
		var numeric = Numeric();
		var textures = Textures( out int virtualCount );
		var stacks = Stacks( virtualCount );
		int registers = At( Set + 0xc0, 4 ).Count( 4096 );
		int bufferBytes = At( Layout + 0x74, 4 ).Count( 1024 * 1024 );
		var (resources, count) = ArrayAt( Layout + 16, 4, 16384 );
		int firstResource = count == 0 ? bufferBytes : At( resources, 2 ).ReadUInt16();
		if ( firstResource > bufferBytes || registers * 16 > firstResource )
			throw new InvalidDataException( "Invalid material uniform buffer extent." );
		// Confirm the VT prefix against the actual first resource member.
		// Keep an unknown layout unmapped rather than shifting every field.
		int prefix = (virtualCount + 2 * stacks.Length) * 16;
		var set = new MaterialUniformSet
		{
			Numeric = numeric,
			Textures = textures,
			VTStacks = stacks,
			BufferRegisters = registers,
			ConstantBufferBytes = bufferBytes,
			PreshaderOffsetBytes = firstResource == prefix + 16 * registers ? prefix : null,
			UsedDBufferTextures = At( Set + 0x1d4, 1 ).ReadByte(),
			UsesPerInstanceCustomData = (At( Set + 0x1d6, 2 ).ReadUInt16() & 0x100) != 0
		};
		if ( !details ) return set;
		var (data, bytes) = ArrayAt( Set + 0xf8, 1, 1024 * 1024 );
		var (nameStart, nameCount) = ArrayAt( Set + 0xc8, 12 );
		var symbols = new string[nameCount];
		for ( int i = 0; i < symbols.Length; ++i ) symbols[i] = names.GetValueOrDefault( nameStart + 12 * i );
		var fields = Fields( registers );
		return set with
		{
			Names = symbols,
			Bytecode = At( data, bytes ).ReadBytes( bytes ),
			Fields = fields,
			Headers = Headers( bytes, fields.Length )
		};
	}

	MaterialUniformHeader[] Headers( int bytes, int fields )
	{
		var (begin, count) = ArrayAt( Set, 16, 16384 );
		var result = new MaterialUniformHeader[count];
		At( begin, count * 16 );
		for ( int i = 0; i < count; ++i )
		{
			int opcode = r.Count( bytes ), length = r.Count( bytes - opcode );
			int field = r.Count( fields ), outputs = r.Count( fields - field );
			if ( length == 0 || outputs == 0 ) throw new InvalidDataException( "Empty material preshader." );
			result[i] = new( opcode, length, field, outputs );
		}
		return result;
	}

	MaterialUniformField[] Fields( int registers )
	{
		var (begin, count) = ArrayAt( Set + 0x10, 12, 16384 );
		var result = new MaterialUniformField[count];
		for ( int i = 0; i < count; ++i )
		{
			At( begin + i * 12, 9 );
			int offset = r.Count( registers * 128 ), component = r.Count( 65535 );
			byte type = r.ReadByte();
			if ( type is < 1 or > 24 ) throw new NotSupportedException( $"Unknown material preshader field type {type}." );
			int components = type >= 21 ? 16 : (type - 1) % 4 + 1;
			int end = type switch
			{
				>= 13 and <= 16 => (offset + components + 31) / 32, // Bool offsets are in bits.
				>= 5 and <= 8 or >= 17 and <= 20 or >= 22 => offset + 2 * components,
				_ => offset + components
			};
			if ( end > registers * 4 ) throw new InvalidDataException( "Material preshader field outside buffer." );
			result[i] = new( offset, component, type );
		}
		return result;
	}

	internal (uint[] Keys, byte[] Frequencies) Shaders()
	{
		var keys = new List<uint>();
		var frequencies = new List<byte>();
		void Append( int map )
		{
			var (shaders, length) = ArrayAt( map + 0x38, 8, 16384 - keys.Count );
			for ( int j = 0; j < length; ++j )
			{
				int shader = Target( shaders + 8 * j, 0xe0 );
				frequencies.Add( (byte)(At( shader + 0xd0, 4 ).ReadUInt32() & 15) );
				keys.Add( At( shader + 0xdc, 4 ).ReadUInt32() );
			}
		}
		// Keep the ordered vertex factory maps in record order. The root
		// FShaderMapContent can also own shaders with no vertex factory.
		var (maps, count) = ArrayAt( 0x60, 8, 256 );
		for ( int i = 0; i < count; ++i ) Append( Target( maps + i * 8, 0x68 ) );
		Append( 0 );
		return (keys.ToArray(), frequencies.ToArray());
	}
}
