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
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using dnSpy.Contracts.App;
using dnSpy.Contracts.Extension;
using dnSpy.Contracts.Settings.Dialog;
using dnSpy.Contracts.Text;
using dnSpy.Extension;
using dnSpy.Properties;

namespace dnSpy.MainApp.Settings {
	[Export(typeof(IAppSettingsPageProvider))]
	sealed class AboutAppSettingsPageProvider : IAppSettingsPageProvider {
		readonly IAppWindow appWindow;
		readonly IMessageBoxService messageBoxService;
		readonly IExtensionService extensionService;
		readonly IUpdateService updateService;

		[ImportingConstructor]
		AboutAppSettingsPageProvider(IAppWindow appWindow, IMessageBoxService messageBoxService, IExtensionService extensionService, IUpdateService updateService) {
			this.appWindow = appWindow;
			this.messageBoxService = messageBoxService;
			this.extensionService = extensionService;
			this.updateService = updateService;
		}

		public IEnumerable<AppSettingsPage> Create() {
			yield return new AboutAppSettingsPage(appWindow, messageBoxService, extensionService, updateService);
		}
	}

	sealed class AboutAppSettingsPage : AppSettingsPage {
		static readonly Guid THE_GUID = new Guid("7F2C1B8A-6D4E-4F3B-9C2A-1E5D8B7A6C90");

		public override Guid Guid => THE_GUID;
		// Show it last, below all the other pages
		public override double Order => 100000;
		public override string Title => dnSpy_Resources.About_TabTitle;
		public override object? UIObject => uiObject ??= CreateUI();
		object? uiObject;

		readonly IAppWindow appWindow;
		readonly IMessageBoxService messageBoxService;
		readonly IExtensionService extensionService;
		readonly IUpdateService updateService;

		public AboutAppSettingsPage(IAppWindow appWindow, IMessageBoxService messageBoxService, IExtensionService extensionService, IUpdateService updateService) {
			this.appWindow = appWindow ?? throw new ArgumentNullException(nameof(appWindow));
			this.messageBoxService = messageBoxService ?? throw new ArgumentNullException(nameof(messageBoxService));
			this.extensionService = extensionService ?? throw new ArgumentNullException(nameof(extensionService));
			this.updateService = updateService ?? throw new ArgumentNullException(nameof(updateService));
		}

		static string GetFrameworkName() {
#if NETFRAMEWORK
			return ".NET Framework";
#elif NET
			return ".NET";
#else
#error Unknown target framework
#endif
		}

		object CreateUI() {
			var panel = new StackPanel {
				Margin = new Thickness(10, 8, 10, 8),
			};

			var titlePanel = new StackPanel {
				Orientation = Orientation.Vertical,
				VerticalAlignment = VerticalAlignment.Center,
				Margin = new Thickness(14, 0, 0, 0),
			};

			var name = new TextBlock {
				Text = Constants.DnSpy,
				FontSize = 26,
				FontWeight = FontWeights.SemiBold,
			};
			name.SetResourceReference(TextBlock.ForegroundProperty, "SystemColorsControlText");
			titlePanel.Children.Add(name);

			var version = new TextBlock {
				Text = $"{appWindow.AssemblyInformationalVersion} ({GetFrameworkName()})",
				Margin = new Thickness(0, 2, 0, 0),
			};
			version.SetResourceReference(TextBlock.ForegroundProperty, "SystemColorsGrayText");
			titlePanel.Children.Add(version);

			var header = new StackPanel {
				Orientation = Orientation.Horizontal,
			};
			header.Children.Add(CreateLogo());
			header.Children.Add(titlePanel);
			panel.Children.Add(header);

			var description = new TextBlock {
				Text = "dnSpyCE (dnSpy Community Edition) is a community-driven continuation of the dnSpy and dnSpyEx projects. " +
					"It's a .NET debugger and assembly editor that can be used to edit and debug assemblies even if no source code is available.",
				TextWrapping = TextWrapping.Wrap,
				Margin = new Thickness(0, 14, 0, 0),
				MaxWidth = 620,
			};
			description.SetResourceReference(TextBlock.ForegroundProperty, "SystemColorsControlText");
			panel.Children.Add(description);

