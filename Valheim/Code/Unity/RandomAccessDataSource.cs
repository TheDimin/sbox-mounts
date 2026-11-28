namespace Sandbox.Mounting.Valheim.Unity;

/// <summary>
/// A seek-free source used by the Unity readers. Implementations must allow concurrent reads.
/// </summary>
internal interface IRandomAccessDataSource : IDisposable
{
	long Length { get; }

	void ReadExactly( long offset, Span<byte> destination );
}

/// <summary>
/// A file-backed random access source. A lock protects the stream position during concurrent reads.
/// </summary>
internal sealed class FileRandomAccessDataSource : IRandomAccessDataSource
{
	private readonly Stream _stream;
	private readonly object _lock = new();
	private bool _disposed;

	public long Length { get; }

	public FileRandomAccessDataSource( Stream stream )
	{
		_stream = stream;
		try
		{
			Length = stream.Length;
		}
		catch
		{
			stream.Dispose();
			throw;
		}
	}

	public void ReadExactly( long offset, Span<byte> destination )
	{
		lock ( _lock )
		{
			ObjectDisposedException.ThrowIf( _disposed, this );
			ValidateRange( offset, destination.Length, Length );
			_stream.Position = offset;
			_stream.ReadExactly( destination );
		}
	}

	public void Dispose()
	{
		lock ( _lock )
		{
			if ( _disposed ) return;
			_disposed = true;
			_stream.Dispose();
		}
	}

	internal static void ValidateRange( long offset, long length, long sourceLength )
	{
		if ( offset < 0 || length < 0 || offset > sourceLength || length > sourceLength - offset )
			throw new InvalidDataException( $"Range [{offset}, {offset + length}) is outside a {sourceLength}-byte source." );
	}
}

/// <summary>
/// A position-independent view over a range in UnityFS logical data. Disposing the view does not
/// dispose its bundle; the mount owns bundle lifetime.
/// </summary>
internal sealed class UnityFsRandomAccessDataSource : IRandomAccessDataSource
{
	private readonly UnityFsBundle _bundle;
	private readonly long _offset;
	private bool _disposed;

	public long Length { get; }

	internal UnityFsRandomAccessDataSource( UnityFsBundle bundle, long offset, long length )
	{
		_bundle = bundle;
		_offset = offset;
		Length = length;
	}

	public void ReadExactly( long offset, Span<byte> destination )
	{
		ObjectDisposedException.ThrowIf( _disposed, this );
		FileRandomAccessDataSource.ValidateRange( offset, destination.Length, Length );
		_bundle.ReadData( checked(_offset + offset), destination );
	}

	public void Dispose()
	{
		_disposed = true;
	}
}
