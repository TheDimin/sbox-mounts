using Sandbox.Diagnostics;
using Sandbox.Mounting.Unity;
using Sandbox.Mounting.Unity.Serialized;

namespace Sandbox.Mounting.Valheim;

internal sealed class UnityBundleAssetIndex : IDisposable
{
	private static readonly Logger Log = new( "unity" );
	private readonly string _bundlesRoot;
	private readonly BaseFileSystem _files;
	private readonly Func<string, int, ValheimAssetKind?> _classify;
	private readonly UnityBlockCache _cache = new();
	private readonly List<ValheimAssetLocation> _assets = [];

	public IReadOnlyList<ValheimAssetLocation> Assets => _assets;

	private UnityBundleAssetIndex( BaseFileSystem files, string bundlesRoot, Func<string, int, ValheimAssetKind?> classify )
	{
		_files = files;
		_bundlesRoot = bundlesRoot;
		_classify = classify;
	}

	public static UnityBundleAssetIndex Build( BaseFileSystem files, string bundlesRoot, IReadOnlyList<string> bundles, Func<string, int, ValheimAssetKind?> classify )
	{
		var index = new UnityBundleAssetIndex( files, bundlesRoot, classify );
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( string bundle in bundles ) index.ScanBundle( bundle, seen );
		return index;
	}

	private void ScanBundle( string bundleName, HashSet<string> seen )
	{
		try
		{
			using UnityFsBundle bundle = UnityFsBundle.Open( _files, $"{_bundlesRoot}/{bundleName}", _cache );
			foreach ( UnityFsDirectoryEntry entry in bundle.SerializedFileEntries )
			{
				try
				{
					using Stream stream = bundle.OpenEntry( entry );
					using SerializedFile file = SerializedFile.Open( stream, leaveOpen: true );
					SerializedObjectInfo containerObject = file.Objects.FirstOrDefault( x => x.ClassId == 142 );
					if ( containerObject is null ) continue;
					AssetBundleContainerIndex container = AssetBundleContainerReader.Read( file, containerObject );
					foreach ( AssetBundleContainerEntry item in container.Entries )
					{
						if ( !item.Asset.IsLocal || !file.TryGetObject( item.Asset.PathId, out SerializedObjectInfo objectInfo ) ) continue;
						ValheimAssetKind? kind = _classify( item.AssetPath, objectInfo.ClassId );
						if ( kind is null ) continue;
						string sourcePath = Normalize( item.AssetPath );
						if ( !seen.Add( $"{bundleName}:{kind}:{sourcePath}" ) ) continue;
						string virtualPath = MakeVirtualPath( kind.Value, sourcePath, seen );
						_assets.Add( new ValheimAssetLocation( $"{bundleName}:{item.Asset.PathId}", bundleName, sourcePath, virtualPath, kind.Value ) );
					}
				}
				catch ( Exception exception ) when ( exception is InvalidDataException or NotSupportedException or IOException )
				{
					Log.Warning( exception, $"Serialized Unity entry '{entry.Path}' in '{bundleName}' could not be indexed." );
				}
			}
		}
		catch ( Exception exception ) when ( exception is InvalidDataException or NotSupportedException or IOException )
		{
			Log.Warning( exception, $"Unity bundle '{bundleName}' could not be indexed." );
		}
	}

	private static string MakeVirtualPath( ValheimAssetKind kind, string sourcePath, HashSet<string> seen )
	{
		string stem = sourcePath.StartsWith( "Assets/", StringComparison.OrdinalIgnoreCase ) ? sourcePath[7..] : sourcePath;
		string clean = string.Join( '/', stem.Split( '/', StringSplitOptions.RemoveEmptyEntries ).Select( SanitizeSegment ) );
		string prefix = kind switch
		{
			ValheimAssetKind.Sound => "sounds/",
			ValheimAssetKind.Texture => "textures/",
			_ => "models/"
		};
		string result = prefix + Path.ChangeExtension( clean, null );
		string candidate = result;
		for ( int suffix = 2; !seen.Add( $"virtual:{candidate}" ); ++suffix ) candidate = $"{result}__{suffix}";
		return candidate;
	}

	private static string SanitizeSegment( string value ) => new string( value.Select( c => char.IsLetterOrDigit( c ) || c is '_' or '-' or '.' ? char.ToLowerInvariant( c ) : '_' ).ToArray() ).Trim( '.', '/' );
	private static string Normalize( string value ) => value.Replace( '\\', '/' ).TrimStart( '/' );

	public void Dispose()
	{
		_cache.Clear();
	}
}
