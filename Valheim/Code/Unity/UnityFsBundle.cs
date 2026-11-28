using System.Buffers.Binary;
using System.Text;

namespace Sandbox.Mounting.Unity;

[Flags]
internal enum UnityFsArchiveFlags : uint
{
	CompressionMask = 0x3F,
	BlocksAndDirectoryInfoCombined = 0x40,
	BlocksInfoAtEnd = 0x80,
	OldWebPluginCompatibility = 0x100,
	BlockInfoNeedPaddingAtStart = 0x200
}

internal enum UnityCompressionType : ushort
{
	None = 0,
	Lzma = 1,
	Lz4 = 2,
	Lz4Hc = 3,
	Lzham = 4
}

[Flags]
internal enum UnityFsDirectoryFlags : uint
{
	None = 0,
	Directory = 1,
	Deleted = 2,
	SerializedFile = 4
}

internal readonly record struct UnityFsDirectoryEntry( string Path, long Offset, long Size, UnityFsDirectoryFlags Flags );

/// <summary>
/// Parsed UnityFS v6–v8 archive. Directory entries are exposed as seekable views over the logical
/// concatenation of decompressed blocks; opening an entry does not decompress any block.
/// </summary>
internal sealed class UnityFsBundle : IDisposable
{
	private const int MaxHeaderStringBytes = 4 * 1024;
	private const int MaxDirectoryPathBytes = 64 * 1024;
	private const int MaxBlockCount = 1_000_000;
	private const int MaxDirectoryEntryCount = 1_000_000;
	private const int MaxMetadataBytes = 256 * 1024 * 1024;
	private const int MaxBlockBytes = 256 * 1024 * 1024;

	private readonly record struct Block(
		long VirtualOffset,
		long PhysicalOffset,
		long UncompressedSize,
		long CompressedSize,
		ushort Flags );

	private readonly IRandomAccessDataSource _source;
	private readonly UnityBlockCache _cache;
	private readonly bool _ownsCache;
	private readonly string _cacheId;
	private readonly Block[] _blocks;
	private readonly Dictionary<string, UnityFsDirectoryEntry> _entriesByPath;
	private bool _disposed;

	public string Path { get; }
	public uint FormatVersion { get; }
	public string UnityVersion { get; }
	public string UnityRevision { get; }
	public long DeclaredSize { get; }
	public UnityFsArchiveFlags Flags { get; }
	public long UncompressedDataSize { get; }
	public IReadOnlyList<UnityFsDirectoryEntry> Entries { get; }
	public IReadOnlyList<UnityFsDirectoryEntry> SerializedFileEntries { get; }

	private UnityFsBundle(
		string path,
		IRandomAccessDataSource source,
		UnityBlockCache cache,
		bool ownsCache,
		Header header,
		Block[] blocks,
		UnityFsDirectoryEntry[] entries,
		long uncompressedDataSize )
	{
		Path = path;
		_source = source;
		_cache = cache;
		_ownsCache = ownsCache;
		_cacheId = path;
		FormatVersion = header.FormatVersion;
		UnityVersion = header.UnityVersion;
		UnityRevision = header.UnityRevision;
		DeclaredSize = header.BundleSize;
		Flags = header.Flags;
		_blocks = blocks;
		Entries = entries;
		SerializedFileEntries = entries.Where( static x => x.Flags.HasFlag( UnityFsDirectoryFlags.SerializedFile ) ).ToArray();
		UncompressedDataSize = uncompressedDataSize;

		_entriesByPath = new Dictionary<string, UnityFsDirectoryEntry>( entries.Length, StringComparer.Ordinal );
		foreach ( UnityFsDirectoryEntry entry in entries )
		{
			if ( !_entriesByPath.TryAdd( entry.Path, entry ) )
				throw new InvalidDataException( $"UnityFS archive contains duplicate entry '{entry.Path}'." );
		}
	}

	public static UnityFsBundle Open( BaseFileSystem files, string path, UnityBlockCache cache = null ) =>
		Open( files.OpenRead( path ), path, cache );

	public static UnityFsBundle Open( Stream stream, string path, UnityBlockCache cache = null )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( path );

		FileRandomAccessDataSource source = new( stream );
		bool ownsCache = cache is null;
		cache ??= new UnityBlockCache();

