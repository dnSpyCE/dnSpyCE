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

using System.ComponentModel.Composition;
using dnSpy.Contracts.Text;
using dnSpy.Contracts.Text.Editor;
using dnSpy.Text.Formatting;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Formatting;
using Microsoft.VisualStudio.Utilities;

namespace dnSpy.Documents.Tabs.DocViewer.Folding {
	[Export(typeof(ILineTransformSourceProvider))]
	[ContentType(ContentTypes.Any)]
	[TextViewRole(PredefinedDsTextViewRoles.DocumentViewer)]
	sealed class CodeFoldingLineTransformSourceProvider : ILineTransformSourceProvider {
		public ILineTransformSource Create(IWpfTextView textView) =>
			new CodeFoldingLineTransformSource(CodeFoldingManager.GetOrCreate(textView));
	}

	sealed class CodeFoldingLineTransformSource : ILineTransformSource {
		readonly CodeFoldingManager manager;
		// A collapsed line is marked with a tiny positive scale. The editor treats such lines as
		// zero-height and never draws them. A zero scale isn't allowed by LineTransform.
		static readonly LineTransform hiddenLineTransform = new LineTransform(0, 0, WpfTextViewLine.HIDDEN_VERTICAL_SCALE, 0);
		static readonly LineTransform normalLineTransform = new LineTransform(0, 0, 1, 0);

		public CodeFoldingLineTransformSource(CodeFoldingManager manager) =>
			this.manager = manager ?? throw new System.ArgumentNullException(nameof(manager));

		public LineTransform GetLineTransform(ITextViewLine line, double yPosition, ViewRelativePosition placement) {
			try {
				if (manager.IsEnabled && manager.IsPositionHidden(line.Start.Position))
					return hiddenLineTransform;
			}
			catch (System.Exception) {
				// Line transforms are requested while the view is being laid out. An exception here
				// would abort the layout pass and leave the view in an unusable state.
			}
			return normalLineTransform;
		}
	}
}
