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
using System.Text;
using System.Text.RegularExpressions;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Newtonsoft.Json.Linq;

namespace dnSpy.Mcp {
	public sealed class ToolOutcome {
		public string Text { get; }
		public bool IsError { get; }
		public string? Code { get; }

		ToolOutcome(string text, bool isError, string? code) {
			Text = text;
			IsError = isError;
			Code = code;
		}

		public static ToolOutcome Ok(string text) => new ToolOutcome(text, false, null);
		public static ToolOutcome Error(string text) => new ToolOutcome(text, true, McpErrorCode.ToolError);
		public static ToolOutcome Error(string code, string text) => new ToolOutcome(text, true, code);
	}

	public sealed class ToolDef {
		public string Name { get; }
		public string Description { get; }
		public JObject InputSchema { get; }
		public Func<JObject, ToolOutcome> Handler { get; }

		public ToolDef(string name, string description, JObject inputSchema, Func<JObject, ToolOutcome> handler) {
			Name = name;
			Description = description;
			InputSchema = inputSchema;
			Handler = handler;
		}
	}

	public sealed partial class ToolCatalog {
		readonly IAssemblyProvider session;
		readonly McpServices services;
		readonly List<ToolDef> tools;

		public ToolCatalog(IAssemblyProvider session, McpServices? services = null) {
			this.session = session;
			this.services = services ?? new McpServices();
			tools = new List<ToolDef>();
			AddTools();
			this.services.Runtime.ToolCount = tools.Count;
		}

		public McpServices Services => services;

		public IAssemblyProvider Session => session;

		public WriteSession Write => services.Write;

		public IReadOnlyList<ToolDef> Tools => tools;

		public ToolDef? Find(string name) {
			foreach (var t in tools) {
				if (t.Name == name)
					return t;
			}
			return null;
		}

