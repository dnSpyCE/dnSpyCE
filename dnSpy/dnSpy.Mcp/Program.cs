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
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace dnSpy.Mcp {
	static class Program {
		static int Main(string[] args) {
			if (args.Length > 0 && (args[0] == "-h" || args[0] == "--help")) {
				Console.Error.WriteLine("dnSpy.Mcp - Model Context Protocol server for dnSpyCE");
				Console.Error.WriteLine();
				Console.Error.WriteLine("Usage: dnSpy.Mcp [--standalone] [--writable]");
				Console.Error.WriteLine();
				Console.Error.WriteLine("Speaks the MCP stdio transport (newline-delimited JSON-RPC 2.0).");
				Console.Error.WriteLine("If a dnSpyCE GUI is running with the MCP server enabled, every request is");
				Console.Error.WriteLine("forwarded to it, so the MCP session is the same as the GUI session.");
				Console.Error.WriteLine("Use --standalone to always run a private dnlib session instead.");
				Console.Error.WriteLine("Use --writable to allow set_write_mode(true) in standalone sessions.");
				Console.Error.WriteLine();
				Console.Error.WriteLine("Add it to your MCP client config, eg:");
				Console.Error.WriteLine("  { \"command\": \"<path>\\dnSpy.Mcp.exe\", \"args\": [] }");
				return 0;
			}

			bool standalone = false;
			bool writable = false;
			foreach (var arg in args) {
				if (string.Equals(arg, "--standalone", StringComparison.OrdinalIgnoreCase))
					standalone = true;
				else if (string.Equals(arg, "--writable", StringComparison.OrdinalIgnoreCase))
					writable = true;
			}

			// stdout is the MCP transport, it must only contain JSON-RPC messages.
			var utf8 = new UTF8Encoding(false);
			using (var stdin = new StreamReader(Console.OpenStandardInput(), utf8))
			using (var stdout = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true }) {
				try {
					if (!standalone) {
						var guiUrl = TryGetGuiEndpoint();
						if (guiUrl is not null)
							return RunProxy(guiUrl, stdin, stdout);
					}
					using (var session = new AssemblySession()) {
						var services = new McpServices();
						services.Runtime.Mode = "standalone";
						services.Write.AllowToggle = writable;
						services.Baml = BamlSupportLoader.TryCreate();
						new McpServer(stdin, stdout, session, services).Run();
					}
					return 0;
				}
				catch (Exception ex) {
					Console.Error.WriteLine("[dnSpy.Mcp] Fatal: " + ex);
					return 1;
				}
			}
		}

		internal static string EndpointFilePath => Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "dnSpyCE", "mcp-endpoint.json");

		/// <summary>
		/// Returns the URL of the running dnSpyCE GUI MCP endpoint, or null if there is none.
		/// </summary>
		static string? TryGetGuiEndpoint() {
			try {
				if (!File.Exists(EndpointFilePath))
					return null;
				var obj = JObject.Parse(File.ReadAllText(EndpointFilePath));
				var url = (string?)obj["url"];
				int pid = obj["pid"]?.Value<int>() ?? 0;
				if (string.IsNullOrEmpty(url) || pid == 0)
					return null;
				try {
					using (var process = Process.GetProcessById(pid)) {
						if (process.HasExited)
							return null;
					}
				}
				catch {
					return null;
				}
				return Ping(url!) ? url : null;
			}
			catch {
				return null;
			}
		}

		static bool Ping(string url) {
			try {
				var response = Post(url, "{\"jsonrpc\":\"2.0\",\"id\":0,\"method\":\"ping\"}", 2000);
				return !string.IsNullOrEmpty(response) &&
					response!.IndexOf("\"result\"", StringComparison.Ordinal) >= 0;
			}
			catch {
				return false;
			}
		}

		static int RunProxy(string url, TextReader stdin, TextWriter stdout) {
			Console.Error.WriteLine("[dnSpy.Mcp] Forwarding MCP session to dnSpyCE GUI: " + url);
			string? line;
			while ((line = stdin.ReadLine()) is not null) {
				if (line.Length == 0)
					continue;
				try {
					var response = Post(url, line, 600000);
					if (string.IsNullOrEmpty(response))
						continue;
					stdout.WriteLine(response);
					stdout.Flush();
				}
				catch (Exception ex) {
					Console.Error.WriteLine("[dnSpy.Mcp] Proxy error: " + ex.Message);
					WriteProxyError(stdout, line, ex.Message);
				}
			}
			return 0;
		}

		static void WriteProxyError(TextWriter stdout, string request, string message) {
			string? id = null;
			try {
				var obj = JObject.Parse(request);
				var idToken = obj["id"];
				if (idToken is not null && idToken.Type != JTokenType.Null)
					id = idToken.ToString(Formatting.None);
			}
			catch {
			}
			if (id is null)
				return;
			var error = new JObject {
				["jsonrpc"] = "2.0",
				["id"] = JToken.Parse(id),
				["error"] = new JObject {
					["code"] = -32603,
					["message"] = "dnSpyCE GUI proxy error: " + message
				}
			};
			stdout.WriteLine(error.ToString(Formatting.None));
			stdout.Flush();
		}

		static readonly HttpClient httpClient = CreateHttpClient();

		static HttpClient CreateHttpClient() {
			// The GUI endpoint is always localhost; never use a system proxy.
			var handler = new HttpClientHandler {
				UseProxy = false,
				AllowAutoRedirect = true
			};
			return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
		}

		static string? Post(string url, string body, int timeoutMs) {
			using (var cts = new CancellationTokenSource(timeoutMs))
			using (var content = new StringContent(body, Encoding.UTF8, "application/json")) {
				using (var response = httpClient.PostAsync(url, content, cts.Token).GetAwaiter().GetResult()) {
					response.EnsureSuccessStatusCode();
					return response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
				}
			}
		}
	}
}
