using Sandbox.Mounting.Valheim.Unity;
using Sandbox.Mounting.Valheim.Unity.Serialized;

namespace Sandbox.Mounting.Valheim;

internal static class ValheimMeshDecoder
{
	public const int ClassId = 43;
	private const int MaximumVertices = 16_000_000;
	private const int MaximumIndices = 64_000_000;

	public static ValheimMeshData Decode(
		ValheimObjectHandle handle,
		IReadOnlyList<ValheimMaterialBinding> materials,
		int lod = 0,
		IReadOnlyList<int> boneRemap = null,
		Matrix? meshTransform = null,
		CancellationToken cancellation = default,
		long diagnosticId = 0 )
	{
		cancellation.ThrowIfCancellationRequested();
		if ( handle.Info.ClassId != ClassId ) throw new InvalidDataException( $"Object {handle.Info.PathId} is not a Mesh." );
		var fields = new UnityFieldSet( handle.Read(
			"m_Name",
			"m_IndexFormat",
			"m_IndexBuffer",
			"m_SubMeshes[].firstByte",
			"m_SubMeshes[].indexCount",
			"m_SubMeshes[].topology",
			"m_SubMeshes[].baseVertex",
			"m_VertexData.m_VertexCount",
			"m_VertexData.m_Channels[].stream",
			"m_VertexData.m_Channels[].offset",
			"m_VertexData.m_Channels[].format",
			"m_VertexData.m_Channels[].dimension",
			"m_VertexData.m_DataSize",
			"m_Shapes.vertices[].vertex.x", "m_Shapes.vertices[].vertex.y", "m_Shapes.vertices[].vertex.z",
			"m_Shapes.vertices[].normal.x", "m_Shapes.vertices[].normal.y", "m_Shapes.vertices[].normal.z",
			"m_Shapes.vertices[].index",
			"m_Shapes.shapes[].firstVertex", "m_Shapes.shapes[].vertexCount",
			"m_Shapes.channels[].name", "m_Shapes.channels[].frameIndex", "m_Shapes.channels[].frameCount",
			"m_StreamData.offset",
			"m_StreamData.size",
			"m_StreamData.path" ) );

		cancellation.ThrowIfCancellationRequested();
		string meshName = fields.String( "m_Name", $"mesh_{handle.Info.PathId}" );
		int vertexCount = checked((int)fields.Unsigned( "m_VertexData.m_VertexCount" ));
		if ( vertexCount <= 0 || vertexCount > MaximumVertices ) throw new InvalidDataException( $"Mesh has invalid vertex count {vertexCount}." );
		byte[] vertexBytes = fields.Unsigned( "m_StreamData.size" ) != 0
			? handle.ReadResource( fields.String( "m_StreamData.path", string.Empty ), fields.Unsigned( "m_StreamData.offset" ), fields.Unsigned( "m_StreamData.size" ) )
			: fields.Bytes( "m_VertexData.m_DataSize" );
		byte[] indexBytes = fields.Bytes( "m_IndexBuffer" );
		if ( vertexBytes.Length == 0 || indexBytes.Length == 0 ) throw new InvalidDataException( "Mesh has no vertex or index payload." );
		cancellation.ThrowIfCancellationRequested();

		Channel[] channels = ReadChannels( fields );
		bool mirrored = false;
		if ( meshTransform is Matrix transform )
		{
			float determinant = ((System.Numerics.Matrix4x4)transform).GetDeterminant();
			if ( !float.IsFinite( determinant ) || MathF.Abs( determinant ) <= 1e-8f )
				throw new InvalidDataException( "Mesh transform is singular or non-finite." );
			mirrored = determinant < 0;
		}

		ValheimVertex[] vertices = ReadVertices( vertexBytes, vertexCount, channels, boneRemap, meshTransform, mirrored, cancellation, out IReadOnlyDictionary<int, int> streamStrides );
		List<ValheimSubmeshData> submeshes = ReadSubmeshes( fields, indexBytes, checked((int)fields.Integer( "m_IndexFormat" )), vertexCount, materials, mirrored, cancellation );
		IReadOnlyDictionary<string, MorphDelta[]> morphTargets = ReadMorphTargets( fields, vertexCount, meshTransform, cancellation );
		string materialSummary = string.Join( ",", materials.Select( static material => material switch
		{
			null => "fallback",
			{ MountedPath.Length: > 0 } => material.MountedPath,
			{ IsEmbedded: true } => $"embedded:{material.SourceIdentity}",
			_ => "fallback"
		} ) );
		ValheimDiagnostics.Trace( diagnosticId, "mesh",
			$"name='{meshName}', serialized='{handle.File.Identity}', path_id={handle.Info.PathId}, vertices={vertexCount}, vertex_bytes={vertexBytes.Length}, index_bytes={indexBytes.Length}, channels={channels.Length}, streams={string.Join( ",", streamStrides.OrderBy( x => x.Key ).Select( x => $"{x.Key}:{x.Value}" ) )}, submeshes={submeshes.Count}, indices={submeshes.Sum( x => x.Indices.Length )}, mirrored={mirrored}, materials=[{materialSummary}]" );
		return new ValheimMeshData
		{
			Name = meshName,
			Vertices = vertices,
			Submeshes = submeshes,
			VertexPayloadSize = vertexBytes.Length,
			IndexPayloadSize = indexBytes.Length,
			VertexStreamStrides = streamStrides,
			Lod = Math.Clamp( lod, 0, 7 ),
			MorphTargets = morphTargets
		};
	}