			var madeWithLove = new TextBlock {
				Text = "Made with love from dnSpy and dnSpyEx.",
				TextWrapping = TextWrapping.Wrap,
				Margin = new Thickness(0, 8, 0, 0),
			};
			madeWithLove.SetResourceReference(TextBlock.ForegroundProperty, "SystemColorsGrayText");
			panel.Children.Add(madeWithLove);

			var linksPanel = new StackPanel {
				Margin = new Thickness(0, 14, 0, 0),
			};
			linksPanel.Children.Add(CreateLink("Project Homepage", AboutHelpers.BASE_URL));
			linksPanel.Children.Add(CreateLink("Report an Issue", AboutHelpers.BASE_URL + "issues"));
			linksPanel.Children.Add(CreateLink("Latest Release", AboutHelpers.BASE_URL + "releases"));
			linksPanel.Children.Add(CreateLink("Source Code", AboutHelpers.BASE_URL));
			panel.Children.Add(linksPanel);

			var basedOn = new TextBlock {
				TextWrapping = TextWrapping.Wrap,
				Margin = new Thickness(0, 14, 0, 0),
			};
			basedOn.SetResourceReference(TextBlock.ForegroundProperty, "SystemColorsGrayText");
			basedOn.Inlines.Add(new Run("Based on "));
			basedOn.Inlines.Add(CreateHyperlink("dnSpy", "https://github.com/dnSpy/dnSpy"));
			basedOn.Inlines.Add(new Run(" and "));
			basedOn.Inlines.Add(CreateHyperlink("dnSpyEx", "https://github.com/dnSpyEx/dnSpy"));
			basedOn.Inlines.Add(new Run("."));
			panel.Children.Add(basedOn);

			AddAttribution(panel, "dnSpy", "Copyright (C) 2014-2020 de4dot@gmail.com");
			AddAttribution(panel, "dnSpyEx modifications", "Copyright (C) elektrokilldev@protonmail.com");
			AddAttribution(panel, "dnSpyCE modifications", "Copyright (C) 2026 Anym0r2@iCloud.com");

			var licensedUnder = new TextBlock {
				TextWrapping = TextWrapping.Wrap,
				Margin = new Thickness(0, 14, 0, 0),
			};
			licensedUnder.SetResourceReference(TextBlock.ForegroundProperty, "SystemColorsGrayText");
			licensedUnder.Inlines.Add(new Run("Licensed under "));
			licensedUnder.Inlines.Add(CreateHyperlink("GPLv3", "https://www.gnu.org/licenses/gpl-3.0.html"));
			licensedUnder.Inlines.Add(new Run("."));
			panel.Children.Add(licensedUnder);

			// Content that used to be shown by the Help -> About screen
			var updateButton = new Button {
				Content = dnSpy_Resources.AboutScreen_CheckForUpdates,
				HorizontalAlignment = HorizontalAlignment.Left,
				Margin = new Thickness(0, 16, 0, 0),
			};
			updateButton.SetResourceReference(FrameworkElement.StyleProperty, "TextEditorButton");
			updateButton.Click += OnUpdateButtonClick;
			panel.Children.Add(updateButton);

			var loadedFilesPanel = new StackPanel();
			foreach (var info in GetInfos()) {
				AddInfoLine(loadedFilesPanel, info.NameAndVersion, true);
				AddInfoLine(loadedFilesPanel, info.Copyright, false);
				AddInfoLine(loadedFilesPanel, info.ShortDescription, false);
			}
			panel.Children.Add(new Expander {
				Header = dnSpy_Resources.AboutScreen_LoadedFiles.TrimEnd(':', ' '),
				IsExpanded = false,
				Margin = new Thickness(0, 12, 0, 0),
				Content = loadedFilesPanel,
			});

			panel.Children.Add(new Expander {
				Header = dnSpy_Resources.AboutSettings_Contributors,
				IsExpanded = false,
				Margin = new Thickness(0, 8, 0, 0),
				Content = CreateCreditsUI(),
			});

			return new ScrollViewer {
				VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
				HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
				Content = panel,
			};
		}

