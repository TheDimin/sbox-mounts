using Sandbox.Mounting.Valheim.Unity;
using Sandbox.Mounting.Valheim.Unity.Serialized;

namespace Sandbox.Mounting.Valheim;

/// <summary>
/// Decodes Unity's runtime AnimationClip representation. Transform channels are flattened in
/// binding order across streamed, dense, then constant storage.
/// </summary>
internal static class ValheimAnimationClipDecoder
{
	public const int ClassId = 74;

	private const int TransformClassId = 4;
	private const int MaximumBindings = 8 * 1024;
	private const int MaximumScalarCurves = 64 * 1024;
	private const int MaximumSamples = 16 * 1024 * 1024;
	private const int MaximumStreamWords = 16 * 1024 * 1024;
	private const int MaximumFrames = 36_001;
	private const long MaximumFrameTransforms = 2_000_000;

	private const string Streamed = "m_MuscleClip.m_Clip.data.m_StreamedClip";
	private const string Dense = "m_MuscleClip.m_Clip.data.m_DenseClip";
	private const string Constant = "m_MuscleClip.m_Clip.data.m_ConstantClip";
	private const string Bindings = "m_ClipBindingConstant.genericBindings";

	public static ValheimAnimationData Decode(
		ValheimObjectHandle handle,
		IReadOnlyDictionary<uint, int> boneByPathHash,
		IReadOnlyList<ValheimBoneData> bones )
	{
		ArgumentNullException.ThrowIfNull( handle );
		ArgumentNullException.ThrowIfNull( boneByPathHash );
		ArgumentNullException.ThrowIfNull( bones );
		if ( handle.Info.ClassId != ClassId )
			throw new InvalidDataException( $"Object {handle.Info.PathId} is not an AnimationClip." );
		if ( bones.Count == 0 )
			throw new NotSupportedException( "AnimationClip has no compatible skeleton." );

		var fields = new UnityFieldSet( handle.ReadUntil(
			"m_HasGenericRootTransform",
			"m_Name", "m_SampleRate",
			"m_MuscleClip.m_StartTime", "m_MuscleClip.m_StopTime", "m_MuscleClip.m_LoopTime",
			$"{Streamed}.data[]", $"{Streamed}.curveCount", $"{Streamed}.discreteCurveCount",
			$"{Dense}.m_FrameCount", $"{Dense}.m_CurveCount", $"{Dense}.m_SampleRate", $"{Dense}.m_BeginTime", $"{Dense}.m_SampleArray[]",
			$"{Constant}.data[]",
			$"{Bindings}[].path", $"{Bindings}[].attribute", $"{Bindings}[].typeID", $"{Bindings}[].customType",
			$"{Bindings}[].isPPtrCurve", $"{Bindings}[].isIntCurve", $"{Bindings}[].isSerializeReferenceCurve" ) );

		float startTime = RequiredFloat( fields, "m_MuscleClip.m_StartTime" );
		float stopTime = RequiredFloat( fields, "m_MuscleClip.m_StopTime" );
		if ( stopTime < startTime )
			throw new InvalidDataException( $"AnimationClip stop time {stopTime} precedes start time {startTime}." );

		int streamedCurveCount = RequiredCount( fields, $"{Streamed}.curveCount", MaximumScalarCurves );
		int discreteCurveCount = RequiredCount( fields, $"{Streamed}.discreteCurveCount", streamedCurveCount );
		uint[] streamWords = ReadUInt32Array( fields, $"{Streamed}.data[]", $"{Streamed}.data", MaximumStreamWords );
		var streamed = new StreamedCurveSet( streamedCurveCount, discreteCurveCount, streamWords );

		int denseFrameCount = RequiredCount( fields, $"{Dense}.m_FrameCount", MaximumFrames );
		int denseCurveCount = RequiredCount( fields, $"{Dense}.m_CurveCount", MaximumScalarCurves );
		float denseSampleRate = RequiredFloat( fields, $"{Dense}.m_SampleRate" );
		float denseBeginTime = RequiredFloat( fields, $"{Dense}.m_BeginTime" );
		float[] denseSamples = ReadFloatArray( fields, $"{Dense}.m_SampleArray[]", $"{Dense}.m_SampleArray", MaximumSamples );
		long expectedDenseSamples = checked((long)denseFrameCount * denseCurveCount);
		if ( denseSamples.Length != expectedDenseSamples )
			throw new InvalidDataException( $"Dense clip has {denseSamples.Length} samples; expected {expectedDenseSamples}." );
		if ( denseCurveCount != 0 && (denseFrameCount == 0 || !float.IsFinite( denseSampleRate ) || denseSampleRate <= 0) )
			throw new InvalidDataException( "Dense clip has curves but no valid frames or sample rate." );

		float[] constants = ReadFloatArray( fields, $"{Constant}.data[]", $"{Constant}.data", MaximumSamples );
		int totalCurveCount = checked(streamedCurveCount + denseCurveCount + constants.Length);
		if ( totalCurveCount == 0 || totalCurveCount > MaximumScalarCurves )
			throw new NotSupportedException( "AnimationClip has no supported runtime curve data." );

		Binding[] bindings = ReadBindings( fields, totalCurveCount );
		var sampler = new ScalarSampler(
			streamed,
			denseFrameCount,
			denseCurveCount,
			denseSampleRate,
			denseBeginTime,
			denseSamples,
			constants );

		float sourceRate = RequiredFloat( fields, "m_SampleRate" );
		if ( !float.IsFinite( sourceRate ) || sourceRate <= 0 ) sourceRate = denseSampleRate > 0 ? denseSampleRate : 30.0f;
		float outputRate = Math.Clamp( sourceRate, 1.0f, 60.0f );
		float duration = stopTime - startTime;
		if ( !float.IsFinite( duration ) || duration > 600.0f )
			throw new InvalidDataException( $"AnimationClip duration {duration} is outside the supported range." );

		int intervals = duration <= 0 ? 0 : checked((int)MathF.Ceiling( Math.Max( 0, duration * outputRate - 0.0001f ) ));
		int frameCount = checked(intervals + 1);
		if ( frameCount > MaximumFrames || (long)frameCount * bones.Count > MaximumFrameTransforms )
			throw new InvalidDataException( $"AnimationClip would create {frameCount} frames across {bones.Count} bones." );

		Transform[] bindPose = bones.Select( static bone => new Transform( bone.Position, bone.Rotation, bone.Scale ) ).ToArray();
		var frames = new Transform[frameCount][];
		int mappedBindings = 0;
		Span<float> values = stackalloc float[4];

		for ( int frameIndex = 0; frameIndex < frameCount; ++frameIndex )
		{
			float time = frameIndex == intervals ? stopTime : startTime + frameIndex / outputRate;
			Transform[] frame = bindPose.ToArray();
			foreach ( Binding binding in bindings )
			{
				if ( !binding.IsTransform || !boneByPathHash.TryGetValue( binding.PathHash, out int boneIndex ) || boneIndex < 0 || boneIndex >= frame.Length )
					continue;

				for ( int component = 0; component < binding.ComponentCount; ++component )
					values[component] = sampler.Evaluate( binding.FirstCurve + component, time );

				ApplyTransformBinding( ref frame[boneIndex], binding.Attribute, values );
				if ( frameIndex == 0 ) ++mappedBindings;
			}
			frames[frameIndex] = frame;
		}

		if ( mappedBindings == 0 )
			throw new NotSupportedException( "AnimationClip has no unambiguous transform bindings for this skeleton." );

		return new ValheimAnimationData
		{
			Name = fields.String( "m_Name", $"animation_{handle.Info.PathId}" ),
			FrameRate = outputRate,
			Looping = fields.Boolean( "m_MuscleClip.m_LoopTime" ),
			Frames = frames
		};
	}

