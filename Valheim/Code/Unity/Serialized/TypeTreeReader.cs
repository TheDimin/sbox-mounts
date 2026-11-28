#nullable enable

namespace Sandbox.Mounting.Valheim.Unity.Serialized;

internal enum TypeTreeValueKind
{
	Boolean,
	SignedInteger,
	UnsignedInteger,
	FloatingPoint,
	String,
	Bytes,
	Pointer
}

internal readonly record struct TypeTreeValue( TypeTreeValueKind Kind, object Value )
{
	public bool AsBoolean() => Kind == TypeTreeValueKind.Boolean ? (bool)Value : throw WrongKind();
	public long AsInt64() => Kind == TypeTreeValueKind.SignedInteger ? (long)Value : throw WrongKind();
	public ulong AsUInt64() => Kind == TypeTreeValueKind.UnsignedInteger ? (ulong)Value : throw WrongKind();
	public double AsDouble() => Kind == TypeTreeValueKind.FloatingPoint ? (double)Value : throw WrongKind();
	public string AsString() => Kind == TypeTreeValueKind.String ? (string)Value : throw WrongKind();
	public byte[] AsBytes() => Kind == TypeTreeValueKind.Bytes ? (byte[])Value : throw WrongKind();
	public PPtr AsPPtr() => Kind == TypeTreeValueKind.Pointer ? (PPtr)Value : throw WrongKind();

	private InvalidOperationException WrongKind() => new( $"Cannot access a {Kind} type-tree value using the requested representation." );
}

internal sealed record TypeTreeValueEntry(
	string Path,
	string NormalizedPath,
	TypeTreeField Field,
	TypeTreeValue Value );

internal sealed class TypeTreeReadResult
{
	private readonly TypeTreeValueEntry[] _entries;

	public IReadOnlyList<TypeTreeValueEntry> Entries => _entries;

	internal TypeTreeReadResult( IEnumerable<TypeTreeValueEntry> entries )
	{
		_entries = [.. entries];
	}

	public IEnumerable<TypeTreeValueEntry> Find( string path )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( path );
		return _entries.Where( x => string.Equals( x.Path, path, StringComparison.Ordinal ) || string.Equals( x.NormalizedPath, path, StringComparison.Ordinal ) );
	}

	public bool TryGetFirst( string path, out TypeTreeValue value )
	{
		foreach ( var entry in Find( path ) )
		{
			value = entry.Value;
			return true;
		}

		value = default;
		return false;
	}

	public TypeTreeValue GetFirst( string path ) => TryGetFirst( path, out var value )
		? value
		: throw new KeyNotFoundException( $"Selected type-tree value '{path}' was not present." );
}

internal enum TypeTreeVisitAction
{
	Skip,
	Descend,
	Capture
}

internal sealed record TypeTreeVisit(
	string Path,
	string NormalizedPath,
	TypeTreeField Field,
	int Depth,
	int? ArrayIndex );

internal sealed record TypeTreeReadLimits(
	int MaximumArrayLength = 512 * 1024 * 1024,
	int MaximumStringByteCount = 64 * 1024 * 1024,
	int MaximumCapturedByteCount = 512 * 1024 * 1024,
	long MaximumVisitedArrayElements = 64_000_000 );

/// <summary>
/// Selectively walks a serialized object using its embedded type tree. Unselected values are
/// consumed without materialization; every read and skip remains bounded by the object window.
/// Array paths use <c>[]</c>, for example <c>m_Container[].second.asset</c>.
/// </summary>
internal static class TypeTreeReader
{
	public static TypeTreeReadResult ReadSelected(
		SerializedEndianReader reader,
		SerializedType type,
		IEnumerable<string> fieldPaths,
		TypeTreeReadLimits? limits = null )
	{
		ArgumentNullException.ThrowIfNull( reader );
		ArgumentNullException.ThrowIfNull( type );
		ArgumentNullException.ThrowIfNull( fieldPaths );

		var paths = fieldPaths.Distinct( StringComparer.Ordinal ).ToArray();
		if ( paths.Any( string.IsNullOrWhiteSpace ) )
			throw new ArgumentException( "Selected type-tree paths cannot be empty.", nameof(fieldPaths) );

		var entries = new List<TypeTreeValueEntry>();
		Walk(
			reader,
			type,
			visit => Select( visit, paths ),
			entry => entries.Add( entry ),
			limits );

		return new TypeTreeReadResult( entries );
	}

