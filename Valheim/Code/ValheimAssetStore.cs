using Sandbox.Mounting.Valheim.Unity;
using Sandbox.Mounting.Valheim.Unity.Serialized;

namespace Sandbox.Mounting.Valheim;

internal readonly record struct ValheimAssetStoreDiagnostics(
	long StoreIdentity,
	long ReadOperationCount,
	long BundleOpenCount,
	long BundleReadCount,
	long LooseResourceReadCount,
	int ActiveReads,
	bool IsClosing,
	bool IsClosed,
	int CachedBundleCount,
	int CachedBlockCount,
	long CachedBlockBytes );

/// <summary>
/// Owns lazy bundle/file state for one mounted Valheim installation.
/// </summary>
internal sealed class ValheimAssetStore : IDisposable
{
	private const int MaximumResourceBytes = 512 * 1024 * 1024;
	private static long _nextIdentity;
	private readonly object _gate = new();
	private readonly BaseFileSystem _files;
	private readonly string _dataDirectory;
	private readonly string _bundlesDirectory;
	private readonly string _mountIdent;
	private readonly ValheimManifest _manifest;
	private readonly CancellationToken _lifetimeCancellation;
	private readonly TaskCompletionSource<bool> _whenClosed = new( TaskCreationOptions.RunContinuationsAsynchronously );
	private readonly UnityBlockCache _blockCache = new();
	private readonly Dictionary<string, BundleContext> _bundles = new( StringComparer.OrdinalIgnoreCase );
	private readonly Dictionary<string, SerializedContext> _serializedByEntry = new( StringComparer.OrdinalIgnoreCase );
	private readonly Dictionary<string, string> _bundleNameByEntry = new( StringComparer.OrdinalIgnoreCase );
	private readonly Dictionary<string, SerializedContext> _looseFiles = new( StringComparer.OrdinalIgnoreCase );
	private readonly Dictionary<string, ValheimAssetLocation> _locationsBySource = new( StringComparer.OrdinalIgnoreCase );
	private readonly Dictionary<string, List<ValheimAssetLocation>> _animationsByCharacterRoot = new( StringComparer.OrdinalIgnoreCase );
	private int _activeReads;
	private long _readOperationCount;
	private long _bundleOpenCount;
	private long _bundleReadCount;
	private long _looseResourceReadCount;
	private bool _closing;
	private bool _closed;
	private bool _allBundleEntriesIndexed;

	public long Identity { get; }
	public ValheimManifest Manifest => _manifest;
	public Task WhenClosed => _whenClosed.Task;

	public ValheimAssetStore( BaseFileSystem files, string dataDirectory, string softReferenceDirectory, ValheimManifest manifest, CancellationToken lifetimeCancellation = default, string mountIdent = "valheim" )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( dataDirectory );
		ArgumentException.ThrowIfNullOrWhiteSpace( softReferenceDirectory );
		ArgumentNullException.ThrowIfNull( manifest );

