#nullable enable

namespace Sandbox.Mounting.Valheim.Unity.Serialized;

/// <summary>
/// Reader for Unity SerializedFile format 22. Asset payloads remain in the backing source and are
/// exposed as independent bounded readers.
/// </summary>
internal sealed class SerializedFile : IDisposable
{
	private const uint SupportedVersion = 22;
	private const int MaximumTypeCount = 1_000_000;
	private const int MaximumTypeTreeNodeCount = 4_000_000;
	private const int MaximumObjectCount = 16_000_000;
	private const int MaximumReferenceCount = 4_000_000;
	private const int MaximumStringBufferSize = 512 * 1024 * 1024;
	private const int MaximumMetadataByteCount = 256 * 1024 * 1024;
	private const int MaximumBufferedObjectByteCount = 64 * 1024 * 1024;
	private const int FixedHeaderByteCount = 48;

	private static readonly byte[] CommonTypeTreeStrings = Encoding.UTF8.GetBytes(
		"AABB\0AnimationClip\0AnimationCurve\0AnimationState\0Array\0Base\0BitField\0bitset\0bool\0char\0" +
		"ColorRGBA\0Component\0data\0deque\0double\0dynamic_array\0FastPropertyName\0first\0float\0Font\0" +
		"GameObject\0Generic Mono\0GradientNEW\0GUID\0GUIStyle\0int\0list\0long long\0map\0Matrix4x4f\0MdFour\0" +
		"MonoBehaviour\0MonoScript\0m_ByteSize\0m_Curve\0m_EditorClassIdentifier\0m_EditorHideFlags\0m_Enabled\0" +
		"m_ExtensionPtr\0m_GameObject\0m_Index\0m_IsArray\0m_IsStatic\0m_MetaFlag\0m_Name\0m_ObjectHideFlags\0" +
		"m_PrefabInternal\0m_PrefabParentObject\0m_Script\0m_StaticEditorFlags\0m_Type\0m_Version\0Object\0" +
		"pair\0PPtr<Component>\0PPtr<GameObject>\0PPtr<Material>\0PPtr<MonoBehaviour>\0PPtr<MonoScript>\0" +
		"PPtr<Object>\0PPtr<Prefab>\0PPtr<Sprite>\0PPtr<TextAsset>\0PPtr<Texture>\0PPtr<Texture2D>\0PPtr<Transform>\0" +
		"Prefab\0Quaternionf\0Rectf\0RectInt\0RectOffset\0second\0set\0short\0size\0SInt16\0SInt32\0SInt64\0" +
		"SInt8\0staticvector\0string\0TextAsset\0TextMesh\0Texture\0Texture2D\0Transform\0TypelessData\0UInt16\0" +
		"UInt32\0UInt64\0UInt8\0unsigned int\0unsigned long long\0unsigned short\0vector\0Vector2f\0Vector3f\0" +
		"Vector4f\0m_ScriptingClassIdentifier\0Gradient\0Type*\0int2_storage\0int3_storage\0BoundsInt\0" +
		"m_CorrespondingSourceObject\0m_PrefabInstance\0m_PrefabAsset\0FileSize\0Hash128\0RenderingLayerMask\0" +
		"fixed_array\0EntityId\0LoadableObjectId\0LoadableSceneId\0" );

	private readonly IRandomAccessDataSource _source;
	private readonly bool _ownsSource;
	private readonly Dictionary<long, SerializedObjectInfo> _objectsByPathId;
	private bool _disposed;

	public SerializedFileHeader Header { get; }
	public SerializedFileMetadata Metadata { get; }
	public IReadOnlyList<SerializedObjectInfo> Objects => Metadata.Objects;

	private SerializedFile(
		IRandomAccessDataSource source,
		bool ownsSource,
		SerializedFileHeader header,
		SerializedFileMetadata metadata )
	{
		_source = source;
		_ownsSource = ownsSource;
		Header = header;
		Metadata = metadata;
		_objectsByPathId = new Dictionary<long, SerializedObjectInfo>( metadata.Objects.Count );

		foreach ( var info in metadata.Objects )
		{
			if ( !_objectsByPathId.TryAdd( info.PathId, info ) )
				throw new InvalidDataException( $"Serialized file contains duplicate path ID {info.PathId}." );
		}
	}

