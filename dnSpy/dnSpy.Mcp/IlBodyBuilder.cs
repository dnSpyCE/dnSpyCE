/*
    Copyright (C) 2026 Anym0r2

    This file is part of dnSpyCE

    dnSpyCE is free software: you can redistribute it and/or modify
    it under the terms of the GNU General Public License as published by
    the Free Software Foundation, either version 3 of the License, or
    (at your option) any later version.

    dnSpyCE is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with dnSpy.  If not, see <http://www.gnu.org/licenses/>.
*/

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Newtonsoft.Json.Linq;

namespace dnSpy.Mcp {
	/// <summary>
	/// Converts a JSON instruction list into a dnlib <see cref="CilBody"/>.
	/// Also hosts the small name resolvers used by the write tools.
	/// </summary>
	public static class IlBodyBuilder {
		static readonly Dictionary<string, OpCode> opCodeByName = CreateOpCodeMap();

		/// <summary>
		/// Builds a method body from JSON instructions.
		/// </summary>
		public static CilBody Build(ModuleDef module, MethodDef method, JArray instructions, JArray? locals, int? maxStack, bool? initLocals) {
			if (module is null)
				throw new ArgumentNullException(nameof(module));
			if (method is null)
				throw new ArgumentNullException(nameof(method));
			if (instructions is null)
				throw new McpToolException(McpErrorCode.InvalidArgument, "'instructions' is required.");

			var localList = new List<Local>();
			if (locals is not null) {
				for (int i = 0; i < locals.Count; i++) {
					var token = locals[i];
					var name = token is JObject obj ? (string?)obj["type"] : (string?)token;
					if (string.IsNullOrWhiteSpace(name))
						throw new McpToolException(McpErrorCode.InvalidArgument, "Local #" + i.ToString(CultureInfo.InvariantCulture) + " has no type.");
					localList.Add(new Local(ResolveTypeSig(module, name!)));
				}
			}

			var list = new List<Instruction>(instructions.Count);
			for (int i = 0; i < instructions.Count; i++) {
				if (instructions[i] is not JObject obj)
					throw new McpToolException(McpErrorCode.InvalidArgument, "Instruction #" + i.ToString(CultureInfo.InvariantCulture) + " must be an object.");
				var opcodeName = obj["opcode"]?.ToString();
				if (string.IsNullOrWhiteSpace(opcodeName))
					throw new McpToolException(McpErrorCode.InvalidArgument, "Instruction #" + i.ToString(CultureInfo.InvariantCulture) + " has no 'opcode'.");
				var opCode = ResolveOpCode(opcodeName!, i);
				list.Add(new Instruction(opCode));
			}

			for (int i = 0; i < instructions.Count; i++) {
				var obj = (JObject)instructions[i]!;
				var operand = obj["operand"];
				if (operand is null || operand.Type == JTokenType.Null || operand.Type == JTokenType.Undefined)
					continue;
				var instr = list[i];
				try {
					instr.Operand = CreateOperand(module, method, instr.OpCode, operand, list, localList);
				}
				catch (McpToolException ex) {
					throw new McpToolException(ex.Code, "Instruction #" + i.ToString(CultureInfo.InvariantCulture) +
						" (" + instr.OpCode.Name + "): " + ex.Message);
				}
				catch (Exception ex) {
					throw new McpToolException(McpErrorCode.InvalidArgument, "Instruction #" + i.ToString(CultureInfo.InvariantCulture) +
						" (" + instr.OpCode.Name + "): " + ex.Message);
				}
			}

			var body = new CilBody(initLocals ?? (localList.Count > 0), list, new List<ExceptionHandler>(), localList);
			int stack = maxStack ?? ComputeMaxStack(body);
			if (stack < 0 || stack > ushort.MaxValue)
				throw new McpToolException(McpErrorCode.InvalidArgument, "Invalid max_stack value: " + stack.ToString(CultureInfo.InvariantCulture));
			body.MaxStack = (ushort)stack;
			body.UpdateInstructionOffsets();
			return body;
		}

		static int ComputeMaxStack(CilBody body) {
			int max = 0;
			int current = 0;
			foreach (var instr in body.Instructions) {
				instr.CalculateStackUsage(out int pushes, out int pops);
				current -= pops;
				if (current < 0)
					current = 0;
				current += pushes;
				if (current > max)
					max = current;
			}
			return max;
		}

