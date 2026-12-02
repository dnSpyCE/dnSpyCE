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
using dnSpy.Contracts.Text.Editor.OptionsExtensionMethods;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Formatting;

namespace dnSpy.Documents.Tabs.DocViewer.Folding {
	/// <summary>
	/// A foldable block. Only complete lines between the opening and the closing brace are hidden.
	/// </summary>
	sealed class FoldRegion {
		public int OpenBracePosition { get; }
		public int CloseBracePosition { get; }
		public int OpenLineNumber { get; }
		public int CloseLineNumber { get; }
		/// <summary>Start position of the line containing the opening brace</summary>
		public int OpenLineStart { get; }
		/// <summary>Span of the hidden lines (doesn't include the opening and closing braces' lines)</summary>
		public SnapshotSpan HiddenSpan { get; }

		public FoldRegion(int openBracePosition, int closeBracePosition, int openLineNumber, int closeLineNumber, int openLineStart, SnapshotSpan hiddenSpan) {
			OpenBracePosition = openBracePosition;
			CloseBracePosition = closeBracePosition;
			OpenLineNumber = openLineNumber;
			CloseLineNumber = closeLineNumber;
			OpenLineStart = openLineStart;
			HiddenSpan = hiddenSpan;
		}
	}

	/// <summary>
	/// Code block folding state for a document viewer text view
	/// </summary>
	sealed class CodeFoldingManager {
		internal static CodeFoldingManager GetOrCreate(IWpfTextView textView) {
			if (textView is null)
				throw new ArgumentNullException(nameof(textView));
			return (CodeFoldingManager)textView.Properties.GetOrCreateSingletonProperty(typeof(CodeFoldingManager), () => new CodeFoldingManager(textView));
		}

		readonly IWpfTextView textView;
		ITextSnapshot? regionsSnapshot;
		List<FoldRegion> regions = new List<FoldRegion>();
		Dictionary<int, FoldRegion> regionByOpenLineStart = new Dictionary<int, FoldRegion>();
		readonly HashSet<int> collapsedOpenBracePositions = new HashSet<int>();
		readonly List<FoldRegion> collapsedRegions = new List<FoldRegion>();

		CodeFoldingManager(IWpfTextView textView) {
			this.textView = textView ?? throw new ArgumentNullException(nameof(textView));
			textView.TextBuffer.Changed += TextBuffer_Changed;
			textView.Closed += TextView_Closed;
		}

		public bool IsEnabled => textView.Options.IsCodeFoldingEnabled();

		/// <summary>
		/// Gets the region whose opening line starts at <paramref name="lineStartPosition"/>,
		/// or null if there's no foldable block starting on that line
		/// </summary>
		public FoldRegion? GetRegionStartingAtLine(int lineStartPosition) {
			EnsureRegions();
			regionByOpenLineStart.TryGetValue(lineStartPosition, out var region);
			return region;
		}

		public bool IsCollapsed(FoldRegion? region) =>
			region is not null && collapsedOpenBracePositions.Contains(region.OpenBracePosition);

		public bool IsPositionHidden(int position) {
			EnsureRegions();
			foreach (var region in collapsedRegions) {
				if (region.HiddenSpan.Contains(position))
					return true;
			}
			return false;
		}

		public FoldRegion? GetInnermostRegion(int position) {
			EnsureRegions();
			FoldRegion? best = null;
			foreach (var region in regions) {
				if (position < region.OpenBracePosition || position > region.CloseBracePosition)
					continue;
				if (best is null || region.CloseBracePosition - region.OpenBracePosition < best.CloseBracePosition - best.OpenBracePosition)
					best = region;
			}
			return best;
		}

		public void ToggleAtCaret() {
			if (!IsEnabled)
				return;
			var region = GetInnermostRegion(textView.Caret.Position.BufferPosition.Position);
			if (region is not null)
				Toggle(region);
		}

		public void Toggle(FoldRegion region) {
			if (!IsEnabled || region is null)
				return;
			if (collapsedOpenBracePositions.Remove(region.OpenBracePosition)) {
				RebuildCollapsedRegionList();
				Refresh();
				return;
			}

			collapsedOpenBracePositions.Add(region.OpenBracePosition);
			RebuildCollapsedRegionList();

			// Make sure the caret doesn't stay in a hidden line
			var caret = textView.Caret.Position.BufferPosition;
			if (region.HiddenSpan.Contains(caret.Position))
				textView.Caret.MoveTo(new SnapshotPoint(region.HiddenSpan.Snapshot, region.OpenLineStart));

			Refresh();
		}

		public void CollapseAll() {
			if (!IsEnabled)
				return;
			EnsureRegions();
			bool changed = false;
			foreach (var region in regions) {
				if (collapsedOpenBracePositions.Add(region.OpenBracePosition))
					changed = true;
			}
			if (!changed)
				return;
			RebuildCollapsedRegionList();
			MoveCaretOutOfCollapsedRegion();
			Refresh();
		}

		void MoveCaretOutOfCollapsedRegion() {
			var caret = textView.Caret.Position.BufferPosition;
			foreach (var region in collapsedRegions) {
				if (region.HiddenSpan.Contains(caret)) {
					textView.Caret.MoveTo(new SnapshotPoint(textView.TextSnapshot, region.OpenLineStart));
					return;
				}
			}
		}