	private static Binding[] ReadBindings( UnityFieldSet fields, int totalCurveCount )
	{
		Dictionary<int, TypeTreeValue> paths = fields.Indexed( $"{Bindings}[].path", Bindings );
		Dictionary<int, TypeTreeValue> attributes = fields.Indexed( $"{Bindings}[].attribute", Bindings );
		Dictionary<int, TypeTreeValue> typeIds = fields.Indexed( $"{Bindings}[].typeID", Bindings );
		Dictionary<int, TypeTreeValue> customTypes = fields.Indexed( $"{Bindings}[].customType", Bindings );
		Dictionary<int, TypeTreeValue> pointerFlags = fields.Indexed( $"{Bindings}[].isPPtrCurve", Bindings );
		Dictionary<int, TypeTreeValue> integerFlags = fields.Indexed( $"{Bindings}[].isIntCurve", Bindings );
		Dictionary<int, TypeTreeValue> referenceFlags = fields.Indexed( $"{Bindings}[].isSerializeReferenceCurve", Bindings );

		if ( paths.Count == 0 || paths.Count > MaximumBindings )
			throw new InvalidDataException( $"AnimationClip has invalid binding count {paths.Count}." );
		int count = checked(paths.Keys.Max() + 1);
		if ( count != paths.Count ) throw new InvalidDataException( "AnimationClip binding indexes are not contiguous." );

		var result = new Binding[count];
		int firstCurve = 0;
		for ( int i = 0; i < count; ++i )
		{
			uint pathHash = ReadUInt32( paths, i, "path" );
			uint attribute = ReadUInt32( attributes, i, "attribute" );
			int typeId = ReadInt32( typeIds, i, "typeID" );
			uint customType = ReadUInt32( customTypes, i, "customType" );
			bool pointer = ReadUInt32( pointerFlags, i, "isPPtrCurve" ) != 0;
			bool integer = ReadUInt32( integerFlags, i, "isIntCurve" ) != 0;
			bool serializeReference = referenceFlags.Count != 0 && ReadUInt32( referenceFlags, i, "isSerializeReferenceCurve" ) != 0;
			int componentCount = BindingComponentCount( typeId, attribute, pointer, integer, serializeReference );
			bool transform = typeId == TransformClassId && customType == 0 && !pointer && !integer && !serializeReference && attribute is >= 1 and <= 4;
			result[i] = new Binding( pathHash, attribute, firstCurve, componentCount, transform );
			firstCurve = checked(firstCurve + componentCount);
		}

		if ( firstCurve != totalCurveCount )
			throw new NotSupportedException( $"AnimationClip bindings describe {firstCurve} scalar curves, but storage contains {totalCurveCount}." );
		return result;
	}