		static object? CreateOperand(ModuleDef module, MethodDef method, OpCode opCode, JToken token, IList<Instruction> instructions, IList<Local> locals) {
			switch (opCode.OperandType) {
			case OperandType.InlineNone:
				return null;

			case OperandType.InlineBrTarget:
			case OperandType.ShortInlineBrTarget:
				return GetTarget(instructions, token);

			case OperandType.InlineSwitch: {
				if (token is not JArray array)
					throw new McpToolException(McpErrorCode.InvalidArgument, "switch operand must be an array of instruction indices.");
				var targets = new Instruction[array.Count];
				for (int i = 0; i < array.Count; i++)
					targets[i] = GetTarget(instructions, array[i]!);
				return targets;
			}

			case OperandType.InlineString:
				return token.Type == JTokenType.String ? (string?)token : token.ToString();

			case OperandType.InlineI:
				return ToInt32(token);

			case OperandType.ShortInlineI:
				return (sbyte)ToInt32(token);

			case OperandType.InlineI8:
				return ToInt64(token);

			case OperandType.InlineR:
				return ToDouble(token);

			case OperandType.ShortInlineR:
				return (float)ToDouble(token);

			case OperandType.InlineMethod:
				return ResolveMethod(module, OperandText(token));

			case OperandType.InlineField:
				return ResolveField(module, OperandText(token));

			case OperandType.InlineType:
				return ResolveTypeRef(module, OperandText(token));

			case OperandType.InlineTok:
				return ResolveToken(module, OperandText(token));

			case OperandType.InlineVar:
			case OperandType.ShortInlineVar:
				return ResolveVariable(opCode, ToInt32(token), method, locals);

			default:
				throw new McpToolException(McpErrorCode.Unsupported, "Operand type " + opCode.OperandType + " isn't supported.");
			}
		}

		static Instruction GetTarget(IList<Instruction> instructions, JToken token) {
			int index = ToInt32(token);
			if (index < 0 || index >= instructions.Count)
				throw new McpToolException(McpErrorCode.InvalidArgument,
					"Branch target index " + index.ToString(CultureInfo.InvariantCulture) + " is out of range (0.." +
					(instructions.Count - 1).ToString(CultureInfo.InvariantCulture) + ").");
			return instructions[index];
		}

		static object ResolveVariable(OpCode opCode, int index, MethodDef method, IList<Local> locals) {
			if (IsArgumentOpCode(opCode.Code)) {
				if (index < 0 || index >= method.Parameters.Count)
					throw new McpToolException(McpErrorCode.InvalidArgument,
						"Argument index " + index.ToString(CultureInfo.InvariantCulture) + " is out of range (method has " +
						method.Parameters.Count.ToString(CultureInfo.InvariantCulture) + " parameter slots including 'this').");
				return method.Parameters[index];
			}
			if (index < 0 || index >= locals.Count)
				throw new McpToolException(McpErrorCode.InvalidArgument,
					"Local index " + index.ToString(CultureInfo.InvariantCulture) + " is out of range (body has " +
					locals.Count.ToString(CultureInfo.InvariantCulture) + " locals).");
			return locals[index];
		}

		static bool IsArgumentOpCode(Code code) {
			switch (code) {
			case Code.Ldarg:
			case Code.Ldarg_S:
			case Code.Ldarga:
			case Code.Ldarga_S:
			case Code.Starg:
			case Code.Starg_S:
				return true;
			default:
				return false;
			}
		}

		static string OperandText(JToken token) {
			var text = token.Type == JTokenType.String ? (string?)token : token.ToString();
			if (string.IsNullOrWhiteSpace(text))
				throw new McpToolException(McpErrorCode.InvalidArgument, "Operand is empty.");
			return text!.Trim();
		}

		static OpCode ResolveOpCode(string name, int index) {
			var key = NormalizeOpCodeName(name);
			if (opCodeByName.TryGetValue(key, out var opCode))
				return opCode;
			throw new McpToolException(McpErrorCode.InvalidArgument,
				"Instruction #" + index.ToString(CultureInfo.InvariantCulture) + ": unknown opcode '" + name + "'.");
		}

		static string NormalizeOpCodeName(string name) =>
			name.Replace("_", "").Replace(".", "").Trim().ToLowerInvariant();