		try
		{
			SourceCursor cursor = new( source );
			Header header = ReadHeader( ref cursor );
			ValidateHeader( header, source.Length );

			long metadataOffset = header.Flags.HasFlag( UnityFsArchiveFlags.BlocksInfoAtEnd )
				? checked(header.BundleSize - header.CompressedMetadataSize)
				: header.HeaderEnd;

			byte[] compressedMetadata = ReadBytes( source, metadataOffset, header.CompressedMetadataSize, MaxMetadataBytes, "compressed metadata" );
			byte[] metadata = Decompress(
				compressedMetadata,
				header.UncompressedMetadataSize,
				(UnityCompressionType)((uint)header.Flags & (uint)UnityFsArchiveFlags.CompressionMask),
				"block metadata" );

			long dataOffset = header.Flags.HasFlag( UnityFsArchiveFlags.BlocksInfoAtEnd )
				? header.HeaderEnd
				: checked(metadataOffset + header.CompressedMetadataSize);
			if ( header.Flags.HasFlag( UnityFsArchiveFlags.BlockInfoNeedPaddingAtStart ) )
				dataOffset = Align( dataOffset, 16 );

			Metadata parsed = ParseMetadata( metadata, dataOffset, header.BundleSize );

			long dataEnd = checked(dataOffset + parsed.CompressedDataSize);
			long maximumDataEnd = header.Flags.HasFlag( UnityFsArchiveFlags.BlocksInfoAtEnd )
				? metadataOffset
				: header.BundleSize;
			if ( dataEnd > maximumDataEnd )
				throw new InvalidDataException( "UnityFS compressed blocks overlap metadata or exceed the declared bundle size." );

			return new UnityFsBundle(
				path,
				source,
				cache,
				ownsCache,
				header,
				parsed.Blocks,
				parsed.Entries,
				parsed.UncompressedDataSize );
		}
		catch
		{
			source.Dispose();
			if ( ownsCache )
				cache.Clear();
			throw;
		}
	}

	public bool TryGetEntry( string path, out UnityFsDirectoryEntry entry )
	{
		ObjectDisposedException.ThrowIf( _disposed, this );
		ArgumentNullException.ThrowIfNull( path );
		return _entriesByPath.TryGetValue( path, out entry );
	}

	public Stream OpenEntry( string path )
	{
		if ( !TryGetEntry( path, out UnityFsDirectoryEntry entry ) )
			throw new FileNotFoundException( $"UnityFS entry '{path}' was not found in '{Path}'.", path );

		return OpenEntry( entry );
	}

	public Stream OpenEntry( UnityFsDirectoryEntry entry )
	{
		ObjectDisposedException.ThrowIf( _disposed, this );
		ValidateVirtualRange( entry.Offset, entry.Size );
		return new UnityFsEntryStream( this, entry.Offset, entry.Size );
	}

	public IRandomAccessDataSource OpenEntrySource( string path )
	{
		if ( !TryGetEntry( path, out UnityFsDirectoryEntry entry ) )
			throw new FileNotFoundException( $"UnityFS entry '{path}' was not found in '{Path}'.", path );

		return OpenEntrySource( entry );
	}

	public IRandomAccessDataSource OpenEntrySource( UnityFsDirectoryEntry entry )
	{
		ObjectDisposedException.ThrowIf( _disposed, this );
		ValidateVirtualRange( entry.Offset, entry.Size );
		return new UnityFsRandomAccessDataSource( this, entry.Offset, entry.Size );
	}

	internal Stream OpenDataStream( long offset, long size )
	{
		ObjectDisposedException.ThrowIf( _disposed, this );
		ValidateVirtualRange( offset, size );
		return new UnityFsEntryStream( this, offset, size );
	}

	internal void ReadData( long offset, Span<byte> destination )
	{
		ObjectDisposedException.ThrowIf( _disposed, this );
		ValidateVirtualRange( offset, destination.Length );

		int destinationOffset = 0;
		while ( destinationOffset < destination.Length )
		{
			int blockIndex = FindBlock( offset );
			Block block = _blocks[blockIndex];
			long offsetInBlock = offset - block.VirtualOffset;
			int bytesToCopy = (int)Math.Min( destination.Length - destinationOffset, block.UncompressedSize - offsetInBlock );
			Span<byte> target = destination.Slice( destinationOffset, bytesToCopy );
			if ( block.UncompressedSize > Math.Min( _cache.Capacity, MaxBlockBytes ) &&
				(block.Flags & (ushort)UnityFsArchiveFlags.CompressionMask) == (ushort)UnityCompressionType.None )
			{
				_source.ReadExactly( checked(block.PhysicalOffset + offsetInBlock), target );
			}
			else
			{
				GetBlock( blockIndex ).Span.Slice( (int)offsetInBlock, bytesToCopy ).CopyTo( target );
			}
			offset += bytesToCopy;
			destinationOffset += bytesToCopy;
		}
	}

	public void Dispose()
	{
		if ( _disposed )
			return;

		_disposed = true;
		_source.Dispose();
		if ( _ownsCache )
			_cache.Clear();
	}

	private ReadOnlyMemory<byte> GetBlock( int index )
	{
		Block block = _blocks[index];
		return _cache.GetOrAdd(
			new UnityBlockCacheKey( _cacheId, index ),
			checked((int)block.UncompressedSize),
			() =>
			{
				UnityCompressionType compression = (UnityCompressionType)(block.Flags & (ushort)UnityFsArchiveFlags.CompressionMask);
				byte[] compressed = ReadBytes( _source, block.PhysicalOffset, checked((int)block.CompressedSize), MaxBlockBytes, $"block {index}" );
				byte[] decompressed = Decompress( compressed, checked((int)block.UncompressedSize), compression, $"block {index}" );
				return decompressed;
			} );
	}

	private int FindBlock( long offset )
	{
		int low = 0;
		int high = _blocks.Length - 1;
		while ( low <= high )
		{
			int middle = low + ((high - low) >> 1);
			Block block = _blocks[middle];
			if ( offset < block.VirtualOffset )
			{
				high = middle - 1;
			}
			else if ( offset >= block.VirtualOffset + block.UncompressedSize )
			{
				low = middle + 1;
			}
			else
			{
				return middle;
			}
		}

		throw new InvalidDataException( $"Logical UnityFS offset {offset} is not covered by a data block." );
	}

	private void ValidateVirtualRange( long offset, long size )
	{
		FileRandomAccessDataSource.ValidateRange( offset, size, UncompressedDataSize );
	}

	private static Header ReadHeader( ref SourceCursor cursor )
	{
		string signature = cursor.ReadNullTerminatedString( MaxHeaderStringBytes );
		if ( signature != "UnityFS" )
			throw new InvalidDataException( $"Unsupported Unity bundle signature '{signature}'." );

		uint formatVersion = cursor.ReadUInt32BigEndian();
		string unityVersion = cursor.ReadNullTerminatedString( MaxHeaderStringBytes );
		string unityRevision = cursor.ReadNullTerminatedString( MaxHeaderStringBytes );
		long bundleSize = cursor.ReadInt64BigEndian();
		int compressedMetadataSize = ReadBoundedUInt32( cursor.ReadUInt32BigEndian(), MaxMetadataBytes, "compressed metadata size" );
		int uncompressedMetadataSize = ReadBoundedUInt32( cursor.ReadUInt32BigEndian(), MaxMetadataBytes, "uncompressed metadata size" );
		UnityFsArchiveFlags flags = (UnityFsArchiveFlags)cursor.ReadUInt32BigEndian();

		if ( formatVersion >= 7 )
			cursor.Offset = Align( cursor.Offset, 16 );

		return new Header(
			formatVersion,
			unityVersion,
			unityRevision,
			bundleSize,
			compressedMetadataSize,
			uncompressedMetadataSize,
			flags,
			cursor.Offset );
	}

	private static void ValidateHeader( Header header, long physicalSize )
	{
		if ( header.FormatVersion is < 6 or > 8 )
			throw new NotSupportedException( $"UnityFS format {header.FormatVersion} is unsupported; expected version 6, 7, or 8." );
		if ( header.BundleSize <= 0 || header.BundleSize > physicalSize )
			throw new InvalidDataException( $"UnityFS declares size {header.BundleSize}, but the source contains {physicalSize} bytes." );
		if ( header.HeaderEnd > header.BundleSize )
			throw new InvalidDataException( "UnityFS header exceeds the declared bundle size." );
		if ( !header.Flags.HasFlag( UnityFsArchiveFlags.BlocksAndDirectoryInfoCombined ) )
			throw new NotSupportedException( "UnityFS archives with separate block and directory metadata are unsupported." );
		if ( header.CompressedMetadataSize == 0 || header.UncompressedMetadataSize == 0 )
			throw new InvalidDataException( "UnityFS metadata sizes must be positive." );

		uint knownFlags = (uint)UnityFsArchiveFlags.CompressionMask
			| (uint)UnityFsArchiveFlags.BlocksAndDirectoryInfoCombined
			| (uint)UnityFsArchiveFlags.BlocksInfoAtEnd
			| (uint)UnityFsArchiveFlags.OldWebPluginCompatibility
			| (uint)UnityFsArchiveFlags.BlockInfoNeedPaddingAtStart;
		if ( ((uint)header.Flags & ~knownFlags) != 0 )
			throw new NotSupportedException( $"UnityFS archive flags 0x{(uint)header.Flags:X} contain unknown bits." );
	}

	private static Metadata ParseMetadata( ReadOnlySpan<byte> metadata, long dataOffset, long bundleSize )
	{
		SpanCursor cursor = new( metadata );
		cursor.Skip( 16 ); // Uncompressed data hash.

		int blockCount = cursor.ReadInt32BigEndian();
		ValidateCount( blockCount, MaxBlockCount, "block" );
		Block[] blocks = new Block[blockCount];
		long virtualOffset = 0;
		long physicalOffset = dataOffset;

		for ( int i = 0; i < blocks.Length; ++i )
		{
			long uncompressedSize = cursor.ReadUInt32BigEndian();
			long compressedSize = cursor.ReadUInt32BigEndian();
			ushort flags = cursor.ReadUInt16BigEndian();
			if ( uncompressedSize == 0 || compressedSize == 0 )
				throw new InvalidDataException( $"UnityFS block {i} has an empty compressed or uncompressed size." );

			UnityCompressionType compression = (UnityCompressionType)(flags & (ushort)UnityFsArchiveFlags.CompressionMask);
			if ( compression is not UnityCompressionType.None and not UnityCompressionType.Lzma and not UnityCompressionType.Lz4 and not UnityCompressionType.Lz4Hc )
				throw new NotSupportedException( $"UnityFS block {i} uses unsupported compression mode {(ushort)compression}." );
			if ( compression != UnityCompressionType.None && (uncompressedSize > MaxBlockBytes || compressedSize > MaxBlockBytes) )
				throw new NotSupportedException( $"UnityFS compressed block {i} ({compressedSize} to {uncompressedSize} bytes, {compression}) exceeds the {MaxBlockBytes}-byte limit." );
			if ( compression == UnityCompressionType.None && compressedSize != uncompressedSize )
				throw new InvalidDataException( $"Uncompressed UnityFS block {i} has mismatched sizes." );

			blocks[i] = new Block( virtualOffset, physicalOffset, uncompressedSize, compressedSize, flags );
			virtualOffset = checked(virtualOffset + uncompressedSize);
			physicalOffset = checked(physicalOffset + compressedSize);
			if ( physicalOffset > bundleSize )
				throw new InvalidDataException( "UnityFS block data exceeds the declared bundle size." );
		}

		int entryCount = cursor.ReadInt32BigEndian();
		ValidateCount( entryCount, MaxDirectoryEntryCount, "directory entry" );
		UnityFsDirectoryEntry[] entries = new UnityFsDirectoryEntry[entryCount];
		for ( int i = 0; i < entries.Length; ++i )
		{
			long offset = cursor.ReadInt64BigEndian();
			long size = cursor.ReadInt64BigEndian();
			UnityFsDirectoryFlags flags = (UnityFsDirectoryFlags)cursor.ReadUInt32BigEndian();
			string path = cursor.ReadNullTerminatedString( MaxDirectoryPathBytes );
			if ( string.IsNullOrWhiteSpace( path ) )
				throw new InvalidDataException( $"UnityFS directory entry {i} has an empty path." );
			FileRandomAccessDataSource.ValidateRange( offset, size, virtualOffset );
			entries[i] = new UnityFsDirectoryEntry( path, offset, size, flags );
		}

		if ( !cursor.RemainingIsZeroPadding() )
			throw new InvalidDataException( $"UnityFS block metadata has {cursor.Remaining} unexpected trailing bytes." );

		return new Metadata( blocks, entries, virtualOffset, physicalOffset - dataOffset );
	}

	private static byte[] Decompress( byte[] compressed, int uncompressedSize, UnityCompressionType compression, string description )
	{
		return compression switch
		{
			UnityCompressionType.None when compressed.Length == uncompressedSize => compressed,
			UnityCompressionType.None => throw new InvalidDataException( $"Uncompressed UnityFS {description} has mismatched sizes." ),
			UnityCompressionType.Lzma when compressed.Length >= 5 => LzmaDecoder.Decode( compressed, 5, uncompressedSize, compressed.AsSpan( 0, 5 ) ),
			UnityCompressionType.Lzma => throw new InvalidDataException( $"Truncated UnityFS LZMA properties in {description}." ),
			UnityCompressionType.Lz4 or UnityCompressionType.Lz4Hc => Lz4BlockDecoder.Decode( compressed, uncompressedSize ),
			_ => throw new NotSupportedException( $"UnityFS {description} uses unsupported compression mode {(ushort)compression}." )
		};
	}

	private static byte[] ReadBytes( IRandomAccessDataSource source, long offset, int count, int maximum, string description )
	{
		if ( count < 0 || count > maximum )
			throw new InvalidDataException( $"UnityFS {description} size {count} exceeds the {maximum}-byte limit." );

		byte[] result = new byte[count];
		source.ReadExactly( offset, result );
		return result;
	}

	private static int ReadBoundedUInt32( uint value, int maximum, string description )
	{
		if ( value > maximum )
			throw new InvalidDataException( $"UnityFS {description} {value} exceeds the {maximum}-byte limit." );
		return (int)value;
	}

	private static void ValidateCount( int value, int maximum, string description )
	{
		if ( value < 0 || value > maximum )
			throw new InvalidDataException( $"Invalid UnityFS {description} count {value}." );
	}

	private static long Align( long value, int alignment )
	{
		long mask = alignment - 1L;
		return checked((value + mask) & ~mask);
	}

	private readonly record struct Header(
		uint FormatVersion,
		string UnityVersion,
		string UnityRevision,
		long BundleSize,
		int CompressedMetadataSize,
		int UncompressedMetadataSize,
		UnityFsArchiveFlags Flags,
		long HeaderEnd );

	private readonly record struct Metadata(
		Block[] Blocks,
		UnityFsDirectoryEntry[] Entries,
		long UncompressedDataSize,
		long CompressedDataSize );

	private ref struct SpanCursor
	{
		private readonly ReadOnlySpan<byte> _data;
		private int _offset;

		public readonly int Remaining => _data.Length - _offset;

		public SpanCursor( ReadOnlySpan<byte> data )
		{
			_data = data;
			_offset = 0;
		}

		public void Skip( int count )
		{
			Require( count );
			_offset += count;
		}

		public ushort ReadUInt16BigEndian()
		{
			Require( sizeof(ushort) );
			ushort value = BinaryPrimitives.ReadUInt16BigEndian( _data[_offset..] );
			_offset += sizeof(ushort);
			return value;
		}

		public int ReadInt32BigEndian()
		{
			Require( sizeof(int) );
			int value = BinaryPrimitives.ReadInt32BigEndian( _data[_offset..] );
			_offset += sizeof(int);
			return value;
		}

		public uint ReadUInt32BigEndian()
		{
			Require( sizeof(uint) );
			uint value = BinaryPrimitives.ReadUInt32BigEndian( _data[_offset..] );
			_offset += sizeof(uint);
			return value;
		}

		public long ReadInt64BigEndian()
		{
			Require( sizeof(long) );
			long value = BinaryPrimitives.ReadInt64BigEndian( _data[_offset..] );
			_offset += sizeof(long);
			return value;
		}

		public string ReadNullTerminatedString( int maximumBytes )
		{
			int available = Math.Min( Remaining, maximumBytes + 1 );
			int length = _data.Slice( _offset, available ).IndexOf( (byte)0 );
			if ( length < 0 || length > maximumBytes )
				throw new InvalidDataException( $"UnityFS string exceeds {maximumBytes} bytes or is not terminated." );

			string value = Encoding.UTF8.GetString( _data.Slice( _offset, length ) );
			_offset += length + 1;
			return value;
		}

		public readonly bool RemainingIsZeroPadding()
		{
			foreach ( byte value in _data[_offset..] )
			{
				if ( value != 0 )
					return false;
			}

			return true;
		}

		private readonly void Require( int count )
		{
			if ( count < 0 || count > Remaining )
				throw new InvalidDataException( "Truncated UnityFS metadata." );
		}
	}

	private struct SourceCursor
	{
		private readonly IRandomAccessDataSource _source;

		public long Offset { readonly get; set; }

		public SourceCursor( IRandomAccessDataSource source )
		{
			_source = source;
			Offset = 0;
		}

		public uint ReadUInt32BigEndian()
		{
			Span<byte> bytes = stackalloc byte[sizeof(uint)];
			_source.ReadExactly( Offset, bytes );
			Offset += bytes.Length;
			return BinaryPrimitives.ReadUInt32BigEndian( bytes );
		}

		public long ReadInt64BigEndian()
		{
			Span<byte> bytes = stackalloc byte[sizeof(long)];
			_source.ReadExactly( Offset, bytes );
			Offset += bytes.Length;
			return BinaryPrimitives.ReadInt64BigEndian( bytes );
		}

		public string ReadNullTerminatedString( int maximumBytes )
		{
			int available = (int)Math.Min( maximumBytes + 1L, _source.Length - Offset );
			if ( available <= 0 )
				throw new InvalidDataException( "Truncated UnityFS header string." );

			byte[] bytes = new byte[available];
			_source.ReadExactly( Offset, bytes );
			int length = bytes.AsSpan().IndexOf( (byte)0 );
			if ( length < 0 || length > maximumBytes )
				throw new InvalidDataException( $"UnityFS header string exceeds {maximumBytes} bytes or is not terminated." );

			Offset += length + 1;
			return Encoding.UTF8.GetString( bytes, 0, length );
		}
	}
}

