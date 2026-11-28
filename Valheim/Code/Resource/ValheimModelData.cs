namespace Sandbox.Mounting.Valheim;

internal sealed class ValheimModelData
{
	public required string Name { get; init; }
	public List<ValheimBoneData> Bones { get; } = [];
	public List<ValheimMeshData> Meshes { get; } = [];
	public List<ValheimAnimationData> Animations { get; } = [];
	public List<ValheimColliderData> Colliders { get; } = [];
	public Dictionary<int, float> LodDistances { get; } = [];
}

internal readonly record struct ValheimBoneData(
	string Name,
	int Parent,
	Vector3 Position,
	Rotation Rotation,
	Vector3 Scale );

internal sealed class ValheimMeshData
{
	public required string Name { get; init; }
	public required ValheimVertex[] Vertices { get; init; }
	public required IReadOnlyList<ValheimSubmeshData> Submeshes { get; init; }
	public int VertexPayloadSize { get; init; }
	public int IndexPayloadSize { get; init; }
	public IReadOnlyDictionary<int, int> VertexStreamStrides { get; init; } = new Dictionary<int, int>();
	public int Lod { get; init; }
	public IReadOnlyDictionary<string, MorphDelta[]> MorphTargets { get; init; } = new Dictionary<string, MorphDelta[]>();
}

internal sealed record ValheimMaterialBinding(
	string MountedPath,
	string SourceIdentity,
	ValheimMaterialData EmbeddedMaterial )
{
	public bool IsEmbedded => EmbeddedMaterial is not null;
}

internal readonly record struct ValheimSubmeshData( int[] Indices, ValheimMaterialBinding Material );

internal sealed class ValheimAnimationData
{
	public required string Name { get; set; }
	public required float FrameRate { get; init; }
	public required bool Looping { get; init; }
	public required IReadOnlyList<Transform[]> Frames { get; init; }
}

internal abstract record ValheimColliderData;
internal sealed record ValheimBoxColliderData( Vector3 Extents, Vector3 Center, Rotation Rotation ) : ValheimColliderData;
internal sealed record ValheimSphereColliderData( float Radius, Vector3 Center ) : ValheimColliderData;
internal sealed record ValheimCapsuleColliderData( Vector3 Start, Vector3 End, float Radius ) : ValheimColliderData;
internal sealed record ValheimMeshColliderData( Vector3[] Vertices, int[] Indices, bool Convex ) : ValheimColliderData;

internal struct ValheimVertex
{
	[VertexLayout.Position] public Vector3 Position;
	[VertexLayout.Color] public Color32 Color;
	[VertexLayout.Normal] public Vector3 Normal;
	[VertexLayout.Tangent] public Vector4 Tangent;
	[VertexLayout.TexCoord] public Vector2 TexCoord;
	[VertexLayout.BlendIndices] public Color32 BlendIndices;
	[VertexLayout.BlendWeight] public Color32 BlendWeights;
}
