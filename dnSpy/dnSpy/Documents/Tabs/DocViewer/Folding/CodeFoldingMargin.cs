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
using System.ComponentModel.Composition;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using dnSpy.Contracts.MVVM;
using dnSpy.Contracts.Text;
using dnSpy.Contracts.Text.Editor;
using dnSpy.Contracts.Text.Editor.OptionsExtensionMethods;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Formatting;
using Microsoft.VisualStudio.Utilities;

namespace dnSpy.Documents.Tabs.DocViewer.Folding {
	[Export(typeof(IWpfTextViewMarginProvider))]
	[MarginContainer(PredefinedMarginNames.Left)]
	[Name(CodeFoldingMargin.MarginName)]
	[ContentType(ContentTypes.Any)]
	[TextViewRole(PredefinedDsTextViewRoles.DocumentViewer)]
	[Order(After = PredefinedMarginNames.LeftSelection)]
	sealed class CodeFoldingMarginProvider : IWpfTextViewMarginProvider {
		public IWpfTextViewMargin? CreateMargin(IWpfTextViewHost wpfTextViewHost, IWpfTextViewMargin marginContainer) =>
			new CodeFoldingMargin(wpfTextViewHost);
	}

	/// <summary>
	/// Folding margin. It's positioned exactly like the glyph margin (the breakpoint margin):
	/// the glyphs are WPF elements placed in a canvas that is moved by -ViewportTop, and each
	/// glyph is anchored to <see cref="ITextViewLine.TextTop"/> of the line it belongs to.
	/// </summary>
	sealed class CodeFoldingMargin : Canvas, IWpfTextViewMargin {
		internal const string MarginName = "dnSpy-CodeFoldingMargin";
		const double MARGIN_WIDTH = 14;
		const double GLYPH_SIZE = 11;

		public bool Enabled => textView.Options.IsCodeFoldingEnabled();
		public double MarginSize => ActualWidth;
		public FrameworkElement VisualElement => this;

		readonly IWpfTextView textView;
		readonly CodeFoldingManager manager;
		readonly Canvas glyphCanvas;

		public CodeFoldingMargin(IWpfTextViewHost wpfTextViewHost) {
			if (wpfTextViewHost is null)
				throw new ArgumentNullException(nameof(wpfTextViewHost));
			textView = wpfTextViewHost.TextView;
			manager = CodeFoldingManager.GetOrCreate(textView);
			Width = MARGIN_WIDTH;
			ClipToBounds = true;
			Background = Brushes.Transparent;
			glyphCanvas = new Canvas { Background = Brushes.Transparent };
			Children.Add(glyphCanvas);
			SetTop(glyphCanvas, -textView.ViewportTop);
			textView.LayoutChanged += TextView_LayoutChanged;
			textView.Options.OptionChanged += Options_OptionChanged;
			textView.ZoomLevelChanged += TextView_ZoomLevelChanged;
			textView.Closed += TextView_Closed;
			UpdateVisibility();
			UpdateGlyphs();
		}

		void UpdateVisibility() => Visibility = Enabled ? Visibility.Visible : Visibility.Collapsed;

		void TextView_ZoomLevelChanged(object? sender, ZoomLevelChangedEventArgs e) =>
			LayoutTransform = e.ZoomTransform;

		void TextView_LayoutChanged(object? sender, TextViewLayoutChangedEventArgs e) {
			if (e.OldViewState.ViewportTop != e.NewViewState.ViewportTop)
				SetTop(glyphCanvas, -textView.ViewportTop);
			UpdateGlyphs();
		}

		void Options_OptionChanged(object? sender, EditorOptionChangedEventArgs e) {
			if (e.OptionId != DefaultDsTextViewOptions.EnableCodeFoldingName)
				return;
			manager.OnEnabledChanged();
			UpdateVisibility();
			UpdateGlyphs();
		}