	private static IReadOnlyDictionary<string, MorphDelta[]> ReadMorphTargets( UnityFieldSet fields, int vertexCount, Matrix? transform, CancellationToken cancellation )
	{
		const string vertexArray = "m_Shapes.vertices";
		const string shapeArray = "m_Shapes.shapes";
		const string channelArray = "m_Shapes.channels";
		var positionX = fields.Indexed( $"{vertexArray}[].vertex.x", vertexArray );
		if ( positionX.Count == 0 ) return new Dictionary<string, MorphDelta[]>();
		var positionY = fields.Indexed( $"{vertexArray}[].vertex.y", vertexArray );
		var positionZ = fields.Indexed( $"{vertexArray}[].vertex.z", vertexArray );
		var normalX = fields.Indexed( $"{vertexArray}[].normal.x", vertexArray );
		var normalY = fields.Indexed( $"{vertexArray}[].normal.y", vertexArray );
		var normalZ = fields.Indexed( $"{vertexArray}[].normal.z", vertexArray );
		var vertexIndices = fields.Indexed( $"{vertexArray}[].index", vertexArray );
		var shapeStarts = fields.Indexed( $"{shapeArray}[].firstVertex", shapeArray );
		var shapeCounts = fields.Indexed( $"{shapeArray}[].vertexCount", shapeArray );
		var channelNames = fields.Indexed( $"{channelArray}[].name", channelArray );
		var channelFrames = fields.Indexed( $"{channelArray}[].frameIndex", channelArray );
		var channelFrameCounts = fields.Indexed( $"{channelArray}[].frameCount", channelArray );
		var output = new Dictionary<string, MorphDelta[]>( StringComparer.OrdinalIgnoreCase );

		foreach ( var (channelIndex, nameValue) in channelNames.OrderBy( x => x.Key ) )
		{
			cancellation.ThrowIfCancellationRequested();
			if ( nameValue.Kind != TypeTreeValueKind.String ) continue;
			string name = nameValue.AsString();
			if ( string.IsNullOrWhiteSpace( name ) ) name = $"blendshape_{channelIndex}";
			int firstFrame = checked((int)Unsigned( channelFrames, channelIndex ));
			int frameCount = checked((int)Unsigned( channelFrameCounts, channelIndex ));
			if ( frameCount <= 0 ) continue;
			int shapeIndex = checked(firstFrame + frameCount - 1); // s&box morphs have one target; preserve Unity's fullest frame.
			int start = checked((int)Unsigned( shapeStarts, shapeIndex ));
			int count = checked((int)Unsigned( shapeCounts, shapeIndex ));
			if ( start < 0 || count < 0 || start > positionX.Count || count > positionX.Count - start )
				throw new InvalidDataException( $"Blend shape '{name}' has invalid vertex range [{start}, {start + count})." );

			var deltas = new List<MorphDelta>( count );
			for ( int i = start; i < start + count; ++i )
			{
				if ( (i & 4095) == 0 ) cancellation.ThrowIfCancellationRequested();
				int index = checked((int)Unsigned( vertexIndices, i ));
				if ( index < 0 || index >= vertexCount ) throw new InvalidDataException( $"Blend shape '{name}' references vertex {index} outside the mesh." );
				Vector3 position = UnitySpace.Position( new Vector3( Float( positionX, i ), Float( positionY, i ), Float( positionZ, i ) ) );
				Vector3 normal = UnitySpace.Direction( new Vector3( Float( normalX, i ), Float( normalY, i ), Float( normalZ, i ) ) );
				if ( transform is Matrix value )
				{
					position = value.Transform( position );
					normal = value.Inverted.Transpose().TransformNormal( normal ).Normal;
				}
				deltas.Add( new MorphDelta( index, position, normal ) );
			}

			string uniqueName = name;
			for ( int suffix = 1; output.ContainsKey( uniqueName ); ++suffix ) uniqueName = $"{name}_{suffix}";
			output.Add( uniqueName, deltas.ToArray() );
		}

		return output;
	}

