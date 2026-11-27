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
using dnSpy.Contracts.Settings;

namespace dnSpy.Mcp.Extension {
	static class McpSettingsConstants {
		public static readonly Guid SettingsGuid = new Guid("6C1F3A2E-5B4D-4E8A-9C71-2D3F4A5B6C7D");
		public const int DefaultPort = 7777;
		public const int MinPort = 1024;
		public const int MaxPort = 65535;

		public static bool IsValidPort(int port) => port >= MinPort && port <= MaxPort;

		public static int FilterPort(int port) => IsValidPort(port) ? port : DefaultPort;
	}

	sealed class McpSettings {
		public bool Enabled { get; set; } = true;
		public int Port { get; set; } = McpSettingsConstants.DefaultPort;
		public bool AutoStart { get; set; } = true;
		public bool AllowWrite { get; set; }

		public void Load(ISettingsSection section) {
			Enabled = section.Attribute<bool?>("Enabled") ?? true;
			AutoStart = section.Attribute<bool?>("AutoStart") ?? true;
			Port = McpSettingsConstants.FilterPort(section.Attribute<int?>("Port") ?? McpSettingsConstants.DefaultPort);
			AllowWrite = section.Attribute<bool?>("AllowWrite") ?? false;
		}

		public void Save(ISettingsSection section) {
			section.Attribute("Enabled", Enabled);
			section.Attribute("AutoStart", AutoStart);
			section.Attribute("Port", Port);
			section.Attribute("AllowWrite", AllowWrite);
		}

		public McpSettings Clone() {
			var clone = new McpSettings();
			CopyTo(clone);
			return clone;
		}

		public void CopyTo(McpSettings other) {
			other.Enabled = Enabled;
			other.Port = Port;
			other.AutoStart = AutoStart;
			other.AllowWrite = AllowWrite;
		}
	}
}
