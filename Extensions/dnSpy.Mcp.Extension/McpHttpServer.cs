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
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace dnSpy.Mcp.Extension {
	/// <summary>
	/// MCP transport: Streamable HTTP on http://127.0.0.1:{port}/mcp (loopback only).
	/// Every POST is a complete JSON-RPC exchange; responses are plain JSON (no SSE).
	/// </summary>
	sealed class McpHttpServer : IDisposable {
		const string MCP_PATH = "/mcp";
		static readonly TimeSpan SessionIdleTimeout = TimeSpan.FromMinutes(30);

		readonly int port;
		readonly Action<string> log;
		readonly HttpListener listener;
		readonly IAssemblyProvider provider;
		readonly McpServices services;
		readonly McpProtocol protocol;
		readonly object protocolLock = new object();
		readonly ConcurrentDictionary<string, DateTime> sessions = new ConcurrentDictionary<string, DateTime>(StringComparer.Ordinal);
		Thread? thread;

		public string Url => "http://127.0.0.1:" + port.ToString(System.Globalization.CultureInfo.InvariantCulture) + MCP_PATH;

		public McpHttpServer(int port, IAssemblyProvider provider, McpServices services, Action<string> log) {
			this.port = port;
			this.provider = provider;
			this.services = services ?? new McpServices();
			this.log = log;
			listener = new HttpListener();
			listener.Prefixes.Add("http://127.0.0.1:" + port.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/");
			protocol = new McpProtocol(new ToolCatalog(provider, this.services), log);
		}

		public void Start() {
			listener.Start();
			thread = new Thread(AcceptLoop) {
				IsBackground = true,
				Name = "dnSpy MCP server",
			};
			thread.Start();
		}

		void AcceptLoop() {
			while (listener.IsListening) {
				HttpListenerContext context;
				try {
					context = listener.GetContext();
				}
				catch (HttpListenerException) {
					break;
				}
				catch (ObjectDisposedException) {
					break;
				}
				catch (Exception ex) {
					log("Accept error: " + ex.Message);
					break;
				}
				ThreadPool.QueueUserWorkItem(_ => HandleContext(context));
			}
		}

		void HandleContext(HttpListenerContext context) {
			try {
				HandleRequest(context);
			}
			catch (Exception ex) {
				log("Request error: " + ex);
				try {
					WriteJson(context.Response, 500, new JObject { ["error"] = ex.Message });
				}
				catch {
				}
			}
		}

		void HandleRequest(HttpListenerContext context) {
			var request = context.Request;
			var response = context.Response;

			var path = request.Url?.AbsolutePath ?? string.Empty;
			if (path.Length > 1 && path.EndsWith("/", StringComparison.Ordinal))
				path = path.Substring(0, path.Length - 1);
			if (!string.Equals(path, MCP_PATH, StringComparison.Ordinal)) {
				WriteJson(response, 404, new JObject { ["error"] = "Not found" });
				return;
			}

			if (string.Equals(request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)) {
				response.StatusCode = 405;
				response.AddHeader("Allow", "POST, DELETE");
				WriteBytes(response, Array.Empty<byte>(), null);
				return;
			}

			if (string.Equals(request.HttpMethod, "DELETE", StringComparison.OrdinalIgnoreCase)) {
				var deleteSessionId = GetSessionId(request);
				PurgeExpiredSessions();
				if (!string.IsNullOrEmpty(deleteSessionId) && !sessions.TryRemove(deleteSessionId!, out _)) {
					WriteJson(response, 404, new JObject { ["error"] = "Unknown session" });
					return;
				}
				WriteJson(response, 200, new JObject());
				return;
			}

			if (!string.Equals(request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)) {
				response.StatusCode = 405;
				response.AddHeader("Allow", "POST, DELETE");
				WriteBytes(response, Array.Empty<byte>(), null);
				return;
			}

			var sessionId = GetSessionId(request);
			PurgeExpiredSessions();
			if (!string.IsNullOrEmpty(sessionId) && !sessions.ContainsKey(sessionId!)) {
				WriteJson(response, 404, new JObject { ["error"] = "Unknown session" });
				return;
			}

			string body;
			using (var reader = new StreamReader(request.InputStream, Encoding.UTF8))
				body = reader.ReadToEnd();

			JToken token;
			try {
				token = JToken.Parse(body);
			}
			catch {
				WriteJson(response, 400, new JObject { ["error"] = "Invalid JSON" });
				return;
			}

			bool isInitialize = IsInitializeRequest(token);
			string? issuedSessionId = null;
			if (isInitialize) {
				if (string.IsNullOrEmpty(sessionId)) {
					issuedSessionId = Guid.NewGuid().ToString("N");
					sessions[issuedSessionId] = DateTime.UtcNow;
				}
				else
					sessions[sessionId!] = DateTime.UtcNow;
			}
			else if (!string.IsNullOrEmpty(sessionId))
				sessions[sessionId!] = DateTime.UtcNow;

			JToken? result;
			lock (protocolLock) {
				if (token is JArray array) {
					var responses = new JArray();
					foreach (var message in array.OfType<JObject>()) {
						var r = protocol.Handle(message);
						if (r is not null)
							responses.Add(r);
					}
					result = responses.Count == 0 ? null : responses;
				}
				else if (token is JObject message)
					result = protocol.Handle(message);
				else
					result = null;
			}

			if (issuedSessionId is not null)
				response.AddHeader("Mcp-Session-Id", issuedSessionId);

			if (result is null) {
				response.StatusCode = 202;
				WriteBytes(response, Array.Empty<byte>(), "application/json; charset=utf-8");
				return;
			}

			WriteJson(response, 200, result);
		}

		static string? GetSessionId(HttpListenerRequest request) {
			var value = request.Headers["Mcp-Session-Id"];
			return string.IsNullOrWhiteSpace(value) ? null : value!.Trim();
		}

		static bool IsInitializeRequest(JToken token) {
			if (token is JObject obj)
				return string.Equals(obj["method"]?.ToString(), "initialize", StringComparison.Ordinal);
			if (token is JArray array)
				return array.OfType<JObject>().Any(o => string.Equals(o["method"]?.ToString(), "initialize", StringComparison.Ordinal));
			return false;
		}

		void PurgeExpiredSessions() {
			if (sessions.IsEmpty)
				return;
			var cutoff = DateTime.UtcNow - SessionIdleTimeout;
			foreach (var pair in sessions) {
				if (pair.Value < cutoff)
					sessions.TryRemove(pair.Key, out _);
			}
		}

		static void WriteJson(HttpListenerResponse response, int statusCode, JToken token) {
			var bytes = Encoding.UTF8.GetBytes(token.ToString(Formatting.None));
			response.StatusCode = statusCode;
			WriteBytes(response, bytes, "application/json; charset=utf-8");
		}

		static void WriteBytes(HttpListenerResponse response, byte[] bytes, string? contentType) {
			if (contentType is not null)
				response.ContentType = contentType;
			response.ContentLength64 = bytes.Length;
			if (bytes.Length != 0)
				response.OutputStream.Write(bytes, 0, bytes.Length);
			response.Close();
		}

		public void Stop() {
			try {
				if (listener.IsListening)
					listener.Stop();
			}
			catch {
			}
			try {
				listener.Close();
			}
			catch {
			}
			try {
				thread?.Join(2000);
			}
			catch {
			}
			thread = null;
		}

		public void Dispose() {
			Stop();
			(provider as IDisposable)?.Dispose();
		}
	}
}