		Hyperlink CreateHyperlink(string text, string url) {
			var link = new Hyperlink(new Run(text)) {
				NavigateUri = new Uri(url),
			};
			link.RequestNavigate += (s, e) => {
				e.Handled = true;
				AboutHelpers.OpenWebPage(e.Uri.AbsoluteUri, messageBoxService);
			};
			return link;
		}

		static void AddAttribution(Panel panel, string title, string copyright) {
			var titleBlock = new TextBlock {
				Text = title,
				FontWeight = FontWeights.SemiBold,
				Margin = new Thickness(0, 12, 0, 0),
			};
			titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "SystemColorsControlText");
			panel.Children.Add(titleBlock);

			var copyrightBlock = new TextBlock {
				Text = copyright,
				TextWrapping = TextWrapping.Wrap,
				Margin = new Thickness(0, 2, 0, 0),
			};
			copyrightBlock.SetResourceReference(TextBlock.ForegroundProperty, "SystemColorsGrayText");
			panel.Children.Add(copyrightBlock);
		}

		TextBlock CreateLink(string text, string url) {
			var link = new Hyperlink(new Run(text)) {
				NavigateUri = new Uri(url),
			};
			link.RequestNavigate += (s, e) => {
				e.Handled = true;
				AboutHelpers.OpenWebPage(e.Uri.AbsoluteUri, messageBoxService);
			};
			var textBlock = new TextBlock {
				Margin = new Thickness(0, 2, 0, 0),
			};
			textBlock.Inlines.Add(link);
			return textBlock;
		}

		UIElement CreateCreditsUI() {
			var panel = new StackPanel();
			var items = new List<string>();
			string? sectionTitle = null;

			void FlushSection() {
				if (!string2.IsNullOrEmpty(sectionTitle)) {
					var header = new TextBlock {
						Text = sectionTitle,
						FontWeight = FontWeights.SemiBold,
						Margin = new Thickness(0, 10, 0, 0),
						TextWrapping = TextWrapping.Wrap,
					};
					header.SetResourceReference(TextBlock.ForegroundProperty, "SystemColorsControlText");
					panel.Children.Add(header);
				}
				if (items.Count > 0) {
					var body = new TextBlock {
						Text = string.Join(", ", items),
						TextWrapping = TextWrapping.Wrap,
						Margin = new Thickness(16, 2, 0, 0),
					};
					body.SetResourceReference(TextBlock.ForegroundProperty, "SystemColorsGrayText");
					panel.Children.Add(body);
					items.Clear();
				}
			}

			foreach (var rawLine in GetCredits().Split(new[] { "\r\n", "\n" }, StringSplitOptions.None)) {
				var line = rawLine.Trim();
				if (line.Length == 0)
					continue;
				if (line.EndsWith(":", StringComparison.Ordinal)) {
					FlushSection();
					sectionTitle = line;
				}
				else
					items.Add(line);
			}
			FlushSection();

			return panel;
		}

		static void AddInfoLine(Panel panel, string text, bool isHeader) {
			if (string2.IsNullOrEmpty(text))
				return;
			var textBlock = new TextBlock {
				Text = text,
				Margin = new Thickness(16, isHeader ? 6 : 0, 0, 0),
				TextWrapping = TextWrapping.Wrap,
				FontWeight = isHeader ? FontWeights.SemiBold : FontWeights.Normal,
			};
			textBlock.SetResourceReference(TextBlock.ForegroundProperty, isHeader ? "SystemColorsControlText" : "SystemColorsGrayText");
			panel.Children.Add(textBlock);
		}

		static Image CreateLogo() => new Image {
			Source = new BitmapImage(new Uri("pack://application:,,,/dnSpy;component/images/about-logo.png", UriKind.Absolute)),
			Width = 72,
			Height = 72,
			Stretch = Stretch.Uniform,
			VerticalAlignment = VerticalAlignment.Center,
		};

		string GetCredits() {
			using (var stream = typeof(AboutAppSettingsPage).Assembly.GetManifestResourceStream("dnSpy.LicenseInfo.CREDITS.txt")) {
				if (stream is null)
					return string.Empty;
				using (var streamReader = new StreamReader(stream, Encoding.UTF8))
					return streamReader.ReadToEnd();
			}
		}

