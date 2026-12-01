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
using System.Text;
using System.Threading;
using dnlib.DotNet;
using dnSpy.Contracts.Debugger;
using dnSpy.Contracts.Debugger.CallStack;
using dnSpy.Contracts.Debugger.Evaluation;
using dnSpy.Contracts.Debugger.Text;
using dnSpy.Contracts.Debugger.Text.DnSpy;
using dnSpy.Contracts.Decompiler;
using dnSpy.Contracts.Documents.Tabs.DocViewer.ToolTips;
using dnSpy.Contracts.Text;
using dnSpy.Contracts.Text.Classification;

namespace dnSpy.Debugger.Evaluation.TextEditor {
	/// <summary>
	/// Shows the value of a variable when hovering over it in the decompiled code window while
	/// the debugger is paused. This uses dnSpy's own document viewer tooltip pipeline (the same
	/// one that shows variable/type signatures), which is the only tooltip mechanism that runs
	/// in the decompiler output view.
	/// </summary>
	[ExportDocumentViewerToolTipProvider(Order)]
	sealed class DebuggerValueToolTipProvider : IDocumentViewerToolTipProvider {
		// Must run before the default provider that shows the variable's signature
		const double Order = -1000;

		readonly Lazy<DbgManager> dbgManager;
		readonly Lazy<DbgCallStackService> dbgCallStackService;
		readonly Lazy<DbgLanguageService> dbgLanguageService;
		readonly DebuggerSettings debuggerSettings;

		[ImportingConstructor]
		DebuggerValueToolTipProvider(Lazy<DbgManager> dbgManager, Lazy<DbgCallStackService> dbgCallStackService, Lazy<DbgLanguageService> dbgLanguageService, DebuggerSettings debuggerSettings) {
			this.dbgManager = dbgManager;
			this.dbgCallStackService = dbgCallStackService;
			this.dbgLanguageService = dbgLanguageService;
			this.debuggerSettings = debuggerSettings;
		}

		public object? Create(IDocumentViewerToolTipProviderContext context, object? @ref) {
			try {
				return TryCreate(context, @ref);
			}
			catch {
				// Evaluation can fail for many reasons (eg. the runtime resumed while we were
				// evaluating). Never let it crash the tooltip, just fall back to the default
				// signature tooltip.
				return null;
			}
		}

		object? TryCreate(IDocumentViewerToolTipProviderContext context, object? @ref) {
			var expression = GetExpression(@ref);
			if (expression is null)
				return null;

			var dbgManager = this.dbgManager.Value;
			if (!dbgManager.IsDebugging)
				return null;
			var frame = dbgCallStackService.Value.ActiveFrame;
			if (frame is null || frame.IsClosed || frame.Process.IsRunning)
				return null;

			var language = dbgLanguageService.Value.GetCurrentLanguage(frame.Runtime.RuntimeKindGuid);
			if (language is null)
				return null;

			var evalContext = language.CreateContext(frame, cancellationToken: CancellationToken.None);
			try {
				var evalInfo = new DbgEvaluationInfo(evalContext, frame, CancellationToken.None);
				var state = language.ExpressionEvaluator.CreateExpressionEvaluatorState();
				var result = language.ValueNodeFactory.Create(evalInfo, expression, DbgValueNodeEvaluationOptions.None, GetEvaluationOptions(), state);
				var node = result.ValueNode;
				if (node is null || node.ImageName == PredefinedDbgValueNodeImageNames.Error)
					return null;

				var writer = new ColoredDbgTextWriter();
				AppendExpectedType(node, evalInfo, writer);
				writer.Write(DbgTextColor.Text, expression);
				writer.Write(DbgTextColor.Text, " = ");
				node.FormatValue(evalInfo, writer, GetValueFormatterOptions(), null);
				if (writer.IsEmpty)
					return null;

				var provider = context.Create();
				foreach (var info in writer.Items)
					provider.Output.Write(ToTextColor(info.Color), info.Text);
				return provider.Create();
			}
			finally {
				evalContext.Close();
			}
		}

		static string? GetExpression(object? @ref) {
			switch (@ref) {
			// Local variables and parameters (decompiler reference objects)
			case SourceLocal l:
				return string.IsNullOrEmpty(l.Name) ? null : l.Name;
			case SourceParameter p:
				return string.IsNullOrEmpty(p.Name) ? null : p.Name;
			case Parameter pd:
				return string.IsNullOrEmpty(pd.Name) ? null : pd.Name;
			// Fields can be evaluated by their simple name, eg. "this.field" isn't needed
			case IField f:
				var name = f.Name?.String;
				return string.IsNullOrEmpty(name) ? null : name;
			}
			return null;
		}

		static TextColor ToTextColor(DbgTextColor color) => (TextColor)ColorConverter.ToDnSpyColor(color);

		// Shows the declared type before the value, eg. "bool flag = false", which is what makes
		// the tooltip useful when the hovered variable hasn't been assigned yet
		void AppendExpectedType(DbgValueNode node, DbgEvaluationInfo evalInfo, ColoredDbgTextWriter writer) {
			try {
				var typeWriter = new ColoredDbgTextWriter();
				node.FormatExpectedType(evalInfo, typeWriter, DbgValueFormatterTypeOptions.None, GetValueFormatterOptions(), null);
				if (typeWriter.IsEmpty)
					return;
				foreach (var info in typeWriter.Items)
					writer.Write(info.Color, info.Text);
				writer.Write(DbgTextColor.Text, " ");
			}
			catch {
				// Some nodes don't support formatting the type; just skip it
			}
		}

		DbgEvaluationOptions GetEvaluationOptions() {
			var options = DbgEvaluationOptions.Expression;
			if (!debuggerSettings.PropertyEvalAndFunctionCalls)
				options |= DbgEvaluationOptions.NoFuncEval;
			return options;
		}

		DbgValueFormatterOptions GetValueFormatterOptions() {
			var options = DbgValueFormatterOptions.None;
			if (!debuggerSettings.UseHexadecimal)
				options |= DbgValueFormatterOptions.Decimal;
			if (debuggerSettings.PropertyEvalAndFunctionCalls)
				options |= DbgValueFormatterOptions.FuncEval;
			if (debuggerSettings.UseStringConversionFunction && debuggerSettings.PropertyEvalAndFunctionCalls)
				options |= DbgValueFormatterOptions.ToString;
			if (debuggerSettings.UseDigitSeparators)
				options |= DbgValueFormatterOptions.DigitSeparators;
			if (debuggerSettings.FullString)
				options |= DbgValueFormatterOptions.FullString;
			return options;
		}

		/// <summary>
		/// Writes (color, text) segments so the value can be shown with syntax colors
		/// </summary>
		sealed class ColoredDbgTextWriter : IDbgTextWriter {
			readonly List<(DbgTextColor Color, string Text)> items = new List<(DbgTextColor, string)>();
			int totalLength;

			public bool IsEmpty => totalLength == 0;
			public IReadOnlyList<(DbgTextColor Color, string Text)> Items => items;

			public void Write(DbgTextColor color, string? text) {
				if (string.IsNullOrEmpty(text))
					return;
				items.Add((color, text!));
				totalLength += text!.Length;
			}

			public void WriteLine() => Write(DbgTextColor.Text, Environment.NewLine);
		}
	}
}