		_files = files;
		_dataDirectory = dataDirectory;
		_mountIdent = string.IsNullOrWhiteSpace( mountIdent ) ? "valheim" : mountIdent.Trim().ToLowerInvariant();
		string relativeBundles = manifest.BundlesDirectory.Replace( '/', Path.DirectorySeparatorChar );
		_bundlesDirectory = CombineLocal( softReferenceDirectory, relativeBundles );
		if ( _bundlesDirectory is null )
			throw new InvalidDataException( "The SoftRef bundle directory escapes the Valheim data directory." );
		Identity = Interlocked.Increment( ref _nextIdentity );
		_manifest = manifest;
		_lifetimeCancellation = lifetimeCancellation;
		foreach ( ValheimAssetLocation location in manifest.Assets )
			_locationsBySource.TryAdd( NormalizeAssetPath( location.SourcePath ), location );
		foreach ( ValheimAssetLocation animation in manifest.AnimationAssets )
		{
			string root = CharacterRoot( animation.SourcePath );
			if ( root is not null ) _animationsByCharacterRoot.GetOrCreate( root ).Add( animation );
		}
		foreach ( ValheimAssetLocation animationCarrier in manifest.Assets.Where( location => location.Kind == ValheimAssetKind.Model && ValheimManifestParser.IsAnimationCarrier( location.SourcePath ) ) )
		{
			string root = CharacterRoot( animationCarrier.SourcePath );
			if ( root is not null ) _animationsByCharacterRoot.GetOrCreate( root ).Add( animationCarrier );
		}
	}

	public ValheimAssetSet OpenAsset( ValheimAssetLocation location )
	{
		ArgumentNullException.ThrowIfNull( location );

		lock ( _gate )
		{
			ThrowIfClosing();
			_readOperationCount++;
			return OpenAssetWithRelatedObjects( location );
		}
	}

	/// <summary>
	/// Opens an asset and executes its complete managed decode while the store holds an active-read
	/// lease. Shutdown rejects new leases and waits to close backing files until the last callback exits.
	/// </summary>
	public T ReadAsset<T>( ValheimAssetLocation location, Func<ValheimAssetSet, T> decode, CancellationToken cancellationToken = default )
	{
		ArgumentNullException.ThrowIfNull( location );
		ArgumentNullException.ThrowIfNull( decode );
		ThrowIfCancellationRequested( cancellationToken );

		lock ( _gate )
		{
			ThrowIfClosing();
			ThrowIfCancellationRequested( cancellationToken );
			_activeReads++;
			_readOperationCount++;
		}

		try
		{
			ThrowIfCancellationRequested( cancellationToken );
			ValheimAssetSet asset;
			lock ( _gate )
			{
				// Dispose may mark the store as closing after this lease was acquired. The active
				// read is still entitled to finish, and CloseCore cannot run while it is active.
				asset = OpenAssetWithRelatedObjects( location );
			}
			ThrowIfCancellationRequested( cancellationToken );
			return decode( asset );
		}
		finally
		{
			ReleaseRead();
		}
	}

	public ValheimAssetStoreDiagnostics GetDiagnostics()
	{
		lock ( _gate )
		{
			return new ValheimAssetStoreDiagnostics(
				Identity,
				_readOperationCount,
				_bundleOpenCount,
				_bundleReadCount,
				_looseResourceReadCount,
				_activeReads,
				_closing,
				_closed,
				_bundles.Count,
				_blockCache.Count,
				_blockCache.Size );
		}
	}

	private ValheimAssetSet OpenAssetWithRelatedObjects( ValheimAssetLocation location )
	{
		ValheimAssetSet asset = OpenAssetCore( location );
		string characterRoot = location.Kind == ValheimAssetKind.Model ? CharacterRoot( location.SourcePath ) : null;
		if ( characterRoot is null || ValheimManifestParser.IsAnimationCarrier( location.SourcePath ) || !_animationsByCharacterRoot.TryGetValue( characterRoot, out List<ValheimAssetLocation> animations ) )
			return asset;

		var objects = asset.Objects.ToList();
		var seen = objects.Select( handle => (handle.File.Identity, handle.Info.PathId) ).ToHashSet();
		foreach ( ValheimAssetLocation animation in animations.Take( 256 ) )
		{
			try
			{
				ValheimAssetSet animationAsset = OpenAssetCore( animation );
				foreach ( ValheimObjectHandle related in animationAsset.Objects.Where( handle => handle.Info.ClassId is 74 or 90 ) )
					AddDistinct( objects, seen, related );
			}
			catch ( InvalidDataException ) { }
			catch ( NotSupportedException ) { }
			catch ( FileNotFoundException ) { }
		}
		return asset with { Objects = objects };
	}

	private ValheimAssetSet OpenAssetCore( ValheimAssetLocation location )
	{
			BundleContext bundle = OpenBundle( location.BundleName );
			IReadOnlyList<AssetBundleContainerEntry> entries = bundle.Container.Find( location.SourcePath );
			if ( entries.Count == 0 )
				throw new FileNotFoundException( $"'{location.SourcePath}' is not present in Valheim bundle '{location.BundleName}'." );

			var objects = new List<ValheimObjectHandle>();
			var seen = new HashSet<(string File, long Path)>();
			ValheimObjectHandle main = null;
			foreach ( AssetBundleContainerEntry entry in entries )
			{
				ValheimObjectHandle asset = Resolve( bundle.MainFile, entry.Asset );
				if ( asset is not null )
				{
					main ??= asset;
					AddDistinct( objects, seen, asset );
				}

				foreach ( PPtr preload in entry.PreloadObjects.Span )
				{
					try
					{
						ValheimObjectHandle handle = Resolve( bundle.MainFile, preload );
						if ( handle is not null ) AddDistinct( objects, seen, handle );
					}
					catch ( FileNotFoundException )
					{
						// Unity built-in/editor resource tables are optional for mounted visual assets.
					}
				}
			}

			if ( main is null )
				throw new InvalidDataException( $"Valheim container entry '{location.SourcePath}' has no resolvable main object." );
			return new ValheimAssetSet( location, main, objects );
	}

	public ValheimObjectHandle Resolve( ValheimObjectHandle owner, PPtr pointer )
	{
		ArgumentNullException.ThrowIfNull( owner );
		lock ( _gate ) return Resolve( owner.File, pointer );
	}

	public string FindMountedPath( ValheimObjectHandle handle, ValheimAssetKind expectedKind )
	{
		ArgumentNullException.ThrowIfNull( handle );
		lock ( _gate )
		{
			string sourcePath = handle.File.Bundle?.FindSourcePath( handle.Info.PathId );
			if ( sourcePath is null || !_locationsBySource.TryGetValue( NormalizeAssetPath( sourcePath ), out ValheimAssetLocation location ) )
				return null;
			if ( location.Kind != expectedKind ) return null;
		return ToMountedPath( location, _mountIdent );
		}
	}

	public byte[] ReadResource( ValheimObjectHandle owner, string sourcePath, ulong offset, ulong size )
	{
		ArgumentNullException.ThrowIfNull( owner );
		if ( size > MaximumResourceBytes || size > int.MaxValue )
			throw new InvalidDataException( $"Streamed resource is too large ({size} bytes)." );
		if ( offset > long.MaxValue ) throw new InvalidDataException( "Streamed resource offset exceeds Int64." );

		string entryName = Path.GetFileName( sourcePath.Replace( '\\', '/' ) );
		ValheimDiagnostics.Trace( "resource-read",
			$"request owner='{owner.File.Identity}', source='{sourcePath}', entry='{entryName}', offset={offset}, bytes={size}" );
		lock ( _gate )
		{
			if ( entryName.Length != 0 )
			{
				if ( owner.File.Bundle is not null )
				{
					ValheimDiagnostics.Trace( "resource-read", $"trying local bundle='{owner.File.Bundle.Name}', entry='{entryName}'" );
				}
				if ( owner.File.Bundle is not null && owner.File.Bundle.TryReadEntry( entryName, checked((long)offset), checked((int)size), out byte[] local ) )
				{
					ValheimDiagnostics.Trace( "resource-read", $"completed local bundle='{owner.File.Bundle.Name}', entry='{entryName}', bytes={local.Length}" );
					return local;
				}
				ValheimDiagnostics.Trace( "resource-read", $"trying dependencies owner_bundle='{owner.File.Bundle?.Name ?? "loose"}', entry='{entryName}'" );
				if ( TryFindBundleEntry( owner.File.Bundle?.Name, entryName, checked((long)offset), checked((int)size), out byte[] dependency ) )
				{
					ValheimDiagnostics.Trace( "resource-read", $"completed dependency entry='{entryName}', bytes={dependency.Length}" );
					return dependency;
				}
			}

			string looseName = entryName.Length == 0 ? Path.GetFileName( sourcePath ) : entryName;
			string loosePath = CombineLocal( _dataDirectory, looseName );
			if ( loosePath is null || !_files.FileExists( loosePath ) )
				throw new FileNotFoundException( $"Streamed Unity resource '{sourcePath}' was not found." );
			_looseResourceReadCount++;
			ValheimDiagnostics.Trace( "resource-read", $"trying loose path='{loosePath}'" );
			using Stream stream = _files.OpenRead( loosePath );
			byte[] result = ReadStreamSlice( stream, checked((long)offset), checked((int)size) );
			ValheimDiagnostics.Trace( "resource-read", $"completed loose path='{loosePath}', bytes={result.Length}" );
			return result;
		}
	}

	public static string ToMountedPath( ValheimAssetLocation location )
		=> ToMountedPath( location, "valheim" );

	public static string ToMountedPath( ValheimAssetLocation location, string mountIdent )
	{
		string extension = location.Kind switch
		{
			ValheimAssetKind.Model => ".vmdl",
			ValheimAssetKind.Texture => ".vtex",
			ValheimAssetKind.Material => ".vmat",
			ValheimAssetKind.Sound => ".vsnd",
			ValheimAssetKind.Effect => ".prefab",
			_ => string.Empty
		};
		return $"mount://{mountIdent}/{location.VirtualPath}{extension}";
	}

	public void Dispose()
	{
		lock ( _gate )
		{
			if ( _closing ) return;
			_closing = true;
			if ( _activeReads == 0 ) CloseCore();
		}
	}

	private BundleContext OpenBundle( string name )
	{
		if ( _bundles.TryGetValue( name, out BundleContext existing ) ) return existing;
		string path = CombineLocal( _bundlesDirectory, name.Replace( '/', Path.DirectorySeparatorChar ).Replace( '\\', Path.DirectorySeparatorChar ) );
		if ( path is null || !_files.FileExists( path ) )
			throw new FileNotFoundException( $"Valheim bundle '{name}' was not found.", path );

		UnityFsBundle openedBundle = UnityFsBundle.Open( _files, path, _blockCache );
		_bundleOpenCount++;
		var context = new BundleContext( this, name, openedBundle );
		_bundles.Add( name, context );
		foreach ( UnityFsDirectoryEntry entry in context.Bundle.Entries )
		{
			context.IndexEntry( entry );
			_bundleNameByEntry.TryAdd( Path.GetFileName( entry.Path ), name );
		}
		context.InitializeMainFile();
		return context;
	}

	private ValheimObjectHandle Resolve( SerializedContext owner, PPtr pointer )
	{
		if ( pointer.IsNull ) return null;
		SerializedContext target = owner;
		if ( !pointer.IsLocal )
		{
			if ( pointer.ExternalIndex < 0 || pointer.ExternalIndex >= owner.File.Metadata.Externals.Count )
				throw new InvalidDataException( $"PPtr file ID {pointer.FileId} is outside the external reference table." );
			target = ResolveExternal( owner, owner.File.Metadata.Externals[pointer.ExternalIndex] );
		}

		return target.File.TryGetObject( pointer.PathId, out SerializedObjectInfo info )
			? new ValheimObjectHandle( this, target, info )
			: null;
	}

	private SerializedContext ResolveExternal( SerializedContext owner, SerializedExternalReference reference )
	{
		string name = Path.GetFileName( reference.Path.Replace( '\\', '/' ) );
		if ( name.Length == 0 ) throw new FileNotFoundException( $"Unity external reference '{reference.Path}' has no filename." );
		if ( owner.Bundle is not null && owner.Bundle.TryOpenSerialized( name, out SerializedContext local ) ) return local;
		if ( _serializedByEntry.TryGetValue( name, out SerializedContext cached ) ) return cached;

		foreach ( string dependency in EnumerateDependencies( owner.Bundle?.Name ) )
		{
			BundleContext bundle = OpenBundle( dependency );
			if ( bundle.TryOpenSerialized( name, out SerializedContext resolved ) ) return resolved;
		}
		EnsureAllBundleEntriesIndexed();
		if ( _bundleNameByEntry.TryGetValue( name, out string indexedBundle ) )
		{
			BundleContext bundle = OpenBundle( indexedBundle );
			if ( bundle.TryOpenSerialized( name, out SerializedContext resolved ) ) return resolved;
		}

		string loosePath = CombineLocal( _dataDirectory, name );
		if ( loosePath is not null && _files.FileExists( loosePath ) )
		{
			if ( _looseFiles.TryGetValue( loosePath, out SerializedContext loose ) ) return loose;
			loose = new SerializedContext( null, name, SerializedFile.Open( _files.OpenRead( loosePath ) ) );
			_looseFiles.Add( loosePath, loose );
			_serializedByEntry.TryAdd( name, loose );
			return loose;
		}

		throw new FileNotFoundException( $"Could not resolve Unity external file '{reference.Path}'." );
	}

	private IEnumerable<string> EnumerateDependencies( string root )
	{
		if ( root is null ) yield break;
		var queued = new Queue<string>();
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase ) { root };
		if ( _manifest.Dependencies.TryGetValue( root, out IReadOnlyList<string> direct ) )
			foreach ( string dependency in direct ) queued.Enqueue( dependency );

		while ( queued.Count != 0 )
		{
			string current = queued.Dequeue();
			if ( !seen.Add( current ) ) continue;
			yield return current;
			if ( _manifest.Dependencies.TryGetValue( current, out IReadOnlyList<string> children ) )
				foreach ( string child in children ) queued.Enqueue( child );
		}
	}

	private bool TryFindBundleEntry( string ownerBundle, string entryName, long offset, int size, out byte[] data )
	{
		foreach ( string dependency in EnumerateDependencies( ownerBundle ) )
		{
			BundleContext bundle = OpenBundle( dependency );
			if ( bundle.TryReadEntry( entryName, offset, size, out data ) ) return true;
		}
		EnsureAllBundleEntriesIndexed();
		if ( _bundleNameByEntry.TryGetValue( entryName, out string indexedBundle ) && OpenBundle( indexedBundle ).TryReadEntry( entryName, offset, size, out data ) )
			return true;
		data = null;
		return false;
	}

	private void EnsureAllBundleEntriesIndexed()
	{
		if ( _allBundleEntriesIndexed ) return;
		var bundleNames = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( string name in _manifest.Dependencies.Keys ) bundleNames.Add( name );
		foreach ( IReadOnlyList<string> dependencies in _manifest.Dependencies.Values ) foreach ( string name in dependencies ) bundleNames.Add( name );
		foreach ( ValheimAssetLocation location in _manifest.Assets ) bundleNames.Add( location.BundleName );
		foreach ( ValheimAssetLocation location in _manifest.AnimationAssets ) bundleNames.Add( location.BundleName );

		foreach ( string name in bundleNames )
		{
			if ( _bundles.TryGetValue( name, out BundleContext loaded ) )
			{
				foreach ( UnityFsDirectoryEntry entry in loaded.Bundle.Entries ) _bundleNameByEntry.TryAdd( Path.GetFileName( entry.Path ), name );
				continue;
			}
			string path = CombineLocal( _bundlesDirectory, name.Replace( '/', Path.DirectorySeparatorChar ).Replace( '\\', Path.DirectorySeparatorChar ) );
			if ( path is null || !_files.FileExists( path ) ) continue;
			using UnityFsBundle bundle = UnityFsBundle.Open( _files, path, _blockCache );
			_bundleOpenCount++;
			foreach ( UnityFsDirectoryEntry entry in bundle.Entries ) _bundleNameByEntry.TryAdd( Path.GetFileName( entry.Path ), name );
		}
		_allBundleEntriesIndexed = true;
	}

	private static byte[] ReadStreamSlice( Stream stream, long offset, int size )
	{
		if ( offset < 0 || offset > stream.Length || size < 0 || size > stream.Length - offset )
			throw new InvalidDataException( $"Resource slice [{offset}, {offset + size}) is outside a {stream.Length}-byte stream." );
		stream.Position = offset;
		byte[] result = new byte[size];
		stream.ReadExactly( result );
		return result;
	}

	private static void AddDistinct( List<ValheimObjectHandle> output, HashSet<(string File, long Path)> seen, ValheimObjectHandle handle )
	{
		if ( seen.Add( (handle.File.Identity, handle.Info.PathId) ) ) output.Add( handle );
	}

	private static string CombineLocal( string root, string relative )
	{
		string path = relative.Replace( '\\', '/' );
		if ( path.StartsWith( '/' ) || path.Contains( ':' ) ||
			path.Split( '/' ).Any( segment => segment == ".." ) )
			return null;

		string normalized = string.Join( "/", path.Split( '/', StringSplitOptions.RemoveEmptyEntries ).Where( segment => segment != "." ) );
		return normalized.Length == 0 ? root : $"{root}/{normalized}";
	}

	private static string NormalizeAssetPath( string path ) => path.Replace( '\\', '/' ).TrimStart( '/' );

	private static string CharacterRoot( string sourcePath )
	{
		string[] segments = NormalizeAssetPath( sourcePath ).Split( '/', StringSplitOptions.RemoveEmptyEntries );
		return segments.Length >= 3 && segments[0].Equals( "Assets", StringComparison.OrdinalIgnoreCase ) && segments[1].Equals( "Characters", StringComparison.OrdinalIgnoreCase )
			? $"Assets/Characters/{segments[2]}/"
			: null;
	}

	private void ReleaseRead()
	{
		lock ( _gate )
		{
			if ( _activeReads <= 0 )
				throw new InvalidOperationException( "Valheim asset-store read lease was released more than once." );
			_activeReads--;
			if ( _closing && _activeReads == 0 ) CloseCore();
		}
	}

	private void CloseCore()
	{
		if ( _closed ) return;
		try
		{
			foreach ( SerializedContext context in _looseFiles.Values ) context.Close();
			foreach ( BundleContext bundle in _bundles.Values ) bundle.Dispose();
			_looseFiles.Clear();
			_serializedByEntry.Clear();
			_bundleNameByEntry.Clear();
			_bundles.Clear();
			_blockCache.Clear();
		}
		finally
		{
			_closed = true;
			_whenClosed.TrySetResult( true );
		}
	}

	private void ThrowIfClosing()
	{
		if ( _closing ) throw new ObjectDisposedException( nameof(ValheimAssetStore) );
	}

	private void ThrowIfCancellationRequested( CancellationToken cancellationToken )
	{
		_lifetimeCancellation.ThrowIfCancellationRequested();
		cancellationToken.ThrowIfCancellationRequested();
	}

	private void RecordBundleRead() => _bundleReadCount++;

	internal sealed class SerializedContext
	{
		public BundleContext Bundle { get; }
		public string EntryName { get; }
		public string Identity => Bundle is null ? EntryName : $"{Bundle.Name}/{EntryName}";
		public SerializedFile File { get; }

		public SerializedContext( BundleContext bundle, string entryName, SerializedFile file )
		{
			Bundle = bundle;
			EntryName = entryName;
			File = file;
		}

		public void Close() => File.Dispose();
	}

	internal sealed class BundleContext : IDisposable
	{
		private readonly ValheimAssetStore _store;
		private readonly Dictionary<string, UnityFsDirectoryEntry> _entries = new( StringComparer.OrdinalIgnoreCase );
		private readonly Dictionary<string, SerializedContext> _serialized = new( StringComparer.OrdinalIgnoreCase );
		private AssetBundleContainerIndex _container;
		private Dictionary<long, string> _sourceByPathId;

		public string Name { get; }
		public UnityFsBundle Bundle { get; }
		public SerializedContext MainFile { get; private set; }
		public AssetBundleContainerIndex Container => _container ??= LoadContainer();

		public BundleContext( ValheimAssetStore store, string name, UnityFsBundle bundle )
		{
			_store = store;
			Name = name;
			Bundle = bundle;
		}

		public void IndexEntry( UnityFsDirectoryEntry entry )
		{
			_entries.TryAdd( Path.GetFileName( entry.Path ), entry );
		}

		public void InitializeMainFile()
		{
			// Unity asset bundles can contain thousands of tiny serialized objects. The AssetBundle
			// container is normally the largest serialized entry; trying it first avoids parsing every
			// child object just to initialize the bundle context.
			foreach ( UnityFsDirectoryEntry entry in Bundle.Entries.OrderByDescending( static x => x.Size ) )
			{
				string name = Path.GetFileName( entry.Path );
				if ( name.EndsWith( ".resS", StringComparison.OrdinalIgnoreCase ) || name.EndsWith( ".resource", StringComparison.OrdinalIgnoreCase ) ) continue;
				if ( !TryOpenSerialized( name, out SerializedContext context ) ) continue;
				if ( context.File.Objects.Any( x => x.ClassId == 142 ) )
				{
					MainFile = context;
					return;
				}
			}
			throw new InvalidDataException( $"Valheim bundle '{Name}' contains no AssetBundle serialized object." );
		}

		public bool TryOpenSerialized( string entryName, out SerializedContext context )
		{
			if ( _serialized.TryGetValue( entryName, out context ) ) return true;
			if ( !_entries.TryGetValue( entryName, out UnityFsDirectoryEntry entry ) ) return false;
			if ( entryName.EndsWith( ".resS", StringComparison.OrdinalIgnoreCase ) || entryName.EndsWith( ".resource", StringComparison.OrdinalIgnoreCase ) ) return false;
			try
			{
				_store.RecordBundleRead();
				context = new SerializedContext( this, entryName, SerializedFile.Open( Bundle.OpenEntry( entry ) ) );
			}
			catch ( InvalidDataException )
			{
				context = null;
				return false;
			}
			_serialized.Add( entryName, context );
			_store._serializedByEntry.TryAdd( entryName, context );
			return true;
		}

		public bool TryReadEntry( string entryName, long offset, int size, out byte[] data )
		{
			if ( !_entries.TryGetValue( entryName, out UnityFsDirectoryEntry entry ) )
			{
				data = null;
				return false;
			}
			_store.RecordBundleRead();
			ValheimDiagnostics.Trace( "bundle-entry-read",
				$"bundle='{Name}', entry='{entry.Path}', entry_offset={offset}, bytes={size}, virtual_entry_offset={entry.Offset}, entry_size={entry.Size}" );
			using Stream stream = Bundle.OpenEntry( entry );
			data = ReadStreamSlice( stream, offset, size );
			ValheimDiagnostics.Trace( "bundle-entry-read", $"bundle='{Name}', entry='{entry.Path}' completed bytes={data.Length}" );
			return true;
		}

		public string FindSourcePath( long pathId )
		{
			if ( _sourceByPathId is null )
			{
				_sourceByPathId = new Dictionary<long, string>();
				foreach ( AssetBundleContainerEntry entry in Container.Entries )
					if ( entry.Asset.IsLocal ) _sourceByPathId.TryAdd( entry.Asset.PathId, entry.AssetPath );
			}
			return _sourceByPathId.TryGetValue( pathId, out string path ) ? path : null;
		}

		private AssetBundleContainerIndex LoadContainer()
		{
			SerializedObjectInfo objectInfo = MainFile.File.Objects.First( x => x.ClassId == 142 );
			return AssetBundleContainerReader.Read( MainFile.File, objectInfo );
		}

		public void Dispose()
		{
			foreach ( SerializedContext context in _serialized.Values ) context.Close();
			_serialized.Clear();
			Bundle.Dispose();
		}
	}
}

