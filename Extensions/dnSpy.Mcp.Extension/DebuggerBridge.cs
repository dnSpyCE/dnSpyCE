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
using System.Collections.ObjectModel;
using System.ComponentModel.Composition;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using dnlib.DotNet;
using dnSpy.Contracts.Debugger;
using dnSpy.Contracts.Debugger.Breakpoints.Code;
using dnSpy.Contracts.Debugger.CallStack;
using dnSpy.Contracts.Debugger.DotNet.Breakpoints.Code;
using dnSpy.Contracts.Debugger.DotNet.CorDebug;
using dnSpy.Contracts.Debugger.Evaluation;
using dnSpy.Contracts.Documents;
using dnSpy.Contracts.Metadata;
using dnSpy.Mcp;

namespace dnSpy.Mcp.Extension {
	/// <summary>
	/// Debugger bridge on top of <see cref="DbgManager"/>. Every call runs on the debugger
	/// dispatcher (blocking the MCP thread, never the UI thread).
	/// </summary>
	[Export(typeof(IDebuggerBridge))]
	sealed class DebuggerBridge : IDebuggerBridge {
		[Import]
		DbgManager DbgManager = null!;

		[Import]
		DbgCallStackService CallStack = null!;

		[Import]
		DbgCodeBreakpointsService Breakpoints = null!;

		[Import]
		DbgLanguageService Languages = null!;

		[Import]
		DbgDotNetBreakpointFactory BreakpointFactory = null!;

		[Import]
		IDsDocumentService DocumentService = null!;

		public string Start(string filename, string? arguments, bool breakAtEntry) {
			var fullPath = Path.GetFullPath(filename);
			if (!File.Exists(fullPath))
				throw new McpToolException(McpErrorCode.NotFound, "File not found: " + fullPath);
			bool isDll = string.Equals(Path.GetExtension(fullPath), ".dll", StringComparison.OrdinalIgnoreCase);
			bool isFramework = IsDotNetFrameworkApp(fullPath);
			return Run(() => {
				var commandLine = "\"" + fullPath + "\"";
				if (!string.IsNullOrWhiteSpace(arguments))
					commandLine += " " + arguments;
				string? breakKind = breakAtEntry ? PredefinedBreakKinds.EntryPoint : PredefinedBreakKinds.DontBreak;

				DebugProgramOptions options;
				if (isFramework) {
					if (isDll)
						throw new McpToolException(McpErrorCode.Unsupported,
							".NET Framework libraries can't be started directly. Start the .exe that uses it instead.");
					options = new DotNetFrameworkStartDebuggingOptions {
						Filename = fullPath,
						CommandLine = commandLine,
						WorkingDirectory = Path.GetDirectoryName(fullPath) ?? string.Empty,
						BreakKind = breakKind,
					};
				}
				else {
					options = new DotNetStartDebuggingOptions {
						Filename = fullPath,
						CommandLine = commandLine,
						WorkingDirectory = Path.GetDirectoryName(fullPath) ?? string.Empty,
						UseHost = isDll,
						HostArguments = isDll ? "exec" : null,
						BreakKind = breakKind,
					};
				}
				var error = DbgManager.Start(options);
				if (!string.IsNullOrEmpty(error))
					throw new McpToolException(McpErrorCode.IoError, error!);
				return "Started '" + fullPath + "' (" + (isFramework ? ".NET Framework" : "CoreCLR") + ").";
			});
		}

		/// <summary>
		/// A .NET Framework app has no runtimeconfig/deps file and references mscorlib instead of System.Runtime.
		/// </summary>
		static bool IsDotNetFrameworkApp(string filename) {
			var directory = Path.GetDirectoryName(filename);
			var name = Path.GetFileNameWithoutExtension(filename);
			if (!string.IsNullOrEmpty(directory)) {
				if (File.Exists(Path.Combine(directory, name + ".runtimeconfig.json")))
					return false;
				if (File.Exists(Path.Combine(directory, name + ".deps.json")))
					return false;
			}
			try {
				using (var module = ModuleDefMD.Load(filename))
					return module.GetAssemblyRefs().Any(r => string.Equals(r.Name.String, "mscorlib", StringComparison.Ordinal));
			}
			catch {
				return true;
			}
		}

