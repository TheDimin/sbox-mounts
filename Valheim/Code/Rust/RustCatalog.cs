using System.Text.Json;

namespace Sandbox.Mounting.Rust;

/// <summary>
/// Small, deterministic index of Rust's metadata and loose presentation assets. It performs no
/// bundle decompression and is safe to run while a mount is being registered.
/// </summary>
internal sealed record RustItemIcon( string VirtualPath, string FileName );

internal sealed record RustCatalog( int BundleCount, int ItemIconCount, int PrefabCount, IReadOnlyList<RustItemIcon> ItemIcons, IReadOnlyList<string> GoldenCandidates )
{
	private const int MaximumManifestBytes = 16 * 1024 * 1024;

	public static RustCatalog Read( BaseFileSystem files )
	{
		const string bundles = "Bundles";
		string manifest = Path.Combine( bundles, "AssetSceneManifest.json" );
		if ( !files.FileExists( manifest ) ) throw new FileNotFoundException( "Rust AssetSceneManifest.json was not found.", manifest );
		using Stream stream = files.OpenRead( manifest );
		if ( stream.Length > MaximumManifestBytes ) throw new InvalidDataException( "Rust AssetSceneManifest.json exceeds the metadata safety limit." );

		int bundleCount = files.FindFile( bundles, "*.bundle", recursive: true ).Count();
		string itemsDirectory = Path.Combine( bundles, "items" );
		RustItemIcon[] icons = files.DirectoryExists( itemsDirectory )
			? BuildIcons( files.FindFile( itemsDirectory, "*.png" ) )
			: [];
		using JsonDocument document = JsonDocument.Parse( stream );
		var prefabs = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		CollectPrefabPaths( document.RootElement, prefabs );
		string[] goldenCandidates = prefabs
			.Where( value => value.Contains( "rifle", StringComparison.OrdinalIgnoreCase ) || value.Contains( "weapon", StringComparison.OrdinalIgnoreCase ) )
			.OrderBy( value => value, StringComparer.OrdinalIgnoreCase ).Take( 32 ).ToArray();
		return new RustCatalog( bundleCount, icons.Length, prefabs.Count, icons, goldenCandidates );
	}

	private static void CollectPrefabPaths( JsonElement element, HashSet<string> result )
	{
		switch ( element.ValueKind )
		{
			case JsonValueKind.Object:
				foreach ( JsonProperty property in element.EnumerateObject() ) CollectPrefabPaths( property.Value, result );
				break;
			case JsonValueKind.Array:
				foreach ( JsonElement child in element.EnumerateArray() ) CollectPrefabPaths( child, result );
				break;
			case JsonValueKind.String:
				string value = element.GetString();
				if ( value is not null && value.StartsWith( "Assets/", StringComparison.OrdinalIgnoreCase ) && value.EndsWith( ".prefab", StringComparison.OrdinalIgnoreCase ) ) result.Add( value );
				break;
		}
	}

	private static RustItemIcon[] BuildIcons( IEnumerable<string> paths )
	{
		var result = new List<RustItemIcon>();
		foreach ( IGrouping<string, string> group in paths
			.OrderBy( path => path, StringComparer.OrdinalIgnoreCase )
			.GroupBy( path => $"textures/items/{Path.GetFileNameWithoutExtension( path ).ToLowerInvariant()}", StringComparer.OrdinalIgnoreCase ) )
		{
			int suffix = 0;
			foreach ( string source in group.OrderBy( path => path, StringComparer.Ordinal ) )
			{
				string path = suffix++ == 0 ? group.Key : $"{group.Key}__{suffix}";
				result.Add( new RustItemIcon( path, Path.GetFileName( source ) ) );
			}
		}
		return result.OrderBy( icon => icon.VirtualPath, StringComparer.Ordinal ).ToArray();
	}
}
