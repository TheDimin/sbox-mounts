using System.Globalization;
using Sandbox.Mounting.Valheim;

namespace Sandbox.Mounting.KerbalSpaceProgram;

internal sealed record KspPart( string Directory, string Config, string Ident, string Title, bool IsEngine )
{
	public static KspPart[] Supported { get; } =
	[
		new( "Engine/liquidEngine24-77", "liquidEngine24-77.cfg", "twitch", "24-77 Twitch", true ),
		new( "FuelTank/fuelTankOscarB", "fuelTankOscarB.cfg", "oscar-b", "Oscar-B Fuel Tank", false )
	];

	public string Source => $"GameData/Squad/Parts/{Directory}";
	public string VirtualPath => $"parts/{Ident}";
	public string ModelPath => $"mount://kerbalspaceprogram/{VirtualPath}.vmdl";
}

internal sealed class KspPartConfig( string tag )
{
	private readonly List<KeyValuePair<string, string>> _values = [];
	private readonly List<KspPartConfig> _children = [];

	public string Require( string key ) => _values.FirstOrDefault( pair => pair.Key == key ).Value
		?? throw new InvalidDataException( $"KSP {Tag} is missing {key}." );

	public KspPartConfig RequireChild( string name, string value = null ) =>
		_children.FirstOrDefault( child => child.Tag == name && (value is null || child.Require( "name" ) == value) )
		?? throw new InvalidDataException( $"KSP {Tag} is missing {name} {value}." );

	private string Tag { get; } = tag;

	public float Number( string key ) => ParseNumber( Require( key ) );

	public float VacuumSpecificImpulse()
	{
		foreach ( var pair in RequireChild( "atmosphereCurve" )._values )
		{
			if ( pair.Key != "key" ) continue;
			string[] fields = pair.Value.Split( (char[])null, StringSplitOptions.RemoveEmptyEntries );
			if ( fields.Length >= 2 && ParseNumber( fields[0] ) == 0 ) return ParseNumber( fields[1] );
		}
		throw new InvalidDataException( "KSP engine has no vacuum specific impulse." );
	}

	private static float ParseNumber( string value ) =>
		float.TryParse( value, NumberStyles.Float, CultureInfo.InvariantCulture, out float number ) && float.IsFinite( number )
			? number : throw new InvalidDataException( $"Invalid KSP numeric value '{value}'." );

	public static KspPartConfig Read( TextReader reader )
	{
		var stack = new Stack<KspPartConfig>();
		var document = new KspPartConfig( "file" );
		stack.Push( document );
		string block = null;
		while ( reader.ReadLine() is { } line )
		{
			int comment = line.IndexOf( "//", StringComparison.Ordinal );
			line = (comment < 0 ? line : line[..comment]).Trim();
			if ( line.Length == 0 ) continue;
			if ( line.EndsWith( '{' ) )
			{
				string name = line[..^1].Trim();
				block = name.Length == 0 ? block : name;
				if ( block is null || stack.Count >= 64 ) throw new InvalidDataException( "Invalid KSP config block." );
				var child = new KspPartConfig( block );
				stack.Peek()._children.Add( child );
				stack.Push( child );
				block = null;
			}
			else if ( line == "}" )
			{
				if ( stack.Count <= 1 ) throw new InvalidDataException( "Unexpected end of KSP config block." );
				stack.Pop();
			}
			else
			{
				int equals = line.IndexOf( '=' );
				if ( equals < 0 ) block = line;
				else stack.Peek()._values.Add( new( line[..equals].Trim(), line[(equals + 1)..].Trim() ) );
			}
		}
		if ( stack.Count != 1 ) throw new InvalidDataException( "Unclosed KSP config block." );
		return document;
	}
}

