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
	[ExportDbgNativeFunctionHook(OutputDebugStringHookBase.Kernel32DllName, "OutputDebugStringA", new DbgArchitecture[0], new[] { DbgOperatingSystem.Windows })]
	sealed class OutputDebugStringAHook : OutputDebugStringHookBase {
		[ImportingConstructor]
		public OutputDebugStringAHook(DebuggerSettings debuggerSettings) : base(debuggerSettings, "OutputDebugStringA") { }
	}

	[ExportDbgNativeFunctionHook(OutputDebugStringHookBase.Kernel32DllName, "OutputDebugStringW", new DbgArchitecture[0], new[] { DbgOperatingSystem.Windows })]
	sealed class OutputDebugStringWHook : OutputDebugStringHookBase {
		[ImportingConstructor]
		public OutputDebugStringWHook(DebuggerSettings debuggerSettings) : base(debuggerSettings, "OutputDebugStringW") { }
	}

	abstract class OutputDebugStringHookBase : IDbgNativeFunctionHook {
		readonly DebuggerSettings debuggerSettings;
		readonly string funcName;

		public const string Kernel32DllName = "kernel32.dll";

		protected OutputDebugStringHookBase(DebuggerSettings debuggerSettings, string funcName) {
			this.debuggerSettings = debuggerSettings;
			this.funcName = funcName;
		}

		public bool IsEnabled(DbgNativeFunctionHookContext context) => debuggerSettings.AntiOutputDebugString;

		public void Hook(DbgNativeFunctionHookContext context, out string? errorMessage) {
			switch (context.Process.Architecture) {
			case DbgArchitecture.X86:
				new OutputDebugStringPatcherX86(context).TryPatchX86(Kernel32DllName, funcName, out errorMessage);
				break;

			case DbgArchitecture.X64:
				new OutputDebugStringPatcherX86(context).TryPatchX64(Kernel32DllName, funcName, out errorMessage);
				break;

			default:
				Debug.Fail($"Unsupported architecture: {context.Process.Architecture}");
				errorMessage = $"Unsupported architecture: {context.Process.Architecture}";
				break;
			}
		}
	}

	sealed class OutputDebugStringPatcherX86 : PatcherX86 {
		const int ERROR_ACCESS_DENIED = 5;

		public OutputDebugStringPatcherX86(DbgNativeFunctionHookContext context) : base(context) { }

		bool TryGetSetLastErrorAddress([NotNullWhen(false)] out string? errorMessage, out ulong address) {
			if (functionProvider.TryGetFunction("kernel32.dll", "SetLastError", out address)) {
				errorMessage = null;
				return true;
			}
			if (functionProvider.TryGetFunction("kernelbase.dll", "SetLastError", out address)) {
				errorMessage = null;
				return true;
			}
			errorMessage = "Failed to get address of SetLastError";
			address = 0;
			return false;
		}

		public bool TryPatchX86(string dllName, string funcName, [NotNullWhen(false)] out string? errorMessage) {
			var function = functionProvider.GetFunction(dllName, funcName);
			if (!TryGetSetLastErrorAddress(out errorMessage, out var setLastErrorAddress))
				return false;

			var c = new Assembler(process.Bitness);
			c.push(ERROR_ACCESS_DENIED);
			c.call(setLastErrorAddress);
			c.ret(4);

			if (!c.TryAssemble(new CodeWriterImpl(function), function.NewCodeAddress, out var encErrMsg, out _)) {
				errorMessage = $"Failed to encode: {encErrMsg}";
				return false;
			}
			errorMessage = null;
			return true;
		}

		public bool TryPatchX64(string dllName, string funcName, [NotNullWhen(false)] out string? errorMessage) {
			var function = functionProvider.GetFunction(dllName, funcName);
			if (!TryGetSetLastErrorAddress(out errorMessage, out var setLastErrorAddress))
				return false;

			var c = new Assembler(process.Bitness);
			c.sub(rsp, 0x28);
			c.mov(ecx, ERROR_ACCESS_DENIED);
			c.mov(rax, setLastErrorAddress);
			c.call(rax);
			c.add(rsp, 0x28);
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
