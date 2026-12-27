using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SharpDbg.Infrastructure.Debugger.WindowsPdb;

namespace SharpDbg.Infrastructure.Debugger.MixedMode;

/// <summary>A value of the program: in its memory, or in a register</summary>
internal sealed record NativeValue(NativeModule Module, NativeType Type, ulong Address, byte[]? Register = null);

/// <summary>A function on the stack of a thread</summary>
/// <param name="Context">The registers as the function has them</param>
/// <param name="IsTop">Whether it is running, rather than waiting for a call to return</param>
internal sealed record NativeFrame(NativeModule Module, NativeProcedure? Procedure, NativeContext Context, bool IsTop)
{
	// A call can be the last instruction of its line, or of the function
	private ulong Address => IsTop ? Context.Rip : Context.Rip - 1;
	public NativeLine? Line => Procedure?.LineAt((uint)(Address - Module.Base))?.Line;

	/// <summary>The variables of the blocks that the function is in; an inner one hides an outer one of the same name</summary>
	public IEnumerable<(string Name, NativeValue? Value)> Variables
	{
		get
		{
			if (Procedure is null) return [];
			var address = (uint)(Address - Module.Base);
			var result = new List<(string Name, NativeValue? Value)>();
			for (var scope = Procedure.Scope; scope is not null; scope = scope.Scopes.Find(inner => address >= inner.Start && address < inner.End))
			{
				foreach (var variable in scope.Variables)
				{
					if (variable.Name.Length is 0) continue;
					result.RemoveAll(outer => outer.Name == variable.Name);
					result.Add((variable.Name, Locate(variable, address)));
				}
			}
			return result;
		}
	}

	private NativeValue? Locate(NativeVariable variable, uint address)
	{
		var type = Module.Types!.Get(variable.Type);
		foreach (var location in variable.Locations)
		{
			if (address < location.Start || address >= location.End) continue;
			if (location.Register is 0) return new NativeValue(Module, type, Module.Base + (ulong)location.Offset);
			var register = Context.GetRegister(location.Register);
			if (register.IsEmpty) return null;
			return location.IsInRegister ? new NativeValue(Module, type, 0, register.ToArray())
				: new NativeValue(Module, type, BinaryPrimitives.ReadUInt64LittleEndian(register) + (ulong)location.Offset);
		}
		return null;
	}
}

/// <summary>Shows C++ values and finds the parts of them, and what an expression like <c>a.b->c[1]</c> names</summary>
internal sealed class NativeValueReader(ReadNativeMemory read)
{
	private const int MaxText = 1024, MaxElements = 200;
	private const string Unreadable = "<the memory cannot be read>";

	public string Format(NativeValue value)
	{
		var type = value.Type;
		switch (type.Kind)
		{
			case NativeTypeKind.Structure or NativeTypeKind.Function or NativeTypeKind.Void or NativeTypeKind.Unknown:
				return $"{{{type.Name}}}";
			case NativeTypeKind.Array:
				return GetTarget(value.Module, type) is { Kind: NativeTypeKind.Character } character ? ReadText(value.Address, character, (int)Math.Min(MaxText, type.Size / character.Size)) ?? Unreadable : $"{{{type.Name}}}";
			case NativeTypeKind.Reference:
				return Dereference(value) is { } referenced ? Format(referenced) : Unreadable;
		}
		var data = Read(value);
		if (data is null) return Unreadable;
		switch (type.Kind)
		{
			case NativeTypeKind.Pointer:
				var address = ReadUnsigned(data);
				var text = address is not 0 && GetTarget(value.Module, type) is { Kind: NativeTypeKind.Character } target ? ReadText(address, target, MaxText) : null;
				return address is 0 ? "nullptr" : $"0x{address:X}{(text is null ? "" : " " + text)}";
			case NativeTypeKind.Boolean:
				return ReadUnsigned(data) is 0 ? "false" : "true";
			case NativeTypeKind.Float:
				return data.Length is 4 ? BinaryPrimitives.ReadSingleLittleEndian(data).ToString(CultureInfo.InvariantCulture) : BinaryPrimitives.ReadDoubleLittleEndian(data).ToString(CultureInfo.InvariantCulture);
			case NativeTypeKind.Character:
				var number = type.Name.EndsWith("char", StringComparison.Ordinal) ? ReadSigned(data) : (long)ReadUnsigned(data);
				return number is >= 32 and < 127 or > 160 and <= 0xffff && char.IsSurrogate((char)number) is false ? $"{number} '{(char)number}'" : number.ToString(CultureInfo.InvariantCulture);
			case NativeTypeKind.Enumeration:
				var enumerated = GetTarget(value.Module, type)?.Kind is NativeTypeKind.Unsigned ? (long)ReadUnsigned(data) : ReadSigned(data);
				return value.Module.Types!.GetEnumerator(type, enumerated) is { } name ? $"{name} ({enumerated})" : enumerated.ToString(CultureInfo.InvariantCulture);
			case NativeTypeKind.BitField:
				var bits = ReadUnsigned(data) >> type.BitPosition & (type.BitLength >= 64 ? ulong.MaxValue : (1ul << type.BitLength) - 1);
				var holder = GetTarget(value.Module, type)?.Kind;
				if (holder is NativeTypeKind.Boolean) return bits is 0 ? "false" : "true";
				var isNegative = holder is NativeTypeKind.Integer && type.BitLength is > 0 and < 64 && (bits >> (type.BitLength - 1)) is not 0;
				return (isNegative ? (long)bits - (1L << type.BitLength) : (long)bits).ToString(CultureInfo.InvariantCulture);
			case NativeTypeKind.Unsigned:
				return ReadUnsigned(data).ToString(CultureInfo.InvariantCulture);
			default:
				return ReadSigned(data).ToString(CultureInfo.InvariantCulture);
		}
	}

