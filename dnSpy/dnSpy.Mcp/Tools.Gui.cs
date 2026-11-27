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
using Newtonsoft.Json.Linq;

namespace dnSpy.Mcp {
	public sealed partial class ToolCatalog {
		void AddGuiTools() {
			tools.Add(new ToolDef(
				"list_open_documents",
				"List the documents (assemblies) currently open in the dnSpyCE GUI.",
				Schema(new JObject()),
				args => ToolOutcome.Ok(GetGui().ListOpenDocuments())));

			tools.Add(new ToolDef(
				"get_selected_node",
				"Describe the node currently selected in the GUI document tree.",
				Schema(new JObject()),
				args => ToolOutcome.Ok(GetGui().GetSelectedNode())));

			tools.Add(new ToolDef(
				"get_active_tab",
				"Describe the GUI's active tab (title, content type, nodes).",
				Schema(new JObject()),
				args => ToolOutcome.Ok(GetGui().GetActiveTab())));

			tools.Add(new ToolDef(
				"navigate_to",
				"Navigate the GUI to a token, type, method or field and highlight it.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["type"] = Prop("string", "Type full name, simple name or MD token."),
					["method"] = Prop("string", "Optional method within 'type'."),
					["field"] = Prop("string", "Optional field within 'type'."),
					["token"] = Prop("string", "MD token, eg 0x06000001. Overrides type/method/field.")
				}),
				args => {
					var token = OptString(args, "token");
					var type = OptString(args, "type");
					if (token is null && type is null)
						throw new McpToolException(McpErrorCode.InvalidArgument,
							"Provide 'token' or 'type' (optionally with method/field).");
					return ToolOutcome.Ok(GetGui().NavigateTo(
						OptString(args, "assembly"),
						type,
						OptString(args, "method"),
						OptString(args, "field"),
						token));
				}));

			tools.Add(new ToolDef(
				"open_document",
				"Open a file in the GUI (loads it into the document tree if needed).",
				Schema(new JObject {
					["path"] = Prop("string", "Path to the file to open.")
				}, "path"),
				args => ToolOutcome.Ok(GetGui().OpenDocument(ReqString(args, "path")))));

			tools.Add(new ToolDef(
				"go_to_offset",
				"Map an RVA to a file offset (or back) and open the document in the GUI.",
				Schema(new JObject {
					["assembly"] = AssemblyProp(),
					["rva"] = IntProp("RVA. Give this or file_offset."),
					["file_offset"] = IntProp("File offset. Give this or rva.")
				}),
				args => {
					uint? rva = args["rva"] is null || args["rva"]!.Type == JTokenType.Null ? (uint?)null : ParseUInt32(args["rva"]!, "rva");
					uint? fileOffset = args["file_offset"] is null || args["file_offset"]!.Type == JTokenType.Null ? (uint?)null : ParseUInt32(args["file_offset"]!, "file_offset");
					if (rva is null && fileOffset is null)
						throw new McpToolException(McpErrorCode.InvalidArgument, "Provide 'rva' or 'file_offset'.");
					return ToolOutcome.Ok(GetGui().GoToOffset(OptString(args, "assembly"), rva, fileOffset));
				}));

			tools.Add(new ToolDef(
				"refresh_document",
				"Refresh the GUI's metadata/tabs for a document after external changes.",
				Schema(new JObject {
					["assembly"] = AssemblyProp()
				}),
				args => ToolOutcome.Ok(GetGui().RefreshDocument(OptString(args, "assembly")))));
		}

		IGuiIntegration GetGui() {
			var gui = services.Gui;
			if (gui is null)
				throw new McpToolException(McpErrorCode.NotGui,
					"This MCP session isn't connected to a running dnSpyCE GUI. Start dnSpyCE with the MCP server enabled.");
			return gui;
		}
	}
}