		public string State() => Run(() => {
			var sb = new StringBuilder();
			sb.AppendLine("IsDebugging: " + DbgManager.IsDebugging);
			if (!DbgManager.IsDebugging)
				return sb.ToString();
			sb.AppendLine("IsRunning: " + (DbgManager.IsRunning?.ToString() ?? "?"));
			foreach (var process in DbgManager.Processes) {
				sb.AppendLine("Process " + process.Id.ToString(CultureInfo.InvariantCulture) + " '" + process.Name + "' state=" +
					process.State + " threads=" + process.Threads.Length.ToString(CultureInfo.InvariantCulture));
				foreach (var runtime in process.Runtimes) {
					foreach (var module in runtime.Modules) {
						sb.Append("  module ").Append(module.Name);
						if (module.HasAddress)
							sb.Append(" base=0x").Append(module.Address.ToString("X", CultureInfo.InvariantCulture))
							  .Append(" size=0x").Append(module.Size.ToString("X", CultureInfo.InvariantCulture));
						sb.AppendLine();
					}
				}
			}
			return sb.ToString();
		});

		public void Break() => Run(() => {
			DbgManager.BreakAll();
			return 0;
		});

		public void Continue() => Run(() => {
			DbgManager.RunAll();
			return 0;
		});

		public void Stop() => Run(() => {
			DbgManager.StopDebuggingAll();
			return 0;
		});

		public string ListThreads() => Run(() => {
			if (!DbgManager.IsDebugging)
				throw new McpToolException(McpErrorCode.NotDebugging, "Not debugging.");
			var sb = new StringBuilder();
			foreach (var process in DbgManager.Processes) {
				sb.AppendLine("Process " + process.Id.ToString(CultureInfo.InvariantCulture) + " '" + process.Name + "'");
				foreach (var thread in process.Threads) {
					sb.Append("  tid=").Append(thread.Id.ToString(CultureInfo.InvariantCulture));
					sb.Append(" managed=").Append(thread.ManagedId?.ToString(CultureInfo.InvariantCulture) ?? "-");
					sb.Append(" name=").Append(string.IsNullOrEmpty(thread.Name) ? "-" : thread.Name);
					sb.Append(" kind=").Append(thread.Kind);
					sb.Append(" suspended=").Append(thread.SuspendedCount.ToString(CultureInfo.InvariantCulture));
					sb.Append(" state=").Append(string.Join(",", thread.State.Select(s => s.State)));
					sb.AppendLine();
				}
			}
			return sb.ToString();
		});

		public string GetCallStack(int maxFrames) => Run(() => {
			if (!DbgManager.IsDebugging)
				throw new McpToolException(McpErrorCode.NotDebugging, "Not debugging.");
			var thread = CallStack.Thread ?? DbgManager.CurrentThread.Current ??
				throw new McpToolException(McpErrorCode.NotDebugging, "No active thread.");
			var frames = CallStack.Frames.Frames;
			var sb = new StringBuilder();
			sb.AppendLine("Thread " + thread.Id.ToString(CultureInfo.InvariantCulture) + " '" + thread.Name + "' frames=" +
				frames.Count.ToString(CultureInfo.InvariantCulture));
			for (int i = 0; i < frames.Count && i < maxFrames; i++) {
				var frame = frames[i];
				sb.Append('#').Append(i.ToString(CultureInfo.InvariantCulture));
				sb.Append(" token=0x").Append(frame.HasFunctionToken ? frame.FunctionToken.ToString("X8", CultureInfo.InvariantCulture) : "--------");
				sb.Append(" offset=0x").Append(frame.FunctionOffset.ToString("X4", CultureInfo.InvariantCulture));
				sb.Append(" module=").Append(frame.Module?.Name ?? "?");
				sb.Append(" location=").Append(frame.Location?.Type ?? "-");
				sb.AppendLine();
			}
			return sb.ToString();
		});