	public static SerializedFile Open( IRandomAccessDataSource source, bool ownsSource = true )
	{
		ArgumentNullException.ThrowIfNull( source );
		try
		{
			var header = ReadHeader( source );
			var metadata = ReadMetadata( source, header );
			return new SerializedFile( source, ownsSource, header, metadata );
		}
		catch
		{
			if ( ownsSource )
				source.Dispose();
			throw;
		}
	}

	public static SerializedFile Open( Stream stream, bool leaveOpen = false )
	{
		ArgumentNullException.ThrowIfNull( stream );
		return Open( new SynchronizedStreamDataSource( stream, leaveOpen ), true );
	}

	public bool TryGetObject( long pathId, out SerializedObjectInfo info )
	{
		ObjectDisposedException.ThrowIf( _disposed, this );
		return _objectsByPathId.TryGetValue( pathId, out info! );
	}

	public SerializedObjectInfo GetObject( long pathId )
	{
		if ( !TryGetObject( pathId, out var info ) )
			throw new KeyNotFoundException( $"Serialized object {pathId} does not exist." );

		return info;
	}

	public SerializedEndianReader OpenObject( long pathId ) => OpenObject( GetObject( pathId ) );

	public SerializedEndianReader OpenObject( SerializedObjectInfo info )
	{
		ArgumentNullException.ThrowIfNull( info );
		ObjectDisposedException.ThrowIf( _disposed, this );
		if ( info.ByteSize <= MaximumBufferedObjectByteCount )
		{
			int byteSize = checked((int)info.ByteSize);
			byte[] bytes = new byte[byteSize];
			_source.ReadExactly( info.AbsoluteByteOffset, bytes );
			var bufferedSource = new BufferedWindowDataSource( bytes, info.AbsoluteByteOffset );
			return new SerializedEndianReader( bufferedSource, info.AbsoluteByteOffset, byteSize, Header.BigEndian );
		}
		return new SerializedEndianReader( _source, info.AbsoluteByteOffset, info.ByteSize, Header.BigEndian );
	}

	public SerializedEndianReader OpenDataSlice( long relativeOffset, long length )
	{
		ObjectDisposedException.ThrowIf( _disposed, this );
		if ( relativeOffset < 0 || length < 0 || relativeOffset > Header.FileSize - Header.DataOffset || length > Header.FileSize - Header.DataOffset - relativeOffset )
			throw new InvalidDataException( $"Serialized data slice [{relativeOffset}, {relativeOffset + length}) is outside the data section." );

		return new SerializedEndianReader( _source, checked(Header.DataOffset + relativeOffset), length, Header.BigEndian );
	}

	public TypeTreeReadResult ReadObjectFields( long pathId, params string[] fieldPaths )
	{
		var info = GetObject( pathId );
		return TypeTreeReader.ReadSelected( OpenObject( info ), info.Type, fieldPaths );
	}

	public TypeTreeReadResult ReadObjectFieldsUntil( long pathId, string stopAfterPath, params string[] fieldPaths )
	{
		var info = GetObject( pathId );
		return TypeTreeReader.ReadSelectedUntil( OpenObject( info ), info.Type, fieldPaths, stopAfterPath );
	}

	public void Dispose()
	{
		if ( _disposed )
			return;

		_disposed = true;
		if ( _ownsSource )
			_source.Dispose();
	}

