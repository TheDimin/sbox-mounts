using Sandbox.Mounting.Valheim;
using System.Diagnostics;
using System.Threading;

namespace Sandbox.Mounting.Valheim.Unity;

internal readonly record struct UnityBlockCacheKey( string BundleId, int BlockIndex );

/// <summary>
/// Thread-safe least-recently-used cache for decompressed UnityFS blocks. Concurrent callers for
/// the same key share one decompression operation.
/// </summary>
internal sealed class UnityBlockCache
{
	public const long DefaultCapacity = 64L * 1024L * 1024L;

	private sealed class Entry
	{
		public required Lazy<byte[]> Value { get; init; }
		public required int Size { get; init; }
		public required LinkedListNode<UnityBlockCacheKey> Node { get; init; }
	}

	private readonly object _gate = new();
	private readonly Dictionary<UnityBlockCacheKey, Entry> _entries = [];
	private readonly LinkedList<UnityBlockCacheKey> _lru = [];
	private readonly HashSet<UnityBlockCacheKey> _reportedDiagnosticHits = [];
	private long _size;

	public long Capacity { get; }
	public long Size { get { lock ( _gate ) return _size; } }
	public int Count { get { lock ( _gate ) return _entries.Count; } }

	public UnityBlockCache( long capacity = DefaultCapacity )
	{
		if ( capacity <= 0 )
			throw new ArgumentOutOfRangeException( nameof(capacity) );

		Capacity = capacity;
	}

	public ReadOnlyMemory<byte> GetOrAdd( UnityBlockCacheKey key, int uncompressedSize, Func<byte[]> factory )
	{
		ArgumentNullException.ThrowIfNull( factory );
		if ( uncompressedSize < 0 )
			throw new ArgumentOutOfRangeException( nameof(uncompressedSize) );
		if ( uncompressedSize > Capacity )
		{
			byte[] uncached = factory();
			if ( uncached.Length != uncompressedSize )
				throw new InvalidDataException( $"Block {key} produced {uncached.Length} bytes; expected {uncompressedSize}." );
			return uncached;
		}

		Entry entry;
		bool cacheHit;
		bool reportDiagnostic;
		lock ( _gate )
		{
			if ( _entries.TryGetValue( key, out entry! ) )
			{
				cacheHit = true;
				reportDiagnostic = _reportedDiagnosticHits.Add( key );
				Touch( entry );
			}
			else
			{
				cacheHit = false;
				reportDiagnostic = true;
				_reportedDiagnosticHits.Remove( key );
				LinkedListNode<UnityBlockCacheKey> node = _lru.AddFirst( key );
				entry = new Entry
				{
					Value = new Lazy<byte[]>( factory ),
					Size = uncompressedSize,
					Node = node
				};
				_entries.Add( key, entry );
				_size = checked(_size + uncompressedSize);
				EvictOverCapacity( key );
			}
		}

		try
		{
			Stopwatch watch = ValheimDiagnostics.Enabled ? Stopwatch.StartNew() : null;
			byte[] data = entry.Value.Value;
			watch?.Stop();
			if ( reportDiagnostic || watch?.Elapsed.TotalMilliseconds >= 5 )
			{
				ValheimDiagnostics.Trace( "block-cache",
					$"bundle='{key.BundleId}', block={key.BlockIndex}, hit={cacheHit}, bytes={uncompressedSize}, wait_ms={(watch?.Elapsed.TotalMilliseconds ?? 0):F2}, cached_bytes={Size}" );
			}
			if ( data.Length != uncompressedSize )
				throw new InvalidDataException( $"Block {key} produced {data.Length} bytes; expected {uncompressedSize}." );

			return data;
		}
		catch
		{
			lock ( _gate )
			{
				if ( _entries.TryGetValue( key, out Entry current ) && ReferenceEquals( current, entry ) )
					Remove( key, entry );
			}

			throw;
		}
	}

	public void Clear()
	{
		lock ( _gate )
		{
			_entries.Clear();
			_lru.Clear();
			_reportedDiagnosticHits.Clear();
			_size = 0;
		}
	}

	private void Touch( Entry entry )
	{
		_lru.Remove( entry.Node );
		_lru.AddFirst( entry.Node );
	}

	private void EvictOverCapacity( UnityBlockCacheKey protectedKey )
	{
		while ( _size > Capacity && _lru.Last is { } node )
		{
			UnityBlockCacheKey key = node.Value;
			if ( key == protectedKey )
			{
				if ( node.Previous is null ) break;

				node = node.Previous;
				key = node.Value;
			}

			Remove( key, _entries[key] );
		}
	}

	private void Remove( UnityBlockCacheKey key, Entry entry )
	{
		_entries.Remove( key );
		_lru.Remove( entry.Node );
		_reportedDiagnosticHits.Remove( key );
		_size -= entry.Size;
	}
}