		void AddTools() {
			tools.Add(new ToolDef(
				"open_assembly",
				"Open a .NET assembly (.dll/.exe) and make it the default assembly for the other tools.",
				Schema(new JObject {
					["path"] = Prop("string", "Absolute or relative path to a .NET assembly.")
				}, "path"),
				args => {
					var a = session.Open(ReqString(args, "path"));
					return ToolOutcome.Ok(FormatAssemblySummary(a));
				}));

			tools.Add(new ToolDef(
				"list_assemblies",
				"List the assemblies that are currently open in this session.",
				Schema(new JObject()),
				args => {
					if (session.Loaded.Count == 0)
						return ToolOutcome.Ok("No assemblies loaded. Use open_assembly first.");
					var sb = new StringBuilder();
					foreach (var a in session.Loaded)
						sb.AppendLine(a.Id + "\t" + a.Path);
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"get_assembly_info",
				"Get metadata about an opened assembly: full name, runtime version, entry point, references, type count.",
				Schema(new JObject {
					["assembly"] = Prop("string", "Assembly id, file name or full path. Defaults to the last opened assembly.")
				}),
				args => ToolOutcome.Ok(FormatAssemblyInfo(session.Get(OptString(args, "assembly"))))));

			tools.Add(new ToolDef(
				"list_namespaces",
				"List all namespaces in an assembly with their type counts.",
				Schema(new JObject {
					["assembly"] = Prop("string", "Assembly id, file name or full path. Defaults to the last opened assembly.")
				}),
				args => {
					var a = session.Get(OptString(args, "assembly"));
					var groups = a.Module.GetTypes()
						.Where(t => !t.IsGlobalModuleType)
						.GroupBy(t => t.Namespace.String ?? "")
						.OrderBy(g => g.Key, StringComparer.Ordinal)
						.ToList();
					var sb = new StringBuilder();
					sb.AppendLine("Namespaces: " + groups.Count);
					foreach (var g in groups)
						sb.AppendLine((g.Key.Length == 0 ? "(global)" : g.Key) + "\t" + g.Count());
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"list_types",
				"List types in an assembly, optionally filtered by namespace or name substring.",
				Schema(new JObject {
					["assembly"] = Prop("string", "Assembly id, file name or full path. Defaults to the last opened assembly."),
					["namespace"] = Prop("string", "Only include types in this exact namespace."),
					["query"] = Prop("string", "Case-insensitive substring matched against the type full name."),
					["nested"] = BoolProp("Include nested types. Default: true."),
					["offset"] = IntProp("Number of types to skip. Default: 0."),
					["limit"] = IntProp("Maximum number of types to return. Default: 200.")
				}),
				args => {
					var a = session.Get(OptString(args, "assembly"));
					var ns = OptString(args, "namespace");
					var query = OptString(args, "query");
					bool nested = OptBool(args, "nested", true);
					int offset = Math.Max(0, OptInt(args, "offset", 0));
					int limit = Clamp(OptInt(args, "limit", 200), 1, 5000);

					var types = a.Module.GetTypes()
						.Where(t => !t.IsGlobalModuleType)
						.Where(t => nested || !t.IsNested)
						.Where(t => ns is null || string.Equals(t.Namespace.String ?? "", ns, StringComparison.OrdinalIgnoreCase))
						.Where(t => query is null ||
							t.FullName.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
							t.Name.String.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
						.OrderBy(t => t.FullName, StringComparer.Ordinal)
						.ToList();

					var page = types.Skip(offset).Take(limit).ToList();
					var sb = new StringBuilder();
					sb.AppendLine("Types: " + types.Count + " (showing " + page.Count + ", offset " + offset + ")");
					foreach (var t in page)
						sb.AppendLine("0x" + t.MDToken.Raw.ToString("X8", CultureInfo.InvariantCulture) + "\t" + t.FullName);
					if (offset + page.Count < types.Count)
						sb.AppendLine("... increase offset to see more");
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"get_type",
				"Get a type's metadata: attributes, base type, interfaces, fields, methods, properties and events.",
				Schema(new JObject {
					["assembly"] = Prop("string", "Assembly id, file name or full path. Defaults to the last opened assembly."),
					["type"] = Prop("string", "Full type name ('Ns.Outer/Nested'), simple name, or MD token such as '0x02000001'.")
				}, "type"),
				args => {
					var a = session.Get(OptString(args, "assembly"));
					var type = ResolveTypeOrThrow(a.Module, ReqString(args, "type"));
					return ToolOutcome.Ok(FormatType(type));
				}));

			tools.Add(new ToolDef(
				"decompile_type",
				"Decompile a type to source code (C# by default) using dnSpy's decompiler engine.",
				Schema(new JObject {
					["assembly"] = Prop("string", "Assembly id, file name or full path. Defaults to the last opened assembly."),
					["type"] = Prop("string", "Full type name, simple name, or MD token."),
					["language"] = LanguageProp()
				}, "type"),
				args => {
					var a = session.Get(OptString(args, "assembly"));
					var type = ResolveTypeOrThrow(a.Module, ReqString(args, "type"));
					var text = session.Decompile(type, OptString(args, "language"));
					return ToolOutcome.Ok(string.IsNullOrWhiteSpace(text) ? "(empty output)" : text);
				}));

			tools.Add(new ToolDef(
				"decompile_method",
				"Decompile a single method to source code (C# by default) using dnSpy's decompiler engine.",
				Schema(new JObject {
					["assembly"] = Prop("string", "Assembly id, file name or full path. Defaults to the last opened assembly."),
					["type"] = Prop("string", "Declaring type: full name, simple name, or MD token."),
					["method"] = Prop("string", "Method name, full method signature, or a unique substring of it."),
					["language"] = LanguageProp()
				}, "type", "method"),
				args => {
					var a = session.Get(OptString(args, "assembly"));
					var type = ResolveTypeOrThrow(a.Module, ReqString(args, "type"));
					var method = ResolveMethodOrThrow(type, ReqString(args, "method"));
					var text = session.Decompile(method, OptString(args, "language"));
					return ToolOutcome.Ok(string.IsNullOrWhiteSpace(text) ? "(empty output)" : text);
				}));

			tools.Add(new ToolDef(
				"get_method_il",
				"Get the IL body of a method (locals, instructions and exception handlers).",
				Schema(new JObject {
					["assembly"] = Prop("string", "Assembly id, file name or full path. Defaults to the last opened assembly."),
					["type"] = Prop("string", "Declaring type: full name, simple name, or MD token."),
					["method"] = Prop("string", "Method name, full method signature, or a unique substring of it.")
				}, "type", "method"),
				args => {
					var a = session.Get(OptString(args, "assembly"));
					var type = ResolveTypeOrThrow(a.Module, ReqString(args, "type"));
					var method = ResolveMethodOrThrow(type, ReqString(args, "method"));
					if (!method.HasBody)
						return ToolOutcome.Error($"Method '{method.FullName}' has no body (abstract, extern or P/Invoke).");
					var text = session.Decompile(method, "IL");
					return ToolOutcome.Ok(string.IsNullOrWhiteSpace(text) ? "(empty IL)" : text);
				}));

			tools.Add(new ToolDef(
				"search_strings",
				"Search user strings loaded by ldstr instructions. Returns the string, containing type/method and IL offset.",
				Schema(new JObject {
					["assembly"] = Prop("string", "Assembly id, file name or full path. Defaults to the last opened assembly."),
					["pattern"] = Prop("string", "Substring to search for, or a regular expression if 'regex' is true."),
					["regex"] = BoolProp("Treat 'pattern' as a regular expression. Default: false."),
					["ignore_case"] = BoolProp("Case-insensitive matching. Default: true."),
					["limit"] = IntProp("Maximum number of matches. Default: 100.")
				}, "pattern"),
				args => {
					var a = session.Get(OptString(args, "assembly"));
					var pattern = ReqString(args, "pattern");
					bool useRegex = OptBool(args, "regex", false);
					bool ignoreCase = OptBool(args, "ignore_case", true);
					int limit = Clamp(OptInt(args, "limit", 100), 1, 10000);

					Regex? rx = null;
					if (useRegex) {
						var opts = RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
						try {
							rx = new Regex(pattern, opts);
						}
						catch (Exception ex) {
							return ToolOutcome.Error("Invalid regex: " + ex.Message);
						}
					}
					var cmp = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

					var results = new List<string>();
					int scanned = 0;
					bool truncated = false;
					foreach (var type in a.Module.GetTypes()) {
						foreach (var method in type.Methods) {
							if (!method.HasBody || method.Body is null)
								continue;
							foreach (var instr in method.Body.Instructions) {
								if (instr.OpCode.Code != Code.Ldstr || instr.Operand is not string value)
									continue;
								scanned++;
								bool match = rx is not null ? rx.IsMatch(value) : value.IndexOf(pattern, cmp) >= 0;
								if (!match)
									continue;
								if (results.Count >= limit) {
									truncated = true;
									break;
								}
								results.Add(Escape(value) + "\t" + type.FullName + "::" + method.Name + "\tIL_" + instr.Offset.ToString("X4", CultureInfo.InvariantCulture));
							}
							if (truncated)
								break;
						}
						if (truncated)
							break;
					}

					var sb = new StringBuilder();
					sb.AppendLine("Matches: " + results.Count + " (scanned " + scanned + " ldstr)" + (truncated ? ", truncated" : ""));
					foreach (var r in results)
						sb.AppendLine(r);
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"find_references",
				"Find instructions that reference a method, field or type whose full name contains the query.",
				Schema(new JObject {
					["assembly"] = Prop("string", "Assembly id, file name or full path. Defaults to the last opened assembly."),
					["query"] = Prop("string", "Case-insensitive substring of the referenced member's full name."),
					["kind"] = EnumProp("Only match this kind of operand. Default: any.", "any", "method", "field", "type"),
					["limit"] = IntProp("Maximum number of matches. Default: 100.")
				}, "query"),
				args => {
					var a = session.Get(OptString(args, "assembly"));
					var query = ReqString(args, "query");
					var kind = (OptString(args, "kind") ?? "any").ToLowerInvariant();
					int limit = Clamp(OptInt(args, "limit", 100), 1, 10000);

					var results = new List<string>();
					bool truncated = false;
					foreach (var type in a.Module.GetTypes()) {
						foreach (var method in type.Methods) {
							if (!method.HasBody || method.Body is null)
								continue;
							foreach (var instr in method.Body.Instructions) {
								string? target = null;
								string targetKind;
								switch (instr.Operand) {
								case IMethod m when kind == "any" || kind == "method":
									target = m.FullName;
									targetKind = "method";
									break;
								case IField f when kind == "any" || kind == "field":
									target = f.FullName;
									targetKind = "field";
									break;
								case ITypeDefOrRef t when kind == "any" || kind == "type":
									target = t.FullName;
									targetKind = "type";
									break;
								default:
									continue;
								}
								if (target is null || target.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
									continue;
								if (results.Count >= limit) {
									truncated = true;
									break;
								}
								results.Add(targetKind + "\t" + target + "\t" + type.FullName + "::" + method.Name + "\tIL_" + instr.Offset.ToString("X4", CultureInfo.InvariantCulture));
							}
							if (truncated)
								break;
						}
						if (truncated)
							break;
					}

					var sb = new StringBuilder();
					sb.AppendLine("Matches: " + results.Count + (truncated ? " (truncated)" : ""));
					foreach (var r in results)
						sb.AppendLine(r);
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"list_resources",
				"List the manifest resources of an assembly.",
				Schema(new JObject {
					["assembly"] = Prop("string", "Assembly id, file name or full path. Defaults to the last opened assembly.")
				}),
				args => {
					var a = session.Get(OptString(args, "assembly"));
					var sb = new StringBuilder();
					sb.AppendLine("Resources: " + a.Module.Resources.Count);
					foreach (var r in a.Module.Resources)
						sb.AppendLine(r.Name + "\t" + r.ResourceType + "\t" + r.Attributes);
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"resolve_token",
				"Resolve a metadata token (eg. 0x06000123) to the member it points to.",
				Schema(new JObject {
					["assembly"] = Prop("string", "Assembly id, file name or full path. Defaults to the last opened assembly."),
					["token"] = Prop("string", "Token as hex ('0x06000123') or decimal.")
				}, "token"),
				args => {
					var a = session.Get(OptString(args, "assembly"));
					uint token;
					try {
						token = ParseToken(ReqString(args, "token"));
					}
					catch (Exception ex) {
						return ToolOutcome.Error("Invalid token: " + ex.Message);
					}
					var obj = a.Module.ResolveToken(token);
					if (obj is null)
						return ToolOutcome.Error($"Couldn't resolve token 0x{token:X8}.");
					if (obj is IMemberRef member)
						return ToolOutcome.Ok(obj.GetType().Name + "\t0x" + token.ToString("X8", CultureInfo.InvariantCulture) + "\t" + member.FullName);
					return ToolOutcome.Ok(obj.GetType().Name + "\t0x" + token.ToString("X8", CultureInfo.InvariantCulture) + "\t" + obj);
				}));

			tools.Add(new ToolDef(
				"search_members",
				"Search fields, methods, properties and events by name substring across the whole assembly.",
				Schema(new JObject {
					["assembly"] = Prop("string", "Assembly id, file name or full path. Defaults to the last opened assembly."),
					["query"] = Prop("string", "Case-insensitive substring of the member name or full name."),
					["limit"] = IntProp("Maximum number of members. Default: 200.")
				}, "query"),
				args => {
					var a = session.Get(OptString(args, "assembly"));
					var query = ReqString(args, "query");
					int limit = Clamp(OptInt(args, "limit", 200), 1, 10000);
					var sb = new StringBuilder();
					int count = 0;
					bool truncated = false;
					foreach (var type in a.Module.GetTypes()) {
						foreach (var m in EnumerateMembers(type)) {
							if (m.FullName.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
								continue;
							if (count >= limit) {
								truncated = true;
								break;
							}
							sb.AppendLine(m.Kind + "\t0x" + m.Member.MDToken.Raw.ToString("X8", CultureInfo.InvariantCulture) + "\t" + m.FullName);
							count++;
						}
						if (truncated)
							break;
					}
					var header = "Members: " + count + (truncated ? " (truncated)" : "");
					return ToolOutcome.Ok(header + "\n" + sb);
				}));

			tools.Add(new ToolDef(
				"list_methods",
				"List the methods declared by a type, with token and signature.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp(),
					["query"] = Prop("string", "Case-insensitive substring matched against the method name or full name."),
					["recursive"] = BoolProp("Also include methods declared by nested types. Default: false."),
					["offset"] = OffsetProp(),
					["limit"] = LimitProp(300)
				}, "type"),
				args => {
					var a = GetAsm(args);
					var type = ResolveTypeOrThrow(a.Module, ReqString(args, "type"));
					var query = OptString(args, "query");
					bool recursive = OptBool(args, "recursive", false);
					int offset = Math.Max(0, OptInt(args, "offset", 0));
					int limit = Clamp(OptInt(args, "limit", 300), 1, 5000);

					var methods = (recursive ? EnumerateMethodsRecursive(type) : type.Methods.AsEnumerable())
						.Where(m => query is null ||
							m.Name.String.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
							m.FullName.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
						.ToList();
					var page = methods.Skip(offset).Take(limit).ToList();
					var sb = new StringBuilder();
					sb.AppendLine("Methods: " + methods.Count + " (showing " + page.Count + ", offset " + offset + ")");
					foreach (var m in page)
						sb.AppendLine("0x" + m.MDToken.Raw.ToString("X8", CultureInfo.InvariantCulture) + "\t" + MethodSignature(m));
					if (offset + page.Count < methods.Count)
						sb.AppendLine("... increase offset to see more");
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"get_method",
				"Get detailed metadata for one method: signature, flags, parameters, overrides, custom attributes and body header.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp(),
					["method"] = Prop("string", "Method name, full signature, or a unique substring of it.")
				}, "type", "method"),
				args => ToolOutcome.Ok(FormatMethodDetail(ResolveMethodOrThrow(GetTypeArg(args), ReqString(args, "method"))))));

			tools.Add(new ToolDef(
				"list_fields",
				"List the fields declared by a type, including constants and layout offsets.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp(),
					["query"] = Prop("string", "Case-insensitive substring matched against the field name or type."),
					["offset"] = OffsetProp(),
					["limit"] = LimitProp(500)
				}, "type"),
				args => {
					var a = GetAsm(args);
					var type = ResolveTypeOrThrow(a.Module, ReqString(args, "type"));
					var query = OptString(args, "query");
					int offset = Math.Max(0, OptInt(args, "offset", 0));
					int limit = Clamp(OptInt(args, "limit", 500), 1, 10000);

					var fields = type.Fields
						.Where(f => query is null ||
							f.Name.String.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
							f.FieldType.FullName.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
						.ToList();
					var page = fields.Skip(offset).Take(limit).ToList();
					var sb = new StringBuilder();
					sb.AppendLine("Fields: " + fields.Count + " (showing " + page.Count + ", offset " + offset + ")");
					foreach (var f in page) {
						sb.Append("0x" + f.MDToken.Raw.ToString("X8", CultureInfo.InvariantCulture) + "\t" + FieldSignature(f));
						if (f.HasConstant)
							sb.Append(" = " + FormatConstant(f.Constant));
						if (f.FieldOffset is uint off)
							sb.Append(" [offset " + off + "]");
						sb.AppendLine();
					}
					if (offset + page.Count < fields.Count)
						sb.AppendLine("... increase offset to see more");
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"get_field",
				"Get detailed metadata for one field: type, attributes, constant, layout offset, marshal info and custom attributes.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp(),
					["field"] = Prop("string", "Field name, full name, or a unique substring of it.")
				}, "type", "field"),
				args => {
					var a = GetAsm(args);
					var type = ResolveTypeOrThrow(a.Module, ReqString(args, "type"));
					var field = ResolveFieldOrThrow(type, ReqString(args, "field"));
					var sb = new StringBuilder();
					sb.AppendLine("Field: " + field.FullName);
					sb.AppendLine("Token: 0x" + field.MDToken.Raw.ToString("X8", CultureInfo.InvariantCulture));
					sb.AppendLine("Signature: " + FieldSignature(field));
					sb.AppendLine("Attributes: " + field.Attributes);
					sb.AppendLine("Type: " + field.FieldType.FullName);
					sb.AppendLine("DeclaringType: " + (field.DeclaringType?.FullName ?? "-"));
					if (field.HasConstant)
						sb.AppendLine("Constant: " + FormatConstant(field.Constant));
					if (field.FieldOffset is uint off)
						sb.AppendLine("FieldOffset: " + off);
					if (field.MarshalType is not null)
						sb.AppendLine("Marshal: " + field.MarshalType);
					AppendCustomAttributes(sb, field, "");
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"list_properties",
				"List the properties declared by a type, with signatures and accessor methods.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp(),
					["query"] = Prop("string", "Case-insensitive substring matched against the property name."),
					["offset"] = OffsetProp(),
					["limit"] = LimitProp(200)
				}, "type"),
				args => {
					var a = GetAsm(args);
					var type = ResolveTypeOrThrow(a.Module, ReqString(args, "type"));
					var query = OptString(args, "query");
					int offset = Math.Max(0, OptInt(args, "offset", 0));
					int limit = Clamp(OptInt(args, "limit", 200), 1, 5000);

					var props = type.Properties
						.Where(p => query is null || p.Name.String.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
						.ToList();
					var page = props.Skip(offset).Take(limit).ToList();
					var sb = new StringBuilder();
					sb.AppendLine("Properties: " + props.Count + " (showing " + page.Count + ", offset " + offset + ")");
					foreach (var p in page) {
						sb.Append("0x" + p.MDToken.Raw.ToString("X8", CultureInfo.InvariantCulture) + "\t" + PropertySignature(p));
						var accessors = new List<string>();
						foreach (var m in p.GetMethods)
							accessors.Add("get");
						foreach (var m in p.SetMethods)
							accessors.Add("set");
						foreach (var m in p.OtherMethods)
							accessors.Add("other");
						if (accessors.Count > 0)
							sb.Append("\t" + string.Join(",", accessors));
						sb.AppendLine();
					}
					if (offset + page.Count < props.Count)
						sb.AppendLine("... increase offset to see more");
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"get_property",
				"Get detailed metadata for one property: signature, accessors, constant and custom attributes.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp(),
					["property"] = Prop("string", "Property name, full name, or a unique substring of it.")
				}, "type", "property"),
				args => {
					var a = GetAsm(args);
					var type = ResolveTypeOrThrow(a.Module, ReqString(args, "type"));
					var property = ResolvePropertyOrThrow(type, ReqString(args, "property"));
					var sb = new StringBuilder();
					sb.AppendLine("Property: " + PropertySignature(property));
					sb.AppendLine("FullName: " + (property.FullName ?? (type.FullName + "::" + property.Name)));
					sb.AppendLine("Token: 0x" + property.MDToken.Raw.ToString("X8", CultureInfo.InvariantCulture));
					if (property.PropertySig is not null) {
						sb.AppendLine("ReturnType: " + property.PropertySig.RetType.FullName);
						if (property.PropertySig.Params.Count > 0) {
							sb.AppendLine("Parameters:");
							for (int i = 0; i < property.PropertySig.Params.Count; i++)
								sb.AppendLine("  [" + i + "] " + property.PropertySig.Params[i].FullName);
						}
					}
					if (property.GetMethods.Count > 0)
						sb.AppendLine("Getters: " + string.Join(", ", property.GetMethods.Select(m => m.Name.String)));
					if (property.SetMethods.Count > 0)
						sb.AppendLine("Setters: " + string.Join(", ", property.SetMethods.Select(m => m.Name.String)));
					if (property.OtherMethods.Count > 0)
						sb.AppendLine("Others: " + string.Join(", ", property.OtherMethods.Select(m => m.Name.String)));
					AppendCustomAttributes(sb, property, "");
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"list_events",
				"List the events declared by a type, with handlers.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp(),
					["query"] = Prop("string", "Case-insensitive substring matched against the event name."),
					["offset"] = OffsetProp(),
					["limit"] = LimitProp(200)
				}, "type"),
				args => {
					var a = GetAsm(args);
					var type = ResolveTypeOrThrow(a.Module, ReqString(args, "type"));
					var query = OptString(args, "query");
					int offset = Math.Max(0, OptInt(args, "offset", 0));
					int limit = Clamp(OptInt(args, "limit", 200), 1, 5000);

					var events = type.Events
						.Where(e => query is null || e.Name.String.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
						.ToList();
					var page = events.Skip(offset).Take(limit).ToList();
					var sb = new StringBuilder();
					sb.AppendLine("Events: " + events.Count + " (showing " + page.Count + ", offset " + offset + ")");
					foreach (var e in page)
						sb.AppendLine("0x" + e.MDToken.Raw.ToString("X8", CultureInfo.InvariantCulture) + "\t" + EventSignature(e));
					if (offset + page.Count < events.Count)
						sb.AppendLine("... increase offset to see more");
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"get_event",
				"Get detailed metadata for one event: type, add/remove/raise methods and custom attributes.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp(),
					["event"] = Prop("string", "Event name, full name, or a unique substring of it.")
				}, "type", "event"),
				args => {
					var a = GetAsm(args);
					var type = ResolveTypeOrThrow(a.Module, ReqString(args, "type"));
					var ev = ResolveEventOrThrow(type, ReqString(args, "event"));
					var sb = new StringBuilder();
					sb.AppendLine("Event: " + EventSignature(ev));
					sb.AppendLine("FullName: " + (ev.FullName ?? (type.FullName + "::" + ev.Name)));
					sb.AppendLine("Token: 0x" + ev.MDToken.Raw.ToString("X8", CultureInfo.InvariantCulture));
					sb.AppendLine("EventType: " + ev.EventType.FullName);
					if (ev.AddMethod is not null)
						sb.AppendLine("AddMethod: " + ev.AddMethod.Name);
					if (ev.RemoveMethod is not null)
						sb.AppendLine("RemoveMethod: " + ev.RemoveMethod.Name);
					if (ev.InvokeMethod is not null)
						sb.AppendLine("InvokeMethod: " + ev.InvokeMethod.Name);
					AppendCustomAttributes(sb, ev, "");
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"list_nested_types",
				"List the nested types of a type (recursively) with their nesting depth.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp(),
					["recursive"] = BoolProp("Descend into nested types. Default: true."),
					["limit"] = LimitProp(500)
				}, "type"),
				args => {
					var a = GetAsm(args);
					var type = ResolveTypeOrThrow(a.Module, ReqString(args, "type"));
					bool recursive = OptBool(args, "recursive", true);
					int limit = Clamp(OptInt(args, "limit", 500), 1, 10000);

					var nested = new List<KeyValuePair<int, TypeDef>>();
					CollectNested(type, 1, recursive, nested);
					var sb = new StringBuilder();
					sb.AppendLine("NestedTypes: " + nested.Count + " (showing " + Math.Min(limit, nested.Count) + ")");
					foreach (var kv in nested.Take(limit))
						sb.AppendLine(new string(' ', Math.Max(0, kv.Key - 1) * 2) + kv.Value.FullName);
					if (nested.Count > limit)
						sb.AppendLine("... increase limit to see more");
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"get_type_layout",
				"Get the layout information of a type: layout kind, packing size, class size and per-field offsets.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp()
				}, "type"),
				args => {
					var a = GetAsm(args);
					var type = ResolveTypeOrThrow(a.Module, ReqString(args, "type"));
					var sb = new StringBuilder();
					sb.AppendLine("Type: " + type.FullName);
					var layoutKind = type.Layout & TypeAttributes.LayoutMask;
					sb.AppendLine("Layout: " + (layoutKind == TypeAttributes.SequentialLayout ? "Sequential" :
						layoutKind == TypeAttributes.ExplicitLayout ? "Explicit" : "Auto"));
					sb.AppendLine("PackingSize: " + (type.PackingSize == ushort.MaxValue ? "default" : type.PackingSize.ToString(CultureInfo.InvariantCulture)));
					sb.AppendLine("ClassSize: " + (type.ClassSize == uint.MaxValue ? "default" : type.ClassSize.ToString(CultureInfo.InvariantCulture)));
					sb.AppendLine("HasClassLayout: " + type.HasClassLayout);
					sb.AppendLine("IsEnum: " + type.IsEnum);
					sb.AppendLine("IsValueType: " + type.IsValueType);
					sb.AppendLine("Fields: " + type.Fields.Count);
					foreach (var f in type.Fields) {
						sb.Append("  " + (f.IsStatic ? "static " : "instance ") + f.FieldType.FullName + " " + f.Name);
						if (f.FieldOffset is uint off)
							sb.Append(" [offset " + off + "]");
						if (f.HasConstant)
							sb.Append(" = " + FormatConstant(f.Constant));
						sb.AppendLine();
					}
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"get_type_hierarchy",
				"Get the base-type chain, implemented interfaces and derived types of a type.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp(),
					["limit"] = LimitProp(200)
				}, "type"),
				args => {
					var a = GetAsm(args);
					var type = ResolveTypeOrThrow(a.Module, ReqString(args, "type"));
					int limit = Clamp(OptInt(args, "limit", 200), 1, 10000);
					var sb = new StringBuilder();
					sb.AppendLine("Type: " + type.FullName);
					sb.AppendLine("BaseType: " + (type.BaseType is null ? "-" : type.BaseType.FullName));

					var chain = new List<string>();
					var cur = type.BaseType;
					for (int i = 0; i < 64 && cur is not null; i++) {
						chain.Add(cur.FullName);
						cur = cur.ResolveTypeDef()?.BaseType;
					}
					if (chain.Count > 0)
						sb.AppendLine("BaseChain: " + string.Join(" -> ", chain));

					if (type.Interfaces.Count > 0) {
						sb.AppendLine("Interfaces: " + type.Interfaces.Count);
						foreach (var i in type.Interfaces)
							sb.AppendLine("  " + i.Interface.FullName);
					}

					var derived = a.Module.GetTypes()
						.Where(t => t.BaseType is not null && string.Equals(t.BaseType.FullName, type.FullName, StringComparison.Ordinal))
						.ToList();
					sb.AppendLine("DerivedTypes: " + derived.Count);
					foreach (var d in derived.Take(limit))
						sb.AppendLine("  " + d.FullName);
					if (derived.Count > limit)
						sb.AppendLine("  ... increase limit to see more");
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"find_derived_types",
				"Find types that derive from, or implement, a type whose name matches the query.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["query"] = Prop("string", "Case-insensitive substring of the base type or interface full name."),
					["interfaces"] = BoolProp("Also match implemented interfaces. Default: true."),
					["limit"] = LimitProp(200)
				}, "query"),
				args => {
					var a = GetAsm(args);
					var query = ReqString(args, "query");
					bool includeInterfaces = OptBool(args, "interfaces", true);
					int limit = Clamp(OptInt(args, "limit", 200), 1, 10000);
					var sb = new StringBuilder();
					int count = 0;
					bool truncated = false;
					foreach (var t in a.Module.GetTypes()) {
						string? reason = null;
						if (t.BaseType is not null && ContainsName(t.BaseType.FullName, query))
							reason = "base";
						else if (includeInterfaces) {
							foreach (var i in t.Interfaces) {
								if (ContainsName(i.Interface.FullName, query)) {
									reason = "interface";
									break;
								}
							}
						}
						if (reason is null)
							continue;
						if (count >= limit) {
							truncated = true;
							break;
						}
						sb.AppendLine(reason + "\t" + t.FullName);
						count++;
					}
					return ToolOutcome.Ok("Matches: " + count + (truncated ? " (truncated)" : "") + "\n" + sb);
				}));