	private static Channel[] ReadChannels( UnityFieldSet fields )
	{
		const string array = "m_VertexData.m_Channels";
		var streams = Indexed( fields, $"{array}[].stream", array );
		var offsets = Indexed( fields, $"{array}[].offset", array );
		var formats = Indexed( fields, $"{array}[].format", array );
		var dimensions = Indexed( fields, $"{array}[].dimension", array );
		int count = streams.Count == 0 ? 0 : streams.Keys.Max() + 1;
		var result = new Channel[count];
		for ( int index = 0; index < result.Length; ++index )
		{
			result[index] = new Channel(
				checked((int)Unsigned( streams, index )),
				checked((int)Unsigned( offsets, index )),
				(VertexFormat)checked((int)Unsigned( formats, index )),
				checked((int)Unsigned( dimensions, index )) & 0x0F );
		}
		return result;
	}

	private static ValheimVertex[] ReadVertices(
		ReadOnlySpan<byte> data,
		int vertexCount,
		Channel[] channels,
		IReadOnlyList<int> boneRemap,
		Matrix? transform,
		bool mirrored,
		CancellationToken cancellation,
		out IReadOnlyDictionary<int, int> streamStrides )
	{
		var strides = new Dictionary<int, int>();
		foreach ( Channel channel in channels )
		{
			if ( channel.Dimension <= 0 || channel.Dimension > 4 ) continue;
			int end = checked(channel.Offset + channel.Dimension * FormatSize( channel.Format ));
			strides[channel.Stream] = Math.Max( strides.GetValueOrDefault( channel.Stream ), end );
		}

		var streamOffsets = new Dictionary<int, int>();
		int runningOffset = 0;
		foreach ( var (stream, stride) in strides.OrderBy( x => x.Key ) )
		{
			runningOffset = Align( runningOffset, 16 );
			streamOffsets[stream] = runningOffset;
			runningOffset = checked(runningOffset + stride * vertexCount);
		}
		int alignedEnd = Align( runningOffset, 16 );
		if ( data.Length != runningOffset && data.Length != alignedEnd )
			throw new InvalidDataException( $"Mesh vertex stream layout accounts for {runningOffset} bytes ({alignedEnd} with final alignment), but the payload contains {data.Length}." );
		streamStrides = new Dictionary<int, int>( strides );

		var output = new ValheimVertex[vertexCount];
		for ( int vertexIndex = 0; vertexIndex < output.Length; ++vertexIndex )
		{
			if ( (vertexIndex & 4095) == 0 ) cancellation.ThrowIfCancellationRequested();
			Vector3 position = ReadVector3( data, vertexIndex, channels, streamOffsets, strides, 0 );
			Vector3 normal = ReadVector3( data, vertexIndex, channels, streamOffsets, strides, 1, Vector3.Up );
			Vector4 tangent = ReadVector4( data, vertexIndex, channels, streamOffsets, strides, 2, new Vector4( 1, 0, 0, 1 ) );
			Vector4 color = ReadVector4( data, vertexIndex, channels, streamOffsets, strides, 3, Vector4.One );
			Vector4 uv = ReadVector4( data, vertexIndex, channels, streamOffsets, strides, 4, Vector4.Zero );
			Vector4 weights = ReadVector4( data, vertexIndex, channels, streamOffsets, strides, 12, new Vector4( 1, 0, 0, 0 ) );
			Vector4 indices = ReadVector4( data, vertexIndex, channels, streamOffsets, strides, 13, Vector4.Zero );

			position = UnitySpace.Position( position );
			normal = UnitySpace.Direction( normal ).Normal;
			tangent = UnitySpace.Tangent( tangent );
			// UV V is reflected below. Account for that second reflection when reconstructing
			// the tangent-space bitangent; together with the coordinate-basis reflection this
			// leaves the original Unity handedness until an object transform mirrors it.
			tangent.w = -tangent.w;
			if ( transform is Matrix value )
			{
				position = value.Transform( position );
				normal = value.Inverted.Transpose().TransformNormal( normal ).Normal;
				Vector3 tangentDirection = value.TransformNormal( new Vector3( tangent.x, tangent.y, tangent.z ) ).Normal;
				tangent = new Vector4( tangentDirection, tangent.w );
			}
			if ( mirrored ) tangent.w = -tangent.w;

			int bone0 = MapBone( (int)indices.x, boneRemap );
			int bone1 = MapBone( (int)indices.y, boneRemap );
			int bone2 = MapBone( (int)indices.z, boneRemap );
			int bone3 = MapBone( (int)indices.w, boneRemap );
			output[vertexIndex] = new ValheimVertex
			{
				Position = position,
				Normal = normal,
				Tangent = tangent,
				TexCoord = new Vector2( uv.x, 1.0f - uv.y ),
				Color = PackColor( color ),
				BlendIndices = new Color32( (byte)bone0, (byte)bone1, (byte)bone2, (byte)bone3 ),
				BlendWeights = PackWeights( weights )
			};
		}
		return output;
	}