	public bool HasChildren(NativeValue value) => value.Type.Kind switch
	{
		NativeTypeKind.Structure => value.Register is null && value.Module.Types!.GetMembers(value.Type).Count > 0,
		NativeTypeKind.Array => value.Type.Size > 0,
		NativeTypeKind.Pointer => Dereference(value) is { Type.Kind: not (NativeTypeKind.Void or NativeTypeKind.Function or NativeTypeKind.Unknown) },
		NativeTypeKind.Reference => Dereference(value) is { } referenced && HasChildren(referenced),
		_ => false
	};

	/// <param name="expression">What names the value; the parts are named after it</param>
	public IEnumerable<(string Name, string Expression, NativeValue Value)> GetChildren(NativeValue value, string expression)
	{
		var types = value.Module.Types!;
		switch (value.Type.Kind)
		{
			case NativeTypeKind.Structure:
				foreach (var member in types.GetMembers(value.Type))
				{
					var part = new NativeValue(value.Module, types.Get(member.Type), value.Address + (ulong)member.Offset);
					// The members of a base class are found without its name
					yield return (member.Name, member.IsBase ? expression : $"{expression}.{member.Name}", part);
				}
				break;
			case NativeTypeKind.Array:
				var element = types.Get(value.Type.Target);
				if (element.Size is 0) break;
				for (var i = 0ul; i < value.Type.Size / element.Size && i < MaxElements; i++)
					yield return ($"[{i}]", $"{expression}[{i}]", new NativeValue(value.Module, element, value.Address + i * element.Size));
				break;
			case NativeTypeKind.Pointer:
				if (Dereference(value) is not { } target) break;
				if (target.Type.Kind is NativeTypeKind.Structure)
					foreach (var part in GetChildren(target, $"(*{expression})")) yield return part;
				else yield return ("*" + expression, "*" + expression, target);
				break;
			case NativeTypeKind.Reference:
				if (Dereference(value) is { } referenced)
					foreach (var part in GetChildren(referenced, expression)) yield return part;
				break;
		}
	}