		public string SetBreakpoint(string moduleNameOrPath, uint token, uint offset, string? condition) => Run(() => {
			var document = FindDocument(moduleNameOrPath) ??
				throw new McpToolException(McpErrorCode.NotFound, "Module '" + moduleNameOrPath + "' isn't open in the GUI.");
			var module = document.ModuleDef;
			if (module is null)
				throw new McpToolException(McpErrorCode.NotFound, "Document has no module: " + document.Filename);

			var settings = new DbgCodeBreakpointSettings {
				IsEnabled = true,
				Labels = new ReadOnlyCollection<string>(Array.Empty<string>()),
			};
			if (!string.IsNullOrWhiteSpace(condition))
				settings.Condition = new DbgCodeBreakpointCondition(DbgCodeBreakpointConditionKind.IsTrue, condition!);

			var moduleId = ModuleId.CreateFromFile(module);
			var breakpoint = BreakpointFactory.Create(moduleId, token, offset, settings);
			if (breakpoint is null)
				throw new McpToolException(McpErrorCode.NotFound,
					"Couldn't create a breakpoint at token 0x" + token.ToString("X8", CultureInfo.InvariantCulture) +
					" + 0x" + offset.ToString("X4", CultureInfo.InvariantCulture) + ".");
			return "Breakpoint #" + breakpoint.Id.ToString(CultureInfo.InvariantCulture) + " set at token 0x" +
				token.ToString("X8", CultureInfo.InvariantCulture) + " + IL_0x" + offset.ToString("X4", CultureInfo.InvariantCulture) + ".";
		});

		public string ListBreakpoints() => Run(() => {
			var breakpoints = Breakpoints.Breakpoints;
			var sb = new StringBuilder();
			sb.AppendLine("Breakpoints: " + breakpoints.Length.ToString(CultureInfo.InvariantCulture));
			foreach (var breakpoint in breakpoints) {
				sb.Append('#').Append(breakpoint.Id.ToString(CultureInfo.InvariantCulture));
				sb.Append(" enabled=").Append(breakpoint.IsEnabled);
				sb.Append(" location=").Append(breakpoint.Location.Type);
				if (breakpoint.Condition is not null)
					sb.Append(" condition=").Append(breakpoint.Condition.Value.Condition);
				sb.AppendLine();
			}
			return sb.ToString();
		});

		public void RemoveBreakpoint(int id) => Run(() => {
			var breakpoint = Breakpoints.Breakpoints.FirstOrDefault(b => b.Id == id);
			if (breakpoint is null)
				throw new McpToolException(McpErrorCode.NotFound, "Breakpoint #" + id.ToString(CultureInfo.InvariantCulture) + " doesn't exist.");
			Breakpoints.Remove(breakpoint);
			return 0;
		});

		public string GetLocals(int maxItems) => Run(() => {
			var frame = CallStack.Frames.ActiveStackFrame ??
				throw new McpToolException(McpErrorCode.NotDebugging, "No active stack frame.");
			var language = GetLanguage(frame);
			var context = language.CreateContext(frame);
			try {
				var evalInfo = new DbgEvaluationInfo(context, frame);
				var nodes = language.LocalsProvider.GetNodes(evalInfo, DbgValueNodeEvaluationOptions.None,
					DbgLocalsValueNodeEvaluationOptions.None);
				var sb = new StringBuilder();
				sb.AppendLine("Locals: " + nodes.Length.ToString(CultureInfo.InvariantCulture));
				foreach (var node in nodes.Take(maxItems))
					sb.AppendLine(node.ValueNode.Expression + " = " + FormatNode(node.ValueNode));
				return sb.ToString();
			}
			finally {
				context.Close();
			}
		});

		public string Evaluate(string expression) => Run(() => {
			var frame = CallStack.Frames.ActiveStackFrame ??
				throw new McpToolException(McpErrorCode.NotDebugging, "No active stack frame.");
			var language = GetLanguage(frame);
			var context = language.CreateContext(frame);
			try {
				var evalInfo = new DbgEvaluationInfo(context, frame);
				var result = language.ExpressionEvaluator.Evaluate(evalInfo, expression, DbgEvaluationOptions.Expression, null);
				if (!string.IsNullOrEmpty(result.Error))
					throw new McpToolException(McpErrorCode.InvalidArgument, result.Error!);
				if (result.Value is null)
					return "(no value)";
				return FormatValue(result.Value);
			}
			finally {
				context.Close();
			}
		});

