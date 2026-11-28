#nullable enable

namespace Sandbox.Mounting.Valheim.Unity.Serialized;

internal sealed record AssetBundleContainerEntry(
	string AssetPath,
	PPtr Asset,
	int PreloadIndex,
	int PreloadSize,
	ReadOnlyMemory<PPtr> PreloadObjects );

/// <summary>
/// Materialized lookup for Unity AssetBundle.m_Container. Multiple entries may share a source path
/// because imported models commonly expose a root object, meshes, clips, and an avatar.
/// </summary>
internal sealed class AssetBundleContainerIndex
{
	private readonly Dictionary<string, AssetBundleContainerEntry[]> _byPath;

	public IReadOnlyList<AssetBundleContainerEntry> Entries { get; }

	internal AssetBundleContainerIndex( IEnumerable<AssetBundleContainerEntry> entries )
	{
		var materialized = entries.ToArray();
		Entries = materialized;
		_byPath = materialized
			.GroupBy( x => NormalizePath( x.AssetPath ), StringComparer.OrdinalIgnoreCase )
			.ToDictionary( x => x.Key, x => x.ToArray(), StringComparer.OrdinalIgnoreCase );
	}

	public IReadOnlyList<AssetBundleContainerEntry> Find( string assetPath )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( assetPath );
		return _byPath.TryGetValue( NormalizePath( assetPath ), out var entries ) ? entries : [];
	}

	private static string NormalizePath( string path ) => path.Replace( '\\', '/' ).TrimStart( '/' );
}

internal static class AssetBundleContainerReader
{
	private const int AssetBundleClassId = 142;

	public static AssetBundleContainerIndex Read( SerializedFile file, long pathId ) => Read( file, file.GetObject( pathId ) );

	public static AssetBundleContainerIndex Read( SerializedFile file, SerializedObjectInfo objectInfo )
	{
		ArgumentNullException.ThrowIfNull( file );
		ArgumentNullException.ThrowIfNull( objectInfo );
		if ( objectInfo.ClassId != AssetBundleClassId )
			throw new ArgumentException( $"Object {objectInfo.PathId} is class {objectInfo.ClassId}, not AssetBundle ({AssetBundleClassId}).", nameof(objectInfo) );

		var values = TypeTreeReader.ReadSelected(
			file.OpenObject( objectInfo ),
			objectInfo.Type,
			[
				"m_PreloadTable[]",
				"m_Container[].first",
				"m_Container[].second.preloadIndex",
				"m_Container[].second.preloadSize",
				"m_Container[].second.asset"
			] );

		var preloads = values.Find( "m_PreloadTable[]" )
			.OrderBy( x => ExtractArrayIndex( x.Path, "m_PreloadTable" ) )
			.Select( x => x.Value.AsPPtr() )
			.ToArray();

		var builders = new Dictionary<int, EntryBuilder>();
		foreach ( var entry in values.Entries )
		{
			if ( !entry.NormalizedPath.StartsWith( "m_Container[]", StringComparison.Ordinal ) )
				continue;

			var index = ExtractArrayIndex( entry.Path, "m_Container" );
			if ( !builders.TryGetValue( index, out var builder ) )
			{
				builder = new EntryBuilder();
				builders.Add( index, builder );
			}

			switch ( entry.NormalizedPath )
			{
				case "m_Container[].first":
					builder.Path = entry.Value.AsString();
					break;
				case "m_Container[].second.preloadIndex":
					builder.PreloadIndex = ReadInt32( entry.Value, entry.Path );
					break;
				case "m_Container[].second.preloadSize":
					builder.PreloadSize = ReadInt32( entry.Value, entry.Path );
					break;
				case "m_Container[].second.asset":
					builder.Asset = entry.Value.AsPPtr();
					builder.HasAsset = true;
					break;
			}
		}

		var result = new List<AssetBundleContainerEntry>( builders.Count );
		foreach ( var pair in builders.OrderBy( x => x.Key ) )
		{
			var builder = pair.Value;
			if ( builder.Path is null || !builder.HasAsset || builder.PreloadIndex is null || builder.PreloadSize is null )
				throw new InvalidDataException( $"AssetBundle container entry {pair.Key} is incomplete." );

			var preloadIndex = builder.PreloadIndex.Value;
			var preloadSize = builder.PreloadSize.Value;
			if ( preloadIndex < 0 || preloadSize < 0 || preloadIndex > preloads.Length || preloadSize > preloads.Length - preloadIndex )
				throw new InvalidDataException( $"AssetBundle container entry '{builder.Path}' has invalid preload range [{preloadIndex}, {preloadIndex + preloadSize})." );

			result.Add( new AssetBundleContainerEntry(
				builder.Path,
				builder.Asset,
				preloadIndex,
				preloadSize,
				preloads.AsMemory( preloadIndex, preloadSize ) ) );
		}

		return new AssetBundleContainerIndex( result );
	}

	private static int ReadInt32( TypeTreeValue value, string path )
	{
		long signed = value.Kind switch
		{
			TypeTreeValueKind.SignedInteger => value.AsInt64(),
			TypeTreeValueKind.UnsignedInteger when value.AsUInt64() <= int.MaxValue => (long)value.AsUInt64(),
			_ => throw new InvalidDataException( $"AssetBundle field '{path}' is not a valid Int32." )
		};

		if ( signed is < int.MinValue or > int.MaxValue )
			throw new InvalidDataException( $"AssetBundle field '{path}' value {signed} is outside Int32." );

		return (int)signed;
	}

	private static int ExtractArrayIndex( string path, string fieldName )
	{
		var prefix = fieldName + "[";
		if ( !path.StartsWith( prefix, StringComparison.Ordinal ) )
			throw new InvalidDataException( $"Type-tree path '{path}' does not begin with '{prefix}'." );

		var close = path.IndexOf( ']', prefix.Length );
		if ( close < 0 || !int.TryParse( path.AsSpan( prefix.Length, close - prefix.Length ), out var index ) || index < 0 )
			throw new InvalidDataException( $"Type-tree path '{path}' contains an invalid array index." );

		return index;
	}

	private sealed class EntryBuilder
	{
		public string? Path { get; set; }
		public PPtr Asset { get; set; }
		public bool HasAsset { get; set; }
		public int? PreloadIndex { get; set; }
		public int? PreloadSize { get; set; }
	}
}