	private static SerializedFileHeader ReadHeader( IRandomAccessDataSource source )
	{
		if ( source.Length < FixedHeaderByteCount )
			throw new InvalidDataException( "Serialized file is too short for a format-22 header." );

		byte[] bytes = new byte[FixedHeaderByteCount];
		source.ReadExactly( 0, bytes );
		using var bufferedSource = new BufferedWindowDataSource( bytes, 0 );
		var reader = new SerializedEndianReader( bufferedSource, 0, bytes.Length, true );
		_ = reader.ReadUInt32(); // Legacy metadata size, zero for large files.
		_ = reader.ReadUInt32(); // Legacy file size, zero for large files.
		var version = reader.ReadUInt32();
		_ = reader.ReadUInt32(); // Legacy data offset, zero for large files.
		var bigEndian = reader.ReadBoolean();
		reader.Skip( 3 );

		if ( version != SupportedVersion )
			throw new NotSupportedException( $"Unity SerializedFile version {version} is not supported; expected {SupportedVersion}." );

		var metadataSize = reader.ReadUInt32();
		var fileSize = reader.ReadInt64();
		var dataOffset = reader.ReadInt64();
		reader.Skip( 8 );

		if ( fileSize < reader.Position || fileSize > source.Length )
			throw new InvalidDataException( $"Serialized file declares invalid file size {fileSize} for a {source.Length}-byte source." );

		if ( dataOffset < reader.Position || dataOffset > fileSize )
			throw new InvalidDataException( $"Serialized file declares invalid data offset {dataOffset}." );

		if ( metadataSize > dataOffset - reader.Position )
			throw new InvalidDataException( $"Serialized metadata ({metadataSize} bytes) overlaps the data section at {dataOffset}." );

		return new SerializedFileHeader( metadataSize, fileSize, version, dataOffset, bigEndian, reader.Position );
	}

	private static SerializedFileMetadata ReadMetadata( IRandomAccessDataSource source, SerializedFileHeader header )
	{
		if ( header.MetadataSize > MaximumMetadataByteCount )
			throw new InvalidDataException( $"Serialized metadata ({header.MetadataSize} bytes) exceeds the {MaximumMetadataByteCount}-byte limit." );

		int metadataSize = checked((int)header.MetadataSize);
		byte[] bytes = new byte[metadataSize];
		source.ReadExactly( header.HeaderSize, bytes );
		using var bufferedSource = new BufferedWindowDataSource( bytes, header.HeaderSize );
		var reader = new SerializedEndianReader( bufferedSource, header.HeaderSize, metadataSize, header.BigEndian );
		var unityVersion = reader.ReadNullTerminatedUtf8();
		var targetPlatform = reader.ReadUInt32();
		var hasTypeTree = reader.ReadBoolean();

		var typeCount = ReadCount( reader, "serialized type", MaximumTypeCount, 23 );
		var types = new SerializedType[typeCount];
		for ( int i = 0; i < types.Length; ++i )
			types[i] = ReadType( reader, hasTypeTree, false );

		var objectCount = ReadCount( reader, "object", MaximumObjectCount, 24 );
		reader.Align();
		var objects = new SerializedObjectInfo[objectCount];
		for ( int i = 0; i < objects.Length; ++i )
		{
			reader.Align();
			var pathId = reader.ReadInt64();
			var byteOffset = reader.ReadInt64();
			var byteSize = reader.ReadUInt32();
			var typeIndex = reader.ReadInt32();

			if ( typeIndex < 0 || typeIndex >= types.Length )
				throw new InvalidDataException( $"Object {pathId} references invalid type index {typeIndex}." );

			if ( byteOffset < 0 || byteOffset > header.FileSize - header.DataOffset || byteSize > header.FileSize - header.DataOffset - byteOffset )
				throw new InvalidDataException( $"Object {pathId} range [{byteOffset}, {byteOffset + byteSize}) is outside the serialized data section." );

			objects[i] = new SerializedObjectInfo
			{
				PathId = pathId,
				ByteOffset = byteOffset,
				ByteSize = byteSize,
				TypeIndex = typeIndex,
				Type = types[typeIndex],
				AbsoluteByteOffset = checked(header.DataOffset + byteOffset)
			};
		}

		var scriptCount = ReadCount( reader, "script reference", MaximumReferenceCount, 12 );
		var scripts = new PPtr[scriptCount];
		for ( int i = 0; i < scripts.Length; ++i )
		{
			var fileId = reader.ReadInt32();
			reader.Align();
			scripts[i] = new PPtr( fileId, reader.ReadInt64() );
		}

		var externalCount = ReadCount( reader, "external reference", MaximumReferenceCount, 22 );
		var externals = new SerializedExternalReference[externalCount];
		for ( int i = 0; i < externals.Length; ++i )
		{
			var virtualPath = reader.ReadNullTerminatedUtf8();
			var guid = SerializedHash128.Read( reader );
			var type = reader.ReadInt32();
			var path = reader.ReadNullTerminatedUtf8();
			externals[i] = new SerializedExternalReference( virtualPath, guid, type, path );
		}

		var referenceTypeCount = ReadCount( reader, "reference type", MaximumTypeCount, 23 );
		var referenceTypes = new SerializedType[referenceTypeCount];
		for ( int i = 0; i < referenceTypes.Length; ++i )
			referenceTypes[i] = ReadType( reader, hasTypeTree, true );

		var userInformation = reader.ReadNullTerminatedUtf8();

		return new SerializedFileMetadata
		{
			UnityVersion = unityVersion,
			TargetPlatform = targetPlatform,
			HasTypeTree = hasTypeTree,
			Types = types,
			Objects = objects,
			ScriptReferences = scripts,
			Externals = externals,
			ReferenceTypes = referenceTypes,
			UserInformation = userInformation
		};
	}