	private static int BindingComponentCount( int typeId, uint attribute, bool pointer, bool integer, bool serializeReference )
	{
		if ( pointer || integer || serializeReference || typeId != TransformClassId ) return 1;
		return attribute switch
		{
			1 => 3,
			2 => 4,
			3 or 4 => 3,
			_ => 1
		};
	}

	private static void ApplyTransformBinding( ref Transform transform, uint attribute, ReadOnlySpan<float> values )
	{
		foreach ( float value in values )
			if ( !float.IsFinite( value ) ) throw new InvalidDataException( "AnimationClip produced a non-finite transform value." );

		switch ( attribute )
		{
			case 1:
				transform.Position = UnitySpace.Position( new Vector3( values[0], values[1], values[2] ) );
				break;
			case 2:
				transform.Rotation = ConvertQuaternion( values[0], values[1], values[2], values[3] );
				break;
			case 3:
				transform.Scale = UnitySpace.Scale( new Vector3( values[0], values[1], values[2] ) );
				break;
			case 4:
				transform.Rotation = ConvertEulerZxy( values[0], values[1], values[2] );
				break;
		}
	}

	private static Rotation ConvertQuaternion( float x, float y, float z, float w )
	{
		float lengthSquared = x * x + y * y + z * z + w * w;
		if ( !float.IsFinite( lengthSquared ) || lengthSquared < 1e-12f )
			throw new InvalidDataException( "AnimationClip contains an invalid quaternion." );
		return UnitySpace.Rotation( new Rotation( x, y, z, w ).Normal ).Normal;
	}