internal sealed class KspPartModelLoader( KspPart part, CancellationToken cancellation ) : ResourceLoader<KerbalSpaceProgramMount>
{
	protected override async Task<object> LoadAsync()
	{
		var imported = await ValheimAsyncExecution.DecodeAsync( () =>
		{
			using Stream stream = Host.Files.OpenRead( $"{part.Source}/model.mu" );
			var model = MuPartReader.Read( stream );
			var textures = model.Textures.Select( name =>
			{
				string filename = System.IO.Path.ChangeExtension( System.IO.Path.GetFileName( name ), ".dds" );
				using Stream texture = Host.Files.OpenRead( $"{part.Source}/{filename}" );
				if ( texture.Length > 32 * 1024 * 1024 ) throw new InvalidDataException( "KSP part texture exceeds the size limit." );
				byte[] data = new byte[checked((int)texture.Length)];
				texture.ReadExactly( data );
				return data;
			} ).ToArray();
			return (model, textures);
		}, cancellation );
		await ValheimAsyncExecution.SwitchToMainThread( cancellation );

		var materials = imported.model.ColorTextures.Select( index =>
		{
			var material = Material.Create( $"mount://kerbalspaceprogram/materials/{part.Ident}_{index}.vmat", "shaders/complex.shader" );
			if ( material is null || !material.IsValid || material.IsError )
				throw new InvalidOperationException( "Could not create the KSP part material." );
			if ( (uint)index < (uint)imported.textures.Length )
				material.Set( "g_tColor", TextureLoader.FromDds( imported.textures[index] ) );
			return material;
		} ).ToArray();

		var builder = new ModelBuilder().WithName( Path );
		foreach ( var geometry in imported.model.Meshes )
		{
			BBox bounds = BBox.FromPoints( geometry.Vertices.Select( vertex => vertex.Position ) );
			for ( int i = 0; i < geometry.Submeshes.Length; i++ )
			{
				int material = geometry.Materials[i];
				if ( (uint)material >= (uint)materials.Length ) throw new InvalidDataException( "Invalid KSP mesh material index." );
				int[] indices = geometry.Submeshes[i];
				var mesh = new Mesh( geometry.Name, materials[material] ) { Bounds = bounds };
				mesh.CreateVertexBuffer( geometry.Vertices.Length, geometry.Vertices );
				mesh.CreateIndexBuffer( indices.Length, indices );
				builder.AddMesh( mesh );
			}
		}
		foreach ( var hull in imported.model.Hulls ) builder.AddCollisionHull( hull.AsSpan() );
		foreach ( var capsule in imported.model.Capsules ) builder.AddCollisionCapsule( capsule.Start, capsule.End, capsule.Radius );
		return builder.Create();
	}
}

internal sealed class KspPartPrefabLoader( KspPart part, CancellationToken cancellation ) : ResourceLoader<KerbalSpaceProgramMount>
{
	protected override async Task<object> LoadAsync()
	{
		Model model = await Model.LoadAsync( part.ModelPath );
		if ( model is null || !model.IsValid || model.IsError ) return null;

		var partData = await ValheimAsyncExecution.DecodeAsync( () =>
		{
			using var configReader = new StreamReader( Host.Files.OpenRead( $"{part.Source}/{part.Config}" ) );
			var config = KspPartConfig.Read( configReader ).RequireChild( "PART" );
			if ( !part.IsEngine ) return (config, nozzle: Transform.Zero);
			using Stream stream = Host.Files.OpenRead( $"{part.Source}/model.mu" );
			string nozzleName = config.RequireChild( "MODULE", "ModuleEnginesFX" ).Require( "thrustVectorTransformName" );
			if ( !MuPartReader.Read( stream ).Transforms.TryGetValue( nozzleName, out Transform nozzle ) )
				throw new InvalidDataException( $"KSP model is missing thrust transform '{nozzleName}'." );
			return (config, nozzle);
		}, cancellation );

		await ValheimAsyncExecution.SwitchToMainThread( cancellation );
		var builder = new PrefabBuilder().WithName( Path ).WithMetadata( "Title", part.Title );
		using ( builder.Scope() )
		{
			var root = new GameObject( true, part.Title );
			root.Components.Create<ModelRenderer>().Model = model;
			root.Components.Create<ModelCollider>().Model = model;
			var body = root.Components.Create<Rigidbody>();
			body.MassOverride = partData.config.Number( "mass" ) * 1000;
			if ( part.IsEngine )
			{
				KspPartConfig config = partData.config.RequireChild( "MODULE", "ModuleEnginesFX" );
				var engine = root.Components.Create<KspRocketEngine>();
				engine.Nozzle = partData.nozzle;
				engine.ThrustKilonewtons = config.Number( "maxThrust" );
				engine.VacuumSpecificImpulse = config.VacuumSpecificImpulse();
				engine.LiquidFuelRatio = config.RequireChild( "PROPELLANT", "LiquidFuel" ).Number( "ratio" );
				engine.OxidizerRatio = config.RequireChild( "PROPELLANT", "Oxidizer" ).Number( "ratio" );
			}
			else
			{
				var tank = root.Components.Create<KspFuelTank>();
				tank.LiquidFuel = partData.config.RequireChild( "RESOURCE", "LiquidFuel" ).Number( "amount" );
				tank.Oxidizer = partData.config.RequireChild( "RESOURCE", "Oxidizer" ).Number( "amount" );
			}
		}
		return builder.Create();
	}
}