	private static List<ValheimSubmeshData> ReadSubmeshes(
		UnityFieldSet fields,
		ReadOnlySpan<byte> indexData,
		int indexFormat,
		int vertexCount,
		IReadOnlyList<ValheimMaterialBinding> materials,
		bool mirrored,
		CancellationToken cancellation )
	{
		const string array = "m_SubMeshes";
		var firstBytes = Indexed( fields, $"{array}[].firstByte", array );
		var counts = Indexed( fields, $"{array}[].indexCount", array );
		var topologies = Indexed( fields, $"{array}[].topology", array );
		var baseVertices = Indexed( fields, $"{array}[].baseVertex", array );
		int indexSize = indexFormat == 0 ? 2 : indexFormat == 1 ? 4 : throw new NotSupportedException( $"Mesh index format {indexFormat} is unsupported." );
		var result = new List<ValheimSubmeshData>( counts.Count );
		foreach ( int submesh in counts.Keys.Order() )
		{
			cancellation.ThrowIfCancellationRequested();
			int firstByte = checked((int)Unsigned( firstBytes, submesh ));
			int indexCount = checked((int)Unsigned( counts, submesh ));
			int topology = checked((int)Signed( topologies, submesh ));
			int baseVertex = checked((int)Unsigned( baseVertices, submesh ));
			if ( indexCount < 0 || indexCount > MaximumIndices || firstByte < 0 || firstByte > indexData.Length || (long)indexCount * indexSize > indexData.Length - firstByte )
				throw new InvalidDataException( $"Submesh {submesh} has an invalid index range." );

			int[] raw = new int[indexCount];
			for ( int i = 0; i < raw.Length; ++i )
			{
				if ( (i & 16383) == 0 ) cancellation.ThrowIfCancellationRequested();
				int offset = firstByte + i * indexSize;
				raw[i] = checked(baseVertex + (indexSize == 2
					? BinaryPrimitives.ReadUInt16LittleEndian( indexData[offset..] )
					: (int)BinaryPrimitives.ReadUInt32LittleEndian( indexData[offset..] )));
				if ( raw[i] < 0 || raw[i] >= vertexCount ) throw new InvalidDataException( $"Submesh {submesh} index {raw[i]} is outside the vertex buffer." );
			}

			int[] triangles = topology switch
			{
				0 => ReverseTriangles( raw, !mirrored ),
				2 => TriangulateQuads( raw, !mirrored ),
				_ => []
			};
			if ( triangles.Length == 0 ) continue;
			ValheimMaterialBinding material = materials is not null && submesh < materials.Count ? materials[submesh] : null;
			result.Add( new ValheimSubmeshData( triangles, material ) );
		}
		return result;
	}

