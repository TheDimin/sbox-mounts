using Sandbox.Mounting.Valheim;

namespace Sandbox.Mounting.KerbalSpaceProgram;

internal sealed class MuPartModel
{
	public List<(string Name, Vertex[] Vertices, int[][] Submeshes, int[] Materials)> Meshes { get; } = [];
	public List<Vector3[]> Hulls { get; } = [];
	public List<(Vector3 Start, Vector3 End, float Radius)> Capsules { get; } = [];
	public Dictionary<string, Transform> Transforms { get; } = new( StringComparer.Ordinal );
	public List<int> ColorTextures { get; } = [];
	public List<string> Textures { get; } = [];
}

/// <summary>
/// Reads the static mesh and collider records used by the stock Twitch and Oscar-B parts.
/// </summary>
internal sealed class MuPartReader( BinaryReader reader, int version )
{
	private const int MaximumFileBytes = 16 * 1024 * 1024;
	private readonly MuPartModel _model = new();
	private Stream Stream => reader.BaseStream;

	public static MuPartModel Read( Stream stream )
	{
		if ( stream.Length > MaximumFileBytes ) throw new InvalidDataException( "KSP model exceeds the size limit." );
		using var reader = new BinaryReader( stream, Encoding.UTF8, leaveOpen: true );
		if ( reader.ReadInt32() != 76543 ) throw new InvalidDataException( "Invalid KSP .mu signature." );
		int version = reader.ReadInt32();
		if ( version is not (3 or 5) ) throw new NotSupportedException( $"KSP .mu version {version} is unsupported." );

		var parser = new MuPartReader( reader, version );
		parser.ReadName(); // File name
		parser.ReadNode( Transform.Zero, 0 );
		if ( parser._model.Meshes.Count == 0 || parser._model.Hulls.Count + parser._model.Capsules.Count == 0 )
			throw new InvalidDataException( "KSP part has no render mesh or collider." );
		return parser._model;
	}

	private void ReadNode( Transform parent, int depth )
	{
		if ( depth >= 64 ) throw new InvalidDataException( "KSP model transform hierarchy is too deep." );
		string name = ReadName();
		var local = new Transform( UnitySpace.Position( ReadVector() ),
			UnitySpace.Rotation( new Rotation( reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle() ) ),
			UnitySpace.Scale( ReadVector() ) );
		// The file's root transform is the position of the part in the authoring scene.
		Transform world = depth == 0 ? Transform.Zero : parent.ToWorld( local );
		_model.Transforms.TryAdd( name, world );

		(Vertex[] Vertices, int[][] Submeshes)? mesh = null;
		int[] materials = null;
		while ( Stream.Position < Stream.Length )
		{
			int kind = reader.ReadInt32();
			if ( kind == 1 ) break;
			switch ( kind )
			{
				case 0:
					ReadNode( world, depth + 1 );
					break;
				case 5:
				case 27:
					if ( kind == 27 && reader.ReadByte() != 0 )
						throw new NotSupportedException( "KSP trigger colliders are unsupported." );
					ReadCapsule( world );
					break;
				case 3:
				case 25:
					if ( kind == 25 && reader.ReadByte() != 0 )
						throw new NotSupportedException( "KSP trigger colliders are unsupported." );
					if ( reader.ReadByte() == 0 ) throw new NotSupportedException( "KSP concave colliders are unsupported." );
					_model.Hulls.Add( ReadMesh( world ).Vertices.Select( vertex => vertex.Position ).ToArray() );
					break;
				case 7:
					mesh = ReadMesh( world );
					break;
				case 8:
					Skip( 2 ); // Shadow modes
					materials = new int[Count( 64 )];
					for ( int i = 0; i < materials.Length; i++ ) materials[i] = reader.ReadInt32();
					break;
				case 10 when depth == 0:
					ReadMaterials();
					break;
				case 12 when depth == 0:
					int textures = Count( 256 );
					for ( int i = 0; i < textures; i++ )
					{
						_model.Textures.Add( ReadName() );
						Skip( 4 ); // Texture type
					}
					break;
				case 24:
					ReadName(); // Tag
					Skip( 4 ); // Layer
					break;
				default:
					throw new NotSupportedException( $"Unsupported KSP .mu node record {kind}." );
			}
		}

		if ( mesh is { } render && materials is not null )
		{
			if ( render.Submeshes.Length != materials.Length )
				throw new InvalidDataException( "KSP rendering material count differs from the submesh count." );
			_model.Meshes.Add( (name, render.Vertices, render.Submeshes, materials) );
		}
	}

