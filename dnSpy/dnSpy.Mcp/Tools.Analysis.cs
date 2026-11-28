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
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Newtonsoft.Json.Linq;

namespace dnSpy.Mcp {
	public sealed partial class ToolCatalog {
		void AddAnalysisTools() {
			tools.Add(new ToolDef(
				"load_assembly_references",
				"Resolve and load the assembly's references into the session.",
				Schema(new JObject {
					["assembly"] = AssemblyProp()
				}),
				args => {
					var assembly = session.Get(OptString(args, "assembly"));
					var references = session.LoadReferences(assembly);
					var sb = new StringBuilder();
					sb.AppendLine("Loaded " + references.Count.ToString(CultureInfo.InvariantCulture) + " reference(s).");
					foreach (var reference in references)
						sb.AppendLine(reference.Id + "\t" + reference.Path);
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"combined_search",
				"Search strings, type/member names, attributes, IL text and numeric literals in one pass.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["query"] = Prop("string", "Text to search for (or a regex when regex=true)."),
					["scopes"] = new JObject {
						["type"] = "array",
						["description"] = "Subset of: strings, types, members, attributes, il, numbers. Default: all.",
						["items"] = Prop("string", "Scope name.")
					},
					["regex"] = BoolProp("Treat 'query' as a regular expression. Default: false."),
					["limit"] = IntProp("Maximum number of matches. Default: 200.")
				}, "query"),
				args => CombinedSearch(args)));

