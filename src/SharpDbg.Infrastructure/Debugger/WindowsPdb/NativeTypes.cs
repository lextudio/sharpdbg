using System.Buffers.Binary;
using System.Text;

namespace SharpDbg.Infrastructure.Debugger.WindowsPdb;

internal enum NativeTypeKind { Unknown, Void, Integer, Unsigned, Character, Boolean, Float, Pointer, Reference, Array, Structure, Enumeration, BitField, Function }

/// <summary>A C++ type of a Windows PDB</summary>
/// <param name="Target">What a pointer points to, the elements of an array, the type under an enumeration or a bit field</param>
internal sealed record NativeType(uint Index, NativeTypeKind Kind, string Name, ulong Size, uint Target = 0, int BitPosition = 0, int BitLength = 0);

/// <param name="IsBase">Whether it is a base class, whose members are the structure's too</param>
internal readonly record struct NativeMember(string Name, uint Type, long Offset, bool IsBase);

/// <summary>The type stream of a Windows PDB. Read on demand, as a large program has millions of types and shows a few.</summary>
internal sealed class NativeTypes
{
	private const ushort LF_MODIFIER = 0x1001, LF_POINTER = 0x1002, LF_PROCEDURE = 0x1008, LF_MFUNCTION = 0x1009, LF_FIELDLIST = 0x1203, LF_BITFIELD = 0x1205,
		LF_ARRAY = 0x1503, LF_CLASS = 0x1504, LF_STRUCTURE = 0x1505, LF_UNION = 0x1506, LF_ENUM = 0x1507, LF_INTERFACE = 0x1519,
		LF_BCLASS = 0x1400, LF_VBCLASS = 0x1401, LF_IVBCLASS = 0x1402, LF_INDEX = 0x1404, LF_VFUNCTAB = 0x1409, LF_ENUMERATE = 0x1502,
		LF_MEMBER = 0x150d, LF_STMEMBER = 0x150e, LF_METHOD = 0x150f, LF_NESTTYPE = 0x1510, LF_ONEMETHOD = 0x1511, LF_NESTTYPEEX = 0x1512, LF_BINTERFACE = 0x151a;
	private const int ForwardReference = 0x80;

	private readonly byte[] _stream;
	private readonly uint _first;
	private readonly int[] _positions;
	private Dictionary<string, uint>? _definitions;

	public NativeTypes(byte[] stream)
	{
		_stream = stream;
		var positions = new List<int>();
		if (stream.Length >= 20)
		{
			_first = UInt32(8);
			var position = Int32(4);
			while (position + 4 <= stream.Length)
			{
				var length = UInt16(position);
				if (length < 2 || position + 2 + length > stream.Length) break;
				positions.Add(position + 2);
				position += 2 + length;
			}
		}
		_positions = [.. positions];
	}