	private static SerializedType ReadType( SerializedEndianReader reader, bool hasTypeTree, bool isReferenceType )
	{
		var classId = reader.ReadInt32();
		var isStripped = reader.ReadBoolean();
		var scriptTypeIndex = reader.ReadUInt16();
		SerializedHash128? scriptId = null;
		if ( classId == 114 || (isReferenceType && scriptTypeIndex != ushort.MaxValue) )
			scriptId = SerializedHash128.Read( reader );

		var typeHash = SerializedHash128.Read( reader );
		SerializedTypeTree? tree = null;
		IReadOnlyList<int> dependencies = [];
		SerializedReferenceType? referenceType = null;

		if ( hasTypeTree )
		{
			var nodeCount = ReadCount( reader, "type-tree node", MaximumTypeTreeNodeCount, 32 );
			var stringBufferSize = reader.ReadInt32();
			if ( stringBufferSize < 0 || stringBufferSize > MaximumStringBufferSize )
				throw new InvalidDataException( $"Invalid type-tree string buffer size {stringBufferSize}." );

			var required = checked((long)nodeCount * 32 + stringBufferSize);
			if ( required > reader.Remaining )
				throw new EndOfStreamException( $"Type tree requires {required} bytes but only {reader.Remaining} remain." );

			var rawNodes = new RawTypeTreeNode[nodeCount];
			for ( int i = 0; i < rawNodes.Length; ++i )
			{
				rawNodes[i] = new RawTypeTreeNode(
					reader.ReadUInt16(),
					reader.ReadByte(),
					(TypeTreeNodeFlags)reader.ReadByte(),
					reader.ReadUInt32(),
					reader.ReadUInt32(),
					reader.ReadInt32(),
					reader.ReadUInt32(),
					reader.ReadUInt32(),
					reader.ReadUInt64() );
			}

			var stringBuffer = reader.ReadBytes( stringBufferSize );
			var nodes = new SerializedTypeTreeNode[nodeCount];
			for ( int i = 0; i < nodes.Length; ++i )
			{
				var raw = rawNodes[i];
				nodes[i] = new SerializedTypeTreeNode(
					raw.Version, raw.Level, raw.Flags, raw.TypeStringOffset, raw.NameStringOffset,
					raw.ByteSize, raw.Index, raw.MetaFlags, raw.ReferenceTypeHash,
					ReadTypeTreeString( raw.TypeStringOffset, stringBuffer ),
					ReadTypeTreeString( raw.NameStringOffset, stringBuffer ) );
			}

			tree = new SerializedTypeTree( nodes, stringBuffer );

			if ( isReferenceType )
			{
				referenceType = new SerializedReferenceType(
					reader.ReadNullTerminatedUtf8(),
					reader.ReadNullTerminatedUtf8(),
					reader.ReadNullTerminatedUtf8() );
			}
			else
			{
				var dependencyCount = ReadCount( reader, "type dependency", MaximumReferenceCount, sizeof(int) );
				var values = new int[dependencyCount];
				for ( int i = 0; i < values.Length; ++i )
					values[i] = reader.ReadInt32();
				dependencies = values;
			}
		}

		return new SerializedType
		{
			ClassId = classId,
			IsStripped = isStripped,
			ScriptTypeIndex = scriptTypeIndex,
			ScriptId = scriptId,
			TypeHash = typeHash,
			TypeTree = tree,
			Dependencies = dependencies,
			ReferenceType = referenceType
		};
	}