			tools.Add(new ToolDef(
				"get_enum_values",
				"Get the underlying type and all name/value pairs of an enum type.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp()
				}, "type"),
				args => {
					var a = GetAsm(args);
					var type = ResolveTypeOrThrow(a.Module, ReqString(args, "type"));
					if (!type.IsEnum)
						return ToolOutcome.Error("Type '" + type.FullName + "' is not an enum.");
					var underlying = type.Fields.FirstOrDefault(f => f.Name.String == "value__");
					var sb = new StringBuilder();
					sb.AppendLine("Enum: " + type.FullName);
					sb.AppendLine("UnderlyingType: " + (underlying is null ? "-" : underlying.FieldType.FullName));
					var literals = type.Fields.Where(f => f.IsLiteral).ToList();
					sb.AppendLine("Values: " + literals.Count);
					foreach (var f in literals)
						sb.AppendLine("  " + f.Name + " = " + FormatConstant(f.Constant));
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"get_module_info",
				"Get module level information: name, path, MVID, kind, machine, runtime version and counts.",
				Schema(new JObject {
					["assembly"] = AssemblyProp()
				}),
				args => {
					var a = GetAsm(args);
					var m = a.Module;
					var sb = new StringBuilder();
					sb.AppendLine("Id: " + a.Id);
					sb.AppendLine("Path: " + a.Path);
					sb.AppendLine("Name: " + m.Name);
					sb.AppendLine("Location: " + m.Location);
					sb.AppendLine("Mvid: " + m.Mvid);
					sb.AppendLine("Kind: " + m.Kind);
					sb.AppendLine("Machine: " + m.Machine);
					sb.AppendLine("RuntimeVersion: " + m.RuntimeVersion);
					sb.AppendLine("Assembly: " + (m.Assembly is null ? "-" : m.Assembly.FullName));
					sb.AppendLine("EntryPoint: " + (m.EntryPoint is null ? "-" : m.EntryPoint.FullName));
					sb.AppendLine("Types: " + m.GetTypes().Count());
					sb.AppendLine("AssemblyRefs: " + m.GetAssemblyRefs().Count());
					sb.AppendLine("ModuleRefs: " + m.GetModuleRefs().Count());
					sb.AppendLine("Resources: " + m.Resources.Count);
					sb.AppendLine("ExportedTypes: " + m.ExportedTypes.Count);
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"get_entry_point",
				"Get the entry point method of an assembly (if any).",
				Schema(new JObject {
					["assembly"] = AssemblyProp()
				}),
				args => {
					var a = GetAsm(args);
					var ep = a.Module.EntryPoint;
					if (ep is null)
						return ToolOutcome.Ok("Assembly '" + a.Id + "' has no entry point (library).");
					return ToolOutcome.Ok(FormatMethodDetail(ep));
				}));