internal sealed record ValheimAssetSet(
	ValheimAssetLocation Location,
	ValheimObjectHandle Main,
	IReadOnlyList<ValheimObjectHandle> Objects )
{
	public IEnumerable<ValheimObjectHandle> OfClass( int classId ) => Objects.Where( x => x.Info.ClassId == classId );
}

internal sealed class ValheimObjectHandle
{
	private readonly ValheimAssetStore _store;
	internal ValheimAssetStore.SerializedContext File { get; }
	public SerializedObjectInfo Info { get; }

	internal ValheimObjectHandle( ValheimAssetStore store, ValheimAssetStore.SerializedContext file, SerializedObjectInfo info )
	{
		_store = store;
		File = file;
		Info = info;
	}

	public TypeTreeReadResult Read( params string[] paths ) => File.File.ReadObjectFields( Info.PathId, paths );
	public TypeTreeReadResult ReadUntil( string stopAfterPath, params string[] paths ) => File.File.ReadObjectFieldsUntil( Info.PathId, stopAfterPath, paths );
	public string ReadLeadingString( string expectedField )
	{
		TypeTreeField root = Info.Type.TypeTree?.Root ?? throw new InvalidDataException( "Object has no embedded type tree." );
		if ( root.Children.Count == 0 || !string.Equals( root.Children[0].Name, expectedField, StringComparison.Ordinal ) || !string.Equals( root.Children[0].TypeName, "string", StringComparison.Ordinal ) )
			throw new InvalidDataException( $"Object {Info.PathId} does not begin with string field '{expectedField}'." );
		return File.File.OpenObject( Info ).ReadLengthPrefixedUtf8();
	}
	public ValheimObjectHandle Resolve( PPtr pointer ) => _store.Resolve( this, pointer );
	public string FindMountedPath( ValheimAssetKind kind ) => _store.FindMountedPath( this, kind );
	public byte[] ReadResource( string source, ulong offset, ulong size ) => _store.ReadResource( this, source, offset, size );
}
