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
using System.ComponentModel.Composition;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using dnSpy.Contracts.Documents;
using dnSpy.Contracts.Documents.Tabs;
using dnSpy.Contracts.Settings;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace dnSpy.Mcp.Extension {
	/// <summary>
	/// Owns the in-process MCP HTTP server and its persisted settings.
	/// </summary>
	[Export(typeof(McpServerHost))]
	sealed class McpServerHost : IDisposable {
		readonly ISettingsService settingsService;
		readonly IDsDocumentService documentService;
		readonly IDocumentTabService documentTabService;
		readonly object lockObj = new object();

		[Import]
		IBamlSupport? BamlSupport = null;

		[Import]
		IDebuggerBridge? DebuggerBridge = null;

		McpHttpServer? server;
		int? runningPort;
		string status = "已停止 (stopped)";

		[ImportingConstructor]
		public McpServerHost(ISettingsService settingsService, IDsDocumentService documentService, IDocumentTabService documentTabService) {
			this.settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
			this.documentService = documentService ?? throw new ArgumentNullException(nameof(documentService));
			this.documentTabService = documentTabService ?? throw new ArgumentNullException(nameof(documentTabService));
		}

		public bool IsRunning {
			get {
				lock (lockObj)
					return server is not null;
			}
		}

		public int? RunningPort {
			get {
				lock (lockObj)
					return runningPort;
			}
		}

		public string Status {
			get {
				lock (lockObj)
					return status;
			}
		}

		public event EventHandler? StateChanged;

		public McpSettings GetSettings() {
			var settings = new McpSettings();
			settings.Load(settingsService.GetOrCreateSection(McpSettingsConstants.SettingsGuid));
			return settings;
		}

		public void StartIfEnabled() {
			var settings = GetSettings();
			if (settings.Enabled && settings.AutoStart)
				Start(settings);
		}

		public void Start(int port) {
			var settings = GetSettings();
			settings.Port = port;
			Start(settings);
		}

		public void Start(McpSettings settings) {
			if (settings is null)
				throw new ArgumentNullException(nameof(settings));
			int port = McpSettingsConstants.FilterPort(settings.Port);

			lock (lockObj) {
				StopLocked();
				try {
					var services = new McpServices();
					services.Runtime.Mode = "gui";
					services.Gui = new GuiIntegration(documentService, documentTabService, Log);
					services.Baml = BamlSupport;
					services.Debugger = DebuggerBridge;
					services.Write.AllowToggle = settings.AllowWrite;
					var provider = new DocumentAssemblyProvider(documentService, documentTabService);
					var srv = new McpHttpServer(port, provider, services, Log);
					srv.Start();
					server = srv;
					runningPort = port;
					status = "运行中 (running): " + srv.Url;
					WriteEndpointFile(srv.Url, port);
				}
				catch (Exception ex) {
					status = "启动失败 (failed): " + ex.Message;
				}
			}
			StateChanged?.Invoke(this, EventArgs.Empty);
		}

		public void Stop() {
			lock (lockObj) {
				if (server is null)
					return;
				StopLocked();
			}
			StateChanged?.Invoke(this, EventArgs.Empty);
		}

		void StopLocked() {
			if (server is not null) {
				try {
					server.Dispose();
				}
				catch (Exception ex) {
					Log("Stop error: " + ex.Message);
				}
				server = null;
				runningPort = null;
			}
			DeleteEndpointFile();
			status = "已停止 (stopped)";
		}

		/// <summary>
		/// File the stdio <c>dnSpy.Mcp.exe</c> reads so it can forward its MCP session into this
		/// process instead of running its own empty session.
		/// </summary>
		internal static string EndpointFilePath => Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "dnSpyCE", "mcp-endpoint.json");

		void WriteEndpointFile(string url, int port) {
			try {
				var dir = Path.GetDirectoryName(EndpointFilePath);
				if (!string.IsNullOrEmpty(dir))
					Directory.CreateDirectory(dir);
				var obj = new JObject {
					["url"] = url,
					["port"] = port,
					["pid"] = Process.GetCurrentProcess().Id
				};
				File.WriteAllText(EndpointFilePath, obj.ToString(Formatting.Indented));
			}
			catch (Exception ex) {
				Log("Could not write endpoint file: " + ex.Message);
			}
		}

		static void DeleteEndpointFile() {
			try {
				if (File.Exists(EndpointFilePath))
					File.Delete(EndpointFilePath);
			}
			catch {
			}
		}

		/// <summary>
		/// Persists the settings and applies them to the running server.
		/// </summary>
		public void Apply(McpSettings settings) {
			if (settings is null)
				throw new ArgumentNullException(nameof(settings));
			settings.Port = McpSettingsConstants.FilterPort(settings.Port);
			settings.Save(settingsService.GetOrCreateSection(McpSettingsConstants.SettingsGuid));
			if (!settings.Enabled) {
				Stop();
				return;
			}
			Start(settings);
		}

		public static string CreateClientJson(int port) {
			var obj = new JObject {
				["mcpServers"] = new JObject {
					["dnspyce"] = new JObject {
						["type"] = "http",
						["url"] = "http://127.0.0.1:" + McpSettingsConstants.FilterPort(port).ToString(CultureInfo.InvariantCulture) + "/mcp"
					}
				}
			};
			return obj.ToString(Formatting.Indented);
		}

		static void Log(string message) => Debug.WriteLine(message);

		public void Dispose() => Stop();
	}
}
