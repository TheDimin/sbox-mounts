#nullable enable

namespace Sandbox.Mounting.Valheim.Unity.Serialized;

internal readonly record struct SerializedHash128( ulong First, ulong Second )
{
	public bool IsZero => First == 0 && Second == 0;

	public static SerializedHash128 Read( SerializedEndianReader reader )
	{
		Span<byte> bytes = stackalloc byte[16];
		reader.ReadExactly( bytes );
		return new SerializedHash128(
			BinaryPrimitives.ReadUInt64BigEndian( bytes ),
			BinaryPrimitives.ReadUInt64BigEndian( bytes[8..] ) );
	}

	public override string ToString() => $"{First:x16}{Second:x16}";
}

internal readonly record struct PPtr( int FileId, long PathId )
{
	public bool IsNull => PathId == 0;
	public bool IsLocal => FileId == 0;
	public int ExternalIndex => FileId > 0 ? FileId - 1 : -1;
}

internal sealed record SerializedFileHeader(
	long MetadataSize,
	long FileSize,
	uint Version,
	long DataOffset,
	bool BigEndian,
	long HeaderSize );

[Flags]
internal enum TypeTreeNodeFlags : byte
{
	None = 0,
	Array = 1,
	Reference = 2,
	Registry = 4,
	ArrayOfReferences = 8
}

internal sealed record SerializedTypeTreeNode(
	ushort Version,
	byte Level,
	TypeTreeNodeFlags Flags,
	uint TypeStringOffset,
	uint NameStringOffset,
	int ByteSize,
	uint Index,
	uint MetaFlags,
	ulong ReferenceTypeHash,
	string TypeName,
	string Name )
{
	public bool IsArray => (Flags & TypeTreeNodeFlags.Array) != 0;
	public bool IsAligned => (MetaFlags & 0x4000) != 0;
}

internal sealed class TypeTreeField
{
	private readonly TypeTreeField[] _children;

	public SerializedTypeTreeNode Node { get; }
	public IReadOnlyList<TypeTreeField> Children => _children;
	public string Name => Node.Name;
	public string TypeName => Node.TypeName;
	public int ByteSize => Node.ByteSize;
	public bool IsArray => Node.IsArray;
	public bool IsAligned => Node.IsAligned;

	internal TypeTreeField( SerializedTypeTreeNode node, TypeTreeField[] children )
	{
		Node = node;
		_children = children;
	}
}

internal sealed class SerializedTypeTree
{
	private readonly SerializedTypeTreeNode[] _nodes;

	public IReadOnlyList<SerializedTypeTreeNode> Nodes => _nodes;
	public ReadOnlyMemory<byte> StringBuffer { get; }
	public TypeTreeField? Root { get; }

	internal SerializedTypeTree( SerializedTypeTreeNode[] nodes, byte[] stringBuffer )
	{
		_nodes = nodes;
		StringBuffer = stringBuffer;
		Root = BuildFieldTree( nodes );
	}

	private static TypeTreeField? BuildFieldTree( SerializedTypeTreeNode[] nodes )
	{
		if ( nodes.Length == 0 )
			return null;

		if ( nodes[0].Level != 0 )
			throw new InvalidDataException( $"Type tree root has invalid level {nodes[0].Level}." );

		for ( int i = 0; i < nodes.Length; ++i )
		{
			var level = nodes[i].Level;
			if ( level >= 128 )
				throw new InvalidDataException( "Type tree nesting exceeds 127 levels." );

			if ( i > 0 && level > nodes[i - 1].Level + 1 )
				throw new InvalidDataException( $"Type tree level jumps from {nodes[i - 1].Level} to {level} at node {i}." );

			if ( i > 0 && level == 0 )
				throw new InvalidDataException( "A serialized type tree contains multiple roots." );

		}

		// Build iteratively. Rust's bundles contain very large Unity type trees; recursive
		// construction can exhaust the CLR stack before the format safety limits run.
		var stack = new Stack<(SerializedTypeTreeNode Node, List<TypeTreeField> Children)>();
		stack.Push( (nodes[0], []) );
		TypeTreeField? root = null;
		for ( int cursor = 1; cursor < nodes.Length; ++cursor )
		{
			SerializedTypeTreeNode node = nodes[cursor];
			while ( stack.Count != 0 && node.Level <= stack.Peek().Node.Level )
			{
				var completed = stack.Pop();
				var field = new TypeTreeField( completed.Node, [.. completed.Children] );
				if ( stack.Count == 0 ) root = field;
				else stack.Peek().Children.Add( field );
			}

			if ( stack.Count == 0 || node.Level != stack.Peek().Node.Level + 1 )
				throw new InvalidDataException( $"Type tree node {cursor} has no direct parent." );
			stack.Push( (node, []) );
		}

		while ( stack.Count != 0 )
		{
			var completed = stack.Pop();
			var field = new TypeTreeField( completed.Node, [.. completed.Children] );
			if ( stack.Count == 0 ) root = field;
			else stack.Peek().Children.Add( field );
		}

		return root ?? throw new InvalidDataException( "Type tree did not form one complete hierarchy." );
	}
}

internal sealed class SerializedType
{
	public int ClassId { get; init; }
	public bool IsStripped { get; init; }
	public ushort ScriptTypeIndex { get; init; }
	public SerializedHash128? ScriptId { get; init; }
	public SerializedHash128 TypeHash { get; init; }
	public SerializedTypeTree? TypeTree { get; init; }
	public IReadOnlyList<int> Dependencies { get; init; } = [];
	public SerializedReferenceType? ReferenceType { get; init; }
	public bool IsReferenceType => ReferenceType is not null;
}

internal sealed record SerializedReferenceType( string ClassName, string Namespace, string AssemblyName );

internal sealed class SerializedObjectInfo
{
	public long PathId { get; init; }
	public long ByteOffset { get; init; }
	public uint ByteSize { get; init; }
	public int TypeIndex { get; init; }
	public int ClassId => Type.ClassId;
	public SerializedType Type { get; init; } = null!;
	public long AbsoluteByteOffset { get; init; }
}

internal sealed record SerializedExternalReference(
	string VirtualAssetPath,
	SerializedHash128 Guid,
	int Type,
	string Path );

internal sealed class SerializedFileMetadata
{
	public string UnityVersion { get; init; } = string.Empty;
	public uint TargetPlatform { get; init; }
	public bool HasTypeTree { get; init; }
	public IReadOnlyList<SerializedType> Types { get; init; } = [];
	public IReadOnlyList<SerializedObjectInfo> Objects { get; init; } = [];
	public IReadOnlyList<PPtr> ScriptReferences { get; init; } = [];
	public IReadOnlyList<SerializedExternalReference> Externals { get; init; } = [];
	public IReadOnlyList<SerializedType> ReferenceTypes { get; init; } = [];
	public string UserInformation { get; init; } = string.Empty;
}
