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
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using dnSpy.Contracts.Decompiler;
using dnSpy.Contracts.Settings.Dialog;

namespace dnSpy.Decompiler.ILSpy11.Settings {
	sealed class ILSpy11DecompilerSettingsPage : AppSettingsPage, IAppSettingsPage2 {
		public override Guid ParentGuid => new Guid(AppSettingsConstants.GUID_DECOMPILER);
		public override Guid Guid => new Guid("3B7E5C21-8D4A-4F19-A6E2-9C1D7B5E0A82");
		public override double Order => AppSettingsConstants.ORDER_DECOMPILER_SETTINGS_ILSPY_CSHARP + 1;
		public override string Title => "C#（ILSpy 11）";

		readonly List<(IDecompilerOption Option, CheckBox Box)> checkBoxes = new List<(IDecompilerOption, CheckBox)>();
		object? uiObject;

		public override object? UIObject => uiObject ??= CreateUIObject();

		object CreateUIObject() {
			var panel = new StackPanel { Margin = new Thickness(10) };
			panel.Children.Add(new TextBlock {
				Text = "C#（ILSpy 11）反编译选项",
				FontWeight = FontWeights.Bold,
				Margin = new Thickness(0, 0, 0, 4),
			});
			panel.Children.Add(new TextBlock {
				Text = IsolatedIlSpy11.Instance.IsAvailable ?
					"ILSpy 11.2 反编译引擎（隔离加载）" :
					"ILSpy 11.2 引擎不可用，以下选项不会生效",
				Opacity = 0.7,
				TextWrapping = TextWrapping.Wrap,
				Margin = new Thickness(0, 0, 0, 8),
			});

			foreach (var option in DecompilerSettings11.Instance.Options) {
				var checkBox = new CheckBox {
					Content = option.Description ?? option.Name,
					IsChecked = option.Value as bool? ?? false,
					Margin = new Thickness(0, 2, 0, 2),
				};
				checkBoxes.Add((option, checkBox));
				panel.Children.Add(checkBox);
			}

			return new ScrollViewer {
				Content = panel,
				VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
				HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
			};
		}

		public override void OnApply() { }

		public void OnApply(IAppRefreshSettings appRefreshSettings) {
			bool changed = false;
			foreach (var (option, checkBox) in checkBoxes) {
				bool value = checkBox.IsChecked == true;
				if (option.Value is not bool oldValue || oldValue != value) {
					option.Value = value;
					changed = true;
				}
			}
			if (changed)
				appRefreshSettings.Add(AppSettingsConstants.REFRESH_LANGUAGE_SHOWMEMBER);
		}

		public override string[]? GetSearchStrings() =>
			DecompilerSettings11.Instance.Options.Select(a => a.Description ?? a.Name).ToArray()!;
	}
}
