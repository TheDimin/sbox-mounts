using System.Buffers;
using System.Buffers.Binary;

namespace Sims4Reader;

/// <summary>
/// High-performance, read-only DBPF package reader.
/// Opens Sims 4 .package files and provides O(1) resource lookup by TGI key.
/// </summary>
///
public sealed class DbpfPackage : IDisposable
{
	private const int HeaderSize = 96;
	private const string Magic = "DBPF";

	private readonly Stream _stream;
	private readonly object _streamLock = new();
	private ResourceEntry[] _entries;
	private Dictionary<ResourceKey, int>? _index;
	private Dictionary<ResourceType, int[]>? _typeIndex;
	private StringTable? _stringTable;
	private bool _stringTableLoaded;

	private DbpfPackage( Stream stream )
	{
		_stream = stream;
		_entries = Array.Empty<ResourceEntry>();
		ReadPackage();
	}

	/// <summary>Opens a package and takes ownership of its stream.</summary>
	public static DbpfPackage Open( Stream stream )
	{
		try
		{
			return new DbpfPackage( stream );
		}
		catch
		{
			stream.Dispose();
			throw;
		}
	}

	/// <summary>
	/// All resource entries in the package.
	/// </summary>
	public IReadOnlyList<ResourceEntry> Entries => _entries;

	/// <summary>
	/// O(1) lookup by full TGI key. Returns null if not found.
	/// The key index is built lazily on first call (not during Open).
	/// </summary>
	public ResourceEntry? Find( ResourceKey key )
	{
		if ( _index == null )
		{
			var index = new Dictionary<ResourceKey, int>( _entries.Length );
			for ( int i = 0; i < _entries.Length; i++ )
				index[_entries[i].Key] = i;
			_index = index;
		}
		return _index.TryGetValue( key, out int idx ) ? _entries[idx] : null;
	}

	/// <summary>
	/// O(1) lookup by Type, Group, Instance.
	/// </summary>
	public ResourceEntry? Find( ResourceType type, uint group, ulong instance )
	{
		return Find( new ResourceKey( type, group, instance ) );
	}

	/// <summary>
	/// Find all entries of a given resource type.
	/// The type index is built lazily on first call (not during Open).
	/// </summary>
	public IEnumerable<ResourceEntry> FindAll( ResourceType type )
	{
		if ( _typeIndex == null )
			BuildTypeIndex();

		if ( _typeIndex!.TryGetValue( type, out var indices ) )
		{
			for ( int i = 0; i < indices.Length; i++ )
				yield return _entries[indices[i]];
		}
	}

	private void BuildTypeIndex()
	{
		var temp = new Dictionary<ResourceType, List<int>>();
		for ( int i = 0; i < _entries.Length; i++ )
		{
			var rt = _entries[i].Key.Type;
			if ( !temp.TryGetValue( rt, out var list ) )
			{
				list = new List<int>();
				temp[rt] = list;
			}
			list.Add( i );
		}

		// Convert to arrays for faster iteration in FindAll
		var result = new Dictionary<ResourceType, int[]>( temp.Count );
		foreach ( var kv in temp )
			result[kv.Key] = kv.Value.ToArray();

		_typeIndex = result;
	}

	/// <summary>Gets the decompressed bytes for an entry.</summary>
	public byte[] GetBytes( ResourceEntry entry ) => GetBytesPartial( entry, int.MaxValue );

	/// <summary>Gets up to the requested number of decompressed bytes.</summary>
	public byte[] GetBytesPartial( ResourceEntry entry, int maxBytes )
	{
		if ( maxBytes <= 0 || entry.ChunkOffset == uint.MaxValue || (entry.FileSize == 1 && entry.MemSize == uint.MaxValue) )
			return Array.Empty<byte>();

		var outputSize = (int)Math.Min( entry.MemSize, (uint)maxBytes );
		var readSize = entry.IsCompressed ? checked((int)entry.FileSize) : Math.Min( outputSize, checked((int)entry.FileSize) );
		var data = new byte[readSize];
		lock ( _streamLock )
		{
			_stream.Position = entry.ChunkOffset;
			_stream.ReadExactly( data );
		}

		return entry.IsCompressed ? Compression.Decompress( data, 0, data.Length, outputSize ) : data;
	}

	/// <summary>Gets decompressed bytes in the same order as the input entries.</summary>
	public byte[][] GetBytesBatch( IReadOnlyList<ResourceEntry> entries )
	{
		var result = new byte[entries.Count][];
		foreach ( var index in Enumerable.Range( 0, entries.Count ).OrderBy( i => entries[i].ChunkOffset ) )
			result[index] = GetBytes( entries[index] );
		return result;
	}

	/// <summary>
	/// Get a typed resource parsed from the entry's data.
	/// </summary>
	public T GetResource<T>( ResourceEntry entry ) where T : IResource, new()
	{
		byte[] data = GetBytes( entry );
		var resource = new T();
		resource.Parse( data );
		return resource;
	}

	/// <summary>
	/// Get the first string table in the package (cached).
	/// </summary>
	public StringTable? GetStringTable()
	{
		if ( _stringTableLoaded ) return _stringTable;
		_stringTableLoaded = true;

		foreach ( var entry in FindAll( ResourceType.StringTable ) )
		{
			_stringTable = GetResource<StringTable>( entry );
			break;
		}
		return _stringTable;
	}