	private static Rotation ConvertEulerZxy( float x, float y, float z )
	{
		const float DegreesToRadians = MathF.PI / 180.0f;
		var qx = System.Numerics.Quaternion.CreateFromAxisAngle( System.Numerics.Vector3.UnitX, x * DegreesToRadians );
		var qy = System.Numerics.Quaternion.CreateFromAxisAngle( System.Numerics.Vector3.UnitY, y * DegreesToRadians );
		var qz = System.Numerics.Quaternion.CreateFromAxisAngle( System.Numerics.Vector3.UnitZ, z * DegreesToRadians );
		System.Numerics.Quaternion value = System.Numerics.Quaternion.Normalize( qy * qx * qz );
		return UnitySpace.Rotation( new Rotation( value.X, value.Y, value.Z, value.W ) ).Normal;
	}

	private static int RequiredCount( UnityFieldSet fields, string path, int maximum )
	{
		if ( !fields.Has( path ) ) throw new InvalidDataException( $"AnimationClip is missing '{path}'." );
		long value = fields.Integer( path, -1 );
		if ( value < 0 || value > maximum ) throw new InvalidDataException( $"AnimationClip field '{path}' has invalid count {value}." );
		return (int)value;
	}

	private static float RequiredFloat( UnityFieldSet fields, string path )
	{
		if ( !fields.Has( path ) ) throw new InvalidDataException( $"AnimationClip is missing '{path}'." );
		float value = fields.Float( path, float.NaN );
		if ( !float.IsFinite( value ) ) throw new InvalidDataException( $"AnimationClip field '{path}' is not finite." );
		return value;
	}

	private static float[] ReadFloatArray( UnityFieldSet fields, string normalizedPath, string arrayPath, int maximum )
	{
		TypeTreeValueEntry[] entries = OrderedArray( fields, normalizedPath, arrayPath, maximum );
		var result = new float[entries.Length];
		for ( int i = 0; i < result.Length; ++i )
		{
			if ( entries[i].Value.Kind != TypeTreeValueKind.FloatingPoint ) throw new InvalidDataException( $"AnimationClip array '{arrayPath}' is not floating point." );
			result[i] = checked((float)entries[i].Value.AsDouble());
			if ( !float.IsFinite( result[i] ) ) throw new InvalidDataException( $"AnimationClip array '{arrayPath}' contains a non-finite value." );
		}
		return result;
	}

	private static uint[] ReadUInt32Array( UnityFieldSet fields, string normalizedPath, string arrayPath, int maximum )
	{
		TypeTreeValueEntry[] entries = OrderedArray( fields, normalizedPath, arrayPath, maximum );
		var result = new uint[entries.Length];
		for ( int i = 0; i < result.Length; ++i )
		{
			ulong value = entries[i].Value.Kind switch
			{
				TypeTreeValueKind.UnsignedInteger => entries[i].Value.AsUInt64(),
				TypeTreeValueKind.SignedInteger when entries[i].Value.AsInt64() >= 0 => (ulong)entries[i].Value.AsInt64(),
				_ => throw new InvalidDataException( $"AnimationClip array '{arrayPath}' is not UInt32." )
			};
			if ( value > uint.MaxValue ) throw new InvalidDataException( $"AnimationClip array '{arrayPath}' contains a value outside UInt32." );
			result[i] = (uint)value;
		}
		return result;
	}

	private static TypeTreeValueEntry[] OrderedArray( UnityFieldSet fields, string normalizedPath, string arrayPath, int maximum )
	{
		TypeTreeValueEntry[] entries = fields.Find( normalizedPath )
			.OrderBy( x => UnityFieldSet.ArrayIndex( x.Path, arrayPath ) )
			.ToArray();
		if ( entries.Length > maximum ) throw new InvalidDataException( $"AnimationClip array '{arrayPath}' exceeds {maximum} elements." );
		for ( int i = 0; i < entries.Length; ++i )
			if ( UnityFieldSet.ArrayIndex( entries[i].Path, arrayPath ) != i ) throw new InvalidDataException( $"AnimationClip array '{arrayPath}' indexes are not contiguous." );
		return entries;
	}