		public void ExpandAll() {
			if (collapsedOpenBracePositions.Count == 0)
				return;
			collapsedOpenBracePositions.Clear();
			RebuildCollapsedRegionList();
			Refresh();
		}

		/// <summary>
		/// Called when the enable-code-folding option changes
		/// </summary>
		public void OnEnabledChanged() {
			if (!IsEnabled) {
				collapsedOpenBracePositions.Clear();
				RebuildCollapsedRegionList();
			}
			Refresh();
		}

		void EnsureRegions() {
			var snapshot = textView.TextSnapshot;
			if (regionsSnapshot == snapshot)
				return;
			regionsSnapshot = snapshot;
			regions = ParseRegions(snapshot);
			regionByOpenLineStart.Clear();
			foreach (var region in regions) {
				// Only one marker per line, use the first (outer) block
				if (!regionByOpenLineStart.ContainsKey(region.OpenLineStart))
					regionByOpenLineStart.Add(region.OpenLineStart, region);
			}
			collapsedOpenBracePositions.RemoveWhere(pos => !regionByOpenLineStart.Values.Any(r => r.OpenBracePosition == pos));
			RebuildCollapsedRegionList();
		}

		void RebuildCollapsedRegionList() {
			collapsedRegions.Clear();
			if (collapsedOpenBracePositions.Count == 0)
				return;
			foreach (var region in regions) {
				if (collapsedOpenBracePositions.Contains(region.OpenBracePosition))
					collapsedRegions.Add(region);
			}
		}

		void Refresh() {
			if (textView.IsClosed)
				return;
			// Never force a layout from inside a layout pass. Defer to the dispatcher so the
			// editor isn't re-entered while it's still displaying lines.
			textView.VisualElement.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, (System.Action)(() => {
				if (textView.IsClosed)
					return;
				try {
					textView.QueueSpaceReservationStackRefresh();
					var lines = textView.TextViewLines;
					if (lines is null || lines.Count == 0)
						return;
					var line = lines.FirstVisibleLine;
					textView.DisplayTextLineContainingBufferPosition(line.Start, line.Top - textView.ViewportTop, ViewRelativePosition.Top);
				}
				catch (System.InvalidOperationException) {
				}
				catch (System.ArgumentException) {
				}
			}));
		}

		void TextBuffer_Changed(object? sender, TextContentChangedEventArgs e) {
			// The text is read-only and gets replaced after decompilation, so the old fold state is invalid
			collapsedOpenBracePositions.Clear();
			collapsedRegions.Clear();
			regionsSnapshot = null;
		}

		void TextView_Closed(object? sender, EventArgs e) {
			textView.TextBuffer.Changed -= TextBuffer_Changed;
			textView.Closed -= TextView_Closed;
		}

		static List<FoldRegion> ParseRegions(ITextSnapshot snapshot) {
			var result = new List<FoldRegion>();
			var text = snapshot.GetText();
			var openBraces = new Stack<int>();
			int i = 0;
			while (i < text.Length) {
				char c = text[i];
				char next = i + 1 < text.Length ? text[i + 1] : '\0';

				// Line comment
				if (c == '/' && next == '/') {
					i += 2;
					while (i < text.Length && text[i] != '\n')
						i++;
					continue;
				}
				// Block comment
				if (c == '/' && next == '*') {
					i += 2;
					while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/'))
						i++;
					i = Math.Min(text.Length, i + 2);
					continue;
				}
				// Verbatim string, @"..."
				if (c == '@' && next == '"') {
					i += 2;
					while (i < text.Length) {
						if (text[i] == '"') {
							if (i + 1 < text.Length && text[i + 1] == '"') {
								i += 2;
								continue;
							}
							i++;
							break;
						}
						i++;
					}
					continue;
				}
				// String, "..."
				if (c == '"') {
					i++;
					while (i < text.Length) {
						if (text[i] == '\\') {
							i += 2;
							continue;
						}
						if (text[i] == '"') {
							i++;
							break;
						}
						i++;
					}
					continue;
				}
				// Char, '...'
				if (c == '\'') {
					i++;
					while (i < text.Length) {
						if (text[i] == '\\') {
							i += 2;
							continue;
						}
						if (text[i] == '\'') {
							i++;
							break;
						}
						i++;
					}
					continue;
				}

				if (c == '{')
					openBraces.Push(i);
				else if (c == '}' && openBraces.Count > 0) {
					int openPos = openBraces.Pop();
					AddRegion(result, snapshot, openPos, i);
				}
				i++;
			}
			return result;
		}

		static void AddRegion(List<FoldRegion> regions, ITextSnapshot snapshot, int openBracePosition, int closeBracePosition) {
			var openLine = snapshot.GetLineFromPosition(openBracePosition);
			var closeLine = snapshot.GetLineFromPosition(closeBracePosition);
			// Need at least one complete line between the two brace lines
			if (closeLine.LineNumber - openLine.LineNumber < 2)
				return;
			var firstHiddenLine = snapshot.GetLineFromLineNumber(openLine.LineNumber + 1);
			var lastHiddenLine = snapshot.GetLineFromLineNumber(closeLine.LineNumber - 1);
			var hiddenSpan = new SnapshotSpan(firstHiddenLine.Start, lastHiddenLine.EndIncludingLineBreak);
			regions.Add(new FoldRegion(openBracePosition, closeBracePosition, openLine.LineNumber, closeLine.LineNumber, openLine.Start.Position, hiddenSpan));
		}
	}
}