internal sealed class UnityFsEntryStream : Stream
{
	private readonly UnityFsBundle _bundle;
	private readonly long _offset;
	private readonly long _length;
	private long _position;
	private bool _disposed;

	public override bool CanRead => !_disposed;
	public override bool CanSeek => !_disposed;
	public override bool CanWrite => false;
	public override long Length { get { ObjectDisposedException.ThrowIf( _disposed, this ); return _length; } }
	public override long Position
	{
		get { ObjectDisposedException.ThrowIf( _disposed, this ); return _position; }
		set { Seek( value, SeekOrigin.Begin ); }
	}

	internal UnityFsEntryStream( UnityFsBundle bundle, long offset, long length )
	{
		_bundle = bundle;
		_offset = offset;
		_length = length;
	}

	public override int Read( byte[] buffer, int offset, int count )
	{
		ArgumentNullException.ThrowIfNull( buffer );
		return Read( buffer.AsSpan( offset, count ) );
	}

	public override int Read( Span<byte> buffer )
	{
		ObjectDisposedException.ThrowIf( _disposed, this );
		int count = (int)Math.Min( buffer.Length, _length - Math.Min( _position, _length ) );
		if ( count <= 0 )
			return 0;

		_bundle.ReadData( checked(_offset + _position), buffer[..count] );
		_position += count;
		return count;
	}

	public override long Seek( long offset, SeekOrigin origin )
	{
		ObjectDisposedException.ThrowIf( _disposed, this );
		long newPosition = origin switch
		{
			SeekOrigin.Begin => offset,
			SeekOrigin.Current => checked(_position + offset),
			SeekOrigin.End => checked(_length + offset),
			_ => throw new ArgumentOutOfRangeException( nameof(origin) )
		};

		if ( newPosition < 0 )
			throw new IOException( "Cannot seek before the beginning of a UnityFS entry." );

		_position = newPosition;
		return _position;
	}

	public override void Flush()
	{
		ObjectDisposedException.ThrowIf( _disposed, this );
	}

	public override void SetLength( long value ) => throw new NotSupportedException();
	public override void Write( byte[] buffer, int offset, int count ) => throw new NotSupportedException();

	protected override void Dispose( bool disposing )
	{
		_disposed = true;
		base.Dispose( disposing );
	}
}