			tools.Add(new ToolDef(
				"generate_project",
				"Export the assembly as a compilable C# project (one file per type).",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["output_directory"] = Prop("string", "Destination directory."),
					["include_resources"] = BoolProp("Also export embedded resources. Default: false."),
					["auto_refactor"] = BoolProp("Enable AutoRefactorCode for this export only (emits closure types, array initializers, enum casts so the project compiles). Default: false.")
				}, "output_directory"),
				args => {
					var assembly = session.Get(OptString(args, "assembly"));
					var directory = ReqString(args, "output_directory");
					bool includeResources = OptBool(args, "include_resources", false);
					bool autoRefactor = OptBool(args, "auto_refactor", false);
					var result = ProjectExporter.Export(session, assembly, directory, includeResources, autoRefactor);
					var sb = new StringBuilder();
					sb.AppendLine("Project: " + result.ProjectFile);
					sb.AppendLine("Type files: " + result.TypeFiles.ToString(CultureInfo.InvariantCulture));
					sb.AppendLine("Resource files: " + result.ResourceFiles.ToString(CultureInfo.InvariantCulture));
					if (result.Errors.Count > 0) {
						sb.AppendLine("Errors: " + result.Errors.Count.ToString(CultureInfo.InvariantCulture));
						foreach (var error in result.Errors.Take(50))
							sb.AppendLine("  " + error);
					}
					return ToolOutcome.Ok(sb.ToString());
				}));

			tools.Add(new ToolDef(
				"list_baml_resources",
				"List BAML resources (direct .baml entries and *.g.resources packs).",
				Schema(new JObject {
					["assembly"] = AssemblyProp()
				}),
				args => ToolOutcome.Ok(GetBaml().ListBamlResources(session.Get(OptString(args, "assembly"))))));

			tools.Add(new ToolDef(
				"decompile_baml",
				"Decompile a BAML resource to XAML.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["name"] = Prop("string", "BAML resource name, eg 'app.g.resources!/mainwindow.baml'."),
					["output_path"] = Prop("string", "Optional file to write the XAML to."),
					["overwrite"] = BoolProp("Overwrite an existing output file. Default: false.")
				}, "name"),
				args => DecompileBaml(args)));

			tools.Add(new ToolDef(
				"scan_anti_debug",
				"Scan for anti-debug, packing, timing and obfuscation indicators.",
				Schema(new JObject {
					["assembly"] = AssemblyProp()
				}),
				args => ScanAntiDebug(session.Get(OptString(args, "assembly")))));
		}

		#region Analysis helpers
		IBamlSupport GetBaml() {
			var baml = services.Baml;
			if (baml is null)
				throw new McpToolException(McpErrorCode.Unsupported,
					"BAML decompilation isn't available in this session (dnSpy.BamlDecompiler.x wasn't found or MEF export is missing).");
			return baml;
		}

		ToolOutcome DecompileBaml(JObject args) {
			var assembly = session.Get(OptString(args, "assembly"));
			var name = ReqString(args, "name");
			var xaml = GetBaml().DecompileBaml(assembly, name);
			var outputPath = OptString(args, "output_path");
			if (outputPath is null)
				return ToolOutcome.Ok(xaml);
			bool overwrite = OptBool(args, "overwrite", false);
			var fullPath = Path.GetFullPath(outputPath);
			if (File.Exists(fullPath) && !overwrite)
				throw new McpToolException(McpErrorCode.IoError, "Output file already exists: " + fullPath + ". Pass overwrite=true.");
			try {
				File.WriteAllText(fullPath, xaml, new UTF8Encoding(false));
			}
			catch (Exception ex) {
				throw new McpToolException(McpErrorCode.IoError, "Couldn't write '" + fullPath + "': " + ex.Message, ex);
			}
			return ToolOutcome.Ok("Wrote " + xaml.Length.ToString(CultureInfo.InvariantCulture) + " chars of XAML to " + fullPath + ".");
		}

		ToolOutcome CombinedSearch(JObject args) {
			var assembly = session.Get(OptString(args, "assembly"));
			var query = ReqString(args, "query");
			bool useRegex = OptBool(args, "regex", false);
			int limit = Clamp(OptInt(args, "limit", 200), 1, 5000);

			var scopes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			if (args["scopes"] is JArray scopeArray) {
				foreach (var token in scopeArray) {
					var scope = token.ToString().Trim().TrimEnd('s');
					if (scope.Length > 0)
						scopes.Add(scope);
				}
			}
			if (scopes.Count == 0) {
				foreach (var scope in new[] { "string", "type", "member", "attribute", "il", "number" })
					scopes.Add(scope);
			}

			Regex? regex = null;
			if (useRegex) {
				try {
					regex = new Regex(query, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
				}
				catch (Exception ex) {
					throw new McpToolException(McpErrorCode.InvalidArgument, "Invalid regex: " + ex.Message);
				}
			}
			bool Match(string text) => useRegex
				? regex!.IsMatch(text)
				: text.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;

			var results = new List<string>();
			bool truncated = false;
			void Add(string line) {
				if (results.Count >= limit) {
					truncated = true;
					return;
				}
				results.Add(line);
			}

			var module = assembly.Module;
			if (scopes.Contains("type")) {
				foreach (var type in module.GetTypes()) {
					if (Match(type.FullName))
						Add("type\t" + type.FullName);
				}
			}
			if (scopes.Contains("member")) {
				foreach (var type in module.GetTypes()) {
					foreach (var method in type.Methods) {
						if (Match(method.FullName))
							Add("member\t" + method.FullName);
					}
					foreach (var field in type.Fields) {
						if (Match(field.FullName))
							Add("member\t" + field.FullName);
					}
					foreach (var property in type.Properties) {
						if (Match(property.FullName))
							Add("member\t" + property.FullName);
					}
					foreach (var evt in type.Events) {
						if (Match(evt.FullName))
							Add("member\t" + evt.FullName);
					}
				}
			}
			if (scopes.Contains("attribute")) {
				var seen = new HashSet<string>(StringComparer.Ordinal);
				foreach (var type in module.GetTypes()) {
					foreach (var attribute in type.CustomAttributes) {
						var name = attribute.AttributeType.FullName;
						if (Match(name) && seen.Add("t:" + type.FullName + ":" + name))
							Add("attribute\t" + type.FullName + "\t" + name);
					}
					foreach (var method in type.Methods) {
						foreach (var attribute in method.CustomAttributes) {
							var name = attribute.AttributeType.FullName;
							if (Match(name) && seen.Add("m:" + method.FullName + ":" + name))
								Add("attribute\t" + method.FullName + "\t" + name);
						}
					}
				}
				if (module.Assembly is not null) {
					foreach (var attribute in module.Assembly.CustomAttributes) {
						var name = attribute.AttributeType.FullName;
						if (Match(name) && seen.Add("a:" + name))
							Add("attribute\t<assembly>\t" + name);
					}
				}
			}
			if (scopes.Contains("string")) {
				foreach (var type in module.GetTypes()) {
					foreach (var method in type.Methods) {
						if (!method.HasBody)
							continue;
						foreach (var instr in method.Body.Instructions) {
							if (instr.OpCode.Code != Code.Ldstr || instr.Operand is not string value)
								continue;
							if (Match(value))
								Add("string\t" + method.FullName + "\t\"" + Truncate(value, 200) + "\"");
						}
					}
				}
			}
			if (scopes.Contains("il")) {
				foreach (var type in module.GetTypes()) {
					foreach (var method in type.Methods) {
						if (!method.HasBody)
							continue;
						foreach (var instr in method.Body.Instructions) {
							var text = instr.OpCode.Name + (instr.Operand is null ? string.Empty : " " + instr.Operand);
							if (text.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
								Add("il\t" + method.FullName + " IL_" + instr.Offset.ToString("X4", CultureInfo.InvariantCulture) + "\t" + Truncate(text, 200));
						}
					}
				}
			}
			if (scopes.Contains("number")) {
				bool hasInt = long.TryParse(query, NumberStyles.Integer, CultureInfo.InvariantCulture, out long targetInt);
				double targetDouble = 0;
				bool hasDouble = !hasInt && double.TryParse(query, NumberStyles.Float, CultureInfo.InvariantCulture, out targetDouble);
				if (hasInt) {
					foreach (var type in module.GetTypes()) {
						foreach (var method in type.Methods) {
							if (!method.HasBody)
								continue;
							foreach (var instr in method.Body.Instructions) {
								object? operand = instr.Operand;
								long value;
								if (operand is sbyte sbyteValue) value = sbyteValue;
								else if (operand is byte byteValue) value = byteValue;
								else if (operand is short shortValue) value = shortValue;
								else if (operand is ushort ushortValue) value = ushortValue;
								else if (operand is int intValue) value = intValue;
								else if (operand is uint uintValue) value = uintValue;
								else if (operand is long longValue) value = longValue;
								else continue;
								if (value != targetInt)
									continue;
								Add("number\t" + method.FullName + " IL_" + instr.Offset.ToString("X4", CultureInfo.InvariantCulture) + "\t" + instr.OpCode.Name + " " + value.ToString(CultureInfo.InvariantCulture));
							}
						}
					}
				}
				else if (hasDouble) {
					foreach (var type in module.GetTypes()) {
						foreach (var method in type.Methods) {
							if (!method.HasBody)
								continue;
							foreach (var instr in method.Body.Instructions) {
								double value;
								if (instr.Operand is float floatValue) value = floatValue;
								else if (instr.Operand is double doubleValue) value = doubleValue;
								else continue;
								if (Math.Abs(value - targetDouble) > double.Epsilon)
									continue;
								Add("number\t" + method.FullName + " IL_" + instr.Offset.ToString("X4", CultureInfo.InvariantCulture) + "\t" + instr.OpCode.Name + " " + value.ToString(CultureInfo.InvariantCulture));
							}
						}
					}
				}
			}

			var sb = new StringBuilder();
			sb.AppendLine("Matches: " + results.Count.ToString(CultureInfo.InvariantCulture) + (truncated ? " (truncated)" : string.Empty));
			foreach (var line in results)
				sb.AppendLine(line);
			return ToolOutcome.Ok(sb.ToString());
		}

		static readonly (string Api, string Reason)[] suspiciousApis = new[] {
			("IsDebuggerPresent", "debugger detection"),
			("CheckRemoteDebuggerPresent", "debugger detection"),
			("NtQueryInformationProcess", "debugger detection"),
			("ZwQueryInformationProcess", "debugger detection"),
			("OutputDebugString", "debugger detection"),
			("DebugActiveProcess", "debugger detection"),
			("VirtualProtect", "memory protection change (unpacking)"),
			("VirtualAlloc", "memory allocation (unpacking)"),
			("GetTickCount", "timing check"),
			("QueryPerformanceCounter", "timing check"),
			("Sleep", "timing / sandbox evasion"),
			("CreateToolhelp32Snapshot", "process scanning"),
			("Process32First", "process scanning"),
			("GetModuleHandle", "module probing"),
			("LoadLibrary", "dynamic loading"),
			("GetProcAddress", "dynamic loading"),
		};

		static readonly string[] suspiciousNameFragments = new[] {
			"antidebug", "anti_debug", "antidbg", "protect", "obfusc", "packer", "confus", "stringdecrypt", "vmdetect", "hides"
		};

		static readonly string[] suspiciousStringFragments = new[] {
			"debugger", "virtualbox", "vmware", "sandbox", "wireshark", "ollydbg", "x64dbg", "x32dbg", "dnspy", "ida"
		};

		ToolOutcome ScanAntiDebug(LoadedAssembly assembly) {
			var module = assembly.Module;
			var findings = new List<string>();
			var seen = new HashSet<string>(StringComparer.Ordinal);
			int pinvokeCount = 0;
			int apiHits = 0;
			bool truncated = false;

			void Add(string line) {
				if (findings.Count >= 300) {
					truncated = true;
					return;
				}
				if (seen.Add(line))
					findings.Add(line);
			}

			foreach (var type in module.GetTypes()) {
				if (ContainsSuspiciousName(type.Name.String))
					Add("name\t" + type.FullName);
				foreach (var method in type.Methods) {
					if (ContainsSuspiciousName(method.Name.String))
						Add("name\t" + method.FullName);
					if (method.HasImplMap) {
						pinvokeCount++;
						var implMap = method.ImplMap;
						Add("pinvoke\t" + method.FullName + " -> " + (implMap.Module?.Name?.String ?? "?") + "!" + implMap.Name);
					}
					if (!method.HasBody)
						continue;
					foreach (var instr in method.Body.Instructions) {
						if ((instr.OpCode.Code == Code.Call || instr.OpCode.Code == Code.Callvirt) && instr.Operand is IMethod called) {
							var api = called.Name.String;
							var reason = FindSuspiciousApi(api);
							if (reason is not null) {
								apiHits++;
								Add("api\t" + method.FullName + " -> " + (called.DeclaringType?.FullName ?? "?") + "::" + api + " (" + reason + ")");
							}
						}
						else if (instr.OpCode.Code == Code.Ldstr && instr.Operand is string text && ContainsSuspiciousString(text)) {
							Add("string\t" + method.FullName + " -> \"" + Truncate(text, 120) + "\"");
						}
					}
				}
			}

			var cctor = module.GlobalType?.FindStaticConstructor();
			var cctorInstructions = cctor?.Body?.Instructions.Count ?? 0;
			if (cctorInstructions > 400)
				Add("module\t<cctor> has " + cctorInstructions.ToString(CultureInfo.InvariantCulture) + " instructions (possible packer/decryptor)");

			var sb = new StringBuilder();
			sb.AppendLine("Anti-debug / obfuscation scan for '" + assembly.Id + "'");
			sb.AppendLine("Findings: " + findings.Count.ToString(CultureInfo.InvariantCulture) + (truncated ? " (truncated)" : string.Empty));
			sb.AppendLine("P/Invoke declarations: " + pinvokeCount.ToString(CultureInfo.InvariantCulture));
			sb.AppendLine("Suspicious API calls: " + apiHits.ToString(CultureInfo.InvariantCulture));
			foreach (var finding in findings)
				sb.AppendLine(finding);
			return ToolOutcome.Ok(sb.ToString());
		}

		static string? FindSuspiciousApi(string api) {
			foreach (var entry in suspiciousApis) {
				if (string.Equals(entry.Api, api, StringComparison.OrdinalIgnoreCase))
					return entry.Reason;
			}
			if (string.Equals(api, "get_IsAttached", StringComparison.OrdinalIgnoreCase))
				return "managed debugger check";
			if (string.Equals(api, "Break", StringComparison.OrdinalIgnoreCase))
				return "managed debugger break";
			return null;
		}

		static bool ContainsSuspiciousName(string name) {
			foreach (var fragment in suspiciousNameFragments) {
				if (name.IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0)
					return true;
			}
			return false;
		}

		static bool ContainsSuspiciousString(string text) {
			foreach (var fragment in suspiciousStringFragments) {
				if (text.IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0)
					return true;
			}
			return false;
		}

		static string Truncate(string text, int max) =>
			text.Length <= max ? text : text.Substring(0, max) + "...";

		static string Tail(string text, int max) =>
			text.Length <= max ? text : "..." + text.Substring(text.Length - max);
		#endregion
	}
}