	private static uint ReadUInt32( IReadOnlyDictionary<int, TypeTreeValue> values, int index, string field )
	{
		if ( !values.TryGetValue( index, out TypeTreeValue value ) ) throw new InvalidDataException( $"AnimationClip binding {index} is missing '{field}'." );
		ulong result = value.Kind switch
		{
			TypeTreeValueKind.UnsignedInteger => value.AsUInt64(),
			TypeTreeValueKind.SignedInteger when value.AsInt64() >= 0 => (ulong)value.AsInt64(),
			_ => throw new InvalidDataException( $"AnimationClip binding field '{field}' is not an unsigned integer." )
		};
		if ( result > uint.MaxValue ) throw new InvalidDataException( $"AnimationClip binding field '{field}' exceeds UInt32." );
		return (uint)result;
	}

	private static int ReadInt32( IReadOnlyDictionary<int, TypeTreeValue> values, int index, string field )
	{
		if ( !values.TryGetValue( index, out TypeTreeValue value ) ) throw new InvalidDataException( $"AnimationClip binding {index} is missing '{field}'." );
		long result = value.Kind switch
		{
			TypeTreeValueKind.SignedInteger => value.AsInt64(),
			TypeTreeValueKind.UnsignedInteger when value.AsUInt64() <= int.MaxValue => (long)value.AsUInt64(),
			_ => throw new InvalidDataException( $"AnimationClip binding field '{field}' is not Int32." )
		};
		if ( result is < int.MinValue or > int.MaxValue ) throw new InvalidDataException( $"AnimationClip binding field '{field}' exceeds Int32." );
		return (int)result;
	}

	private readonly record struct Binding( uint PathHash, uint Attribute, int FirstCurve, int ComponentCount, bool IsTransform );

	private readonly record struct StreamedSegment( float Time, float A, float B, float C, float D );

	private sealed class StreamedCurveSet
	{
		private readonly StreamedSegment[][] _curves;

		public int Count => _curves.Length;

		public StreamedCurveSet( int curveCount, int discreteCurveCount, ReadOnlySpan<uint> words )
		{
			if ( curveCount < 0 || discreteCurveCount < 0 || discreteCurveCount > curveCount )
				throw new InvalidDataException( "Streamed clip has invalid curve counts." );
			var curves = new List<StreamedSegment>[curveCount];
			for ( int i = 0; i < curves.Length; ++i ) curves[i] = [];

			int cursor = 0;
			float previousTime = float.NegativeInfinity;
			while ( cursor < words.Length )
			{
				if ( words.Length - cursor < 2 ) throw new InvalidDataException( "Streamed clip has a truncated frame header." );
				float time = BitConverter.Int32BitsToSingle( unchecked((int)words[cursor++]) );
				uint rawKeyCount = words[cursor++];
				if ( rawKeyCount > MaximumScalarCurves || rawKeyCount > (words.Length - cursor) / 5 )
					throw new InvalidDataException( $"Streamed clip frame has invalid key count {rawKeyCount}." );
				if ( float.IsNaN( time ) || time < previousTime ) throw new InvalidDataException( "Streamed clip frame times are invalid or unordered." );
				previousTime = time;

				for ( int key = 0; key < rawKeyCount; ++key )
				{
					uint curve = words[cursor++];
					if ( curve >= curveCount ) throw new InvalidDataException( $"Streamed clip key references curve {curve} of {curveCount}." );
					float a = ReadWordFloat( words[cursor++] );
					float b = ReadWordFloat( words[cursor++] );
					float c = ReadWordFloat( words[cursor++] );
					float d = ReadWordFloat( words[cursor++] );
					curves[curve].Add( new StreamedSegment( time, a, b, c, d ) );
				}
			}

			_curves = new StreamedSegment[curves.Length][];
			for ( int i = 0; i < curves.Length; ++i )
			{
				if ( curves[i].Count == 0 ) throw new InvalidDataException( $"Streamed clip curve {i} has no keys." );
				_curves[i] = [.. curves[i]];
			}
		}

