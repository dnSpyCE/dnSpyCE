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
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Globalization;
using System.Windows;
using dnSpy.Contracts.MVVM;
using dnSpy.Contracts.Settings;
using dnSpy.Contracts.Settings.Dialog;

namespace dnSpy.Mcp.Extension.Settings {
	[Export(typeof(IAppSettingsPageProvider))]
	sealed class McpAppSettingsPageProvider : IAppSettingsPageProvider {
		readonly ISettingsService settingsService;
		readonly McpServerHost host;

		[ImportingConstructor]
		public McpAppSettingsPageProvider(ISettingsService settingsService, McpServerHost host) {
			this.settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
			this.host = host ?? throw new ArgumentNullException(nameof(host));
		}

		public IEnumerable<AppSettingsPage> Create() {
			yield return new McpAppSettingsPage(settingsService, host);
		}
	}

	sealed class McpAppSettingsPage : AppSettingsPage {
		internal static readonly Guid PageGuid = new Guid("8A7B6C5D-4E3F-4A2B-9C1D-0E2F3A4B5C6D");

		readonly McpServerHost host;
		readonly McpSettings settings;
		McpSettingsControl? control;
		string portText;
		string info = string.Empty;

		public override Guid Guid => PageGuid;
		public override double Order => AppSettingsConstants.ORDER_BACKGROUNDIMAGE + 500;
		public override string Title => "MCP";
		public override object? UIObject => control ??= new McpSettingsControl { DataContext = this };

		public McpAppSettingsPage(ISettingsService settingsService, McpServerHost host) {
			this.host = host;
			settings = new McpSettings();
			settings.Load(settingsService.GetOrCreateSection(McpSettingsConstants.SettingsGuid));
			portText = settings.Port.ToString(CultureInfo.InvariantCulture);
			host.StateChanged += Host_StateChanged;
		}

		void Host_StateChanged(object? sender, EventArgs e) {
			OnPropertyChanged(nameof(StatusText));
			OnPropertyChanged(nameof(ClientJson));
		}

		public bool Enabled {
			get => settings.Enabled;
			set {
				if (settings.Enabled == value)
					return;
				settings.Enabled = value;
				OnPropertyChanged(nameof(Enabled));
			}
		}

		public bool AutoStart {
			get => settings.AutoStart;
			set {
				if (settings.AutoStart == value)
					return;
				settings.AutoStart = value;
				OnPropertyChanged(nameof(AutoStart));
			}
		}

		public string PortText {
			get => portText;
			set {
				if (portText == value)
					return;
				portText = value ?? string.Empty;
				if (TryGetPort(out int port))
					settings.Port = port;
				OnPropertyChanged(nameof(PortText));
				OnPropertyChanged(nameof(PortError));
				OnPropertyChanged(nameof(ClientJson));
			}
		}

		public string PortError => TryGetPort(out _) ? string.Empty : "端口必须是 1024-65535 之间的整数 (port must be 1024-65535)";

		public bool AllowWrite {
			get => settings.AllowWrite;
			set {
				if (settings.AllowWrite == value)
					return;
				settings.AllowWrite = value;
				OnPropertyChanged(nameof(AllowWrite));
			}
		}

		public string StatusText => host.Status;

		public string ClientJson => McpServerHost.CreateClientJson(settings.Port);

		public string Info {
			get => info;
			set {
				if (info == value)
					return;
				info = value ?? string.Empty;
				OnPropertyChanged(nameof(Info));
			}
		}

		public RelayCommand StartCommand => startCommand ??= new RelayCommand(a => StartServer());
		RelayCommand? startCommand;

		public RelayCommand StopCommand => stopCommand ??= new RelayCommand(a => {
			host.Stop();
			Info = "已停止 (stopped)";
		});
		RelayCommand? stopCommand;

		public RelayCommand RegenerateJsonCommand => regenerateJsonCommand ??= new RelayCommand(a => {
			OnPropertyChanged(nameof(ClientJson));
			Info = "已按当前端口生成 JSON (JSON generated)";
		});
		RelayCommand? regenerateJsonCommand;

		public RelayCommand CopyJsonCommand => copyJsonCommand ??= new RelayCommand(a => {
			try {
				Clipboard.SetText(ClientJson);
				Info = "已复制到剪贴板 (copied to clipboard)";
			}
			catch (Exception ex) {
				Info = "复制失败 (copy failed): " + ex.Message;
			}
		});
		RelayCommand? copyJsonCommand;

		void StartServer() {
			if (!TryGetPort(out int port)) {
				Info = "端口无效，未启动 (invalid port)";
				return;
			}
			settings.Port = port;
			host.Start(settings);
			Info = "启动请求已发送 (start requested)";
		}

		bool TryGetPort(out int port) {
			if (int.TryParse(portText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out port) &&
				McpSettingsConstants.IsValidPort(port))
				return true;
			port = settings.Port;
			return false;
		}

		public override void OnApply() {
			if (TryGetPort(out int port))
				settings.Port = port;
			host.Apply(settings);
			OnPropertyChanged(nameof(StatusText));
			OnPropertyChanged(nameof(ClientJson));
		}

		public override void OnClosed() => host.StateChanged -= Host_StateChanged;

		public override string[]? GetSearchStrings() => new[] {
			"Enable MCP server",
			"Start automatically",
			"Port",
			"Start",
			"Stop",
			"Copy JSON",
			"Client configuration",
			"http://127.0.0.1",
			"Allow write mode",
		};
	}
}