		public string ReadMemory(ulong address, int size) => Run(() => {
			var process = DbgManager.Processes.FirstOrDefault() ??
				throw new McpToolException(McpErrorCode.NotDebugging, "No debugged process.");
			byte[] bytes;
			try {
				bytes = process.ReadMemory(address, size);
			}
			catch (Exception ex) {
				throw new McpToolException(McpErrorCode.Internal,
					"Couldn't read 0x" + address.ToString("X", CultureInfo.InvariantCulture) + ": " + ex.Message, ex);
			}

			var sb = new StringBuilder();
			sb.AppendLine("Address: 0x" + address.ToString("X", CultureInfo.InvariantCulture) +
				"  Bytes: " + bytes.Length.ToString(CultureInfo.InvariantCulture));
			for (int i = 0; i < bytes.Length; i += 16) {
				sb.Append((address + (ulong)i).ToString("X16", CultureInfo.InvariantCulture)).Append("  ");
				for (int j = 0; j < 16; j++) {
					if (i + j < bytes.Length)
						sb.Append(bytes[i + j].ToString("X2", CultureInfo.InvariantCulture)).Append(' ');
					else
						sb.Append("   ");
				}
				sb.Append(' ');
				for (int j = 0; j < 16 && i + j < bytes.Length; j++) {
					var b = bytes[i + j];
					sb.Append(b >= 0x20 && b < 0x7F ? (char)b : '.');
				}
				sb.AppendLine();
			}
			return sb.ToString();
		});

		public void WriteMemory(ulong address, byte[] bytes) => Run(() => {
			var process = DbgManager.Processes.FirstOrDefault() ??
				throw new McpToolException(McpErrorCode.NotDebugging, "No debugged process.");
			try {
				process.WriteMemory(address, bytes);
			}
			catch (Exception ex) {
				throw new McpToolException(McpErrorCode.Internal,
					"Couldn't write 0x" + address.ToString("X", CultureInfo.InvariantCulture) + ": " + ex.Message, ex);
			}
			return 0;
		});

		DbgLanguage GetLanguage(DbgStackFrame frame) {
			var language = Languages.GetCurrentLanguage(frame.Runtime.RuntimeKindGuid);
			if (language is null)
				throw new McpToolException(McpErrorCode.Unsupported,
					"No expression evaluator language for runtime " + frame.Runtime.RuntimeKindGuid.ToString());
			return language;
		}

		static string FormatNode(DbgValueNode node) {
			if (!string.IsNullOrEmpty(node.ErrorMessage))
				return "<" + node.ErrorMessage + ">";
			if (!node.HasValue || node.Value is null)
				return "null";
			return FormatValue(node.Value);
		}

		static string FormatValue(DbgValue value) {
			if (value.HasRawValue)
				return value.RawValue?.ToString() ?? "null";
			return value.ValueType.ToString();
		}

		IDsDocument? FindDocument(string nameOrPath) {
			foreach (var document in DocumentService.GetDocuments()) {
				var module = document.ModuleDef;
				if (module is null)
					continue;
				if (string.Equals(document.Filename, nameOrPath, StringComparison.OrdinalIgnoreCase))
					return document;
				if (string.Equals(Path.GetFileName(document.Filename), nameOrPath, StringComparison.OrdinalIgnoreCase))
					return document;
				if (string.Equals(module.Name?.String, nameOrPath, StringComparison.OrdinalIgnoreCase))
					return document;
				if (string.Equals(Path.GetFileNameWithoutExtension(document.Filename), nameOrPath, StringComparison.OrdinalIgnoreCase))
					return document;
			}
			return null;
		}

		T Run<T>(Func<T> func) {
			if (DbgManager is null)
				throw new McpToolException(McpErrorCode.DebuggerUnavailable, "The debugger service isn't available.");
			if (DbgManager.Dispatcher.CheckAccess())
				return func();

			T result = default!;
			Exception? error = null;
			using (var completed = new ManualResetEventSlim(false)) {
				DbgManager.Dispatcher.BeginInvoke(() => {
					try {
						result = func();
					}
					catch (Exception ex) {
						error = ex;
					}
					finally {
						completed.Set();
					}
				});
				if (!completed.Wait(TimeSpan.FromSeconds(15)))
					throw new McpToolException(McpErrorCode.Internal, "Debugger dispatcher timeout.");
			}
			if (error is McpToolException toolException)
				throw toolException;
			if (error is not null)
				throw new McpToolException(McpErrorCode.Internal, error.Message);
			return result;
		}
	}
}
