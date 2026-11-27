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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace dnSpy.Mcp {
	/// <summary>
	/// Transport independent MCP (JSON-RPC 2.0) message handler. Both the stdio server and
	/// the in-process HTTP server call this class.
	/// </summary>
	public sealed class McpProtocol {
		static readonly string[] SupportedProtocolVersions = new string[] {
			"2024-11-05",
			"2025-03-26",
			"2025-06-18",
		};
		const string DefaultProtocolVersion = "2025-06-18";

		readonly ToolCatalog tools;
		readonly Action<string>? log;

		public McpProtocol(ToolCatalog tools, Action<string>? log = null) {
			this.tools = tools ?? throw new ArgumentNullException(nameof(tools));
			this.log = log;
		}

		/// <summary>
		/// Handles a single JSON-RPC message and returns the response, or null if no response
		/// should be sent (notifications and invalid messages).
		/// </summary>
		public JObject? Handle(JObject message) {
			if (message["method"] is not JValue methodValue || methodValue.Type != JTokenType.String)
				return null;

			string method = (string?)methodValue ?? string.Empty;
			bool hasId = message.TryGetValue("id", out var id) && id is not null && id.Type != JTokenType.Null;
			var args = message["params"] as JObject ?? new JObject();

			try {
				switch (method) {
				case "initialize":
					return CreateResult(id, CreateInitializeResult(args));

				case "notifications/initialized":
				case "notifications/cancelled":
					return null;

				case "ping":
					return CreateResult(id, new JObject());

				case "tools/list":
					return CreateResult(id, new JObject { ["tools"] = CreateToolsList() });

				case "tools/call":
					return CreateResult(id, CallTool(args));

				case "resources/list":
					return CreateResult(id, CreateResourcesList());

				case "resources/read":
					return HandleResourcesRead(id, args);

				case "resources/templates/list":
					return CreateResult(id, new JObject { ["resourceTemplates"] = new JArray() });

				case "prompts/list":
					return CreateResult(id, new JObject { ["prompts"] = CreatePromptsList() });

				case "prompts/get":
					return HandlePromptGet(id, args);

				case "logging/setLevel":
					return CreateResult(id, new JObject());

				default:
					return hasId ? CreateError(id, -32601, "Unknown method: " + method) : null;
				}
			}
			catch (Exception ex) {
				Log("Error handling '" + method + "': " + ex);
				return hasId ? CreateError(id, -32603, ex.Message) : null;
			}
		}

		public static JObject CreateInitializeResult(JObject args) {
			var requested = args["protocolVersion"]?.Type == JTokenType.String ? (string?)args["protocolVersion"] : null;
			string version = DefaultProtocolVersion;
			if (requested is not null && Array.IndexOf(SupportedProtocolVersions, requested) >= 0)
				version = requested;

			return new JObject {
				["protocolVersion"] = version,
				["capabilities"] = new JObject {
					["tools"] = new JObject { ["listChanged"] = false },
					["resources"] = new JObject { ["subscribe"] = false, ["listChanged"] = false },
					["prompts"] = new JObject { ["listChanged"] = false },
					["logging"] = new JObject()
				},
				["serverInfo"] = new JObject {
					["name"] = "dnSpyCE",
					["version"] = "2.0.0"
				},
				["instructions"] = "dnSpyCE MCP server for .NET analysis and editing. " +
					"Read-only by default: call set_write_mode(enabled=true) before any mutating tool. " +
					"Structure: list_namespaces, list_types, get_type, list_methods, get_method, list_fields, list_properties, " +
					"list_events, list_nested_types, get_type_layout, get_type_hierarchy, find_derived_types. " +
					"Code: decompile_type, decompile_method, decompile_assembly, get_method_il. " +
					"Search: search_strings, search_il, find_calls_to, find_field_access, find_references, combined_search. " +
					"Write: rename_type, rename_member, add_type, add_method, add_field, add_property, add_event, " +
					"remove_type, remove_member, set_field_constant, set_method_attributes, add_custom_attribute, " +
					"set_method_body, patch_bytes, add_resource, replace_resource, remove_resource, save_assembly, save_all, " +
					"undo_last_write. " +
					"GUI: list_open_documents, get_selected_node, get_active_tab, navigate_to, open_document, go_to_offset, refresh_document. " +
					"Debugger: debug_state, debug_start, debug_break, debug_continue, debug_stop, set_breakpoint, list_breakpoints, " +
					"remove_breakpoint, get_threads, get_callstack. " +
					"Analysis: generate_project, load_assembly_references, list_baml_resources, decompile_baml, scan_anti_debug. " +
					"Host: get_mcp_status. Resources: dnspy://session and dnspy://assembly/{index}. " +
					"Prompts: analyze-assembly, investigate-obfuscation, patch-method, export-project."
			};
		}

		JArray CreateToolsList() {
			var arr = new JArray();
			foreach (var tool in tools.Tools) {
				arr.Add(new JObject {
					["name"] = tool.Name,
					["description"] = tool.Description,
					["inputSchema"] = tool.InputSchema
				});
			}
			return arr;
		}

		JObject CallTool(JObject args) {
			var name = args["name"]?.Type == JTokenType.String ? (string?)args["name"] : null;
			if (string.IsNullOrEmpty(name))
				return CreateToolResult(ToolOutcome.Error(McpErrorCode.InvalidArgument, "Missing tool name."));

			var tool = tools.Find(name!);
			if (tool is null)
				return CreateToolResult(ToolOutcome.Error(McpErrorCode.NotFound, "Unknown tool: " + name));

			var toolArgs = args["arguments"] as JObject ?? new JObject();
			ToolOutcome outcome;
			try {
				outcome = tool.Handler(toolArgs);
			}
			catch (McpToolException ex) {
				outcome = ToolOutcome.Error(ex.Code, ex.Message);
			}
			catch (FileNotFoundException ex) {
				outcome = ToolOutcome.Error(McpErrorCode.NotFound, ex.Message);
			}
			catch (DirectoryNotFoundException ex) {
				outcome = ToolOutcome.Error(McpErrorCode.NotFound, ex.Message);
			}
			catch (IOException ex) {
				outcome = ToolOutcome.Error(McpErrorCode.IoError, ex.Message);
			}
			catch (Exception ex) {
				outcome = ToolOutcome.Error(McpErrorCode.Internal, ex.Message);
			}
			return CreateToolResult(outcome);
		}

		static JObject CreateToolResult(ToolOutcome outcome) {
			var result = new JObject {
				["content"] = new JArray {
					new JObject {
						["type"] = "text",
						["text"] = outcome.Text ?? string.Empty
					}
				},
				["isError"] = outcome.IsError
			};
			if (!string.IsNullOrEmpty(outcome.Code))
				result["structuredContent"] = new JObject { ["code"] = outcome.Code };
			return result;
		}

		#region Resources
		JObject CreateResourcesList() {
			var resources = new JArray();
			resources.Add(new JObject {
				["uri"] = "dnspy://session",
				["name"] = "session",
				["description"] = "Current MCP session: mode, tools, assemblies, write mode.",
				["mimeType"] = "application/json"
			});
			var loaded = tools.Session.Loaded;
			for (int i = 0; i < loaded.Count; i++) {
				var assembly = loaded[i];
				resources.Add(new JObject {
					["uri"] = "dnspy://assembly/" + i.ToString(CultureInfo.InvariantCulture),
					["name"] = assembly.Id,
					["description"] = assembly.Path,
					["mimeType"] = "text/plain"
				});
			}
			return new JObject { ["resources"] = resources };
		}

		JObject? HandleResourcesRead(JToken? id, JObject args) {
			var uri = args["uri"]?.Type == JTokenType.String ? (string?)args["uri"] : null;
			if (string.IsNullOrEmpty(uri))
				return CreateError(id, -32602, "Missing 'uri'.");

			if (string.Equals(uri, "dnspy://session", StringComparison.Ordinal)) {
				return CreateResult(id, new JObject {
					["contents"] = new JArray {
						new JObject {
							["uri"] = uri,
							["mimeType"] = "application/json",
							["text"] = CreateSessionJson().ToString(Formatting.None)
						}
					}
				});
			}

			const string assemblyPrefix = "dnspy://assembly/";
			if (uri!.StartsWith(assemblyPrefix, StringComparison.Ordinal)) {
				var key = uri.Substring(assemblyPrefix.Length);
				var loaded = tools.Session.Loaded;
				LoadedAssembly? match = null;
				if (int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index) &&
					index >= 0 && index < loaded.Count)
					match = loaded[index];
				else
					match = loaded.FirstOrDefault(a => string.Equals(a.Id, key, StringComparison.OrdinalIgnoreCase));
				if (match is null)
					return CreateError(id, -32602, "Unknown resource: " + uri);

				return CreateResult(id, new JObject {
					["contents"] = new JArray {
						new JObject {
							["uri"] = uri,
							["mimeType"] = "text/plain",
							["text"] = FormatAssemblySummary(match)
						}
					}
				});
			}

			return CreateError(id, -32602, "Unknown resource: " + uri);
		}

		JObject CreateSessionJson() {
			var loaded = tools.Session.Loaded;
			var assemblies = new JArray();
			foreach (var assembly in loaded) {
				assemblies.Add(new JObject {
					["id"] = assembly.Id,
					["path"] = assembly.Path
				});
			}
			return new JObject {
				["mode"] = tools.Services.Runtime.Mode,
				["version"] = tools.Services.Runtime.Version,
				["toolCount"] = tools.Tools.Count,
				["writeMode"] = tools.Write.Enabled,
				["writeAllowed"] = tools.Write.AllowToggle,
				["guiAvailable"] = tools.Services.Gui is not null,
				["bamlAvailable"] = tools.Services.Baml is not null,
				["debuggerAvailable"] = tools.Services.Debugger is not null,
				["startedUtc"] = tools.Services.Runtime.StartedUtc.ToString("o", CultureInfo.InvariantCulture),
				["assemblies"] = assemblies
			};
		}

		static string FormatAssemblySummary(LoadedAssembly assembly) {
			var module = assembly.Module;
			var sb = new StringBuilder();
			sb.AppendLine("Id: " + assembly.Id);
			sb.AppendLine("Path: " + assembly.Path);
			sb.AppendLine("Module: " + module.Name);
			sb.AppendLine("Assembly: " + (module.Assembly?.FullName ?? "(none)"));
			sb.AppendLine("Runtime: " + module.RuntimeVersion);
			sb.AppendLine("Types: " + module.GetTypes().Count(t => !t.IsGlobalModuleType).ToString(CultureInfo.InvariantCulture));
			sb.AppendLine("EntryPoint: " + (module.EntryPoint?.FullName ?? "(none)"));
			sb.AppendLine("References: " + module.GetAssemblyRefs().Count().ToString(CultureInfo.InvariantCulture));
			return sb.ToString();
		}
		#endregion

		#region Prompts
		static JArray CreatePromptsList() {
			return new JArray {
				new JObject {
					["name"] = "analyze-assembly",
					["description"] = "Structured analysis of a loaded assembly.",
					["arguments"] = new JArray {
						PromptArgument("assembly", "Assembly id, file name or path. Defaults to the default assembly.", false)
					}
				},
				new JObject {
					["name"] = "investigate-obfuscation",
					["description"] = "Look for obfuscation, packing and anti-debug tricks.",
					["arguments"] = new JArray {
						PromptArgument("assembly", "Assembly id, file name or path.", false)
					}
				},
				new JObject {
					["name"] = "patch-method",
					["description"] = "Safely patch a method body and verify the result.",
					["arguments"] = new JArray {
						PromptArgument("type", "Declaring type.", true),
						PromptArgument("method", "Method to patch.", true),
						PromptArgument("change", "Desired change, eg 'always return 42'.", true)
					}
				},
				new JObject {
					["name"] = "export-project",
					["description"] = "Export an assembly as a compilable C# project.",
					["arguments"] = new JArray {
						PromptArgument("assembly", "Assembly id, file name or path.", false),
						PromptArgument("output_directory", "Destination directory.", true)
					}
				}
			};
		}

		static JObject PromptArgument(string name, string description, bool required) {
			return new JObject {
				["name"] = name,
				["description"] = description,
				["required"] = required
			};
		}

		JObject? HandlePromptGet(JToken? id, JObject args) {
			var name = args["name"]?.Type == JTokenType.String ? (string?)args["name"] : null;
			if (string.IsNullOrEmpty(name))
				return CreateError(id, -32602, "Missing 'name'.");
			var arguments = args["arguments"] as JObject ?? new JObject();
			var assembly = arguments["assembly"]?.ToString() ?? "(default assembly)";
			string text;
			string description;
			switch (name) {
			case "analyze-assembly":
				description = "Analyze a .NET assembly";
				text = "Analyze the .NET assembly '" + assembly + "'.\n" +
					"1. Call get_assembly_info, get_metadata_stats and list_namespaces.\n" +
					"2. List the interesting types with list_types and inspect them with get_type/get_type_layout.\n" +
					"3. Check dependencies with list_assembly_references and run detect_obfuscator.\n" +
					"4. Summarize the entry point, key types, suspicious members and dependencies.";
				break;
			case "investigate-obfuscation":
				description = "Investigate obfuscation";
				text = "Investigate obfuscation in '" + assembly + "'.\n" +
					"1. Call detect_obfuscator and search_suspicious_names.\n" +
					"2. Look for encrypted/invalid strings with list_strings and search_strings.\n" +
					"3. Inspect the module .cctor and the entry point IL with get_method_il.\n" +
					"4. Dump the .cctor / entry point IL with get_method_il and check for decryption loops.\n" +
					"5. Report findings and recommended next steps.";
				break;
			case "patch-method": {
				var type = arguments["type"]?.ToString() ?? "(type)";
				var method = arguments["method"]?.ToString() ?? "(method)";
				var change = arguments["change"]?.ToString() ?? "(describe the change)";
				description = "Patch a method body";
				text = "Patch " + type + "::" + method + " so that: " + change + ".\n" +
					"1. Inspect the current code with get_method_il and decompile_method.\n" +
					"2. Call set_write_mode(enabled=true).\n" +
					"3. Apply set_method_body (JSON IL), or rename_*/set_field_constant as needed.\n" +
					"4. Save to a copy with save_assembly (never overwrite the source file).\n" +
					"5. Reopen the output and verify; use undo_last_write if the result is wrong.";
				break;
			}
			case "export-project": {
				var output = arguments["output_directory"]?.ToString() ?? "(output directory)";
				description = "Export an assembly as a project";
				text = "Export '" + assembly + "' as a compilable C# project.\n" +
					"1. Call generate_project with output_directory '" + output + "'.\n" +
					"2. Build it with 'dotnet build' and report remaining errors.\n" +
					"3. List generated files and note decompiler limitations.";
				break;
			}
			default:
				return CreateError(id, -32602, "Unknown prompt: " + name);
			}

			return CreateResult(id, new JObject {
				["description"] = description,
				["messages"] = new JArray {
					new JObject {
						["role"] = "user",
						["content"] = new JObject {
							["type"] = "text",
							["text"] = text
						}
					}
				}
			});
		}
		#endregion

		static JObject? CreateResult(JToken? id, JObject result) {
			if (id is null)
				return null;
			return new JObject {
				["jsonrpc"] = "2.0",
				["id"] = id,
				["result"] = result
			};
		}

		static JObject? CreateError(JToken? id, int code, string message) {
			if (id is null)
				return null;
			return new JObject {
				["jsonrpc"] = "2.0",
				["id"] = id,
				["error"] = new JObject {
					["code"] = code,
					["message"] = message ?? string.Empty
				}
			};
		}

		void Log(string message) => log?.Invoke("[dnSpy.Mcp] " + message);
	}
}