		public float Evaluate( int curve, float time )
		{
			if ( curve < 0 || curve >= _curves.Length ) throw new ArgumentOutOfRangeException( nameof(curve) );
			ReadOnlySpan<StreamedSegment> segments = _curves[curve];
			int low = 0;
			int high = segments.Length - 1;
			while ( low <= high )
			{
				int middle = low + ((high - low) >> 1);
				if ( segments[middle].Time <= time ) low = middle + 1;
				else high = middle - 1;
			}
			StreamedSegment segment = segments[Math.Max( 0, high )];
			if ( MathF.Abs( segment.Time ) > 1e30f ) return segment.D;
			float delta = time - segment.Time;
			float value = ((segment.A * delta + segment.B) * delta + segment.C) * delta + segment.D;
			if ( !float.IsFinite( value ) ) throw new InvalidDataException( "Streamed clip evaluated to a non-finite value." );
			return value;
		}

		private static float ReadWordFloat( uint word )
		{
			float value = BitConverter.Int32BitsToSingle( unchecked((int)word) );
			if ( !float.IsFinite( value ) ) throw new InvalidDataException( "Streamed clip contains a non-finite coefficient." );
			return value;
		}
	}

	private sealed class ScalarSampler
	{
		private readonly StreamedCurveSet _streamed;
		private readonly int _denseFrameCount;
		private readonly int _denseCurveCount;
		private readonly float _denseSampleRate;
		private readonly float _denseBeginTime;
		private readonly float[] _denseSamples;
		private readonly float[] _constants;

		public ScalarSampler(
			StreamedCurveSet streamed,
			int denseFrameCount,
			int denseCurveCount,
			float denseSampleRate,
			float denseBeginTime,
			float[] denseSamples,
			float[] constants )
		{
			_streamed = streamed;
			_denseFrameCount = denseFrameCount;
			_denseCurveCount = denseCurveCount;
			_denseSampleRate = denseSampleRate;
			_denseBeginTime = denseBeginTime;
			_denseSamples = denseSamples;
			_constants = constants;
		}

		public float Evaluate( int curve, float time )
		{
			if ( curve < _streamed.Count ) return _streamed.Evaluate( curve, time );
			curve -= _streamed.Count;
			if ( curve < _denseCurveCount ) return EvaluateDense( curve, time );
			curve -= _denseCurveCount;
			if ( curve < 0 || curve >= _constants.Length ) throw new InvalidDataException( "AnimationClip curve index exceeds storage." );
			return _constants[curve];
		}

		private float EvaluateDense( int curve, float time )
		{
			float sample = Math.Clamp( (time - _denseBeginTime) * _denseSampleRate, 0, _denseFrameCount - 1 );
			int firstFrame = Math.Clamp( (int)MathF.Floor( sample ), 0, _denseFrameCount - 1 );
			int secondFrame = Math.Min( firstFrame + 1, _denseFrameCount - 1 );
			float fraction = sample - firstFrame;
			float first = _denseSamples[firstFrame * _denseCurveCount + curve];
			float second = _denseSamples[secondFrame * _denseCurveCount + curve];
			return first + (second - first) * fraction;
		}
	}
}

internal static class UnityAnimationPathHash
{
	private const uint Polynomial = 0xEDB88320;

	public static uint Compute( string path )
	{
		ArgumentNullException.ThrowIfNull( path );
		uint value = uint.MaxValue;
		foreach ( byte character in Encoding.UTF8.GetBytes( path ) )
		{
			value ^= character;
			for ( int bit = 0; bit < 8; ++bit ) value = (value & 1) != 0 ? Polynomial ^ (value >> 1) : value >> 1;
		}
		return ~value;
	}
}