			tools.Add(new ToolDef(
				"list_assembly_references",
				"List the assembly references of a module.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["limit"] = LimitProp(500)
				}),
				args => {
					var a = GetAsm(args);
					int limit = Clamp(OptInt(args, "limit", 500), 1, 10000);
					var refs = a.Module.GetAssemblyRefs().ToList();
					var sb = new StringBuilder();
					sb.AppendLine("AssemblyRefs: " + refs.Count);
					foreach (var r in refs.Take(limit))
						sb.AppendLine("  " + r.FullName);
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"list_module_references",
				"List the module references (native / multi-module dependencies) of a module.",
				Schema(new JObject {
					["assembly"] = AssemblyProp()
				}),
				args => {
					var a = GetAsm(args);
					var refs = a.Module.GetModuleRefs().ToList();
					var sb = new StringBuilder();
					sb.AppendLine("ModuleRefs: " + refs.Count);
					foreach (var r in refs)
						sb.AppendLine("  " + r.Name);
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"list_member_refs",
				"List the MemberRef table entries of a module (useful for obfuscated or trimmed assemblies).",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["query"] = Prop("string", "Case-insensitive substring of the member reference full name."),
					["offset"] = OffsetProp(),
					["limit"] = LimitProp(200)
				}),
				args => {
					var a = GetAsm(args);
					var query = OptString(args, "query");
					int offset = Math.Max(0, OptInt(args, "offset", 0));
					int limit = Clamp(OptInt(args, "limit", 200), 1, 10000);
					var refs = a.Module.GetMemberRefs()
						.Where(r => query is null || r.FullName.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
						.ToList();
					var page = refs.Skip(offset).Take(limit).ToList();
					var sb = new StringBuilder();
					sb.AppendLine("MemberRefs: " + refs.Count + " (showing " + page.Count + ", offset " + offset + ")");
					foreach (var r in page)
						sb.AppendLine("0x" + r.MDToken.Raw.ToString("X8", CultureInfo.InvariantCulture) + "\t" + r.FullName);
					if (offset + page.Count < refs.Count)
						sb.AppendLine("... increase offset to see more");
					return ToolOutcome.Ok(sb.ToString());
				}));
			tools.Add(new ToolDef(
				"find_type_usages",
				"Find where a type is used: base types, interfaces, field/return/parameter types and IL references.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp(),
					["limit"] = LimitProp(200)
				}, "type"),
				args => {
					var a = GetAsm(args);
					var type = ResolveTypeOrThrow(a.Module, ReqString(args, "type"));
					int limit = Clamp(OptInt(args, "limit", 200), 1, 10000);
					var target = type.FullName;
					var results = new List<string>();
					bool truncated = false;
					foreach (var t in a.Module.GetTypes()) {
						if (truncated)
							break;
						if (t.BaseType is not null && MatchesTargetType(t.BaseType.FullName, target))
							results.Add("base\t" + t.FullName);
						foreach (var i in t.Interfaces) {
							if (MatchesTargetType(i.Interface.FullName, target))
								results.Add("interface\t" + t.FullName);
						}
						foreach (var f in t.Fields) {
							if (MatchesTargetType(f.FieldType.FullName, target))
								results.Add("field\t" + f.FullName);
						}
						foreach (var m in t.Methods) {
							if (m.MethodSig is not null) {
								if (MatchesTargetType(m.MethodSig.RetType.FullName, target))
									results.Add("returns\t" + m.FullName);
								foreach (var p in m.MethodSig.Params) {
									if (MatchesTargetType(p.FullName, target)) {
										results.Add("parameter\t" + m.FullName);
										break;
									}
								}
							}
							if (!m.HasBody || m.Body is null)
								continue;
							foreach (var instr in m.Body.Instructions) {
								if (instr.Operand is ITypeDefOrRef tr && MatchesTargetType(tr.FullName, target))
									results.Add("il\t" + m.FullName + "\tIL_" + instr.Offset.ToString("X4", CultureInfo.InvariantCulture));
								if (results.Count >= limit) {
									truncated = true;
									break;
								}
							}
							if (truncated)
								break;
						}
					}
					var sb = new StringBuilder();
					sb.AppendLine("Usages: " + results.Count + (truncated ? " (truncated)" : ""));
					foreach (var r in results)
						sb.AppendLine(r);
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"get_custom_attributes",
				"Get the custom attributes of the assembly, the module or a member (type, method, field, property, event).",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["kind"] = EnumProp("Target kind. Default: type.", "assembly", "module", "type", "method", "field", "property", "event"),
					["type"] = Prop("string", "Declaring type for the type/method/field/property/event kinds."),
					["member"] = Prop("string", "Member name for the method, field, property and event kinds.")
				}),
				args => {
					var a = GetAsm(args);
					var kind = (OptString(args, "kind") ?? "type").ToLowerInvariant();
					IHasCustomAttribute owner;
					switch (kind) {
					case "assembly":
						if (a.Module.Assembly is null)
							return ToolOutcome.Error("Module '" + a.Module.Name + "' has no assembly manifest.");
						owner = a.Module.Assembly;
						break;
					case "module":
						owner = a.Module;
						break;
					case "type":
						owner = ResolveTypeOrThrow(a.Module, ReqString(args, "type"));
						break;
					case "method":
						owner = ResolveMethodOrThrow(ResolveTypeOrThrow(a.Module, ReqString(args, "type")), ReqString(args, "member"));
						break;
					case "field":
						owner = ResolveFieldOrThrow(ResolveTypeOrThrow(a.Module, ReqString(args, "type")), ReqString(args, "member"));
						break;
					case "property":
						owner = ResolvePropertyOrThrow(ResolveTypeOrThrow(a.Module, ReqString(args, "type")), ReqString(args, "member"));
						break;
					case "event":
						owner = ResolveEventOrThrow(ResolveTypeOrThrow(a.Module, ReqString(args, "type")), ReqString(args, "member"));
						break;
					default:
						return ToolOutcome.Error("Unknown kind '" + kind + "'. Use assembly, module, type, method, field, property or event.");
					}

					var sb = new StringBuilder();
					sb.AppendLine("Target: " + kind + (owner is IMemberDef memberDef ? " " + memberDef.FullName : ""));
					sb.AppendLine("CustomAttributes: " + owner.CustomAttributes.Count);
					foreach (var ca in owner.CustomAttributes)
						sb.AppendLine("  " + FormatCustomAttribute(ca));
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"get_metadata_stats",
				"Get aggregate metadata statistics for a module (counts of types, members, references, strings and custom attributes).",
				Schema(new JObject {
					["assembly"] = AssemblyProp()
				}),
				args => {
					var a = GetAsm(args);
					var m = a.Module;
					var types = m.GetTypes().ToList();
					int fields = types.Sum(t => t.Fields.Count);
					int methods = types.Sum(t => t.Methods.Count);
					int properties = types.Sum(t => t.Properties.Count);
					int events = types.Sum(t => t.Events.Count);
					int customAttributes = 0;
					foreach (var t in types) {
						customAttributes += t.CustomAttributes.Count;
						foreach (var f in t.Fields)
							customAttributes += f.CustomAttributes.Count;
						foreach (var md in t.Methods)
							customAttributes += md.CustomAttributes.Count;
						foreach (var p in t.Properties)
							customAttributes += p.CustomAttributes.Count;
						foreach (var e in t.Events)
							customAttributes += e.CustomAttributes.Count;
					}
					if (m.Assembly is not null)
						customAttributes += m.Assembly.CustomAttributes.Count;
					int ldstr = 0;
					int methodsWithBody = 0;
					int instructions = 0;
					int exceptionHandlers = 0;
					foreach (var t in types) {
						foreach (var md in t.Methods) {
							if (!md.HasBody || md.Body is null)
								continue;
							methodsWithBody++;
							instructions += md.Body.Instructions.Count;
							exceptionHandlers += md.Body.ExceptionHandlers.Count;
							foreach (var instr in md.Body.Instructions) {
								if (instr.OpCode.Code == Code.Ldstr)
									ldstr++;
							}
						}
					}
					var sb = new StringBuilder();
					sb.AppendLine("Types: " + types.Count);
					sb.AppendLine("Fields: " + fields);
					sb.AppendLine("Methods: " + methods + " (with body " + methodsWithBody + ")");
					sb.AppendLine("Properties: " + properties);
					sb.AppendLine("Events: " + events);
					sb.AppendLine("Instructions: " + instructions);
					sb.AppendLine("Ldstr: " + ldstr);
					sb.AppendLine("ExceptionHandlers: " + exceptionHandlers);
					sb.AppendLine("CustomAttributes: " + customAttributes);
					sb.AppendLine("AssemblyRefs: " + m.GetAssemblyRefs().Count());
					sb.AppendLine("ModuleRefs: " + m.GetModuleRefs().Count());
					sb.AppendLine("TypeRefs: " + m.GetTypeRefs().Count());
					sb.AppendLine("MemberRefs: " + m.GetMemberRefs().Count());
					sb.AppendLine("Resources: " + m.Resources.Count);
					sb.AppendLine("ExportedTypes: " + m.ExportedTypes.Count);
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"decompile_namespace",
				"Decompile every type of a namespace to source code (C# by default).",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["namespace"] = Prop("string", "Exact namespace to decompile."),
					["language"] = LanguageProp(),
					["offset"] = OffsetProp(),
					["limit"] = LimitProp(20)
				}, "namespace"),
				args => {
					var a = GetAsm(args);
					var ns = ReqString(args, "namespace");
					var language = OptString(args, "language");
					int offset = Math.Max(0, OptInt(args, "offset", 0));
					int limit = Clamp(OptInt(args, "limit", 20), 1, 500);
					var types = a.Module.GetTypes()
						.Where(t => !t.IsGlobalModuleType && string.Equals(t.Namespace?.String ?? "", ns, StringComparison.OrdinalIgnoreCase))
						.OrderBy(t => t.FullName, StringComparer.Ordinal)
						.ToList();
					var sb = new StringBuilder();
					sb.AppendLine("Namespace: " + ns + " (types " + types.Count + ", offset " + offset + ")");
					foreach (var t in types.Skip(offset).Take(limit)) {
						sb.AppendLine("// ==================== " + t.FullName + " ====================");
						var text = session.Decompile(t, language);
						sb.AppendLine(string.IsNullOrWhiteSpace(text) ? "(empty output)" : text);
					}
					if (offset + limit < types.Count)
						sb.AppendLine("... increase offset to see more");
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"decompile_assembly",
				"Decompile the top level types of an assembly to source code, one page at a time.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["language"] = LanguageProp(),
					["offset"] = OffsetProp(),
					["limit"] = LimitProp(10)
				}),
				args => {
					var a = GetAsm(args);
					var language = OptString(args, "language");
					int offset = Math.Max(0, OptInt(args, "offset", 0));
					int limit = Clamp(OptInt(args, "limit", 10), 1, 200);
					var types = a.Module.GetTypes()
						.Where(t => !t.IsGlobalModuleType && !t.IsNested)
						.OrderBy(t => t.FullName, StringComparer.Ordinal)
						.ToList();
					var sb = new StringBuilder();
					sb.AppendLine("Assembly: " + a.Id + " (top level types " + types.Count + ", offset " + offset + ")");
					foreach (var t in types.Skip(offset).Take(limit)) {
						sb.AppendLine("// ==================== " + t.FullName + " ====================");
						var text = session.Decompile(t, language);
						sb.AppendLine(string.IsNullOrWhiteSpace(text) ? "(empty output)" : text);
					}
					if (offset + limit < types.Count)
						sb.AppendLine("... increase offset to see more");
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"decompile_field",
				"Decompile a single field to source code (C# by default).",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp(),
					["field"] = Prop("string", "Field name, full name, or a unique substring of it."),
					["language"] = LanguageProp()
				}, "type", "field"),
				args => {
					var a = GetAsm(args);
					var type = ResolveTypeOrThrow(a.Module, ReqString(args, "type"));
					var field = ResolveFieldOrThrow(type, ReqString(args, "field"));
					var text = session.Decompile(field, OptString(args, "language"));
					return ToolOutcome.Ok(string.IsNullOrWhiteSpace(text) ? "(empty output)" : text);
				}));

			tools.Add(new ToolDef(
				"decompile_property",
				"Decompile a single property to source code (C# by default).",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp(),
					["property"] = Prop("string", "Property name, full name, or a unique substring of it."),
					["language"] = LanguageProp()
				}, "type", "property"),
				args => {
					var a = GetAsm(args);
					var type = ResolveTypeOrThrow(a.Module, ReqString(args, "type"));
					var property = ResolvePropertyOrThrow(type, ReqString(args, "property"));
					var text = session.Decompile(property, OptString(args, "language"));
					return ToolOutcome.Ok(string.IsNullOrWhiteSpace(text) ? "(empty output)" : text);
				}));

			tools.Add(new ToolDef(
				"decompile_event",
				"Decompile a single event to source code (C# by default).",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp(),
					["event"] = Prop("string", "Event name, full name, or a unique substring of it."),
					["language"] = LanguageProp()
				}, "type", "event"),
				args => {
					var a = GetAsm(args);
					var type = ResolveTypeOrThrow(a.Module, ReqString(args, "type"));
					var ev = ResolveEventOrThrow(type, ReqString(args, "event"));
					var text = session.Decompile(ev, OptString(args, "language"));
					return ToolOutcome.Ok(string.IsNullOrWhiteSpace(text) ? "(empty output)" : text);
				}));

			tools.Add(new ToolDef(
				"get_method_body",
				"Get the raw method body: locals, IL instructions with offsets and exception handlers.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp(),
					["method"] = Prop("string", "Method name, full signature, or a unique substring of it."),
					["limit"] = LimitProp(5000)
				}, "type", "method"),
				args => {
					var a = GetAsm(args);
					var type = ResolveTypeOrThrow(a.Module, ReqString(args, "type"));
					var method = ResolveMethodOrThrow(type, ReqString(args, "method"));
					if (!method.HasBody || method.Body is null)
						return ToolOutcome.Error("Method '" + method.FullName + "' has no body (abstract, extern or P/Invoke).");
					int limit = Clamp(OptInt(args, "limit", 5000), 1, 100000);
					var body = method.Body;
					var sb = new StringBuilder();
					sb.AppendLine("Method: " + method.FullName);
					sb.AppendLine("MaxStack: " + body.MaxStack);
					sb.AppendLine("InitLocals: " + body.InitLocals);
					sb.AppendLine("Locals: " + body.Variables.Count);
					for (int i = 0; i < body.Variables.Count; i++)
						sb.AppendLine("  [" + i + "] " + body.Variables[i].Type.FullName + " " + body.Variables[i].Name);
					sb.AppendLine("Instructions: " + body.Instructions.Count);
					int shown = 0;
					foreach (var instr in body.Instructions) {
						if (shown >= limit) {
							sb.AppendLine("... truncated, increase limit to see more");
							break;
						}
						sb.AppendLine(FormatInstruction(instr));
						shown++;
					}
					if (body.ExceptionHandlers.Count > 0) {
						sb.AppendLine("ExceptionHandlers: " + body.ExceptionHandlers.Count);
						foreach (var eh in body.ExceptionHandlers)
							sb.AppendLine("  " + FormatExceptionHandler(eh));
					}
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"search_il",
				"Search method bodies by matching a pattern against each formatted IL instruction.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["pattern"] = Prop("string", "Substring to search for, or a regular expression if 'regex' is true."),
					["type"] = Prop("string", "Only search methods of this type (and its nested types)."),
					["regex"] = BoolProp("Treat 'pattern' as a regular expression. Default: false."),
					["ignore_case"] = BoolProp("Case-insensitive matching. Default: true."),
					["limit"] = LimitProp(100)
				}, "pattern"),
				args => {
					var a = GetAsm(args);
					var pattern = ReqString(args, "pattern");
					bool useRegex = OptBool(args, "regex", false);
					bool ignoreCase = OptBool(args, "ignore_case", true);
					int limit = Clamp(OptInt(args, "limit", 100), 1, 10000);
					var typeArg = OptString(args, "type");
					var scope = typeArg is null ? null : ResolveTypeOrThrow(a.Module, typeArg);

					Regex? rx = null;
					if (useRegex) {
						try {
							rx = new Regex(pattern, RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None));
						}
						catch (Exception ex) {
							return ToolOutcome.Error("Invalid regex: " + ex.Message);
						}
					}
					var cmp = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

					IEnumerable<TypeDef> types = scope is null ? a.Module.GetTypes() : new TypeDef[] { scope };
					var results = new List<string>();
					bool truncated = false;
					long scanned = 0;
					foreach (var t in types) {
						foreach (var method in t.Methods) {
							if (!method.HasBody || method.Body is null)
								continue;
							foreach (var instr in method.Body.Instructions) {
								scanned++;
								var line = FormatInstruction(instr);
								bool match = rx is not null ? rx.IsMatch(line) : line.IndexOf(pattern, cmp) >= 0;
								if (!match)
									continue;
								if (results.Count >= limit) {
									truncated = true;
									break;
								}
								results.Add(t.FullName + "::" + method.Name + "\t" + line);
							}
							if (truncated)
								break;
						}
						if (truncated)
							break;
					}
					var sb = new StringBuilder();
					sb.AppendLine("Matches: " + results.Count + " (scanned " + scanned + " instructions)" + (truncated ? ", truncated" : ""));
					foreach (var r in results)
						sb.AppendLine(r);
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"find_calls_to",
				"Find call sites (call, callvirt, newobj, ldftn) of a method whose full name contains the query.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["query"] = Prop("string", "Case-insensitive substring of the called method's full name."),
					["mode"] = EnumProp("Only match these opcodes. Default: any.", "any", "call", "callvirt", "newobj", "ldftn"),
					["limit"] = LimitProp(200)
				}, "query"),
				args => {
					var a = GetAsm(args);
					var query = ReqString(args, "query");
					var mode = (OptString(args, "mode") ?? "any").ToLowerInvariant();
					int limit = Clamp(OptInt(args, "limit", 200), 1, 10000);
					var results = new List<string>();
					bool truncated = false;
					foreach (var t in a.Module.GetTypes()) {
						foreach (var method in t.Methods) {
							if (!method.HasBody || method.Body is null)
								continue;
							foreach (var instr in method.Body.Instructions) {
								if (instr.Operand is not IMethod target)
									continue;
								var code = instr.OpCode.Code;
								bool opcodeMatches;
								switch (mode) {
								case "call":
									opcodeMatches = code == Code.Call;
									break;
								case "callvirt":
									opcodeMatches = code == Code.Callvirt;
									break;
								case "newobj":
									opcodeMatches = code == Code.Newobj;
									break;
								case "ldftn":
									opcodeMatches = code == Code.Ldftn || code == Code.Ldvirtftn;
									break;
								default:
									opcodeMatches = code == Code.Call || code == Code.Callvirt || code == Code.Newobj ||
										code == Code.Ldftn || code == Code.Ldvirtftn || code == Code.Jmp;
									break;
								}
								if (!opcodeMatches)
									continue;
								if (target.FullName.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
									continue;
								if (results.Count >= limit) {
									truncated = true;
									break;
								}
								results.Add(instr.OpCode.Name + "\t" + target.FullName + "\t" + t.FullName + "::" + method.Name +
									"\tIL_" + instr.Offset.ToString("X4", CultureInfo.InvariantCulture));
							}
							if (truncated)
								break;
						}
						if (truncated)
							break;
					}
					var sb = new StringBuilder();
					sb.AppendLine("CallSites: " + results.Count + (truncated ? " (truncated)" : ""));
					foreach (var r in results)
						sb.AppendLine(r);
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"find_field_access",
				"Find reads and writes of a field whose full name contains the query.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["query"] = Prop("string", "Case-insensitive substring of the field's full name."),
					["access"] = EnumProp("Only match reads or writes. Default: any.", "any", "read", "write"),
					["limit"] = LimitProp(200)
				}, "query"),
				args => {
					var a = GetAsm(args);
					var query = ReqString(args, "query");
					var access = (OptString(args, "access") ?? "any").ToLowerInvariant();
					int limit = Clamp(OptInt(args, "limit", 200), 1, 10000);
					var results = new List<string>();
					bool truncated = false;
					foreach (var t in a.Module.GetTypes()) {
						foreach (var method in t.Methods) {
							if (!method.HasBody || method.Body is null)
								continue;
							foreach (var instr in method.Body.Instructions) {
								if (instr.Operand is not IField target)
									continue;
								var code = instr.OpCode.Code;
								bool isRead = code == Code.Ldfld || code == Code.Ldsfld || code == Code.Ldflda || code == Code.Ldsflda;
								bool isWrite = code == Code.Stfld || code == Code.Stsfld;
								if (!isRead && !isWrite)
									continue;
								if (access == "read" && !isRead)
									continue;
								if (access == "write" && !isWrite)
									continue;
								if (target.FullName.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
									continue;
								if (results.Count >= limit) {
									truncated = true;
									break;
								}
								results.Add((isRead ? "read" : "write") + "\t" + target.FullName + "\t" + t.FullName + "::" + method.Name +
									"\tIL_" + instr.Offset.ToString("X4", CultureInfo.InvariantCulture));
							}
							if (truncated)
								break;
						}
						if (truncated)
							break;
					}
					var sb = new StringBuilder();
					sb.AppendLine("Accesses: " + results.Count + (truncated ? " (truncated)" : ""));
					foreach (var r in results)
						sb.AppendLine(r);
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"list_strings",
				"List the distinct user strings loaded by ldstr, most frequent first.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["query"] = Prop("string", "Case-insensitive substring the strings must contain."),
					["min_length"] = IntProp("Minimum string length. Default: 0."),
					["offset"] = OffsetProp(),
					["limit"] = LimitProp(200)
				}),
				args => {
					var a = GetAsm(args);
					var query = OptString(args, "query");
					int minLength = Math.Max(0, OptInt(args, "min_length", 0));
					int offset = Math.Max(0, OptInt(args, "offset", 0));
					int limit = Clamp(OptInt(args, "limit", 200), 1, 10000);

					var counts = new Dictionary<string, int>(StringComparer.Ordinal);
					long total = 0;
					foreach (var t in a.Module.GetTypes()) {
						foreach (var method in t.Methods) {
							if (!method.HasBody || method.Body is null)
								continue;
							foreach (var instr in method.Body.Instructions) {
								if (instr.OpCode.Code != Code.Ldstr || instr.Operand is not string value)
									continue;
								total++;
								if (value.Length < minLength)
									continue;
								if (query is not null && value.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
									continue;
								counts.TryGetValue(value, out int c);
								counts[value] = c + 1;
							}
						}
					}

					var list = counts.OrderByDescending(kv => kv.Value)
						.ThenBy(kv => kv.Key, StringComparer.Ordinal)
						.ToList();
					var page = list.Skip(offset).Take(limit).ToList();
					var sb = new StringBuilder();
					sb.AppendLine("Strings: " + list.Count + " distinct (ldstr " + total + ", showing " + page.Count + ", offset " + offset + ")");
					foreach (var kv in page)
						sb.AppendLine("x" + kv.Value + "\t" + Escape(kv.Key));
					if (offset + page.Count < list.Count)
						sb.AppendLine("... increase offset to see more");
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"search_suspicious_names",
				"Find types and members whose names look obfuscated (non-ASCII, control characters or whitespace).",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["limit"] = LimitProp(200)
				}),
				args => {
					var a = GetAsm(args);
					int limit = Clamp(OptInt(args, "limit", 200), 1, 10000);
					var sb = new StringBuilder();
					int count = 0;
					foreach (var t in a.Module.GetTypes()) {
						if (count >= limit)
							break;
						var reason = GetSuspiciousNameReason(t.Name.String);
						if (reason is not null) {
							sb.AppendLine(reason + "\ttype\t" + t.FullName);
							count++;
						}
						foreach (var f in t.Fields) {
							if (count >= limit)
								break;
							reason = GetSuspiciousNameReason(f.Name.String);
							if (reason is not null) {
								sb.AppendLine(reason + "\tfield\t" + f.FullName);
								count++;
							}
						}
						foreach (var m in t.Methods) {
							if (count >= limit)
								break;
							reason = GetSuspiciousNameReason(m.Name.String);
							if (reason is not null) {
								sb.AppendLine(reason + "\tmethod\t" + m.FullName);
								count++;
							}
						}
					}
					return ToolOutcome.Ok("SuspiciousNames: " + count + (count >= limit ? " (truncated)" : "") + "\n" + sb);
				}));

			tools.Add(new ToolDef(
				"detect_obfuscator",
				"Heuristically detect whether an assembly is obfuscated and which obfuscator might have been used.",
				Schema(new JObject {
					["assembly"] = AssemblyProp()
				}),
				args => {
					var a = GetAsm(args);
					var findings = new List<string>();
					int score = 0;
					int attributeHits = 0;

					var knownMarkers = new[]
					{
						"ConfusedBy", "ObfuscatedBy", "Dotfuscator", "SmartAssembly", "Eazfuscator", "Babel",
						"Xenocode", ".NET Reactor", "Reactor", "dnGuard", "Agile.NET", "Confuser", "Obfuscar", "Themida"
					};
					var attributeNames = new List<string>();
					foreach (var t in a.Module.GetTypes()) {
						foreach (var ca in t.CustomAttributes)
							attributeNames.Add(ca.AttributeType.FullName);
						foreach (var m in t.Methods)
							foreach (var ca in m.CustomAttributes)
								attributeNames.Add(ca.AttributeType.FullName);
					}
					if (a.Module.Assembly is not null) {
						foreach (var ca in a.Module.Assembly.CustomAttributes)
							attributeNames.Add(ca.AttributeType.FullName);
					}
					foreach (var marker in knownMarkers) {
						var hit = attributeNames.FirstOrDefault(n => n.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0);
						if (hit is not null) {
							findings.Add("Custom attribute matches '" + marker + "': " + hit);
							score += 40;
							attributeHits++;
						}
					}

					int nonAsciiTypes = 0;
					int nonAsciiMembers = 0;
					int emptyNamedMethods = 0;
					int bodies = 0;
					foreach (var t in a.Module.GetTypes()) {
						if (HasNonAscii(t.Name.String))
							nonAsciiTypes++;
						foreach (var f in t.Fields) {
							if (HasNonAscii(f.Name.String))
								nonAsciiMembers++;
						}
						foreach (var m in t.Methods) {
							if (HasNonAscii(m.Name.String))
								nonAsciiMembers++;
							if (!m.HasBody || m.Body is null)
								continue;
							bodies++;
							if (m.Body.Instructions.Count <= 2)
								emptyNamedMethods++;
						}
					}
					if (nonAsciiTypes > 0 || nonAsciiMembers > 0) {
						findings.Add("Non-ASCII identifiers: types " + nonAsciiTypes + ", members " + nonAsciiMembers);
						score += 25;
					}
					if (bodies > 0 && emptyNamedMethods * 100 / bodies >= 15) {
						findings.Add("Trivial method bodies: " + emptyNamedMethods + "/" + bodies + " (possible proxy or decoy methods)");
						score += 15;
					}

					var stringMarkers = new[] { "ConfuserEx", "dnGuard", "SmartAssembly", "Dotfuscator", "Eazfuscator", "Babel", "Themida" };
					var seenStrings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
					int stringHits = 0;
					foreach (var t in a.Module.GetTypes()) {
						foreach (var md in t.Methods) {
							if (!md.HasBody || md.Body is null)
								continue;
							foreach (var instr in md.Body.Instructions) {
								if (instr.OpCode.Code != Code.Ldstr || instr.Operand is not string value)
									continue;
								if (value.Length > 120 || value.IndexOf('\n') >= 0)
									continue;
								foreach (var marker in stringMarkers) {
									if (value.IndexOf(marker, StringComparison.OrdinalIgnoreCase) < 0)
										continue;
									if (seenStrings.Add(marker)) {
										findings.Add("String marker '" + marker + "' found: " + Escape(value));
										stringHits++;
									}
								}
							}
						}
					}
					score += Math.Min(15, stringHits * 5);
					if (score > 100)
						score = 100;

					var sb = new StringBuilder();
					sb.AppendLine("Assembly: " + a.Id);
					sb.AppendLine("Score: " + score + " (0 = no traces)");
					if (findings.Count == 0)
						sb.AppendLine("Findings: none");
					else {
						sb.AppendLine("Findings:");
						foreach (var f in findings)
							sb.AppendLine("  " + f);
					}
					sb.AppendLine("Verdict: " + (attributeHits > 0 || score >= 50 ? "likely obfuscated" :
						score >= 25 ? "possibly obfuscated" : "no strong obfuscation traces"));
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"get_resource",
				"Get the content of a manifest resource as text, or as a base64 preview when it is binary.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["name"] = Prop("string", "Resource name, or a unique substring of it."),
					["max_bytes"] = IntProp("Maximum number of bytes to read. Default: 8192.")
				}, "name"),
				args => {
					var a = GetAsm(args);
					var name = ReqString(args, "name");
					int maxBytes = Clamp(OptInt(args, "max_bytes", 8192), 16, 16 * 1024 * 1024);
					var resource = a.Module.Resources.FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase))
						?? a.Module.Resources.FirstOrDefault(r => r.Name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0);
					if (resource is null) {
						var names = a.Module.Resources.Select(r => "  " + r.Name);
						return ToolOutcome.Error("Resource '" + name + "' not found. Available resources:\n" + string.Join("\n", names));
					}

					var sb = new StringBuilder();
					sb.AppendLine("Resource: " + resource.Name);
					sb.AppendLine("Type: " + resource.ResourceType);
					if (resource is LinkedResource linked) {
						sb.AppendLine("File: " + linked.FileName);
						return ToolOutcome.Ok(sb.ToString());
					}
					if (resource is not EmbeddedResource embedded)
						return ToolOutcome.Ok(sb.ToString());

					var bytes = embedded.CreateReader().ToArray();
					sb.AppendLine("Size: " + bytes.Length + " bytes");
					int take = Math.Min(bytes.Length, maxBytes);
					bool text = true;
					for (int i = 0; i < take; i++) {
						byte b = bytes[i];
						if (b == 0 || (b < 0x09) || (b > 0x0D && b < 0x20)) {
							text = false;
							break;
						}
					}
					if (text) {
						sb.AppendLine("Encoding: text");
						sb.AppendLine("Content:");
						sb.AppendLine(Encoding.UTF8.GetString(bytes, 0, take));
					}
					else {
						sb.AppendLine("Encoding: binary (base64)");
						sb.AppendLine(Convert.ToBase64String(bytes, 0, take));
					}
					if (take < bytes.Length)
						sb.AppendLine("... truncated, increase max_bytes to see more");
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"extract_resource",
				"Write a manifest resource to a file on disk and report the written size.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["name"] = Prop("string", "Resource name, or a unique substring of it."),
					["output_path"] = Prop("string", "Destination file path.")
				}, "name", "output_path"),
				args => {
					var a = GetAsm(args);
					var name = ReqString(args, "name");
					var outputPath = ReqString(args, "output_path");
					var resource = a.Module.Resources.FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase))
						?? a.Module.Resources.FirstOrDefault(r => r.Name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0);
					if (resource is null)
						return ToolOutcome.Error("Resource '" + name + "' not found.");
					if (resource is not EmbeddedResource embedded)
						return ToolOutcome.Error("Resource '" + resource.Name + "' is a linked resource, not an embedded one.");

					var bytes = embedded.CreateReader().ToArray();
					var fullPath = System.IO.Path.GetFullPath(outputPath);
					var dir = System.IO.Path.GetDirectoryName(fullPath);
					if (!string.IsNullOrEmpty(dir))
						System.IO.Directory.CreateDirectory(dir);
					System.IO.File.WriteAllBytes(fullPath, bytes);
					return ToolOutcome.Ok("Wrote " + bytes.Length + " bytes to " + fullPath);
				}));

			tools.Add(new ToolDef(
				"find_types_with_attribute",
				"Find types (optionally members too) decorated with an attribute whose full name contains the query.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["query"] = Prop("string", "Case-insensitive substring of the attribute type full name."),
					["include_members"] = BoolProp("Also search fields, methods, properties and events. Default: false."),
					["limit"] = LimitProp(200)
				}, "query"),
				args => {
					var a = GetAsm(args);
					var query = ReqString(args, "query");
					bool includeMembers = OptBool(args, "include_members", false);
					int limit = Clamp(OptInt(args, "limit", 200), 1, 10000);
					var sb = new StringBuilder();
					int count = 0;
					bool truncated = false;
					foreach (var t in a.Module.GetTypes()) {
						if (truncated)
							break;
						var hit = FindMatchingAttribute(t, query);
						if (hit is not null) {
							if (count >= limit) {
								truncated = true;
								break;
							}
							sb.AppendLine("type\t" + t.FullName + "\t" + hit);
							count++;
						}
						if (!includeMembers)
							continue;
						foreach (var f in t.Fields) {
							hit = FindMatchingAttribute(f, query);
							if (hit is null)
								continue;
							if (count >= limit) {
								truncated = true;
								break;
							}
							sb.AppendLine("field\t" + f.FullName + "\t" + hit);
							count++;
						}
						foreach (var md in t.Methods) {
							if (truncated)
								break;
							hit = FindMatchingAttribute(md, query);
							if (hit is null)
								continue;
							if (count >= limit) {
								truncated = true;
								break;
							}
							sb.AppendLine("method\t" + md.FullName + "\t" + hit);
							count++;
						}
					}
					return ToolOutcome.Ok("Matches: " + count + (truncated ? " (truncated)" : "") + "\n" + sb);
				}));

			AddWriteTools();
			AddGuiTools();
			AddDebuggerTools();
			AddAnalysisTools();
			AddHostTools();
		}

		sealed class MemberEntry {
			public string Kind { get; }
			public IMemberDef Member { get; }
			public string FullName { get; }
			public MemberEntry(string kind, IMemberDef member, string fullName) {
				Kind = kind;
				Member = member;
				FullName = fullName;
			}
		}

		static IEnumerable<MemberEntry> EnumerateMembers(TypeDef type) {
			foreach (var f in type.Fields)
				yield return new MemberEntry("field", f, f.FullName);
			foreach (var m in type.Methods)
				yield return new MemberEntry("method", m, m.FullName);
			foreach (var p in type.Properties)
				yield return new MemberEntry("property", p, p.FullName ?? (type.FullName + "::" + p.Name));
			foreach (var e in type.Events)
				yield return new MemberEntry("event", e, e.FullName ?? (type.FullName + "::" + e.Name));
		}

		LoadedAssembly GetAsm(JObject args) => session.Get(OptString(args, "assembly"));

		TypeDef GetTypeArg(JObject args) => ResolveTypeOrThrow(GetAsm(args).Module, ReqString(args, "type"));

		static FieldDef ResolveFieldOrThrow(TypeDef type, string name) =>
			ResolveNamedOrThrow(type.Fields, f => f.Name.String, f => f.FullName, name, "Field", type.FullName);

		static PropertyDef ResolvePropertyOrThrow(TypeDef type, string name) =>
			ResolveNamedOrThrow(type.Properties, p => p.Name.String, p => p.FullName ?? (type.FullName + "::" + p.Name), name, "Property", type.FullName);

		static EventDef ResolveEventOrThrow(TypeDef type, string name) =>
			ResolveNamedOrThrow(type.Events, e => e.Name.String, e => e.FullName ?? (type.FullName + "::" + e.Name), name, "Event", type.FullName);

		static T ResolveNamedOrThrow<T>(IEnumerable<T> items, Func<T, string> nameOf, Func<T, string> fullNameOf,
			string query, string kind, string typeName) where T : class {
			var list = items.ToList();
			var n = query.Trim();
			var matches = list.Where(i => nameOf(i) == n || fullNameOf(i) == n).ToList();
			if (matches.Count == 0) {
				matches = list.Where(i =>
					string.Equals(nameOf(i), n, StringComparison.OrdinalIgnoreCase) ||
					string.Equals(fullNameOf(i), n, StringComparison.OrdinalIgnoreCase)).ToList();
			}
			if (matches.Count == 0) {
				matches = list.Where(i => fullNameOf(i).IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
			}
			if (matches.Count == 1)
				return matches[0];
			if (matches.Count > 1) {
				throw new InvalidOperationException(kind + " '" + query + "' is ambiguous in '" + typeName + "'. Candidates:\n" +
					string.Join("\n", matches.Take(20).Select(i => "  " + fullNameOf(i))));
			}
			throw new InvalidOperationException(kind + " '" + query + "' not found in '" + typeName + "'.");
		}

		static IEnumerable<MethodDef> EnumerateMethodsRecursive(TypeDef type) {
			foreach (var m in type.Methods)
				yield return m;
			foreach (var nested in type.NestedTypes) {
				foreach (var m in EnumerateMethodsRecursive(nested))
					yield return m;
			}
		}

		static void CollectNested(TypeDef type, int depth, bool recursive, List<KeyValuePair<int, TypeDef>> output) {
			foreach (var nested in type.NestedTypes) {
				output.Add(new KeyValuePair<int, TypeDef>(depth, nested));
				if (recursive)
					CollectNested(nested, depth + 1, true, output);
			}
		}

		static string MethodSignature(MethodDef m) {
			var sb = new StringBuilder();
			if (m.IsStatic)
				sb.Append("static ");
			if (m.MethodSig is not null)
				sb.Append(m.MethodSig.RetType.FullName).Append(' ');
			sb.Append(m.Name);
			if (m.GenericParameters.Count > 0)
				sb.Append('<').Append(string.Join(", ", m.GenericParameters.Select(g => g.Name.String))).Append('>');
			if (m.MethodSig is not null)
				sb.Append('(').Append(string.Join(", ", m.MethodSig.Params.Select(p => p.FullName))).Append(')');
			return sb.ToString();
		}

		static string FieldSignature(FieldDef f) =>
			(f.IsStatic ? "static " : "") + f.FieldType.FullName + " " + f.Name;

		static string PropertySignature(PropertyDef p) {
			var sig = p.PropertySig;
			if (sig is null)
				return p.Name;
			return sig.RetType.FullName + " " + p.Name + "(" + string.Join(", ", sig.Params.Select(x => x.FullName)) + ")";
		}

		static string EventSignature(EventDef e) => "event " + e.EventType.FullName + " " + e.Name;

		static IEnumerable<string> GetMethodFlags(MethodDef m) {
			if (m.IsStatic)
				yield return "static";
			if (m.IsAbstract)
				yield return "abstract";
			if (m.IsVirtual)
				yield return "virtual";
			if (m.IsConstructor)
				yield return "constructor";
			if (m.IsSpecialName)
				yield return "specialname";
			if (m.HasBody)
				yield return "hasbody";
		}

		static string FormatMethodDetail(MethodDef m) {
			var sb = new StringBuilder();
			sb.AppendLine("Method: " + m.FullName);
			sb.AppendLine("Token: 0x" + m.MDToken.Raw.ToString("X8", CultureInfo.InvariantCulture));
			sb.AppendLine("Signature: " + MethodSignature(m));
			sb.AppendLine("Attributes: " + m.Attributes);
			sb.AppendLine("ImplAttributes: " + m.ImplAttributes);
			sb.AppendLine("DeclaringType: " + (m.DeclaringType?.FullName ?? "-"));
			sb.AppendLine("Flags: " + string.Join(", ", GetMethodFlags(m)));
			if (m.GenericParameters.Count > 0)
				sb.AppendLine("GenericParameters: " + string.Join(", ", m.GenericParameters.Select(g => g.Name.String)));
			if (m.MethodSig is not null) {
				sb.AppendLine("ReturnType: " + m.MethodSig.RetType.FullName);
				if (m.MethodSig.Params.Count > 0) {
					sb.AppendLine("Parameters:");
					for (int i = 0; i < m.MethodSig.Params.Count; i++) {
						var name = i < m.ParamDefs.Count ? m.ParamDefs[i].Name?.String : null;
						sb.AppendLine("  [" + i + "] " + m.MethodSig.Params[i].FullName + (string.IsNullOrEmpty(name) ? "" : " " + name));
					}
				}
			}
			if (m.Overrides.Count > 0)
				sb.AppendLine("Overrides: " + string.Join(", ", m.Overrides.Select(o => o.MethodDeclaration?.FullName ?? "-")));
			AppendCustomAttributes(sb, m, "");
			if (!m.HasBody || m.Body is null) {
				sb.AppendLine("Body: (none)");
				return sb.ToString();
			}
			var body = m.Body;
			sb.AppendLine("Body:");
			sb.AppendLine("  MaxStack: " + body.MaxStack);
			sb.AppendLine("  InitLocals: " + body.InitLocals);
			sb.AppendLine("  Locals: " + body.Variables.Count);
			sb.AppendLine("  Instructions: " + body.Instructions.Count);
			sb.AppendLine("  ExceptionHandlers: " + body.ExceptionHandlers.Count);
			return sb.ToString();
		}

		static void AppendCustomAttributes(StringBuilder sb, IHasCustomAttribute owner, string indent) {
			if (owner.CustomAttributes.Count == 0)
				return;
			sb.AppendLine(indent + "CustomAttributes: " + owner.CustomAttributes.Count);
			foreach (var ca in owner.CustomAttributes)
				sb.AppendLine(indent + "  " + FormatCustomAttribute(ca));
		}

		static string FormatCustomAttribute(CustomAttribute ca) {
			var sb = new StringBuilder();
			sb.Append(ca.AttributeType.FullName);
			if (ca.ConstructorArguments.Count > 0)
				sb.Append('(').Append(string.Join(", ", ca.ConstructorArguments.Select(FormatCAArgument))).Append(')');
			if (ca.NamedArguments.Count > 0) {
				sb.Append(" { ");
				sb.Append(string.Join(", ", ca.NamedArguments.Select(a => a.Name.String + " = " + FormatCAArgument(a.Argument))));
				sb.Append(" }");
			}
			return sb.ToString();
		}

		static string FormatCAArgument(CAArgument arg) {
			var v = arg.Value;
			if (v is null)
				return "null";
			if (v is string s)
				return "\"" + Escape(s) + "\"";
			if (v is IList<CAArgument> list)
				return "[" + string.Join(", ", list.Select(FormatCAArgument)) + "]";
			if (v is CAArgument nested)
				return FormatCAArgument(nested);
			return Convert.ToString(v, CultureInfo.InvariantCulture) ?? "null";
		}

		static string FormatInstruction(Instruction instr) {
			var sb = new StringBuilder();
			sb.Append("IL_").Append(instr.Offset.ToString("X4", CultureInfo.InvariantCulture)).Append(": ").Append(instr.OpCode.Name);
			switch (instr.Operand) {
			case null:
				break;
			case string s:
				sb.Append(" \"").Append(Escape(s)).Append('"');
				break;
			case Instruction target:
				sb.Append(' ').Append(OffsetText(target));
				break;
			case Instruction[] targets:
				sb.Append(" (").Append(string.Join(", ", targets.Select(OffsetText))).Append(')');
				break;
			case IMethod method:
				sb.Append(' ').Append(method.FullName);
				break;
			case IField field:
				sb.Append(' ').Append(field.FullName);
				break;
			case ITypeDefOrRef type:
				sb.Append(' ').Append(type.FullName);
				break;
			case double d:
				sb.Append(' ').Append(d.ToString("R", CultureInfo.InvariantCulture));
				break;
			case float f:
				sb.Append(' ').Append(f.ToString("R", CultureInfo.InvariantCulture));
				break;
			default:
				sb.Append(' ').Append(Convert.ToString(instr.Operand, CultureInfo.InvariantCulture));
				break;
			}
			return sb.ToString();
		}

		static string OffsetText(Instruction? instr) =>
			instr is null ? "IL_????" : "IL_" + instr.Offset.ToString("X4", CultureInfo.InvariantCulture);

		static string FormatExceptionHandler(ExceptionHandler eh) {
			var sb = new StringBuilder();
			sb.Append(eh.HandlerType.ToString());
			sb.Append(" try ").Append(OffsetText(eh.TryStart)).Append('-').Append(OffsetText(eh.TryEnd));
			sb.Append(" handler ").Append(OffsetText(eh.HandlerStart)).Append('-').Append(OffsetText(eh.HandlerEnd));
			if (eh.FilterStart is not null)
				sb.Append(" filter ").Append(OffsetText(eh.FilterStart));
			if (eh.CatchType is not null)
				sb.Append(" catch ").Append(eh.CatchType.FullName);
			return sb.ToString();
		}

		static bool ContainsName(string? fullName, string query) =>
			fullName is not null && fullName.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;

		static bool MatchesTargetType(string? fullName, string target) {
			if (fullName is null)
				return false;
			if (string.Equals(fullName, target, StringComparison.OrdinalIgnoreCase))
				return true;
			return fullName.IndexOf(target + "<", StringComparison.OrdinalIgnoreCase) >= 0 ||
				fullName.IndexOf(target + "[", StringComparison.OrdinalIgnoreCase) >= 0 ||
				fullName.IndexOf(target + "&", StringComparison.OrdinalIgnoreCase) >= 0 ||
				fullName.IndexOf(target + "*", StringComparison.OrdinalIgnoreCase) >= 0;
		}

		static string? GetSuspiciousNameReason(string name) {
			if (string.IsNullOrEmpty(name))
				return "empty";
			foreach (var c in name) {
				if (char.IsControl(c))
					return "control-character";
			}
			foreach (var c in name) {
				if (c > 0x7F)
					return "non-ascii";
			}
			foreach (var c in name) {
				if (char.IsWhiteSpace(c))
					return "whitespace";
			}
			return null;
		}

		static bool HasNonAscii(string name) {
			foreach (var c in name) {
				if (c > 0x7F)
					return true;
			}
			return false;
		}

		static string? FindMatchingAttribute(IHasCustomAttribute owner, string query) {
			foreach (var ca in owner.CustomAttributes) {
				var name = ca.AttributeType.FullName;
				if (name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
					return name;
			}
			return null;
		}

		static string FormatAssemblySummary(LoadedAssembly a) {
			var m = a.Module;
			return "Opened assembly '" + a.Id + "'\n" +
				"Path: " + a.Path + "\n" +
				"Module: " + m.Name + "\n" +
				"Runtime: " + m.RuntimeVersion + "\n" +
				"Types: " + m.GetTypes().Count();
		}

		static string FormatAssemblyInfo(LoadedAssembly a) {
			var m = a.Module;
			var sb = new StringBuilder();
			sb.AppendLine("Id: " + a.Id);
			sb.AppendLine("Path: " + a.Path);
			sb.AppendLine("Module: " + m.Name);
			if (m.Assembly is not null)
				sb.AppendLine("Assembly: " + m.Assembly.FullName);
			sb.AppendLine("Kind: " + m.Kind);
			sb.AppendLine("Machine: " + m.Machine);
			sb.AppendLine("Runtime: " + m.RuntimeVersion);
			sb.AppendLine("Types: " + m.GetTypes().Count());
			sb.AppendLine("EntryPoint: " + (m.EntryPoint is null ? "-" : m.EntryPoint.FullName));

			var refs = m.GetAssemblyRefs().ToList();
			sb.AppendLine("References: " + refs.Count);
			foreach (var r in refs)
				sb.AppendLine("  " + r.FullName);
			return sb.ToString();
		}

		static string FormatType(TypeDef t) {
			var sb = new StringBuilder();
			sb.AppendLine("Type: " + t.FullName);
			sb.AppendLine("Token: 0x" + t.MDToken.Raw.ToString("X8", CultureInfo.InvariantCulture));
			sb.AppendLine("Namespace: " + (t.Namespace.String ?? ""));
			sb.AppendLine("Attributes: " + t.Attributes);
			sb.AppendLine("BaseType: " + (t.BaseType is null ? "-" : t.BaseType.FullName));
			if (t.IsNested)
				sb.AppendLine("DeclaringType: " + (t.DeclaringType?.FullName ?? "-"));
			if (t.Interfaces.Count > 0)
				sb.AppendLine("Interfaces: " + string.Join(", ", t.Interfaces.Select(i => i.Interface.FullName)));
			if (t.GenericParameters.Count > 0)
				sb.AppendLine("GenericParameters: " + string.Join(", ", t.GenericParameters.Select(g => g.Name)));

			var attrs = t.CustomAttributes.Select(c => c.AttributeType.FullName).ToList();
			if (attrs.Count > 0)
				sb.AppendLine("CustomAttributes: " + string.Join(", ", attrs));

			sb.AppendLine();
			sb.AppendLine("Fields: " + t.Fields.Count);
			foreach (var f in t.Fields) {
				sb.Append("  0x" + f.MDToken.Raw.ToString("X8", CultureInfo.InvariantCulture) + "  ");
				sb.Append(f.Attributes.ToString() + "  ");
				sb.Append(f.FieldType.FullName + " " + f.Name);
				if (f.HasConstant)
					sb.Append(" = " + FormatConstant(f.Constant));
				sb.AppendLine();
			}

			sb.AppendLine();
			sb.AppendLine("Methods: " + t.Methods.Count);
			foreach (var m in t.Methods)
				sb.AppendLine("  0x" + m.MDToken.Raw.ToString("X8", CultureInfo.InvariantCulture) + "  " + m.FullName);

			if (t.Properties.Count > 0) {
				sb.AppendLine();
				sb.AppendLine("Properties: " + t.Properties.Count);
				foreach (var p in t.Properties)
					sb.AppendLine("  " + p.FullName);
			}
			if (t.Events.Count > 0) {
				sb.AppendLine();
				sb.AppendLine("Events: " + t.Events.Count);
				foreach (var e in t.Events)
					sb.AppendLine("  " + e.FullName);
			}
			if (t.NestedTypes.Count > 0) {
				sb.AppendLine();
				sb.AppendLine("NestedTypes: " + t.NestedTypes.Count);
				foreach (var n in t.NestedTypes)
					sb.AppendLine("  " + n.FullName);
			}
			return sb.ToString();
		}

		static string FormatConstant(Constant? constant) {
			if (constant is null)
				return "null";
			if (constant.Value is null)
				return "null";
			if (constant.Value is string s)
				return "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
			if (constant.Value is char c)
				return "'" + c + "'";
			return Convert.ToString(constant.Value, CultureInfo.InvariantCulture) ?? "null";
		}

		TypeDef ResolveTypeOrThrow(ModuleDef module, string name) {
			var type = AssemblySession.TryResolveType(module, name, out var error);
			if (type is null)
				throw new InvalidOperationException(error ?? ("Type '" + name + "' not found."));
			return type;
		}

		MethodDef ResolveMethodOrThrow(TypeDef type, string name) {
			var method = AssemblySession.TryResolveMethod(type, name, out var error);
			if (method is null)
				throw new InvalidOperationException(error ?? ("Method '" + name + "' not found."));
			return method;
		}

		static string Escape(string s) => s
			.Replace("\\", "\\\\")
			.Replace("\r", "\\r")
			.Replace("\n", "\\n")
			.Replace("\t", "\\t");

		static uint ParseToken(string s) {
			s = s.Trim();
			if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
				return uint.Parse(s.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
			if (s.StartsWith("#", StringComparison.Ordinal))
				return uint.Parse(s.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
			return uint.Parse(s, CultureInfo.InvariantCulture);
		}

		static int Clamp(int value, int min, int max) {
			if (value < min)
				return min;
			if (value > max)
				return max;
			return value;
		}

		static string ReqString(JObject args, string name) {
			var v = args[name];
			if (v is null || v.Type == JTokenType.Null || v.Type == JTokenType.Undefined)
				throw new InvalidOperationException("Missing required argument '" + name + "'.");
			var s = v.Type == JTokenType.String ? (string?)v : v.ToString();
			if (string.IsNullOrEmpty(s))
				throw new InvalidOperationException("Argument '" + name + "' is empty.");
			return s!;
		}

		static string? OptString(JObject args, string name) {
			var v = args[name];
			if (v is null || v.Type == JTokenType.Null || v.Type == JTokenType.Undefined)
				return null;
			var s = v.Type == JTokenType.String ? (string?)v : v.ToString();
			return string.IsNullOrEmpty(s) ? null : s;
		}

		static bool OptBool(JObject args, string name, bool defaultValue) {
			var v = args[name];
			if (v is null || v.Type == JTokenType.Null || v.Type == JTokenType.Undefined)
				return defaultValue;
			if (v.Type == JTokenType.Boolean)
				return (bool)v;
			if (bool.TryParse(v.ToString(), out bool result))
				return result;
			return defaultValue;
		}

		static int OptInt(JObject args, string name, int defaultValue) {
			var v = args[name];
			if (v is null || v.Type == JTokenType.Null || v.Type == JTokenType.Undefined)
				return defaultValue;
			if (v.Type == JTokenType.Integer)
				return (int)v;
			if (int.TryParse(v.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int result))
				return result;
			return defaultValue;
		}

		static JObject Prop(string type, string description) =>
			new JObject {
				["type"] = type,
				["description"] = description
			};

		static JObject BoolProp(string description) => Prop("boolean", description);

		static JObject AssemblyProp() =>
			Prop("string", "Assembly id, file name or full path. Defaults to the last opened assembly.");

		static JObject TypeProp() =>
			Prop("string", "Full type name ('Ns.Outer/Nested'), simple name, or MD token such as '0x02000001'.");

		static JObject OffsetProp() => IntProp("Number of results to skip. Default: 0.");

		static JObject LimitProp(int defaultValue) =>
			IntProp("Maximum number of results. Default: " + defaultValue.ToString(CultureInfo.InvariantCulture) + ".");

		static JObject IntProp(string description) => Prop("integer", description);

		static JObject EnumProp(string description, params string[] values) {
			var arr = new JArray();
			foreach (var v in values)
				arr.Add(v);
			return new JObject {
				["type"] = "string",
				["description"] = description,
				["enum"] = arr
			};
		}

		static JObject LanguageProp() =>
			EnumProp("Decompiler language. Default: C#.", "C#", "IL");

		static JObject Schema(JObject properties, params string[] required) {
			var schema = new JObject {
				["type"] = "object",
				["properties"] = properties
			};
			if (required.Length > 0) {
				var arr = new JArray();
				foreach (var r in required)
					arr.Add(r);
				schema["required"] = arr;
			}
			else
				schema["required"] = new JArray();
			schema["additionalProperties"] = false;
			return schema;
		}
	}
}