		void UpdateGlyphs() {
			glyphCanvas.Children.Clear();
			if (!Enabled || textView.IsClosed)
				return;
			var lines = textView.TextViewLines;
			if (lines is null)
				return;
			foreach (var line in lines) {
				// Same check as the glyph margin: collapsed lines don't show anything
				if (line.Height <= 0)
					continue;
				if (!line.IsFirstTextViewLineForSnapshotLine)
					continue;
				var region = manager.GetRegionStartingAtLine(line.Start.Position);
				if (region is null)
					continue;
				if (manager.IsPositionHidden(line.Start.Position))
					continue;
				var glyph = new FoldGlyph(manager.IsCollapsed(region)) {
					Tag = region,
					Height = line.TextHeight,
				};
				glyph.MouseLeftButtonDown += FoldGlyph_MouseLeftButtonDown;
				SetLeft(glyph, 0);
				// Same vertical anchor as the glyph margin uses for breakpoints
				SetTop(glyph, line.TextTop);
				glyphCanvas.Children.Add(glyph);
			}
		}

		void FoldGlyph_MouseLeftButtonDown(object? sender, MouseButtonEventArgs e) {
			if (e.ChangedButton != MouseButton.Left)
				return;
			if (sender is not FoldGlyph glyph || glyph.Tag is not FoldRegion region)
				return;
			manager.Toggle(region);
			UpdateGlyphs();
			e.Handled = true;
		}

		public ITextViewMargin? GetTextViewMargin(string marginName) =>
			StringComparer.OrdinalIgnoreCase.Equals(marginName, MarginName) ? this : null;

		void TextView_Closed(object? sender, EventArgs e) {
			textView.LayoutChanged -= TextView_LayoutChanged;
			textView.Options.OptionChanged -= Options_OptionChanged;
			textView.ZoomLevelChanged -= TextView_ZoomLevelChanged;
			textView.Closed -= TextView_Closed;
			glyphCanvas.Children.Clear();
		}

		public void Dispose() => TextView_Closed(null, EventArgs.Empty);

		/// <summary>
		/// Small +/- box. It's a normal WPF control (a border plus a text glyph) instead of
		/// hand-drawn lines, so the sign is always rendered, even on fractional line positions.
		/// The element fills the whole text line height and the box is centered inside it.
		/// </summary>
		sealed class FoldGlyph : Grid {
			public FoldGlyph(bool collapsed) {
				Width = MARGIN_WIDTH;
				Background = Brushes.Transparent;
				Cursor = Cursors.Hand;
				SnapsToDevicePixels = true;
				UseLayoutRounding = true;
				var box = new Border {
					Width = GLYPH_SIZE,
					Height = GLYPH_SIZE,
					BorderBrush = Brushes.Gray,
					BorderThickness = new Thickness(1),
					Background = Brushes.Transparent,
					HorizontalAlignment = HorizontalAlignment.Center,
					VerticalAlignment = VerticalAlignment.Center,
					SnapsToDevicePixels = true,
					Child = new TextBlock {
						Text = collapsed ? "+" : "\u2212",
						FontSize = 9,
						FontWeight = FontWeights.Normal,
						Foreground = Brushes.Gray,
						HorizontalAlignment = HorizontalAlignment.Center,
						VerticalAlignment = VerticalAlignment.Center,
						TextAlignment = TextAlignment.Center,
						SnapsToDevicePixels = true,
					},
				};
				Children.Add(box);
			}
		}
	}

	[Export(typeof(IWpfTextViewCreationListener))]
	[ContentType(ContentTypes.Any)]
	[TextViewRole(PredefinedDsTextViewRoles.DocumentViewer)]
	sealed class CodeFoldingTextViewCreationListener : IWpfTextViewCreationListener {
		public void TextViewCreated(IWpfTextView textView) {
			var manager = CodeFoldingManager.GetOrCreate(textView);
			textView.VisualElement.InputBindings.Add(new KeyBinding(new RelayCommand(a => manager.ToggleAtCaret()), new KeyGesture(Key.M, ModifierKeys.Control)));
			textView.VisualElement.InputBindings.Add(new KeyBinding(new RelayCommand(a => manager.CollapseAll()), new KeyGesture(Key.M, ModifierKeys.Control | ModifierKeys.Shift)));
			textView.VisualElement.InputBindings.Add(new KeyBinding(new RelayCommand(a => manager.ExpandAll()), new KeyGesture(Key.M, ModifierKeys.Control | ModifierKeys.Alt)));
		}
	}
}
