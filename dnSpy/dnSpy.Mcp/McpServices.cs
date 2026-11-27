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

namespace dnSpy.Mcp {
	/// <summary>
	/// Dependencies that are only available when the MCP server runs inside the dnSpyCE GUI.
	/// The stdio server uses the defaults (no GUI, no debugger).
	/// </summary>
	public sealed class McpServices {
		public WriteSession Write { get; }
		public IGuiIntegration? Gui { get; set; }
		public IBamlSupport? Baml { get; set; }
		public IDebuggerBridge? Debugger { get; set; }
		public McpRuntimeInfo Runtime { get; }

		public McpServices() {
			Write = new WriteSession();
			Runtime = new McpRuntimeInfo();
		}
	}

	public sealed class McpRuntimeInfo {
		/// <summary>"gui" when hosted by dnSpyCE, "standalone" for the stdio server.</summary>
		public string Mode { get; set; } = "standalone";
		public string Version => "2.0.0";
		public int ToolCount { get; set; }
		public DateTime StartedUtc { get; } = DateTime.UtcNow;
	}
}