	private static int ReadCount( SerializedEndianReader reader, string description, int maximum, int minimumItemSize )
	{
		var count = reader.ReadInt32();
		if ( count < 0 || count > maximum )
			throw new InvalidDataException( $"Invalid {description} count {count}." );

		if ( minimumItemSize > 0 && (long)count * minimumItemSize > reader.Remaining )
			throw new EndOfStreamException( $"{description} count {count} cannot fit in the remaining {reader.Remaining} bytes." );

		return count;
	}

	private static string ReadTypeTreeString( uint encodedOffset, byte[] localBuffer )
	{
		var common = (encodedOffset & 0x8000_0000u) != 0;
		var offset = encodedOffset & 0x7fff_ffffu;
		var buffer = common ? CommonTypeTreeStrings : localBuffer;
		if ( offset >= buffer.Length )
			throw new InvalidDataException( $"Type-tree string offset 0x{encodedOffset:X8} is outside its string table." );

		var end = Array.IndexOf( buffer, (byte)0, checked((int)offset) );
		if ( end < 0 )
			throw new InvalidDataException( $"Type-tree string at 0x{encodedOffset:X8} is not null terminated." );

		try
		{
			return new UTF8Encoding( false, true ).GetString( buffer, checked((int)offset), end - checked((int)offset) );
		}
		catch ( DecoderFallbackException exception )
		{
			throw new InvalidDataException( $"Type-tree string at 0x{encodedOffset:X8} is invalid UTF-8.", exception );
		}
	}

	private readonly record struct RawTypeTreeNode(
		ushort Version,
		byte Level,
		TypeTreeNodeFlags Flags,
		uint TypeStringOffset,
		uint NameStringOffset,
		int ByteSize,
		uint Index,
		uint MetaFlags,
		ulong ReferenceTypeHash );

	/// <summary>
	/// Exposes one already-fetched source window at its original absolute offset. Keeping the
	/// absolute origin preserves SerializedFile alignment semantics while metadata parsing stays
	/// entirely in memory after one bounded read from the UnityFS entry.
	/// </summary>
	private sealed class BufferedWindowDataSource : IRandomAccessDataSource
	{
		private readonly byte[] _data;
		private readonly long _origin;
		private bool _disposed;

		public long Length { get; }

		public BufferedWindowDataSource( byte[] data, long origin )
		{
			ArgumentNullException.ThrowIfNull( data );
			if ( origin < 0 )
				throw new ArgumentOutOfRangeException( nameof(origin) );

			_data = data;
			_origin = origin;
			Length = checked(origin + data.LongLength);
		}

		public void ReadExactly( long offset, Span<byte> destination )
		{
			ObjectDisposedException.ThrowIf( _disposed, this );
			long relativeOffset = checked(offset - _origin);
			FileRandomAccessDataSource.ValidateRange( relativeOffset, destination.Length, _data.LongLength );
			_data.AsSpan( checked((int)relativeOffset), destination.Length ).CopyTo( destination );
		}

		public void Dispose() => _disposed = true;
	}

	private sealed class SynchronizedStreamDataSource : IRandomAccessDataSource
	{
		private readonly Stream _stream;
		private readonly bool _leaveOpen;
		private readonly object _gate = new();
		private bool _disposed;

		public long Length { get; }

		public SynchronizedStreamDataSource( Stream stream, bool leaveOpen )
		{
			if ( !stream.CanRead || !stream.CanSeek )
				throw new ArgumentException( "Serialized-file streams must be readable and seekable.", nameof(stream) );

			_stream = stream;
			_leaveOpen = leaveOpen;
			Length = stream.Length;
		}

		public void ReadExactly( long offset, Span<byte> destination )
		{
			ObjectDisposedException.ThrowIf( _disposed, this );
			FileRandomAccessDataSource.ValidateRange( offset, destination.Length, Length );
			lock ( _gate )
			{
				_stream.Position = offset;
				_stream.ReadExactly( destination );
			}
		}

		public void Dispose()
		{
			if ( _disposed )
				return;
			_disposed = true;
			if ( !_leaveOpen )
				_stream.Dispose();
		}
	}
}
