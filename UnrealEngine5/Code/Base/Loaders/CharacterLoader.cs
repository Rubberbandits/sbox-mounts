using Sandbox;
using Sandbox.Animation;
using Sandbox.Mounting;
using System;
using System.Runtime.InteropServices;
using UnrealEngine5.Formats;
using Bone = UnrealEngine5.Formats.Bone;

namespace UnrealEngine5.Base;

internal sealed class SequenceLoader( Func<Formats.AnimationSequence> read, Func<string, Formats.AnimationSequence> slot = null ) : ResourceLoader<GameMount>
{
	protected override ResourceLoader ResolveChild( string name, out ResourceType type )
	{
		type = ResourceType.AnimationClip;
		if ( slot == null || name.Length <= 5 || !name.EndsWith( ".anim", StringComparison.OrdinalIgnoreCase ) ) return null;
		return new SequenceLoader( () => slot( name[..^5] ) );
	}

	protected override object Load()
	{
		var sequence = read();
		if ( sequence == null ) return null;
		string path = Host.FindAsset( ResourceType.AnimationSkeleton, sequence.Skeleton );
		if ( path == null || Skeleton.Load( path ) is not { IsError: false } skeleton ) return null;
		var clip = new ClipBuilder { Skeleton = skeleton, FrameRate = sequence.Rate, IsAdditive = sequence.Additive };
		foreach ( var frame in sequence.Frames )
		{
			for ( int i = 0; i < frame.Length; ++i ) frame[i] = SkeletonLoader.Uniform( frame[i] );
			clip.AddFrame( frame );
		}
		return clip.Create( Path );
	}
}

internal sealed class SkeletonLoader( Func<Bone[]> read ) : ResourceLoader<GameMount>
{
	// Both builders require exactly uniform scale, even when imported axes differ by one ULP.
	internal static Transform Uniform( Transform pose )
	{
		var scale = pose.Scale;
		return pose.WithScale( (scale.x + scale.y + scale.z) / 3f );
	}

	protected override object Load()
	{
		var bones = read();
		var builder = new SkeletonBuilder();
		foreach ( var bone in bones )
			builder.AddBone( bone.Name, Uniform( bone.Local ), bone.Parent < 0 ? null : bones[bone.Parent].Name );
		return builder.Create( Path );
	}
}

internal sealed class CharacterLoader( Func<SkeletalMesh> read ) : ResourceLoader<GameMount>
{
	[StructLayout( LayoutKind.Sequential )]
	struct SkinnedVertex
	{
		[VertexLayout.Position] public Vector3 Position;
		[VertexLayout.Normal] public Vector3 Normal;
		[VertexLayout.Tangent] public Vector4 Tangent;
		[VertexLayout.TexCoord] public Vector2 TexCoord0;
		[VertexLayout.TexCoord] public Vector2 TexCoord1;
		[VertexLayout.Color] public Color32 Color;
		[VertexLayout.BlendIndices] public Color32 Indices;
		[VertexLayout.BlendWeight] public Color32 Weights;
	}

	protected override object Load()
	{
		var asset = read();
		var builder = Model.Builder.WithName( Path );
		var world = new Transform[asset.Bones.Length];
		for ( int i = 0; i < world.Length; ++i )
		{
			var bone = asset.Bones[i];
			world[i] = bone.Parent < 0 ? bone.Local : world[bone.Parent].ToWorld( bone.Local );
			builder.AddBone( bone.Name, world[i].Position, world[i].Rotation, bone.Parent < 0 ? null : asset.Bones[bone.Parent].Name );
		}

		foreach ( var section in asset.Lod.Sections )
		{
			if ( section.Triangles == 0 ) continue;
			var vertices = new SkinnedVertex[section.MaxVertex - section.MinVertex + 1];
			for ( int i = 0; i < vertices.Length; ++i )
			{
				int source = section.MinVertex + i;
				var v = asset.Lod.Vertices[source];
				var skin = asset.Weights[source];
				vertices[i] = new()
				{
					Position = v.Position,
					Normal = v.Normal,
					Tangent = v.Tangent,
					TexCoord0 = new( v.TexCoord0.x, v.TexCoord0.y ),
					TexCoord1 = new( v.TexCoord1.x, v.TexCoord1.y ),
					Color = Color32.White,
					Indices = skin.Indices,
					Weights = skin.Weights
				};
			}
			var indices = asset.Lod.Indices.AsSpan( section.FirstIndex, section.Triangles * 3 ).ToArray();
			for ( int i = 0; i < indices.Length; ++i ) indices[i] -= section.MinVertex;
			var mesh = new Mesh( Host.SectionMaterial( asset.Materials, section.Material ) );
			mesh.CreateVertexBuffer<SkinnedVertex>( vertices.Length, vertices );
			mesh.CreateIndexBuffer( indices.Length, indices );
			var bounds = BBox.FromPositionAndSize( vertices[0].Position, 0 );
			foreach ( var v in vertices ) bounds = bounds.AddPoint( v.Position );
			mesh.Bounds = bounds;
			builder.AddMesh( mesh );
		}
		return builder.Create();
	}
}
