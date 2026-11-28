namespace Sandbox.Mounting.Valheim;

internal sealed class ValheimMaterialData
{
	public required string Name { get; init; }
	public string ShaderName { get; init; } = string.Empty;
	public int RenderQueue { get; init; } = -1;
	public HashSet<string> Keywords { get; } = new( StringComparer.OrdinalIgnoreCase );
	public Dictionary<string, float> Floats { get; } = new( StringComparer.OrdinalIgnoreCase );
	public Dictionary<string, Color> Colors { get; } = new( StringComparer.OrdinalIgnoreCase );
	public Dictionary<string, string> Textures { get; } = new( StringComparer.OrdinalIgnoreCase );
}