		async void OnUpdateButtonClick(object sender, RoutedEventArgs e) {
			e.Handled = true;
			var button = (Button)sender;

			button.IsEnabled = false;
			button.Content = dnSpy_Resources.AboutScreen_CheckingForUpdates;

			var updateResult = await updateService.CheckForUpdatesAsync();
			if (!updateResult.Success)
				messageBoxService.Show(dnSpy_Resources.AboutScreen_FailedToRetrieveUpdateInfo);
			else if (!updateResult.UpdateAvailable)
				messageBoxService.Show(dnSpy_Resources.AboutScreen_RunningLatestVersion);
			else {
				var result = messageBoxService.Show(string.Format(dnSpy_Resources.AboutScreen_NewUpdateAvailable, updateResult.VersionInfo.Version), MsgBoxButton.Yes | MsgBoxButton.No);
				if (result == MsgBoxButton.Yes)
					AboutHelpers.OpenWebPage(updateResult.VersionInfo.DownloadUrl, messageBoxService);
			}

			button.Content = dnSpy_Resources.AboutScreen_CheckForUpdates;
			button.IsEnabled = true;
		}

		sealed class Info {
			public readonly Assembly Assembly;
			public readonly ExtensionInfo ExtensionInfo;

			string VersionString {
				get {
					try {
						var info = FileVersionInfo.GetVersionInfo(Assembly.Location);
						var fileVer = info.FileVersion;
						if (!string2.IsNullOrEmpty(fileVer))
							return fileVer;
					}
					catch {
					}
					return Assembly.GetName().Version!.ToString();
				}
			}

			public string Name {
				get {
					var s = Path.GetFileNameWithoutExtension(Assembly.Location);
					const string EXTENSION = ".x";
					if (s.EndsWith(EXTENSION, StringComparison.OrdinalIgnoreCase))
						s = s.Substring(0, s.Length - EXTENSION.Length);
					return s;
				}
			}

			public string NameAndVersion {
				get {
					var name = Name;
					var verStr = VersionString;
					if (string2.IsNullOrEmpty(verStr))
						return name;
					return $"{name} ({verStr})";
				}
			}

			public string Copyright {
				get {
					var c = ExtensionInfo.Copyright;
					if (!string2.IsNullOrEmpty(c))
						return c;
					var attr = Assembly.GetCustomAttributes(typeof(AssemblyCopyrightAttribute), false);
					if (attr.Length == 0)
						return string.Empty;
					return ((AssemblyCopyrightAttribute)attr[0]).Copyright;
				}
			}

			public string ShortDescription {
				get {
					var s = ExtensionInfo.ShortDescription;
					if (!string2.IsNullOrEmpty(s))
						return s;
					var attr = Assembly.GetCustomAttributes(typeof(AssemblyDescriptionAttribute), false);
					if (attr.Length == 0)
						return string.Empty;
					return ((AssemblyDescriptionAttribute)attr[0]).Description;
				}
			}

			public Info(Assembly asm, ExtensionInfo info) {
				Assembly = asm;
				ExtensionInfo = info;
			}
		}

		List<Info> GetInfos() {
			var infos = new List<Info> {
				new Info(typeof(AboutAppSettingsPage).Assembly, new ExtensionInfo())
			};

			var toExtension = new Dictionary<Assembly, IExtension>();
			foreach (var extension in extensionService.Extensions)
				toExtension[extension.GetType().Assembly] = extension;

			// Same (random) order as the Help -> About screen
			var random = new Random();
			foreach (var x in extensionService.LoadedExtensions.OrderBy(a => random.Next())) {
				ExtensionInfo extensionInfo;
				if (toExtension.TryGetValue(x.Assembly, out var extension))
					extensionInfo = extension.ExtensionInfo;
				else
					extensionInfo = new ExtensionInfo();

				infos.Add(new Info(x.Assembly, extensionInfo));
			}

			return infos;
		}

		public override void OnApply() {
		}
	}
}
