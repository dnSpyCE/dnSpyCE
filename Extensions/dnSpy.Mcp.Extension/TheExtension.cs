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

using System.Collections.Generic;
using System.ComponentModel.Composition;
using dnSpy.Contracts.Extension;

namespace dnSpy.Mcp.Extension {
	[ExportExtension]
	sealed class TheExtension : IExtension {
		readonly McpServerHost host;

		[ImportingConstructor]
		public TheExtension(McpServerHost host) => this.host = host;

		public IEnumerable<string> MergedResourceDictionaries {
			get {
				yield break;
			}
		}

		public ExtensionInfo ExtensionInfo => extensionInfo ??= new ExtensionInfo {
			ShortDescription = "MCP server (dnSpyCE)",
		};
		ExtensionInfo? extensionInfo;

		public void OnEvent(ExtensionEvent @event, object? obj) {
			if (@event == ExtensionEvent.AppExit)
				host.Stop();
		}
	}
}