	private static int[] ReverseTriangles( int[] source, bool reverse )
	{
		if ( source.Length % 3 != 0 ) throw new InvalidDataException( "Triangle index count is not divisible by three." );
		var result = source.ToArray();
		if ( reverse )
			for ( int i = 0; i < result.Length; i += 3 ) (result[i + 1], result[i + 2]) = (result[i + 2], result[i + 1]);
		return result;
	}

	private static int[] TriangulateQuads( int[] source, bool reverse )
	{
		if ( source.Length % 4 != 0 ) throw new InvalidDataException( "Quad index count is not divisible by four." );
		var result = new int[source.Length / 4 * 6];
		for ( int sourceIndex = 0, outputIndex = 0; sourceIndex < source.Length; sourceIndex += 4, outputIndex += 6 )
		{
			result[outputIndex + 0] = source[sourceIndex + 0];
			result[outputIndex + 1] = source[sourceIndex + (reverse ? 2 : 1)];
			result[outputIndex + 2] = source[sourceIndex + (reverse ? 1 : 2)];
			result[outputIndex + 3] = source[sourceIndex + 0];
			result[outputIndex + 4] = source[sourceIndex + (reverse ? 3 : 2)];
			result[outputIndex + 5] = source[sourceIndex + (reverse ? 2 : 3)];
		}
		return result;
	}

	private static Vector3 ReadVector3( ReadOnlySpan<byte> data, int vertex, Channel[] channels, Dictionary<int, int> streamOffsets, Dictionary<int, int> strides, int semantic, Vector3 fallback = default )
	{
		Vector4 value = ReadVector4( data, vertex, channels, streamOffsets, strides, semantic, new Vector4( fallback, 0 ) );
		return new Vector3( value.x, value.y, value.z );
	}

	private static Vector4 ReadVector4( ReadOnlySpan<byte> data, int vertex, Channel[] channels, Dictionary<int, int> streamOffsets, Dictionary<int, int> strides, int semantic, Vector4 fallback )
	{
		if ( semantic < 0 || semantic >= channels.Length ) return fallback;
		Channel channel = channels[semantic];
		if ( channel.Dimension <= 0 || !streamOffsets.TryGetValue( channel.Stream, out int streamOffset ) || !strides.TryGetValue( channel.Stream, out int stride ) ) return fallback;
		int componentSize = FormatSize( channel.Format );
		int offset = checked(streamOffset + vertex * stride + channel.Offset);
		Span<float> components = stackalloc float[4] { fallback.x, fallback.y, fallback.z, fallback.w };
		for ( int i = 0; i < channel.Dimension; ++i ) components[i] = ReadComponent( data[(offset + i * componentSize)..], channel.Format );
		return new Vector4( components[0], components[1], components[2], components[3] );
	}

	private static float ReadComponent( ReadOnlySpan<byte> data, VertexFormat format ) => format switch
	{
		VertexFormat.Float32 => BitConverter.Int32BitsToSingle( BinaryPrimitives.ReadInt32LittleEndian( data ) ),
		VertexFormat.Float16 => (float)BitConverter.UInt16BitsToHalf( BinaryPrimitives.ReadUInt16LittleEndian( data ) ),
		VertexFormat.UNorm8 => data[0] / 255.0f,
		VertexFormat.SNorm8 => Math.Max( -1.0f, (sbyte)data[0] / 127.0f ),
		VertexFormat.UNorm16 => BinaryPrimitives.ReadUInt16LittleEndian( data ) / 65535.0f,
		VertexFormat.SNorm16 => Math.Max( -1.0f, BinaryPrimitives.ReadInt16LittleEndian( data ) / 32767.0f ),
		VertexFormat.UInt8 => data[0],
		VertexFormat.SInt8 => (sbyte)data[0],
		VertexFormat.UInt16 => BinaryPrimitives.ReadUInt16LittleEndian( data ),
		VertexFormat.SInt16 => BinaryPrimitives.ReadInt16LittleEndian( data ),
		VertexFormat.UInt32 => BinaryPrimitives.ReadUInt32LittleEndian( data ),
		VertexFormat.SInt32 => BinaryPrimitives.ReadInt32LittleEndian( data ),
		_ => throw new NotSupportedException( $"Mesh vertex format {(int)format} is unsupported." )
	};

