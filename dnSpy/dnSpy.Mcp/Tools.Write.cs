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
using System.IO;
using System.Linq;
using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Newtonsoft.Json.Linq;

namespace dnSpy.Mcp {
	public sealed partial class ToolCatalog {
		void AddWriteTools() {
			tools.Add(new ToolDef(
				"set_write_mode",
				"Enable or disable write mode for this MCP session. Every mutating tool requires write mode.",
				Schema(new JObject {
					["enabled"] = BoolProp("true to enable writes, false to go back to read-only.")
				}, "enabled"),
				args => {
					bool enabled = OptBool(args, "enabled", false);
					bool state = Write.SetEnabledResult(enabled);
					return ToolOutcome.Ok("Write mode is now " + (state ? "ON" : "OFF") + ".");
				}));

			tools.Add(new ToolDef(
				"rename_type",
				"Rename a type (and optionally move it to another namespace).",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp(),
					["new_name"] = Prop("string", "New simple type name."),
					["new_namespace"] = Prop("string", "Optional new namespace. Nested types can't change namespace.")
				}, "type", "new_name"),
				args => RenameType(args)));

			tools.Add(new ToolDef(
				"rename_member",
				"Rename a method, field, property or event.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp(),
					["kind"] = EnumProp("Member kind. Default: method.", "method", "field", "property", "event"),
					["member"] = Prop("string", "Current member name, signature or unique substring."),
					["new_name"] = Prop("string", "New member name.")
				}, "type", "member", "new_name"),
				args => RenameMember(args)));

			tools.Add(new ToolDef(
				"add_type",
				"Add a new top-level type to an assembly.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["namespace"] = Prop("string", "Namespace. Default: global namespace."),
					["name"] = Prop("string", "Type name."),
					["kind"] = EnumProp("Type kind. Default: class.", "class", "struct", "interface", "enum"),
					["base_type"] = Prop("string", "Optional base type full name (class only)."),
					["interfaces"] = new JObject {
						["type"] = "array",
						["description"] = "Interface full names.",
						["items"] = Prop("string", "Interface full name.")
					}
				}, "name"),
				args => AddType(args)));

			tools.Add(new ToolDef(
				"add_method",
				"Add a method to a type. Non-abstract methods require a JSON IL body.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp(),
					["name"] = Prop("string", "Method name."),
					["return_type"] = Prop("string", "Return type full name. Default: System.Void."),
					["params"] = new JObject {
						["type"] = "array",
						["description"] = "Parameters, each { name, type }.",
						["items"] = new JObject {
							["type"] = "object",
							["properties"] = new JObject {
								["name"] = Prop("string", "Parameter name."),
								["type"] = Prop("string", "Parameter type full name.")
							}
						}
					},
					["static"] = BoolProp("Make the method static. Default: false."),
					["virtual"] = BoolProp("Make the method virtual. Default: false."),
					["abstract"] = BoolProp("Make the method abstract (no body). Default: false."),
					["body"] = ArrProp("JSON IL instructions."),
					["locals"] = new JObject {
						["type"] = "array",
						["description"] = "Local variable type names.",
						["items"] = Prop("string", "Type full name.")
					},
					["max_stack"] = IntProp("Optional max stack size. Computed when omitted."),
					["init_locals"] = BoolProp("Emit .locals init. Default: true when locals exist.")
				}, "type", "name"),
				args => AddMethod(args)));

			tools.Add(new ToolDef(
				"add_field",
				"Add a field to a type.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp(),
					["name"] = Prop("string", "Field name."),
					["field_type"] = Prop("string", "Field type full name."),
					["static"] = BoolProp("Make the field static. Default: false."),
					["literal"] = BoolProp("Make the field a literal (requires constant). Default: false."),
					["constant"] = new JObject { ["description"] = "Optional constant value (string, number, bool...)." }
				}, "type", "name", "field_type"),
				args => AddField(args)));

			tools.Add(new ToolDef(
				"add_property",
				"Add a property (with optional getter/setter methods) to a type.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp(),
					["name"] = Prop("string", "Property name."),
					["property_type"] = Prop("string", "Property type full name."),
					["getter"] = Prop("string", "true/false or a getter method name. Default: no getter."),
					["setter"] = Prop("string", "true/false or a setter method name. Default: no setter."),
					["backing_field"] = Prop("string", "Optional backing field name used by the generated accessors.")
				}, "type", "name", "property_type"),
				args => AddProperty(args)));

			tools.Add(new ToolDef(
				"add_event",
				"Add an event (with empty add/remove accessors) to a type.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp(),
					["name"] = Prop("string", "Event name."),
					["event_type"] = Prop("string", "Delegate type full name.")
				}, "type", "name", "event_type"),
				args => AddEvent(args)));

			tools.Add(new ToolDef(
				"remove_type",
				"Remove a type from its module (or from its declaring type when nested).",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp()
				}, "type"),
				args => RemoveType(args)));

			tools.Add(new ToolDef(
				"remove_method",
				"Remove a method from a type.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp(),
					["method"] = Prop("string", "Method name, signature or unique substring.")
				}, "type", "method"),
				args => {
					var a = GetWriteAssembly(args);
					var type = ResolveTypeOrThrow(a.Module, ReqString(args, "type"));
					return RemoveMethodCore(a, type, ReqString(args, "method"));
				}));

			tools.Add(new ToolDef(
				"remove_member",
				"Remove a method, field, property or event from a type.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp(),
					["kind"] = EnumProp("Member kind. Default: method.", "method", "field", "property", "event"),
					["member"] = Prop("string", "Member name, signature or unique substring.")
				}, "type", "member"),
				args => {
					var a = GetWriteAssembly(args);
					var type = ResolveTypeOrThrow(a.Module, ReqString(args, "type"));
					var kind = (OptString(args, "kind") ?? "method").ToLowerInvariant();
					var member = ReqString(args, "member");
					switch (kind) {
					case "method": return RemoveMethodCore(a, type, member);
					case "field": return RemoveFieldCore(a, type, member);
					case "property": return RemovePropertyCore(a, type, member);
					case "event": return RemoveEventCore(a, type, member);
					default:
						throw new McpToolException(McpErrorCode.InvalidArgument, "kind must be method, field, property or event.");
					}
				}));

			tools.Add(new ToolDef(
				"set_field_constant",
				"Set a field's constant value (and optionally make it a literal).",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp(),
					["field"] = Prop("string", "Field name or unique substring."),
					["value"] = new JObject { ["description"] = "New constant value." },
					["literal"] = BoolProp("Also set the field to literal. Default: false.")
				}, "type", "field", "value"),
				args => SetFieldConstant(args)));

			tools.Add(new ToolDef(
				"set_method_attributes",
				"Replace a method's attributes and/or implementation attributes.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp(),
					["method"] = Prop("string", "Method name, signature or unique substring."),
					["attributes"] = Prop("string", "MethodAttributes flags, eg 'Public, Static, HideBySig'."),
					["impl_attributes"] = Prop("string", "MethodImplAttributes flags, eg 'IL, Managed'.")
				}, "type", "method"),
				args => SetMethodAttributes(args)));

			tools.Add(new ToolDef(
				"add_custom_attribute",
				"Add a custom attribute to an assembly, module, type or member.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["target"] = EnumProp("Attribute target. Default: type.", "assembly", "module", "type", "method", "field", "property", "event"),
					["type"] = Prop("string", "Declaring type for member targets."),
					["member"] = Prop("string", "Member name for member targets."),
					["attribute_type"] = Prop("string", "Attribute type full name."),
					["ctor_args"] = ArrProp("Constructor argument values."),
					["named_args"] = ArrProp("Named arguments: [{ name, value, is_field }].")
				}, "attribute_type"),
				args => AddCustomAttribute(args)));

			tools.Add(new ToolDef(
				"add_assembly_reference",
				"Add an assembly reference. Not supported by dnlib's public API (returns UNSUPPORTED).",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["path"] = Prop("string", "Path to the referenced assembly."),
					["name"] = Prop("string", "Assembly simple name."),
					["version"] = Prop("string", "Assembly version, eg 1.0.0.0."),
					["public_key_token"] = Prop("string", "Public key token hex.")
				}),
				args => {
					GetWriteAssembly(args);
					throw new McpToolException(McpErrorCode.Unsupported,
						"dnlib can't persist a new AssemblyRef row (ModuleDefMD metadata rows are fixed). " +
						"Use dnSpy's assembly editor, or reference a type from that assembly so the reference is emitted on save.");
				}));

			tools.Add(new ToolDef(
				"remove_assembly_reference",
				"Remove an assembly reference. Not supported by dnlib's public API (returns UNSUPPORTED).",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["name"] = Prop("string", "Assembly name or full name.")
				}, "name"),
				args => {
					GetWriteAssembly(args);
					throw new McpToolException(McpErrorCode.Unsupported,
						"dnlib doesn't expose a public API to remove AssemblyRef rows from a loaded module.");
				}));

			tools.Add(new ToolDef(
				"set_method_body",
				"Replace a method body with a JSON IL body.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp(),
					["method"] = Prop("string", "Method name, signature or unique substring."),
					["instructions"] = ArrProp("JSON IL instructions."),
					["locals"] = new JObject {
						["type"] = "array",
						["description"] = "Local variable type names.",
						["items"] = Prop("string", "Type full name.")
					},
					["max_stack"] = IntProp("Optional max stack size. Computed when omitted."),
					["init_locals"] = BoolProp("Emit .locals init. Default: true when locals exist.")
				}, "type", "method", "instructions"),
				args => SetMethodBody(args)));

			tools.Add(new ToolDef(
				"patch_bytes",
				"Patch raw bytes into a copy of the assembly file (never the loaded source file).",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["rva"] = IntProp("RVA to patch. Give this or file_offset."),
					["file_offset"] = IntProp("File offset to patch. Give this or rva."),
					["hex"] = Prop("string", "Bytes to write, eg '90 90' or '4D5A'."),
					["output_path"] = Prop("string", "Output file. Default: <name>.patched<ext> next to the source."),
					["overwrite"] = BoolProp("Overwrite an existing output file. Default: false.")
				}, "hex"),
				args => PatchBytes(args)));

			tools.Add(new ToolDef(
				"save_assembly",
				"Write the (modified) assembly to a new file. Never overwrites the loaded source file.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["output_path"] = Prop("string", "Output file. Default: <name>.patched<ext> next to the source."),
					["overwrite"] = BoolProp("Overwrite an existing output file. Default: false.")
				}),
				args => SaveAssembly(args)));

			tools.Add(new ToolDef(
				"save_module",
				"Write the current module to a new file (same as save_assembly for single-module assemblies).",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["output_path"] = Prop("string", "Output file. Default: <name>.patched<ext> next to the source."),
					["overwrite"] = BoolProp("Overwrite an existing output file. Default: false.")
				}),
				args => SaveAssembly(args)));

			tools.Add(new ToolDef(
				"save_all",
				"Write every loaded assembly into a directory.",
				Schema(new JObject {
					["output_directory"] = Prop("string", "Destination directory."),
					["overwrite"] = BoolProp("Overwrite existing files. Default: false.")
				}, "output_directory"),
				args => SaveAll(args)));

			tools.Add(new ToolDef(
				"add_resource",
				"Add an embedded or file-linked resource to an assembly.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["name"] = Prop("string", "Resource name. Default: the file name."),
					["file_path"] = Prop("string", "File whose bytes become the resource."),
					["linked"] = BoolProp("Create a file-linked resource instead of an embedded one. Default: false.")
				}, "file_path"),
				args => AddResource(args)));

			tools.Add(new ToolDef(
				"replace_resource",
				"Replace an embedded or file-linked resource's content, keeping its name and position.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["name"] = Prop("string", "Resource name."),
					["file_path"] = Prop("string", "File with the new content.")
				}, "name", "file_path"),
				args => ReplaceResource(args)));

			tools.Add(new ToolDef(
				"remove_resource",
				"Remove a resource by name.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["name"] = Prop("string", "Resource name.")
				}, "name"),
				args => RemoveResource(args)));

			tools.Add(new ToolDef(
				"undo_last_write",
				"Undo the most recent write operation that is still undoable.",
				Schema(new JObject()),
				args => {
					Write.RequireWrite();
					if (!Write.TryUndoLast(out var message))
						return ToolOutcome.Error(McpErrorCode.NotFound, message);
					return ToolOutcome.Ok(message);
				}));
		}

		#region Write tool implementations
		LoadedAssembly GetWriteAssembly(JObject args) => session.Get(OptString(args, "assembly"));

		ToolOutcome RenameType(JObject args) {
			var a = GetWriteAssembly(args);
			var module = a.Module;
			var type = ResolveTypeOrThrow(module, ReqString(args, "type"));
			var newName = ReqString(args, "new_name");
			var newNamespace = OptString(args, "new_namespace");

			if (type.IsGlobalModuleType)
				throw new McpToolException(McpErrorCode.InvalidArgument, "Can't rename <Module>.");
			if (type.IsNested && newNamespace is not null)
				throw new McpToolException(McpErrorCode.InvalidArgument, "Nested types can't get a new namespace.");

			var targetNamespace = newNamespace ?? type.Namespace.String ?? string.Empty;
			if (type.IsNested) {
				if (type.DeclaringType!.NestedTypes.Any(t => t != type && string.Equals(t.Name.String, newName, StringComparison.Ordinal)))
					throw new McpToolException(McpErrorCode.InvalidArgument,
						"Type '" + newName + "' already exists in '" + type.DeclaringType.FullName + "'.");
			}
			else if (module.Types.Any(t => t != type &&
				string.Equals(t.Namespace.String ?? string.Empty, targetNamespace, StringComparison.Ordinal) &&
				string.Equals(t.Name.String, newName, StringComparison.Ordinal)))
				throw new McpToolException(McpErrorCode.InvalidArgument,
					"Type '" + (targetNamespace.Length == 0 ? newName : targetNamespace + "." + newName) + "' already exists.");

			var oldName = type.Name.String;
			var oldNamespace = type.Namespace.String ?? string.Empty;
			var summary = "rename type " + type.FullName + " -> " + newName;
			return Write.Execute("rename_type", a.Id, summary, () => {
				type.Name = newName;
				if (!type.IsNested)
					type.Namespace = targetNamespace;
				return ToolOutcome.Ok("Renamed type to '" + type.FullName + "'.");
			}, () => {
				type.Name = oldName;
				if (!type.IsNested)
					type.Namespace = oldNamespace;
			});
		}

		ToolOutcome RenameMember(JObject args) {
			var a = GetWriteAssembly(args);
			var type = ResolveTypeOrThrow(a.Module, ReqString(args, "type"));
			var kind = (OptString(args, "kind") ?? "method").ToLowerInvariant();
			var memberName = ReqString(args, "member");
			var newName = ReqString(args, "new_name");

			switch (kind) {
			case "method": {
				var member = ResolveMethodOrThrow(type, memberName);
				if (type.Methods.Any(m => m != member && string.Equals(m.Name.String, newName, StringComparison.Ordinal)))
					throw new McpToolException(McpErrorCode.InvalidArgument, "Method '" + newName + "' already exists in '" + type.FullName + "'.");
				var old = member.Name.String;
				return Write.Execute("rename_member", a.Id, "rename method " + member.FullName + " -> " + newName, () => {
					member.Name = newName;
					return ToolOutcome.Ok("Renamed method to '" + member.Name + "'.");
				}, () => member.Name = old);
			}
			case "field": {
				var member = FindMemberOrThrow(type.Fields, memberName, "field", type.FullName);
				if (type.Fields.Any(f => f != member && string.Equals(f.Name.String, newName, StringComparison.Ordinal)))
					throw new McpToolException(McpErrorCode.InvalidArgument, "Field '" + newName + "' already exists in '" + type.FullName + "'.");
				var old = member.Name.String;
				return Write.Execute("rename_member", a.Id, "rename field " + member.FullName + " -> " + newName, () => {
					member.Name = newName;
					return ToolOutcome.Ok("Renamed field to '" + member.Name + "'.");
				}, () => member.Name = old);
			}
			case "property": {
				var member = FindMemberOrThrow(type.Properties, memberName, "property", type.FullName);
				if (type.Properties.Any(p => p != member && string.Equals(p.Name.String, newName, StringComparison.Ordinal)))
					throw new McpToolException(McpErrorCode.InvalidArgument, "Property '" + newName + "' already exists in '" + type.FullName + "'.");
				var old = member.Name.String;
				return Write.Execute("rename_member", a.Id, "rename property " + member.FullName + " -> " + newName, () => {
					member.Name = newName;
					return ToolOutcome.Ok("Renamed property to '" + member.Name + "'.");
				}, () => member.Name = old);
			}
			case "event": {
				var member = FindMemberOrThrow(type.Events, memberName, "event", type.FullName);
				if (type.Events.Any(e => e != member && string.Equals(e.Name.String, newName, StringComparison.Ordinal)))
					throw new McpToolException(McpErrorCode.InvalidArgument, "Event '" + newName + "' already exists in '" + type.FullName + "'.");
				var old = member.Name.String;
				return Write.Execute("rename_member", a.Id, "rename event " + member.FullName + " -> " + newName, () => {
					member.Name = newName;
					return ToolOutcome.Ok("Renamed event to '" + member.Name + "'.");
				}, () => member.Name = old);
			}
			default:
				throw new McpToolException(McpErrorCode.InvalidArgument, "kind must be method, field, property or event.");
			}
		}

		ToolOutcome AddType(JObject args) {
			var a = GetWriteAssembly(args);
			var module = a.Module;
			var ns = OptString(args, "namespace") ?? string.Empty;
			var name = ReqString(args, "name");
			var kind = (OptString(args, "kind") ?? "class").ToLowerInvariant();
			var baseName = OptString(args, "base_type");
			var interfaces = new List<ITypeDefOrRef>();
			if (args["interfaces"] is JArray ifaceArray) {
				foreach (var token in ifaceArray)
					interfaces.Add(IlBodyBuilder.ResolveTypeRef(module, token.ToString()));
			}

			if (module.Types.Any(t => string.Equals(t.Namespace.String ?? string.Empty, ns, StringComparison.Ordinal) &&
				string.Equals(t.Name.String, name, StringComparison.Ordinal)))
				throw new McpToolException(McpErrorCode.InvalidArgument,
					"Type '" + (ns.Length == 0 ? name : ns + "." + name) + "' already exists.");

			var summary = "add " + kind + " " + (ns.Length == 0 ? name : ns + "." + name);
			TypeDefUser? created = null;
			return Write.Execute("add_type", a.Id, summary, () => {
				var td = new TypeDefUser(ns, name);
				switch (kind) {
				case "class":
					td.Attributes = TypeAttributes.Public;
					td.BaseType = baseName is null ? module.CorLibTypes.Object.ToTypeDefOrRef() : IlBodyBuilder.ResolveTypeRef(module, baseName);
					break;
				case "struct":
					td.Attributes = TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.SequentialLayout;
					td.BaseType = IlBodyBuilder.ResolveTypeRef(module, "System.ValueType");
					break;
				case "interface":
					td.Attributes = TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract;
					break;
				case "enum":
					td.Attributes = TypeAttributes.Public | TypeAttributes.Sealed;
					td.BaseType = IlBodyBuilder.ResolveTypeRef(module, "System.Enum");
					td.Fields.Add(new FieldDefUser("value__",
						new FieldSig(module.CorLibTypes.Int32),
						FieldAttributes.Public | FieldAttributes.SpecialName | FieldAttributes.RTSpecialName));
					break;
				default:
					throw new McpToolException(McpErrorCode.InvalidArgument, "kind must be class, struct, interface or enum.");
				}
				foreach (var iface in interfaces)
					td.Interfaces.Add(new InterfaceImplUser(iface));
				module.Types.Add(td);
				created = td;
				return ToolOutcome.Ok("Added " + kind + " '" + td.FullName + "'.");
			}, () => {
				if (created is not null)
					module.Types.Remove(created);
			});
		}

		ToolOutcome AddMethod(JObject args) {
			var a = GetWriteAssembly(args);
			var module = a.Module;
			var type = ResolveTypeOrThrow(module, ReqString(args, "type"));
			var name = ReqString(args, "name");
			var returnType = IlBodyBuilder.ResolveTypeSig(module, OptString(args, "return_type") ?? "System.Void");

			var paramNames = new List<string?>();
			var paramTypes = new List<TypeSig>();
			if (args["params"] is JArray paramArray) {
				foreach (var token in paramArray) {
					if (token is not JObject param)
						throw new McpToolException(McpErrorCode.InvalidArgument, "'params' entries must be { name, type } objects.");
					var typeName = param["type"]?.ToString();
					if (string.IsNullOrWhiteSpace(typeName))
						throw new McpToolException(McpErrorCode.InvalidArgument, "Parameter '" + param["name"] + "' has no type.");
					paramNames.Add(param["name"]?.ToString());
					paramTypes.Add(IlBodyBuilder.ResolveTypeSig(module, typeName!));
				}
			}

			bool isStatic = OptBool(args, "static", false);
			bool isVirtual = OptBool(args, "virtual", false);
			bool isAbstract = OptBool(args, "abstract", false);
			var bodyToken = args["body"] as JArray;
			if (!isAbstract && bodyToken is null)
				throw new McpToolException(McpErrorCode.InvalidArgument, "'body' is required for a non-abstract method.");

			var methodSig = isStatic
				? (paramTypes.Count == 0 ? MethodSig.CreateStatic(returnType) : MethodSig.CreateStatic(returnType, paramTypes.ToArray()))
				: (paramTypes.Count == 0 ? MethodSig.CreateInstance(returnType) : MethodSig.CreateInstance(returnType, paramTypes.ToArray()));

			var attrs = MethodAttributes.Public | MethodAttributes.HideBySig;
			if (isStatic)
				attrs |= MethodAttributes.Static;
			if (isVirtual || isAbstract)
				attrs |= MethodAttributes.Virtual;
			if (isAbstract)
				attrs |= MethodAttributes.Abstract;

			int? maxStack = args["max_stack"] is null || args["max_stack"]!.Type == JTokenType.Null ? (int?)null : OptInt(args, "max_stack", 0);
			bool? initLocals = args["init_locals"] is null || args["init_locals"]!.Type == JTokenType.Null ? (bool?)null : OptBool(args, "init_locals", true);

			var summary = "add method " + type.FullName + "::" + name;
			MethodDefUser? created = null;
			return Write.Execute("add_method", a.Id, summary, () => {
				var md = new MethodDefUser(name, methodSig, attrs);
				type.Methods.Add(md);
				for (int i = 0; i < paramNames.Count; i++) {
					var paramName = paramNames[i];
					if (!string.IsNullOrEmpty(paramName))
						md.ParamDefs.Add(new ParamDefUser(paramName, (ushort)(i + 1)));
				}
				if (!isAbstract) {
					var body = IlBodyBuilder.Build(module, md, bodyToken!, args["locals"] as JArray, maxStack, initLocals);
					md.Body = body;
				}
				created = md;
				return ToolOutcome.Ok("Added method '" + md.FullName + "' (token assigned on save).");
			}, () => {
				if (created is not null)
					type.Methods.Remove(created);
			});
		}

		ToolOutcome AddField(JObject args) {
			var a = GetWriteAssembly(args);
			var module = a.Module;
			var type = ResolveTypeOrThrow(module, ReqString(args, "type"));
			var name = ReqString(args, "name");
			var fieldType = IlBodyBuilder.ResolveTypeSig(module, ReqString(args, "field_type"));
			bool isStatic = OptBool(args, "static", false);
			bool isLiteral = OptBool(args, "literal", false);
			var constantToken = args["constant"];

			if (type.Fields.Any(f => string.Equals(f.Name.String, name, StringComparison.Ordinal)))
				throw new McpToolException(McpErrorCode.InvalidArgument, "Field '" + name + "' already exists in '" + type.FullName + "'.");
			if (isLiteral && (constantToken is null || constantToken.Type == JTokenType.Null || constantToken.Type == JTokenType.Undefined))
				throw new McpToolException(McpErrorCode.InvalidArgument, "A literal field requires a 'constant' value.");

			var attrs = FieldAttributes.Public;
			if (isStatic)
				attrs |= FieldAttributes.Static;
			if (isLiteral)
				attrs |= FieldAttributes.Literal;

			object? constant = null;
			ElementType constantType = ElementType.Void;
			if (constantToken is not null && constantToken.Type != JTokenType.Null && constantToken.Type != JTokenType.Undefined) {
				constantType = GetConstantElementType(fieldType);
				constant = ConvertConstantValue(fieldType, constantToken);
			}

			var summary = "add field " + type.FullName + "::" + name;
			FieldDefUser? created = null;
			return Write.Execute("add_field", a.Id, summary, () => {
				var fd = new FieldDefUser(name, new FieldSig(fieldType), attrs);
				if (constantToken is not null && constantToken.Type != JTokenType.Null && constantToken.Type != JTokenType.Undefined)
					fd.Constant = new ConstantUser(constant, constantType);
				type.Fields.Add(fd);
				created = fd;
				return ToolOutcome.Ok("Added field '" + fd.FullName + "'.");
			}, () => {
				if (created is not null)
					type.Fields.Remove(created);
			});
		}

		ToolOutcome AddProperty(JObject args) {
			var a = GetWriteAssembly(args);
			var module = a.Module;
			var type = ResolveTypeOrThrow(module, ReqString(args, "type"));
			var name = ReqString(args, "name");
			var propertyType = IlBodyBuilder.ResolveTypeSig(module, ReqString(args, "property_type"));
			var getterName = OptNameOrBool(args, "getter", "get_" + name);
			var setterName = OptNameOrBool(args, "setter", "set_" + name);
			var backingName = OptString(args, "backing_field");

			if (getterName is null && setterName is null)
				throw new McpToolException(McpErrorCode.InvalidArgument, "Provide 'getter' and/or 'setter'.");
			if (type.Properties.Any(p => string.Equals(p.Name.String, name, StringComparison.Ordinal)))
				throw new McpToolException(McpErrorCode.InvalidArgument, "Property '" + name + "' already exists in '" + type.FullName + "'.");

			FieldDef? backing = null;
			if (backingName is not null)
				backing = FindMemberOrThrow(type.Fields, backingName, "field", type.FullName);
			bool isStatic = backing?.IsStatic ?? false;

			if (getterName is not null && type.Methods.Any(m => string.Equals(m.Name.String, getterName, StringComparison.Ordinal)))
				throw new McpToolException(McpErrorCode.InvalidArgument, "Method '" + getterName + "' already exists in '" + type.FullName + "'.");
			if (setterName is not null && type.Methods.Any(m => string.Equals(m.Name.String, setterName, StringComparison.Ordinal)))
				throw new McpToolException(McpErrorCode.InvalidArgument, "Method '" + setterName + "' already exists in '" + type.FullName + "'.");

			var methodAttrs = MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig |
				(isStatic ? MethodAttributes.Static : 0);
			var summary = "add property " + type.FullName + "::" + name;

			PropertyDefUser? createdProperty = null;
			MethodDefUser? createdGetter = null;
			MethodDefUser? createdSetter = null;
			return Write.Execute("add_property", a.Id, summary, () => {
				if (getterName is not null) {
					var getterSig = isStatic ? MethodSig.CreateStatic(propertyType) : MethodSig.CreateInstance(propertyType);
					var getter = new MethodDefUser(getterName, getterSig, methodAttrs);
					var instructions = new List<Instruction>();
					if (backing is not null) {
						if (isStatic)
							instructions.Add(Instruction.Create(OpCodes.Ldsfld, backing));
						else {
							instructions.Add(ArgInstruction(0));
							instructions.Add(Instruction.Create(OpCodes.Ldfld, backing));
						}
					}
					else
						instructions.Add(DefaultValueInstruction(propertyType));
					instructions.Add(Instruction.Create(OpCodes.Ret));
					getter.Body = BuildSimpleBody(instructions);
					getter.IsGetter = true;
					type.Methods.Add(getter);
					createdGetter = getter;
				}

				if (setterName is not null) {
					var setterSig = isStatic
						? MethodSig.CreateStatic(module.CorLibTypes.Void, propertyType)
						: MethodSig.CreateInstance(module.CorLibTypes.Void, propertyType);
					var setter = new MethodDefUser(setterName, setterSig, methodAttrs);
					var instructions = new List<Instruction>();
					if (backing is not null) {
						if (isStatic) {
							instructions.Add(ArgInstruction(0));
							instructions.Add(Instruction.Create(OpCodes.Stsfld, backing));
						}
						else {
							instructions.Add(ArgInstruction(0));
							instructions.Add(ArgInstruction(1));
							instructions.Add(Instruction.Create(OpCodes.Stfld, backing));
						}
					}
					instructions.Add(Instruction.Create(OpCodes.Ret));
					setter.Body = BuildSimpleBody(instructions);
					setter.IsSetter = true;
					type.Methods.Add(setter);
					createdSetter = setter;
				}

				var propertySig = isStatic ? PropertySig.CreateStatic(propertyType) : PropertySig.CreateInstance(propertyType);
				var property = new PropertyDefUser(name, propertySig);
				if (createdGetter is not null)
					property.GetMethod = createdGetter;
				if (createdSetter is not null)
					property.SetMethod = createdSetter;
				type.Properties.Add(property);
				createdProperty = property;
				return ToolOutcome.Ok("Added property '" + property.FullName + "'.");
			}, () => {
				if (createdGetter is not null)
					type.Methods.Remove(createdGetter);
				if (createdSetter is not null)
					type.Methods.Remove(createdSetter);
				if (createdProperty is not null)
					type.Properties.Remove(createdProperty);
			});
		}

		ToolOutcome AddEvent(JObject args) {
			var a = GetWriteAssembly(args);
			var module = a.Module;
			var type = ResolveTypeOrThrow(module, ReqString(args, "type"));
			var name = ReqString(args, "name");
			var eventType = IlBodyBuilder.ResolveTypeSig(module, ReqString(args, "event_type"));
			if (eventType is not TypeDefOrRefSig eventTypeRef)
				throw new McpToolException(McpErrorCode.InvalidArgument, "'event_type' must be a plain delegate type name.");
			if (type.Events.Any(e => string.Equals(e.Name.String, name, StringComparison.Ordinal)))
				throw new McpToolException(McpErrorCode.InvalidArgument, "Event '" + name + "' already exists in '" + type.FullName + "'.");

			var summary = "add event " + type.FullName + "::" + name;
			EventDefUser? createdEvent = null;
			MethodDefUser? createdAdd = null;
			MethodDefUser? createdRemove = null;
			return Write.Execute("add_event", a.Id, summary, () => {
				var evt = new EventDefUser(name, eventTypeRef.TypeDefOrRef);
				var add = new MethodDefUser("add_" + name,
					MethodSig.CreateInstance(module.CorLibTypes.Void, eventType),
					MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig);
				add.Body = BuildSimpleBody(new List<Instruction> { Instruction.Create(OpCodes.Ret) });
				add.IsAddOn = true;
				var remove = new MethodDefUser("remove_" + name,
					MethodSig.CreateInstance(module.CorLibTypes.Void, eventType),
					MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig);
				remove.Body = BuildSimpleBody(new List<Instruction> { Instruction.Create(OpCodes.Ret) });
				remove.IsRemoveOn = true;
				type.Methods.Add(add);
				type.Methods.Add(remove);
				evt.AddMethod = add;
				evt.RemoveMethod = remove;
				type.Events.Add(evt);
				createdEvent = evt;
				createdAdd = add;
				createdRemove = remove;
				return ToolOutcome.Ok("Added event '" + evt.FullName + "'.");
			}, () => {
				if (createdAdd is not null)
					type.Methods.Remove(createdAdd);
				if (createdRemove is not null)
					type.Methods.Remove(createdRemove);
				if (createdEvent is not null)
					type.Events.Remove(createdEvent);
			});
		}

		ToolOutcome RemoveType(JObject args) {
			var a = GetWriteAssembly(args);
			var module = a.Module;
			var type = ResolveTypeOrThrow(module, ReqString(args, "type"));
			if (type.IsGlobalModuleType)
				throw new McpToolException(McpErrorCode.InvalidArgument, "Can't remove <Module>.");

			var parent = type.DeclaringType;
			int index = parent is not null ? parent.NestedTypes.IndexOf(type) : module.Types.IndexOf(type);
			var summary = "remove type " + type.FullName;
			return Write.Execute("remove_type", a.Id, summary, () => {
				if (parent is not null)
					parent.NestedTypes.Remove(type);
				else
					module.Types.Remove(type);
				return ToolOutcome.Ok("Removed type '" + type.FullName + "'.");
			}, () => {
				if (parent is not null)
					parent.NestedTypes.Insert(Math.Min(index, parent.NestedTypes.Count), type);
				else
					module.Types.Insert(Math.Min(index, module.Types.Count), type);
			});
		}

		ToolOutcome RemoveMethodCore(LoadedAssembly a, TypeDef type, string member) {
			var method = ResolveMethodOrThrow(type, member);
			int index = type.Methods.IndexOf(method);
			var summary = "remove method " + method.FullName;
			return Write.Execute("remove_method", a.Id, summary, () => {
				type.Methods.Remove(method);
				return ToolOutcome.Ok("Removed method '" + method.FullName + "'.");
			}, () => type.Methods.Insert(Math.Min(index, type.Methods.Count), method));
		}

		ToolOutcome RemoveFieldCore(LoadedAssembly a, TypeDef type, string member) {
			var field = FindMemberOrThrow(type.Fields, member, "field", type.FullName);
			int index = type.Fields.IndexOf(field);
			var summary = "remove field " + field.FullName;
			return Write.Execute("remove_member", a.Id, summary, () => {
				type.Fields.Remove(field);
				return ToolOutcome.Ok("Removed field '" + field.FullName + "'.");
			}, () => type.Fields.Insert(Math.Min(index, type.Fields.Count), field));
		}

		ToolOutcome RemovePropertyCore(LoadedAssembly a, TypeDef type, string member) {
			var property = FindMemberOrThrow(type.Properties, member, "property", type.FullName);
			int index = type.Properties.IndexOf(property);
			var summary = "remove property " + property.FullName;
			return Write.Execute("remove_member", a.Id, summary, () => {
				type.Properties.Remove(property);
				return ToolOutcome.Ok("Removed property '" + property.FullName + "'.");
			}, () => type.Properties.Insert(Math.Min(index, type.Properties.Count), property));
		}

		ToolOutcome RemoveEventCore(LoadedAssembly a, TypeDef type, string member) {
			var evt = FindMemberOrThrow(type.Events, member, "event", type.FullName);
			int index = type.Events.IndexOf(evt);
			var summary = "remove event " + evt.FullName;
			return Write.Execute("remove_member", a.Id, summary, () => {
				type.Events.Remove(evt);
				return ToolOutcome.Ok("Removed event '" + evt.FullName + "'.");
			}, () => type.Events.Insert(Math.Min(index, type.Events.Count), evt));
		}

		ToolOutcome SetFieldConstant(JObject args) {
			var a = GetWriteAssembly(args);
			var type = ResolveTypeOrThrow(a.Module, ReqString(args, "type"));
			var field = FindMemberOrThrow(type.Fields, ReqString(args, "field"), "field", type.FullName);
			var valueToken = args["value"];
			var elementType = GetConstantElementType(field.FieldSig.Type);
			var newValue = ConvertConstantValue(field.FieldSig.Type, valueToken);
			bool literal = OptBool(args, "literal", false);

			var oldConstant = field.Constant;
			var oldAttributes = field.Attributes;
			var summary = "set constant on " + field.FullName;
			return Write.Execute("set_field_constant", a.Id, summary, () => {
				field.Constant = new ConstantUser(newValue, elementType);
				if (literal)
					field.IsLiteral = true;
				return ToolOutcome.Ok("Set constant of '" + field.FullName + "'.");
			}, () => {
				field.Constant = oldConstant;
				field.Attributes = oldAttributes;
			});
		}

		ToolOutcome SetMethodAttributes(JObject args) {
			var a = GetWriteAssembly(args);
			var type = ResolveTypeOrThrow(a.Module, ReqString(args, "type"));
			var method = ResolveMethodOrThrow(type, ReqString(args, "method"));
			var attributesText = OptString(args, "attributes");
			var implText = OptString(args, "impl_attributes");
			if (attributesText is null && implText is null)
				throw new McpToolException(McpErrorCode.InvalidArgument, "Provide 'attributes' and/or 'impl_attributes'.");

			MethodAttributes? newAttributes = attributesText is null ? null : ParseEnumFlags<MethodAttributes>(attributesText, "attributes");
			MethodImplAttributes? newImplAttributes = implText is null ? null : ParseEnumFlags<MethodImplAttributes>(implText, "impl_attributes");

			var oldAttributes = method.Attributes;
			var oldImplAttributes = method.ImplAttributes;
			var summary = "set attributes on " + method.FullName;
			return Write.Execute("set_method_attributes", a.Id, summary, () => {
				if (newAttributes.HasValue)
					method.Attributes = newAttributes.Value;
				if (newImplAttributes.HasValue)
					method.ImplAttributes = newImplAttributes.Value;
				return ToolOutcome.Ok("Updated attributes of '" + method.FullName + "'.");
			}, () => {
				method.Attributes = oldAttributes;
				method.ImplAttributes = oldImplAttributes;
			});
		}

		ToolOutcome AddCustomAttribute(JObject args) {
			var a = GetWriteAssembly(args);
			var module = a.Module;
			var owner = ResolveAttributeOwner(a, args);
			var attributeTypeName = ReqString(args, "attribute_type");
			var attributeTypeRef = IlBodyBuilder.ResolveTypeRef(module, attributeTypeName);
			var attributeType = attributeTypeRef.ResolveTypeDef();
			if (attributeType is null)
				throw new McpToolException(McpErrorCode.NotFound,
					"Attribute type '" + attributeTypeName + "' couldn't be resolved to a TypeDef.");

			var ctorTokens = args["ctor_args"] as JArray ?? new JArray();
			var constructors = attributeType.Methods
				.Where(m => m.IsConstructor && !m.IsStatic && m.MethodSig is not null && m.MethodSig.Params.Count == ctorTokens.Count)
				.ToList();
			if (constructors.Count == 0)
				throw new McpToolException(McpErrorCode.InvalidArgument,
					"Attribute type '" + attributeType.FullName + "' has no constructor taking " +
					ctorTokens.Count.ToString(CultureInfo.InvariantCulture) + " argument(s).");
			var constructor = constructors[0];

			var ctorArgs = new List<CAArgument>();
			for (int i = 0; i < ctorTokens.Count; i++) {
				var paramType = constructor.MethodSig.Params[i];
				ctorArgs.Add(new CAArgument(paramType, ConvertConstantValue(paramType, ctorTokens[i])));
			}

			var namedArgs = new List<CANamedArgument>();
			if (args["named_args"] is JArray namedArray) {
				foreach (var token in namedArray) {
					if (token is not JObject named)
						throw new McpToolException(McpErrorCode.InvalidArgument, "'named_args' entries must be objects.");
					var namedName = named["name"]?.ToString();
					if (string.IsNullOrWhiteSpace(namedName))
						throw new McpToolException(McpErrorCode.InvalidArgument, "Named argument has no 'name'.");
					bool isField = OptBool(named, "is_field", false);
					TypeSig namedType;
					if (isField)
						namedType = FindMemberOrThrow(attributeType.Fields, namedName!, "field", attributeType.FullName).FieldType;
					else
						namedType = FindMemberOrThrow(attributeType.Properties, namedName!, "property", attributeType.FullName).PropertySig.RetType;
					var valueToken = named["value"] ?? JValue.CreateNull();
					namedArgs.Add(new CANamedArgument(isField, namedType, namedName!, new CAArgument(namedType, ConvertConstantValue(namedType, valueToken))));
				}
			}

			CustomAttribute? created = null;
			var summary = "add attribute " + attributeType.FullName + " to " + owner.GetType().Name;
			return Write.Execute("add_custom_attribute", a.Id, summary, () => {
				var ca = new CustomAttribute(constructor, ctorArgs, namedArgs);
				owner.CustomAttributes.Add(ca);
				created = ca;
				return ToolOutcome.Ok("Added attribute '" + attributeType.FullName + "'.");
			}, () => {
				if (created is not null)
					owner.CustomAttributes.Remove(created);
			});
		}

		ToolOutcome SetMethodBody(JObject args) {
			var a = GetWriteAssembly(args);
			var module = a.Module;
			var type = ResolveTypeOrThrow(module, ReqString(args, "type"));
			var method = ResolveMethodOrThrow(type, ReqString(args, "method"));
			if (method.IsAbstract)
				throw new McpToolException(McpErrorCode.InvalidArgument, "'" + method.FullName + "' is abstract and can't have a body.");
			var instructions = args["instructions"] as JArray ??
				throw new McpToolException(McpErrorCode.InvalidArgument, "'instructions' is required.");

			int? maxStack = args["max_stack"] is null || args["max_stack"]!.Type == JTokenType.Null ? (int?)null : OptInt(args, "max_stack", 0);
			bool? initLocals = args["init_locals"] is null || args["init_locals"]!.Type == JTokenType.Null ? (bool?)null : OptBool(args, "init_locals", true);

			var oldBody = method.Body;
			var summary = "set body of " + method.FullName;
			return Write.Execute("set_method_body", a.Id, summary, () => {
				var body = IlBodyBuilder.Build(module, method, instructions, args["locals"] as JArray, maxStack, initLocals);
				method.Body = body;
				return ToolOutcome.Ok("Replaced body of '" + method.FullName + "' (" +
					body.Instructions.Count.ToString(CultureInfo.InvariantCulture) + " instructions).");
			}, () => method.Body = oldBody);
		}

		ToolOutcome PatchBytes(JObject args) {
			var a = GetWriteAssembly(args);
			uint? rva = args["rva"] is null || args["rva"]!.Type == JTokenType.Null ? (uint?)null : ParseUInt32(args["rva"]!, "rva");
			uint? fileOffset = args["file_offset"] is null || args["file_offset"]!.Type == JTokenType.Null ? (uint?)null : ParseUInt32(args["file_offset"]!, "file_offset");
			var bytes = PePatcher.ParseHex(ReqString(args, "hex"));
			var output = OptString(args, "output_path") ?? PePatcher.DefaultOutputPath(a.Path);
			bool overwrite = OptBool(args, "overwrite", false);
			bool existed = File.Exists(Path.GetFullPath(output));

			var summary = "patch " + bytes.Length.ToString(CultureInfo.InvariantCulture) + " byte(s) in " + Path.GetFileName(a.Path);
			return Write.Execute("patch_bytes", a.Id, summary, () => {
				var result = PePatcher.Patch(a.Path, rva, fileOffset, bytes, output, overwrite);
				return ToolOutcome.Ok("Patched " + result.ByteCount.ToString(CultureInfo.InvariantCulture) + " byte(s)\n" +
					"RVA: 0x" + result.Rva.ToString("X8", CultureInfo.InvariantCulture) + "\n" +
					"FileOffset: 0x" + result.FileOffset.ToString("X8", CultureInfo.InvariantCulture) + "\n" +
					"Output: " + result.OutputPath);
			}, existed ? (Action?)null : () => {
				try { File.Delete(Path.GetFullPath(output)); } catch { }
			});
		}

		ToolOutcome SaveAssembly(JObject args) {
			var a = GetWriteAssembly(args);
			var output = OptString(args, "output_path") ?? PePatcher.DefaultOutputPath(a.Path);
			bool overwrite = OptBool(args, "overwrite", false);
			bool existed = File.Exists(Path.GetFullPath(output));
			var summary = "save " + a.Id + " to " + Path.GetFileName(output);
			return Write.Execute("save_assembly", a.Id, summary, () => {
				PePatcher.EnsureOutputPath(a.Path, output, overwrite);
				try {
					a.Module.Write(Path.GetFullPath(output));
				}
				catch (Exception ex) {
					throw new McpToolException(McpErrorCode.IoError, "Couldn't save '" + output + "': " + ex.Message, ex);
				}
				var text = "Saved '" + a.Id + "' to " + Path.GetFullPath(output) + ".";
				if (services.Runtime.Mode == "gui")
					text += "\nNote: the GUI's in-memory module is unchanged; reload the output file to see the changes.";
				return ToolOutcome.Ok(text);
			}, existed ? (Action?)null : () => {
				try { File.Delete(Path.GetFullPath(output)); } catch { }
			});
		}

		ToolOutcome SaveAll(JObject args) {
			var directory = Path.GetFullPath(ReqString(args, "output_directory"));
			bool overwrite = OptBool(args, "overwrite", false);
			if (session.Loaded.Count == 0)
				throw new McpToolException(McpErrorCode.NotFound, "No assemblies loaded.");

			var summary = "save all to " + directory;
			return Write.Execute("save_all", "*", summary, () => {
				try {
					Directory.CreateDirectory(directory);
				}
				catch (Exception ex) {
					throw new McpToolException(McpErrorCode.IoError, "Couldn't create '" + directory + "': " + ex.Message, ex);
				}
				var sb = new StringBuilder();
				int ok = 0;
				foreach (var loaded in session.Loaded) {
					var target = Path.Combine(directory, Path.GetFileName(loaded.Path));
					try {
						PePatcher.EnsureOutputPath(loaded.Path, target, overwrite);
						loaded.Module.Write(target);
						sb.AppendLine("OK   " + loaded.Id + " -> " + target);
						ok++;
					}
					catch (McpToolException ex) {
						sb.AppendLine("FAIL " + loaded.Id + ": " + ex.Message);
					}
					catch (Exception ex) {
						sb.AppendLine("FAIL " + loaded.Id + ": " + ex.Message);
					}
				}
				return ToolOutcome.Ok("Saved " + ok.ToString(CultureInfo.InvariantCulture) + "/" +
					session.Loaded.Count.ToString(CultureInfo.InvariantCulture) + " assemblies.\n" + sb);
			}, null);
		}

		ToolOutcome AddResource(JObject args) {
			var a = GetWriteAssembly(args);
			var module = a.Module;
			var filePath = ReqString(args, "file_path");
			if (!File.Exists(filePath))
				throw new McpToolException(McpErrorCode.NotFound, "File not found: " + filePath);
			var name = OptString(args, "name") ?? Path.GetFileName(filePath);
			bool linked = OptBool(args, "linked", false);
			if (module.Resources.Any(r => string.Equals(r.Name.String, name, StringComparison.Ordinal)))
				throw new McpToolException(McpErrorCode.InvalidArgument, "Resource '" + name + "' already exists.");

			byte[] bytes;
			try {
				bytes = File.ReadAllBytes(filePath);
			}
			catch (Exception ex) {
				throw new McpToolException(McpErrorCode.IoError, "Couldn't read '" + filePath + "': " + ex.Message, ex);
			}

			Resource? created = null;
			var summary = "add resource " + name;
			return Write.Execute("add_resource", a.Id, summary, () => {
				if (linked) {
					var fileDef = new FileDefUser(Path.GetFileName(filePath), dnlib.DotNet.FileAttributes.ContainsNoMetadata, Array.Empty<byte>());
					var linkedResource = new LinkedResource(name, fileDef, ManifestResourceAttributes.Public);
					module.Resources.Add(linkedResource);
					created = linkedResource;
				}
				else {
					var embedded = new EmbeddedResource(name, bytes, ManifestResourceAttributes.Public);
					module.Resources.Add(embedded);
					created = embedded;
				}
				return ToolOutcome.Ok("Added " + (linked ? "linked" : "embedded") + " resource '" + name + "'.");
			}, () => {
				if (created is not null)
					module.Resources.Remove(created);
			});
		}

		ToolOutcome ReplaceResource(JObject args) {
			var a = GetWriteAssembly(args);
			var module = a.Module;
			var name = ReqString(args, "name");
			var filePath = ReqString(args, "file_path");
			if (!File.Exists(filePath))
				throw new McpToolException(McpErrorCode.NotFound, "File not found: " + filePath);

			int index = -1;
			for (int i = 0; i < module.Resources.Count; i++) {
				if (string.Equals(module.Resources[i].Name.String, name, StringComparison.Ordinal)) {
					index = i;
					break;
				}
			}
			if (index < 0)
				throw new McpToolException(McpErrorCode.NotFound, "Resource '" + name + "' not found.");
			var oldResource = module.Resources[index];

			byte[] bytes;
			try {
				bytes = File.ReadAllBytes(filePath);
			}
			catch (Exception ex) {
				throw new McpToolException(McpErrorCode.IoError, "Couldn't read '" + filePath + "': " + ex.Message, ex);
			}

			var summary = "replace resource " + name;
			return Write.Execute("replace_resource", a.Id, summary, () => {
				if (oldResource is EmbeddedResource embedded) {
					module.Resources[index] = new EmbeddedResource(embedded.Name, bytes, embedded.Attributes);
				}
				else if (oldResource is LinkedResource linked) {
					var fileDef = new FileDefUser(Path.GetFileName(filePath), dnlib.DotNet.FileAttributes.ContainsNoMetadata, Array.Empty<byte>());
					module.Resources[index] = new LinkedResource(linked.Name, fileDef, linked.Attributes) { Hash = linked.Hash };
				}
				else
					throw new McpToolException(McpErrorCode.InvalidArgument,
						"Resource '" + name + "' is a " + oldResource.GetType().Name + "; only embedded and file-linked resources can be replaced.");
				return ToolOutcome.Ok("Replaced content of resource '" + name + "'.");
			}, () => module.Resources[index] = oldResource);
		}

		ToolOutcome RemoveResource(JObject args) {
			var a = GetWriteAssembly(args);
			var module = a.Module;
			var name = ReqString(args, "name");
			int index = -1;
			for (int i = 0; i < module.Resources.Count; i++) {
				if (string.Equals(module.Resources[i].Name.String, name, StringComparison.Ordinal)) {
					index = i;
					break;
				}
			}
			if (index < 0)
				throw new McpToolException(McpErrorCode.NotFound, "Resource '" + name + "' not found.");
			var resource = module.Resources[index];
			var summary = "remove resource " + name;
			return Write.Execute("remove_resource", a.Id, summary, () => {
				module.Resources.RemoveAt(index);
				return ToolOutcome.Ok("Removed resource '" + name + "'.");
			}, () => module.Resources.Insert(Math.Min(index, module.Resources.Count), resource));
		}

		IHasCustomAttribute ResolveAttributeOwner(LoadedAssembly a, JObject args) {
			var module = a.Module;
			var target = (OptString(args, "target") ?? "type").ToLowerInvariant();
			switch (target) {
			case "assembly":
				if (module.Assembly is null)
					throw new McpToolException(McpErrorCode.InvalidArgument, "This module has no assembly manifest.");
				return module.Assembly;
			case "module":
				return module;
			case "type":
				return ResolveTypeOrThrow(module, ReqString(args, "type"));
			case "method": {
				var type = ResolveTypeOrThrow(module, ReqString(args, "type"));
				return ResolveMethodOrThrow(type, ReqString(args, "member"));
			}
			case "field": {
				var type = ResolveTypeOrThrow(module, ReqString(args, "type"));
				return FindMemberOrThrow(type.Fields, ReqString(args, "member"), "field", type.FullName);
			}
			case "property": {
				var type = ResolveTypeOrThrow(module, ReqString(args, "type"));
				return FindMemberOrThrow(type.Properties, ReqString(args, "member"), "property", type.FullName);
			}
			case "event": {
				var type = ResolveTypeOrThrow(module, ReqString(args, "type"));
				return FindMemberOrThrow(type.Events, ReqString(args, "member"), "event", type.FullName);
			}
			default:
				throw new McpToolException(McpErrorCode.InvalidArgument,
					"target must be assembly, module, type, method, field, property or event.");
			}
		}
		#endregion

		#region Write helpers
		static JObject ArrProp(string description) =>
			new JObject { ["type"] = "array", ["description"] = description };

		static string? OptNameOrBool(JObject args, string name, string defaultName) {
			var token = args[name];
			if (token is null || token.Type == JTokenType.Null || token.Type == JTokenType.Undefined)
				return null;
			if (token.Type == JTokenType.Boolean)
				return (bool)token ? defaultName : null;
			var text = token.ToString();
			return string.IsNullOrWhiteSpace(text) ? null : text;
		}

		static T FindMemberOrThrow<T>(IList<T> members, string name, string kind, string typeName) where T : class, IMemberDef {
			var matches = members.Where(m => string.Equals(m.Name.String, name, StringComparison.Ordinal)).ToList();
			if (matches.Count == 0)
				matches = members.Where(m => string.Equals(m.Name.String, name, StringComparison.OrdinalIgnoreCase)).ToList();
			if (matches.Count == 0)
				matches = members.Where(m => m.Name.String.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
			if (matches.Count == 1)
				return matches[0];
			if (matches.Count > 1)
				throw new McpToolException(McpErrorCode.Ambiguous, "The " + kind + " '" + name + "' is ambiguous in '" +
					typeName + "':\n" + string.Join("\n", matches.Take(20).Select(m => "  " + m.Name.String)));
			throw new McpToolException(McpErrorCode.NotFound, "The " + kind + " '" + name + "' wasn't found in '" + typeName + "'.");
		}

		static TEnum ParseEnumFlags<TEnum>(string text, string fieldName) where TEnum : struct {
			long value = 0;
			foreach (var part in text.Split(new[] { ',', '|', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)) {
				object parsed;
				try {
					parsed = Enum.Parse(typeof(TEnum), part.Trim(), true);
				}
				catch (ArgumentException) {
					throw new McpToolException(McpErrorCode.InvalidArgument,
						"Unknown " + fieldName + " value '" + part.Trim() + "'.");
				}
				value |= Convert.ToInt64(parsed, CultureInfo.InvariantCulture);
			}
			return (TEnum)Enum.ToObject(typeof(TEnum), value);
		}

		static uint ParseUInt32(JToken token, string name) {
			var text = token.ToString().Trim();
			uint value;
			if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) {
				if (!uint.TryParse(text.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value))
					throw new McpToolException(McpErrorCode.InvalidArgument, "'" + name + "' isn't a valid hex number.");
			}
			else if (!uint.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
				throw new McpToolException(McpErrorCode.InvalidArgument, "'" + name + "' isn't a valid number.");
			return value;
		}

		static ElementType GetConstantElementType(TypeSig typeSig) {
			var sig = typeSig.RemovePinnedAndModifiers();
			if (sig is TypeDefOrRefSig typeDefOrRefSig) {
				var typeDef = typeDefOrRefSig.TypeDef;
				if (typeDef is not null && typeDef.IsEnum)
					return typeDef.GetEnumUnderlyingType().RemovePinnedAndModifiers().ElementType;
			}
			return sig.ElementType;
		}

		static object? ConvertConstantValue(TypeSig typeSig, JToken? token) {
			switch (GetConstantElementType(typeSig)) {
			case ElementType.Boolean:
				return ToBoolValue(token);
			case ElementType.Char:
				return ToCharValue(token);
			case ElementType.I1:
				return (sbyte)ToInt64Value(token);
			case ElementType.U1:
				return (byte)ToInt64Value(token);
			case ElementType.I2:
				return (short)ToInt64Value(token);
			case ElementType.U2:
				return (ushort)ToInt64Value(token);
			case ElementType.I4:
				return (int)ToInt64Value(token);
			case ElementType.U4:
				return (uint)ToInt64Value(token);
			case ElementType.I8:
				return ToInt64Value(token);
			case ElementType.U8:
				return (ulong)ToInt64Value(token);
			case ElementType.R4:
				return (float)ToDoubleValue(token);
			case ElementType.R8:
				return ToDoubleValue(token);
			case ElementType.String:
				return token is null || token.Type == JTokenType.Null || token.Type == JTokenType.Undefined ? null : token.ToString();
			case ElementType.Class:
			case ElementType.Object:
				if (token is null || token.Type == JTokenType.Null || token.Type == JTokenType.Undefined)
					return null;
				throw new McpToolException(McpErrorCode.InvalidArgument,
					"Only null is supported for reference-typed constants ('" + typeSig.FullName + "').");
			default:
				throw new McpToolException(McpErrorCode.InvalidArgument,
					"Type '" + typeSig.FullName + "' can't store a constant (element type " + GetConstantElementType(typeSig) + ").");
			}
		}

		static bool ToBoolValue(JToken? token) {
			if (token is null || token.Type == JTokenType.Null || token.Type == JTokenType.Undefined)
				throw new McpToolException(McpErrorCode.InvalidArgument, "Expected a boolean value.");
			if (token.Type == JTokenType.Boolean)
				return (bool)token;
			if (token.Type == JTokenType.Integer)
				return token.Value<long>() != 0;
			if (bool.TryParse(token.ToString(), out bool value))
				return value;
			throw new McpToolException(McpErrorCode.InvalidArgument, "Expected a boolean but got '" + token + "'.");
		}

		static char ToCharValue(JToken? token) {
			if (token is null || token.Type == JTokenType.Null || token.Type == JTokenType.Undefined)
				throw new McpToolException(McpErrorCode.InvalidArgument, "Expected a character value.");
			if (token.Type == JTokenType.String) {
				var text = token.ToString();
				if (text.Length == 0)
					throw new McpToolException(McpErrorCode.InvalidArgument, "Character value is empty.");
				return text[0];
			}
			return (char)ToInt64Value(token);
		}

		static long ToInt64Value(JToken? token) {
			if (token is null || token.Type == JTokenType.Null || token.Type == JTokenType.Undefined)
				throw new McpToolException(McpErrorCode.InvalidArgument, "Expected an integer value.");
			if (token.Type == JTokenType.Integer)
				return token.Value<long>();
			if (token.Type == JTokenType.Float)
				return (long)token.Value<double>();
			var text = token.ToString().Trim();
			if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
				long.TryParse(text.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long hex))
				return hex;
			if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value))
				return value;
			throw new McpToolException(McpErrorCode.InvalidArgument, "Expected an integer but got '" + text + "'.");
		}

		static double ToDoubleValue(JToken? token) {
			if (token is null || token.Type == JTokenType.Null || token.Type == JTokenType.Undefined)
				throw new McpToolException(McpErrorCode.InvalidArgument, "Expected a number value.");
			if (token.Type == JTokenType.Float || token.Type == JTokenType.Integer)
				return token.Value<double>();
			var text = token.ToString().Trim();
			if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
				return value;
			throw new McpToolException(McpErrorCode.InvalidArgument, "Expected a number but got '" + text + "'.");
		}

		static CilBody BuildSimpleBody(IList<Instruction> instructions) {
			var body = new CilBody(false, instructions, new List<ExceptionHandler>(), new List<Local>());
			body.MaxStack = 8;
			body.UpdateInstructionOffsets();
			return body;
		}

		static Instruction ArgInstruction(int index) {
			switch (index) {
			case 0: return Instruction.Create(OpCodes.Ldarg_0);
			case 1: return Instruction.Create(OpCodes.Ldarg_1);
			case 2: return Instruction.Create(OpCodes.Ldarg_2);
			case 3: return Instruction.Create(OpCodes.Ldarg_3);
			default: return Instruction.Create(OpCodes.Ldarg, new Parameter(index));
			}
		}

		static Instruction DefaultValueInstruction(TypeSig typeSig) {
			switch (typeSig.RemovePinnedAndModifiers().ElementType) {
			case ElementType.Boolean:
			case ElementType.Char:
			case ElementType.I1:
			case ElementType.U1:
			case ElementType.I2:
			case ElementType.U2:
			case ElementType.I4:
			case ElementType.U4:
				return Instruction.Create(OpCodes.Ldc_I4_0);
			case ElementType.I8:
			case ElementType.U8:
				return Instruction.Create(OpCodes.Ldc_I8, 0L);
			case ElementType.R4:
				return Instruction.Create(OpCodes.Ldc_R4, 0f);
			case ElementType.R8:
				return Instruction.Create(OpCodes.Ldc_R8, 0d);
			case ElementType.String:
			case ElementType.Object:
			case ElementType.Class:
				return Instruction.Create(OpCodes.Ldnull);
			default:
				throw new McpToolException(McpErrorCode.InvalidArgument,
					"A getter for type '" + typeSig.FullName + "' needs 'backing_field' (can't synthesize a default value).");
			}
		}
		#endregion
	}
}