	/// <summary>
	/// Reads selected fields and stops immediately after a known sentinel field. This is useful for
	/// forward-compatible prefixes of large Unity objects whose trailing implementation data is not needed.
	/// </summary>
	public static TypeTreeReadResult ReadSelectedUntil(
		SerializedEndianReader reader,
		SerializedType type,
		IEnumerable<string> fieldPaths,
		string stopAfterPath,
		TypeTreeReadLimits? limits = null )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( stopAfterPath );
		var paths = fieldPaths.Append( stopAfterPath ).Distinct( StringComparer.Ordinal ).ToArray();
		var entries = new List<TypeTreeValueEntry>();
		try
		{
			Walk(
				reader,
				type,
				visit => Select( visit, paths ),
				entry =>
				{
					entries.Add( entry );
					if ( string.Equals( entry.Path, stopAfterPath, StringComparison.Ordinal ) || string.Equals( entry.NormalizedPath, stopAfterPath, StringComparison.Ordinal ) )
						throw StopReadingException.Instance;
				},
				limits );
		}
		catch ( StopReadingException )
		{
			return new TypeTreeReadResult( entries );
		}
		throw new KeyNotFoundException( $"Type-tree sentinel field '{stopAfterPath}' was not present." );
	}

	public static void Walk(
		SerializedEndianReader reader,
		SerializedType type,
		Func<TypeTreeVisit, TypeTreeVisitAction> selector,
		Action<TypeTreeValueEntry>? valueSink = null,
		TypeTreeReadLimits? limits = null )
	{
		ArgumentNullException.ThrowIfNull( reader );
		ArgumentNullException.ThrowIfNull( type );
		ArgumentNullException.ThrowIfNull( selector );

		var root = type.TypeTree?.Root ?? throw new InvalidDataException( $"Serialized class {type.ClassId} has no embedded type tree." );
		var state = new WalkState( selector, valueSink, limits ?? new TypeTreeReadLimits() );
		ReadField( reader, root, string.Empty, string.Empty, 0, null, TypeTreeVisitAction.Descend, state, true );
	}

	private static TypeTreeVisitAction Select( TypeTreeVisit visit, string[] paths )
	{
		bool descendant = false;
		foreach ( var selected in paths )
		{
			if ( string.Equals( selected, visit.Path, StringComparison.Ordinal ) || string.Equals( selected, visit.NormalizedPath, StringComparison.Ordinal ) )
				return TypeTreeVisitAction.Capture;

			descendant |= IsDescendant( selected, visit.Path ) || IsDescendant( selected, visit.NormalizedPath );
		}

		return descendant ? TypeTreeVisitAction.Descend : TypeTreeVisitAction.Skip;
	}

	private static bool IsDescendant( string path, string parent )
	{
		if ( parent.Length == 0 )
			return path.Length != 0;

		return path.Length > parent.Length &&
			path.StartsWith( parent, StringComparison.Ordinal ) &&
			(path[parent.Length] == '.' || path[parent.Length] == '[');
	}

	private static void ReadField(
		SerializedEndianReader reader,
		TypeTreeField field,
		string path,
		string normalizedPath,
		int depth,
		int? arrayIndex,
		TypeTreeVisitAction action,
		WalkState state,
		bool isRoot = false )
	{
		if ( depth > 127 )
			throw new InvalidDataException( "Serialized object exceeds the type-tree nesting limit." );

		var visit = new TypeTreeVisit( path, normalizedPath, field, depth, arrayIndex );

		if ( action == TypeTreeVisitAction.Capture && IsPPtr( field ) )
		{
			var pointer = reader.ReadPPtr();
			state.Emit( visit, new TypeTreeValue( TypeTreeValueKind.Pointer, pointer ) );
			AlignIfNeeded( reader, field );
			return;
		}

		if ( string.Equals( field.TypeName, "string", StringComparison.Ordinal ) )
		{
			var length = reader.ReadInt32();
			ValidateBlobLength( length, state.Limits.MaximumStringByteCount, reader, "string" );
			if ( action == TypeTreeVisitAction.Capture )
			{
				var bytes = reader.ReadBytes( length );
				state.CaptureBytes( length );
				string value;
				try
				{
					value = new UTF8Encoding( false, true ).GetString( bytes );
				}
				catch ( DecoderFallbackException exception )
				{
					throw new InvalidDataException( $"Serialized string '{path}' contains invalid UTF-8.", exception );
				}

				state.Emit( visit, new TypeTreeValue( TypeTreeValueKind.String, value ) );
			}
			else
			{
				reader.Skip( length );
			}

			reader.Align();
			return;
		}

		if ( field.IsArray )
		{
			ReadArray( reader, field, visit, action, state );
			return;
		}

		if ( TryGetPrimitive( field.TypeName, out var primitive ) && field.Children.Count == 0 )
		{
			if ( action == TypeTreeVisitAction.Capture )
				state.Emit( visit, ReadPrimitive( reader, primitive ) );
			else
				reader.Skip( PrimitiveSize( primitive ) );

			AlignIfNeeded( reader, field );
			return;
		}

		if ( field.Children.Count == 0 )
		{
			if ( field.ByteSize < 0 )
				throw new InvalidDataException( $"Cannot skip variable-size leaf '{path}' of type '{field.TypeName}'." );

			reader.Skip( field.ByteSize );
			AlignIfNeeded( reader, field );
			return;
		}

		foreach ( var child in field.Children )
		{
			var syntheticArray = child.IsArray && string.Equals( child.Name, "Array", StringComparison.Ordinal );
			var childPath = syntheticArray || isRoot && path.Length == 0 && child.Name.Length == 0
				? path
				: AppendPath( path, child.Name );
			var childNormalizedPath = syntheticArray
				? normalizedPath
				: AppendPath( normalizedPath, child.Name );

			var childVisit = new TypeTreeVisit( childPath, childNormalizedPath, child, depth + 1, null );
			var childAction = action == TypeTreeVisitAction.Skip ? TypeTreeVisitAction.Skip : state.Selector( childVisit );
			ReadField( reader, child, childPath, childNormalizedPath, depth + 1, null, childAction, state );
		}

		AlignIfNeeded( reader, field );
	}

	private static void ReadArray(
		SerializedEndianReader reader,
		TypeTreeField field,
		TypeTreeVisit visit,
		TypeTreeVisitAction action,
		WalkState state )
	{
		if ( field.Children.Count != 2 )
			throw new InvalidDataException( $"Array '{visit.Path}' has {field.Children.Count} children instead of size and data." );

		var sizeField = field.Children[0];
		int count;
		if ( sizeField.TypeName is "int" or "SInt32" )
		{
			count = reader.ReadInt32();
		}
		else if ( sizeField.TypeName is "unsigned int" or "UInt32" )
		{
			var unsignedCount = reader.ReadUInt32();
			if ( unsignedCount > int.MaxValue )
				throw new InvalidDataException( $"Array '{visit.Path}' count {unsignedCount} exceeds Int32.MaxValue." );
			count = (int)unsignedCount;
		}
		else
		{
			throw new InvalidDataException( $"Array '{visit.Path}' has unsupported size type '{sizeField.TypeName}'." );
		}

		if ( count < 0 || count > state.Limits.MaximumArrayLength )
			throw new InvalidDataException( $"Array '{visit.Path}' has invalid count {count}." );

		var element = field.Children[1];
		if ( IsByteElement( element ) && action == TypeTreeVisitAction.Capture )
		{
			ValidateBlobLength( count, state.Limits.MaximumCapturedByteCount, reader, "byte array" );
			state.CaptureBytes( count );
			state.Emit( visit, new TypeTreeValue( TypeTreeValueKind.Bytes, reader.ReadBytes( count ) ) );
		}
		else if ( IsByteElement( element ) && action == TypeTreeVisitAction.Skip )
		{
			if ( count > reader.Remaining )
				throw new EndOfStreamException( $"Serialized byte array '{visit.Path}' exceeds the remaining object data." );
			reader.Skip( count );
		}
		else
		{
			state.VisitElements( count );
			for ( int i = 0; i < count; ++i )
			{
				var elementPath = $"{visit.Path}[{i}]";
				var normalized = $"{visit.NormalizedPath}[]";
				var elementVisit = new TypeTreeVisit( elementPath, normalized, element, visit.Depth + 1, i );
				var elementAction = action == TypeTreeVisitAction.Skip ? TypeTreeVisitAction.Skip : state.Selector( elementVisit );
				ReadField( reader, element, elementPath, normalized, visit.Depth + 1, i, elementAction, state );
			}
		}

		AlignIfNeeded( reader, field );
	}

	private static TypeTreeValue ReadPrimitive( SerializedEndianReader reader, PrimitiveKind primitive ) => primitive switch
	{
		PrimitiveKind.Boolean => new TypeTreeValue( TypeTreeValueKind.Boolean, reader.ReadBoolean() ),
		PrimitiveKind.Int8 => new TypeTreeValue( TypeTreeValueKind.SignedInteger, (long)reader.ReadSByte() ),
		PrimitiveKind.UInt8 => new TypeTreeValue( TypeTreeValueKind.UnsignedInteger, (ulong)reader.ReadByte() ),
		PrimitiveKind.Int16 => new TypeTreeValue( TypeTreeValueKind.SignedInteger, (long)reader.ReadInt16() ),
		PrimitiveKind.UInt16 => new TypeTreeValue( TypeTreeValueKind.UnsignedInteger, (ulong)reader.ReadUInt16() ),
		PrimitiveKind.Int32 => new TypeTreeValue( TypeTreeValueKind.SignedInteger, (long)reader.ReadInt32() ),
		PrimitiveKind.UInt32 => new TypeTreeValue( TypeTreeValueKind.UnsignedInteger, (ulong)reader.ReadUInt32() ),
		PrimitiveKind.Int64 => new TypeTreeValue( TypeTreeValueKind.SignedInteger, reader.ReadInt64() ),
		PrimitiveKind.UInt64 => new TypeTreeValue( TypeTreeValueKind.UnsignedInteger, reader.ReadUInt64() ),
		PrimitiveKind.Float => new TypeTreeValue( TypeTreeValueKind.FloatingPoint, (double)reader.ReadSingle() ),
		PrimitiveKind.Double => new TypeTreeValue( TypeTreeValueKind.FloatingPoint, reader.ReadDouble() ),
		_ => throw new ArgumentOutOfRangeException( nameof(primitive) )
	};

	private static int PrimitiveSize( PrimitiveKind primitive ) => primitive switch
	{
		PrimitiveKind.Boolean or PrimitiveKind.Int8 or PrimitiveKind.UInt8 => 1,
		PrimitiveKind.Int16 or PrimitiveKind.UInt16 => 2,
		PrimitiveKind.Int32 or PrimitiveKind.UInt32 or PrimitiveKind.Float => 4,
		PrimitiveKind.Int64 or PrimitiveKind.UInt64 or PrimitiveKind.Double => 8,
		_ => throw new ArgumentOutOfRangeException( nameof(primitive) )
	};

	private static bool TryGetPrimitive( string typeName, out PrimitiveKind primitive )
	{
		primitive = typeName switch
		{
			"bool" => PrimitiveKind.Boolean,
			"SInt8" or "char" => PrimitiveKind.Int8,
			"UInt8" or "unsigned char" => PrimitiveKind.UInt8,
			"SInt16" or "short" => PrimitiveKind.Int16,
			"UInt16" or "unsigned short" => PrimitiveKind.UInt16,
			"SInt32" or "int" or "Type*" => PrimitiveKind.Int32,
			"UInt32" or "unsigned int" => PrimitiveKind.UInt32,
			"SInt64" or "long" or "long long" => PrimitiveKind.Int64,
			"UInt64" or "unsigned long long" or "FileSize" => PrimitiveKind.UInt64,
			"float" => PrimitiveKind.Float,
			"double" => PrimitiveKind.Double,
			_ => PrimitiveKind.None
		};
		return primitive != PrimitiveKind.None;
	}

	private static bool IsPPtr( TypeTreeField field ) =>
		field.TypeName.StartsWith( "PPtr<", StringComparison.Ordinal ) &&
		field.Children.Count == 2 &&
		string.Equals( field.Children[0].Name, "m_FileID", StringComparison.Ordinal ) &&
		string.Equals( field.Children[1].Name, "m_PathID", StringComparison.Ordinal );

	private static bool IsByteElement( TypeTreeField field ) =>
		field.Children.Count == 0 && field.TypeName is "UInt8" or "unsigned char";

	private static void ValidateBlobLength( int length, int maximum, SerializedEndianReader reader, string description )
	{
		if ( length < 0 || length > maximum )
			throw new InvalidDataException( $"Invalid serialized {description} length {length}." );
		if ( length > reader.Remaining )
			throw new EndOfStreamException( $"Serialized {description} length {length} exceeds the remaining {reader.Remaining} bytes." );
	}

	private static void AlignIfNeeded( SerializedEndianReader reader, TypeTreeField field )
	{
		if ( field.IsAligned )
			reader.Align();
	}

	private static string AppendPath( string parent, string name ) => parent.Length == 0 ? name : $"{parent}.{name}";

	private enum PrimitiveKind
	{
		None,
		Boolean,
		Int8,
		UInt8,
		Int16,
		UInt16,
		Int32,
		UInt32,
		Int64,
		UInt64,
		Float,
		Double
	}

	private sealed class WalkState
	{
		private long _visitedArrayElements;
		private long _capturedBytes;

		public Func<TypeTreeVisit, TypeTreeVisitAction> Selector { get; }
		public Action<TypeTreeValueEntry>? Sink { get; }
		public TypeTreeReadLimits Limits { get; }

		public WalkState(
			Func<TypeTreeVisit, TypeTreeVisitAction> selector,
			Action<TypeTreeValueEntry>? sink,
			TypeTreeReadLimits limits )
		{
			Selector = selector;
			Sink = sink;
			Limits = limits;
		}

		public void VisitElements( int count )
		{
			_visitedArrayElements = checked(_visitedArrayElements + count);
			if ( _visitedArrayElements > Limits.MaximumVisitedArrayElements )
				throw new InvalidDataException( $"Serialized object exceeds the {Limits.MaximumVisitedArrayElements} array-element visit limit." );
		}

		public void CaptureBytes( int count )
		{
			_capturedBytes = checked(_capturedBytes + count);
			if ( _capturedBytes > Limits.MaximumCapturedByteCount )
				throw new InvalidDataException( $"Selected fields exceed the {Limits.MaximumCapturedByteCount}-byte materialization limit." );
		}

		public void Emit( TypeTreeVisit visit, TypeTreeValue value ) =>
			Sink?.Invoke( new TypeTreeValueEntry( visit.Path, visit.NormalizedPath, visit.Field, value ) );
	}

	private sealed class StopReadingException : Exception
	{
		public static readonly StopReadingException Instance = new();
		private StopReadingException() { }
	}
}
