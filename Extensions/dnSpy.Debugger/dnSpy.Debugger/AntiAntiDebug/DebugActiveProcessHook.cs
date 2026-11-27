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

using System.ComponentModel.Composition;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using dnSpy.Contracts.Debugger;
using dnSpy.Contracts.Debugger.AntiAntiDebug;
using Iced.Intel;
using static Iced.Intel.AssemblerRegisters;

namespace dnSpy.Debugger.AntiAntiDebug {
	[ExportDbgNativeFunctionHook(DebugActiveProcessHook.Kernel32DllName, DebugActiveProcessHook.FuncName, new DbgArchitecture[0], new[] { DbgOperatingSystem.Windows })]
	sealed class DebugActiveProcessHook : IDbgNativeFunctionHook {
		readonly DebuggerSettings debuggerSettings;

		public const string Kernel32DllName = "kernel32.dll";
		public const string FuncName = "DebugActiveProcess";

		[ImportingConstructor]
		public DebugActiveProcessHook(DebuggerSettings debuggerSettings) => this.debuggerSettings = debuggerSettings;

		public bool IsEnabled(DbgNativeFunctionHookContext context) => debuggerSettings.AntiDebugActiveProcess;

		public void Hook(DbgNativeFunctionHookContext context, out string? errorMessage) {
			switch (context.Process.Architecture) {
			case DbgArchitecture.X86:
				new DebugActiveProcessPatcherX86(context).TryPatchX86(Kernel32DllName, out errorMessage);
				break;

			case DbgArchitecture.X64:
				new DebugActiveProcessPatcherX86(context).TryPatchX64(Kernel32DllName, out errorMessage);
				break;

			default:
				Debug.Fail($"Unsupported architecture: {context.Process.Architecture}");
				errorMessage = $"Unsupported architecture: {context.Process.Architecture}";
				break;
			}
		}
	}

	sealed class DebugActiveProcessPatcherX86 : PatcherX86 {
		public DebugActiveProcessPatcherX86(DbgNativeFunctionHookContext context) : base(context) { }

		public bool TryPatchX86(string dllName, [NotNullWhen(false)] out string? errorMessage) {
			var function = functionProvider.GetFunction(dllName, DebugActiveProcessHook.FuncName);

			var c = new Assembler(process.Bitness);
			c.mov(eax, 1);
			c.ret(4);

			if (!c.TryAssemble(new CodeWriterImpl(function), function.NewCodeAddress, out var encErrMsg, out _)) {
				errorMessage = $"Failed to encode: {encErrMsg}";
				return false;
			}
			errorMessage = null;
			return true;
		}

		public bool TryPatchX64(string dllName, [NotNullWhen(false)] out string? errorMessage) {
			var function = functionProvider.GetFunction(dllName, DebugActiveProcessHook.FuncName);

			var c = new Assembler(process.Bitness);
			c.mov(eax, 1);
			c.ret();

			if (!c.TryAssemble(new CodeWriterImpl(function), function.NewCodeAddress, out var encErrMsg, out _)) {
				errorMessage = $"Failed to encode: {encErrMsg}";
				return false;
			}
			errorMessage = null;
			return true;
		}
	}
}
