namespace UnrealEngine5.Formats;

// FHashedMaterialParameterInfo uses the original name (including spaces and
// layer dots), the parameter index and the association as a single identity.
internal readonly record struct MaterialUniformNumeric( string Name, int Index, byte Association, byte Type,
	MaterialVector Default, int DefaultValueOffset );
internal enum MaterialTextureKind : byte { Standard2D, Cube, Array2D, ArrayCube, Volume, Virtual, SparseVolume }
internal readonly record struct MaterialUniformTexture( string Name, int Index, byte Association, MaterialTextureKind Kind,
	int TextureIndex, byte SamplerSource, byte VirtualTextureLayerIndex );
internal readonly record struct MaterialUniformStack( int[] Layers, int PreallocatedStackTextureIndex );
internal readonly record struct MaterialUniformHeader( int OpcodeOffset, int OpcodeSize, int FieldIndex, int NumFields );
internal readonly record struct MaterialUniformField( int BufferOffset, int ComponentIndex, byte Type );

internal sealed record MaterialUniformSet
{
	public MaterialUniformNumeric[] Numeric { get; init; } = [];
	public MaterialUniformTexture[] Textures { get; init; } = [];
	public MaterialUniformStack[] VTStacks { get; init; } = [];
	public int BufferRegisters { get; init; }
	public int ConstantBufferBytes { get; init; }
	public int? PreshaderOffsetBytes { get; init; }
	public bool UsesPerInstanceCustomData { get; init; }
	public byte UsedDBufferTextures { get; init; }
	// Optional inspection data. Never retain the memory image itself.
	public MaterialUniformHeader[] Headers { get; init; } = [];
	public MaterialUniformField[] Fields { get; init; } = [];
	public byte[] Bytecode { get; init; } = [];
	public string[] Names { get; init; } = [];
}