	private (Vertex[] Vertices, int[][] Submeshes) ReadMesh( Transform world )
	{
		if ( reader.ReadInt32() != 13 ) throw new InvalidDataException( "Expected a KSP mesh header." );
		var vertices = new Vertex[Count( 250_000 )];
		var submeshes = new List<int[]>();
		int expectedSubmeshes = Count( 64 );
		bool hasPositions = false;
		while ( true )
		{
			switch ( reader.ReadInt32() )
			{
				case 14:
					for ( int i = 0; i < vertices.Length; i++ )
					{
						vertices[i].Position = world.PointToWorld( UnitySpace.Position( ReadVector() ) );
						vertices[i].Color = Color32.White;
					}
					hasPositions = true;
					break;
				case 15:
					for ( int i = 0; i < vertices.Length; i++ )
						vertices[i].TexCoord0 = new Vector4( reader.ReadSingle(), 1 - reader.ReadSingle(), 0, 0 );
					break;
				case 16:
					Skip( vertices.Length * 8 );
					break;
				case 17:
					for ( int i = 0; i < vertices.Length; i++ )
						vertices[i].Normal = (world.Rotation * (UnitySpace.Direction( ReadVector() ) / world.Scale)).Normal;
					break;
				case 18:
					for ( int i = 0; i < vertices.Length; i++ )
					{
						Vector3 tangent = world.NormalToWorld( UnitySpace.Direction( ReadVector() ) ).Normal;
						// The coordinate reflection and the V flip each reverse tangent handedness.
						vertices[i].Tangent = new Vector4( tangent, reader.ReadSingle() );
					}
					break;
				case 19:
					if ( submeshes.Count >= expectedSubmeshes ) throw new InvalidDataException( "Unexpected KSP submesh." );
					int[] indices = new int[Count( 1_500_000 )];
					if ( indices.Length % 3 != 0 ) throw new InvalidDataException( "Invalid KSP triangle index count." );
					for ( int i = 0; i < indices.Length; i += 3 )
					{
						indices[i] = ReadIndex( vertices.Length );
						indices[i + 2] = ReadIndex( vertices.Length );
						indices[i + 1] = ReadIndex( vertices.Length );
					}
					submeshes.Add( indices );
					break;
				case 22:
					if ( !hasPositions || submeshes.Count != expectedSubmeshes )
						throw new InvalidDataException( "Incomplete KSP mesh." );
					return (vertices, submeshes.ToArray());
				case 32:
					Skip( vertices.Length * 4 );
					break;
				default:
					throw new NotSupportedException( "Unsupported KSP .mu mesh record." );
			}
		}
	}

	private void ReadCapsule( Transform world )
	{
		float radius = reader.ReadSingle() * UnitySpace.MetresToInches;
		float height = reader.ReadSingle() * UnitySpace.MetresToInches;
		int axis = reader.ReadInt32();
		Vector3 centre = UnitySpace.Position( ReadVector() );
		Vector3 direction = axis switch
		{
			0 => Vector3.Right,
			1 => Vector3.Up,
			2 => Vector3.Forward,
			_ => throw new InvalidDataException( "Invalid KSP capsule axis." )
		};
		Vector3 halfSegment = direction * Math.Max( 0, height * 0.5f - radius );
		float scale = Math.Max( Math.Abs( world.Scale.x ), Math.Max( Math.Abs( world.Scale.y ), Math.Abs( world.Scale.z ) ) );
		_model.Capsules.Add( (world.PointToWorld( centre - halfSegment ), world.PointToWorld( centre + halfSegment ), radius * scale) );
	}

	private void ReadMaterials()
	{
		int count = Count( 256 );
		for ( int i = 0; i < count; i++ )
		{
			ReadName();
			int albedo = -1;
			if ( version == 3 )
			{
				int shader = reader.ReadInt32();
				if ( shader is < 1 or > 4 ) throw new NotSupportedException( $"Unsupported KSP legacy material {shader}." );
				albedo = ReadTextureSlot();
				if ( shader is 3 or 4 ) ReadTextureSlot();
				if ( shader is 2 or 4 ) Skip( 20 );
			}
			else
			{
				ReadName(); // Shader
				int properties = Count( 256 );
				for ( int j = 0; j < properties; j++ )
				{
					string name = ReadName();
					switch ( reader.ReadInt32() )
					{
						case 0:
						case 1:
							Skip( 16 );
							break;
						case 2:
						case 3:
							Skip( 4 );
							break;
						case 4:
							int texture = ReadTextureSlot();
							if ( name == "_MainTex" ) albedo = texture;
							break;
						default:
							throw new NotSupportedException( "Unsupported KSP material property." );
					}
				}
			}
			_model.ColorTextures.Add( albedo );
		}
	}

	private int ReadTextureSlot()
	{
		int index = reader.ReadInt32();
		Skip( 16 );
		return index;
	}

	private int ReadIndex( int count )
	{
		int index = reader.ReadInt32();
		if ( (uint)index >= (uint)count ) throw new InvalidDataException( "KSP mesh index is out of range." );
		return index;
	}

	private int Count( int limit )
	{
		int count = reader.ReadInt32();
		if ( (uint)count > (uint)limit ) throw new InvalidDataException( "KSP record count is out of range." );
		return count;
	}

	private string ReadName()
	{
		// .mu strings have a 7-bit encoded byte count, as used by BinaryReader.
		int count = reader.Read7BitEncodedInt();
		if ( count < 0 || count > 4096 || count > Stream.Length - Stream.Position )
			throw new InvalidDataException( "Invalid KSP string length." );
		return Encoding.UTF8.GetString( reader.ReadBytes( count ) );
	}

	private Vector3 ReadVector() => new( reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle() );

	private void Skip( int bytes )
	{
		if ( bytes > Stream.Length - Stream.Position ) throw new EndOfStreamException();
		Stream.Position += bytes;
	}
}
