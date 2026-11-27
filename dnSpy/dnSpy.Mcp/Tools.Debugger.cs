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
using Newtonsoft.Json.Linq;

namespace dnSpy.Mcp {
	public sealed partial class ToolCatalog {
		void AddDebuggerTools() {
			tools.Add(new ToolDef(
				"debug_state",
				"Report the debugger state (debugging, running, processes and threads).",
				Schema(new JObject()),
				args => ToolOutcome.Ok(GetDebugger().State())));

			tools.Add(new ToolDef(
				"debug_start",
				"Start debugging an executable.",
				Schema(new JObject {
					["path"] = Prop("string", "Executable to debug. Defaults to the loaded assembly path."),
					["arguments"] = Prop("string", "Optional command line arguments."),
					["break_at_entry"] = BoolProp("Break at the entry point. Default: true.")
				}),
				args => {
					var path = OptString(args, "path") ?? session.Get(OptString(args, "assembly")).Path;
					return ToolOutcome.Ok(GetDebugger().Start(path, OptString(args, "arguments"), OptBool(args, "break_at_entry", true)));
				}));

			tools.Add(new ToolDef(
				"debug_attach",
				"Attach to a running process. Not supported (dnSpy's attach options are internal).",
				Schema(new JObject {
					["pid"] = IntProp("Process id.")
				}, "pid"),
				args => {
					throw new McpToolException(McpErrorCode.Unsupported,
						"Attaching isn't supported through dnSpy's public contracts (all AttachToProgramOptions implementations are internal).");
				}));

			tools.Add(new ToolDef(
				"debug_break",
				"Break all debugged processes.",
				Schema(new JObject()),
				args => {
					GetDebugger().Break();
					return ToolOutcome.Ok("Requested a break.");
				}));

			tools.Add(new ToolDef(
				"debug_continue",
				"Continue all debugged processes.",
				Schema(new JObject()),
				args => {
					GetDebugger().Continue();
					return ToolOutcome.Ok("Continued all processes.");
				}));

			tools.Add(new ToolDef(
				"debug_stop",
				"Stop debugging all processes.",
				Schema(new JObject()),
				args => {
					GetDebugger().Stop();
					return ToolOutcome.Ok("Stopped debugging.");
				}));

			tools.Add(new ToolDef(
				"set_breakpoint",
				"Set an IL breakpoint (optionally conditional) on a method.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = TypeProp(),
					["method"] = Prop("string", "Method name, signature or unique substring."),
					["il_offset"] = IntProp("IL offset within the method. Default: 0."),
					["condition"] = Prop("string", "Optional condition expression, eg 'i == 5'.")
				}, "type", "method"),
				args => {
					var assembly = session.Get(OptString(args, "assembly"));
					var type = ResolveTypeOrThrow(assembly.Module, ReqString(args, "type"));
					var method = ResolveMethodOrThrow(type, ReqString(args, "method"));
					if (method.MDToken.Raw == 0)
						throw new McpToolException(McpErrorCode.InvalidArgument,
							"The method was created in this session. Save and reload it before setting breakpoints.");
					uint offset = args["il_offset"] is null || args["il_offset"]!.Type == JTokenType.Null
						? 0
						: ParseUInt32(args["il_offset"]!, "il_offset");
					var condition = OptString(args, "condition");
					return ToolOutcome.Ok(GetDebugger().SetBreakpoint(assembly.Path, method.MDToken.Raw, offset, condition));
				}));

			tools.Add(new ToolDef(
				"list_breakpoints",
				"List the current code breakpoints.",
				Schema(new JObject()),
				args => ToolOutcome.Ok(GetDebugger().ListBreakpoints())));

			tools.Add(new ToolDef(
				"remove_breakpoint",
				"Remove a code breakpoint by id.",
				Schema(new JObject {
					["id"] = IntProp("Breakpoint id (see list_breakpoints).")
				}, "id"),
				args => {
					GetDebugger().RemoveBreakpoint(OptInt(args, "id", -1));
					return ToolOutcome.Ok("Removed breakpoint.");
				}));

			tools.Add(new ToolDef(
				"get_threads",
				"List the threads of the debugged processes.",
				Schema(new JObject()),
				args => ToolOutcome.Ok(GetDebugger().ListThreads())));

			tools.Add(new ToolDef(
				"get_callstack",
				"Get the call stack of the active thread.",
				Schema(new JObject {
					["max_frames"] = IntProp("Maximum number of frames. Default: 50.")
				}),
				args => ToolOutcome.Ok(GetDebugger().GetCallStack(Clamp(OptInt(args, "max_frames", 50), 1, 500)))));

			tools.Add(new ToolDef(
				"get_locals",
				"Get the local variables of the active stack frame.",
				Schema(new JObject {
					["max_items"] = IntProp("Maximum number of locals. Default: 100.")
				}),
				args => ToolOutcome.Ok(GetDebugger().GetLocals(Clamp(OptInt(args, "max_items", 100), 1, 1000)))));

			tools.Add(new ToolDef(
				"eval_expression",
				"Evaluate a C# expression in the active stack frame.",
				Schema(new JObject {
					["expression"] = Prop("string", "Expression to evaluate.")
				}, "expression"),
				args => ToolOutcome.Ok(GetDebugger().Evaluate(ReqString(args, "expression")))));

			tools.Add(new ToolDef(
				"read_memory",
				"Read debuggee memory.",
				Schema(new JObject {
					["address"] = Prop("string", "Address, decimal or 0x... hex."),
					["size"] = IntProp("Number of bytes. Default: 64, max: 4096.")
				}, "address"),
				args => {
					var addressToken = args["address"] ?? throw new McpToolException(McpErrorCode.InvalidArgument, "'address' is required.");
					ulong address = ParseUInt64(addressToken, "address");
					int size = Clamp(OptInt(args, "size", 64), 1, 4096);
					return ToolOutcome.Ok(GetDebugger().ReadMemory(address, size));
				}));

			tools.Add(new ToolDef(
				"write_memory",
				"Write bytes into debuggee memory.",
				Schema(new JObject {
					["address"] = Prop("string", "Address, decimal or 0x... hex."),
					["hex"] = Prop("string", "Bytes to write, eg '90 90'.")
				}, "address", "hex"),
				args => {
					var addressToken = args["address"] ?? throw new McpToolException(McpErrorCode.InvalidArgument, "'address' is required.");
					ulong address = ParseUInt64(addressToken, "address");
					var bytes = PePatcher.ParseHex(ReqString(args, "hex"));
					GetDebugger().WriteMemory(address, bytes);
					return ToolOutcome.Ok("Wrote " + bytes.Length.ToString(CultureInfo.InvariantCulture) +
						" byte(s) at 0x" + address.ToString("X", CultureInfo.InvariantCulture) + ".");
				}));
		}

		IDebuggerBridge GetDebugger() {
			var debugger = services.Debugger;
			if (debugger is null)
				throw new McpToolException(McpErrorCode.DebuggerUnavailable,
					"This MCP session isn't connected to a running dnSpyCE GUI with the debugger available.");
			return debugger;
		}

		static ulong ParseUInt64(JToken token, string name) {
			var text = token.ToString().Trim();
			ulong value;
			if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) {
				if (!ulong.TryParse(text.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value))
					throw new McpToolException(McpErrorCode.InvalidArgument, "'" + name + "' isn't a valid hex number.");
			}
			else if (!ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
				throw new McpToolException(McpErrorCode.InvalidArgument, "'" + name + "' isn't a valid number.");
			return value;
		}
	}
}