	/// <summary>
	/// Try to resolve a display name for a resource by cross-referencing string tables.
	/// Returns null if no name is found.
	/// </summary>
	public string? GetDisplayName( ResourceEntry entry )
	{
		var stbl = GetStringTable();
		if ( stbl == null ) return null;

		// Try the instance hash as a string table key
		uint hash = (uint)(entry.Key.Instance & 0xFFFFFFFF);
		return stbl.GetString( hash );
	}

	private void ReadPackage()
	{
		Span<byte> headerBuf = stackalloc byte[HeaderSize];
		_stream.Position = 0;
		_stream.ReadExactly( headerBuf );

		// Validate magic
		if ( headerBuf[0] != 'D' || headerBuf[1] != 'B' || headerBuf[2] != 'P' || headerBuf[3] != 'F' )
			throw new InvalidDataException( "Not a DBPF package (invalid magic bytes)" );

		int major = BinaryPrimitives.ReadInt32LittleEndian( headerBuf[4..] );
		if ( major != 2 )
			throw new InvalidDataException( $"Unsupported DBPF major version: {major} (expected 2)" );

		int indexCount = BinaryPrimitives.ReadInt32LittleEndian( headerBuf[36..] );
		int indexSize = BinaryPrimitives.ReadInt32LittleEndian( headerBuf[44..] );
		int indexPosition = BinaryPrimitives.ReadInt32LittleEndian( headerBuf[64..] );
		if ( indexPosition == 0 )
			indexPosition = BinaryPrimitives.ReadInt32LittleEndian( headerBuf[40..] );

		if ( indexCount == 0 || indexPosition == 0 )
		{
			_entries = Array.Empty<ResourceEntry>();
			return;
		}

		ReadIndex( indexPosition, indexSize, indexCount );
	}

	private void ReadIndex( int indexPosition, int indexSize, int indexCount )
	{
		_stream.Position = indexPosition;

		byte[] indexData = ArrayPool<byte>.Shared.Rent( indexSize );
		try
		{
			_stream.ReadExactly( indexData, 0, indexSize );
			var span = indexData.AsSpan( 0, indexSize );

			int pos = 0;
			uint indexType = BinaryPrimitives.ReadUInt32LittleEndian( span[pos..] );
			pos += 4;

			// Read shared header values
			uint sharedType = 0, sharedGroup = 0, sharedInstanceHigh = 0;
			if ( (indexType & 0x01) != 0 ) { sharedType = BinaryPrimitives.ReadUInt32LittleEndian( span[pos..] ); pos += 4; }
			if ( (indexType & 0x02) != 0 ) { sharedGroup = BinaryPrimitives.ReadUInt32LittleEndian( span[pos..] ); pos += 4; }
			if ( (indexType & 0x04) != 0 ) { sharedInstanceHigh = BinaryPrimitives.ReadUInt32LittleEndian( span[pos..] ); pos += 4; }

			_entries = new ResourceEntry[indexCount];

			// Pre-compute per-entry stride based on which fields are shared.
			bool hasType = (indexType & 0x01) == 0;
			bool hasGroup = (indexType & 0x02) == 0;
			bool hasInstanceHigh = (indexType & 0x04) == 0;

			// Parse entries — hot loop with no dictionary writes.
			for ( int i = 0; i < indexCount; i++ )
			{
				uint type = hasType ? BinaryPrimitives.ReadUInt32LittleEndian( span.Slice( pos, 4 ) ) : sharedType;
				if ( hasType ) pos += 4;

				uint group = hasGroup ? BinaryPrimitives.ReadUInt32LittleEndian( span.Slice( pos, 4 ) ) : sharedGroup;
				if ( hasGroup ) pos += 4;

				uint instanceHigh = hasInstanceHigh ? BinaryPrimitives.ReadUInt32LittleEndian( span.Slice( pos, 4 ) ) : sharedInstanceHigh;
				if ( hasInstanceHigh ) pos += 4;

				uint instanceLow = BinaryPrimitives.ReadUInt32LittleEndian( span.Slice( pos, 4 ) ); pos += 4;
				uint chunkOffset = BinaryPrimitives.ReadUInt32LittleEndian( span.Slice( pos, 4 ) ); pos += 4;
				uint fileSize = BinaryPrimitives.ReadUInt32LittleEndian( span.Slice( pos, 4 ) ) & 0x7FFFFFFF; pos += 4;
				uint memSize = BinaryPrimitives.ReadUInt32LittleEndian( span.Slice( pos, 4 ) ); pos += 4;
				ushort compressed = BinaryPrimitives.ReadUInt16LittleEndian( span.Slice( pos, 2 ) ); pos += 2;
				pos += 2; // skip Unknown2

				ulong instance = ((ulong)instanceHigh << 32) | instanceLow;
				var key = new ResourceKey( (ResourceType)type, group, instance );
				_entries[i] = new ResourceEntry( key, chunkOffset, fileSize, memSize, compressed, i );
			}

			// _typeIndex and _index are built lazily on first FindAll/Find call.
		}
		finally
		{
			ArrayPool<byte>.Shared.Return( indexData );
		}
	}

	public void Dispose() => _stream.Dispose();
}
