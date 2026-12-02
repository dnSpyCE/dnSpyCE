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
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using dnSpy.Contracts.Command;
using dnSpy.Contracts.Settings.Dialog;

namespace dnSpy.Commands {
	[Export(typeof(IAppSettingsPageProvider))]
	sealed class KeyboardShortcutsSettingsPageProvider : IAppSettingsPageProvider {
		public IEnumerable<AppSettingsPage> Create() {
			yield return new KeyboardShortcutsSettingsPage();
		}
	}

	/// <summary>
	/// Minimal configurable-shortcuts page. It covers a small set of standard commands; the override
	/// layer (<see cref="KeyShortcutSettingsService"/>) can be extended to any command exposed by an
	/// <see cref="ICommandInfoProvider"/>.
	/// </summary>
	sealed class KeyboardShortcutsSettingsPage : AppSettingsPage, IAppSettingsPage2 {
		static readonly ShortcutEntry[] entries = new ShortcutEntry[] {
			new ShortcutEntry("撤销", StandardIds.Undo.ToCommandInfo(), new KeyShortcut(KeyInput.Control(Key.Z), KeyInput.Default)),
			new ShortcutEntry("重做", StandardIds.Redo.ToCommandInfo(), new KeyShortcut(KeyInput.Control(Key.Y), KeyInput.Default)),
			new ShortcutEntry("剪切", StandardIds.Cut.ToCommandInfo(), new KeyShortcut(KeyInput.Control(Key.X), KeyInput.Default)),
			new ShortcutEntry("复制", StandardIds.Copy.ToCommandInfo(), new KeyShortcut(KeyInput.Control(Key.C), KeyInput.Default)),
			new ShortcutEntry("粘贴", StandardIds.Paste.ToCommandInfo(), new KeyShortcut(KeyInput.Control(Key.V), KeyInput.Default)),
			new ShortcutEntry("查找", StandardIds.Find.ToCommandInfo(), new KeyShortcut(KeyInput.Control(Key.F), KeyInput.Default)),
		};

		public override Guid ParentGuid => new Guid(AppSettingsConstants.GUID_ENVIRONMENT);
		public override Guid Guid => new Guid("A1C7F3E2-5B94-4D6A-8E31-7F2B9C4A5D08");
		public override double Order => AppSettingsConstants.ORDER_ENVIRONMENT + 500;
		public override string Title => "键盘快捷键";

		public override object? UIObject {
			get {
				var panel = new StackPanel { Margin = new Thickness(10) };
				panel.Children.Add(new TextBlock {
					Text = "点击输入框后按下新的组合键即可修改。修改在重新打开文档后生效；点“重置”恢复默认。",
					Margin = new Thickness(0, 0, 0, 10),
					TextWrapping = TextWrapping.Wrap,
				});
				foreach (var entry in entries)
					panel.Children.Add(CreateRow(entry));
				return new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
			}
		}

		static UIElement CreateRow(ShortcutEntry entry) {
			var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 3) };
			row.Children.Add(new TextBlock {
				Text = entry.Name,
				Width = 140,
				VerticalAlignment = VerticalAlignment.Center,
			});
			var box = new TextBox {
				Width = 180,
				IsReadOnly = true,
				Text = Format(GetCurrentShortcut(entry)),
			};
			box.PreviewKeyDown += (s, e) => {
				e.Handled = true;
				var key = e.Key == Key.System ? e.SystemKey : e.Key;
				if (IsModifierKey(key) || key == Key.None)
					return;
				var shortcut = new KeyShortcut(new KeyInput(key, Keyboard.Modifiers), KeyInput.Default);
				KeyShortcutSettingsService.Instance?.SetShortcut(entry.Command, shortcut);
				box.Text = Format(shortcut);
			};
			var reset = new Button {
				Content = "重置",
				Margin = new Thickness(8, 0, 0, 0),
			};
			reset.Click += (s, e) => {
				KeyShortcutSettingsService.Instance?.ResetShortcut(entry.Command);
				box.Text = Format(entry.DefaultKeyShortcut);
			};
			row.Children.Add(box);
			row.Children.Add(reset);
			return row;
		}

		static KeyShortcut GetCurrentShortcut(ShortcutEntry entry) {
			var settings = KeyShortcutSettingsService.Instance;
			if (settings is not null && settings.TryGetShortcut(entry.Command, out var shortcut))
				return shortcut;
			return entry.DefaultKeyShortcut;
		}

		static string Format(KeyShortcut shortcut) =>
			shortcut.HasTwoKeyInputs ? shortcut.KeyInput1 + ", " + shortcut.KeyInput2 : shortcut.KeyInput1.ToString();

		static bool IsModifierKey(Key key) {
			switch (key) {
			case Key.LeftCtrl:
			case Key.RightCtrl:
			case Key.LeftShift:
			case Key.RightShift:
			case Key.LeftAlt:
			case Key.RightAlt:
			case Key.LWin:
			case Key.RWin:
			case Key.System:
				return true;
			default:
				return false;
			}
		}

		public override void OnApply() {
		}

		public void OnApply(IAppRefreshSettings appRefreshSettings) {
		}
	}

	sealed class ShortcutEntry {
		public string Name { get; }
		public CommandInfo Command { get; }
		public KeyShortcut DefaultKeyShortcut { get; }

		public ShortcutEntry(string name, CommandInfo command, KeyShortcut defaultKeyShortcut) {
			Name = name;
			Command = command;
			DefaultKeyShortcut = defaultKeyShortcut;
		}
	}
}