	private static int FormatSize( VertexFormat format ) => format switch
	{
		VertexFormat.Float32 or VertexFormat.UInt32 or VertexFormat.SInt32 => 4,
		VertexFormat.Float16 or VertexFormat.UNorm16 or VertexFormat.SNorm16 or VertexFormat.UInt16 or VertexFormat.SInt16 => 2,
		VertexFormat.UNorm8 or VertexFormat.SNorm8 or VertexFormat.UInt8 or VertexFormat.SInt8 => 1,
		_ => throw new NotSupportedException( $"Mesh vertex format {(int)format} is unsupported." )
	};

	private static Color32 PackColor( Vector4 color ) => new( Byte( color.x ), Byte( color.y ), Byte( color.z ), Byte( color.w ) );

	private static Color32 PackWeights( Vector4 value )
	{
		Span<float> values = stackalloc float[4] { Math.Max( 0, value.x ), Math.Max( 0, value.y ), Math.Max( 0, value.z ), Math.Max( 0, value.w ) };
		float sum = values[0] + values[1] + values[2] + values[3];
		if ( sum <= 0 ) return new Color32( 255, 0, 0, 0 );
		Span<int> bytes = stackalloc int[4];
		int total = 0;
		int largest = 0;
		for ( int i = 0; i < 4; ++i )
		{
			if ( values[i] > values[largest] ) largest = i;
			bytes[i] = Math.Clamp( (int)MathF.Round( values[i] / sum * 255.0f ), 0, 255 );
			total += bytes[i];
		}
		bytes[largest] = Math.Clamp( bytes[largest] + 255 - total, 0, 255 );
		return new Color32( (byte)bytes[0], (byte)bytes[1], (byte)bytes[2], (byte)bytes[3] );
	}

	private static byte Byte( float value ) => (byte)Math.Clamp( (int)MathF.Round( value * 255.0f ), 0, 255 );
	private static int MapBone( int source, IReadOnlyList<int> remap ) => remap is null || source < 0 || source >= remap.Count ? Math.Clamp( source, 0, 255 ) : Math.Clamp( remap[source], 0, 255 );
	private static int Align( int value, int alignment ) => checked((value + alignment - 1) & ~(alignment - 1));

	private static Dictionary<int, TypeTreeValue> Indexed( UnityFieldSet fields, string normalizedPath, string arrayPath )
	{
		var result = new Dictionary<int, TypeTreeValue>();
		foreach ( TypeTreeValueEntry entry in fields.Find( normalizedPath ) )
		{
			int index = UnityFieldSet.ArrayIndex( entry.Path, arrayPath );
			if ( index >= 0 ) result[index] = entry.Value;
		}
		return result;
	}

	private static ulong Unsigned( Dictionary<int, TypeTreeValue> values, int index )
	{
		if ( !values.TryGetValue( index, out TypeTreeValue value ) ) return 0;
		return value.Kind == TypeTreeValueKind.UnsignedInteger ? value.AsUInt64() : checked((ulong)value.AsInt64());
	}

	private static long Signed( Dictionary<int, TypeTreeValue> values, int index )
	{
		if ( !values.TryGetValue( index, out TypeTreeValue value ) ) return 0;
		return value.Kind == TypeTreeValueKind.SignedInteger ? value.AsInt64() : checked((long)value.AsUInt64());
	}

	private static float Float( Dictionary<int, TypeTreeValue> values, int index )
	{
		if ( !values.TryGetValue( index, out TypeTreeValue value ) ) return 0;
		return value.Kind switch
		{
			TypeTreeValueKind.FloatingPoint => checked((float)value.AsDouble()),
			TypeTreeValueKind.SignedInteger => value.AsInt64(),
			TypeTreeValueKind.UnsignedInteger => value.AsUInt64(),
			_ => 0
		};
	}

	private readonly record struct Channel( int Stream, int Offset, VertexFormat Format, int Dimension );
	private enum VertexFormat { Float32, Float16, UNorm8, SNorm8, UNorm16, SNorm16, UInt8, SInt8, UInt16, SInt16, UInt32, SInt32 }
}