	/// <exception cref="FormatException">The expression is not one of the supported kind, or names nothing; the message is for the user</exception>
	public NativeValue Evaluate(string expression, Func<string, NativeValue?> find)
	{
		var position = 0;
		var result = Unary();
		if (Peek() is not '\0') throw Unsupported();
		return result;

		NativeValue Unary()
		{
			if (Peek() is not '*') return Postfix();
			position++;
			return Dereference(Plain(Unary())) ?? throw new FormatException("The memory that the pointer leads to cannot be read");
		}

		NativeValue Postfix()
		{
			NativeValue value;
			if (Peek() is '(')
			{
				position++;
				value = Unary();
				Expect(')');
			}
			else
			{
				var name = Name();
				value = find(name) ?? (find("this") is { } self && Dereference(self) is { } instance ? FindMember(instance, name, 0) : null)
					?? throw new FormatException($"'{name}' is not a variable of this function");
			}
			while (true)
			{
				switch (Peek())
				{
					case '.':
						position++;
						value = Member(Plain(value), Name());
						break;
					case '-' when position + 1 < expression.Length && expression[position + 1] is '>':
						position += 2;
						value = Member(Dereference(Plain(value)) ?? throw new FormatException("The memory that the pointer leads to cannot be read"), Name());
						break;
					case '[':
						position++;
						var start = position;
						while (char.IsAsciiDigit(Peek())) position++;
						if (ulong.TryParse(expression.AsSpan(start, position - start), out var index) is false) throw Unsupported();
						Expect(']');
						value = Element(Plain(value), index);
						break;
					default:
						return value;
				}
			}
		}

		NativeValue Plain(NativeValue value) => value.Type.Kind is NativeTypeKind.Reference && Dereference(value) is { } referenced ? referenced : value;
		NativeValue Member(NativeValue value, string name) => FindMember(value, name, 0) ?? throw new FormatException($"'{value.Type.Name}' has no member '{name}'");

		NativeValue Element(NativeValue value, ulong index)
		{
			var isPointer = value.Type.Kind is NativeTypeKind.Pointer;
			var first = isPointer ? Dereference(value)?.Address : value.Type.Kind is NativeTypeKind.Array ? value.Address : throw Unsupported();
			if (first is null || GetTarget(value.Module, value.Type) is not { Size: > 0 } element) throw new FormatException("There are no elements");
			return new NativeValue(value.Module, element, first.Value + index * element.Size);
		}

		string Name()
		{
			Peek();
			var start = position;
			while (position < expression.Length && (char.IsLetterOrDigit(expression[position]) || expression[position] is '_' or '$')) position++;
			if (position == start || char.IsAsciiDigit(expression[start])) throw Unsupported();
			return expression[start..position];
		}

		char Peek()
		{
			while (position < expression.Length && char.IsWhiteSpace(expression[position])) position++;
			return position < expression.Length ? expression[position] : '\0';
		}

		void Expect(char character)
		{
			if (Peek() != character) throw Unsupported();
			position++;
		}

		static FormatException Unsupported() => new("In native code only variables, members and elements can be evaluated, like a.b->c[1]");
	}

	private NativeValue? FindMember(NativeValue value, string name, int depth)
	{
		if (value.Type.Kind is not NativeTypeKind.Structure || depth > 16) return null;
		var types = value.Module.Types!;
		var members = types.GetMembers(value.Type);
		foreach (var member in members)
			if (member.IsBase is false && member.Name == name) return new NativeValue(value.Module, types.Get(member.Type), value.Address + (ulong)member.Offset);
		foreach (var member in members)
			if ((member.IsBase || member.Name.Length is 0) && FindMember(new NativeValue(value.Module, types.Get(member.Type), value.Address + (ulong)member.Offset), name, depth + 1) is { } found) return found;
		return null;
	}

	private static NativeType? GetTarget(NativeModule module, NativeType type) => type.Target is 0 ? null : module.Types!.Get(type.Target);

	private NativeValue? Dereference(NativeValue value)
	{
		if (value.Type.Kind is not (NativeTypeKind.Pointer or NativeTypeKind.Reference) || GetTarget(value.Module, value.Type) is not { } target) return null;
		return Read(value) is { } data && ReadUnsigned(data) is not 0 and var address ? new NativeValue(value.Module, target, address) : null;
	}

	private byte[]? Read(NativeValue value)
	{
		if (value.Type.Size is 0 or > 8) return null;
		if (value.Register is { } register) return register[..(int)value.Type.Size];
		var data = new byte[value.Type.Size];
		return read(value.Address, data) ? data : null;
	}

	private string? ReadText(ulong address, NativeType character, int length)
	{
		var size = (int)character.Size;
		var bytes = new List<byte>();
		Span<byte> next = stackalloc byte[size];
		var ended = false;
		// One by one, as the memory can end right behind the text
		for (var i = 0; i < length && ended is false; i++)
		{
			if (read(address + (ulong)(i * size), next) is false)
			{
				if (i is 0) return null;
				break;
			}
			ended = next.IndexOfAnyExcept((byte)0) < 0;
			if (ended is false) bytes.AddRange(next);
		}
		var text = size switch { 1 => Encoding.UTF8.GetString([.. bytes]), 2 => Encoding.Unicode.GetString([.. bytes]), _ => Encoding.UTF32.GetString([.. bytes]) };
		return $"\"{text.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t")}\"{(ended || length < MaxText ? "" : "…")}";
	}

	private static ulong ReadUnsigned(ReadOnlySpan<byte> data)
	{
		Span<byte> all = stackalloc byte[8];
		data.CopyTo(all);
		return BinaryPrimitives.ReadUInt64LittleEndian(all);
	}

	private static long ReadSigned(ReadOnlySpan<byte> data)
	{
		var shift = 64 - 8 * data.Length;
		return (long)(ReadUnsigned(data) << shift) >> shift;
	}
}
