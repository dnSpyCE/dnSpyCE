/*
    Copyright (C) 2014-2019 de4dot@gmail.com

    This file is part of dnSpy

    dnSpy is free software: you can redistribute it and/or modify
    it under the terms of the GNU General Public License as published by
    the Free Software Foundation, either version 3 of the License, or
    (at your option) any later version.

    dnSpy is distributed in the hope that it will be useful,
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
using System.Windows.Input;
using dnSpy.Contracts.Command;
using dnSpy.Contracts.Settings;

namespace dnSpy.Commands {
	/// <summary>
	/// Stores user overrides for command keyboard shortcuts. Overrides are applied when commands get
	/// registered, see <see cref="KeyShortcutCollection"/>.
	/// </summary>
	[Export]
	sealed class KeyShortcutSettingsService {
		static readonly Guid SETTINGS_GUID = new Guid("3F2A8C71-6B4D-4E19-9A7C-5D8E1B0F2A63");

		/// <summary>
		/// Set by MEF when the service is created. <see cref="KeyShortcutCollection"/> reads it.
		/// </summary>
		public static KeyShortcutSettingsService? Instance { get; private set; }

		readonly ISettingsService settingsService;
		readonly Dictionary<(Guid group, int id), KeyShortcut> overrides;

		[ImportingConstructor]
		KeyShortcutSettingsService(ISettingsService settingsService) {
			Instance = this;
			this.settingsService = settingsService;
			overrides = new Dictionary<(Guid, int), KeyShortcut>();
			Load();
		}

		void Load() {
			var section = settingsService.GetOrCreateSection(SETTINGS_GUID);
			foreach (var (key, value) in section.Attributes) {
				if (!TryParseKey(key, out var group, out int id))
					continue;
				if (!TryParseShortcut(value, out var shortcut))
					continue;
				overrides[(group, id)] = shortcut;
			}
		}

		public bool TryGetShortcut(CommandInfo commandInfo, out KeyShortcut shortcut) =>
			overrides.TryGetValue((commandInfo.Group, commandInfo.ID), out shortcut);

		public void SetShortcut(CommandInfo commandInfo, KeyShortcut shortcut) {
			overrides[(commandInfo.Group, commandInfo.ID)] = shortcut;
			settingsService.GetOrCreateSection(SETTINGS_GUID)
				.Attribute(ToKey(commandInfo), ToValue(shortcut));
		}

		public void ResetShortcut(CommandInfo commandInfo) {
			overrides.Remove((commandInfo.Group, commandInfo.ID));
			settingsService.GetOrCreateSection(SETTINGS_GUID).RemoveAttribute(ToKey(commandInfo));
		}

		static string ToKey(CommandInfo commandInfo) =>
			commandInfo.Group.ToString("N") + "_" + commandInfo.ID.ToString(CultureInfo.InvariantCulture);

		static bool TryParseKey(string key, out Guid group, out int id) {
			group = default;
			id = 0;
			int index = key.LastIndexOf('_');
			if (index <= 0)
				return false;
			if (!Guid.TryParseExact(key.Substring(0, index), "N", out group))
				return false;
			return int.TryParse(key.Substring(index + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out id);
		}

		static string ToValue(KeyShortcut shortcut) =>
			((int)shortcut.KeyInput1.Key).ToString(CultureInfo.InvariantCulture) + "," +
			((int)shortcut.KeyInput1.Modifiers).ToString(CultureInfo.InvariantCulture) + "," +
			((int)shortcut.KeyInput2.Key).ToString(CultureInfo.InvariantCulture) + "," +
			((int)shortcut.KeyInput2.Modifiers).ToString(CultureInfo.InvariantCulture);

		static bool TryParseShortcut(string value, out KeyShortcut shortcut) {
			shortcut = default;
			var parts = value.Split(',');
			if (parts.Length != 4)
				return false;
			if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int k1) ||
				!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m1) ||
				!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int k2) ||
				!int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m2))
				return false;
			shortcut = new KeyShortcut(
				new KeyInput((Key)k1, (ModifierKeys)m1),
				new KeyInput((Key)k2, (ModifierKeys)m2));
			return true;
		}
	}
}