	/// <summary>The type; one that is unknown or damaged when the program's value cannot be shown</summary>
	public NativeType Get(uint index)
	{
		try
		{
			return GetCore(index, 0);
		}
		catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException)
		{
			return new NativeType(index, NativeTypeKind.Unknown, "?", 0);
		}
	}

	private NativeType GetCore(uint index, int depth)
	{
		if (index < _first) return Simple(index);
		var unknown = new NativeType(index, NativeTypeKind.Unknown, "?", 0);
		if (depth > 32 || index - _first >= _positions.Length) return unknown;
		var position = _positions[index - _first];
		var record = position + 2;
		switch (UInt16(position))
		{
			case LF_MODIFIER:
				var flags = UInt16(record + 4);
				var modified = GetCore(UInt32(record), depth + 1);
				return modified with { Name = $"{((flags & 1) is 0 ? "" : "const ")}{((flags & 2) is 0 ? "" : "volatile ")}{modified.Name}" };
			case LF_POINTER:
				var target = UInt32(record);
				var attributes = UInt32(record + 4);
				var mode = (attributes >> 5) & 7;
				var size = (attributes >> 13) & 0x3f;
				var name = GetCore(target, depth + 1).Name;
				// A pointer to a member is an offset, with the class behind the attributes
				if (mode is 2 or 3) return new NativeType(index, NativeTypeKind.Integer, name + "::*", size);
				var suffix = mode switch { 1 => "&", 4 => "&&", _ => "*" };
				return new NativeType(index, mode is 0 ? NativeTypeKind.Pointer : NativeTypeKind.Reference, $"{name}{suffix}{((attributes & 0x400) is not 0 ? " const" : "")}", size is 0 ? 8 : size, target);
			case LF_ARRAY:
				var element = GetCore(UInt32(record), depth + 1);
				var arraySize = Number(record + 8, out _);
				return new NativeType(index, NativeTypeKind.Array, $"{element.Name}[{(element.Size is 0 ? 0 : arraySize / element.Size)}]", arraySize, element.Index);
			case LF_CLASS or LF_STRUCTURE or LF_INTERFACE:
				if (IsForward(record) && Definition(index, record + 16) is { } definition) return GetCore(definition, depth + 1);
				var structureSize = Number(record + 16, out var structureName);
				return new NativeType(index, NativeTypeKind.Structure, Name(structureName, out _), structureSize);
			case LF_UNION:
				if (IsForward(record) && Definition(index, record + 8) is { } unionDefinition) return GetCore(unionDefinition, depth + 1);
				var unionSize = Number(record + 8, out var unionName);
				return new NativeType(index, NativeTypeKind.Structure, Name(unionName, out _), unionSize);
			case LF_ENUM:
				if (IsForward(record) && EnumDefinition(index, record + 12) is { } enumDefinition) return GetCore(enumDefinition, depth + 1);
				var underlying = GetCore(UInt32(record + 4), depth + 1);
				return new NativeType(index, NativeTypeKind.Enumeration, Name(record + 12, out _), underlying.Size, underlying.Index);
			case LF_BITFIELD:
				var holder = GetCore(UInt32(record), depth + 1);
				return holder with { Index = index, Kind = NativeTypeKind.BitField, Target = holder.Index, BitLength = _stream[record + 4], BitPosition = _stream[record + 5] };
			case LF_PROCEDURE or LF_MFUNCTION:
				return new NativeType(index, NativeTypeKind.Function, $"{GetCore(UInt32(record), depth + 1).Name} ()", 0);
			default:
				return unknown;
		}
	}

	private bool IsForward(int record) => (UInt16(record + 2) & ForwardReference) is not 0;

	private uint? Definition(uint index, int number)
	{
		Number(number, out var name);
		return EnumDefinition(index, name);
	}

	private uint? EnumDefinition(uint index, int name) => (_definitions ??= ReadDefinitions()).TryGetValue(Key(name, index), out var definition) ? definition : null;

	// The decorated name behind the plain one tells types of the same name apart
	private string Key(int name, uint index)
	{
		var plain = Name(name, out var decorated);
		var record = _positions[index - _first] + 2;
		return (UInt16(record + 2) & 0x200) is not 0 ? Name(decorated, out _) : plain;
	}

	private Dictionary<string, uint> ReadDefinitions()
	{
		var result = new Dictionary<string, uint>();
		for (var i = 0; i < _positions.Length; i++)
		{
			var record = _positions[i] + 2;
			int name;
			switch (UInt16(_positions[i]))
			{
				case LF_CLASS or LF_STRUCTURE or LF_INTERFACE: Number(record + 16, out name); break;
				case LF_UNION: Number(record + 8, out name); break;
				case LF_ENUM: name = record + 12; break;
				default: continue;
			}
			if (IsForward(record) is false) result.TryAdd(Key(name, _first + (uint)i), _first + (uint)i);
		}
		return result;
	}

	/// <summary>The base classes and fields of a structure, in the order of the source</summary>
	public List<NativeMember> GetMembers(NativeType structure)
	{
		var result = new List<NativeMember>();
		ReadFields(structure, (kind, record) =>
		{
			switch (kind)
			{
				case LF_MEMBER:
					var offset = (long)Number(record + 6, out var name);
					result.Add(new NativeMember(Name(name, out _), UInt32(record + 2), offset, false));
					break;
				case LF_BCLASS or LF_BINTERFACE:
					result.Add(new NativeMember(Get(UInt32(record + 2)).Name, UInt32(record + 2), (long)Number(record + 6, out _), true));
					break;
			}
		});
		return result;
	}

	public string? GetEnumerator(NativeType enumeration, long value)
	{
		string? result = null;
		ReadFields(enumeration, (kind, record) =>
		{
			if (kind is LF_ENUMERATE && (long)Number(record + 2, out var name) == value) result ??= Name(name, out _);
		});
		return result;
	}

	private void ReadFields(NativeType type, Action<ushort, int> visit)
	{
		try
		{
			if (type.Index < _first) return;
			var position = _positions[type.Index - _first];
			var list = UInt32(position + 2 + (UInt16(position) is LF_ENUM ? 8 : 4));
			for (var lists = 0; list >= _first && list - _first < _positions.Length && lists < 1000; lists++)
			{
				var start = _positions[list - _first];
				if (UInt16(start) is not LF_FIELDLIST) return;
				var end = start + UInt16(start - 2);
				list = 0;
				for (position = start + 2; position + 2 <= end;)
				{
					// The fields are aligned with bytes that say how many there are
					if (_stream[position] >= 0xf0)
					{
						position += Math.Max(1, _stream[position] & 15);
						continue;
					}
					var kind = UInt16(position);
					var record = position + 2;
					if (kind is LF_INDEX)
					{
						list = UInt32(record + 2);
						break;
					}
					visit(kind, record);
					var length = LengthOfField(kind, record);
					if (length is 0) return;
					position = record + length;
				}
			}
		}
		catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException)
		{
			// What was read so far is shown
		}
	}

	private int LengthOfField(ushort kind, int record)
	{
		int end;
		switch (kind)
		{
			case LF_MEMBER: Number(record + 6, out end); Name(end, out end); break;
			case LF_ENUMERATE: Number(record + 2, out end); Name(end, out end); break;
			case LF_BCLASS or LF_BINTERFACE: Number(record + 6, out end); break;
			case LF_VBCLASS or LF_IVBCLASS: Number(record + 10, out end); Number(end, out end); break;
			case LF_STMEMBER or LF_METHOD or LF_NESTTYPE or LF_NESTTYPEEX: Name(record + 6, out end); break;
			case LF_VFUNCTAB: return 6;
			case LF_ONEMETHOD:
				// One that introduces a virtual function has its slot before the name
				var property = (UInt16(record) >> 2) & 7;
				Name(record + (property is 4 or 6 ? 10 : 6), out end);
				break;
			default: return 0;
		}
		return end - record;
	}

	/// <summary>A number of the format: itself below 0x8000, else the kind of the bytes that follow</summary>
	private ulong Number(int position, out int end)
	{
		var kind = UInt16(position);
		if (kind < 0x8000)
		{
			end = position + 2;
			return kind;
		}
		var data = position + 2;
		(var value, end) = kind switch
		{
			0x8000 => (unchecked((ulong)(sbyte)_stream[data]), data + 1),
			0x8001 => (unchecked((ulong)(short)UInt16(data)), data + 2),
			0x8002 => (UInt16(data), data + 2),
			0x8003 => (unchecked((ulong)Int32(data)), data + 4),
			0x8004 => (UInt32(data), data + 4),
			0x8009 or 0x800a => (BinaryPrimitives.ReadUInt64LittleEndian(_stream.AsSpan(data)), data + 8),
			_ => throw new ArgumentException("The number has an unknown kind."),
		};
		return value;
	}

	private string Name(int position, out int end)
	{
		var bytes = _stream.AsSpan(position);
		bytes = bytes[..bytes.IndexOf((byte)0)];
		end = position + bytes.Length + 1;
		return Encoding.UTF8.GetString(bytes);
	}

	private static NativeType Simple(uint index)
	{
		(NativeTypeKind kind, string name, int size) = (index & 0xff) switch
		{
			0x03 => (NativeTypeKind.Void, "void", 0),
			0x08 => (NativeTypeKind.Integer, "HRESULT", 4),
			0x10 or 0x68 => (NativeTypeKind.Integer, "signed char", 1),
			0x20 or 0x69 => (NativeTypeKind.Unsigned, "unsigned char", 1),
			0x70 => (NativeTypeKind.Character, "char", 1),
			0x7c => (NativeTypeKind.Character, "char8_t", 1),
			0x71 => (NativeTypeKind.Character, "wchar_t", 2),
			0x7a => (NativeTypeKind.Character, "char16_t", 2),
			0x7b => (NativeTypeKind.Character, "char32_t", 4),
			0x11 or 0x72 => (NativeTypeKind.Integer, "short", 2),
			0x21 or 0x73 => (NativeTypeKind.Unsigned, "unsigned short", 2),
			0x12 => (NativeTypeKind.Integer, "long", 4),
			0x22 => (NativeTypeKind.Unsigned, "unsigned long", 4),
			0x74 => (NativeTypeKind.Integer, "int", 4),
			0x75 => (NativeTypeKind.Unsigned, "unsigned int", 4),
			0x13 or 0x76 => (NativeTypeKind.Integer, "__int64", 8),
			0x23 or 0x77 => (NativeTypeKind.Unsigned, "unsigned __int64", 8),
			0x30 => (NativeTypeKind.Boolean, "bool", 1),
			0x31 => (NativeTypeKind.Boolean, "bool", 2),
			0x32 => (NativeTypeKind.Boolean, "bool", 4),
			0x40 => (NativeTypeKind.Float, "float", 4),
			0x41 => (NativeTypeKind.Float, "double", 8),
			_ => (NativeTypeKind.Unknown, "?", 0),
		};
		return (index >> 8) switch
		{
			0 => new NativeType(index, kind, name, (ulong)size),
			4 => new NativeType(index, NativeTypeKind.Pointer, name + "*", 4, index & 0xff),
			6 => new NativeType(index, NativeTypeKind.Pointer, name + "*", 8, index & 0xff),
			_ => new NativeType(index, NativeTypeKind.Unknown, "?", 0),
		};
	}

	private int Int32(int position) => BinaryPrimitives.ReadInt32LittleEndian(_stream.AsSpan(position));
	private uint UInt32(int position) => BinaryPrimitives.ReadUInt32LittleEndian(_stream.AsSpan(position));
	private ushort UInt16(int position) => BinaryPrimitives.ReadUInt16LittleEndian(_stream.AsSpan(position));
}