		static Dictionary<string, OpCode> CreateOpCodeMap() {
			var map = new Dictionary<string, OpCode>(StringComparer.OrdinalIgnoreCase);
			foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)) {
				if (field.FieldType != typeof(OpCode))
					continue;
				if (field.GetValue(null) is not OpCode opCode)
					continue;
				map[NormalizeOpCodeName(field.Name)] = opCode;
				if (!string.IsNullOrEmpty(opCode.Name))
					map[NormalizeOpCodeName(opCode.Name)] = opCode;
			}
			return map;
		}

		public static int ToInt32(JToken token) {
			if (token.Type == JTokenType.Integer)
				return token.Value<int>();
			if (token.Type == JTokenType.Boolean)
				return token.Value<bool>() ? 1 : 0;
			var text = token.ToString().Trim();
			if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
				int.TryParse(text.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int hex))
				return hex;
			if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
				return value;
			throw new McpToolException(McpErrorCode.InvalidArgument, "Expected an integer but got '" + text + "'.");
		}

		static long ToInt64(JToken token) {
			if (token.Type == JTokenType.Integer)
				return token.Value<long>();
			var text = token.ToString().Trim();
			if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
				long.TryParse(text.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long hex))
				return hex;
			if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value))
				return value;
			throw new McpToolException(McpErrorCode.InvalidArgument, "Expected a 64-bit integer but got '" + text + "'.");
		}

		static double ToDouble(JToken token) {
			if (token.Type == JTokenType.Float || token.Type == JTokenType.Integer)
				return token.Value<double>();
			var text = token.ToString().Trim();
			if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
				return value;
			throw new McpToolException(McpErrorCode.InvalidArgument, "Expected a number but got '" + text + "'.");
		}

		#region Name resolvers
		static readonly Dictionary<string, string> keywordToFullName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
			["void"] = "System.Void",
			["bool"] = "System.Boolean",
			["char"] = "System.Char",
			["sbyte"] = "System.SByte",
			["byte"] = "System.Byte",
			["short"] = "System.Int16",
			["ushort"] = "System.UInt16",
			["int"] = "System.Int32",
			["uint"] = "System.UInt32",
			["long"] = "System.Int64",
			["ulong"] = "System.UInt64",
			["float"] = "System.Single",
			["double"] = "System.Double",
			["string"] = "System.String",
			["object"] = "System.Object",
		};

		public static string NormalizeTypeName(string name) {
			var n = (name ?? string.Empty).Trim();
			if (n.Length == 0)
				return n;
			if (keywordToFullName.TryGetValue(n.TrimEnd('[', ']', '*', '&'), out var full))
				n = full + n.Substring(n.TrimEnd('[', ']', '*', '&').Length);
			return n.Replace('+', '/');
		}

		/// <summary>
		/// Resolves a type name to a <see cref="TypeSig"/>. Supports primitives, arrays, pointers and by-refs.
		/// </summary>
		public static TypeSig ResolveTypeSig(ModuleDef module, string typeName) {
			if (module is null)
				throw new ArgumentNullException(nameof(module));
			if (string.IsNullOrWhiteSpace(typeName))
				throw new McpToolException(McpErrorCode.InvalidArgument, "Type name is empty.");

			var name = typeName.Trim();
			if (name.EndsWith("[]", StringComparison.Ordinal))
				return new SZArraySig(ResolveTypeSig(module, name.Substring(0, name.Length - 2)));
			if (name.EndsWith("*", StringComparison.Ordinal))
				return new PtrSig(ResolveTypeSig(module, name.Substring(0, name.Length - 1)));
			if (name.EndsWith("&", StringComparison.Ordinal))
				return new ByRefSig(ResolveTypeSig(module, name.Substring(0, name.Length - 1)));

			name = NormalizeTypeName(name);
			var primitive = TryGetPrimitive(module.CorLibTypes, name);
			if (primitive is not null)
				return primitive;

			var typeDef = FindTypeDef(module, name);
			if (typeDef is not null)
				return typeDef.ToTypeSig();

			var typeRef = FindTypeRef(module, name);
			if (typeRef is not null)
				return typeRef.ToTypeSig();

			var resolved = ResolveFromReferences(module, name);
			if (resolved is not null)
				return resolved.ToTypeSig();

			if (name.StartsWith("System.", StringComparison.Ordinal)) {
				int dot = name.LastIndexOf('.');
				if (dot > 0)
					return new TypeRefUser(module, name.Substring(0, dot), name.Substring(dot + 1), module.CorLibTypes.AssemblyRef).ToTypeSig();
			}

			throw new McpToolException(McpErrorCode.NotFound, "Type '" + typeName + "' couldn't be resolved.");
		}

		static CorLibTypeSig? TryGetPrimitive(ICorLibTypes corLib, string name) {
			switch (name) {
			case "System.Void": return corLib.Void;
			case "System.Boolean": return corLib.Boolean;
			case "System.Char": return corLib.Char;
			case "System.SByte": return corLib.SByte;
			case "System.Byte": return corLib.Byte;
			case "System.Int16": return corLib.Int16;
			case "System.UInt16": return corLib.UInt16;
			case "System.Int32": return corLib.Int32;
			case "System.UInt32": return corLib.UInt32;
			case "System.Int64": return corLib.Int64;
			case "System.UInt64": return corLib.UInt64;
			case "System.Single": return corLib.Single;
			case "System.Double": return corLib.Double;
			case "System.String": return corLib.String;
			case "System.TypedReference": return corLib.TypedReference;
			case "System.IntPtr": return corLib.IntPtr;
			case "System.UIntPtr": return corLib.UIntPtr;
			case "System.Object": return corLib.Object;
			default: return null;
			}
		}

		public static TypeDef? FindTypeDef(ModuleDef module, string name) {
			var n = NormalizeTypeName(name);
			var direct = module.Find(n, false);
			if (direct is not null)
				return direct;
			if (n.IndexOf('+') >= 0) {
				direct = module.Find(n.Replace('+', '/'), false);
				if (direct is not null)
					return direct;
			}
			foreach (var type in module.GetTypes()) {
				if (string.Equals(type.FullName, n, StringComparison.Ordinal) ||
					string.Equals(type.ReflectionFullName, n.Replace('/', '+'), StringComparison.Ordinal))
					return type;
			}
			return null;
		}

		static TypeRef? FindTypeRef(ModuleDef module, string name) {
			foreach (var typeRef in module.GetTypeRefs()) {
				if (string.Equals(typeRef.FullName, name, StringComparison.Ordinal))
					return typeRef;
			}
			foreach (var typeRef in module.GetTypeRefs()) {
				if (string.Equals(typeRef.FullName, name, StringComparison.OrdinalIgnoreCase))
					return typeRef;
			}
			return null;
		}

		static ITypeDefOrRef? ResolveFromReferences(ModuleDef module, string name) {
			int slash = name.LastIndexOf('/');
			var simpleName = slash >= 0 ? name.Substring(slash + 1) : name;
			foreach (var asmRef in module.GetAssemblyRefs()) {
				try {
					var asm = module.Context.AssemblyResolver.Resolve(asmRef, module);
					var td = asm?.Find(name, false);
					if (td is not null)
						return module.Import(td);
					if (slash >= 0) {
						var outer = asm?.Find(name.Substring(0, slash), false);
						var nested = outer?.NestedTypes.FirstOrDefault(t => t.Name == simpleName);
						if (nested is not null)
							return module.Import(nested);
					}
				}
				catch {
					// Ignore unresolvable references and continue searching.
				}
			}
			return null;
		}

		/// <summary>
		/// Resolves a type name to a type reference (no arrays/generics).
		/// </summary>
		public static ITypeDefOrRef ResolveTypeRef(ModuleDef module, string typeName) {
			var sig = ResolveTypeSig(module, typeName);
			try {
				return sig.ToTypeDefOrRef();
			}
			catch (Exception) {
				throw new McpToolException(McpErrorCode.InvalidArgument,
					"'" + typeName + "' isn't a plain type (arrays, pointers and generics aren't supported here).");
			}
		}

		/// <summary>
		/// Resolves "Type::Member" (optionally "Type::Member(arg1,arg2)") to a method.
		/// </summary>
		public static IMethod ResolveMethod(ModuleDef module, string spec) {
			SplitMemberSpec(spec, out var typeName, out var memberName, out var argTypes);
			var typeRef = ResolveTypeRef(module, typeName);
			var typeDef = typeRef.ResolveTypeDef();
			if (typeDef is null)
				throw new McpToolException(McpErrorCode.NotFound, "Type '" + typeName + "' isn't a TypeDef, can't list its methods.");

			var candidates = typeDef.Methods.Where(m => m.Name == memberName).ToList();
			if (candidates.Count == 0)
				candidates = typeDef.Methods.Where(m => string.Equals(m.Name.String, memberName, StringComparison.OrdinalIgnoreCase)).ToList();
			if (candidates.Count == 0)
				throw new McpToolException(McpErrorCode.NotFound, "Method '" + memberName + "' not found in '" + typeDef.FullName + "'.");

			if (argTypes.Length > 0) {
				var byCount = candidates.Where(m => m.MethodSig is not null && m.MethodSig.Params.Count == argTypes.Length).ToList();
				if (byCount.Count > 0)
					candidates = byCount;
				var byType = candidates.Where(m => ParamsMatch(m, argTypes)).ToList();
				if (byType.Count > 0)
					candidates = byType;
			}

			if (candidates.Count > 1)
				throw new McpToolException(McpErrorCode.Ambiguous, "Method '" + memberName + "' is ambiguous in '" +
					typeDef.FullName + "':\n" + string.Join("\n", candidates.Take(20).Select(m => "  " + m.FullName)));

			var method = candidates[0];
			return method.Module == module ? (IMethod)method : module.Import(method);
		}

		/// <summary>
		/// Resolves "Type::Field" to a field.
		/// </summary>
		public static IField ResolveField(ModuleDef module, string spec) {
			SplitMemberSpec(spec, out var typeName, out var memberName, out _);
			var typeRef = ResolveTypeRef(module, typeName);
			var typeDef = typeRef.ResolveTypeDef();
			if (typeDef is null)
				throw new McpToolException(McpErrorCode.NotFound, "Type '" + typeName + "' isn't a TypeDef, can't list its fields.");

			var candidates = typeDef.Fields.Where(f => f.Name == memberName).ToList();
			if (candidates.Count == 0)
				candidates = typeDef.Fields.Where(f => string.Equals(f.Name.String, memberName, StringComparison.OrdinalIgnoreCase)).ToList();
			if (candidates.Count == 0)
				throw new McpToolException(McpErrorCode.NotFound, "Field '" + memberName + "' not found in '" + typeDef.FullName + "'.");
			if (candidates.Count > 1)
				throw new McpToolException(McpErrorCode.Ambiguous, "Field '" + memberName + "' is ambiguous in '" + typeDef.FullName + "'.");

			var field = candidates[0];
			return field.Module == module ? (IField)field : module.Import(field);
		}

		/// <summary>
		/// Resolves an ldtoken operand: type, method or field.
		/// </summary>
		public static object ResolveToken(ModuleDef module, string spec) {
			try {
				return ResolveTypeRef(module, spec);
			}
			catch (McpToolException) {
			}
			if (spec.IndexOf("::", StringComparison.Ordinal) >= 0) {
				try {
					return ResolveMethod(module, spec);
				}
				catch (McpToolException) {
				}
				try {
					return ResolveField(module, spec);
				}
				catch (McpToolException) {
				}
			}
			throw new McpToolException(McpErrorCode.NotFound, "Token operand '" + spec + "' isn't a known type, method or field.");
		}

		static bool ParamsMatch(MethodDef method, string[] argTypes) {
			var parameters = method.MethodSig.Params;
			if (parameters.Count != argTypes.Length)
				return false;
			for (int i = 0; i < argTypes.Length; i++) {
				var expected = NormalizeTypeName(argTypes[i]);
				var actual = parameters[i].FullName;
				if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
					return false;
			}
			return true;
		}

		static void SplitMemberSpec(string spec, out string typeName, out string memberName, out string[] argTypes) {
			if (string.IsNullOrWhiteSpace(spec))
				throw new McpToolException(McpErrorCode.InvalidArgument, "Member reference is empty.");
			int sep = spec.IndexOf("::", StringComparison.Ordinal);
			if (sep < 0)
				throw new McpToolException(McpErrorCode.InvalidArgument,
					"Expected 'Type::Member' but got '" + spec + "'.");
			typeName = spec.Substring(0, sep).Trim();
			var rest = spec.Substring(sep + 2).Trim();
			int open = rest.IndexOf('(');
			if (open < 0) {
				memberName = rest;
				argTypes = Array.Empty<string>();
			}
			else {
				int close = rest.LastIndexOf(')');
				if (close < open)
					throw new McpToolException(McpErrorCode.InvalidArgument, "Unbalanced parentheses in '" + spec + "'.");
				memberName = rest.Substring(0, open).Trim();
				var argsText = rest.Substring(open + 1, close - open - 1).Trim();
				argTypes = argsText.Length == 0 ? Array.Empty<string>() : SplitTopLevel(argsText).Select(s => s.Trim()).ToArray();
			}
			if (typeName.Length == 0 || memberName.Length == 0)
				throw new McpToolException(McpErrorCode.InvalidArgument, "Invalid member reference '" + spec + "'.");
		}

		static IEnumerable<string> SplitTopLevel(string text) {
			int depth = 0;
			int start = 0;
			for (int i = 0; i < text.Length; i++) {
				char c = text[i];
				if (c == '<' || c == '[' || c == '(')
					depth++;
				else if (c == '>' || c == ']' || c == ')')
					depth--;
				else if (c == ',' && depth == 0) {
					yield return text.Substring(start, i - start);
					start = i + 1;
				}
			}
			yield return text.Substring(start);
		}
		#endregion
	}
}
