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
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace dnSpy.Mcp {
	/// <summary>
	/// MCP server transport: stdio, newline-delimited JSON-RPC 2.0 (one message per line).
	/// stdout is reserved for protocol messages, all diagnostics go to stderr.
	/// </summary>
	sealed class McpServer {
		readonly TextReader input;
		readonly TextWriter output;
		readonly McpProtocol protocol;

		public McpServer(TextReader input, TextWriter output, AssemblySession session, McpServices? services = null) {
			this.input = input ?? throw new ArgumentNullException(nameof(input));
			this.output = output ?? throw new ArgumentNullException(nameof(output));
			protocol = new McpProtocol(new ToolCatalog(session ?? throw new ArgumentNullException(nameof(session)), services), Log);
		}

		public void Run() {
			string? line;
			while ((line = input.ReadLine()) is not null) {
				if (line.Length == 0)
					continue;

				JObject message;
				try {
					message = JObject.Parse(line);
				}
				catch (Exception ex) {
					Log("Invalid JSON: " + ex.Message);
					continue;
				}

				try {
					var response = protocol.Handle(message);
					if (response is not null)
						Write(response);
				}
				catch (Exception ex) {
					Log("Unhandled error: " + ex);
				}
			}
		}

		void Write(JObject message) {
			output.WriteLine(message.ToString(Formatting.None));
			output.Flush();
		}

		static void Log(string message) => Console.Error.WriteLine(message);
	}
}
