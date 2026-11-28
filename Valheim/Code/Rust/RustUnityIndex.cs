using Sandbox.Mounting.Valheim;
using Sandbox.Mounting.Unity;
using Sandbox.Mounting.Unity.Serialized;
using Sandbox.Diagnostics;

namespace Sandbox.Mounting.Rust;

internal static class RustUnityIndex
{
	public static ValheimManifest Build( BaseFileSystem files, params string[] bundles )
	{
		using var index = UnityBundleAssetIndex.Build( files, "Bundles", bundles, Classify );
		return new ValheimManifest
		{
			Version = 1,
			BundlesDirectory = ".",
			Dependencies = RustBundleManifestReader.Read( files, "Bundles" ),
			Assets = index.Assets
		};
	}

	private static ValheimAssetKind? Classify( string path, int classId )
	{
		if ( classId == ValheimAudioClipDecoder.ClassId ) return ValheimAssetKind.Sound;
		if ( classId == ValheimTextureDecoder.ClassId ) return ValheimAssetKind.Texture;
		if ( classId == 43 || path.EndsWith( ".prefab", StringComparison.OrdinalIgnoreCase ) ) return ValheimAssetKind.Model;
		return null;
	}
}

internal static class RustBundleManifestReader
{
	public static IReadOnlyDictionary<string, IReadOnlyList<string>> Read( BaseFileSystem files, string bundlesRoot )
	{
		string manifestPath = Path.Combine( bundlesRoot, "Bundles" );
		if ( !files.FileExists( manifestPath ) ) return new Dictionary<string, IReadOnlyList<string>>( StringComparer.OrdinalIgnoreCase );
		using UnityFsBundle bundle = UnityFsBundle.Open( files, manifestPath );
		if ( bundle.SerializedFileEntries.Count == 0 ) return new Dictionary<string, IReadOnlyList<string>>( StringComparer.OrdinalIgnoreCase );
		using Stream stream = bundle.OpenEntry( bundle.SerializedFileEntries[0] );
		using SerializedFile file = SerializedFile.Open( stream, leaveOpen: true );
		SerializedObjectInfo info = file.Objects.FirstOrDefault( x => x.ClassId == 290 );
		if ( info is null ) return new Dictionary<string, IReadOnlyList<string>>( StringComparer.OrdinalIgnoreCase );
		TypeTreeReadResult values = TypeTreeReader.ReadSelected( file.OpenObject( info ), info.Type,
			["AssetBundleNames[].first", "AssetBundleNames[].second", "AssetBundleInfos[].first", "AssetBundleInfos[].second.AssetBundleDependencies[]"] );
		var bundleIdsByNameIndex = new Dictionary<int, int>();
		var names = new Dictionary<int, string>();
		var bundleIdsByInfoIndex = new Dictionary<int, int>();
		var dependencies = new Dictionary<int, List<int>>();
		foreach ( TypeTreeValueEntry entry in values.Entries )
		{
			int index = ArrayIndex( entry.Path );
			if ( index < 0 ) continue;
			if ( entry.Path.Contains( "AssetBundleNames", StringComparison.Ordinal ) && entry.Path.EndsWith( ".first", StringComparison.Ordinal ) )
				bundleIdsByNameIndex[index] = checked((int)entry.Value.AsInt64());
			else if ( entry.Path.Contains( "AssetBundleNames", StringComparison.Ordinal ) && entry.Path.EndsWith( ".second", StringComparison.Ordinal ) )
			{
				if ( bundleIdsByNameIndex.TryGetValue( index, out int bundleId ) ) names[bundleId] = entry.Value.AsString();
			}
			else if ( entry.Path.Contains( "AssetBundleInfos", StringComparison.Ordinal ) && entry.Path.EndsWith( ".first", StringComparison.Ordinal ) )
			{
				int bundleId = checked((int)entry.Value.AsInt64());
				bundleIdsByInfoIndex[index] = bundleId;
				dependencies[bundleId] = [];
			}
			else if ( entry.Path.Contains( "AssetBundleInfos", StringComparison.Ordinal ) && entry.Path.Contains( "AssetBundleDependencies", StringComparison.Ordinal ) )
			{
				int infoIndex = ArrayIndex( entry.Path, "AssetBundleInfos" );
				if ( bundleIdsByInfoIndex.TryGetValue( infoIndex, out int bundleId ) ) dependencies.GetOrCreate( bundleId ).Add( checked((int)entry.Value.AsInt64()) );
			}
		}
		var result = new Dictionary<string, IReadOnlyList<string>>( StringComparer.OrdinalIgnoreCase );
		foreach ( (int bundleId, List<int> ids) in dependencies )
			if ( names.TryGetValue( bundleId, out string bundleName ) ) result[bundleName] = ids.Where( names.ContainsKey ).Select( id => names[id] ).Distinct( StringComparer.OrdinalIgnoreCase ).ToArray();
		return result;
	}

	private static int ArrayIndex( string path, string segment = null )
	{
		int start = segment is null ? path.IndexOf( '[' ) : path.IndexOf( segment, StringComparison.Ordinal ) + segment.Length;
		if ( start < 0 ) return -1;
		start = path.IndexOf( '[', start );
		int end = path.IndexOf( ']', start + 1 );
		return start >= 0 && end > start && int.TryParse( path[(start + 1)..end], out int value ) ? value : -1;
	}
}
