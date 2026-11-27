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
using System.Text;
using Newtonsoft.Json.Linq;

namespace dnSpy.Mcp {
	public sealed partial class ToolCatalog {
		void AddHostTools() {
			tools.Add(new ToolDef(
				"get_mcp_status",
				"Report the MCP session state: mode, tool count, loaded assemblies, write mode, GUI availability.",
				Schema(new JObject()),
				args => ToolOutcome.Ok(FormatStatus())));
		}

		string FormatStatus() {
			var runtime = services.Runtime;
			var sb = new StringBuilder();
			sb.AppendLine("Mode: " + runtime.Mode);
			sb.AppendLine("Version: " + runtime.Version);
			sb.AppendLine("Tools: " + tools.Count.ToString(CultureInfo.InvariantCulture));
			sb.AppendLine("Started: " + runtime.StartedUtc.ToString("u", CultureInfo.InvariantCulture));
			sb.AppendLine("Assemblies: " + session.Loaded.Count.ToString(CultureInfo.InvariantCulture));
			foreach (var loaded in session.Loaded)
				sb.AppendLine("  " + loaded.Id + "\t" + loaded.Path);
			sb.AppendLine("Write mode: " + (services.Write.Enabled ? "ON" : "OFF") +
				" (toggle allowed: " + (services.Write.AllowToggle ? "yes" : "no") + ")");
			sb.AppendLine("GUI bridge: " + (services.Gui is null ? "unavailable" : "available"));
			sb.AppendLine("BAML support: " + (services.Baml is null ? "unavailable" : "available"));
			sb.AppendLine("Debugger bridge: " + (services.Debugger is null ? "unavailable" : "available"));
			return sb.ToString();
		}
	}
}
